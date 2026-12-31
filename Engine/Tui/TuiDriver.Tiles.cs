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
        lock (MuxConsole.ConsoleLock)
        {
            if (!Editing) return false;
            _edits[_editing!].Insert(text);
            return true;
        }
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
        if (_starting.Count > 0) AdoptStarted();
        if (_tiles is null) return;
        if (!EveryTile(_tiles).Contains(ChatTile))
        {
            int cur = _tiles.Cur;
            _tiles = Tiling.Workspace(Tiling.Open(Tiling.Workspace(_tiles, 0), ChatTile), cur);
        }
        foreach (var p in EveryTile(_tiles).Where(p => ExtKey(p) is not null && ExtPanel(p) is null && !_starting.ContainsKey(ExtOf(p))).ToList())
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
        var before = _tiles is null ? [] : EveryTile(_tiles).ToList();
        _tiles = next;
        ReleaseTiles(before.Except(EveryTile(next)).ToList());
        SyncTiles();
        if (TilesActive != was)
        {
            if (!TilesActive) { _dockFocus = null; _tileMode = false; _tileKeysShown = false; if (_tileHint) { _tileHint = false; _toast = null; } }
            InvalidateFrameRowCounts();
            _frame.Invalidate();
        }
    }

    // The log, file and sessions tiles change on their own; the idle tick repaints them.
    private void PollTiles()
    {
        if (_starting.Count > 0) AdoptStarted();   // also when no tile is left to wait for it
        if (_tileSessionsNew is { } read)
        {
            // The chosen row stays on its session when a newer one appears above it.
            string? chosen = _sessionSel < _tileSessions.Count ? _tileSessions[_sessionSel].Id : null;
            _tilesChanged |= !read.SequenceEqual(_tileSessions) || !_tileSessionsRead;
            (_tileSessions, _tileSessionsNew, _tileSessionsRead) = (read, null, true);
            if (chosen is not null && read.FindIndex(x => x.Id == chosen) is >= 0 and var same) _sessionSel = same;
        }
        if (_tilesChanged) { _tilesChanged = false; Repaint(); }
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
            rects.Add(new(panel, tabs, Tiling.LeafOf(space, panel)?.Id, null, false, x, y, w, h));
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
        : ExtPanel(panel)?.Title ?? _starting.GetValueOrDefault(ExtOf(panel))?.App.Title ?? panel;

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
            if (r.H >= 2)
            {
                string hint = focused ? TileHint(r.Panel, inner - 2) : "";
                int line = inner - (hint.Length == 0 ? 0 : TuiMarkup.Width(hint) + 2);
                Put(r.Y + r.H - 1, r.X, r.W, TuiMarkup.ToAnsi($"[{edge}]\u2570{new string('\u2500', Math.Max(0, line - 1))}[/]"
                    + (hint.Length == 0 ? "" : $"[{(_tileMode ? TuiComponents.Accent : TuiComponents.Muted)}] {hint} [/]") + $"[{edge}]{(line > 0 ? "\u2500" : "")}\u256f[/]"));
            }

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

        // Where a dragged tile would land, and the key overview: over everything.
        void Panel(int x, int y, int w, int h, string name, IReadOnlyList<string> lines)
        {
            string label = TuiMarkup.TruncatePlain(name, Math.Max(1, w - 6));
            Put(y, x, w, TuiMarkup.ToAnsi($"[{TuiComponents.Accent}]\u256d\u2500 {Spectre.Console.Markup.Escape(label)} {new string('\u2500', Math.Max(0, w - 5 - TuiMarkup.Width(label)))}\u256e[/]"));
            for (int i = 1; i < h - 1; i++)
                Put(y + i, x, w, TuiMarkup.ToAnsi($"[{TuiComponents.Accent}]\u2502[/]") + TuiMarkup.SliceCells(i <= lines.Count ? TuiMarkup.ToAnsi(" " + lines[i - 1]) : "", 0, w - 2) + TuiMarkup.ToAnsi($"[{TuiComponents.Accent}]\u2502[/]"));
            Put(y + h - 1, x, w, TuiMarkup.ToAnsi($"[{TuiComponents.Accent}]\u2570{new string('\u2500', w - 2)}\u256f[/]"));
        }
        if (_tileDrop is { } drop && drop.W >= 8 && drop.H >= 2) Panel(drop.X, drop.Y, drop.W, drop.H, drop.Label, []);
        if (_tileKeysShown)
        {
            var lines = TileKeyLines();
            int w = Math.Min(width, 64), h = Math.Min(areaH, lines.Count + 2);
            if (h >= 3)
            {
                Panel((width - w) / 2, (areaH - h) / 2, w, h, "keys for tiles", lines);
                hits.Add(new HitRegion((areaH - h) / 2 + 1, (width - w) / 2 + 1, h, w, MouseTargetKind.Tile, TileBody, ChatTile));   // a click closes it
            }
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
        if (ExtKey(panel) is not null && _starting.GetValueOrDefault(ExtOf(panel)) is { } starting) return Clip(StartingLines(starting, width));
        string muted = TuiComponents.Muted;
        if (panel == SessionsTile)
        {
            LoadTileSessions();
            var lines = new List<string>();
            var threads = ServeThreads.List();
            foreach (var th in threads) lines.Add($" [{TuiComponents.Accent}]\u25cf[/] {Spectre.Console.Markup.Escape(th.Agent + "  " + th.Id)}  [{muted}]thread[/]");
            if (_tileSessions.Count == 0) lines.Add($" [{muted}]{(_tileSessionsRead ? "no saved sessions" : "reading the sessions \u2026")}[/]");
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

    private bool _tileSessionsRead;
    private volatile List<(string Id, string Label)>? _tileSessionsNew;   // read in the background; the idle tick takes it over
    private int _tileSessionsLoading;

    // Reading hundreds of saved sessions takes seconds, so never on the paint.
    private void LoadTileSessions()
    {
        if (_tileSessionsAt != long.MinValue && MouseClock() - _tileSessionsAt < 5000 || Interlocked.Exchange(ref _tileSessionsLoading, 1) != 0) return;
        _tileSessionsAt = MouseClock();
        _ = Task.Run(() =>
        {
            try
            {
                _tileSessionsNew = CliCmdUtils.GetResumableSessions()
                    .Select(s => (s.Id, Label: Plain(s.Tag is { Length: > 0 } tag ? tag : s.Preview is { Length: > 0 } pv ? pv : s.Id))).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _tileSessionsNew = []; }
            finally { Volatile.Write(ref _tileSessionsLoading, 0); }
        });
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
        // From the input box first to the tile that was used or opened last.
        if (_tileKeys is null && !back && _tiles!.Ws[_tiles.Cur].Focus is { } last && last != ChatTile && order.Contains(last)) { FocusTile(last); return true; }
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
        // The prompt loop holds no lock, and the timer paints the same tiles.
        lock (MuxConsole.ConsoleLock) return TileKey(key);
    }

    private bool TileKey(ConsoleKeyInfo key)
    {
        if (!_engineFrame) return false;
        foreach (var (action, command) in TileActions)
            if (KeyBinds.Matches(action, key))
            {
                if (TileCommand(command) is { } why) ShowToast(why);
                return true;
            }
        if (!TilesActive) return false;
        if (_tileKeysShown)
        {
            _tileKeysShown = false;
            if (key.Key is ConsoleKey.Escape or ConsoleKey.F1 or ConsoleKey.Enter) return true;
        }
        if (key.Key == ConsoleKey.F6) { CycleTiles(key.Modifiers.HasFlag(ConsoleModifiers.Shift)); return true; }
        // Only while tiles are open, and never a key the user has given to something else.
        if (key.Key is ConsoleKey.F1 or ConsoleKey.F7 or ConsoleKey.F8 or ConsoleKey.F9 && key.Modifiers == 0 && !KeyBinds.Current.Values.Any(b => b.Matches(key)))
        {
            switch (key.Key)
            {
                case ConsoleKey.F1: _tileKeysShown = true; break;
                case ConsoleKey.F7: _tileMode = !_tileMode; break;
                case ConsoleKey.F8: Do("max"); break;
                default: Do("close"); break;
            }
            return true;
        }
        // A control chord still means what it always means (cancel, clear); it ends the mode.
        if (_tileMode && key.Modifiers.HasFlag(ConsoleModifiers.Control) && key.Key is not (ConsoleKey.LeftArrow or ConsoleKey.RightArrow or ConsoleKey.UpArrow or ConsoleKey.DownArrow)) _tileMode = false;
        if (_tileMode) { ArrangeKey(key); return true; }
        if (_tileKeys is not { } panel) return false;
        if (key.Key == ConsoleKey.Escape) { _tileKeys = null; _dockFocus = null; _editing = null; return true; }
        if (Editing) return HandleEditKey(key);
        if (ExtPanel(panel) is null && _starting.GetValueOrDefault(ExtOf(panel)) is { } starting)
        {
            if (key.Key == ConsoleKey.Enter) { if (!starting.Busy) StartApp(starting.App, panel); return true; }
            _tileKeys = null;
            return false;
        }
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

    private bool _tileMode;         // F7: arrows and letters arrange the tiles until Esc
    private bool _tileKeysShown;    // F1: the key overview is over the tiles
    private bool _tileHint;         // the toast on screen is the first-use hint

    private void Do(params string[] command) { if (TileCommand(command) is { } said) ShowToast(said); }

    // Arrange mode: plain keys, because terminals disagree about chords.
    private void ArrangeKey(ConsoleKeyInfo key)
    {
        char c = char.ToLowerInvariant(key.KeyChar);
        string? dir = key.Key switch
        {
            ConsoleKey.LeftArrow => "left", ConsoleKey.RightArrow => "right", ConsoleKey.UpArrow => "up", ConsoleKey.DownArrow => "down", _ => null,
        };
        if (dir is not null) Do(key.Modifiers.HasFlag(ConsoleModifiers.Control) ? "resize" : key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? "move" : "focus", dir);
        else if ("wasd".IndexOf(c) is >= 0 and var m) Do("move", new[] { "up", "left", "down", "right" }[m]);
        else if ("hjkl".IndexOf(c) is >= 0 and var r) Do("resize", new[] { "left", "down", "up", "right" }[r]);
        else if (c is >= '1' and <= '4') Do("workspace", c.ToString());
        else if (c == 'x') Do("close");
        else if (c == 'z') Do("max");
        else if (c == 'f') Do("float");
        else if (c == 'g') Do("arrange", TilePresets[_preset++ % TilePresets.Length].Preset);
        else if (c == '?') _tileKeysShown = true;
        else if (key.Key is ConsoleKey.Escape or ConsoleKey.Enter || c == 'q') _tileMode = false;
    }

    private int _preset;

    private static List<string> TileKeyLines()
    {
        string K(string keys, string does) => $"[{TuiComponents.Accent}]{keys.PadRight(17)}[/][{TuiComponents.Text}]{does}[/]";
        string H(string title) => $"[{TuiComponents.Muted}]{title}[/]";
        var lines = new List<string>
        {
            K("F6  Shift+F6", "next or previous tile"), K("Esc", "back to the input box"), K("F8", "full size, and back"), K("F9", "close the tile"),
            K("F7", "arrange; then, until Esc:"),
            K("  arrows", "choose a tile"), K("  Shift+arrows", "move it (or w a s d)"), K("  Ctrl+arrows", "size it (or h j k l)"),
            K("  g f z x 1-4", "arrange, float, full, close, workspace"),
            K("/tiles", "open something else"),
            H("Mouse: drag a title to move, a border to size;"), H("the buttons float, enlarge and close."),
        };
        lines.AddRange(TileActions.Select(a => KeyBinds.Current[a.Action]).Where(b => b.Combination.Count > 0).Take(4).Select(b => K(b.Label, b.Description)));
        return lines;
    }

    // The keys that matter for the tile in use, as much as fits its bottom border.
    private string TileHint(string panel, int room)
    {
        string[] tries = _tileMode
            ? ["ARRANGE  arrows choose \u00b7 Shift moves \u00b7 Ctrl sizes \u00b7 g f z x \u00b7 Esc done", "ARRANGE  arrows \u00b7 Shift moves \u00b7 Ctrl sizes \u00b7 Esc", "ARRANGE \u00b7 Esc", "Esc"]
            : _tileKeys == panel
                ? ["Esc input box \u00b7 F6 next \u00b7 F7 move/size \u00b7 F8 full \u00b7 F9 close \u00b7 F1 keys", "Esc back \u00b7 F6 next \u00b7 F9 close \u00b7 F1 keys", "Esc back \u00b7 F1 keys", "F1 keys"]
                : ["F6 next \u00b7 F7 move/size \u00b7 F8 full \u00b7 F9 close \u00b7 F1 keys", "F6 next \u00b7 F9 close \u00b7 F1 keys", "F6 next \u00b7 F1 keys", "F1 keys"];
        return tries.FirstOrDefault(t => TuiMarkup.Width(t) + 2 <= room) ?? "";
    }

    /// <summary>One line, the first time tiles are used on this install.</summary>
    internal void HintFirstTile()
    {
        if (!TilesActive) return;
        var seen = Path.Combine(TileLayoutsDirectory, ".hint");
        try
        {
            if (File.Exists(seen)) return;
            Directory.CreateDirectory(TileLayoutsDirectory);
            File.WriteAllText(seen, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        ShowToast("Your first tile. F6 goes to it, F9 closes it, F1 shows all keys.");
        _toastUntil = DateTime.UtcNow.AddSeconds(20);
        _tileHint = true;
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
        if (_tileKeysShown) { _tileKeysShown = false; Repaint(); return; }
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
        // Moving happens on release; until then the place it would take is shown.
        _tileDrop = d.Part == TileTitle && !r.Float && r.Dock != "bottom" && Math.Abs(dx) + Math.Abs(dy) > 1 ? DropAt(row, col, d.Panel) : null;
        _tiles = next;
        Repaint();
    }

    // What dropping a title on a cell does: the target, the cells it would take, and that in words.
    private sealed record DropSpot(TileRect Target, string Where, int X, int Y, int W, int H, string Label);
    private DropSpot? _tileDrop;

    private DropSpot? DropAt(int row, int col, string panel)
    {
        int x = col - 1, y = row - 1;
        if (_tileRects.LastOrDefault(r => x >= r.X && x < r.X + r.W && y >= r.Y && y < r.Y + r.H && (!r.Float || r.Panel != panel)) is not { } t) return null;
        if (t.Dock is { } side) return new(t, side, t.X, t.Y, t.W, t.H, side + " sidebar");
        if (t.Leaf is null || t.Tabs is [var only] && only == panel) return null;
        double fx = (x - t.X + 0.5) / t.W, fy = (y - t.Y + 0.5) / t.H;
        string where = fx < 0.25 ? "left" : fx > 0.75 ? "right" : fy < 0.3 ? "top" : fy > 0.7 ? "bottom" : "center";
        int w = where is "left" or "right" ? t.W / 2 : t.W, h = where is "top" or "bottom" ? t.H / 2 : t.H;
        return new(t, where, where == "right" ? t.X + t.W - w : t.X, where == "bottom" ? t.Y + t.H - h : t.Y, w, h, where == "center" ? "as a tab" : where);
    }

    private void ReleaseTile(int row, int col)
    {
        if (_tileDrag is not { } d || _tiles is null) return;
        _tileDrag = null;
        _tileDrop = null;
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
        else if (d.Part == TileTitle && !d.Rect.Float && d.Rect.Dock != "bottom" && DropAt(row, col, d.Panel) is { } drop)
        {
            ApplyTiles(drop.Target.Dock is not null ? Tiling.Dock(_tiles, d.Panel, drop.Where) : Tiling.Move(_tiles, d.Panel, drop.Target.Leaf!, drop.Where));
        }
        Repaint();
    }

    // ---- /tiles ----------------------------------------------------------------------------------

    /// <summary><c>/tiles help</c>.</summary>
    internal static readonly string[] TileHelp =
    [
        "Tiles put apps, files, the log or your sessions next to the conversation.",
        "",
        "  /tiles                       choose from a list",
        "  /tiles vault                 open something by its name; add left, right, top, bottom, tab or float",
        "  /tiles open file notes.md    open a file; /tiles edit notes.md changes it",
        "  /tiles close vault           close one; /tiles reset closes all",
        "  /tiles arrange grid          also columns, master, dwindle; /tiles workspace 2 for more room",
        "  /tiles save work             keep this layout; /tiles load work brings it back",
        "",
        "Keys with tiles open: F6 next, F7 move and size, F8 full size, F9 close, F1 all keys. The mouse works too.",
        "Every command: /tiles help all",
    ];

    /// <summary><c>/tiles help all</c>: the reference.</summary>
    internal static readonly string[] TileReference =
    [
        "/tiles list                             what is open",
        "/tiles open <name> [left|right|top|bottom|tab|float]   chat, sessions, log, file <path>, an app or extension",
        "/tiles edit [path]                      change a sandbox file: Ctrl+S or F2 saves, Ctrl+R reads again, Esc leaves",
        "                                        (or Enter on a focused file tile; unsaved text is kept, also after closing)",
        "/tiles close [name]                     closing the last extra tile returns to the normal screen",
        "/tiles focus <name|left|right|up|down>  F6 cycles; Esc returns to the input box",
        "/tiles move [name] <left|right|up|down> [steps]     /tiles resize [name] <left|right|up|down> [steps]",
        "/tiles float [name]   /tiles max [name]",
        "/tiles dock <name> <left|right|bottom>  pin it as a sidebar; /tiles dock <side> shows or hides that sidebar",
        "/tiles arrange <dwindle|master|columns|grid>",
        "/tiles workspace <1-4>                  /tiles workspace send <1-4> [name]",
        "/tiles save <name>   /tiles load <name>   /tiles reset   /tiles keys",
        "Names: any case, the title or the start of it. Keys of your own for each action: /keybinds",
    ];

    /// <summary>Where saved tile layouts live: <c>Layouts/</c> next to the Configs folder.</summary>
    internal static string TileLayoutsDirectory => Path.Combine(
        Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(PlatformContext.ConfigPath)))!, "Layouts");

    // An open tile by id, title, app name or file name.
    private string? FindTile(string name) =>
        Named(EveryTile(_tiles ?? Tiling.Empty()), p => [p, TileTitleText(p), TileName(p), p[(p.LastIndexOf('/') + 1)..]], name).FirstOrDefault();

    private string NoTile(string name) => $"No tile is called '{name}'."
        + (Nearest(EveryTile(_tiles ?? Tiling.Empty()).SelectMany(p => new[] { TileName(p), TileTitleText(p) }), name) is { } near ? $" Did you mean {near}?" : " /tiles list shows what is open.");

    private string? _tilePick;   // a name that fits several: the caller shows the list for it

    /// <summary>The words the picker should be opened with, once, or null.</summary>
    internal string? TakeTilePick() { var pick = _tilePick; _tilePick = null; return pick; }

    private static string? Side(string? s, bool open) => s?.ToLowerInvariant() switch
    {
        "left" => "left", "right" => "right",
        "up" or "top" => open ? "top" : "up", "down" or "bottom" => open ? "bottom" : "down",
        "tab" when open => "tab", "float" when open => "float", _ => null,
    };

    // The panel the user means by these words, or why there is none. An app that is not running is started.
    private string? Resolve(List<string> words, string typed, out string? why)
    {
        why = null;
        string name = string.Join(' ', words).Trim('"');
        if (words[0].Equals("file", StringComparison.OrdinalIgnoreCase) && words.Count > 1)
        {
            string path = string.Join(' ', words.Skip(1)).Trim('"');
            var found = FindFile(path);
            if (found is null && _edits.ContainsKey(FileTilePrefix + path)) found = path;   // a new file
            if (found is null) why = $"No such file: {path}";
            return found is null ? null : FileTilePrefix + found;
        }
        if (words is [var word] && word.Equals("file", StringComparison.OrdinalIgnoreCase)) { why = "Which file? /tiles open file <path>"; return null; }
        var targets = TileTargets();
        var match = Named(targets, t => t.Words, name);
        if (match.Count == 0 && FindFile(name) is { } file) return FileTilePrefix + file;
        if (match.Count == 0)
        {
            bool verb = typed != "open";
            var near = Nearest(targets.SelectMany(t => t.Words.Where(w => !w.Contains('/'))).Concat(verb ? TileVerbs.Select(v => v.Verb) : []), name);
            if (near is null && verb && words.Count > 1 && Nearest(TileVerbs.Select(v => v.Verb), words[0]) is { } known) near = known + " " + string.Join(' ', words.Skip(1));
            why = $"Nothing is called '{name}'." + (near is not null ? $" Did you mean /tiles {near}?" : " /tiles shows everything that can be opened.");
            return null;
        }
        if (match.Count > 1)
        {
            _tilePick = name;
            why = $"'{name}' fits several: {string.Join(", ", match.Take(6).Select(t => t.App?.Name ?? TileName(t.Panel)))}.";
            return null;
        }
        if (match[0].App is { } app)
        {
            if (app.Blocked is { } blocked) { why = blocked; return null; }
            if (_agentAsks) { why = $"{app.Name} is not running. Open it first (app_open)."; return null; }
            string panel = _starting.GetValueOrDefault(app.Name)?.Panel ?? match[0].Panel;
            StartApp(app, panel);
            return panel;
        }
        return match[0].Panel;
    }

    private bool _agentAsks;

    /// <summary><see cref="TileCommand"/> for an agent: nothing is started, no list is asked for, the keyboard stays.</summary>
    internal string? AgentTileCommand(string[] args)
    {
        var (keys, dock, editing) = (_tileKeys, _dockFocus, _editing);
        _agentAsks = true;
        try { return TileCommand(args); }
        finally
        {
            _agentAsks = false;
            _tilePick = null;
            if (keys is null || _tiles is { } t && EveryTile(t).Contains(keys)) (_tileKeys, _dockFocus, _editing) = (keys, dock, editing);
            Repaint();
        }
    }

    /// <summary>Run <c>/tiles ...</c> (arguments after the command word). Returns a message for the user, or null.</summary>
    internal string? TileCommand(string[] args)
    {
        if (!_engineFrame) return "Tiles need the full-screen renderer (console.renderEngine = frame).";
        string verb = args.Length == 0 ? "" : args[0].ToLowerInvariant();
        var rest = args.Skip(1).ToList();
        var layout = _tiles ?? Tiling.Open(Tiling.Empty(), ChatTile);
        string? result = null;
        // Other words for the same, and "<name> open".
        verb = verb switch { "full" or "fullscreen" or "maximize" => "max", "ws" => "workspace", "?" => "help", "off" or "exit" or "quit" => "reset", _ => verb };
        if (verb.Length > 0 && verb is not ("list" or "help" or "keys" or "reset" or "next") && TileVerbs.All(v => v.Verb != verb) && !(verb == SessionsTile && rest.Count == 0))
        {
            rest = args.ToList();
            verb = "open";
        }
        switch (verb)
        {
            case "" or "list":
                if (!TilesActive) return "No tiles are open. /tiles sessions, /tiles log or the name of an app opens one (/tiles help)."
                    + string.Concat(_edits.Values.Where(e => e.Dirty).Select(e => $"\nUnsaved: {e.FilePath} (/tiles edit <path>)"));
                return "Workspace " + (layout.Cur + 1) + ": " + string.Join(", ", Tiling.PanelsOf(layout.Ws[layout.Cur]))
                    + string.Concat(_edits.Values.Where(e => e.Dirty).Select(e => $" | unsaved: {e.FilePath}"))
                    + string.Concat(Tiling.DockSides.Where(k => layout.Docks[k]!.Open).Select(k => $" | {k} dock: {string.Join(", ", layout.Docks[k]!.Tabs)}"));
            case "help":
                return string.Join("\n", rest is ["all"] ? TileReference : TileHelp);
            case "keys":
                if (!TilesActive) return "The keys for tiles work once one is open:\n" + string.Join("\n", TileKeyLines().Select(TuiMarkup.Plain));
                _tileKeysShown = true;
                Repaint();
                return null;
            case "next":
                CycleTiles(false);
                Repaint();
                return null;
            case "edit":
                return EditCommand(rest);
            case "reset":
                _tiles = layout;
                ReleaseTiles(EveryTile(layout).ToList());
                _editing = null; _tileMode = _tileKeysShown = false;
                _autoTiles.Clear(); _hiddenAuto.Clear(); _tileScroll.Clear(); _tileKeys = null; _dockFocus = null;
                bool was = TilesActive;
                _tiles = null;
                if (was) InvalidateFrameRowCounts();
                _frame.Invalidate();
                Repaint();
                return null;
            case "open":
            {
                string typed = args[0].ToLowerInvariant();
                if (rest.Count > 1 && rest[0].Equals("open", StringComparison.OrdinalIgnoreCase)) rest.RemoveAt(0);
                string? where = rest.Count > 1 ? Side(rest[^1], open: true) : null;
                if (where is not null) rest.RemoveAt(rest.Count - 1);
                if (rest.Count > 1 && rest[^1].Equals("open", StringComparison.OrdinalIgnoreCase)) rest.RemoveAt(rest.Count - 1);
                if (rest.Count == 0) { _tilePick = ""; return "What should open? /tiles shows the list."; }
                if (Resolve(rest, typed, out var why) is not { } panel) return why;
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
                if (!TilesActive) return "No tiles are open. /tiles opens one.";
                var space = layout.Ws[layout.Cur];
                string? dir = null, name = null;
                int steps = 1;
                if (verb is "focus" or "move" or "resize")
                {
                    if (rest.Count > 1 && int.TryParse(rest[^1], out int count)) { steps = count; rest.RemoveAt(rest.Count - 1); }
                    if (rest.Count > 0 && (dir = Side(rest[^1], open: false)) is not null) rest.RemoveAt(rest.Count - 1);
                }
                if (rest.Count > 0)
                {
                    string words = string.Join(' ', rest).Trim('"');
                    if ((name = FindTile(words)) is null) return NoTile(words);
                }
                string? target = name ?? _tileKeys ?? space.Focus;
                if (target is null) return "No tile has the focus.";
                if (verb is "move" or "resize" && dir is null) return $"Where to? /tiles {verb} [name] <left|right|up|down>";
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
                else if (rest.Count >= 2 && rest[^1].ToLowerInvariant() is "left" or "right" or "bottom")
                {
                    var side = rest[^1].ToLowerInvariant();
                    rest.RemoveAt(rest.Count - 1);
                    if ((FindTile(string.Join(' ', rest)) ?? Resolve(rest, "open", out result)) is not { } docked) return result;
                    result = null;
                    _autoTiles.Remove(docked);
                    layout = Tiling.Dock(layout, docked, side);
                }
                else return "Usage: /tiles dock <name> <left|right|bottom>, or /tiles dock <left|right|bottom> to show or hide it";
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
                    var panel = rest.Count > 2 ? FindTile(string.Join(' ', rest.Skip(2))) : layout.Ws[layout.Cur].Focus;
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
                    // Apps of the layout that are not running are started, with the usual rules.
                    foreach (var id in EveryTile(loaded).Where(p => !_agentAsks && ExtKey(p) is not null && ExtPanel(p) is null).ToList())
                        if (_tileApps.FirstOrDefault(a => a.Name == ExtOf(id) && a.Group != TileApps.Installed) is { Blocked: null, State: not "needs your OK" } app) StartApp(app, id);
                    layout = loaded;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    return ex.Message;
                }
                break;
            }
            default:
                return $"Unknown: /tiles {verb} (/tiles help)";   // every other word is taken as a name above
        }
        ApplyTiles(layout);
        if (verb == "sessions" && TilesActive && Tiling.DockOf(_tiles!, SessionsTile) is { } s && _tiles!.Docks[s]!.Open) _tileKeys = SessionsTile;
        Repaint();
        return result;
    }
}
