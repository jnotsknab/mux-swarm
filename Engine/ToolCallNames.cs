using Microsoft.Extensions.AI;

namespace MuxSwarm.Engine;

/// <summary>
/// Pairs each streamed tool result with the call that produced it. One model step can request
/// several tools at once, and their results stream back only after every call has been seen, so
/// the most recent call's name is the wrong label for all but the last result. Keyed by the
/// provider's call id; a result without a known id falls back to the most recent call's name.
/// One instance per tool loop (not thread-safe).
/// </summary>
internal sealed class ToolCallNames
{
    private readonly Dictionary<string, string> _byId = new(StringComparer.Ordinal);
    private string? _last;

    /// <summary>Remember a call's name under its call id.</summary>
    public void Remember(FunctionCallContent call)
    {
        _last = call.Name;
        if (string.IsNullOrEmpty(call.CallId)) return;
        if (_byId.Count > 1000) _byId.Clear();   // calls whose result never arrived
        _byId[call.CallId] = call.Name;
    }

    /// <summary>The name of the call with <paramref name="callId"/> (consumed), else the most recent call's name, else "unknown".</summary>
    public string NameFor(string? callId)
        => !string.IsNullOrEmpty(callId) && _byId.Remove(callId, out var name) ? name : _last ?? "unknown";
}
