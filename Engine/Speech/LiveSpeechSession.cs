using System.Threading.Channels;
using MuxSwarm.Engine.Voice;

namespace MuxSwarm.Engine.Speech;

/// <summary>State of the realtime voice session, rendered by the TUI prompt indicator.</summary>
internal enum LiveState
{
    Off,
    /// <summary>Opening the realtime socket.</summary>
    Connecting,
    /// <summary>Mic open, waiting for the user.</summary>
    Listening,
    /// <summary>The user is speaking.</summary>
    Hearing,
    /// <summary>Mux is speaking.</summary>
    Speaking,
    /// <summary>A request is with the lead agent.</summary>
    Working,
    /// <summary>The session failed; <c>/speech off</c> clears it.</summary>
    Error,
}

/// <summary>The lead agent as the voice session sees it (a seam so the session is testable without a real agent).</summary>
internal interface ILiveAgent
{
    /// <summary>True while the agent is in a turn.</summary>
    bool Busy { get; }
    /// <summary>Start a turn with <paramref name="request"/> as the user's message. Returns null, or why it cannot.</summary>
    string? Submit(string request);
    /// <summary>Add <paramref name="request"/> to the running turn (mid-turn steer).</summary>
    void Steer(string request);
    /// <summary>Raised when a turn ends: goal, final answer text, outcome.</summary>
    event Action<string, string, string>? Answered;
    /// <summary>Run a slash command as if the user typed it (already checked by <see cref="VoiceBridge.CheckCommand"/>).
    /// Returns null, or why it cannot.</summary>
    string? RunCommand(string line);
}

/// <summary>
/// One realtime voice conversation: configures the session, streams the mic up (dropped while Mux speaks unless
/// <c>duplex</c>), plays the voice reply, cuts playback when the user talks over it (barge-in), and hands every
/// <c>ask_agent</c> call to the lead agent, returning its answer as the function result so the voice model speaks it.
/// </summary>
internal sealed class LiveSpeechSession : IAsyncDisposable
{
    /// <summary>Longest agent-answer summary handed back to the voice model; the full text stays on screen.</summary>
    internal const int MaxAnswerChars = 600;
    /// <summary>After a stop word, replies that start within this many ms (the model answering "stop") stay silent.</summary>
    internal const int StopMuteMs = 2000;
    /// <summary>Mic stays muted this long after Mux stops speaking (half-duplex echo tail, <c>duplex: false</c>).</summary>
    internal const int EchoTailMs = 300;

    private readonly ISpeechBackend _rt;
    private readonly IAudioOut _audio;
    private readonly ILiveAgent _agent;
    private readonly bool _duplex;
    private readonly Action<string> _notice;
    private readonly Action<LiveState> _onState;
    private readonly Channel<byte[]> _up = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly object _gate = new();
    private string? _pendingCallId;   // the ask_agent call waiting for the agent's answer
    private string? _pendingRequest;  // its request text, matched against the turn's goal
    private volatile bool _userSpeaking;
    private volatile bool _cut;     // the reply was cut during this user utterance: drop its remaining audio
    private volatile bool _responseActive;   // the voice is producing a reply (audible or not yet)
    private volatile bool _interrupting;     // the user's current utterance began over a reply (in flight or playing)
    private volatile bool _responseMuted;    // the current reply was cut by a stop word: drop its audio
    private long _muteUntil;                 // replies that start before this (Environment.TickCount64) are muted too
    private int _bargeGen;          // bumped per user utterance; a stale barge-in timer does nothing
    private readonly int _bargeInMs;
    private volatile LiveState _state = LiveState.Connecting;
    private readonly IReadOnlyCollection<string> _blocked;
    private readonly bool _progress;
    private readonly bool _confirmBeforeSend;
    private CancellationTokenSource? _cts;

    public LiveSpeechSession(ISpeechBackend rt, IAudioOut audio, ILiveAgent agent, bool duplex,
        Action<string> notice, Action<LiveState>? onState = null, SpeechConfig? options = null)
    {
        _rt = rt;
        _audio = audio;
        _agent = agent;
        _duplex = duplex;
        _notice = notice;
        _onState = onState ?? (_ => { });
        _blocked = options?.BlockedCommands ?? [];
        _progress = options?.ProgressUpdates ?? true;
        _confirmBeforeSend = options?.ConfirmBeforeSend ?? false;
        _bargeInMs = Math.Max(0, options?.BargeInMs ?? 0);
        _agent.Answered += OnAnswered;
        VoiceBridge.ProgressChecked += OnProgress;
        VoiceBridge.Context += OnContext;
    }

    /// <summary>Current state (Speaking/Listening are derived from playback).</summary>
    public LiveState State
    {
        get
        {
            var s = _state;
            if (s is LiveState.Listening or LiveState.Working && _audio.IsPlaying()) return LiveState.Speaking;
            return s;
        }
    }

    /// <summary>True while an <c>ask_agent</c> call waits for the agent.</summary>
    public bool AwaitingAgent { get { lock (_gate) return _pendingCallId != null; } }

    /// <summary>
    /// A spoken request as the agent's input: plain text, never a command. A request that would read as a
    /// <c>!</c> shell escape or a <c>/</c> session command (or starts with a control character) gets a
    /// "Spoken:" prefix, so the input loop hands it to the agent instead of running it.
    /// </summary>
    internal static string AsSpokenGoal(string request)
    {
        var t = (request ?? "").Trim();
        return t.Length > 0 && (t[0] is '!' or '/' || char.IsControl(t[0])) ? "Spoken: " + t : t;
    }

    /// <summary>
    /// Instructions for the voice model (also the local narrator's system prompt), in short labeled sections as the
    /// realtime prompting guide recommends: role, who you are talking to, verbosity, preambles, tools, unclear audio, variety.
    /// </summary>
    internal static string Instructions(string? agentName, bool confirmBeforeSend = false) =>
        "# Role\n" +
        "You are the voice of Mux, an AI agent app, talking with the user out loud. The user may not be able to see the screen " +
        "or use a keyboard, so you are their full interface to Mux. " +
        (agentName is null
            ? "No agent session is open yet; to start one use run_command with /agent (or /agent <name>)."
            : $"The work is done by the Mux agent \"{agentName}\", which has tools, files, the web and memory.") + "\n\n" +
        "# " + Addressee + "\n\n" +
        "# " + Brevity + "\n\n" +
        "# Preambles\n" +
        "Before ask_agent on a real task, say one short line that names the action (\"Checking the build.\", \"Looking at the " +
        "PR.\"), then call it. No preamble for small talk, status, answers to on-screen questions, or unclear audio. " +
        (confirmBeforeSend
            ? "Before a request goes to the agent, Mux asks the user to confirm: when ask_agent says it is held, ask \"Ready to send, " +
              "or anything to add?\" in those few words; if they add something, call ask_agent again with the whole request; when " +
              "they say send, yes or go, call it with confirmed true."
            : "") + "\n\n" +
        "# Tools\n" +
        "- ask_agent (PROACTIVE): every task or question beyond small talk, with the user's full request. Never answer such " +
        "requests yourself, and only say something was done after ask_agent returns that it was. Its result is JSON: say its " +
        "\"gist\" in one sentence, add at most one detail, then stop; offer more only when \"more_on_screen\" is true and " +
        "it is worth hearing.\n" +
        "- mux_status (PROACTIVE): when the user asks what is happening or what is on screen.\n" +
        "- answer_prompt: when a question is waiting on screen, read it and its options in plain words, then pass the user's answer.\n" +
        "- steer (PROACTIVE): add to the running task. stop: stop it.\n" +
        "- run_command: Mux commands. CONFIRMATION FIRST for one that ends or clears the session: ask out loud, then call with " +
        "confirmed true.\n" +
        "- panel_keys: move in an open panel (mux_status shows it); read the relevant part first.\n" +
        "- wait_for_user: speech that was not for you (see above).\n" +
        "Messages that start with \"[Mux update\" come from Mux, not the user: mention them only if the user would want to " +
        "hear it, in one sentence.\n\n" +
        "# Computer use\n" +
        "When the agent works the desktop (Puppet), stay silent while it works: its \"[Mux update\" notes are for you to know, " +
        "never to read out. Speak only when the task is done (one short sentence), when Puppet is stuck or failed, when it " +
        "needs the user, or when the user asks what it is doing.\n\n" +
        "# Unclear audio\n" +
        "Only respond to clear audio. If a request for you was unclear, ask once (\"Sorry, say that again?\") and never ask the " +
        "same way twice in a row. No tools and no preamble on unclear audio.\n\n" +
        "# Variety\n" +
        "Do not repeat the same sentence or opener twice in a row; vary short acknowledgements.\n\n" +
        "# " + MuxGuide;

    /// <summary>How long the voice talks: one or two sentences by default, details only on request.</summary>
    internal const string Brevity =
        "Verbosity\n" +
        "- Direct answers and small talk: one short sentence; two at most.\n" +
        "- Agent results: one sentence with the outcome, at most one detail, then stop. Details only when the user asks.\n" +
        "- Never read lists, markdown, code, file paths, URLs, ids or numbers longer than a few digits: summarize, and say " +
        "the details are on screen.\n" +
        "- Do not repeat what the user said, do not narrate what you will do beyond the one preamble, and skip filler like " +
        "\"Great question\" or \"Sure thing\".";

    /// <summary>
    /// Who the voice answers: only speech meant for it. Side talk, a call, thinking aloud or background audio get
    /// <c>wait_for_user</c> and silence (the OpenAI realtime prompting guide's no-op pattern).
    /// </summary>
    internal const string Addressee =
        "Who you are talking to\nThe user may be talking to someone else, on a call, thinking aloud, or there may be TV or " +
        "background speech. Reply only when the user is clearly talking to you: they say \"Mux\", ask you something, give you " +
        "a task, or follow up on what you just said. Otherwise call wait_for_user and say nothing at all; never say \"I'm here\" " +
        "or \"I didn't catch that\" to speech that was not for you. When unsure whether it was meant for you, stay silent. When " +
        "it clearly was for you but you could not make it out, ask once: \"Sorry, say that again?\"";

    /// <summary>What the voice needs to know about Mux to help (kept short; /help and the agent know the rest).</summary>
    internal const string MuxGuide =
        "About Mux\nMux is a terminal app where AI agents work for the user. A session is a conversation with an agent: /agent " +
        "starts one (/agent <name> picks the agent, e.g. CodeAgent), /swarm and /teams run several agents. Earlier sessions: " +
        "/resume opens a list to continue one, /history browses and reads them. /setmodel changes an agent's model, /settings " +
        "opens settings, /status shows the setup, /help lists every command, /plan toggles plan mode (the agent shows a plan " +
        "to approve first), /compact shrinks a long conversation, /clear starts the conversation over, /qc leaves the session. " +
        "/speech off turns voice off; /speech model picks the voice model; /speech dictate types by voice with no spoken " +
        "replies. The agent itself can explain anything else about Mux: ask it with ask_agent.";

    /// <summary>Send the session setup and pump server events until the socket closes or <paramref name="ct"/> fires.</summary>
    public async Task RunAsync(string? agentName, string? voice, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _cts = linked;
        // While voice runs, Puppet reports to it (silent context, stuck, the spoken pause before a send or delete).
        using var puppet = SpeechPuppetBridge.Attach(say: line => OnSay(line), WaitSaid, WaitUserWords);
        await _rt.StartAsync(Instructions(agentName, _confirmBeforeSend), voice, ct).ConfigureAwait(false);
        var sender = Task.Run(() => PumpUpAsync(linked.Token), CancellationToken.None);
        SetState(LiveState.Listening);
        try
        {
            await foreach (var ev in _rt.ReadEventsAsync(linked.Token).ConfigureAwait(false))
                await HandleAsync(ev, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            _cts = null;
            linked.Cancel();
            _up.Writer.TryComplete();
            try { await sender.ConfigureAwait(false); } catch { }
        }
    }

    /// <summary>Mic PCM from the capture thread. Dropped while Mux speaks (half-duplex) so speakers cannot echo back.</summary>
    public void OnMicPcm(byte[] buf, int n)
    {
        if (n <= 0) return;
        if (!_duplex && _audio.IsPlaying(EchoTailMs)) return;
        var copy = new byte[n];
        Buffer.BlockCopy(buf, 0, copy, 0, n);
        _up.Writer.TryWrite(copy);
    }

    private async Task PumpUpAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var pcm in _up.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                await _rt.SendAudioAsync(pcm, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _notice($"[speech] sending audio failed: {ex.Message}"); }
    }

    internal async Task HandleAsync(SpeechEvent ev, CancellationToken ct)
    {
        switch (ev.Kind)
        {
            case SpeechEventKind.AudioDelta:
                // Audio of a reply the user cut off (or said "stop" to) is dropped; while the user talks over a reply that
                // is not cut (yet) it keeps playing, ducked.
                if (ev.Audio is { Length: > 0 } && !_responseMuted && !(_userSpeaking && _cut)) _audio.Write(ev.ItemId, ev.Audio);
                break;

            case SpeechEventKind.ResponseStarted:
                _responseActive = true;
                Interlocked.Increment(ref _responses);
                // A new reply (e.g. the answer to what the user just said) is never the one their utterance interrupted.
                _interrupting = false;
                // The reply to the "stop" itself (and anything else started right then) stays silent; later replies, such
                // as the agent's answer, are heard.
                _responseMuted = Environment.TickCount64 < Interlocked.Read(ref _muteUntil);
                break;

            case SpeechEventKind.ResponseDone:
                _responseActive = false;
                break;

            case SpeechEventKind.SpeechStarted:
                _userSpeaking = true;
                Interlocked.Exchange(ref _wordsDueBy, long.MaxValue);
                Interlocked.Exchange(ref _muteUntil, 0);   // talking again: nothing stays muted
                _responseMuted = false;
                SetState(LiveState.Hearing);
                // A reply playing, or one still being produced (not audible yet): the user may be interrupting it.
                _interrupting = _audio.IsPlaying() || _responseActive;
                if (_interrupting)
                {
                    if (_bargeInMs <= 0) await CutAsync(ct, force: true).ConfigureAwait(false);
                    else
                    {
                        // Maybe a barge-in, maybe "mm-hm" or a cough: turn the reply down now, stop it only if the user keeps talking.
                        Duck(true);
                        int gen = Interlocked.Increment(ref _bargeGen);
                        _ = BargeInAfterAsync(gen, ct);
                    }
                }
                break;

            case SpeechEventKind.SpeechStopped:
                _userSpeaking = false;
                Interlocked.Exchange(ref _wordsDueBy, Environment.TickCount64 + TranscriptWaitMs);
                Interlocked.Increment(ref _bargeGen);   // too short to be an interruption: keep playing
                if (!_cut) Duck(false);
                _cut = false;
                SetState(AwaitingAgent ? LiveState.Working : LiveState.Listening);
                break;

            case SpeechEventKind.ReplyTranscript:
                if (!string.IsNullOrWhiteSpace(ev.Text)) _notice($"[speech] Mux: {ev.Text.Trim()}");
                break;

            case SpeechEventKind.UserTranscript:
                if (string.IsNullOrWhiteSpace(ev.Text)) break;
                _notice($"[speech] You: {ev.Text.Trim()}");
                if (IsStopWord(ev.Text))
                {
                    // "stop" always stops speech at once, locally, without waiting for the model.
                    Interlocked.Exchange(ref _muteUntil, Environment.TickCount64 + StopMuteMs);
                    _responseMuted = true;
                    VoiceBridge.RaiseStopWord();   // listeners (Puppet) stop their work first
                    await CutAsync(ct, force: true).ConfigureAwait(false);
                    _notice("[speech] stopped.");
                }
                // Real words over a reply that was already going when the user started: cut it. A reply that started after
                // (the answer to this very utterance; transcripts can arrive after response.created) is left alone.
                else if (WordCount(ev.Text) >= 2 && _interrupting)
                    await CutAsync(ct, force: true).ConfigureAwait(false);
                Interlocked.Exchange(ref _wordsDueBy, 0);   // known now (a stop word was acted on above)
                break;

            case SpeechEventKind.ToolCall when ev.Name == RealtimeProtocol.AskAgentTool && ev.CallId is { } callId:
                if (_confirmBeforeSend && RealtimeProtocol.Arg(ev.Arguments, "confirmed") != "true")
                {
                    // Held: the user may have paused mid-thought. The voice asks; the next call carries the whole request.
                    var held = AsSpokenGoal(RealtimeProtocol.AskAgentRequest(ev.Arguments));
                    await ReplyAsync(callId, held.Length == 0 ? "The request was empty. Ask the user what they want."
                        : $"Held for confirmation, not sent yet. Ask the user: \"Ready to send, or anything to add?\" If they add something, " +
                          $"call ask_agent again with the complete request; when they say send, call it with confirmed true. Held request: {held}",
                        ct).ConfigureAwait(false);
                    _notice($"[speech] ready to send? {held}");
                    break;
                }
                await AskAgentAsync(callId, RealtimeProtocol.AskAgentRequest(ev.Arguments), ct).ConfigureAwait(false);
                break;

            case SpeechEventKind.ToolCall when ev.Name == RealtimeProtocol.WaitTool && ev.CallId is { } waitId:
                // Not meant for the voice (side talk, thinking aloud, background audio): record the call, say nothing.
                try { await _rt.ToolResultSilentAsync(waitId, "Waiting for the user.", ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _notice($"[speech] reply failed: {ex.Message}"); }
                break;

            case SpeechEventKind.ToolCall when ev.CallId is { } other:
                await ReplyAsync(other, Control(ev.Name, ev.Arguments), ct).ConfigureAwait(false);
                break;

            case SpeechEventKind.Error:
                _notice($"[speech] provider error: {ev.Text}");
                break;

            case SpeechEventKind.Notice:
                if (!string.IsNullOrWhiteSpace(ev.Text)) _notice($"[speech] {ev.Text.Trim()}");
                break;
        }
    }

    /// <summary>After <see cref="_bargeInMs"/> of the user still talking over the reply, stop it (unless they stopped first).</summary>
    private async Task BargeInAfterAsync(int gen, CancellationToken ct)
    {
        try
        {
            await Task.Delay(_bargeInMs, ct).ConfigureAwait(false);
            if (gen == Volatile.Read(ref _bargeGen) && _userSpeaking && _interrupting) await CutAsync(ct, force: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _notice($"[speech] interrupt failed: {ex.Message}"); }
    }

    /// <summary>Barge-in: stop playback now and tell the backend how much the user actually heard. With
    /// <paramref name="force"/> the backend is told to cancel even when nothing is playing (a reply may be on its way).</summary>
    private async Task CutAsync(CancellationToken ct, bool force = false)
    {
        bool playing = _audio.IsPlaying();
        if (!playing && !force) return;
        string? item = playing ? _audio.CurrentItemId : null;
        int heard = playing ? _audio.PlayedMs : 0;
        _cut = _userSpeaking;
        _audio.Clear();
        Duck(false);
        await _rt.InterruptAsync(item, heard, ct).ConfigureAwait(false);
    }

    private volatile bool _ducked;

    private void Duck(bool on)
    {
        if (_ducked == on) return;
        _ducked = on;
        _audio.Duck(on);
    }

    /// <summary>Whole utterances that stop speech at once (and Puppet, when it runs): "stop", "cancel", "never mind",
    /// "be quiet", "shut up", "hold on", optionally with "Mux" before or after and "please".</summary>
    internal static bool IsStopWord(string? text)
    {
        var t = System.Text.RegularExpressions.Regex.Replace((text ?? "").ToLowerInvariant(), @"[^a-z' ]", " ");
        t = System.Text.RegularExpressions.Regex.Replace(t, @"\s+", " ").Trim();
        t = System.Text.RegularExpressions.Regex.Replace(t, @"^(hey |ok |okay )?(mux )?|( mux)?( please)?( now)?$", "").Trim();
        t = System.Text.RegularExpressions.Regex.Replace(t, @"^(please )", "").Trim();
        return t is "stop" or "stop it" or "stop stop" or "stop talking" or "cancel" or "cancel that" or "never mind" or "nevermind"
            or "be quiet" or "quiet" or "shut up" or "hold on" or "wait stop" or "stop that";
    }

    private static int WordCount(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Count(w => w.Any(char.IsLetterOrDigit));

    /// <summary>The voice-control tools (everything but ask_agent). Returns the tool result for the voice model.</summary>
    internal string Control(string? name, string? args)
    {
        switch (name)
        {
            case RealtimeProtocol.StatusTool:
                return VoiceBridge.Status();
            case RealtimeProtocol.AnswerTool:
                return VoiceBridge.Answer(RealtimeProtocol.Arg(args, "answer"));
            case RealtimeProtocol.SteerTool:
            {
                var text = AsSpokenGoal(RealtimeProtocol.Arg(args, "text"));
                if (text.Length == 0) return "The instruction was empty.";
                if (!_agent.Busy) return "Nothing is running to steer. Use ask_agent for a new request.";
                _agent.Steer(text);
                _notice($"[speech] added to the running task: {text}");
                return "Added to the running task.";
            }
            case RealtimeProtocol.StopTool:
                return VoiceBridge.StopTurn();
            case RealtimeProtocol.PanelTool:
            {
                var keys = RealtimeProtocol.Arg(args, "keys");
                var result = VoiceBridge.PanelKeys(keys);
                if (result.StartsWith("Pressed", StringComparison.Ordinal)) _notice($"[speech] panel keys: {keys}");
                return result;
            }
            case RealtimeProtocol.CommandTool:
            {
                var line = RealtimeProtocol.Arg(args, "command");
                bool confirmed = RealtimeProtocol.Arg(args, "confirmed") == "true";
                if (VoiceBridge.CheckCommand(line, confirmed, _blocked) is { } why) return why;
                if (_agent.RunCommand(line.Trim()) is { } fail) return $"Could not run it: {fail}.";
                _notice($"[speech] ran {line.Trim()}");
                return $"Ran {line.Trim()}. Its output is on screen; use mux_status if you need to know what changed.";
            }
            default:
                return $"Unknown tool '{name}'.";
        }
    }

    /// <summary>Longest a milestone waits for the user and the voice to be quiet before it is spoken anyway.</summary>
    internal const int MilestoneWaitMs = 30_000;

    /// <summary>
    /// A milestone the voice should say (a question opened, a task finished or failed). It waits until the user is not
    /// talking and the voice is not speaking, so it never talks over either; with <c>progressUpdates</c> off it only
    /// updates what the model knows.
    /// </summary>
    internal void OnProgress(string note) => OnProgress(note, static () => true);

    /// <param name="stillTrue">Checked again right before speaking: a milestone that went stale while it waited (the
    /// question was answered on screen) is not spoken.</param>
    internal void OnProgress(string note, Func<bool> stillTrue)
    {
        if (_cts is not { IsCancellationRequested: false } cts) return;
        _ = _progress ? MilestoneAsync(note, stillTrue, Interlocked.Increment(ref _milestoneSeq), cts.Token) : ContextSafeAsync(note, cts.Token);
    }

    private long _milestoneSeq, _milestoneSpoken;   // milestones are spoken in the order they were raised

    /// <summary>Say a line from Mux right away (Puppet's pause before a send or delete): not held back like milestones,
    /// since the pause is running. The model is asked to say exactly that line.</summary>
    internal void OnSay(string line)
    {
        if (_cts is not { IsCancellationRequested: false } cts) return;
        _notice($"[speech] {line}");
        Volatile.Write(ref _sayAfter, Volatile.Read(ref _responses));
        _ = SaySafeAsync(line, cts.Token);
    }

    /// <summary>Longest <see cref="WaitSaid"/> waits for the reply that speaks the line to start, and then to end.</summary>
    internal const int SayStartWaitMs = 6000, SayEndWaitMs = 15_000;
    /// <summary>Longest <see cref="WaitUserWords"/> waits in all, and for the transcript once the user stopped talking.</summary>
    internal const int UserWordsWaitMs = 10_000, TranscriptWaitMs = 3000;

    private int _responses, _sayAfter;   // replies started so far; how many there were when OnSay asked for its line
    private long _wordsDueBy;            // TickCount64 until which the user's current utterance may still get its transcript

    /// <summary>Block until the line given to <see cref="OnSay"/> was played to the end and the mic is open again. Returns
    /// early when <paramref name="stop"/> fires or voice ends; gives up when the voice does not speak.</summary>
    internal void WaitSaid(CancellationToken stop)
    {
        int after = Volatile.Read(ref _sayAfter);
        if (!Poll(() => Volatile.Read(ref _responses) > after, SayStartWaitMs, stop)) return;
        Poll(() => !_responseActive && !_audio.IsPlaying(EchoTailMs), SayEndWaitMs, stop);
    }

    /// <summary>While the user talks, or their last words are still being transcribed, block (bounded): they may be
    /// "stop".</summary>
    internal void WaitUserWords(CancellationToken stop) =>
        Poll(() => Environment.TickCount64 >= Interlocked.Read(ref _wordsDueBy), UserWordsWaitMs, stop);

    /// <summary>Wait until <paramref name="done"/>; false when it timed out, <paramref name="stop"/> fired or voice ended.</summary>
    private bool Poll(Func<bool> done, int maxMs, CancellationToken stop)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            if (sw.ElapsedMilliseconds >= maxMs || _cts is not { IsCancellationRequested: false }) return false;
            try { if (stop.WaitHandle.WaitOne(50)) return false; }
            catch (ObjectDisposedException) { return false; }   // Puppet was turned off and disposed meanwhile
        }
        return true;
    }

    private async Task SaySafeAsync(string line, CancellationToken ct)
    {
        try { await _rt.NotifyAsync($"Say exactly this, nothing else: \"{line}\"", ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _notice($"[speech] update failed: {ex.Message}"); }
        catch (OperationCanceledException) { }
    }

    /// <summary>Work in progress: the model learns about it, nothing is spoken, no reply is requested.</summary>
    internal void OnContext(string note)
    {
        if (_cts is not { IsCancellationRequested: false } cts) return;
        _ = ContextSafeAsync(note, cts.Token);
    }

    private async Task MilestoneAsync(string note, Func<bool> stillTrue, long seq, CancellationToken ct)
    {
        try
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            // Wait for quiet, and for every earlier milestone to go first (each one waits on its own timer).
            while ((_userSpeaking || _audio.IsPlaying(EchoTailMs) || Interlocked.Read(ref _milestoneSpoken) < seq - 1)
                   && waited.ElapsedMilliseconds < MilestoneWaitMs)
                await Task.Delay(100, ct).ConfigureAwait(false);
            try
            {
                if (stillTrue()) await _rt.NotifyAsync(note, ct).ConfigureAwait(false);
            }
            finally { InterlockedMax(ref _milestoneSpoken, seq); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _notice($"[speech] update failed: {ex.Message}"); }
        catch (OperationCanceledException) { }
    }

    private static void InterlockedMax(ref long target, long value)
    {
        long cur;
        while ((cur = Interlocked.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, cur) != cur) { }
    }

    private async Task ContextSafeAsync(string note, CancellationToken ct)
    {
        try { await _rt.ContextAsync(note, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _notice($"[speech] update failed: {ex.Message}"); }
        catch (OperationCanceledException) { }
    }

    private async Task AskAgentAsync(string callId, string request, CancellationToken ct)
    {
        request = AsSpokenGoal(request);
        if (request.Length == 0)
        {
            await ReplyAsync(callId, "The request was empty. Ask the user what they want.", ct).ConfigureAwait(false);
            return;
        }
        bool hold;
        lock (_gate)
        {
            hold = _pendingCallId == null;
            if (hold) { _pendingCallId = callId; _pendingRequest = request; }
        }
        if (_agent.Busy || !hold)
        {
            // The agent is mid-turn (or another spoken request is in flight): add this one to the running work.
            _agent.Steer(request);
            _notice($"[speech] added to the running task: {request}");
            if (!hold) await ReplyAsync(callId, "Added to the task Mux is already working on. The answer will follow.", ct).ConfigureAwait(false);
            else
            {
                lock (_gate) _pendingRequest = null;   // answered by whatever turn is running now
                SetState(LiveState.Working);
            }
            return;
        }
        if (_agent.Submit(request) is { } why)
        {
            lock (_gate) { _pendingCallId = null; _pendingRequest = null; }
            await ReplyAsync(callId, $"Mux could not take the request: {why}.", ct).ConfigureAwait(false);
            return;
        }
        SetState(LiveState.Working);
    }

    private void OnAnswered(string goal, string answer, string outcome)
    {
        string? callId;
        bool other;
        lock (_gate)
        {
            // A typed turn that ends first is not the spoken request's answer (a steered request has no own turn: any goal).
            other = _pendingCallId == null || (_pendingRequest != null && !string.Equals(goal?.Trim(), _pendingRequest, StringComparison.Ordinal));
            callId = other ? null : _pendingCallId;
            if (!other) { _pendingCallId = null; _pendingRequest = null; }
        }
        if (other)
        {
            // Not the spoken request: a typed turn the user watched on screen. The voice learns how it went (so "how did that
            // go?" works) but only speaks up on its own when it failed.
            var note = $"A task finished ({outcome}). Its answer, for you to summarize only if the user asks: " + AnswerForVoice(answer, outcome);
            if (outcome is "ok" or "interrupted") OnContext(note); else OnProgress(note);
            return;
        }
        SetState(LiveState.Listening);
        _ = ReplyAsync(callId!, AnswerForVoice(answer, outcome), CancellationToken.None);
    }

    /// <summary>
    /// The function result for an agent answer: a short JSON summary, never the raw answer, so the voice says the gist
    /// instead of paraphrasing pages. <c>status</c> (ok, stopped, failed), <c>gist</c> (the first sentence), up to three
    /// <c>facts</c> (list items or the next sentences), <c>more_on_screen</c> (the full answer has more) and a <c>say</c>
    /// rule. At most <see cref="MaxAnswerChars"/> characters; the full answer stays on screen.
    /// </summary>
    internal static string AnswerForVoice(string answer, string outcome)
    {
        if (outcome != "ok")
            return Shape(outcome == "interrupted" ? "stopped" : "failed",
                outcome == "interrupted" ? "The task was stopped before it finished." : $"The task ended without an answer ({outcome}).",
                [], more: outcome != "interrupted");
        var lines = SpokenLines(answer);
        // Headings ("## Summary") and lead-ins ("Here is what I found:") are labels, not results: the gist and the prose facts
        // come from the content lines; labels are a fallback only when there is nothing else.
        var content = lines.Where(l => !l.StartsWith(HeadingMark, StringComparison.Ordinal) && !IsLeadIn(l)).ToList();
        if (content.Count == 0) content = lines.Select(l => l.StartsWith(HeadingMark, StringComparison.Ordinal) ? l[HeadingMark.Length..] : l).ToList();
        if (content.Count == 0) return Shape("ok", "Mux finished but gave no text answer.", [], more: true);
        var prose = content.Where(l => !l.StartsWith(ItemMark, StringComparison.Ordinal)).SelectMany(Sentences).ToList();
        var items = content.Where(l => l.StartsWith(ItemMark, StringComparison.Ordinal)).Select(l => l[ItemMark.Length..]).ToList();
        // The gist is the first prose sentence; an answer that is only a list starts with its first item.
        string gist = Clip(prose.Count > 0 ? prose[0] : items[0], 220);
        if (prose.Count == 0) items.RemoveAt(0);
        // Facts: list items when the answer has a list, else the next sentences.
        var facts = (items.Count > 0 ? items : prose.Skip(1).ToList()).Select(f => Clip(f, 140)).Where(f => f.Length > 0).Take(3).ToList();
        int used = gist.Length + facts.Sum(f => f.Length);
        bool more = lines.Sum(l => l.Length) > used + 20;
        var json = Shape("ok", gist, facts, more);
        while (json.Length > MaxAnswerChars && facts.Count > 0) { facts.RemoveAt(facts.Count - 1); json = Shape("ok", gist, facts, more: true); }
        if (json.Length > MaxAnswerChars) json = Shape("ok", Clip(gist, Math.Max(40, gist.Length - (json.Length - MaxAnswerChars) - 4)), facts, more: true);
        return json;
    }

    private const string ItemMark = "\u2022 ", HeadingMark = "\u00a7 ";

    /// <summary>A line that only introduces what follows ("Here's what I found:", "Results:").</summary>
    private static bool IsLeadIn(string line) => line.TrimEnd().EndsWith(':') && line.Length <= 120;

    /// <summary>Plain JSON for a model: non-ASCII text, quotes and apostrophes stay as they are (not \uXXXX escapes), so the
    /// cap measures what the model reads in every language.</summary>
    private static readonly System.Text.Json.JsonSerializerOptions VoiceJson =
        new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Shape(string status, string gist, List<string> facts, bool more) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["status"] = status,
            ["gist"] = gist,
            ["facts"] = facts,
            ["more_on_screen"] = more,
            ["say"] = "One sentence with the gist, at most one fact, then stop. Never read code, paths or lists aloud.",
        }, VoiceJson);

    /// <summary>The answer as plain spoken lines: code blocks, tables, links and emphasis removed; list items kept as
    /// "\u2022 text", headings as "\u00a7 text".</summary>
    internal static List<string> SpokenLines(string? answer)
    {
        var res = new List<string>();
        bool fence = false;
        foreach (var raw in (answer ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            var l = raw.Trim();
            if (l.StartsWith("```", StringComparison.Ordinal) || l.StartsWith("~~~", StringComparison.Ordinal)) { fence = !fence; continue; }
            if (fence || l.Length == 0 || l.StartsWith('|') || l.All(c => c is '-' or '=' or '*' or '_' or ' ')) continue;
            bool item = System.Text.RegularExpressions.Regex.IsMatch(l, @"^([-*+]|\d+[.)])\s+");
            bool heading = System.Text.RegularExpressions.Regex.IsMatch(l, @"^#{1,6}\s+");
            l = System.Text.RegularExpressions.Regex.Replace(l, @"^(#{1,6}\s+|>\s*|([-*+]|\d+[.)])\s+)", "");
            l = System.Text.RegularExpressions.Regex.Replace(l, @"\[([^\]]+)\]\([^)]*\)", "$1");
            l = l.Replace("**", "").Replace("__", "").Replace("`", "").Trim();
            if (l.Length > 0) res.Add(item ? ItemMark + l : heading ? HeadingMark + l : l);
        }
        return res;
    }

    private static IEnumerable<string> Sentences(string line)
    {
        var l = line.StartsWith(ItemMark, StringComparison.Ordinal) ? line[ItemMark.Length..] : line;
        // Sentence ends: . ! ? before a capital or digit in any script, and the CJK full stops (no space after them).
        foreach (var s in System.Text.RegularExpressions.Regex.Split(l, @"(?<=[.!?])\s+(?=[\p{Lu}\p{Lo}0-9])|(?<=[\u3002\uff01\uff1f])"))
            if (s.Trim().Length > 0) yield return s.Trim();
    }

    private static string Clip(string s, int max)
    {
        if (s.Length <= max) return s;
        int cut = s.LastIndexOf(' ', max - 1);
        return s[..(cut > 20 ? cut : max)].TrimEnd(',', ';', ':') + "...";
    }

    private async Task ReplyAsync(string callId, string output, CancellationToken ct)
    {
        try
        {
            await _rt.ToolResultAsync(callId, output, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _notice($"[speech] reply failed: {ex.Message}"); }
        catch (OperationCanceledException) { }
    }

    private void SetState(LiveState s)
    {
        if (_state == s) return;
        _state = s;
        _onState(s);
    }

    public async ValueTask DisposeAsync()
    {
        _agent.Answered -= OnAnswered;
        VoiceBridge.ProgressChecked -= OnProgress;
        VoiceBridge.Context -= OnContext;
        _up.Writer.TryComplete();
        _audio.Clear();
        await _rt.DisposeAsync().ConfigureAwait(false);
    }
}
