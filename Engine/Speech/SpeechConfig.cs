using System.Text.Json.Serialization;

namespace MuxSwarm.Engine.Speech;

/// <summary>
/// Speech settings (<c>/speech</c>, config block <c>speech</c>). Absent = defaults, so existing installs are unchanged.
/// <c>/speech live</c> runs a realtime voice model as the front end and hands real work to the lead agent.
/// </summary>
public sealed class SpeechConfig
{
    /// <summary>The mode <c>/speech on</c> starts. <c>live</c> (default) = realtime voice front end + lead agent back end.</summary>
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "live";

    /// <summary>Realtime voice model, sent as <c>?model=</c> on the realtime socket (an OpenAI Realtime protocol model,
    /// e.g. <c>gpt-realtime-2.1</c>, <c>grok-voice-latest</c>, or an Azure deployment name).</summary>
    [JsonPropertyName("model")]
    public string Model { get; set; } = "gpt-realtime-2.1";

    /// <summary>Voice name passed to the provider. Empty = the provider's default voice.</summary>
    [JsonPropertyName("voice")]
    public string Voice { get; set; } = "";

    /// <summary>Name of the <c>llmProviders</c> entry that serves the realtime socket. Empty = the active provider.
    /// The provider's endpoint, key and headers are reused (e.g. an Azure <c>api-key</c> header).</summary>
    [JsonPropertyName("provider")]
    public string Provider { get; set; } = "";

    /// <summary>True (default): the mic stays open while Mux speaks, so talking interrupts it (barge-in); best with
    /// headphones, since speakers can echo Mux back into the mic. False: the mic is muted while Mux speaks (no barge-in).</summary>
    [JsonPropertyName("duplex")]
    public bool Duplex { get; set; } = true;
}
