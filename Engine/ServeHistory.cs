using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MuxSwarm.Engine;

/// <summary>
/// The events of a serve process kept for a page that (re)loads. Consecutive streamed chunks are joined into one
/// event and transient status events are dropped, so a long conversation stays small. The oldest events go first
/// once <see cref="MaxChars"/> is passed. Not thread safe: the caller locks it.
/// </summary>
internal sealed class ServeHistory(int maxChars = ServeHistory.MaxChars)
{
    internal const int MaxChars = 12_000_000;

    private readonly LinkedList<string> _lines = new();
    private long _size;

    // The open run of streamed chunks, written out when anything else arrives.
    private readonly StringBuilder _text = new();
    private string? _agent, _origin, _lane, _run;
    private bool _reasoning;

    public void Add(string line)
    {
        if (line.StartsWith("{\"type\":\"thinking_", StringComparison.Ordinal)) return;
        // A panel may send a new view every second, which would push the conversation out. A page asks for the open panels itself.
        if (line.StartsWith("{\"type\":\"ext_panel\"", StringComparison.Ordinal)) return;
        if (line.StartsWith("{\"type\":\"stream\"", StringComparison.Ordinal) && TryChunk(line, out var text, out var agent, out var reasoning, out var origin, out var lane, out var run))
        {
            if (_text.Length > 0 && (agent != _agent || reasoning != _reasoning || origin != _origin || lane != _lane || run != _run)) Flush();
            _agent = agent;
            _reasoning = reasoning;
            _origin = origin;
            _lane = lane;
            _run = run;
            _text.Append(text);
            if (_text.Length > 200_000) Flush();
            return;
        }
        Flush();
        Append(line);
    }

    public string Snapshot()
    {
        Flush();
        var all = new StringBuilder();
        foreach (var line in _lines) all.Append(line).Append('\n');
        return all.ToString();
    }

    private static bool TryChunk(string line, out string text, out string? agent, out bool reasoning, out string? origin, out string? lane, out string? run)
    {
        text = "";
        agent = origin = lane = run = null;
        reasoning = false;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            string? Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            text = Str("text") ?? "";
            agent = Str("agent");
            // Whose run the text belongs to (a daemon job, a sub-agent): without it a reload puts it into the conversation.
            origin = Str("origin");
            lane = Str("lane");
            run = Str("run");
            reasoning = root.TryGetProperty("reasoning", out var r) && r.ValueKind == JsonValueKind.True;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private void Flush()
    {
        if (_text.Length == 0) return;
        var node = new JsonObject { ["type"] = "stream", ["text"] = _text.ToString() };
        if (_agent is not null) node["agent"] = _agent;
        if (_reasoning) node["reasoning"] = true;
        if (_origin is not null) node["origin"] = _origin;
        if (_lane is not null) node["lane"] = _lane;
        if (_run is not null) node["run"] = _run;
        _text.Clear();
        Append(node.ToJsonString());
    }

    private void Append(string line)
    {
        _lines.AddLast(line);
        _size += line.Length;
        while (_size > maxChars && _lines.Count > 1)
        {
            _size -= _lines.First!.Value.Length;
            _lines.RemoveFirst();
        }
    }
}
