using System.Text.Json;

namespace MuxSwarm.Engine.Acp;

/// <summary>
/// What a client gets that announces <c>clientCapabilities._meta.mux.askUser: true</c> in <c>initialize</c> (the Jobs app does).
/// Every kind of question reaches it as a <c>_mux/ask_user</c> request and is answered in the same turn, the agent has
/// <c>ask_user</c> without plan mode too, and the answer to <c>session/prompt</c> says how the turn ended. Other clients see no change.
/// </summary>
public sealed partial class AcpServer
{
    /// <summary>The connected client can answer every kind of <c>ask_user</c> question.</summary>
    internal static bool ClientAnswersQuestions { get; private set; }

    private string? _turnOutcome, _turnError;

    private static bool AnswersQuestions(JsonElement initialize)
    {
        JsonElement at = initialize;
        foreach (var key in new[] { "clientCapabilities", "_meta", "mux", "askUser" })
            if (at.ValueKind != JsonValueKind.Object || !at.TryGetProperty(key, out at)) return false;
        return at.ValueKind == JsonValueKind.True;
    }

    private void OnTurnAnswered(string goal, string text, string outcome) => _turnOutcome = outcome;

    /// <summary>
    /// <c>_mux/ask_user</c> <c>{ sessionId, toolCallId, question, type, options }</c> -> <c>{ text }</c>, <c>{ selected: [index] }</c>
    /// or <c>{ cancelled: true }</c>. A person answers, so there is no timeout. Returns what the terminal's prompt returns.
    /// </summary>
    private async Task<string> AskMuxClientAsync(string sid, string question, string type, IReadOnlyList<string> choices, string? callId)
    {
        if (type is not ("confirm" or "select" or "multi_select")) type = "text";
        if (type is "select" or "multi_select" && choices.Count == 0)
            return $"Error: '{type}' type requires at least one option in the options parameter.";
        IReadOnlyList<string> options = type == "confirm" ? ["Yes", "No"] : type == "text" ? [] : choices;
        var res = await SendRequestAsync("_mux/ask_user", new Dictionary<string, object?>
        {
            ["sessionId"] = sid, ["toolCallId"] = callId, ["question"] = question, ["type"] = type, ["options"] = options
        }, Timeout.Infinite);

        if (StrProp(res, "text") is { } text && !string.IsNullOrWhiteSpace(text))
            return type == "text" ? $"User response: {text}" : $"User entered a custom response (outside the offered options): {text}";
        List<int> picked = res.ValueKind == JsonValueKind.Object && res.TryGetProperty("selected", out var s) && s.ValueKind == JsonValueKind.Array
            ? s.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Number && i.TryGetInt32(out var n) && n >= 0 && n < options.Count)
                .Select(i => i.GetInt32()).Distinct().ToList()
            : [];
        if (picked.Count == 0)
            return type == "confirm" ? "User cancelled the prompt (no yes/no answer given)."
                : type == "text" ? "User provided no input." : "User cancelled the prompt without choosing (no option selected).";
        if (type == "confirm") return picked[0] == 0 ? "User confirmed: yes" : "User declined: no";
        return "User selected: " + string.Join(", ", (type == "select" ? picked.Take(1) : picked).Select(i => options[i]));
    }

    /// <summary>The <c>_meta</c> of a finished prompt: <c>{ mux: { outcome: ok|failed|timeout|interrupted, error? } }</c>.</summary>
    private void AddOutcome(Dictionary<string, object?> result)
    {
        if (!ClientAnswersQuestions) return;
        var mux = new Dictionary<string, object?> { ["outcome"] = _turnOutcome ?? "ok" };
        if (_turnOutcome is "failed" or "timeout" && _turnError is not null) mux["error"] = _turnError;
        result["_meta"] = new Dictionary<string, object?> { ["mux"] = mux };
    }

    /// <summary>The session loop ended (it could not start, or closed) with a prompt still open: say so instead of never answering.</summary>
    private void FailOpenPrompt(AcpInputReader reader)
    {
        if (!ReferenceEquals(reader, _reader) || Interlocked.Exchange(ref _pendingPromptId, null) is not { } id) return;
        WriteMessage(AcpProtocol.Error(id, -32002, _turnError ?? "The session ended before the prompt was answered."));
    }
}
