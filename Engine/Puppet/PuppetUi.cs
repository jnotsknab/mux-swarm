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

/// <summary>A visible top-level window: handle, owning process, window class, bounds and popup/topmost styles.</summary>
internal sealed record PuppetTopWindow(long Handle, int Pid, string Class, ScreenRect Bounds, bool Popup, bool Topmost);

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
        var b = Keyed(before);
        var a = Keyed(after);
        var lines = new List<string>();
        foreach (var (k, e) in a)
        {
            if (!b.TryGetValue(k, out var old)) { if (Box(e, frame) is { } bx) lines.Add("+ " + Line(e, bx)); }
            else if (old.Value != e.Value || old.Enabled != e.Enabled)
                lines.Add($"~ {e.Id} {e.Role} \"{Clip(e.Name)}\"{(old.Value != e.Value ? $" value \"{Clip(old.Value, ValueChars)}\" -> \"{Clip(e.Value, ValueChars)}\"" : "")}{(old.Enabled != e.Enabled ? (e.Enabled ? " now enabled" : " now disabled") : "")}");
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

    /// <summary>Most pop-up windows read besides the window in front.</summary>
    internal const int MaxPopups = 3;

    /// <summary>
    /// Which other top-level windows to read along with the window in front (<paramref name="zOrder"/> is topmost first):
    /// open popup menus (class <c>#32768</c>, any process, since a menu can belong to the shell) and pop-up windows of the
    /// front window's process above it (Start menu panels, XAML flyouts and context menus). At most <see cref="MaxPopups"/>,
    /// never the front window itself, never full-screen-sized pop-ups (an app's own hidden host windows).
    /// </summary>
    public static IReadOnlyList<long> PopupsToRead(PuppetWindow front, IReadOnlyList<PuppetTopWindow> zOrder)
    {
        var picked = new List<long>();
        foreach (var w in zOrder)
        {
            if (w.Handle == front.Handle) break;             // only windows stacked above the one in front
            if (picked.Count == MaxPopups) break;
            bool menu = w.Class == "#32768";
            bool ownPopup = front.Pid != 0 && w.Pid == front.Pid && (w.Popup || w.Topmost)
                            && w.Class is not ("tooltips_class32" or "Shell_TrayWnd" or "Progman");
            if ((menu || ownPopup) && w.Bounds.Width > 0 && w.Bounds.Height > 0) picked.Add(w.Handle);
        }
        return picked;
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
        $"{e.Id} {e.Role} \"{Clip(e.Name)}\"{(e.Value is { Length: > 0 } v ? $" = \"{Clip(v, ValueChars)}\"" : "")}{(e.Enabled ? "" : " (disabled)")} [{b.X},{b.Y},{b.W},{b.H}]";

    /// <summary>Elements by <see cref="Key"/>; look-alikes (same role, name and spot, e.g. two unnamed buttons) get
    /// <c>#1</c>, <c>#2</c>... so they never collide.</summary>
    private static Dictionary<string, PuppetElement> Keyed(IReadOnlyList<PuppetElement> elements)
    {
        var d = new Dictionary<string, PuppetElement>(elements.Count);
        var seen = new Dictionary<string, int>();
        foreach (var e in elements)
        {
            var k = Key(e);
            int n = seen.TryGetValue(k, out var c) ? c + 1 : 0;
            seen[k] = n;
            d[n == 0 ? k : $"{k}#{n}"] = e;
        }
        return d;
    }

    private static string Key(PuppetElement e) =>
        $"{e.Role}|{e.Name}|{e.Bounds.Left / 8}|{e.Bounds.Top / 8}";

    /// <summary>Most characters shown of an element's value: enough to check typed text (names stay short).</summary>
    internal const int ValueChars = 200;

    /// <summary>
    /// The same element read twice (an open menu is read as a pop-up and again under the window in front) listed once:
    /// same role, name, value and bounds. Two different elements that only look alike keep their own entries.
    /// </summary>
    public static IReadOnlyList<PuppetElement> Unique(IReadOnlyList<PuppetElement> elements)
    {
        var seen = new HashSet<(string, string, string?, ScreenRect)>();
        return [.. elements.Where(e => seen.Add((e.Role, e.Name, e.Value, e.Bounds)))];
    }

    private static string Clip(string? s, int max = 40) =>
        s is null ? "" : (s.Length <= max ? s : s[..max] + "...").Replace('"', '\'').Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
}
