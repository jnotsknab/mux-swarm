using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

namespace MuxSwarm.Engine.Speech;

/// <summary>Speech to text for the local backend: one finished utterance (mono PCM16) in, its text out.</summary>
internal interface ISpeechToText
{
    Task<string> TranscribeAsync(byte[] pcm, int sampleRate, CancellationToken ct);
}

/// <summary>Text to speech for the local backend: one sentence in, mono PCM16 at <see cref="SpeechAudio.SampleRate"/> out.</summary>
internal interface ITextToSpeech
{
    Task<byte[]> SynthesizeAsync(string text, CancellationToken ct);
}

/// <summary>
/// The local voice front end: a cascade behind <see cref="ISpeechBackend"/>. Voice activity detection cuts the mic into
/// utterances, speech-to-text turns each into text, a lightweight <b>narrator</b> chat model (any provider, local or not)
/// decides what to say and which tools to call, and text-to-speech speaks its reply sentence by sentence as it streams.
/// The narrator, not the agent, produces everything spoken, so code and long output are summarized, never read out.
/// Every stage is the user's choice (<c>speech.local</c>).
/// </summary>
internal sealed class LocalBackend : ISpeechBackend
{
    private readonly ISpeechToText _stt;
    private readonly ITextToSpeech _tts;
    private readonly IChatClient _narrator;
    private readonly LocalSpeechConfig _cfg;
    private readonly Channel<SpeechEvent> _events = Channel.CreateUnbounded<SpeechEvent>();
    private readonly Channel<Func<CancellationToken, Task>> _work = Channel.CreateUnbounded<Func<CancellationToken, Task>>();
    private readonly List<ChatMessage> _history = [];
    private readonly object _gate = new();
    private readonly Vad _vad;
    private ChatOptions _options = new();
    private CancellationTokenSource? _reply;     // the narrator response being spoken (barge-in cancels it)
    private int _replySeq;
    private readonly List<(string CallId, string Name)> _pendingCalls = [];
    // Calls that got a "still working" placeholder result because the conversation moved on before they finished;
    // their real result arrives later as a Mux update message (id -> tool name).
    private readonly Dictionary<string, string> _deferred = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _life = new();
    private Task? _worker;

    public LocalBackend(ISpeechToText stt, ITextToSpeech tts, IChatClient narrator, LocalSpeechConfig cfg)
    {
        _stt = stt;
        _tts = tts;
        _narrator = narrator;
        _cfg = cfg;
        _vad = new Vad(cfg, SpeechAudio.SampleRate);
    }

    public Task StartAsync(string instructions, string? voice, CancellationToken ct)
    {
        _history.Add(new ChatMessage(ChatRole.System, instructions + " " + NarratorNote));
        _options = new ChatOptions
        {
            Tools = [.. ToolDeclarations()], ToolMode = ChatToolMode.Auto,
            // The narrator only talks and routes; thinking first would add seconds before every reply.
            Reasoning = string.IsNullOrWhiteSpace(_cfg.NarratorReasoning) || _cfg.NarratorReasoning.Equals("none", StringComparison.OrdinalIgnoreCase)
                ? new ReasoningOptions { Effort = ReasoningEffort.None }
                : _cfg.NarratorReasoning.Equals("default", StringComparison.OrdinalIgnoreCase) ? null
                : new ReasoningOptions { Effort = _cfg.NarratorReasoning.ToLowerInvariant() switch { "low" => ReasoningEffort.Low, "high" => ReasoningEffort.High, _ => ReasoningEffort.Medium } },
        };
        _worker = Task.Run(() => WorkAsync(_life.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <summary>Extra instruction for a text narrator (its words are spoken by a separate voice).</summary>
    internal const string NarratorNote =
        "Your replies are turned into speech by a text-to-speech voice: write exactly what should be said, as plain spoken " +
        "sentences, never markdown, lists, code or emoji, and keep them short (every extra sentence is seconds of listening). " +
        "The user's words reach you as transcribed speech and may contain recognition errors; ask if something is unclear. " +
        "When the speech was not meant for you, call wait_for_user and write no text at all: an empty reply is silence.";

    public Task SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct)
    {
        foreach (var e in _vad.Feed(pcm.Span))
        {
            switch (e.Kind)
            {
                case Vad.EventKind.Started:
                    _events.Writer.TryWrite(new SpeechEvent(SpeechEventKind.SpeechStarted));
                    break;
                case Vad.EventKind.Ended:
                    _events.Writer.TryWrite(new SpeechEvent(SpeechEventKind.SpeechStopped));
                    if (e.Pcm is { } utterance) _work.Writer.TryWrite(c => HearAsync(utterance, c));
                    break;
            }
        }
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<SpeechEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var e in _events.Reader.ReadAllAsync(ct).ConfigureAwait(false)) yield return e;
    }

    public Task InterruptAsync(string? itemId, int heardMs, CancellationToken ct)
    {
        lock (_gate) { _reply?.Cancel(); }
        return Task.CompletedTask;
    }

    public Task ToolResultAsync(string callId, string output, CancellationToken ct)
    {
        _work.Writer.TryWrite(c => ToolDoneAsync(callId, output, c));
        return Task.CompletedTask;
    }

    /// <summary>The result is recorded, but the narrator is not asked to speak (<c>wait_for_user</c>).</summary>
    public Task ToolResultSilentAsync(string callId, string output, CancellationToken ct)
    {
        _work.Writer.TryWrite(c => ToolDoneAsync(callId, output, c, respond: false));
        return Task.CompletedTask;
    }

    public Task NotifyAsync(string note, CancellationToken ct)
    {
        _work.Writer.TryWrite(c => RespondAsync(new ChatMessage(ChatRole.User, RealtimeBackend.UpdatePrefix + note), c));
        return Task.CompletedTask;
    }

    /// <summary>Kept for the narrator's next response (it rides along with the next message); nothing is spoken now.</summary>
    public Task ContextAsync(string note, CancellationToken ct)
    {
        lock (_gate) _context.Add(RealtimeBackend.UpdatePrefix + note);
        return Task.CompletedTask;
    }

    private readonly List<string> _context = [];   // context-only updates waiting for the next narrator message

    // ------------------------------------------------------------------ pipeline (one worker, in order)

    private async Task WorkAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var job in _work.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try { await job(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _events.Writer.TryWrite(new SpeechEvent(SpeechEventKind.Error) { Text = ex.Message });
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task HearAsync(byte[] pcm, CancellationToken ct)
    {
        string text = (await _stt.TranscribeAsync(pcm, SpeechAudio.SampleRate, ct).ConfigureAwait(false)).Trim();
        if (IsNoise(text)) return;
        _events.Writer.TryWrite(new SpeechEvent(SpeechEventKind.UserTranscript) { Text = text });
        if (LiveSpeechSession.IsStopWord(text))
        {
            // Handled locally by the session (speech stops at once); the narrator does not answer "stop".
            lock (_gate) _reply?.Cancel();
            return;
        }
        await RespondAsync(new ChatMessage(ChatRole.User, text), ct).ConfigureAwait(false);
    }

    private async Task ToolDoneAsync(string callId, string output, CancellationToken ct, bool respond = true)
    {
        bool last;
        string? lateName;
        lock (_gate)
        {
            if (_deferred.Remove(callId, out lateName)) last = false;
            else
            {
                _history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(callId, output)]));
                _pendingCalls.RemoveAll(p => p.CallId == callId);
                // Only long calls (ask_agent) left: do not keep the instant answer silent for minutes. Give them their
                // placeholder now and let the narrator speak; their real results arrive later as updates.
                if (_pendingCalls.Count > 0 && _pendingCalls.All(p => p.Name == RealtimeProtocol.AskAgentTool)) DeferPendingLocked();
                last = _pendingCalls.Count == 0;
            }
        }
        if (lateName is not null)
        {
            // Its slot already holds a placeholder: the real result comes in as an update the narrator can speak.
            await RespondAsync(new ChatMessage(ChatRole.User,
                $"[Mux update, not from the user] The result of your earlier {lateName} call is in: {output}"), ct).ConfigureAwait(false);
            return;
        }
        if (last && respond) await RespondAsync(null, ct).ConfigureAwait(false);   // all results in: let the narrator speak
    }

    /// <summary>Placeholder result for a call still running when a new message arrives.</summary>
    internal const string StillWorking =
        "Not finished yet: Mux is still working on this. Its result will arrive later as a [Mux update] message; do not call it again for this.";

    /// <summary>
    /// Every tool call must be followed by its result before the next message (providers reject the history otherwise).
    /// When the user speaks or Mux sends an update while calls are still running, give each one a placeholder result now
    /// and deliver the real one later as an update. Call under <see cref="_gate"/>.
    /// </summary>
    private void DeferPendingLocked()
    {
        foreach (var (id, name) in _pendingCalls)
        {
            _history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(id, StillWorking)]));
            _deferred[id] = name;
        }
        _pendingCalls.Clear();
    }

    /// <summary>One narrator response: stream its text, speak finished sentences right away, surface its tool calls.</summary>
    private async Task RespondAsync(ChatMessage? input, CancellationToken ct)
    {
        CancellationTokenSource reply;
        int seq;
        lock (_gate)
        {
            if (input != null)
            {
                if (_pendingCalls.Count > 0) DeferPendingLocked();
                foreach (var note in _context) _history.Add(new ChatMessage(ChatRole.User, note));
                _context.Clear();
                _history.Add(input);
            }
            _reply?.Cancel();
            _reply = reply = CancellationTokenSource.CreateLinkedTokenSource(ct);
            seq = ++_replySeq;
        }
        string itemId = "local-" + seq;
        var said = new StringBuilder();
        var pending = new StringBuilder();
        var calls = new List<FunctionCallContent>();
        _events.Writer.TryWrite(new SpeechEvent(SpeechEventKind.ResponseStarted));
        try
        {
            await foreach (var upd in _narrator.GetStreamingResponseAsync(Snapshot(), _options, reply.Token).ConfigureAwait(false))
            {
                foreach (var c in upd.Contents.OfType<FunctionCallContent>()) calls.Add(c);
                if (string.IsNullOrEmpty(upd.Text)) continue;
                pending.Append(upd.Text);
                foreach (var sentence in TakeSentences(pending))
                {
                    said.Append(sentence).Append(' ');
                    await SpeakAsync(itemId, sentence, reply.Token).ConfigureAwait(false);
                }
            }
            var rest = pending.ToString().Trim();
            if (rest.Length > 0) { said.Append(rest); await SpeakAsync(itemId, rest, reply.Token).ConfigureAwait(false); }
        }
        catch (OperationCanceledException) when (reply.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Barge-in: keep what was actually said so the narrator knows where it was cut.
            if (said.Length > 0) lock (_gate) _history.Add(new ChatMessage(ChatRole.Assistant, said.ToString().Trim() + " [interrupted]"));
            return;
        }
        finally
        {
            lock (_gate) { if (_reply == reply) _reply = null; }
            reply.Dispose();
            _events.Writer.TryWrite(new SpeechEvent(SpeechEventKind.ResponseDone));
        }

        var assistant = new ChatMessage(ChatRole.Assistant, []);
        if (said.Length > 0) assistant.Contents.Add(new TextContent(said.ToString().Trim()));
        foreach (var c in calls) assistant.Contents.Add(c);
        if (assistant.Contents.Count > 0) lock (_gate) _history.Add(assistant);
        if (said.Length > 0) _events.Writer.TryWrite(new SpeechEvent(SpeechEventKind.ReplyTranscript) { Text = said.ToString().Trim(), ItemId = itemId });

        if (calls.Count > 0)
        {
            lock (_gate) foreach (var c in calls) _pendingCalls.Add((c.CallId, c.Name));
            foreach (var c in calls)
                _events.Writer.TryWrite(new SpeechEvent(SpeechEventKind.ToolCall)
                {
                    CallId = c.CallId, Name = c.Name,
                    Arguments = c.Arguments is null ? "{}" : JsonSerializer.Serialize(c.Arguments),
                });
        }
    }

    private async Task SpeakAsync(string itemId, string sentence, CancellationToken ct)
    {
        var pcm = await _tts.SynthesizeAsync(sentence, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (pcm.Length > 0) _events.Writer.TryWrite(new SpeechEvent(SpeechEventKind.AudioDelta) { Audio = pcm, ItemId = itemId });
    }

    private List<ChatMessage> Snapshot()
    {
        lock (_gate)
        {
            // Keep the system prompt + the recent exchange; a voice conversation does not need a long memory.
            if (_history.Count > 41) _history.RemoveRange(1, _history.Count - 41);
            while (_history.Count > 1 && _history[1].Role == ChatRole.Tool) _history.RemoveAt(1);   // never start on an orphan result
            return [.. _history];
        }
    }

    /// <summary>Whole sentences at the front of <paramref name="buf"/> (removed from it). A long run without an end mark
    /// is cut at a comma or space so speech can start early.</summary>
    internal static List<string> TakeSentences(StringBuilder buf)
    {
        var res = new List<string>();
        while (true)
        {
            var s = buf.ToString();
            int cut = -1;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if ((ch is '.' or '!' or '?' or ';' or ':' or '\n') && (i + 1 >= s.Length || char.IsWhiteSpace(s[i + 1])) && i + 1 < s.Length)
                {
                    // "3.5" or "e.g." stay together: require a following space and at least a few characters.
                    if (i >= 3) { cut = i + 1; break; }
                }
            }
            if (cut < 0 && s.Length > 180) { cut = s.LastIndexOfAny([',', ' '], 179) + 1; if (cut <= 0) cut = 180; }
            if (cut < 0) return res;
            var sentence = s[..cut].Trim();
            buf.Remove(0, cut);
            if (sentence.Length > 0) res.Add(sentence);
        }
    }

    /// <summary>Transcripts that are only noise markers or filler are dropped (whisper-style "[BLANK_AUDIO]", "(music)").</summary>
    internal static bool IsNoise(string text)
    {
        var t = System.Text.RegularExpressions.Regex.Replace(text, @"\[[^\]]*\]|\([^)]*\)", "").Trim().Trim('.', ',', '!', '?', ' ');
        return t.Length < 2;
    }

    /// <summary>The voice tools as declarations for the narrator (it only proposes calls; the session runs them).</summary>
    internal static IEnumerable<AITool> ToolDeclarations()
    {
        foreach (var node in RealtimeProtocol.Tools())
        {
            var o = node!.AsObject();
            using var doc = JsonDocument.Parse(o["parameters"]!.ToJsonString());
            yield return AIFunctionFactory.CreateDeclaration(o["name"]!.GetValue<string>(), o["description"]!.GetValue<string>(), doc.RootElement.Clone());
        }
    }

    public async ValueTask DisposeAsync()
    {
        _life.Cancel();
        lock (_gate) _reply?.Cancel();
        _work.Writer.TryComplete();
        _events.Writer.TryComplete();
        if (_worker != null) { try { await _worker.ConfigureAwait(false); } catch { } }
        (_stt as IDisposable)?.Dispose();
        (_tts as IDisposable)?.Dispose();
        _life.Dispose();
    }

    /// <summary>
    /// Energy voice activity detection with a pre-roll (keeps word onsets) and an end-of-turn pause
    /// (<c>speech.local.endOfTurnMs</c>). Started fires after a short run of speech frames (so clicks do not barge in).
    /// </summary>
    internal sealed class Vad(LocalSpeechConfig cfg, int sampleRate)
    {
        internal enum EventKind { Started, Ended }
        internal readonly record struct Event(EventKind Kind, byte[]? Pcm);

        private const int FrameMs = 20, StartMs = 120, PreRollMs = 300, MinUtteranceMs = 250, MaxUtteranceMs = 30_000;
        private readonly int _frameBytes = sampleRate / 1000 * FrameMs * 2;
        private readonly MemoryStream _carry = new();
        private readonly MemoryStream _utt = new();
        private readonly Queue<byte[]> _pre = new();
        private bool _inSpeech, _started;
        private int _speechRunMs, _silenceMs, _voicedMs;

        public List<Event> Feed(ReadOnlySpan<byte> pcm)
        {
            var events = new List<Event>();
            _carry.Write(pcm);
            var all = _carry.ToArray();
            int off = 0;
            for (; off + _frameBytes <= all.Length; off += _frameBytes)
                Frame(all.AsSpan(off, _frameBytes).ToArray(), events);
            _carry.SetLength(0);
            _carry.Write(all, off, all.Length - off);
            return events;
        }

        private void Frame(byte[] f, List<Event> events)
        {
            bool speech = Voice.VoiceSession.FrameRms(f) > cfg.VadThreshold;
            if (!_inSpeech)
            {
                _pre.Enqueue(f);
                while (_pre.Count * FrameMs > PreRollMs) _pre.Dequeue();
                if (!speech) { _speechRunMs = 0; return; }
                _speechRunMs += FrameMs;
                if (_speechRunMs < StartMs) return;
                _inSpeech = true; _silenceMs = 0; _voicedMs = _speechRunMs;
                _utt.SetLength(0);
                foreach (var p in _pre) _utt.Write(p);
                _pre.Clear();
                if (!_started) { _started = true; events.Add(new Event(EventKind.Started, null)); }
                return;
            }
            _utt.Write(f);
            if (speech) _voicedMs += FrameMs;
            _silenceMs = speech ? 0 : _silenceMs + FrameMs;
            if (_silenceMs >= cfg.EndOfTurnMs || _utt.Length >= (long)MaxUtteranceMs * _frameBytes / FrameMs)
            {
                _inSpeech = false; _started = false; _speechRunMs = 0;
                var bytes = _utt.ToArray();
                _utt.SetLength(0);
                // Too short to be words (a cough, a click): still end the turn, but nothing to transcribe.
                events.Add(new Event(EventKind.Ended, _voicedMs >= MinUtteranceMs ? bytes : null));
            }
        }
    }
}

/// <summary>Speech to text through any OpenAI-compatible <c>/audio/transcriptions</c> server (a local whisper server,
/// speaches, faster-whisper servers, or a hosted API).</summary>
internal sealed class EndpointSpeechToText(HttpClient http, Uri endpoint, string model, string? key, string? language) : ISpeechToText, IDisposable
{
    public async Task<string> TranscribeAsync(byte[] pcm, int sampleRate, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var wav = new ByteArrayContent(Wav(pcm, sampleRate));
        wav.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(wav, "file", "speech.wav");
        form.Add(new StringContent(model), "model");
        form.Add(new StringContent("json"), "response_format");
        if (!string.IsNullOrWhiteSpace(language)) form.Add(new StringContent(language), "language");
        using var req = new HttpRequestMessage(HttpMethod.Post, LocalSpeechConfig.Join(endpoint, "audio/transcriptions")) { Content = form };
        if (!string.IsNullOrEmpty(key)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"speech-to-text: HTTP {(int)res.StatusCode} from {endpoint}");
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        }
        catch (JsonException) { return body; }   // response_format text
    }

    /// <summary>Mono PCM16 as a WAV file.</summary>
    internal static byte[] Wav(byte[] pcm, int rate)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(36 + pcm.Length); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(pcm.Length); w.Write(pcm);
        w.Flush();
        return ms.ToArray();
    }

    public void Dispose() => http.Dispose();
}

/// <summary>Text to speech through any OpenAI-compatible <c>/audio/speech</c> server (Kokoro-FastAPI, speaches, a Piper
/// server, or a hosted API), asking for raw PCM16 at 24 kHz.</summary>
internal sealed class EndpointTextToSpeech(HttpClient http, Uri endpoint, string model, string voice, string? key) : ITextToSpeech, IDisposable
{
    public async Task<byte[]> SynthesizeAsync(string text, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(new { model, input = text, voice, response_format = "pcm" });
        using var req = new HttpRequestMessage(HttpMethod.Post, LocalSpeechConfig.Join(endpoint, "audio/speech"))
        { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (!string.IsNullOrEmpty(key)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"text-to-speech: HTTP {(int)res.StatusCode} from {endpoint}");
        var bytes = await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return StripWavHeader(bytes);
    }

    /// <summary>Some servers wrap PCM in a WAV header even for <c>pcm</c>; drop it.</summary>
    internal static byte[] StripWavHeader(byte[] b)
    {
        if (b.Length < 44 || b[0] != 'R' || b[1] != 'I' || b[2] != 'F' || b[3] != 'F') return b;
        for (int i = 12; i + 8 <= b.Length;)
        {
            int size = BitConverter.ToInt32(b, i + 4);
            if (b[i] == 'd' && b[i + 1] == 'a' && b[i + 2] == 't' && b[i + 3] == 'a') return b[(i + 8)..];
            i += 8 + Math.Max(0, size);
        }
        return b;
    }

    public void Dispose() => http.Dispose();
}
