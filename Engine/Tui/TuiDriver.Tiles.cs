using MuxSwarm.Engine.Extensions;

namespace MuxSwarm.Engine.Tui;

/// <summary>
/// Opt-in tiling for the frame engine. Nothing here runs until the user opens a tile or a dock: the normal
/// composer is untouched, and closing the last extra tile returns to it. While tiles are up the conversation
/// (<c>chat</c>), docked extension panels and the opened panels are boxes laid out by <see cref="Tiling"/>,
/// and the footer and input box stay full width at the bottom.
/// </summary>
internal sealed partial class TuiDriver
{
    internal const string ChatTile = "chat", SessionsTile = "sessions", LogTile = "log";
    private const string FileTilePrefix = "file:";

    // Parts of a tile box a click can land on (HitRegion payload of MouseTargetKind.Tile).
    private const int TileBody = 0, TileTitle = 1, TileLeft = 2, TileRight = 3, TileBottom = 4, TileCornerLeft = 5, TileCornerRight = 6, TileClose = 7, TileMax = 8, TileFloat = 9;

    private TileLayout? _tiles;                              // null until something is opened
    private readonly HashSet<string> _autoTiles = new();     // docked extension panels added by the sync, not by the user
    private readonly HashSet<string> _hiddenAuto = new();    // docked panels the user closed as a tile
    private string? _tileKeys;                               // the tile that has the keyboard (null = the prompt)
    private readonly Dictionary<string, int> _tileScroll = new();
    private readonly Dictionary<string, (long At, List<string> Lines)> _tileText = new();
    private int _sessionSel;
    private List<(string Id, string Label)> _tileSessions = new();
    private long _tileSessionsAt = long.MinValue, _tileRefreshAt;
    private List<TileRect> _tileRects = new();
    private int _tileAreaW, _tileAreaH;
    private int _liveActivityLines;                          // live-band lines that belong to the conversation
    private int _bodyTotal, _bodyTop;                        // rows of the tile body just drawn, for its scroll mark
    private int _clickCol;                                   // click column inside the released region

    private sealed record TileRect(string Panel, List<string> Tabs, string? Leaf, string? Dock, bool Float, int X, int Y, int W, int H);

    // Drag of a tile title, border or corner: everything is computed from the state at the press.
    private (string Panel, int Part, int Row, int Col, TileLayout Start, TileRect Rect)? _tileDrag;

    // Files being changed by hand. A buffer stays while it has unsaved text, also after its tile was closed.
    private readonly Dictionary<string, FileEdit> _edits = new();
    private string? _editing;                                // the file tile whose text the keys change

    /// <summary>The buffer of a file tile (test hook).</summary>
    internal FileEdit? EditOf(string path) => _edits.GetValueOrDefault(FileTilePrefix + Path.GetFullPath(path));

    private bool Editing => _editing is not null && _editing == _tileKeys && _edits.ContainsKey(_editing) && TilesActive;

    private bool StartEdit(string panel, out string? why)
    {
        why = null;
        if (Share.RemoteInput.TypistCount > 0) why = "A guest can type: take that back (Ctrl+]) before editing a file.";
        else if (!_edits.ContainsKey(panel))
        {
            if (FileEdit.Open(panel[FileTilePrefix.Length..], out why) is { } edit) _edits[panel] = edit;
        }
        if (why is not null) return false;
        FocusTile(panel);
        _editing = panel;
        return true;
    }

    // A paste belongs to the file being edited, never to the prompt behind it.
    private bool PasteIntoTile(string text)
    {
        if (!Editing) return false;
        _edits[_editing!].Insert(text);
        return true;
    }

    // Keys while a file is edited. False leaves the key to the prompt (the tile keeps the keyboard).
    private bool HandleEditKey(ConsoleKeyInfo key)
    {
        var edit = _edits[_editing!];
        if (key.Key == ConsoleKey.V && key.Modifiers.HasFlag(ConsoleModifiers.Control))
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { if (ClipboardReader(limit.Token).GetAwaiter().GetResult().Text is { Length: > 0 } text) edit.Insert(text); }
            catch (Exception ex) { ShowToast("Paste failed: " + ex.Message); }
        }
        else if (!edit.Handle(key, Math.Max(1, (_tileRects.FirstOrDefault(r => r.Panel == _editing)?.H ?? 12) - 4))) return false;
        return true;
    }

    // A path as the user or the agent wrote it: as given, in the workspace, or in the sandbox.
    private static string? FindFile(string path)
    {
        if (path.Length == 0) return null;
        try
        {
            if (Path.IsPathRooted(path)) return File.Exists(path) ? Path.GetFullPath(path) : null;
            return new[] { PlatformContext.WorkspaceRoot, App.Config?.Filesystem?.SandboxPath, Directory.GetCurrentDirectory() }
                .Where(root => !string.IsNullOrWhiteSpace(root))
                .Select(root => Path.GetFullPath(Path.Combine(root!, path)))
                .FirstOrDefault(File.Exists);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    private string? EditCommand(List<string> rest)
    {
        string path = string.Join(' ', rest).Trim('"');
        if (path.Length == 0)
        {
            var focused = _tileKeys ?? _tiles?.Ws[_tiles.Cur].Focus;
            if (focused?.StartsWith(FileTilePrefix, StringComparison.Ordinal) != true) return "Usage: /tiles edit <path>";
            path = focused[FileTilePrefix.Length..];
        }
        var sandbox = App.Config?.Filesystem?.SandboxPath;
        // A name that does not exist yet is a new file in the sandbox.
        var full = FindFile(path) ?? (string.IsNullOrWhiteSpace(sandbox) ? null : Path.GetFullPath(Path.Combine(sandbox, path)));
        if (full is null) return $"No such file: {path}";
        string panel = FileTilePrefix + full;
        if (!_edits.ContainsKey(panel))
        {
            if (FileEdit.Open(full, out var why) is not { } edit) return why;
            _edits[panel] = edit;
        }
        TileCommand(["open", "file", full]);
        if (!TilesActive) return "The tile could not be opened.";
        if (!StartEdit(panel, out var refused)) return refused;
        Repaint();
        return null;
    }

    // Closing a tile never drops typed text; say where it is.
    private string? CloseEdit(string panel)
    {
        if (_editing == panel) _editing = null;
        if (!_edits.TryGetValue(panel, out var edit)) return null;
        if (!edit.Dirty) { _edits.Remove(panel); return null; }
        return $"Unsaved text of {Path.GetFileName(edit.FilePath)} is kept: /tiles edit {edit.FilePath}";
    }

    /// <summary>The layout in effect (test hook).</summary>
    internal TileLayout? Tiles => _tiles;

    /// <summary>The tile that has the keyboard, or null for the prompt (test hook).</summary>
    internal string? TileKeys => _tileKeys;

    /// <summary>True while the tiled composer draws the screen.</summary>
    internal bool TilesActive
    {
        get
        {
            if (!_engineFrame || _tiles is not { } t) return false;
            if (t.Cur != 0 || Tiling.DockSides.Any(k => t.Docks[k]!.Open)) return true;
            var panels = Tiling.PanelsOf(t.Ws[0]);
            return !panels.Contains(ChatTile) || panels.Any(p => p != ChatTile && !_autoTiles.Contains(p));
        }
    }

    private static string? ExtKey(string panel)
    {
        int slash = panel.IndexOf('/');
        return slash > 0 && !panel.StartsWith(FileTilePrefix, StringComparison.Ordinal) ? panel[..slash] + "\u001f" + panel[(slash + 1)..] : null;
    }

    private static ExtensionPanels.Panel? ExtPanel(string panel) =>
        ExtKey(panel)?.Split('\u001f') is [var e, var i] ? ExtensionPanels.Get(e, i) : null;

    private static IEnumerable<string> EveryTile(TileLayout t) =>
        t.Ws.SelectMany(Tiling.PanelsOf).Concat(Tiling.DockSides.SelectMany(k => t.Docks[k]!.Tabs));

    // Keep the layout in step with the world: the conversation is always somewhere, closed extension panels
    // leave, and while tiled every docked extension panel is a tile next to the conversation.
    private void SyncTiles()
    {
        if (_tiles is null) return;
        if (!EveryTile(_tiles).Contains(ChatTile))
        {
            int cur = _tiles.Cur;
            _tiles = Tiling.Workspace(Tiling.Open(Tiling.Workspace(_tiles, 0), ChatTile), cur);
        }
        foreach (var p in EveryTile(_tiles).Where(p => ExtKey(p) is not null && ExtPanel(p) is null).ToList())
        {
            _tiles = Tiling.Close(_tiles, p);
            _autoTiles.Remove(p);
        }
        _hiddenAuto.RemoveWhere(p => ExtPanel(p) is null);
        var docked = ExtensionPanels.All().Where(p => DockedPlacement(p) != "screen").ToList();
        if (TilesActive)
        {
            foreach (var p in docked)
            {
                string id = p.Extension + "/" + p.Id;
                if (_hiddenAuto.Contains(id) || EveryTile(_tiles).Contains(id)) continue;
                int cur = _tiles.Cur;
                var home = Tiling.Workspace(_tiles, 0);
                var focus = home.Ws[0].Focus;
                home = Tiling.Open(home, id);
                if (Tiling.LeafOf(home.Ws[0], ChatTile)?.Id is { } chat)
                    home = Tiling.Move(home, id, chat, DockedPlacement(p) == "side" ? "right" : "bottom");
                home.Ws[0].Focus = focus;
                _tiles = Tiling.Workspace(home, cur);
                _autoTiles.Add(id);
            }
        }
        if (!TilesActive)
        {
            foreach (var p in _autoTiles) _tiles = Tiling.Close(_tiles, p);
            _autoTiles.Clear();
            _tileKeys = null;
        }
        else if (_tileKeys is not null && !_tileRects.Any(r => r.Panel == _tileKeys) && !EveryTile(_tiles).Contains(_tileKeys)) _tileKeys = null;
    }

    private void ApplyTiles(TileLayout next)
    {
        bool was = TilesActive;
        _tiles = next;
        SyncTiles();
        if (TilesActive != was)
        {
            if (!TilesActive) _dockFocus = null;
            InvalidateFrameRowCounts();
            _frame.Invalidate();
        }
    }

    // The log, file and sessions tiles change on their own; the idle tick repaints them.
    private void PollTiles()
    {
        if (!TilesActive || MouseClock() - _tileRefreshAt < 2000) return;
        _tileRefreshAt = MouseClock();
        if (_tileRects.Any(r => ExtKey(r.Panel) is null && r.Panel != ChatTile)) Repaint();
    }

    // Wheel: the tile that has the keyboard scrolls; otherwise the conversation does.
    private bool WheelTile(int netWheelDir)
    {
        if (!TilesActive || _tileKeys is not { } panel || panel == ChatTile) return false;
        ScrollTile(panel, -netWheelDir * (panel == SessionsTile ? 1 : _scrollSpeedRows));
        return true;
    }

    // Tile actions a user can bind (no default keys) and what each runs.
    private static readonly (string Action, string[] Command)[] TileActions =
    [
        (KeyAction.TileSidebar, ["sessions"]), (KeyAction.TileClose, ["close"]), (KeyAction.TileMax, ["max"]), (KeyAction.TileFloat, ["float"]),
        (KeyAction.TileFocusLeft, ["focus", "left"]), (KeyAction.TileFocusRight, ["focus", "right"]),
        (KeyAction.TileFocusUp, ["focus", "up"]), (KeyAction.TileFocusDown, ["focus", "down"]),
        (KeyAction.TileMoveLeft, ["move", "left"]), (KeyAction.TileMoveRight, ["move", "right"]),
        (KeyAction.TileMoveUp, ["move", "up"]), (KeyAction.TileMoveDown, ["move", "down"]),
        (KeyAction.TileGrowLeft, ["resize", "left"]), (KeyAction.TileGrowRight, ["resize", "right"]),
        (KeyAction.TileGrowUp, ["resize", "up"]), (KeyAction.TileGrowDown, ["resize", "down"]),
        (KeyAction.TileWorkspace1, ["workspace", "1"]), (KeyAction.TileWorkspace2, ["workspace", "2"]),
        (KeyAction.TileWorkspace3, ["workspace", "3"]), (KeyAction.TileWorkspace4, ["workspace", "4"]),
    ];

    // ---- geometry --------------------------------------------------------------------------------

    private List<TileRect> TileRects(int width, int height)
    {
        var rects = new List<TileRect>();
        if (_tiles is not { } t) return rects;
        int left = 0, right = 0, bottom = 0;
        var docks = t.Docks;
        if (docks.Left.Open) left = Math.Clamp((int)Math.Round(width * docks.Left.Size), Math.Min(18, width / 3), Math.Max(18, width / 2));
        if (docks.Right.Open) right = Math.Clamp((int)Math.Round(width * docks.Right.Size), Math.Min(18, width / 3), Math.Max(18, width / 2));
        if (docks.Bottom.Open) bottom = Math.Clamp((int)Math.Round(height * docks.Bottom.Size), Math.Min(5, height / 2), Math.Max(3, height / 2));
        int cw = width - left - right, ch = height - bottom;
        var space = t.Ws[t.Cur];
        string? keys = _tileKeys ?? space.Focus;
        // Too little room for a box of its own: the panels share one box as tabs, the one in use in front.
        void Group(List<string> tabs, string? front, int x, int y, int w, int h)
        {
            string panel = keys is not null && tabs.Contains(keys) ? keys : front ?? tabs[0];
            rects.Add(new(panel, tabs, Tiling.LeafOf(space, panel)?.Id, Tiling.DockOf(t, panel), false, x, y, w, h));
        }
        if (left + right + bottom + space.Floats.Count > 0 && (cw < MinTileW || ch < MinTileH + 1
            || docks.Left.Open && left < MinTileW || docks.Right.Open && right < MinTileW || docks.Bottom.Open && bottom < MinTileH))
        {
            var all = Tiling.PanelsOf(space).Concat(Tiling.DockSides.Where(k => docks[k]!.Open).SelectMany(k => docks[k]!.Tabs)).ToList();
            if (all.Count > 0) Group(all, null, 0, 0, width, height);
            return rects;
        }
        void Docked(string side, int x, int y, int w, int h)
        {
            var d = docks[side]!;
            if (w > 0 && h > 0) rects.Add(new(d.Active ?? d.Tabs[0], d.Tabs, null, side, false, x, y, w, h));
        }
        if (left > 0) Docked("left", 0, 0, left, height);
        if (right > 0) Docked("right", width - right, 0, right, height);
        if (bottom > 0) Docked("bottom", left, height - bottom, cw, bottom);
        void Walk(TileNode n, Box r)
        {
            int x0 = (int)Math.Round(r.X), y0 = (int)Math.Round(r.Y), w = (int)Math.Round(r.X + r.W) - x0, h = (int)Math.Round(r.Y + r.H) - y0;
            if (n.Tabs is not null) { rects.Add(new(n.Active!, n.Tabs, n.Id, null, false, x0, y0, w, h)); return; }
            bool row = n.Split == "row";
            double span = row ? r.W : r.H, sum = n.Sizes!.Sum(), at = row ? r.X : r.Y;
            var kids = new List<Box>();
            foreach (var size in n.Sizes!)
            {
                double len = span * size / sum;
                kids.Add(row ? new(at, r.Y, len, r.H) : new(r.X, at, r.W, len));
                at += len;
            }
            if (kids.Any(k => row ? Math.Round(k.X + k.W) - Math.Round(k.X) < MinTileW : Math.Round(k.Y + k.H) - Math.Round(k.Y) < MinTileH))
                Group(Tiling.Leaves(n).SelectMany(l => l.Tabs!).ToList(), Tiling.Leaves(n)[0].Active, x0, y0, w, h);
            else for (int i = 0; i < kids.Count; i++) Walk(n.Kids![i], kids[i]);
        }
        if (space.Max is { } max && Tiling.PanelsOf(space).Contains(max))
            rects.Add(new(max, [max], Tiling.LeafOf(space, max)?.Id, null, Tiling.FloatOf(space, max) is not null, left, 0, cw, ch));
        else
        {
            if (space.Root is not null) Walk(space.Root, new(left, 0, cw, ch));
            foreach (var f in space.Floats)
            {
                int w = Math.Clamp((int)Math.Round(f.W * cw), Math.Min(24, cw), cw), h = Math.Clamp((int)Math.Round(f.H * ch), Math.Min(5, ch), ch);
                rects.Add(new(f.Panel, [f.Panel], null, null, true, left + Math.Clamp((int)Math.Round(f.X * cw), 0, cw - w), Math.Clamp((int)Math.Round(f.Y * ch), 0, ch - h), w, h));
            }
        }
        return rects;
    }

    private const int MinTileW = 14, MinTileH = 3;   // smaller tiles are shown as tabs

    /// <summary>The boxes of the last paint, bottom to top (test hook).</summary>
    internal IEnumerable<(string Panel, int X, int Y, int W, int H)> TileBoxes => _tileRects.Select(r => (r.Panel, r.X, r.Y, r.W, r.H));

    // The tabs of a title that fit in the given cells. The one in front always shows; a count stands for the rest.
    private List<(string? Tab, string Text)> FitTabs(TileRect r, int room)
    {
        string Name(string tab, int max) =>
            TuiMarkup.TruncatePlain((_edits.TryGetValue(tab, out var changed) && changed.Dirty ? "* " : "") + TileTitleText(tab), Math.Max(1, max));
        var fit = new List<(string? Tab, string Text)>();
        if (room < 3) return fit;
        int active = Math.Max(0, r.Tabs.IndexOf(r.Panel));
        var texts = r.Tabs.Select(t => Name(t, Math.Min(24, room - 2))).ToList();
        if (r.Tabs.Count == 1) return [(r.Panel, Name(r.Panel, room - 2))];
        int first = active, last = active, used = TuiMarkup.Width(texts[active]) + 2;
        const int More = 5;   // " +12 "
        while (true)
        {
            int next = last + 1 < texts.Count ? last + 1 : first - 1;
            if (next < 0) break;
            int w = TuiMarkup.Width(texts[next]) + 2;
            bool all = last - first + 2 == texts.Count;
            if (used + w > room - (all ? 0 : More)) break;
            used += w;
            if (next > last) last = next; else first = next;
        }
        for (int i = first; i <= last; i++) fit.Add((r.Tabs[i], texts[i]));
        int hidden = texts.Count - fit.Count;
        if (hidden > 0 && used + More <= room) fit.Add((null, "+" + hidden));
        return fit;
    }

    // ---- composing -------------------------------------------------------------------------------

    private string TileTitleText(string panel) =>
        panel == ChatTile ? "conversation" : panel == SessionsTile ? "sessions" : panel == LogTile ? "log"
        : panel.StartsWith(FileTilePrefix, StringComparison.Ordinal) ? Path.GetFileName(panel[FileTilePrefix.Length..])
        : ExtPanel(panel)?.Title ?? panel;

    private List<string> ComposeTiledRows(int height)
    {
        _sideCols = 0;
        int width = Width;
        var live = BuildLiveFrame(width);
        int activity = Math.Clamp(_liveActivityLines, 0, live.Count);
        var starts = new List<(int Start, int Count)>();
        var pinned = new List<string>();
        for (int i = activity; i < live.Count; i++)
        {
            var wrapped = LiveRegion.WrapMarkupLine(live[i], width);
            starts.Add((pinned.Count, wrapped.Count));
            pinned.AddRange(wrapped);
        }
        int trimmed = Math.Max(0, pinned.Count - Math.Max(1, height - 6));
        if (trimmed > 0) pinned.RemoveRange(0, trimmed);
        int areaH = height - pinned.Count;
        _tileAreaW = width; _tileAreaH = areaH;
        _tileRects = TileRects(width, areaH);

        var hits = new MouseHitMap();
        hits.Begin(_term.Width, height);
        // Each row is a list of cell ranges that never overlap: a tile on top cuts what is below it. So nothing is
        // painted twice, and a glyph the terminal draws narrower or wider than expected cannot move its neighbours.
        var rows = new List<(int X, int W, string Ansi)>[areaH];
        for (int i = 0; i < areaH; i++) rows[i] = [];
        void Put(int y, int x, int w, string ansi)
        {
            if (y < 0 || y >= areaH || x < 0 || w <= 0 || x >= width) return;
            w = Math.Min(w, width - x);
            var row = rows[y];
            for (int i = row.Count - 1; i >= 0; i--)
            {
                var (sx, sw, old) = row[i];
                if (sx >= x + w || sx + sw <= x) continue;
                row.RemoveAt(i);
                if (sx < x) row.Add((sx, x - sx, TuiMarkup.SliceCells(old, 0, x - sx)));
                if (sx + sw > x + w) row.Add((x + w, sx + sw - x - w, TuiMarkup.SliceCells(old, x + w - sx, sx + sw - x - w)));
            }
            row.Add((x, w, TuiMarkup.SliceCells(ansi, 0, w)));
        }

        _frameScrollBar = FrameScrollBar.Create(0, 0, Math.Max(1, areaH));
        _dockHits.Clear();
        if (_tileRects.Count == 0 && areaH > 1)
            Put(areaH / 2, 2, width - 2, TuiMarkup.ToAnsi($"[{TuiComponents.Muted}]Workspace {(_tiles?.Cur ?? 0) + 1} is empty: /tiles opens something here, /tiles workspace 1 goes back[/]"));
        var space = _tiles!.Ws[_tiles.Cur];
        foreach (var r in _tileRects)
        {
            if (r.W < 4 || r.H < 1) continue;
            bool focused = _tileKeys == r.Panel || (_tileKeys is null && space.Focus == r.Panel);
            string edge = _tileKeys == r.Panel ? TuiComponents.Accent : focused ? TuiComponents.Text : RegionStyle.Color("divider.fg");
            string Paint(string s) => TuiMarkup.ToAnsi($"[{edge}]{s}[/]");
            int inner = r.W - 2;
            // title row: tabs on the left, float / max / close on the right
            var title = new System.Text.StringBuilder($"[{edge}]\u256d\u2500[/]");
            var tabHits = new List<(int Col, int Width, string Panel)>();
            bool buttons = r.W >= 18 && r.Dock is null;
            int tail = buttons ? 7 : r.Dock is not null && r.W >= 8 ? 3 : 0;
            int col = 2;
            foreach (var (tab, text) in FitTabs(r, r.W - 3 - tail))
            {
                int w = TuiMarkup.Width(text) + 2;
                string style = tab != r.Panel ? TuiComponents.Muted : _tileKeys == tab ? $"black on {TuiComponents.Accent}" : $"{TuiComponents.Text} bold";
                title.Append($"[{style}] {Spectre.Console.Markup.Escape(text)} [/]");
                if (tab is not null) tabHits.Add((col, w, tab));
                col += w;
            }
            title.Append($"[{edge}]{new string('\u2500', Math.Max(0, r.W - col - 1 - tail))}[/]");
            Put(r.Y, r.X, r.W - 1 - tail, TuiMarkup.ToAnsi(title.ToString()));
            Put(r.Y, r.X + r.W - 1 - tail, 1 + tail, Paint((buttons ? " \u25ad \u25a1 \u00d7 " : tail == 3 ? " \u00d7 " : "") + "\u256e"));

            int bodyH = Math.Max(0, r.H - 2);
            var controls = new List<(int Row, int Col, int Width, MouseTargetKind Kind, int Payload, string? Tag)>();
            _bodyTotal = _bodyTop = 0;
            var body = TileContent(r.Panel, inner, bodyH, controls);
            // More than fits: the right border shows which part is on screen.
            int thumb = _bodyTotal > bodyH && bodyH > 2 ? Math.Max(1, bodyH * bodyH / _bodyTotal) : 0;
            int thumbAt = thumb == 0 ? 0 : (int)Math.Round((double)Math.Clamp(_bodyTop, 0, _bodyTotal - bodyH) / (_bodyTotal - bodyH) * (bodyH - thumb));
            for (int i = 0; i < bodyH; i++)
            {
                Put(r.Y + 1 + i, r.X, 1, Paint("\u2502"));
                Put(r.Y + 1 + i, r.X + 1, inner, i < body.Count ? body[i] : "");
                Put(r.Y + 1 + i, r.X + r.W - 1, 1, Paint(thumb > 0 && i >= thumbAt && i < thumbAt + thumb ? "\u2503" : "\u2502"));
            }
            if (r.H >= 2) Put(r.Y + r.H - 1, r.X, r.W, Paint("\u2570" + new string('\u2500', inner) + "\u256f"));

            void Hit(int y, int x, int h, int w, int part, string panel) =>
                hits.Add(new HitRegion(y + 1, x + 1, h, w, MouseTargetKind.Tile, part, panel));
            Hit(r.Y, r.X, r.H, r.W, TileBody, r.Panel);
            foreach (var c in controls)
                if (c.Row >= 0 && c.Row < bodyH)
                    hits.Add(new HitRegion(r.Y + 2 + c.Row, r.X + 1 + c.Col, 1, Math.Min(c.Width, inner - c.Col + 1), c.Kind, c.Payload, c.Tag));
            Hit(r.Y, r.X, 1, r.W, TileTitle, r.Panel);
            foreach (var t in tabHits) Hit(r.Y, r.X + t.Col, 1, t.Width, TileTitle, t.Panel);
            Hit(r.Y + 1, r.X, r.H - 2, 1, TileLeft, r.Panel);
            Hit(r.Y + 1, r.X + r.W - 1, r.H - 2, 1, TileRight, r.Panel);
            if (r.H >= 2)
            {
                Hit(r.Y + r.H - 1, r.X, 1, r.W, TileBottom, r.Panel);
                Hit(r.Y + r.H - 1, r.X, 1, 2, TileCornerLeft, r.Panel);
                Hit(r.Y + r.H - 1, r.X + r.W - 2, 1, 2, TileCornerRight, r.Panel);
            }
            if (buttons)
            {
                Hit(r.Y, r.X + r.W - 7, 1, 2, TileFloat, r.Panel);
                Hit(r.Y, r.X + r.W - 5, 1, 2, TileMax, r.Panel);
                Hit(r.Y, r.X + r.W - 3, 1, 2, TileClose, r.Panel);
            }
            else if (tail == 3) Hit(r.Y, r.X + r.W - 3, 1, 2, TileClose, r.Panel);
        }

        var frame = new List<string>(height);
        foreach (var row in rows)
        {
            var sb = new System.Text.StringBuilder();
            int at = 0;
            void Blank(int to) { if (to > at) sb.Append("\u001b[").Append(at + 1).Append('G').Append(' ', to - at); }
            foreach (var (x, w, ansi) in row.OrderBy(s => s.X))
            {
                Blank(x);
                sb.Append("\u001b[").Append(x + 1).Append('G');
                // Terminals disagree about the width of some glyphs: blank those cells first so nothing old stays.
                if (TuiMarkup.WidthIsUncertain(ansi)) sb.Append(' ', w).Append("\u001b[").Append(x + 1).Append('G');
                sb.Append(ansi);
                at = x + w;
            }
            Blank(width);
            // End past the last tile: the renderer clears from the cursor to the end of the row.
            frame.Add(sb.Append("\u001b[").Append(width + 1).Append('G').ToString());
        }
        frame.AddRange(pinned);

        // The pinned zone keeps its click targets: modal options, lanes, jobs, compose rows, footer chips.
        bool Map(int line, out int top, out int h)
        {
            top = h = 0;
            int i = line - activity;
            if (i < 0 || i >= starts.Count) return false;
            int first = starts[i].Start - trimmed, last = first + starts[i].Count - 1;
            if (last < 0) return false;
            top = areaH + Math.Max(0, first) + 1;
            h = last - Math.Max(0, first) + 1;
            return true;
        }
        if (_promptModalActive)
            foreach (var (line, opt) in _promptModalOptionLines)
                if (Map(line, out int top, out int h)) hits.Add(new HitRegion(top, 1, h, width, MouseTargetKind.PromptModalOption, opt));
        foreach (var (line, agent) in _liveLaneLines)
            if (Map(line, out int top, out int h)) hits.Add(new HitRegion(top, 1, h, width, MouseTargetKind.AgentLane, 0, agent));
        foreach (var (line, id) in _liveJobLines)
            if (Map(line, out int top, out int h)) hits.Add(new HitRegion(top, 1, h, width, MouseTargetKind.JobRow, 0, id));
        if (_inInput && !_editor.IsSearching)
            foreach (var (line, meta) in _composeVisible)
                if (meta < _composeMeta.Count && Map(line, out int top, out int h)) hits.Add(new HitRegion(top, 1, h, width, MouseTargetKind.ComposeArea, meta));
        if (_footerLine >= 0 && Map(_footerLine, out int foot, out _))
        {
            foreach (var (c, bw, id) in _footerBadges)
                hits.Add(new HitRegion(foot, c + 1 + _footerBadgeShift, 1, bw, MouseTargetKind.FooterBadge, id == TuiComponents.BadgeModel ? 0 : 1, id));
            if (_copyStatus.Length > 0 && MouseClock() <= _copyStatusUntil) frame[foot - 1] = "  " + Ansi.Invert + " " + _copyStatus + " " + Ansi.Reset;
        }
        _frameHits = hits;
        _dragRowsSnapshot = null;
        return frame;
    }

    // ANSI rows of one tile's body; controls are relative to it (row 0-based, col 1-based).
    private List<string> TileContent(string panel, int width, int height,
        List<(int Row, int Col, int Width, MouseTargetKind Kind, int Payload, string? Tag)> controls)
    {
        if (height <= 0 || width <= 0) return [];
        if (panel == ChatTile) return ChatContent(width, height, controls);
        // One row each: a line break or an escape sequence in a row would draw over the other tiles.
        List<string> Clip(IEnumerable<string> markup) => markup
            .Select(m => TuiMarkup.ToAnsi(TuiMarkup.TruncateMarkup(Plain(m.ReplaceLineEndings(" ")), width, ""))).ToList();
        if (ExtPanel(panel) is { } p)
        {
            var view = DockView(p);
            view.Compact = false;
            view.ShowFocus = _tileKeys == panel;
            var hits = new List<(int Row, int Col, int Width, int Payload)>();
            var body = view.RenderBody(width, height, hits);
            foreach (var h in hits) controls.Add((h.Row, h.Col, h.Width, MouseTargetKind.DockedPanel, h.Payload, ExtKey(panel)));
            (_bodyTotal, _bodyTop) = (view.BodyRows, view.ScrollTop);
            return Clip(body);
        }
        string muted = TuiComponents.Muted;
        if (panel == SessionsTile)
        {
            LoadTileSessions();
            var lines = new List<string>();
            var threads = ServeThreads.List();
            foreach (var th in threads) lines.Add($" [{TuiComponents.Accent}]\u25cf[/] {Spectre.Console.Markup.Escape(th.Agent + "  " + th.Id)}  [{muted}]thread[/]");
            if (_tileSessions.Count == 0) lines.Add($" [{muted}]no saved sessions[/]");
            _sessionSel = Math.Clamp(_sessionSel, 0, Math.Max(0, _tileSessions.Count - 1));
            int visible = Math.Max(1, height - lines.Count);
            int top = Math.Clamp(_sessionSel - visible + 1, 0, Math.Max(0, _tileSessions.Count - visible));
            (_bodyTotal, _bodyTop) = (_tileSessions.Count + lines.Count, top);
            for (int i = top; i < _tileSessions.Count && lines.Count < height; i++)
            {
                bool cur = i == _sessionSel && _tileKeys == panel;
                controls.Add((lines.Count, 1, width, MouseTargetKind.TileRow, i, panel));
                lines.Add($"{(cur ? $"[{TuiComponents.Accent}]\u203a[/]" : " ")}[{(cur ? TuiComponents.Text + " bold" : TuiComponents.Text)}]{Spectre.Console.Markup.Escape(_tileSessions[i].Label)}[/]");
            }
            return Clip(lines);
        }
        bool isFile = panel.StartsWith(FileTilePrefix, StringComparison.Ordinal);
        if (isFile && !_edits.ContainsKey(panel) && FileEdit.HasDraft(panel[FileTilePrefix.Length..])
            && FileEdit.Open(panel[FileTilePrefix.Length..], out _) is { } restored)
            _edits[panel] = restored;
        if (isFile && _edits.TryGetValue(panel, out var edit) && (edit.Dirty || _editing == panel))
            return Clip(edit.Render(width, height, Editing && _editing == panel));
        if (!_tileText.TryGetValue(panel, out var cached) || MouseClock() - cached.At > 2000)
            _tileText[panel] = cached = (MouseClock(),
                panel == LogTile ? LogsCommand.Rows().SelectMany(l => l.ReplaceLineEndings("\n").Split('\n').Select((part, i) => i == 0 ? part : "      " + part)).ToList()
                : panel.StartsWith(FileTilePrefix, StringComparison.Ordinal) ? FileLines(panel[FileTilePrefix.Length..])
                : [$"[{muted}]{Spectre.Console.Markup.Escape(panel)} is not open[/]"]);
        var text = cached.Lines;
        int scroll = Math.Clamp(_tileScroll.GetValueOrDefault(panel), 0, Math.Max(0, text.Count - height));
        _tileScroll[panel] = scroll;
        (_bodyTotal, _bodyTop) = (text.Count, scroll);
        if (isFile && _tileKeys == panel && height > 1)
            return Clip(new[] { $"[{muted}]Enter edits this file[/]" }.Concat(text.Skip(scroll).Take(height - 1)));
        return Clip(text.Skip(scroll).Take(height));
    }

    private List<string> ChatContent(int width, int height,
        List<(int Row, int Col, int Width, MouseTargetKind Kind, int Payload, string? Tag)> controls)
    {
        var live = BuildLiveActivity(width, out var laneRows);
        if (live.Count > height) live.RemoveRange(0, live.Count - height);
        int room = height - live.Count;
        var rows = new List<string>(height);
        var owners = new List<int>(height);
        if (room > 0)
        {
            int total = GetFrameTotalRows(width);
            _frameScroll = Math.Min(_frameScroll, Math.Max(0, total - room));
            (_bodyTotal, _bodyTop) = (total + live.Count, total - room - _frameScroll);
            int want = room + _frameScroll, have = 0, first = VisibleStart();
            var parts = new List<(int Entry, List<string> Rows)>();
            for (int e = _transcript.Count - 1; e >= first && have < want; e--)
            {
                var part = RenderEntryRows(_transcript[e], width);
                parts.Add((e, part));
                have += part.Count;
            }
            int end = have - _frameScroll, start = Math.Max(0, end - room), at = 0;
            for (int p = parts.Count - 1; p >= 0; p--)
                foreach (var row in parts[p].Rows)
                {
                    if (at >= start && at < end) { rows.Add(row); owners.Add(parts[p].Entry); }
                    at++;
                }
        }
        while (rows.Count < room) { rows.Insert(0, ""); owners.Insert(0, -1); }
        for (int i = 0; i < rows.Count; i++)
            if (owners[i] >= 0 && _transcript[owners[i]].Expandable is not null)
                controls.Add((i, 1, width, MouseTargetKind.TranscriptEntry, owners[i], null));
        foreach (var (line, agent) in laneRows)
            if (rows.Count + line >= 0) controls.Add((rows.Count + line, 1, width, MouseTargetKind.AgentLane, 0, agent));
        rows.AddRange(live);
        return rows;
    }

    // The conversation's share of the live band (streaming tail, running tools, spinner), wrapped at the tile's width.
    private List<string> BuildLiveActivity(int width, out List<(int Row, string Agent)> lanes)
    {
        var full = BuildLiveFrame(width);
        var rows = new List<string>();
        lanes = new();
        var at = new int[Math.Clamp(_liveActivityLines, 0, full.Count)];
        for (int i = 0; i < at.Length; i++)
        {
            at[i] = rows.Count;
            rows.AddRange(LiveRegion.WrapMarkupLine(full[i], width));
        }
        foreach (var (line, agent) in _liveLaneLines)
            if (line >= 0 && line < at.Length) lanes.Add((at[line], agent));
        // BuildLiveFrame recorded its click targets for this width; restore the full-width ones.
        BuildLiveFrame(Width);
        return rows;
    }

    private void LoadTileSessions()
    {
        if (_tileSessionsAt != long.MinValue && MouseClock() - _tileSessionsAt < 5000) return;
        _tileSessionsAt = MouseClock();
        try
        {
            _tileSessions = CliCmdUtils.GetResumableSessions()
                .Select(s => (s.Id, Label: Plain(s.Tag is { Length: > 0 } tag ? tag : s.Preview is { Length: > 0 } pv ? pv : s.Id))).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _tileSessions = new(); }
    }

    // Text from a file or a saved session is shown as text: escape sequences and control characters are removed.
    private static string Plain(string s) => ExtensionPanels.StripControl(s.Replace("\t", "    "));

    private List<string> FileLines(string path)
    {
        try
        {
            var lines = File.ReadLines(path).Take(2000).Select(l => Spectre.Console.Markup.Escape(Plain(l.Length > 1000 ? l[..1000] : l))).ToList();
            return lines.Count > 0 ? lines : [$"[{TuiComponents.Muted}](empty file)[/]"];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [$"[{TuiComponents.Muted}]{Spectre.Console.Markup.Escape(ex.Message)}[/]"];
        }
    }

    // ---- focus and keys --------------------------------------------------------------------------

    private void FocusTile(string panel)
    {
        if (_tiles is null) return;
        _tiles = Tiling.Focus(_tiles, panel);
        if (_editing != panel) _editing = null;
        _tileKeys = panel == ChatTile ? null : panel;
        _dockFocus = null;
        if (ExtPanel(panel) is { } p)
        {
            _dockFocus = (p.Extension, p.Id);
            DockView(p).FocusForEntry();
        }
    }

    private bool CycleTiles(bool back)
    {
        var order = _tileRects.SelectMany(r => r.Tabs).ToList();   // tabs behind another one too
        if (order.Count == 0) return false;
        int i = order.IndexOf(_tileKeys ?? ChatTile);
        FocusTile(order[((i < 0 ? 0 : i + (back ? -1 : 1)) + order.Count) % order.Count]);
        return true;
    }

    /// <summary>
    /// Keys for tiles: the (unbound by default) tile actions, F6 to move the keyboard between tiles, and the
    /// keys of the tile that has it. False when the key belongs to the prompt.
    /// </summary>
    internal bool HandleTileKey(ConsoleKeyInfo key)
    {
        if (!_engineFrame) return false;
        foreach (var (action, command) in TileActions)
            if (KeyBinds.Matches(action, key))
            {
                if (TileCommand(command) is { } why) ShowToast(why);
                return true;
            }
        if (!TilesActive) return false;
        if (key.Key == ConsoleKey.F6) { CycleTiles(key.Modifiers.HasFlag(ConsoleModifiers.Shift)); return true; }
        if (_tileKeys is not { } panel) return false;
        if (key.Key == ConsoleKey.Escape) { _tileKeys = null; _dockFocus = null; _editing = null; return true; }
        if (Editing) return HandleEditKey(key);
        if (ExtKey(panel) is not null) return HandleDockKey(key);
        int step = key.Key switch
        {
            ConsoleKey.UpArrow => -1, ConsoleKey.DownArrow => 1, ConsoleKey.PageUp => -10, ConsoleKey.PageDown => 10, _ => 0,
        };
        if (step != 0) { ScrollTile(panel, step); return true; }
        if (key.Key == ConsoleKey.Enter && panel == SessionsTile) { ResumeSession(_sessionSel); return true; }
        if (key.Key == ConsoleKey.Enter && panel.StartsWith(FileTilePrefix, StringComparison.Ordinal))
        {
            if (!StartEdit(panel, out var why)) ShowToast(why!);
            return true;
        }
        _tileKeys = null;   // anything else is typing: back to the prompt
        return false;
    }

    private void ScrollTile(string panel, int rows)
    {
        if (panel == SessionsTile) _sessionSel = Math.Clamp(_sessionSel + rows, 0, Math.Max(0, _tileSessions.Count - 1));
        else if (ExtPanel(panel) is { } p) DockView(p).Scroll(rows);
        else _tileScroll[panel] = Math.Max(0, _tileScroll.GetValueOrDefault(panel) + rows);
    }

    // Resume goes through the normal command dispatch; like a footer chip it is only taken at the idle prompt.
    private void ResumeSession(int index)
    {
        if (index < 0 || index >= _tileSessions.Count || _mouseMidTurn || !_inInput) return;
        _tileKeys = null;
        _pendingBadgeCommand = "/resume " + _tileSessions[index].Id;
    }

    // ---- mouse -----------------------------------------------------------------------------------

    private void PressTile(HitRegion hit, int row, int col)
    {
        if (_tiles is null || hit.Tag is not { } panel || _tileRects.LastOrDefault(r => r.Tabs.Contains(panel)) is not { } rect) return;
        FocusTile(panel);
        _tileDrag = (panel, hit.Payload, row, col, Tiling.Clone(_tiles), rect);
        Repaint();
    }

    private void DragTile(int row, int col)
    {
        if (_tileDrag is not { } d || _tiles is null || d.Part is TileBody or >= TileClose) return;
        int dx = col - d.Col, dy = row - d.Row;
        var next = d.Start;
        var r = d.Rect;
        var space = next.Ws[next.Cur];
        double cw = Math.Max(1, _tileAreaW - _tileRects.Where(t => t.Dock is "left" or "right").Sum(t => t.W));
        double ch = Math.Max(1, _tileAreaH - _tileRects.Where(t => t.Dock == "bottom").Sum(t => t.H));
        bool leftEdge = d.Part is TileLeft or TileCornerLeft, rightEdge = d.Part is TileRight or TileCornerRight;
        bool bottomEdge = d.Part is TileBottom or TileCornerLeft or TileCornerRight;
        if (r.Dock is { } side)
        {
            if (side == "left" && rightEdge) next = Tiling.DockSize(next, side, (r.W + dx) / (double)Math.Max(1, _tileAreaW));
            if (side == "right" && leftEdge) next = Tiling.DockSize(next, side, (r.W - dx) / (double)Math.Max(1, _tileAreaW));
            if (side == "bottom" && d.Part == TileTitle) next = Tiling.DockSize(next, side, (r.H - dy) / (double)Math.Max(1, _tileAreaH));
        }
        else if (r.Float && Tiling.FloatOf(space, d.Panel) is { } f)
        {
            double x = f.X, y = f.Y, w = f.W, h = f.H;
            if (d.Part == TileTitle) { x += dx / cw; y += dy / ch; }
            if (rightEdge) w += dx / cw;
            if (leftEdge) { w -= dx / cw; x += dx / cw; }
            if (bottomEdge) h += dy / ch;
            next = Tiling.FloatTo(next, d.Panel, new(x, y, w, h));
        }
        else if (d.Part != TileTitle)
        {
            // A border moves the split boundary that lies on it.
            var sashes = Tiling.Rects(space.Root, new(r.Dock is null ? _tileRects.Where(t => t.Dock == "left").Sum(t => t.W) : 0, 0, cw, ch)).Sashes;
            void Move(bool row_, double at, int delta)
            {
                var s = sashes.FirstOrDefault(s => s.Row == row_ && Math.Abs((row_ ? s.R.X : s.R.Y) - at) <= 1
                    && (row_ ? r.Y >= s.R.Y - 1 && r.Y < s.R.Y + s.R.H : r.X >= s.R.X - 1 && r.X < s.R.X + s.R.W));
                if (s is not null) next = Tiling.Resize(next, s.Path, s.I, delta / Math.Max(1, s.Span));
            }
            if (rightEdge) Move(true, r.X + r.W, dx);
            if (leftEdge) Move(true, r.X, dx);
            if (bottomEdge) Move(false, r.Y + r.H, dy);
        }
        else if (dy != 0 && r.Y > 0)
        {
            return;   // moving a tile happens on release
        }
        _tiles = next;
        Repaint();
    }

    private void ReleaseTile(int row, int col)
    {
        if (_tileDrag is not { } d || _tiles is null) return;
        _tileDrag = null;
        bool moved = Math.Abs(row - d.Row) + Math.Abs(col - d.Col) > 1;
        if (!moved)
        {
            switch (d.Part)
            {
                case TileClose: if (TileCommand(["close", d.Panel]) is { } said) ShowToast(said); break;
                case TileMax: ApplyTiles(Tiling.Max(_tiles, d.Panel)); break;
                case TileFloat: ApplyTiles(Tiling.Float(_tiles, d.Panel)); break;
            }
        }
        else if (d.Part == TileTitle && !d.Rect.Float && d.Rect.Dock is null)
        {
            int x = col - 1, y = row - 1;
            var target = _tileRects.LastOrDefault(r => x >= r.X && x < r.X + r.W && y >= r.Y && y < r.Y + r.H);
            if (target?.Dock is { } side) ApplyTiles(Tiling.Dock(_tiles, d.Panel, side));
            else if (target?.Leaf is { } leaf)
            {
                double fx = (x - target.X + 0.5) / target.W, fy = (y - target.Y + 0.5) / target.H;
                string where = fx < 0.25 ? "left" : fx > 0.75 ? "right" : fy < 0.3 ? "top" : fy > 0.7 ? "bottom" : "center";
                ApplyTiles(Tiling.Move(_tiles, d.Panel, leaf, where));
            }
        }
        Repaint();
    }

    // ---- /tiles ----------------------------------------------------------------------------------

    internal static readonly string[] TileHelp =
    [
        "/tiles                                  list what is open",
        "/tiles open <panel> [left|right|top|bottom|tab|float]   panel: chat, sessions, log, file <path>, <extension>/<id>",
        "/tiles edit [path]                      change a sandbox file by hand: Ctrl+S or F2 saves, Ctrl+R reads again, Esc leaves",
        "                                        (or Enter on a focused file tile; unsaved text is kept, also after closing)",
        "/tiles close [panel]                    closing the last extra tile returns to the normal screen",
        "/tiles focus <panel|left|right|up|down> (F6 cycles; Esc returns to the input box)",
        "/tiles move [panel] <left|right|up|down>",
        "/tiles resize [panel] <left|right|up|down> [steps]",
        "/tiles float [panel]   /tiles max [panel]",
        "/tiles dock <panel> <left|right|bottom>   /tiles dock <left|right|bottom>  (show or hide)",
        "/tiles arrange <dwindle|master|columns|grid>",
        "/tiles workspace <1-4>   /tiles workspace send <1-4> [panel]",
        "/tiles save <name>   /tiles load <name>   /tiles reset",
    ];

    /// <summary>Where saved tile layouts live: <c>Layouts/</c> next to the Configs folder.</summary>
    internal static string TileLayoutsDirectory => Path.Combine(
        Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(PlatformContext.ConfigPath)))!, "Layouts");

    private string? FindTile(string name)
    {
        var all = EveryTile(_tiles ?? Tiling.Empty()).ToList();
        return all.Find(p => p.Equals(name, StringComparison.OrdinalIgnoreCase) || TileTitleText(p).Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? all.Find(p => p.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Run <c>/tiles ...</c> (arguments after the command word). Returns a message for the user, or null.</summary>
    internal string? TileCommand(string[] args)
    {
        if (!_engineFrame) return "Tiles need the full-screen renderer (console.renderEngine = frame).";
        string verb = args.Length == 0 ? "" : args[0].ToLowerInvariant();
        var rest = args.Skip(1).ToList();
        var layout = _tiles ?? Tiling.Open(Tiling.Empty(), ChatTile);
        string? result = null;
        string? Sides(string? s) => s?.ToLowerInvariant() is "left" or "right" or "up" or "down" ? s.ToLowerInvariant() : null;
        switch (verb)
        {
            case "" or "list":
                if (!TilesActive) return "No tiles open. /tiles open sessions | log | file <path> | <extension>/<id>   (/tiles help)"
                    + string.Concat(_edits.Values.Where(e => e.Dirty).Select(e => $"\nUnsaved: {e.FilePath} (/tiles edit <path>)"));
                return "Workspace " + (layout.Cur + 1) + ": " + string.Join(", ", Tiling.PanelsOf(layout.Ws[layout.Cur]))
                    + string.Concat(_edits.Values.Where(e => e.Dirty).Select(e => $" | unsaved: {e.FilePath}"))
                    + string.Concat(Tiling.DockSides.Where(k => layout.Docks[k]!.Open).Select(k => $" | {k} dock: {string.Join(", ", layout.Docks[k]!.Tabs)}"));
            case "help":
                return string.Join("\n", TileHelp);
            case "edit":
                return EditCommand(rest);
            case "reset":
                _tiles = layout;
                _editing = null;
                _autoTiles.Clear(); _hiddenAuto.Clear(); _tileScroll.Clear(); _tileKeys = null; _dockFocus = null;
                bool was = TilesActive;
                _tiles = null;
                if (was) InvalidateFrameRowCounts();
                _frame.Invalidate();
                Repaint();
                return null;
            case "open":
            {
                if (rest.Count == 0) return "Usage: /tiles open <panel> [left|right|top|bottom|tab|float]";
                string? where = null;
                if (rest.Count > 1 && rest[^1].ToLowerInvariant() is "left" or "right" or "top" or "bottom" or "tab" or "float")
                {
                    where = rest[^1].ToLowerInvariant();
                    rest.RemoveAt(rest.Count - 1);
                }
                string panel;
                if (rest[0].Equals("file", StringComparison.OrdinalIgnoreCase))
                {
                    string path = string.Join(' ', rest.Skip(1)).Trim('"');
                    var found = FindFile(path);
                    if (found is null && path.Length > 0 && _edits.ContainsKey(FileTilePrefix + path)) found = path;   // a new file
                    if (found is null) return $"No such file: {path}";
                    panel = FileTilePrefix + found;
                }
                else if (rest[0].ToLowerInvariant() is ChatTile or "conversation") panel = ChatTile;
                else if (rest[0].ToLowerInvariant() is SessionsTile or LogTile) panel = rest[0].ToLowerInvariant();
                else
                {
                    var found = ExtensionPanels.All().Where(p => (p.Extension + "/" + p.Id).Equals(rest[0], StringComparison.OrdinalIgnoreCase)
                        || p.Id.Equals(rest[0], StringComparison.OrdinalIgnoreCase)).ToList();
                    if (found.Count != 1)
                        return $"No panel '{rest[0]}'. Panels: chat, sessions, log, file <path>"
                            + string.Concat(ExtensionPanels.All().Select(p => $", {p.Extension}/{p.Id}"));
                    panel = found[0].Extension + "/" + found[0].Id;
                }
                _autoTiles.Remove(panel);
                _hiddenAuto.Remove(panel);
                if (panel == SessionsTile && where is null && Tiling.DockOf(layout, panel) is null && Tiling.WsOf(layout, panel) < 0) where = "left";
                if (panel == SessionsTile && where is "left" or "right" or "bottom") layout = Tiling.Dock(layout, panel, where);
                else
                {
                    var focus = layout.Ws[layout.Cur].Focus;
                    var at = focus is null ? null : _tileRects.FirstOrDefault(r => r.Panel == focus && r.Dock is null);
                    bool wide = at is null || at.W >= at.H * 2.2;
                    layout = Tiling.Open(layout, panel, where is "left" or "right" or "top" or "bottom" ? where : wide ? "right" : "bottom");
                    var space = layout.Ws[layout.Cur];
                    if (where == "float" && Tiling.FloatOf(space, panel) is null) layout = Tiling.Float(layout, panel);
                    else if (where == "tab" && focus is not null && focus != panel && Tiling.LeafOf(space, focus) is { } leaf)
                        layout = Tiling.Move(layout, panel, leaf.Id!, "center");
                    else if (where is "left" or "right" or "top" or "bottom" && focus is not null && focus != panel && Tiling.LeafOf(space, focus) is { } target)
                        layout = Tiling.Move(layout, panel, target.Id!, where);
                }
                break;
            }
            case "close" or "float" or "max" or "focus" or "move" or "resize":
            {
                if (!TilesActive) return "No tiles open (/tiles open <panel>).";
                var space = layout.Ws[layout.Cur];
                string? dir = rest.Count > 0 && verb is "focus" or "move" or "resize" ? Sides(rest[0]) : null;
                int steps = 1;
                string? name = null;
                if (dir is not null) { if (rest.Count > 1) int.TryParse(rest[1], out steps); }
                else if (rest.Count > 0)
                {
                    name = rest[0];
                    if (rest.Count > 1) dir = Sides(rest[1]);
                    if (rest.Count > 2) int.TryParse(rest[2], out steps);
                }
                if (name is not null)
                {
                    if (FindTile(name) is not { } named) return $"No tile '{name}'.";
                    name = named;
                }
                string? target = name ?? _tileKeys ?? space.Focus;
                if (target is null) return "No tile has the focus.";
                if (verb is "move" or "resize" && dir is null) return $"Usage: /tiles {verb} [panel] <left|right|up|down>";
                if (verb == "close")
                {
                    if (target == ChatTile) return "The conversation stays open. Close the other tiles to get the normal screen back.";
                    if (_autoTiles.Remove(target) || ExtPanel(target) is { } ep && DockedPlacement(ep) != "screen") _hiddenAuto.Add(target);
                    layout = Tiling.Close(layout, target);
                    result = CloseEdit(target);
                    if (_tileKeys == target) { _tileKeys = null; _dockFocus = null; }
                }
                else if (verb == "float") layout = Tiling.Float(layout, target);
                else if (verb == "max") layout = Tiling.Max(layout, target);
                else if (verb == "focus" && dir is null)
                {
                    FocusTile(target);
                    layout = _tiles!;
                }
                else
                {
                    if (name is not null) layout = Tiling.Focus(layout, name);
                    for (int i = 0; i < Math.Clamp(steps, 1, 25); i++)
                        layout = Tiling.Go(layout, Tiling.Rects(layout.Ws[layout.Cur].Root, new(0, 0, Math.Max(1, _tileAreaW), Math.Max(1, _tileAreaH))).Frames, verb, dir!);
                    if (verb == "focus" && layout.Ws[layout.Cur].Focus is { } now)
                    {
                        _tiles = layout;
                        FocusTile(now);
                        layout = _tiles;
                    }
                }
                break;
            }
            case "dock":
            {
                if (rest.Count == 1 && rest[0].ToLowerInvariant() is "left" or "right" or "bottom")
                {
                    var side = rest[0].ToLowerInvariant();
                    if (layout.Docks[side]!.Tabs.Count == 0) return $"The {side} dock is empty (/tiles dock <panel> {side}).";
                    layout = Tiling.ToggleDock(layout, side);
                }
                else if (rest.Count == 2 && rest[1].ToLowerInvariant() is "left" or "right" or "bottom")
                {
                    if ((FindTile(rest[0]) ?? (rest[0] is SessionsTile or LogTile ? rest[0] : null)) is not { } docked) return $"No tile '{rest[0]}'.";
                    _autoTiles.Remove(docked);
                    layout = Tiling.Dock(layout, docked, rest[1].ToLowerInvariant());
                }
                else return "Usage: /tiles dock <panel> <left|right|bottom>, or /tiles dock <left|right|bottom>";
                break;
            }
            case "sessions":
                // The sidebar toggle (bindable): closed -> open and focused, open -> closed.
                if (Tiling.DockOf(layout, SessionsTile) is { } where2 && layout.Docks[where2]!.Open) layout = Tiling.ToggleDock(layout, where2);
                else layout = Tiling.Dock(layout, SessionsTile, Tiling.DockOf(layout, SessionsTile) ?? "left");
                break;
            case "arrange":
                if (rest.Count != 1 || rest[0].ToLowerInvariant() is not ("dwindle" or "master" or "columns" or "grid"))
                    return "Usage: /tiles arrange <dwindle|master|columns|grid>";
                layout = Tiling.Arrange(layout, rest[0].ToLowerInvariant());
                break;
            case "workspace":
            {
                if (rest.Count >= 2 && rest[0].Equals("send", StringComparison.OrdinalIgnoreCase) && int.TryParse(rest[1], out int to) && to is >= 1 and <= 4)
                {
                    var panel = rest.Count > 2 ? FindTile(rest[2]) : layout.Ws[layout.Cur].Focus;
                    if (panel is null) return "No tile to send.";
                    _autoTiles.Remove(panel);
                    layout = Tiling.Send(layout, panel, to - 1);
                }
                else if (rest.Count == 1 && int.TryParse(rest[0], out int n) && n is >= 1 and <= 4) layout = Tiling.Workspace(layout, n - 1);
                else return "Usage: /tiles workspace <1-4>, or /tiles workspace send <1-4> [panel]";
                _tileKeys = null; _dockFocus = null;
                break;
            }
            case "save" or "load":
            {
                if (rest.Count != 1 || !ExtensionPanels.IsValidId(rest[0])) return $"Usage: /tiles {verb} <name> (letters, digits, '-', '_')";
                var file = Path.Combine(TileLayoutsDirectory, rest[0] + ".json");
                try
                {
                    if (verb == "save")
                    {
                        Directory.CreateDirectory(TileLayoutsDirectory);
                        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(layout, Tiling.Json));
                        return $"Saved {file}";
                    }
                    if (!File.Exists(file)) return $"No saved layout '{rest[0]}' in {TileLayoutsDirectory}";
                    var loaded = System.Text.Json.JsonSerializer.Deserialize<TileLayout>(File.ReadAllText(file), Tiling.Json);
                    if (loaded is not { Ws.Count: 4 } || loaded.Cur is < 0 or > 3 || !Tiling.IsSound(loaded)) return $"{file} is not a tile layout.";
                    _autoTiles.Clear(); _hiddenAuto.Clear(); _tileKeys = null; _dockFocus = null;
                    layout = loaded;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    return ex.Message;
                }
                break;
            }
            default:
                return $"Unknown: /tiles {verb} (/tiles help)";
        }
        ApplyTiles(layout);
        if (verb == "sessions" && TilesActive && Tiling.DockOf(_tiles!, SessionsTile) is { } s && _tiles!.Docks[s]!.Open) _tileKeys = SessionsTile;
        Repaint();
        return result;
    }
}
