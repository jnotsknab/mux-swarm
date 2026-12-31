using System.Text.Json;
using System.Text.Json.Serialization;
namespace MuxSwarm.Engine.Tui;

// The tiling layout engine: plain data in, plain data out. The same format and rules drive the web UI; recorded
// vectors hold both engines to the same results.

internal sealed class TileNode
{
    public string? Id { get; set; }
    public List<string>? Tabs { get; set; }
    public string? Active { get; set; }
    public string? Split { get; set; }
    public List<double>? Sizes { get; set; }
    public List<TileNode>? Kids { get; set; }
}
internal sealed class FloatBox { public string Panel { get; set; } = ""; public double X { get; set; } public double Y { get; set; } public double W { get; set; } public double H { get; set; } }
internal sealed class TileSpace { public TileNode? Root { get; set; } public List<FloatBox> Floats { get; set; } = []; public string? Max { get; set; } public string? Focus { get; set; } }
internal sealed class TileDock
{
    public List<string> Tabs { get; set; } = [];
    public string? Active { get; set; }
    public double Size { get; set; }
    public bool Open { get; set; }
}
internal sealed class TileDocks
{
    public TileDock Left { get; set; } = new() { Size = 0.22 };
    public TileDock Right { get; set; } = new() { Size = 0.28 };
    public TileDock Bottom { get; set; } = new() { Size = 0.3 };
    public TileDock? this[string side] => side switch { "left" => Left, "right" => Right, "bottom" => Bottom, _ => null };
}
internal sealed class TileLayout { public int V { get; set; } = 1; public int Next { get; set; } = 1; public int Cur { get; set; } public List<TileSpace> Ws { get; set; } = []; public TileDocks Docks { get; set; } = new(); }
internal readonly record struct Box(double X, double Y, double W, double H);
internal sealed record TileFrame(TileNode Leaf, Box R);
internal sealed record Sash(int[] Path, int I, bool Row, double Span, Box R);

internal static class Tiling
{
    /// <summary>True when a layout read from a file has the shape the operations expect.</summary>
    public static bool IsSound(TileLayout s)
    {
        static bool Node(TileNode n, int depth) => depth < 32 && (n.Tabs is not null
            ? n.Kids is null && n.Id is not null && n.Tabs.Count > 0 && n.Active is not null && n.Tabs.Contains(n.Active)
            : n.Split is "row" or "col" && n.Kids is { Count: > 0 } && n.Sizes?.Count == n.Kids.Count
                && n.Sizes.All(x => x > 0) && n.Kids.All(k => k is not null && Node(k, depth + 1)));
        return s.Docks is not null && s.Ws.All(w => w is not null && w.Floats is not null && (w.Root is null || Node(w.Root, 0)))
            && DockSides.All(k => s.Docks[k] is { Tabs: not null } d && (!d.Open || d.Tabs.Count > 0));
    }

    public static readonly string[] DockSides = ["left", "right", "bottom"];
    public static string? DockOf(TileLayout s, string p) => Array.Find(DockSides, k => s.Docks[k]!.Tabs.Contains(p));
    static string? FirstPanel(TileSpace w) => Leaves(w.Root).FirstOrDefault()?.Active ?? w.Floats.FirstOrDefault()?.Panel;
    static TileLayout ShowDocked(TileLayout s, string side, string p)
    {
        var d = s.Docks[side]!;
        d.Active = p; d.Open = true; s.Ws[s.Cur].Focus = p;
        return s;
    }
    public const double Min = 0.08;
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    public static T Clone<T>(T o) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(o, Json), Json)!;
    static double R4(double x) => Math.Floor(x * 10000 + 0.5) / 10000;

    public static TileLayout Empty() => new() { Ws = [new(), new(), new(), new()] };
    public static List<TileNode> Leaves(TileNode? n, List<TileNode>? to = null)
    {
        to ??= [];
        if (n is null) return to;
        if (n.Tabs is not null) to.Add(n); else foreach (var k in n.Kids!) Leaves(k, to);
        return to;
    }
    public static TileNode? LeafOf(TileSpace w, string p) => Leaves(w.Root).Find(l => l.Tabs!.Contains(p));
    public static FloatBox? FloatOf(TileSpace w, string p) => w.Floats.Find(f => f.Panel == p);
    public static List<string> PanelsOf(TileSpace w) => [.. Leaves(w.Root).SelectMany(l => l.Tabs!), .. w.Floats.Select(f => f.Panel)];
    public static int WsOf(TileLayout s, string p) => s.Ws.FindIndex(w => PanelsOf(w).Contains(p));

    static TileNode? Tidy(TileNode? n)
    {
        if (n is null) return null;
        if (n.Tabs is not null)
        {
            if (n.Tabs.Count == 0) return null;
            if (n.Active is null || !n.Tabs.Contains(n.Active)) n.Active = n.Tabs[^1];
            return n;
        }
        List<TileNode> kids = []; List<double> sizes = [];
        for (int i = 0; i < n.Kids!.Count; i++)
        {
            var t = Tidy(n.Kids[i]); var s = n.Sizes![i];
            if (t is null) continue;
            if (t.Split is not null && t.Split == n.Split) { var sum = t.Sizes!.Sum(); for (int j = 0; j < t.Kids!.Count; j++) { kids.Add(t.Kids[j]); sizes.Add(s * t.Sizes![j] / sum); } }
            else { kids.Add(t); sizes.Add(s); }
        }
        if (kids.Count == 0) return null;
        if (kids.Count == 1) return kids[0];
        var all = sizes.Sum();
        return new() { Split = n.Split, Sizes = [.. sizes.Select(x => R4(x / all))], Kids = kids };
    }
    static TileNode Swap(TileNode n, string id, Func<TileNode, TileNode> make) => n.Tabs is not null ? n.Id == id ? make(n) : n : new() { Split = n.Split, Sizes = n.Sizes, Kids = [.. n.Kids!.Select(k => Swap(k, id, make))] };
    static TileNode NewLeaf(TileLayout s, string p) => new() { Id = "n" + s.Next++, Tabs = [p], Active = p };
    static TileNode Pair(string dir, List<double> sizes, params TileNode[] kids) => new() { Split = dir, Sizes = sizes, Kids = [.. kids] };

    static void Detach(TileLayout s, string p)
    {
        foreach (var w in s.Ws)
        {
            LeafOf(w, p)?.Tabs!.Remove(p);
            w.Floats.RemoveAll(f => f.Panel == p);
            w.Root = Tidy(w.Root);
            if (w.Max == p) w.Max = null;
            if (w.Focus == p) w.Focus = FirstPanel(w);
        }
        foreach (var side in DockSides)
        {
            var d = s.Docks[side]!;
            if (!d.Tabs.Remove(p)) continue;
            if (d.Active == p) d.Active = d.Tabs.LastOrDefault();
            if (d.Tabs.Count == 0) d.Open = false;
        }
    }
    static void Place(TileLayout s, TileSpace w, string p, string? leaf, string side)
    {
        var ls = Leaves(w.Root); var t = ls.Find(l => l.Id == leaf) ?? ls.FirstOrDefault();
        if (t is null) w.Root = NewLeaf(s, p);
        else if (side == "center") { t.Tabs!.Add(p); t.Active = p; }
        else
        {
            var fresh = NewLeaf(s, p); bool first = side is "left" or "top";
            w.Root = Tidy(Swap(w.Root!, t.Id!, n => Pair(side is "left" or "right" ? "row" : "col", [0.5, 0.5], first ? [fresh, n] : [n, fresh])));
        }
        w.Focus = p; w.Max = null;
    }

    // Every operation returns a new state.
    public static TileLayout Open(TileLayout s, string p, string side = "right")
    {
        s = Clone(s);
        if (DockOf(s, p) is { } dock) return ShowDocked(s, dock, p);
        var at = WsOf(s, p);
        if (at >= 0) { s.Cur = at; return Focus(s, p); }
        var w = s.Ws[s.Cur];
        Place(s, w, p, w.Focus is null ? null : LeafOf(w, w.Focus)?.Id, side);
        return s;
    }
    public static TileLayout Close(TileLayout s, string p) { s = Clone(s); Detach(s, p); return s; }
    public static TileLayout Focus(TileLayout s, string p)
    {
        s = Clone(s);
        if (DockOf(s, p) is { } dock) return ShowDocked(s, dock, p);
        var w = s.Ws[s.Cur]; var l = LeafOf(w, p); var f = FloatOf(w, p);
        if (l is not null) l.Active = p;
        else if (f is not null) { w.Floats.Remove(f); w.Floats.Add(f); }
        else return s;
        if (w.Max is not null && w.Max != p) w.Max = null;
        w.Focus = p;
        return s;
    }
    public static TileLayout Move(TileLayout s, string p, string leaf, string side)
    {
        s = Clone(s);
        var w = s.Ws[s.Cur]; var home = LeafOf(w, p);
        if (home is not null && home.Id == leaf && (side == "center" || home.Tabs!.Count == 1)) return s;
        Detach(s, p); Place(s, w, p, leaf, side);
        return s;
    }
    public static TileLayout SwapLeaves(TileLayout s, string a, string b)
    {
        s = Clone(s);
        var ls = Leaves(s.Ws[s.Cur].Root); var x = ls.Find(l => l.Id == a); var y = ls.Find(l => l.Id == b);
        if (x is null || y is null) return s;
        (x.Id, y.Id) = (y.Id, x.Id); (x.Tabs, y.Tabs) = (y.Tabs, x.Tabs); (x.Active, y.Active) = (y.Active, x.Active);
        return s;
    }
    public static TileLayout Resize(TileLayout s, int[] path, int i, double delta)
    {
        s = Clone(s);
        var n = s.Ws[s.Cur].Root;
        foreach (var p in path) n = n?.Kids is { } k && p < k.Count ? k[p] : null;
        if (n?.Kids is null || i + 1 >= n.Kids.Count) return s;
        double pair = n.Sizes![i] + n.Sizes[i + 1], min = Math.Min(Min, pair / 2), a = Math.Max(min, Math.Min(pair - min, n.Sizes[i] + delta));
        n.Sizes[i] = R4(a); n.Sizes[i + 1] = R4(pair - a);
        return s;
    }
    public static TileLayout Float(TileLayout s, string p)
    {
        s = Clone(s);
        var w = s.Ws[s.Cur];
        if (FloatOf(w, p) is not null) { Detach(s, p); Place(s, w, p, Leaves(w.Root).LastOrDefault()?.Id, "right"); return s; }
        if (LeafOf(w, p) is null && DockOf(s, p) is null) return s;
        Detach(s, p);
        w.Floats.Add(new() { Panel = p, X = 0.2, Y = 0.16, W = 0.5, H = 0.6 });
        w.Focus = p;
        return s;
    }
    public static TileLayout FloatTo(TileLayout s, string p, Box b)
    {
        s = Clone(s);
        if (FloatOf(s.Ws[s.Cur], p) is { } f)
        {
            f.W = R4(Math.Max(0.12, Math.Min(1, b.W))); f.H = R4(Math.Max(0.12, Math.Min(1, b.H)));
            f.X = R4(Math.Max(0, Math.Min(1 - f.W, b.X))); f.Y = R4(Math.Max(0, Math.Min(1 - f.H, b.Y)));
        }
        return s;
    }
    public static TileLayout Max(TileLayout s, string p) { s = Clone(s); var w = s.Ws[s.Cur]; if (DockOf(s, p) is not null) return s; w.Max = w.Max == p ? null : p; w.Focus = p; return s; }
    public static TileLayout Workspace(TileLayout s, int n) { s = Clone(s); if (n >= 0 && n < s.Ws.Count) s.Cur = n; return s; }
    public static TileLayout Send(TileLayout s, string p, int n)
    {
        s = Clone(s);
        if (n < 0 || n >= s.Ws.Count || WsOf(s, p) == n) return s;
        Detach(s, p);
        s.Cur = n;
        Place(s, s.Ws[n], p, Leaves(s.Ws[n].Root).LastOrDefault()?.Id, "right");
        return s;
    }
    public static TileLayout Apply(TileLayout s, TileSpace layout)
    {
        s = Clone(s);
        var t = Clone(layout); var ids = PanelsOf(t); var w = s.Ws[s.Cur];
        ids.ForEach(p => Detach(s, p));
        foreach (var l in Leaves(t.Root)) l.Id = "n" + s.Next++;
        w.Root = Tidy(t.Root); w.Floats = t.Floats; w.Max = null; w.Focus = ids.FirstOrDefault();
        return s;
    }
    public static TileLayout Dock(TileLayout s, string p, string side)
    {
        s = Clone(s);
        if (s.Docks[side] is not { } d) return s;
        if (DockOf(s, p) != side) { Detach(s, p); d.Tabs.Add(p); }
        return ShowDocked(s, side, p);
    }
    public static TileLayout ToggleDock(TileLayout s, string side)
    {
        s = Clone(s);
        var w = s.Ws[s.Cur];
        if (s.Docks[side] is not { } d || d.Tabs.Count == 0) return s;
        d.Open = !d.Open;
        if (d.Open) w.Focus = d.Active;
        else if (w.Focus is not null && d.Tabs.Contains(w.Focus)) w.Focus = FirstPanel(w);
        return s;
    }
    public static TileLayout DockSize(TileLayout s, string side, double size)
    {
        s = Clone(s);
        if (s.Docks[side] is { } d) d.Size = R4(Math.Max(0.1, Math.Min(0.6, size)));
        return s;
    }
    public static TileLayout Arrange(TileLayout s, string kind)
    {
        s = Clone(s);
        var w = s.Ws[s.Cur]; var ls = Leaves(w.Root); int k = ls.Count;
        if (k < 2) return s;
        List<double> even(int n) => [.. Enumerable.Repeat(1.0, n)];
        TileNode dwindle(List<TileNode> l, string dir) => l.Count == 1 ? l[0] : Pair(dir, [0.5, 0.5], l[0], dwindle(l[1..], dir == "row" ? "col" : "row"));
        if (kind == "dwindle") w.Root = Tidy(dwindle(ls, "row"));
        else if (kind == "columns") w.Root = Tidy(Pair("row", even(k), [.. ls]));
        else if (kind == "master") w.Root = Tidy(Pair("row", [0.6, 0.4], ls[0], Pair("col", even(k - 1), [.. ls[1..]])));
        else
        {
            var rows = ls.Chunk((int)Math.Ceiling(Math.Sqrt(k))).Select(r => Pair("row", even(r.Length), r)).ToArray();
            w.Root = Tidy(Pair("col", even(rows.Length), rows));
        }
        w.Max = null;
        return s;
    }

    public static (List<TileFrame> Frames, List<Sash> Sashes) Rects(TileNode? root, Box box, double gap = 0)
    {
        List<TileFrame> frames = []; List<Sash> sashes = [];
        void walk(TileNode n, Box r, int[] path)
        {
            if (n.Tabs is not null) { frames.Add(new(n, r)); return; }
            bool row = n.Split == "row"; double span = (row ? r.W : r.H) - gap * (n.Kids!.Count - 1), sum = n.Sizes!.Sum(), at = row ? r.X : r.Y;
            for (int i = 0; i < n.Kids.Count; i++)
            {
                double len = span * n.Sizes![i] / sum;
                walk(n.Kids[i], row ? new(at, r.Y, len, r.H) : new(r.X, at, r.W, len), [.. path, i]);
                at += len;
                if (i < n.Kids.Count - 1) sashes.Add(new(path, i, row, span, new(row ? at : r.X, row ? r.Y : at, row ? gap : r.W, row ? r.H : gap)));
                at += gap;
            }
        }
        if (root is not null) walk(root, box, []);
        return (frames, sashes);
    }
    public static string? Neighbour(List<TileFrame> frames, string id, string dir)
    {
        if (frames.Find(f => f.Leaf.Id == id) is not { } cf) return null;
        var c = cf.R; bool horiz = dir is "left" or "right"; TileFrame? best = null; double score = double.PositiveInfinity;
        foreach (var f in frames)
        {
            if (f == cf) continue;
            var r = f.R;
            double dist = dir switch { "left" => c.X - (r.X + r.W), "right" => r.X - (c.X + c.W), "up" => c.Y - (r.Y + r.H), _ => r.Y - (c.Y + c.H) };
            double shared = horiz ? Math.Min(c.Y + c.H, r.Y + r.H) - Math.Max(c.Y, r.Y) : Math.Min(c.X + c.W, r.X + r.W) - Math.Max(c.X, r.X);
            if (dist < -1 || shared <= 0) continue;
            double v = dist * 10 - shared / 1000;
            if (v < score) { score = v; best = f; }
        }
        return best?.Leaf.Id;
    }
    public static (int[] Path, int I, int Sign)? SashFor(TileNode? root, string id, string dir)
    {
        string want = dir is "left" or "right" ? "row" : "col"; int grow = dir is "right" or "down" ? 1 : -1; (int[], int, int)? found = null;
        bool walk(TileNode n, int[] path)
        {
            if (n.Tabs is not null) return n.Id == id;
            for (int i = 0; i < n.Kids!.Count; i++) if (walk(n.Kids[i], [.. path, i]))
            {
                if (found is null && n.Split == want) found = (path, i < n.Kids.Count - 1 ? i : i - 1, grow);
                return true;
            }
            return false;
        }
        if (root is not null) walk(root, []);
        return found;
    }
    public static TileLayout Go(TileLayout s, List<TileFrame> frames, string verb, string dir)
    {
        var w = s.Ws[s.Cur]; var l = w.Focus is null ? null : LeafOf(w, w.Focus);
        string side = dir switch { "left" => "left", "right" => "right", "up" => "top", _ => "bottom" };
        if (w.Focus is not null && DockOf(s, w.Focus) is { } docked)   // a sidebar has the focus
        {
            if (verb == "resize")
            {
                string grow = docked == "left" ? "right" : docked == "right" ? "left" : "up", shrink = docked == "bottom" ? "down" : docked;
                return dir == grow || dir == shrink ? DockSize(s, docked, s.Docks[docked]!.Size + (dir == grow ? 0.04 : -0.04)) : s;
            }
            return verb == "focus" && FirstPanel(w) is { } back ? Focus(s, back) : s;
        }
        if (l is null)
        {
            var f = w.Focus is null ? null : FloatOf(w, w.Focus); double d = dir is "left" or "up" ? -0.04 : 0.04; bool h = dir is "left" or "right";
            if (f is null || verb == "focus") return Leaves(w.Root).FirstOrDefault() is { } first ? Focus(s, first.Active!) : s;
            return FloatTo(s, f.Panel, verb == "move" ? new(f.X + (h ? d : 0), f.Y + (h ? 0 : d), f.W, f.H) : new(f.X, f.Y, f.W + (h ? d : 0), f.H + (h ? 0 : d)));
        }
        if (verb == "resize") return SashFor(w.Root, l.Id!, dir) is { } g ? Resize(s, g.Path, g.I, g.Sign * 0.04) : s;
        var n = Neighbour(frames, l.Id!, dir);
        if (verb == "focus")
        {
            if (n is not null) return Focus(s, Leaves(w.Root).Find(x => x.Id == n)!.Active!);
            return s.Docks[dir == "down" ? "bottom" : dir] is { Open: true } d ? Focus(s, d.Active!) : s;   // past the last tile
        }
        if (l.Tabs!.Count > 1) return Move(s, w.Focus!, l.Id!, side);
        return n is null ? s : SwapLeaves(s, l.Id!, n);
    }
}
