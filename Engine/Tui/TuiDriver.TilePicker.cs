using MuxSwarm.Engine.Extensions;

namespace MuxSwarm.Engine.Tui;

internal sealed partial class TuiDriver
{
    private static readonly (string Preset, string Title, string Detail)[] TilePresets =
    [
        ("grid", "Grid", "All tiles the same size, in rows"), ("columns", "Columns", "All tiles side by side"),
        ("master", "One large", "The first tile large, the others stacked beside it"), ("dwindle", "Spiral", "Each tile takes half of what is left"),
    ];

    /// <summary>Rows of the tile picker for the typed text.</summary>
    internal List<TilePickerView.Entry> TileEntries(string query)
    {
        var layout = _tiles ?? Tiling.Open(Tiling.Empty(), ChatTile);
        string Where(string panel)
        {
            if (!TilesActive || !EveryTile(layout).Contains(panel)) return "";
            if (Tiling.DockOf(layout, panel) is { } dock) return dock + " sidebar";
            int ws = Tiling.WsOf(layout, panel);
            return ws == layout.Cur ? "a tile here" : $"workspace {ws + 1}";
        }
        var list = new List<TilePickerView.Entry>
        {
            new("Mux", "Conversation", Where(ChatTile), "This conversation", ["open", ChatTile], true, null, [ChatTile]),
            new("Mux", "Sessions", Where(SessionsTile), "Saved sessions; Enter resumes one", ["open", SessionsTile], true, null, [SessionsTile]),
            new("Mux", "Log", Where(LogTile), "Notices and the runtime log", ["open", LogTile], true, null, [LogTile]),
        };
        var open = ExtensionPanels.All();
        list.AddRange(open.Select(p => new TilePickerView.Entry("Open now", p.Title, Where(p.Extension + "/" + p.Id) is { Length: > 0 } at ? at : "open",
            _tileApps.FirstOrDefault(a => a.Name == p.Extension)?.Detail ?? $"Panel of {p.Extension}", ["open", p.Extension + "/" + p.Id], true, null, [p.Extension, p.Id])));
        list.AddRange(EveryTile(layout).Where(p => p.StartsWith(FileTilePrefix, StringComparison.Ordinal)).Select(p =>
            new TilePickerView.Entry("Open now", TileName(p), Where(p), p[FileTilePrefix.Length..], ["open", "file", p[FileTilePrefix.Length..]], true, null, [p])));
        foreach (var group in new[] { TileApps.Installed, TileApps.Shipped })
            list.AddRange(_tileApps.Where(a => a.Group == group && open.All(p => p.Extension != a.Name)).OrderBy(a => a.Title, StringComparer.OrdinalIgnoreCase)
                .Select(a => new TilePickerView.Entry(group, a.Title, a.HasTerminalView ? a.State : "web page only", a.Detail, ["open", a.Name + "/" + a.View], true,
                    a.Blocked, [a.Name, .. a.Command is { } c ? new[] { c } : []])));
        // Files only once something is typed: a workspace has thousands.
        if (query.Length > 1)
            list.AddRange(TuiComponents.RankFiles(query, _files).Take(12).Select(f =>
                new TilePickerView.Entry("Files", Path.GetFileName(f), "", f, ["open", "file", ToAbsoluteWorkspacePath(f)], true)));
        foreach (var e in _edits.Values.Where(e => e.Dirty))
            list.Add(new("Files", Path.GetFileName(e.FilePath), "unsaved text", e.FilePath, ["edit", e.FilePath], false, null, ["unsaved"]));
        if (TilesActive && Tiling.Leaves(layout.Ws[layout.Cur].Root).Count > 1)
            list.AddRange(TilePresets.Select(p => new TilePickerView.Entry("Arrange the tiles", p.Title, "", p.Detail, ["arrange", p.Preset], false, null, [p.Preset, "arrange"])));
        for (int i = 0; i < 4; i++)
        {
            var names = Tiling.PanelsOf(layout.Ws[i]).Select(TileTitleText).ToList();
            if (i > 0 && !TilesActive && names.Count == 0 && query.Length == 0) continue;
            if (i == 0 && !TilesActive) continue;
            list.Add(new("Workspaces", $"Workspace {i + 1}", i == layout.Cur ? "you are here" : "", names.Count == 0 ? "Empty" : string.Join(", ", names), ["workspace", "" + (i + 1)], false, null, ["workspace"]));
        }
        foreach (var name in SavedTiles()) list.Add(new("Saved layouts", name, "", "Open this layout, with its extensions", ["load", name], false, null, ["layout"]));
        if (TilesActive && ExtensionPanels.IsValidId(query))
            list.Add(new("Saved layouts", $"Save as \"{query}\"", "", "Keep the tiles as they are now under this name", ["save", query]));
        if (TilesActive)
        {
            list.Add(new("More", "Keys", "", "Show the keys for tiles (F1)", ["keys"], false, null, ["help", "shortcuts"]));
            list.Add(new("More", "Close all tiles", "", "Back to the normal screen; unsaved text is kept", ["reset"], false, null, ["reset", "normal"]));
        }
        return [.. list.GroupBy(e => e.Group).SelectMany(g => g)];
    }

    private static List<string> SavedTiles()
    {
        try
        {
            return Directory.Exists(TileLayoutsDirectory)
                ? [.. Directory.GetFiles(TileLayoutsDirectory, "*.json").Select(f => Path.GetFileNameWithoutExtension(f)).Order(StringComparer.OrdinalIgnoreCase)] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Run the tile picker on the shared pump. False when the screen belongs to something else;
    /// <paramref name="command"/> is what the user chose, or null after Esc.</summary>
    internal bool RunTilePicker(TilePickerView view, out string[]? command, ConsoleInputPump? input = null)
    {
        command = null;
        var pump = input ?? ConsoleInputPump.Current;
        if (pump is null || pump.Disposed || !_engineFrame) return false;
        bool previousPrompt, previousModal;
        lock (MuxConsole.ConsoleLock)
        {
            if (_suspended || _shuttingDown || _navActive || _promptModalActive || _agentViewActive
                || _jobViewActive || _workflowViewActive || ConsoleInputPump.PromptActive || ConsoleInputPump.ModalActive)
                return false;
            previousPrompt = ConsoleInputPump.PromptActive;
            previousModal = ConsoleInputPump.ModalActive;
            _navActive = true;
            ConsoleInputPump.PromptActive = true;
            ConsoleInputPump.ModalActive = true;
            _modalPresenting = true;
            ApplyMouseMode();
        }
        var hits = new MouseHitMap();
        var clicks = new MouseClickTracker();
        try
        {
            while (!pump.Disposed && !_shuttingDown)
            {
                int outerW = Math.Max(1, _term.Width - 1), outerH = Math.Max(1, _term.Height);
                var (width, height) = ViewFrame.Inner(outerW, outerH);
                ViewFrame.Prepare(hits, outerW, outerH);
                var marked = ViewFrame.Wrap(view.Render(width, height, hits), outerW, outerH).ToList();
                Speech.VoiceBridge.PanelShown("tile picker", marked);
                var rows = marked.Select(TuiMarkup.ToAnsi).ToList();
                lock (MuxConsole.ConsoleLock) _frame.Present(rows);
                if (!pump.TryTake(out var ev, 100)) continue;
                switch (ev.Kind)
                {
                    case ConsoleInputPump.EventKind.Paste or ConsoleInputPump.EventKind.InferredPaste:
                        if (ev.PasteText is { } text) view.Paste(text);
                        continue;
                    case ConsoleInputPump.EventKind.Wheel:
                        if (ev.WheelDir != 0) view.Handle(new ConsoleKeyInfo('\0', ev.WheelDir > 0 ? ConsoleKey.UpArrow : ConsoleKey.DownArrow, false, false, false), 1);
                        continue;
                    case ConsoleInputPump.EventKind.Mouse:
                        if (!clicks.Feed(ev, hits, out var hit, out _, out _, out int count) || hit.Kind != MouseTargetKind.PickerItem) continue;
                        if (hit.Payload < 0) command = view.Choose(TilePickerView.Actions[-1 - hit.Payload].Side);
                        else
                        {
                            view.ClickItem(hit.Payload);
                            if (count == 2) command = view.Choose(null);
                        }
                        break;
                    case ConsoleInputPump.EventKind.Key:
                        (bool close, command) = view.Handle(ev.Key, Math.Max(1, height - 8));
                        if (close) return true;
                        break;
                    default: continue;
                }
                if (command is not null) return true;
            }
            return true;
        }
        finally
        {
            lock (MuxConsole.ConsoleLock)
            {
                _modalPresenting = false;
                ApplyMouseMode();
                _frame.Invalidate();
                _navActive = false;
                Speech.VoiceBridge.PanelClosed();
                ConsoleInputPump.ModalActive = previousModal;
                ConsoleInputPump.PromptActive = previousPrompt;
                Repaint();
            }
        }
    }

    // ---- completion while typing /tiles and /extensions -------------------------------------------

    private static readonly (string Verb, string Detail)[] TileVerbs =
    [
        ("open", "open something as a tile"), ("close", "close a tile"), ("focus", "go to a tile"), ("move", "move a tile"), ("resize", "make a tile larger or smaller"),
        ("max", "full size, and back"), ("float", "in front of the others, and back"), ("dock", "pin to a side of the window"), ("arrange", "grid, columns, master, dwindle"),
        ("workspace", "1 to 4; send moves a tile there"), ("edit", "change a file"), ("save", "keep this layout"), ("load", "open a saved layout"),
        ("list", "what is open"), ("keys", "all keys"), ("help", "short help"), ("reset", "close all tiles"),
    ];
    private static readonly string[] OpenSides = ["left", "right", "top", "bottom", "tab", "float"], Directions = ["left", "right", "up", "down"];

    /// <summary>Completions for the text after <c>/tiles </c> or <c>/extensions </c>: the whole new text, and what it means.</summary>
    internal List<(string Text, string Detail)> TileCompletions(string line)
    {
        lock (MuxConsole.ConsoleLock) return Complete(line);
    }

    private List<(string Text, string Detail)> Complete(string line)
    {
        bool extensions = !line.StartsWith("/tiles ", StringComparison.OrdinalIgnoreCase);
        string tail = line[(line.IndexOf(' ') + 1)..].TrimStart();
        int cut = tail.LastIndexOf(' ') + 1;
        string before = tail[..cut], typed = tail[cut..];
        var done = before.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var known = TileAppsSoon();
        List<(string Text, string Detail)> Of(IEnumerable<(string Word, string Detail, string? Also)> items)
        {
            var all = items.ToList();
            var found = typed.Length == 0 ? all : Named(all, i => i.Also is null ? [i.Word] : [i.Word, i.Also], typed);
            return [.. found.Select(i => (before + i.Word, i.Detail))];
        }
        IEnumerable<(string, string, string?)> Plain(IEnumerable<string> words) => words.Select(w => (w, "", (string?)null));
        IEnumerable<(string, string, string?)> Targets() => TileTargets().Select(t =>
            (t.App?.Name ?? TileName(t.Panel), t.App is { } a ? $"{a.Title}: {a.Detail}" : t.Title, (string?)t.Title));
        IEnumerable<(string, string, string?)> Tiles() => EveryTile(_tiles ?? Tiling.Empty()).Where(p => TilesActive && !TileName(p).Contains(' ')).Select(p => (TileName(p), TileTitleText(p), (string?)TileTitleText(p)));
        string verb = done.Length == 0 ? "" : done[0].ToLowerInvariant();
        if (extensions)
            return verb switch
            {
                "" => Of([("open", "start it and show it", null), ("close", "turn it off; its data stays", null), ("update", "take the newer version", null), ("on", "turn extensions on, for an agent too", null),
                    ("new", "make one", null), ("reload", "read them from disk again", null), ("list", "everything as text", null), ("enable", "turn an installed one on", null),
                    ("disable", "turn an installed one off", null), ("trust", "let its code run", null), ("untrust", "stop its code", null)]),
                "open" or "close" or "update" when done.Length == 1 => Of(known.Where(a => a.Restarts && (verb != "close" || a.State == "on") && (verb != "update" || a.Group == TileApps.Shipped))
                    .Select(a => (a.Name, $"{a.Title}: {a.Detail}", (string?)a.Title))),
                "enable" or "disable" or "trust" or "untrust" when done.Length == 1 => Of(known.Where(a => a.Group == TileApps.Installed).Select(a => (a.Name, $"{a.Title}: {a.Detail}", (string?)a.Title))),
                _ => [],
            };
        if (verb == "") return Of(TileVerbs.Select(v => (v.Verb, v.Detail, (string?)null)).Concat(Targets()));
        bool isVerb = TileVerbs.Any(v => v.Verb == verb);
        if (!isVerb) return done.Length == 1 ? Of(Plain(OpenSides)) : [];
        return (verb, done.Length) switch
        {
            ("open", 1) => Of(Targets().Append(("file", "a file, by its path", null))),
            ("open", 2) when done[1] != "file" => Of(Plain(OpenSides)),
            ("close" or "max" or "float", 1) => Of(Tiles()),
            ("focus" or "move" or "resize", 1) => Of(Plain(Directions).Concat(Tiles())),
            ("move" or "resize", 2) when !Directions.Contains(done[1]) => Of(Plain(Directions)),
            ("dock", 1) => Of(Plain(Tiling.DockSides).Concat(Targets())),
            ("dock", 2) when !Tiling.DockSides.Contains(done[1]) => Of(Plain(Tiling.DockSides)),
            ("arrange", 1) => Of(TilePresets.Select(p => (p.Preset, p.Detail, (string?)p.Title))),
            ("workspace", 1) => Of(Plain(["1", "2", "3", "4", "send"])),
            ("workspace", 2) when done[1] == "send" => Of(Plain(["1", "2", "3", "4"])),
            ("load", 1) => Of(Plain(SavedTiles())),
            ("help", 1) => Of([("all", "every command", null)]),
            _ => [],
        };
    }

    // Completion rows under the input box, in the look of the /agent list.
    private List<string> TileCompletionRows(int width)
    {
        var items = TileCompletions(_editor.Buffer);
        var rows = new List<string>();
        int window = 8, top = Math.Clamp(_paletteSel - window / 2, 0, Math.Max(0, items.Count - window));
        int nameW = items.Count == 0 ? 0 : Math.Min(40, items.Max(i => TuiMarkup.Width(i.Text)));
        for (int i = top; i < items.Count && i < top + window; i++)
        {
            string name = TuiMarkup.TruncatePlain(items[i].Text, nameW), detail = TuiMarkup.TruncatePlain(items[i].Detail, Math.Max(1, width - nameW - 8));
            name = Spectre.Console.Markup.Escape(name + new string(' ', Math.Max(0, nameW - TuiMarkup.Width(name))));
            detail = Spectre.Console.Markup.Escape(detail);
            rows.Add(i == _paletteSel ? $"  {TuiComponents.PaletteSel} [{RegionStyle.Color("palette.itemFg")}]{name}[/]  [{TuiComponents.Text}]{detail}[/]"
                : $"    [{TuiComponents.Accent}]{name}[/]  [{TuiComponents.Muted}]{detail}[/]");
        }
        if (items.Count > top + window) rows.Add($"    [{TuiComponents.Dim}]{RegionStyle.Glyph("palette.down")} {items.Count - top - window} more[/]");
        return rows;
    }
}
