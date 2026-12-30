using System.Runtime.CompilerServices;

namespace MuxSwarm.Engine.Speech;

/// <summary>What a speech backend reports, independent of its wire protocol.</summary>
internal enum SpeechEventKind
{
    /// <summary>PCM16 audio of the spoken reply (<see cref="SpeechEvent.Audio"/>, <see cref="SpeechEvent.ItemId"/>).</summary>
    AudioDelta,
    /// <summary>The user started talking (turn detection on the backend side).</summary>
    SpeechStarted,
    /// <summary>The user stopped talking.</summary>
    SpeechStopped,
    /// <summary>Full text of one spoken reply (<see cref="SpeechEvent.Text"/>).</summary>
    ReplyTranscript,
    /// <summary>What the user said, as recognized (<see cref="SpeechEvent.Text"/>).</summary>
    UserTranscript,
    /// <summary>A tool call from the voice model (<see cref="SpeechEvent.CallId"/>, <see cref="SpeechEvent.Name"/>, <see cref="SpeechEvent.Arguments"/>).</summary>
    ToolCall,
    /// <summary>A backend error (<see cref="SpeechEvent.Text"/> = message, <see cref="SpeechEvent.Code"/>).</summary>
    Error,
    /// <summary>Something the user should know that is not an error (<see cref="SpeechEvent.Text"/>), e.g. a session
    /// setting the provider does not support was dropped.</summary>
    Notice,
    /// <summary>The voice started a reply (it may not be audible yet).</summary>
    ResponseStarted,
    /// <summary>The reply ended (finished, cancelled or cut).</summary>
    ResponseDone,
}

/// <summary>One backend event. Only the fields of its <see cref="Kind"/> are set.</summary>
internal sealed record SpeechEvent(SpeechEventKind Kind)
{
    public byte[]? Audio { get; init; }
    public string? ItemId { get; init; }
    public string? Text { get; init; }
    public string? Code { get; init; }
    public string? CallId { get; init; }
    public string? Name { get; init; }
    public string? Arguments { get; init; }
}

/// <summary>
/// A voice front end for <see cref="LiveSpeechSession"/>: it hears the user (mono PCM16 at <see cref="SpeechAudio.SampleRate"/>),
/// talks back, detects turns, and calls tools. The session above it owns the tools and the agent handoff, so every
/// backend gets the same behavior. Implementations: <see cref="RealtimeBackend"/> (any OpenAI Realtime compatible endpoint).
/// </summary>
internal interface ISpeechBackend : IAsyncDisposable
{
    /// <summary>Configure the voice model: instructions, voice (empty = default) and the tools it may call.</summary>
    Task StartAsync(string instructions, string? voice, CancellationToken ct);
    /// <summary>Stream mic audio up.</summary>
    Task SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct);
    /// <summary>Events until the backend closes or <paramref name="ct"/> fires. One reader at a time.</summary>
    IAsyncEnumerable<SpeechEvent> ReadEventsAsync(CancellationToken ct);
    /// <summary>Stop the reply in progress (barge-in); <paramref name="itemId"/> was heard for <paramref name="heardMs"/> ms.</summary>
    Task InterruptAsync(string? itemId, int heardMs, CancellationToken ct);
    /// <summary>Return a tool result and let the voice model respond to it.</summary>
    Task ToolResultAsync(string callId, string output, CancellationToken ct);
    /// <summary>Return a tool result WITHOUT a reply: the voice model stays silent until the user speaks again
    /// (<c>wait_for_user</c>). Backends that cannot hold back a reply fall back to <see cref="ToolResultAsync"/>.</summary>
    Task ToolResultSilentAsync(string callId, string output, CancellationToken ct) => ToolResultAsync(callId, output, ct);
    /// <summary>Tell the voice model something happened in Mux (not from the user) and let it speak if it should.</summary>
    Task NotifyAsync(string note, CancellationToken ct);
    /// <summary>Tell the voice model something happened in Mux WITHOUT a reply: it only updates what the model knows, so
    /// it can mention it when the user asks or in its next reply.</summary>
    Task ContextAsync(string note, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Audio format shared by every backend and the audio devices.</summary>
internal static class SpeechAudio
{
    /// <summary>Mono PCM16 sample rate in both directions.</summary>
    public const int SampleRate = RealtimeProtocol.SampleRate;
}

/// <summary>
/// The OpenAI Realtime protocol over one <see cref="RealtimeSession"/> socket, as an <see cref="ISpeechBackend"/>.
/// With <paramref name="cfg"/> the session asks for the optional settings in it (semantic turn detection, noise reduction,
/// input transcription, reply cap, reasoning). A provider that rejects one gets the session again without it, once per
/// field, and the session remembers that for its lifetime.
/// </summary>
internal sealed class RealtimeBackend(RealtimeSession rt, SpeechConfig? cfg = null) : ISpeechBackend
{
    private readonly HashSet<string> _dropped = new(StringComparer.Ordinal);
    private string _instructions = "";
    private string? _voice;
    private bool _confirmed;   // the provider accepted a session.update (session.updated)

    /// <summary>Optional session fields dropped because the provider rejected them.</summary>
    internal IReadOnlyCollection<string> Dropped => _dropped;

    public Task StartAsync(string instructions, string? voice, CancellationToken ct)
    {
        _instructions = instructions;
        _voice = voice;
        return SendSessionAsync(ct);
    }

    private Task SendSessionAsync(CancellationToken ct) =>
        rt.SendAsync(RealtimeProtocol.SessionUpdate(_instructions, _voice, cfg, _dropped), ct);

    public Task SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct) =>
        rt.SendAsync(RealtimeProtocol.AppendAudio(pcm.Span), ct);

    public async IAsyncEnumerable<SpeechEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var ev in rt.ReadEventsAsync(ct).ConfigureAwait(false))
        {
            if (ev.Type == "session.updated") { _confirmed = true; continue; }
            if (ev.Type == "response.created") yield return new SpeechEvent(SpeechEventKind.ResponseStarted);
            if (ev.Type == "response.done") yield return new SpeechEvent(SpeechEventKind.ResponseDone);
            if (ev.Type == "error" && await RetryWithoutAsync(ev, ct).ConfigureAwait(false) is { } note)
            {
                yield return new SpeechEvent(SpeechEventKind.Notice) { Text = note };
                continue;
            }
            if (Map(ev) is { } e) yield return e;
        }
    }

    /// <summary>Error codes a provider uses when it rejects a request field.</summary>
    internal static readonly string[] RejectionCodes = ["unknown_parameter", "invalid_value", "unsupported_value", "invalid_request_error", "invalid_type"];

    /// <summary>
    /// A rejected optional session field, while the provider has not accepted the session yet: send the session again
    /// without it and return a one-line notice. A rejection that names no optional field drops every optional field at
    /// once (the plain session every provider takes). Null for any other error, and for every error once the session
    /// was accepted, so a later unrelated error never drops a setting.
    /// </summary>
    private async Task<string?> RetryWithoutAsync(RealtimeEvent ev, CancellationToken ct)
    {
        if (cfg is null || _confirmed || !RejectionCodes.Contains(ev.ErrorCode)) return null;
        var field = RealtimeProtocol.RejectedField(ev.ErrorParam, ev.ErrorMessage);
        List<string> drop = field != null
            ? (_dropped.Contains(field) ? [] : [field])
            : RealtimeProtocol.OptionalFields.Where(f => !_dropped.Contains(f)).ToList();
        if (drop.Count == 0) return null;
        foreach (var f in drop) _dropped.Add(f);
        await SendSessionAsync(ct).ConfigureAwait(false);
        return $"the provider does not support {string.Join(", ", drop)}; continuing without it.";
    }

    public async Task InterruptAsync(string? itemId, int heardMs, CancellationToken ct)
    {
        await rt.SendAsync(RealtimeProtocol.ResponseCancel(), ct).ConfigureAwait(false);
        if (itemId != null) await rt.SendAsync(RealtimeProtocol.Truncate(itemId, heardMs), ct).ConfigureAwait(false);
    }

    public async Task ToolResultAsync(string callId, string output, CancellationToken ct)
    {
        await rt.SendAsync(RealtimeProtocol.FunctionOutput(callId, output), ct).ConfigureAwait(false);
        await rt.SendAsync(RealtimeProtocol.ResponseCreate(), ct).ConfigureAwait(false);
    }

    /// <summary>The result goes into the conversation; no <c>response.create</c>, so the model says nothing.</summary>
    public Task ToolResultSilentAsync(string callId, string output, CancellationToken ct) =>
        rt.SendAsync(RealtimeProtocol.FunctionOutput(callId, output), ct);

    public async Task NotifyAsync(string note, CancellationToken ct)
    {
        await rt.SendAsync(RealtimeProtocol.UserText(UpdatePrefix + note), ct).ConfigureAwait(false);
        await rt.SendAsync(RealtimeProtocol.ResponseCreate(), ct).ConfigureAwait(false);
    }

    /// <summary>The note goes into the conversation; no <c>response.create</c>.</summary>
    public Task ContextAsync(string note, CancellationToken ct) =>
        rt.SendAsync(RealtimeProtocol.UserText(UpdatePrefix + note), ct);

    /// <summary>Prefix of every Mux update message, so the model never takes it for the user's words.</summary>
    internal const string UpdatePrefix = "[Mux update, not from the user] ";

    /// <summary>Protocol event -> backend event; null for events the session does not use.</summary>
    internal static SpeechEvent? Map(RealtimeEvent ev) => ev.Type switch
    {
        "response.output_audio.delta" or "response.audio.delta" when ev.Audio is { Length: > 0 }
            => new SpeechEvent(SpeechEventKind.AudioDelta) { Audio = ev.Audio, ItemId = ev.ItemId },
        "input_audio_buffer.speech_started" => new SpeechEvent(SpeechEventKind.SpeechStarted) { ItemId = ev.ItemId },
        "input_audio_buffer.speech_stopped" => new SpeechEvent(SpeechEventKind.SpeechStopped) { ItemId = ev.ItemId },
        "response.output_audio_transcript.done" or "response.audio_transcript.done"
            => new SpeechEvent(SpeechEventKind.ReplyTranscript) { Text = ev.Text, ItemId = ev.ItemId },
        // A reply the provider cut at the token cap: say so, or it just stops mid-sentence with no hint why.
        "response.done" when ev.Status == "incomplete" && ev.StatusReason is "max_output_tokens" or "max_response_output_tokens"
            => new SpeechEvent(SpeechEventKind.Notice) { Text = "the reply hit speech.maxReplyTokens and was cut short; ask for the rest, or raise the cap." },
        "conversation.item.input_audio_transcription.completed" when !string.IsNullOrWhiteSpace(ev.Text)
            => new SpeechEvent(SpeechEventKind.UserTranscript) { Text = ev.Text, ItemId = ev.ItemId },
        "response.function_call_arguments.done" when ev.CallId != null
            => new SpeechEvent(SpeechEventKind.ToolCall) { CallId = ev.CallId, Name = ev.Name, Arguments = ev.Arguments },
        // A cancel with nothing to cancel is routine during barge-in.
        "error" when ev.ErrorCode is not ("response_cancel_not_active" or "cancel_not_active")
            => new SpeechEvent(SpeechEventKind.Error) { Text = ev.ErrorMessage ?? ev.ErrorCode ?? "unknown", Code = ev.ErrorCode },
        _ => null,
    };

    public ValueTask DisposeAsync() => rt.DisposeAsync();
}
