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
}

/// <summary>
/// One realtime voice conversation: configures the session, streams the mic up (dropped while Mux speaks unless
/// <c>duplex</c>), plays the voice reply, cuts playback when the user talks over it (barge-in), and hands every
/// <c>ask_agent</c> call to the lead agent, returning its answer as the function result so the voice model speaks it.
/// </summary>
internal sealed class LiveSpeechSession : IAsyncDisposable
{
    /// <summary>Longest agent answer handed back to the voice model; the full text stays on screen.</summary>
    internal const int MaxAnswerChars = 4000;
    /// <summary>Mic stays muted this long after Mux stops speaking (half-duplex echo tail, <c>duplex: false</c>).</summary>
    internal const int EchoTailMs = 300;

    private readonly RealtimeSession _rt;
    private readonly IAudioOut _audio;
    private readonly ILiveAgent _agent;
    private readonly bool _duplex;
    private readonly Action<string> _notice;
    private readonly Action<LiveState> _onState;
    private readonly Channel<byte[]> _up = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly object _gate = new();
    private string? _pendingCallId;   // the ask_agent call waiting for the agent's answer
    private string? _pendingRequest;  // its request text, matched against the turn's goal
    private bool _userSpeaking;
    private volatile LiveState _state = LiveState.Connecting;

    public LiveSpeechSession(RealtimeSession rt, IAudioOut audio, ILiveAgent agent, bool duplex,
        Action<string> notice, Action<LiveState>? onState = null)
    {
        _rt = rt;
        _audio = audio;
        _agent = agent;
        _duplex = duplex;
        _notice = notice;
        _onState = onState ?? (_ => { });
        _agent.Answered += OnAnswered;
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

    /// <summary>Instructions for the voice model.</summary>
    internal static string Instructions(string agentName) =>
        $"You are the voice of Mux, an AI agent, talking with the user out loud. The work is done by the Mux agent \"{agentName}\", " +
        "which has tools, files, the web and memory. Keep every reply short and natural to hear: one to three sentences, " +
        "no lists, no markdown, no code, no URLs read out. For anything beyond small talk, call ask_agent with the user's full request " +
        "and say only a few words first (for example \"On it.\"). Never answer such requests yourself or claim you did something. " +
        "When ask_agent returns, tell the user the gist in plain speech and mention that the details are on screen. " +
        "If the answer says Mux is waiting for a choice on screen, ask the user to look at the screen.";

    /// <summary>Send the session setup and pump server events until the socket closes or <paramref name="ct"/> fires.</summary>
    public async Task RunAsync(string agentName, string? voice, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await _rt.SendAsync(RealtimeProtocol.SessionUpdate(Instructions(agentName), voice), ct).ConfigureAwait(false);
        var sender = Task.Run(() => PumpUpAsync(linked.Token), CancellationToken.None);
        SetState(LiveState.Listening);
        try
        {
            await foreach (var ev in _rt.ReadEventsAsync(linked.Token).ConfigureAwait(false))
                await HandleAsync(ev, linked.Token).ConfigureAwait(false);
        }
        finally
        {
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
                await _rt.SendAsync(RealtimeProtocol.AppendAudio(pcm), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _notice($"[speech] sending audio failed: {ex.Message}"); }
    }

    internal async Task HandleAsync(RealtimeEvent ev, CancellationToken ct)
    {
        switch (ev.Type)
        {
            case "response.output_audio.delta" or "response.audio.delta":
                if (ev.Audio is { Length: > 0 } && !_userSpeaking) _audio.Write(ev.ItemId, ev.Audio);
                break;

            case "input_audio_buffer.speech_started":
                _userSpeaking = true;
                SetState(LiveState.Hearing);
                if (_audio.IsPlaying())
                {
                    // Barge-in: stop playback now and tell the model how much the user actually heard.
                    string? item = _audio.CurrentItemId;
                    int heard = _audio.PlayedMs;
                    _audio.Clear();
                    await _rt.SendAsync(RealtimeProtocol.ResponseCancel(), ct).ConfigureAwait(false);
                    if (item != null) await _rt.SendAsync(RealtimeProtocol.Truncate(item, heard), ct).ConfigureAwait(false);
                }
                break;

            case "input_audio_buffer.speech_stopped":
                _userSpeaking = false;
                SetState(AwaitingAgent ? LiveState.Working : LiveState.Listening);
                break;

            case "response.output_audio_transcript.done" or "response.audio_transcript.done":
                if (!string.IsNullOrWhiteSpace(ev.Text)) _notice($"[speech] Mux: {ev.Text.Trim()}");
                break;

            case "response.function_call_arguments.done" when ev.Name == RealtimeProtocol.AskAgentTool && ev.CallId is { } callId:
                await AskAgentAsync(callId, RealtimeProtocol.AskAgentRequest(ev.Arguments), ct).ConfigureAwait(false);
                break;

            case "response.function_call_arguments.done" when ev.CallId is { } other:
                await ReplyAsync(other, $"Unknown tool '{ev.Name}'. Use {RealtimeProtocol.AskAgentTool}.", ct).ConfigureAwait(false);
                break;

            case "error":
                // A cancel with nothing to cancel is routine during barge-in; everything else is worth showing.
                if (ev.ErrorCode is not ("response_cancel_not_active" or "cancel_not_active"))
                    _notice($"[speech] provider error: {ev.ErrorMessage ?? ev.ErrorCode ?? "unknown"}");
                break;
        }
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
        lock (_gate)
        {
            // A typed turn that ends first is not the spoken request's answer (a steered request has no own turn: any goal).
            if (_pendingCallId == null) return;
            if (_pendingRequest != null && !string.Equals(goal?.Trim(), _pendingRequest, StringComparison.Ordinal)) return;
            callId = _pendingCallId;
            _pendingCallId = null;
            _pendingRequest = null;
        }
        SetState(LiveState.Listening);
        _ = ReplyAsync(callId, AnswerForVoice(answer, outcome), CancellationToken.None);
    }

    /// <summary>The function result for an agent answer: capped, with a note when cut or when the turn did not finish.</summary>
    internal static string AnswerForVoice(string answer, string outcome)
    {
        if (outcome != "ok")
            return outcome == "interrupted"
                ? "The task was stopped before it finished."
                : $"The task ended without an answer ({outcome}). Details are on screen.";
        var a = (answer ?? "").Trim();
        if (a.Length == 0) return "Mux finished but gave no text answer. Details are on screen.";
        if (a.Length <= MaxAnswerChars) return a;
        return a[..MaxAnswerChars] + "\n[Answer cut for speech; the full answer is on screen.]";
    }

    private async Task ReplyAsync(string callId, string output, CancellationToken ct)
    {
        try
        {
            await _rt.SendAsync(RealtimeProtocol.FunctionOutput(callId, output), ct).ConfigureAwait(false);
            await _rt.SendAsync(RealtimeProtocol.ResponseCreate(), ct).ConfigureAwait(false);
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
        _up.Writer.TryComplete();
        _audio.Clear();
        await _rt.DisposeAsync().ConfigureAwait(false);
    }
}
