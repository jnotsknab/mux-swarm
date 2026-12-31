namespace MuxSwarm.Engine.Tui;

/// <summary>
/// <c>/tiles</c> without arguments: everything that can be opened as a tile, grouped, plus arrangements, workspaces
/// and saved layouts. Type to filter, arrows to choose, Enter or one key per side to open. Pure view: owns no
/// terminal I/O (the TuiDriver runner feeds keys and presents rows).
/// </summary>
internal sealed class TilePickerView
{
    /// <summary>One row. <paramref name="Command"/> is what <c>/tiles</c> runs for it; <paramref name="Opens"/>: a side can be
    /// added. <paramref name="Blocked"/>: choosing it only shows this text.</summary>
    internal sealed record Entry(string Group, string Title, string State, string Detail, string[] Command, bool Opens = false,
        string? Blocked = null, string[]? Words = null);

    internal const int MinWidth = 44, MinHeight = 12;

    private readonly Func<string, IReadOnlyList<Entry>> _entries;
    private List<Entry> _shown = [];
    private int _index;

    /// <param name="entries">The rows for the typed text; rows without a match there are filtered here.</param>
    internal TilePickerView(Func<string, IReadOnlyList<Entry>> entries, string query = "")
    {
        _entries = entries;
        Query = query;
        Filter();
    }

    internal string Query { get; private set; }
    internal string Message { get; private set; } = "";
    internal IReadOnlyList<Entry> Shown => _shown;
    internal Entry? Selected => _shown.Count == 0 ? null : _shown[_index];

    private void Filter()
    {
        string q = Query.Trim();
        var all = _entries(q);
        // The best kind of match decides which row is chosen first; the groups keep their order.
        _shown = q.Length == 0 ? [.. all] : [.. all.Where(e => e.Words is null || Rank(e, q) < 9)];
        _index = q.Length == 0 || _shown.Count == 0 ? 0 : _shown.Select((e, i) => (Rank: Rank(e, q), i)).Min().i;
        Message = "";
    }

    private static int Rank(Entry e, string q)
    {
        var words = (e.Words ?? []).Append(e.Title).ToList();
        if (words.Any(w => w.Equals(q, StringComparison.OrdinalIgnoreCase))) return 0;
        if (words.Any(w => w.StartsWith(q, StringComparison.OrdinalIgnoreCase))) return 1;
        if (words.Any(w => w.Contains(q, StringComparison.OrdinalIgnoreCase))) return 2;
        return e.Words is null ? 3 : e.Detail.Contains(q, StringComparison.OrdinalIgnoreCase) || e.Group.Contains(q, StringComparison.OrdinalIgnoreCase) ? 4 : 9;
    }

    internal void Paste(string text)
    {
        Query += new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        if (Query.Length > 80) Query = Query[..80];
        Filter();
    }

    internal void ClickItem(int index) { _index = Math.Clamp(index, 0, Math.Max(0, _shown.Count - 1)); Message = ""; }

    /// <summary>The command for the chosen row at <paramref name="side"/> (null = Mux decides), or null when it only explains itself.</summary>
    internal string[]? Choose(string? side)
    {
        if (Selected is not { } e) return null;
        if (e.Blocked is { } why) { Message = why; return null; }
        return e.Opens && side is not null ? [.. e.Command, side] : e.Command;
    }

    /// <summary>Handle a key. Close = leave without a change; otherwise Command is set when something was chosen.</summary>
    internal (bool Close, string[]? Command) Handle(ConsoleKeyInfo key, int page)
    {
        bool ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control), shift = key.Modifiers.HasFlag(ConsoleModifiers.Shift);
        if (key.Key == ConsoleKey.Escape || ctrl && key.Key is ConsoleKey.Q or ConsoleKey.C) return (true, null);
        if (ctrl && key.Key == ConsoleKey.U) { Query = ""; Filter(); return default; }
        string? side = key.Key switch
        {
            ConsoleKey.LeftArrow => "left", ConsoleKey.RightArrow => "right", ConsoleKey.Tab => "tab",
            ConsoleKey.UpArrow when shift || ctrl => "top", ConsoleKey.DownArrow when shift || ctrl => "bottom",
            ConsoleKey.F when ctrl => "float", _ => null,
        };
        if (side is not null) return (false, Selected is { Opens: true } ? Choose(side) : null);
        if (ctrl || key.Modifiers.HasFlag(ConsoleModifiers.Alt)) return default;
        if (key.Key == ConsoleKey.Enter) return (false, Choose(null));
        int delta = key.Key switch
        {
            ConsoleKey.UpArrow => -1, ConsoleKey.DownArrow => 1, ConsoleKey.PageUp => -Math.Max(1, page), ConsoleKey.PageDown => Math.Max(1, page),
            ConsoleKey.Home => -_shown.Count, ConsoleKey.End => _shown.Count, _ => 0,
        };
        if (delta != 0) ClickItem(_index + delta);
        else if (key.Key == ConsoleKey.Backspace) { if (Query.Length > 0) { Query = Query[..^1]; Filter(); } }
        else if (key.KeyChar != '\0' && !char.IsControl(key.KeyChar)) Paste(key.KeyChar.ToString());
        return default;
    }

    private static string Esc(string s) => Spectre.Console.Markup.Escape(s);

    /// <summary>Sides a click can choose: the payload of a <see cref="MouseTargetKind.PickerItem"/> is -1 minus the index.</summary>
    internal static readonly (string Key, string Label, string? Side)[] Actions =
    [
        ("Enter", "open", null), ("\u2190", "left", "left"), ("\u2192", "right", "right"), ("Shift+\u2191", "top", "top"),
        ("Shift+\u2193", "bottom", "bottom"), ("Tab", "tab", "tab"), ("Ctrl+F", "float", "float"),
    ];

    internal List<string> Render(int width, int height, MouseHitMap? hits = null)
    {
        width = Math.Max(1, width); height = Math.Max(1, height);
        hits?.Begin(width, height);
        string Clip(string s) => TuiMarkup.TruncateMarkup(s, width, "");
        if (width < MinWidth || height < MinHeight)
            return new[] { "Esc: close", $"Resize to {MinWidth}x{MinHeight} for the tile list." }
                .Concat(Enumerable.Repeat("", height)).Take(height).Select(Clip).ToList();
        string muted = TuiComponents.Muted, accent = TuiComponents.Accent, text = TuiComponents.Text;
        var rows = new List<string>
        {
            TuiComponents.PanelHeader($"[{accent} bold] TILES[/] [{muted}]open something next to the conversation[/]", width),
            Query.Length > 0 ? $"[{accent}] Search: {Esc(Query)}\u258f[/]" : $"[{accent}] Search: \u258f[/][{muted}]type a name[/]",
            TuiComponents.FullRule(width),
        };
        // The list with its group headings; the window follows the chosen row.
        var lines = new List<(string? Heading, int Item)>();
        for (int i = 0; i < _shown.Count; i++)
        {
            if (i == 0 || _shown[i].Group != _shown[i - 1].Group)
            {
                if (i > 0) lines.Add(("", -1));
                lines.Add((_shown[i].Group, -1));
            }
            lines.Add((null, i));
        }
        int room = height - rows.Count - 4, at = Math.Max(0, lines.FindIndex(l => l.Item == _index));
        int top = Math.Clamp(at - room / 2, 0, Math.Max(0, lines.Count - room));
        int titleW = Math.Min(Math.Max(16, width / 4), 30), stateW = width >= 70 ? 14 : 0;
        string Cell(string s, int w) => TuiMarkup.TruncatePlain(s, w) is var cut ? cut + new string(' ', Math.Max(0, w - TuiMarkup.Width(cut))) : "";
        if (_shown.Count == 0) rows.Add($"[{muted}]   Nothing is named like that. Ctrl+U clears the search.[/]");
        for (int i = top; i < lines.Count && i < top + room; i++)
        {
            if (lines[i].Heading is { } heading) { rows.Add(heading.Length == 0 ? "" : $" [{Theme.Active.Step}]{Esc(heading)}[/]"); continue; }
            var e = _shown[lines[i].Item];
            bool cur = lines[i].Item == _index;
            hits?.Add(new HitRegion(rows.Count + 1, 1, 1, width, MouseTargetKind.PickerItem, lines[i].Item));
            string marker = cur ? TuiComponents.PanelMarker($"[{accent}]\u203a[/]") : " ";
            string row = $" {marker} [{(cur ? text + " bold" : text)}]{Esc(Cell(e.Title, titleW))}[/] "
                + (stateW > 0 ? $"[{(e.Blocked is null ? accent : TuiComponents.Warn)}]{Esc(Cell(e.State, stateW))}[/] " : "")
                + $"[{muted}]{Esc(TuiMarkup.TruncatePlain(e.Detail, Math.Max(1, width - titleW - stateW - 7)))}[/]";
            rows.Add(cur ? TuiComponents.PanelSelectedRow(row, width) : row);
        }
        while (rows.Count < height - 4) rows.Add("");
        rows.Add(TuiComponents.FullRule(width));
        // What the row says about itself, in full; or why it did not open.
        string about = Message.Length > 0 ? Message : Selected is { } sel ? (stateW == 0 && sel.State.Length > 0 ? sel.State + ". " : "") + sel.Detail : "";
        rows.Add($"[{(Message.Length > 0 ? TuiComponents.Warn : text)}] {Esc(TuiMarkup.TruncatePlain(about, width - 2))}[/]");
        var bar = new System.Text.StringBuilder(" ");
        int col = 1;
        bool opens = Selected is { Opens: true };
        for (int i = 0; i < Actions.Length; i++)
        {
            var (key, label, side) = Actions[i];
            if (side is not null && !opens) continue;
            if (!opens) label = "do it";
            int w = TuiMarkup.Width(key) + 1 + label.Length;
            if (col + w >= width) break;
            hits?.Add(new HitRegion(rows.Count + 1, col + 1, 1, w, MouseTargetKind.PickerItem, -1 - i));
            bar.Append($"[{accent}]{Esc(key)}[/] [{muted}]{label}[/]  ");
            col += w + 2;
        }
        rows.Add(TuiComponents.PanelHint(bar.ToString(), width));
        rows.Add(TuiComponents.PanelHint($"[{muted}] \u2191\u2193 choose \u00b7 click, double-click opens \u00b7 Esc leaves everything as it is[/]", width));
        return rows.Take(height).Select(Clip).ToList();
    }
}
