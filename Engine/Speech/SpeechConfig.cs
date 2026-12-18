using System.Text.Json.Serialization;

namespace MuxSwarm.Engine.Speech;

/// <summary>
/// Speech settings (<c>/speech</c>, config block <c>speech</c>). Absent = defaults, so existing installs are unchanged.
/// <c>/speech live</c> runs a realtime voice model as the front end and hands real work to the lead agent.
/// </summary>
public sealed class SpeechConfig
{
    /// <summary>Voice front end: <c>realtime</c> (default; a realtime speech model over the OpenAI Realtime protocol) or
    /// <c>local</c> (speech to text + a narrator chat model + text to speech, configured in <see cref="Local"/>).</summary>
    [JsonPropertyName("backend")]
    public string Backend { get; set; } = "realtime";

    /// <summary>The local pipeline (used when <see cref="Backend"/> is <c>local</c>).</summary>
    [JsonPropertyName("local")]
    public LocalSpeechConfig Local { get; set; } = new();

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

    /// <summary>Whether the mic stays open while Mux speaks, so talking interrupts it (barge-in). Absent (default) = only
    /// where echo cancellation is on: the web UI's mic (the browser cancels echo) is duplex, the terminal's raw mic is
    /// half-duplex (muted while Mux speaks), so speakers can never make Mux interrupt itself. True = always duplex (use
    /// headphones on the terminal). False = always half-duplex.</summary>
    [JsonPropertyName("duplex")]
    public bool? Duplex { get; set; }

    /// <summary>The duplex mode for a mic with (<paramref name="echoCancelled"/>) or without echo cancellation.</summary>
    internal bool DuplexFor(bool echoCancelled) => Duplex ?? echoCancelled;

    /// <summary>Slash commands the voice model may NOT run (e.g. <c>["/clear", "/qc"]</c>). Empty (default) = every command
    /// is allowed; ones that end or clear the session still need the user's spoken yes. <c>!</c> shell is never allowed by voice.</summary>
    [JsonPropertyName("blockedCommands")]
    public List<string> BlockedCommands { get; set; } = [];

    /// <summary>True (default): Mux tells the voice model when a question appears on screen or the agent finishes, so it can
    /// speak up without being asked. False: it only speaks when spoken to.</summary>
    [JsonPropertyName("progressUpdates")]
    public bool ProgressUpdates { get; set; } = true;

    /// <summary>True: before a spoken request goes to the agent, the voice asks "Ready to send, or anything to add?" so a
    /// pause mid-thought never sends half a request. Only requests for the agent (ask_agent) are held; small talk, status,
    /// stop and answers to on-screen questions are not. False (default): requests are sent as soon as they are heard;
    /// semantic turn detection (<see cref="TurnDetection"/>) already waits through pauses, and anything added later steers
    /// the running task.</summary>
    [JsonPropertyName("confirmBeforeSend")]
    public bool ConfirmBeforeSend { get; set; }

    /// <summary>How the realtime model decides the user finished: <c>semantic</c> (default; judges the words, so a pause
    /// mid-sentence does not end the turn) or <c>server</c> (silence only). Providers without semantic detection get silence.</summary>
    [JsonPropertyName("turnDetection")]
    public string TurnDetection { get; set; } = "semantic";

    /// <summary>Semantic turn detection only: how soon the model answers, <c>low</c> (waits longest), <c>medium</c>
    /// (default), <c>high</c> or <c>auto</c>.</summary>
    [JsonPropertyName("eagerness")]
    public string Eagerness { get; set; } = "medium";

    /// <summary>Input noise reduction before turn detection: <c>near_field</c> (default; headset or laptop mic),
    /// <c>far_field</c> (a room mic) or <c>off</c>.</summary>
    [JsonPropertyName("noiseReduction")]
    public string NoiseReduction { get; set; } = "near_field";

    /// <summary>Model that transcribes what the user said, so their words show on screen (e.g. <c>gpt-4o-mini-transcribe</c>,
    /// the default). Empty = no transcript.</summary>
    [JsonPropertyName("transcribeModel")]
    public string TranscribeModel { get; set; } = "gpt-4o-mini-transcribe";

    /// <summary>Most tokens in one spoken reply, a hard stop for rambling. The provider counts audio, transcript and
    /// reasoning tokens together: about 25-30 tokens per second of speech, so the default 1500 is roughly a minute. A reply
    /// cut by the cap is reported. 0 = no cap.</summary>
    [JsonPropertyName("maxReplyTokens")]
    public int MaxReplyTokens { get; set; } = 1500;

    /// <summary>Reasoning effort for realtime models that reason: <c>low</c> (default; fastest replies), <c>medium</c>,
    /// <c>high</c>, or empty (send nothing, the model's own default).</summary>
    [JsonPropertyName("reasoning")]
    public string Reasoning { get; set; } = "low";

    /// <summary>Barge-in: when the user talks over Mux, the reply is turned down at once and stopped only after this many
    /// ms of speech (or two transcribed words), so "mm-hm" or a cough does not cut it off. Default 500. 0 = stop at the first
    /// sound. A stop word ("stop", "cancel", "never mind", "Mux, stop") always stops speech at once.</summary>
    [JsonPropertyName("bargeInMs")]
    public int BargeInMs { get; set; } = 500;
}

/// <summary>
/// <c>speech.local</c>: the local voice pipeline (<c>speech.backend: "local"</c>). Every stage is the user's choice; each
/// points at an OpenAI-compatible server (local or hosted), so any engine that serves the standard routes works.
/// </summary>
public sealed class LocalSpeechConfig
{
    /// <summary>A speech server Mux runs for you (Docker): <c>speaches-cpu</c> or <c>speaches-cuda</c>, started on
    /// <c>/speech local</c> if it is not already up and shared by every Mux process. Empty = you run your own servers.</summary>
    [JsonPropertyName("server")]
    public string Server { get; set; } = "";

    /// <summary>Speech to text: base URL of a server with <c>/audio/transcriptions</c> (e.g. <c>http://127.0.0.1:8000/v1</c>).</summary>
    [JsonPropertyName("sttEndpoint")]
    public string SttEndpoint { get; set; } = "";

    /// <summary>Model name sent to the speech-to-text server (e.g. <c>whisper-1</c>, <c>Systran/faster-whisper-small</c>).</summary>
    [JsonPropertyName("sttModel")]
    public string SttModel { get; set; } = "whisper-1";

    /// <summary>Language hint for speech to text (e.g. <c>en</c>). Empty = the server detects it.</summary>
    [JsonPropertyName("language")]
    public string Language { get; set; } = "";

    /// <summary>Text to speech: base URL of a server with <c>/audio/speech</c> returning PCM (e.g. Kokoro-FastAPI, speaches).</summary>
    [JsonPropertyName("ttsEndpoint")]
    public string TtsEndpoint { get; set; } = "";

    /// <summary>Model name sent to the text-to-speech server (e.g. <c>kokoro</c>, <c>tts-1</c>).</summary>
    [JsonPropertyName("ttsModel")]
    public string TtsModel { get; set; } = "kokoro";

    /// <summary>Voice name for text to speech (e.g. <c>af_heart</c>, <c>alloy</c>). Empty = <c>speech.voice</c>.</summary>
    [JsonPropertyName("ttsVoice")]
    public string TtsVoice { get; set; } = "";

    /// <summary>Environment variable with a bearer key for the speech servers. Empty = no key (local servers).</summary>
    [JsonPropertyName("apiKeyEnvVar")]
    public string ApiKeyEnvVar { get; set; } = "";

    /// <summary>The narrator: the chat model that talks with the user and drives the voice tools. Empty = the session's
    /// lead model on the active provider. A small fast model is best (it only talks and routes; the agent does the work).</summary>
    [JsonPropertyName("narratorModel")]
    public string NarratorModel { get; set; } = "";

    /// <summary>Optional OpenAI-compatible endpoint for the narrator (e.g. a local llama.cpp or Ollama <c>/v1</c>).
    /// Empty = the active provider.</summary>
    [JsonPropertyName("narratorEndpoint")]
    public string NarratorEndpoint { get; set; } = "";

    /// <summary>Environment variable with the key for <see cref="NarratorEndpoint"/>. Empty = no key.</summary>
    [JsonPropertyName("narratorApiKeyEnvVar")]
    public string NarratorApiKeyEnvVar { get; set; } = "";

    /// <summary>Narrator reasoning effort: <c>none</c> (default; fastest replies), <c>low</c>, <c>medium</c>, <c>high</c>, or
    /// <c>default</c> (send nothing, the model's own default). The narrator only talks and routes, so none is usually right.</summary>
    [JsonPropertyName("narratorReasoning")]
    public string NarratorReasoning { get; set; } = "none";

    /// <summary>Silence (ms) that ends the user's turn. Lower = snappier, higher = fewer cut-offs mid-thought. The default
    /// leaves room for a normal pause mid-sentence.</summary>
    [JsonPropertyName("endOfTurnMs")]
    public int EndOfTurnMs { get; set; } = 1200;

    /// <summary>Mic speech threshold (normalized RMS). Raise it in a noisy room.</summary>
    [JsonPropertyName("vadThreshold")]
    public double VadThreshold { get; set; } = 0.012;

    /// <summary><paramref name="baseUrl"/> + <paramref name="route"/> (a trailing route already present is kept once).</summary>
    internal static Uri Join(Uri baseUrl, string route)
    {
        var s = baseUrl.ToString().TrimEnd('/');
        if (s.EndsWith("/" + route, StringComparison.OrdinalIgnoreCase)) return new Uri(s);
        return new Uri(s + "/" + route);
    }
}
