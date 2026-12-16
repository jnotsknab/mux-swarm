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

    /// <summary>Direct realtime endpoint (e.g. <c>https://api.openai.com/v1</c>, <c>http://127.0.0.1:8080/v1</c> for a local
    /// server). When set it wins over <see cref="Provider"/>, so voice needs no chat provider. Empty = use the provider.</summary>
    [JsonPropertyName("endpoint")]
    public string Endpoint { get; set; } = "";

    /// <summary>Environment variable holding the bearer key for <see cref="Endpoint"/>. Empty = no key (local servers).</summary>
    [JsonPropertyName("apiKeyEnvVar")]
    public string ApiKeyEnvVar { get; set; } = "";

    /// <summary>Extra headers for <see cref="Endpoint"/> (values may use <c>${ENV}</c>), e.g. Azure <c>api-key</c>.</summary>
    [JsonPropertyName("headers")]
    public Dictionary<string, string>? Headers { get; set; }

    /// <summary>True (default): the mic stays open while Mux speaks, so talking interrupts it (barge-in); best with
    /// headphones, since speakers can echo Mux back into the mic. False: the mic is muted while Mux speaks (no barge-in).</summary>
    [JsonPropertyName("duplex")]
    public bool Duplex { get; set; } = true;

    /// <summary>Slash commands the voice model may NOT run (e.g. <c>["/clear", "/qc"]</c>). Empty (default) = every command
    /// is allowed; ones that end or clear the session still need the user's spoken yes. <c>!</c> shell is never allowed by voice.</summary>
    [JsonPropertyName("blockedCommands")]
    public List<string> BlockedCommands { get; set; } = [];

    /// <summary>True (default): Mux tells the voice model when a question appears on screen or the agent finishes, so it can
    /// speak up without being asked. False: it only speaks when spoken to.</summary>
    [JsonPropertyName("progressUpdates")]
    public bool ProgressUpdates { get; set; } = true;
}
