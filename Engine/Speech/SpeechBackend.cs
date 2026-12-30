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
    /// <summary>Tell the voice model something happened in Mux (not from the user) and let it speak if it should.</summary>
    Task NotifyAsync(string note, CancellationToken ct);
}

/// <summary>Audio format shared by every backend and the audio devices.</summary>
internal static class SpeechAudio
{
    /// <summary>Mono PCM16 sample rate in both directions.</summary>
    public const int SampleRate = RealtimeProtocol.SampleRate;
}

/// <summary>The OpenAI Realtime protocol over one <see cref="RealtimeSession"/> socket, as an <see cref="ISpeechBackend"/>.</summary>
internal sealed class RealtimeBackend(RealtimeSession rt) : ISpeechBackend
{
    public Task StartAsync(string instructions, string? voice, CancellationToken ct) =>
        rt.SendAsync(RealtimeProtocol.SessionUpdate(instructions, voice), ct);

    public Task SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct) =>
        rt.SendAsync(RealtimeProtocol.AppendAudio(pcm.Span), ct);

    public async IAsyncEnumerable<SpeechEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var ev in rt.ReadEventsAsync(ct).ConfigureAwait(false))
            if (Map(ev) is { } e) yield return e;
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

    public async Task NotifyAsync(string note, CancellationToken ct)
    {
        await rt.SendAsync(RealtimeProtocol.UserText("[Mux update, not from the user] " + note), ct).ConfigureAwait(false);
        await rt.SendAsync(RealtimeProtocol.ResponseCreate(), ct).ConfigureAwait(false);
    }

    /// <summary>Protocol event -> backend event; null for events the session does not use.</summary>
    internal static SpeechEvent? Map(RealtimeEvent ev) => ev.Type switch
    {
        "response.output_audio.delta" or "response.audio.delta" when ev.Audio is { Length: > 0 }
            => new SpeechEvent(SpeechEventKind.AudioDelta) { Audio = ev.Audio, ItemId = ev.ItemId },
        "input_audio_buffer.speech_started" => new SpeechEvent(SpeechEventKind.SpeechStarted) { ItemId = ev.ItemId },
        "input_audio_buffer.speech_stopped" => new SpeechEvent(SpeechEventKind.SpeechStopped) { ItemId = ev.ItemId },
        "response.output_audio_transcript.done" or "response.audio_transcript.done"
            => new SpeechEvent(SpeechEventKind.ReplyTranscript) { Text = ev.Text, ItemId = ev.ItemId },
        "response.function_call_arguments.done" when ev.CallId != null
            => new SpeechEvent(SpeechEventKind.ToolCall) { CallId = ev.CallId, Name = ev.Name, Arguments = ev.Arguments },
        // A cancel with nothing to cancel is routine during barge-in.
        "error" when ev.ErrorCode is not ("response_cancel_not_active" or "cancel_not_active")
            => new SpeechEvent(SpeechEventKind.Error) { Text = ev.ErrorMessage ?? ev.ErrorCode ?? "unknown", Code = ev.ErrorCode },
        _ => null,
    };

    public ValueTask DisposeAsync() => rt.DisposeAsync();
}
