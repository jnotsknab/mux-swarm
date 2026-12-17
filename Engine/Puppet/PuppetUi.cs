using System.Text;

namespace MuxSwarm.Engine.Puppet;

/// <summary>One accessible element of the window in front: a short id, role, name, value and screen bounds.</summary>
internal sealed record PuppetElement(string Id, string Role, string Name, string? Value, ScreenRect Bounds, bool Enabled);

/// <summary>
/// Optional host capability: the accessibility tree of the window in front (Windows UI Automation). Hosts without it
/// simply do not implement this interface; Puppet then works from screenshots only.
/// </summary>
internal interface IPuppetUiTree
{
    /// <summary>Interactable, on-screen elements of the foreground window (empty when none or unavailable).</summary>
    IReadOnlyList<PuppetElement> Elements();
}

/// <summary>
/// Compact text views of the element list for the model: element lines in frame coordinates, and a diff against the
/// previous snapshot. Elements are keyed by role + name + rounded position, so ids stay stable across snapshots.
/// </summary>
internal static class PuppetUi
{
    /// <summary>Most elements listed in one view (keeps the text small on huge windows).</summary>
    internal const int MaxListed = 120;

    /// <summary>
    /// The element lines (<c>e3 button "Save" [x,y,w,h]</c>, frame coordinates; only elements inside the frame), at most
    /// <see cref="MaxListed"/>, plus how many were left out.
    /// </summary>
    public static string List(IReadOnlyList<PuppetElement> elements, PuppetFrame frame)
    {
        if (elements.Count == 0) return "";
        var sb = new StringBuilder("Elements in the window in front (click by id with {\"type\":\"click\",\"element\":\"e3\"}):\n");
        int listed = 0, outside = 0;
        foreach (var e in elements)
        {
            if (Box(e, frame) is not { } b) { outside++; continue; }
            if (listed == MaxListed) break;
            sb.Append(Line(e, b)).Append('\n');
            listed++;
        }
        int more = elements.Count - listed - outside;
        if (more > 0) sb.Append($"(+{more} more not listed)\n");
        return sb.ToString().TrimEnd();
    }

    /// <summary>What changed between two snapshots: added, removed and renamed/revalued elements (frame coordinates).</summary>
    public static string Diff(IReadOnlyList<PuppetElement>? before, IReadOnlyList<PuppetElement> after, PuppetFrame frame)
    {
        if (before is null) return "";
        // Keyed by id: Assign keeps ids stable for the same element and unique per snapshot, while the role/name/position
        // key can repeat (two unnamed buttons in the same 8 px cell) and would make ToDictionary throw after the input ran.
        var b = before.GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.First());
        var a = after.GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.First());
        var lines = new List<string>();
        foreach (var (k, e) in a)
        {
            if (!b.TryGetValue(k, out var old)) { if (Box(e, frame) is { } bx) lines.Add("+ " + Line(e, bx)); }
            else if (old.Value != e.Value || old.Enabled != e.Enabled)
                lines.Add($"~ {e.Id} {e.Role} \"{Clip(e.Name)}\"{(old.Value != e.Value ? $" value \"{Clip(old.Value)}\" -> \"{Clip(e.Value)}\"" : "")}{(old.Enabled != e.Enabled ? (e.Enabled ? " now enabled" : " now disabled") : "")}");
        }
        foreach (var (k, e) in b)
            if (!a.ContainsKey(k)) lines.Add($"- {e.Role} \"{Clip(e.Name)}\"");
        if (lines.Count == 0) return "Elements: no change.";
        var shown = lines.Take(40).ToList();
        if (lines.Count > shown.Count) shown.Add($"(+{lines.Count - shown.Count} more changes)");
        return "Element changes:\n" + string.Join("\n", shown);
    }

    /// <summary>Give elements ids that stay stable while they exist (same role, name and position keep their id).</summary>
    public static IReadOnlyList<PuppetElement> Assign(IReadOnlyList<PuppetElement> raw, IReadOnlyList<PuppetElement>? previous)
    {
        var prior = previous?.GroupBy(Key).ToDictionary(g => g.Key, g => g.First().Id) ?? [];
        int next = previous is { Count: > 0 } ? previous.Max(e => int.TryParse(e.Id.AsSpan(1), out var n) ? n : 0) + 1 : 1;
        var used = new HashSet<string>();
        var result = new List<PuppetElement>(raw.Count);
        foreach (var e in raw)
        {
            string id = prior.TryGetValue(Key(e), out var p) && used.Add(p) ? p : "e" + next++;
            used.Add(id);
            result.Add(e with { Id = id });
        }
        return result;
    }

    /// <summary>The element <paramref name="id"/>, or null.</summary>
    public static PuppetElement? Find(IReadOnlyList<PuppetElement>? elements, string id) =>
        elements?.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The element's centre in frame coordinates, or null when it is outside the frame.</summary>
    public static (int X, int Y)? Centre(PuppetElement e, PuppetFrame frame) =>
        frame.ToFrame(e.Bounds.Left + e.Bounds.Width / 2, e.Bounds.Top + e.Bounds.Height / 2);

    private static (int X, int Y, int W, int H)? Box(PuppetElement e, PuppetFrame frame)
    {
        if (frame.ToFrame(e.Bounds.Left + e.Bounds.Width / 2, e.Bounds.Top + e.Bounds.Height / 2) is null) return null;
        var tl = frame.ToFrame(Math.Max(e.Bounds.Left, frame.Left), Math.Max(e.Bounds.Top, frame.Top)) ?? (0, 0);
        int w = Math.Max(1, (int)((long)e.Bounds.Width * frame.FrameWidth / frame.Width));
        int h = Math.Max(1, (int)((long)e.Bounds.Height * frame.FrameHeight / frame.Height));
        return (tl.X, tl.Y, w, h);
    }

    private static string Line(PuppetElement e, (int X, int Y, int W, int H) b) =>
        $"{e.Id} {e.Role} \"{Clip(e.Name)}\"{(e.Value is { Length: > 0 } v ? $" = \"{Clip(v)}\"" : "")}{(e.Enabled ? "" : " (disabled)")} [{b.X},{b.Y},{b.W},{b.H}]";

    private static string Key(PuppetElement e) =>
        $"{e.Role}|{e.Name}|{e.Bounds.Left / 8}|{e.Bounds.Top / 8}";

    private static string Clip(string? s) => s is null ? "" : (s.Length <= 40 ? s : s[..40] + "...").Replace('"', '\'').Replace('\n', ' ');
}
