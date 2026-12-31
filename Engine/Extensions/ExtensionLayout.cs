using System.Text.Json;

namespace MuxSwarm.Engine.Extensions;

/// <summary>
/// <c>host.layout</c>: layout operations from a page, an extension process or the agent are passed to every open
/// page, which applies them. The page saves what it shows so the others can read it. The engine does not
/// interpret the layout itself.
/// </summary>
internal static class ExtensionLayout
{
    private const int MaxOps = 32, MaxStateChars = 256 * 1024;

    internal static readonly string[] Ops =
    [
        "open", "close", "focus", "float", "max", "move", "swap", "resize", "dock", "toggleDock", "dockSize",
        "workspace", "send", "arrange", "apply",
    ];

    private static JsonElement _layout, _panels;

    /// <summary>The last layout a page saved (null values until one did).</summary>
    internal static object Read() => new
    {
        layout = _layout.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : _layout,
        panels = _panels.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : _panels,
    };

    /// <summary>Store <c>{ layout, panels? }</c> from a page. Returns why it was refused, else null.</summary>
    internal static string? Save(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("layout", out var layout) || layout.ValueKind != JsonValueKind.Object)
            return "'layout' must be an object";
        if (body.GetRawText().Length > MaxStateChars) return "the layout is too large";
        _layout = layout.Clone();
        if (body.TryGetProperty("panels", out var panels)) _panels = panels.Clone();
        return null;
    }

    /// <summary>Send <c>{ ops: [...] }</c> to every page as <c>ext_layout</c>. Returns why it was refused, else null.</summary>
    internal static string? Apply(string source, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("ops", out var ops) || ops.ValueKind != JsonValueKind.Array)
            return "'ops' must be an array of { op, ... }";
        if (ops.GetArrayLength() is 0 or > MaxOps) return $"'ops' needs 1 to {MaxOps} entries";
        if (ops.GetRawText().Length > MaxStateChars) return "'ops' is too large";
        foreach (var op in ops.EnumerateArray())
        {
            var name = op.ValueKind == JsonValueKind.Object && op.TryGetProperty("op", out var o) && o.ValueKind == JsonValueKind.String
                ? o.GetString() : null;
            if (name is "open" or "close" or "focus" or "max" or "float" or "move" or "dock" or "send"
                && !(op.TryGetProperty("panel", out var p) && p.ValueKind == JsonValueKind.String && p.GetString()!.Length > 0))
                return $"'{name}' needs 'panel', the id of a panel";
            if (name is null || !Ops.Contains(name)) return $"unknown op '{name}' (use {string.Join(", ", Ops)})";
        }
        ExtensionHub.Emit(new { type = "ext_layout", source, ops = ops.Clone() });
        return null;
    }
}
