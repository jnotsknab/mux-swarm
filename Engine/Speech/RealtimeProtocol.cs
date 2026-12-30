using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MuxSwarm.Engine.Speech;

/// <summary>One parsed server event from an OpenAI Realtime protocol socket. Only the fields Mux uses are kept.</summary>
internal sealed record RealtimeEvent(string Type)
{
    /// <summary>Decoded PCM16 audio for an output audio delta.</summary>
    public byte[]? Audio { get; init; }
    /// <summary>Transcript text (delta or full) for transcript events.</summary>
    public string? Text { get; init; }
    /// <summary>Conversation item the event belongs to (audio deltas, speech_started).</summary>
    public string? ItemId { get; init; }
    /// <summary>Function call id / name / JSON arguments for a completed function call.</summary>
    public string? CallId { get; init; }
    public string? Name { get; init; }
    public string? Arguments { get; init; }
    /// <summary>Error message and code for <c>error</c> events.</summary>
    public string? ErrorMessage { get; init; }
    public string? ErrorCode { get; init; }
    /// <summary>The request field an <c>error</c> is about, when the provider names it (<c>error.param</c>).</summary>
    public string? ErrorParam { get; init; }
    /// <summary>For <c>response.done</c>: the response status (<c>completed</c>, <c>incomplete</c>, <c>cancelled</c>...) and,
    /// when not completed, its reason (e.g. <c>max_output_tokens</c>).</summary>
    public string? Status { get; init; }
    public string? StatusReason { get; init; }
}

/// <summary>
/// The OpenAI Realtime protocol (GA event names) as plain JSON builders and a parser. Any compatible provider works:
/// OpenAI direct or via CLIProxyAPI, xAI, Azure. Payloads stay on the common subset those providers document.
/// Audio is mono PCM16 at <see cref="SampleRate"/> in both directions.
/// </summary>
internal static class RealtimeProtocol
{
    /// <summary>Sample rate of the PCM16 audio sent and requested (the protocol default).</summary>
    public const int SampleRate = 24000;

    /// <summary>Name of the single function the voice model calls to hand work to the Mux agent.</summary>
    public const string AskAgentTool = "ask_agent";

    /// <summary>
    /// Realtime socket URI for an OpenAI-compatible endpoint: <c>http(s)://host/base</c> becomes
    /// <c>ws(s)://host/base/realtime?model=&lt;model&gt;</c>. A trailing <c>/chat/completions</c>, <c>/responses</c>,
    /// <c>/completions</c> or <c>/realtime</c> is dropped first. Throws <see cref="ArgumentException"/> for a bad endpoint.
    /// </summary>
    public static Uri BuildSocketUri(string endpoint, string model)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) throw new ArgumentException("The provider has no endpoint.");
        if (string.IsNullOrWhiteSpace(model)) throw new ArgumentException("speech.model is empty.");
        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri))
            throw new ArgumentException($"The provider endpoint '{endpoint}' is not a valid URL.");
        string scheme = uri.Scheme.ToLowerInvariant() switch
        {
            "http" or "ws" => "ws",
            "https" or "wss" => "wss",
            _ => throw new ArgumentException($"The provider endpoint '{endpoint}' must be http(s)."),
        };
        var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        string[][] tails = [["chat", "completions"], ["responses"], ["completions"], ["realtime"]];
        foreach (var tail in tails)
        {
            if (segs.Count >= tail.Length
                && segs.Skip(segs.Count - tail.Length).Zip(tail).All(p => p.First.Equals(p.Second, StringComparison.OrdinalIgnoreCase)))
            {
                segs.RemoveRange(segs.Count - tail.Length, tail.Length);
                break;
            }
        }
        segs.Add("realtime");
        var b = new UriBuilder(uri)
        {
            Scheme = scheme,
            Port = uri.IsDefaultPort ? -1 : uri.Port,
            Path = "/" + string.Join('/', segs),
            Query = "model=" + Uri.EscapeDataString(model.Trim()),
            Fragment = "",
        };
        return b.Uri;
    }

    /// <summary>Optional session fields (see <see cref="SessionUpdate"/>), named so a provider that rejects one can get
    /// the session again without it: semantic turn detection (falls back to silence), input noise reduction, input
    /// transcription, the reply token cap and reasoning effort.</summary>
    public const string SemanticVadField = "semantic_vad", NoiseReductionField = "noise_reduction", TranscriptionField = "transcription",
        MaxOutputTokensField = "max_output_tokens", ReasoningField = "reasoning";

    /// <summary>Every optional field, in the order a rejection is matched against the error's <c>param</c>.</summary>
    public static readonly string[] OptionalFields = [SemanticVadField, NoiseReductionField, TranscriptionField, MaxOutputTokensField, ReasoningField];

    /// <summary>
    /// <c>session.update</c> for a voice front end: audio in/out (PCM16 24 kHz), turn detection that answers and lets the
    /// user interrupt, the given instructions, optional voice, and the voice tools. With <paramref name="cfg"/> the
    /// optional fields it asks for are added (semantic turn detection, noise reduction, input transcription, reply cap,
    /// reasoning), except those in <paramref name="drop"/> (the provider rejected them). Without it: silence detection only.
    /// </summary>
    public static string SessionUpdate(string instructions, string? voice, SpeechConfig? cfg = null, IReadOnlySet<string>? drop = null)
    {
        bool Want(string field) => cfg != null && (drop == null || !drop.Contains(field));
        var output = new JsonObject { ["format"] = Pcm() };
        if (!string.IsNullOrWhiteSpace(voice)) output["voice"] = voice.Trim();
        var turn = new JsonObject { ["type"] = "server_vad" };
        if (Want(SemanticVadField) && !string.Equals(cfg!.TurnDetection?.Trim(), "server", StringComparison.OrdinalIgnoreCase))
        {
            turn["type"] = "semantic_vad";
            turn["eagerness"] = string.IsNullOrWhiteSpace(cfg.Eagerness) ? "medium" : cfg.Eagerness.Trim().ToLowerInvariant();
        }
        turn["create_response"] = true;
        // With a barge-in window Mux decides when the user really interrupted (and cancels then); the server must not
        // cancel the reply on the first sound.
        turn["interrupt_response"] = cfg is null || cfg.BargeInMs <= 0;
        var input = new JsonObject { ["format"] = Pcm(), ["turn_detection"] = turn };
        if (Want(NoiseReductionField) && cfg!.NoiseReduction?.Trim().ToLowerInvariant() is { Length: > 0 } nr && nr != "off")
            input["noise_reduction"] = new JsonObject { ["type"] = nr };
        if (Want(TranscriptionField) && !string.IsNullOrWhiteSpace(cfg!.TranscribeModel))
            input["transcription"] = new JsonObject { ["model"] = cfg.TranscribeModel.Trim() };
        var session = new JsonObject
        {
            ["type"] = "realtime",
            ["instructions"] = instructions,
            ["output_modalities"] = new JsonArray("audio"),
            ["audio"] = new JsonObject { ["input"] = input, ["output"] = output },
            ["tools"] = Tools(),
            ["tool_choice"] = "auto",
        };
        if (Want(MaxOutputTokensField) && cfg!.MaxReplyTokens > 0) session["max_output_tokens"] = cfg.MaxReplyTokens;
        if (Want(ReasoningField) && !string.IsNullOrWhiteSpace(cfg!.Reasoning))
            session["reasoning"] = new JsonObject { ["effort"] = cfg.Reasoning.Trim().ToLowerInvariant() };
        return Event("session.update", new JsonObject { ["session"] = session });

        static JsonObject Pcm() => new() { ["type"] = "audio/pcm", ["rate"] = SampleRate };
    }

    /// <summary>
    /// The optional session field a provider error is about, from its <c>param</c> (e.g.
    /// <c>session.audio.input.noise_reduction</c>) or, failing that, its message; null when neither names one.
    /// </summary>
    public static string? RejectedField(string? param, string? message)
    {
        foreach (var text in new[] { param, message })
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            var t = text.ToLowerInvariant();
            if (t.Contains("semantic_vad") || t.Contains("eagerness") || t.Contains("turn_detection")) return SemanticVadField;
            if (t.Contains("noise_reduction")) return NoiseReductionField;
            if (t.Contains("transcription")) return TranscriptionField;
            if (t.Contains("max_output_tokens") || t.Contains("max_response_output_tokens")) return MaxOutputTokensField;
            if (t.Contains("reasoning")) return ReasoningField;
        }
        return null;
    }

    /// <summary>Tool names besides <see cref="AskAgentTool"/>: the voice-control surface.</summary>
    public const string StatusTool = "mux_status", AnswerTool = "answer_prompt", SteerTool = "steer", StopTool = "stop", CommandTool = "run_command",
        PanelTool = "panel_keys", WaitTool = "wait_for_user";

    /// <summary>
    /// The voice model's tools: <c>ask_agent</c> (real work), and voice control so Mux can be run without a keyboard:
    /// <c>mux_status</c>, <c>answer_prompt</c>, <c>steer</c>, <c>stop</c>, <c>run_command</c>, <c>panel_keys</c>; and
    /// <c>wait_for_user</c>, the no-op that lets the model stay silent when the speech was not meant for it.
    /// </summary>
    public static JsonArray Tools() => new(
        Fn(AskAgentTool, "Hand the user's request to the Mux agent, which can use tools, files, the web and memory. " +
                         "Use it for every task or question beyond small talk. Pass the request in the user's words, with any detail they gave. " +
                         "If the result says the request is held for confirmation, ask the user exactly that question and call ask_agent " +
                         "again with confirmed true once they say send (put anything they added into the request).",
            ("request", "string", "What the user wants, complete and self-contained."),
            ("confirmed", "boolean", "True only after the user said to send it (when Mux asked to confirm first).")),
        Fn(StatusTool, "What Mux is doing now: the agent, whether it is working and on what, its recent tools, any question waiting on screen, " +
                       "and the text of an open panel (/resume, /history, /setmodel, /settings...). Use it when the user asks what is going on or what is on screen."),
        Fn(AnswerTool, "Answer the question waiting on screen with the user's choice: an option number or its words, yes or no, several options for a multi-choice question, free text for a text question, or cancel. Read the question and options to the user first if they have not heard them.",
            ("answer", "string", "The user's answer.")),
        Fn(SteerTool, "Add an instruction to the task the agent is working on right now, without stopping it.",
            ("text", "string", "The instruction.")),
        Fn(StopTool, "Stop the task the agent is working on (like pressing Escape)."),
        Fn(CommandTool, "Run a Mux slash command for the user, e.g. /agent CodeAgent, /status, /setmodel, /plan, /resume, /compact, /speech off. " +
                        "Commands that end the session or drop its history (/qc, /wipe, /undo, /detach...) need the user's spoken yes first: ask, then call again with confirmed true.",
            ("command", "string", "The full command line, starting with /."), ("confirmed", "boolean", "True only after the user confirmed out loud.")),
        Fn(PanelTool, "Press keys in the panel open on screen (for example the /resume or /history list, /setmodel, /settings, /theme), the way " +
                      "the user would with the keyboard: up, down, left, right, enter, escape, tab, space, backspace, home, end, pageup, " +
                      "pagedown, delete; \"down x3\" repeats; \"type:some words\" types into a search box. Check mux_status afterwards to read the panel.",
            ("keys", "string", "Keys in order, separated by spaces; typed text runs to the next comma; a call ends as soon as the panel closes or changes, e.g. \"down x2 enter\" or \"type:release notes, enter\".")),
        Fn(WaitTool, "Call this when the latest audio does not need a spoken response: silence, background noise, TV or music, a side " +
                     "conversation, the user thinking aloud, or speech not addressed to you. You say nothing and wait for the user."));

    private static JsonObject Fn(string name, string description, params (string Name, string Type, string Description)[] args)
    {
        var props = new JsonObject();
        foreach (var a in args) props[a.Name] = new JsonObject { ["type"] = a.Type, ["description"] = a.Description };
        var required = new JsonArray();
        foreach (var a in args) if (a.Type == "string") required.Add(a.Name);
        return new JsonObject
        {
            ["type"] = "function",
            ["name"] = name,
            ["description"] = description,
            ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = required },
        };
    }

    /// <summary>A string argument of a tool call's JSON arguments, or "" when absent.</summary>
    public static string Arg(string? arguments, string name)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return "";
        try
        {
            using var doc = JsonDocument.Parse(arguments);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var v))
                return v.ValueKind switch { JsonValueKind.String => v.GetString()!.Trim(), JsonValueKind.True => "true", JsonValueKind.False => "false", _ => v.ToString() };
        }
        catch (JsonException) { }
        return "";
    }

    /// <summary><c>input_audio_buffer.append</c> with base64 PCM16.</summary>
    public static string AppendAudio(ReadOnlySpan<byte> pcm) =>
        Event("input_audio_buffer.append", new JsonObject { ["audio"] = Convert.ToBase64String(pcm) });

    /// <summary>A user text message (<c>conversation.item.create</c>); follow with <see cref="ResponseCreate"/> to get a reply.</summary>
    public static string UserText(string text) =>
        Event("conversation.item.create", new JsonObject
        {
            ["item"] = new JsonObject
            {
                ["type"] = "message",
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = text }),
            },
        });

    /// <summary>The result of a function call (<c>conversation.item.create</c> / <c>function_call_output</c>).</summary>
    public static string FunctionOutput(string callId, string output) =>
        Event("conversation.item.create", new JsonObject
        {
            ["item"] = new JsonObject { ["type"] = "function_call_output", ["call_id"] = callId, ["output"] = output },
        });

    /// <summary><c>response.create</c>: ask the model to respond now.</summary>
    public static string ResponseCreate() => Event("response.create", null);

    /// <summary><c>response.cancel</c>: stop the response in progress.</summary>
    public static string ResponseCancel() => Event("response.cancel", null);

    /// <summary><c>conversation.item.truncate</c>: tell the model the user heard only the first <paramref name="audioEndMs"/> ms.</summary>
    public static string Truncate(string itemId, int audioEndMs) =>
        Event("conversation.item.truncate", new JsonObject
        {
            ["item_id"] = itemId,
            ["content_index"] = 0,
            ["audio_end_ms"] = Math.Max(0, audioEndMs),
        });

    private static string Event(string type, JsonObject? body)
    {
        var o = new JsonObject { ["type"] = type };
        if (body != null)
            foreach (var kv in body.ToList()) { body.Remove(kv.Key); o[kv.Key] = kv.Value; }
        return o.ToJsonString();
    }

    /// <summary>Parse one server event. Unknown types come back with only <see cref="RealtimeEvent.Type"/> set;
    /// malformed JSON returns null.</summary>
    public static RealtimeEvent? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            string type = Str(r, "type") ?? "";
            return type switch
            {
                "response.output_audio.delta" or "response.audio.delta" => new RealtimeEvent(type)
                {
                    Audio = Str(r, "delta") is { } b64 ? Convert.FromBase64String(b64) : [],
                    ItemId = Str(r, "item_id"),
                },
                "response.output_audio_transcript.delta" or "response.audio_transcript.delta"
                    => new RealtimeEvent(type) { Text = Str(r, "delta"), ItemId = Str(r, "item_id") },
                "response.output_audio_transcript.done" or "response.audio_transcript.done"
                    => new RealtimeEvent(type) { Text = Str(r, "transcript"), ItemId = Str(r, "item_id") },
                "conversation.item.input_audio_transcription.completed"
                    => new RealtimeEvent(type) { Text = Str(r, "transcript"), ItemId = Str(r, "item_id") },
                "input_audio_buffer.speech_started" or "input_audio_buffer.speech_stopped"
                    => new RealtimeEvent(type) { ItemId = Str(r, "item_id") },
                "response.function_call_arguments.done" => new RealtimeEvent(type)
                {
                    CallId = Str(r, "call_id"),
                    Name = Str(r, "name"),
                    Arguments = Str(r, "arguments"),
                    ItemId = Str(r, "item_id"),
                },
                "response.done" when r.TryGetProperty("response", out var resp) => new RealtimeEvent(type)
                {
                    Status = Str(resp, "status"),
                    StatusReason = resp.TryGetProperty("status_details", out var sd) ? Str(sd, "reason") : null,
                },
                "error" => new RealtimeEvent(type)
                {
                    ErrorMessage = r.TryGetProperty("error", out var e) ? Str(e, "message") : Str(r, "message"),
                    ErrorCode = r.TryGetProperty("error", out var e2) ? Str(e2, "code") : null,
                    ErrorParam = r.TryGetProperty("error", out var e3) ? Str(e3, "param") : null,
                },
                _ => new RealtimeEvent(type),
            };
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return null;
        }

        static string? Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>The <c>request</c> argument of an <see cref="AskAgentTool"/> call; the raw arguments when they are not JSON.</summary>
    public static string AskAgentRequest(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return "";
        try
        {
            using var doc = JsonDocument.Parse(arguments);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("request", out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString()!.Trim();
        }
        catch (JsonException) { }
        return arguments.Trim();
    }

    /// <summary>User-facing message for a realtime connect failure, naming the ways to get a realtime-capable provider.</summary>
    public static string DescribeConnectFailure(string providerName, HttpStatusCode? status, string? detail)
    {
        string why = status switch
        {
            HttpStatusCode.NotFound or HttpStatusCode.NotImplemented or HttpStatusCode.MethodNotAllowed
                => "it has no realtime endpoint",
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "the key was rejected",
            null or 0 => string.IsNullOrWhiteSpace(detail) ? "the connection failed" : detail.Trim(),
            _ => $"HTTP {(int)status}",
        };
        return $"Realtime voice is not available from '{providerName}' ({why}). " +
               "Point speech.endpoint (or speech.provider) at any server that speaks the OpenAI Realtime API: " +
               "OpenAI, Azure OpenAI, xAI, OpenRouter, LiteLLM, a local llama-server or speaches, " +
               "or the CLIProxyAPI sidecar (/proxy update for version 8+ with a Codex login).";
    }
}
