using MuxSwarm.Engine.Extensions;

namespace MuxSwarm.Engine.Tui;

/// <summary>Tiles of apps and extensions: finding one by the words the user typed, starting it, and showing what
/// happens until its panel is there.</summary>
internal sealed partial class TuiDriver
{
    // An app whose tile is up before its panel is. Kept until the panel arrives or the tile is closed.
    private sealed class Starting
    {
        internal required TileApp App;
        internal required string Panel;       // the tile's id until the real one is known
        internal string? Why;                 // set = not starting any more: what the tile says
        internal bool Busy, Dropped;          // Dropped: the tile was closed while it started
    }

    private readonly Dictionary<string, Starting> _starting = new(StringComparer.Ordinal);
    private volatile bool _tilesChanged;      // something finished in the background: the idle tick repaints
    private IReadOnlyList<TileApp> _tileApps = [];
    private long _tileAppsAt = long.MinValue;
    private int _tileAppsLoading;

    /// <summary>The apps and extensions as last read from disk.</summary>
    internal void SetTileApps(IReadOnlyList<TileApp> apps) { _tileApps = apps; _tileAppsAt = Environment.TickCount64; }

    // For completion while typing: never waits for the disk.
    private IReadOnlyList<TileApp> TileAppsSoon()
    {
        if ((_tileAppsAt == long.MinValue || Environment.TickCount64 - _tileAppsAt > 5000) && Interlocked.Exchange(ref _tileAppsLoading, 1) == 0)
            _ = Task.Run(() =>
            {
                try { SetTileApps(TileApps.Load()); _tilesChanged = true; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _tileAppsAt = Environment.TickCount64; }
                finally { Volatile.Write(ref _tileAppsLoading, 0); }
            });
        return _tileApps;
    }

    private static string ExtOf(string panel) => ExtKey(panel) is { } key ? key[..key.IndexOf('\u001f')] : "";

    /// <summary>True when a panel is (or is about to be) a tile, so it must not take the whole screen.</summary>
    private bool BelongsToTile(ExtensionPanels.Panel p) =>
        _starting.ContainsKey(p.Extension) || _tiles is { } t && EveryTile(t).Contains(p.Extension + "/" + p.Id);

    // The panel of a starting app has arrived: it takes over the tile that was waiting for it.
    private void AdoptStarted()
    {
        foreach (var s in _starting.Values.ToList())
        {
            if (ExtensionPanels.All().FirstOrDefault(p => p.Extension == s.App.Name) is not { } panel) continue;
            _starting.Remove(s.App.Name);
            if (s.Dropped) { ExtensionPanels.Close(panel.Extension, panel.Id, byUser: true); continue; }
            string id = panel.Extension + "/" + panel.Id;
            if (id != s.Panel && _tiles is not null)
            {
                if (EveryTile(_tiles).Contains(id)) _tiles = Tiling.Close(_tiles, s.Panel);
                else RenameTile(_tiles, s.Panel, id);
            }
            if (_tileKeys == s.Panel) { _tileKeys = id; _dockFocus = (panel.Extension, panel.Id); DockView(panel).FocusForEntry(); }
        }
    }

    private static void RenameTile(TileLayout t, string from, string to)
    {
        void Tabs(List<string> tabs) { for (int i = 0; i < tabs.Count; i++) if (tabs[i] == from) tabs[i] = to; }
        foreach (var w in t.Ws)
        {
            foreach (var leaf in Tiling.Leaves(w.Root)) { Tabs(leaf.Tabs!); if (leaf.Active == from) leaf.Active = to; }
            foreach (var f in w.Floats) if (f.Panel == from) f.Panel = to;
            if (w.Max == from) w.Max = to;
            if (w.Focus == from) w.Focus = to;
        }
        foreach (var side in Tiling.DockSides) { var d = t.Docks[side]!; Tabs(d.Tabs); if (d.Active == from) d.Active = to; }
    }

    // Tiles that are gone: a full-screen panel would otherwise come back over everything.
    private void ReleaseTiles(IEnumerable<string> gone)
    {
        foreach (var id in gone)
        {
            if (ExtPanel(id) is { } p) { if (DockedPlacement(p) == "screen") ExtensionPanels.Close(p.Extension, p.Id, byUser: true); }
            else if (_starting.GetValueOrDefault(ExtOf(id)) is { } s) { if (s.Busy) s.Dropped = true; else _starting.Remove(s.App.Name); }
        }
    }

    // Start an app for its tile. The prompt stays usable; the tile tells what happens.
    private void StartApp(TileApp app, string panel)
    {
        if (_starting.GetValueOrDefault(app.Name) is { Busy: true } running) { running.Dropped = false; return; }
        var s = _starting[app.Name] = new Starting { App = app, Panel = panel, Busy = true };
        var start = TileApps.Start;
        _ = Task.Run(async () =>
        {
            string? why;
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                why = await start(app.Name, limit.Token);
                // The view may still be on its way.
                for (int i = 0; why is null && i < 80 && ExtensionPanels.All().All(p => p.Extension != app.Name); i++) await Task.Delay(100, limit.Token);
                if (why is null && ExtensionPanels.All().All(p => p.Extension != app.Name)) why = TileApps.NoView;
                if (why == TileApps.NoView) why = TileApps.NoTerminalView(app);
            }
            catch (OperationCanceledException) { why = "it did not start in time"; }
            catch (Exception ex) { why = ex.Message; }
            lock (MuxConsole.ConsoleLock)
            {
                s.Busy = false;
                s.Why = why;
                if (s.Dropped && why is not null && _starting.GetValueOrDefault(app.Name) == s) _starting.Remove(app.Name);
            }
            _tilesChanged = true;
        });
    }

    private List<string> StartingLines(Starting s, int width)
    {
        string text = s.Busy ? $"Starting {s.App.Title} \u2026" : s.Why ?? "";
        var lines = TuiMarkup.WrapPlain(text, Math.Max(1, width - 2)).Select(l => $" [{(s.Busy ? TuiComponents.Muted : TuiComponents.Warn)}]{Spectre.Console.Markup.Escape(l)}[/]").ToList();
        if (!s.Busy) lines.Add($" [{TuiComponents.Muted}]{(_tileKeys == s.Panel ? "Enter tries it" : "F6 goes here, Enter tries it")}[/]");
        return lines;
    }

    // ---- names -----------------------------------------------------------------------------------

    /// <summary>Something <c>/tiles open</c> can open, with every word it answers to.</summary>
    internal sealed record TileTarget(string Panel, string Title, TileApp? App, string[] Words);

    private List<TileTarget> TileTargets()
    {
        var all = new List<TileTarget>
        {
            new(ChatTile, "Conversation", null, [ChatTile, "conversation"]), new(SessionsTile, "Sessions", null, [SessionsTile, "session"]),
            new(LogTile, "Log", null, [LogTile, "logs"]),
        };
        var open = ExtensionPanels.All();
        foreach (var p in open)
        {
            var app = _tileApps.FirstOrDefault(a => a.Name == p.Extension);
            bool only = open.Count(o => o.Extension == p.Extension) == 1;
            all.Add(new(p.Extension + "/" + p.Id, p.Title, null, [p.Extension + "/" + p.Id, p.Title, .. only ? new[] { p.Extension, app?.Title ?? p.Id, app?.Command ?? p.Id } : [p.Id]]));
        }
        all.AddRange(_tileApps.Where(a => open.All(p => p.Extension != a.Name))
            .Select(a => new TileTarget(a.Name + "/" + a.View, a.Title, a, [a.Name, a.Title, a.Name + "/" + a.View, .. a.Command is { } c ? new[] { c } : []])));
        return all;
    }

    // Exact names first, then beginnings, then parts: the first kind that finds something decides.
    internal static List<T> Named<T>(IEnumerable<T> items, Func<T, IEnumerable<string>> words, string typed)
    {
        typed = typed.Trim().Trim('"');
        if (typed.Length == 0) return [];
        var list = items.ToList();
        foreach (Func<string, bool> test in new Func<string, bool>[]
        {
            w => w.Equals(typed, StringComparison.OrdinalIgnoreCase), w => w.StartsWith(typed, StringComparison.OrdinalIgnoreCase),
            w => typed.Length > 1 && w.Contains(typed, StringComparison.OrdinalIgnoreCase),
        })
            if (list.Where(i => words(i).Any(test)).ToList() is { Count: > 0 } found) return found;
        return [];
    }

    // The nearest name for a typing mistake, or null.
    private static string? Nearest(IEnumerable<string> words, string typed)
    {
        string t = typed.ToLowerInvariant();
        return words.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(w => (Word: w, Cost: CommandSuggest.BoundedOsa(t, w.ToLowerInvariant(), t.Length <= 4 ? 1 : 2)))
            .Where(x => x.Cost >= 0).OrderBy(x => x.Cost).Select(x => x.Word).FirstOrDefault();
    }

    /// <summary>What a user calls a tile: the app or extension for its only panel, else the id.</summary>
    private string TileName(string panel) =>
        panel.StartsWith(FileTilePrefix, StringComparison.Ordinal) ? Path.GetFileName(panel[FileTilePrefix.Length..])
        : ExtKey(panel) is null ? panel
        : EveryTile(_tiles ?? Tiling.Empty()).Count(p => ExtOf(p) == ExtOf(panel)) <= 1 && ExtensionPanels.All().Count(p => p.Extension == ExtOf(panel)) <= 1 ? ExtOf(panel) : panel;
}
