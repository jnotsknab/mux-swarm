using System.Text;
using MuxSwarm.Engine.Tui;

namespace MuxSwarm.Tests.Tests;

/// <summary>A small terminal: keeps the cells a real one would show, so tests can compare what was drawn.
/// <paramref name="sloppy"/> draws emoji with a variation selector one cell wide and joined emoji side by side, as some terminals do.</summary>
internal sealed class VtScreen(int width, int height, bool sloppy = false) : ITuiTerminal
{
    private (string Text, string Style)[,] _cells = Blank(width, height);
    private int _row, _col;
    private string _style = "";

    public int Width { get; private set; } = width;
    public int Height { get; private set; } = height;
    public long Written { get; private set; }

    private static (string, string)[,] Blank(int w, int h)
    {
        var cells = new (string, string)[h, w];
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) cells[y, x] = (" ", "");
        return cells;
    }

    /// <summary>The window changes size: what still fits stays where it was.</summary>
    public void Resize(int width, int height)
    {
        var next = Blank(width, height);
        for (int y = 0; y < Math.Min(height, Height); y++)
            for (int x = 0; x < Math.Min(width, Width); x++) next[y, x] = _cells[y, x];
        (_cells, Width, Height) = (next, width, height);
        _row = Math.Min(_row, height - 1); _col = Math.Min(_col, width - 1);
    }

    public string Row(int y) => string.Concat(Enumerable.Range(0, Width).Select(x => _cells[y, x].Text));
    public string Text => string.Join("\n", Enumerable.Range(0, Height).Select(Row));
    public (string Text, string Style) this[int y, int x] => _cells[y, x];

    public void Flush() { }

    public void Write(string text)
    {
        Written += text.Length;
        for (int i = 0; i < text.Length;)
        {
            char c = text[i];
            if (c == '\u001b' && i + 1 < text.Length && text[i + 1] == '[')
            {
                int end = i + 2;
                while (end < text.Length && text[end] is < '@' or > '~') end++;
                Control(text[(i + 2)..end], text[end]);
                i = end + 1;
            }
            else if (c == '\u001b') i += 2;
            else if (c == '\n') { _row = Math.Min(Height - 1, _row + 1); i++; }
            else if (c == '\r') { _col = 0; i++; }
            else if (c == '\t') { _col = Math.Min(Width - 1, (_col / 8 + 1) * 8); i++; }
            else if (char.IsControl(c)) i++;
            else
            {
                int end = i;
                while (end < text.Length && !char.IsControl(text[end])) end++;
                var e = System.Globalization.StringInfo.GetTextElementEnumerator(text[i..end]);
                while (e.MoveNext()) Put((string)e.Current);
                i = end;
            }
        }
    }

    private void Put(string cluster)
    {
        int w = TuiMarkup.TextElementWidth(cluster);
        if (w == 0) return;
        if (sloppy && cluster.Contains('\u200D')) { foreach (var part in cluster.Split('\u200D')) Put(part.Replace("\uFE0F", "")); return; }
        if (sloppy && cluster.Contains('\uFE0F')) w = 1;
        if (w == 2 && _col == Width - 1) { Set(_col, " "); return; }
        Set(_col, cluster);
        if (w == 2)
        {
            if (_col + 2 < Width && _cells[_row, _col + 2].Text == "") _cells[_row, _col + 2].Text = " ";
            _cells[_row, _col + 1] = ("", _style);
        }
        _col = Math.Min(Width - 1, _col + w);   // auto-wrap is off while the frame owns the screen
    }

    // Writing on one half of a wide character removes the other half.
    private void Set(int x, string text)
    {
        if (_cells[_row, x].Text == "" && text != "" && x > 0) _cells[_row, x - 1].Text = " ";
        if (text != "" && x + 1 < Width && _cells[_row, x + 1].Text == "") _cells[_row, x + 1].Text = " ";
        _cells[_row, x] = (text, _style);
    }

    private void Control(string args, char final)
    {
        int Arg(int i, int or) => args.Split(';') is { } a && i < a.Length && int.TryParse(a[i], out int n) ? n : or;
        switch (final)
        {
            case 'H': _row = Math.Clamp(Arg(0, 1) - 1, 0, Height - 1); _col = Math.Clamp(Arg(1, 1) - 1, 0, Width - 1); break;
            case 'G': _col = Math.Clamp(Arg(0, 1) - 1, 0, Width - 1); break;
            case 'm': _style = args is "" or "0" ? "" : _style + "[" + args + "m"; break;
            case 'K': for (int x = _col; x < Width; x++) Set(x, " "); break;
            case 'J' when args == "2": _cells = Blank(Width, Height); break;
        }
    }

    /// <summary>The first cell that differs from <paramref name="other"/>, with both rows; null when the screens are equal.
    /// Digits are equal to each other from <paramref name="looseFrom"/> on (clocks in the footer).</summary>
    public static string? Difference(string[] rows, VtScreen other, int looseFrom)
    {
        static string Loose(string s) => new(s.Select(c => char.IsDigit(c) ? '0' : c).ToArray());
        for (int y = 0; y < rows.Length; y++)
        {
            string a = rows[y], b = other.Styled(y);
            if (y >= looseFrom) (a, b) = (Loose(a), Loose(b));
            if (a != b) return $"row {y}\n drawn: {rows[y].Split('\u0001')[0]}\n  full: {other.Row(y)}";
        }
        return null;
    }

    private string Styled(int y) => Row(y) + "\u0001" + string.Join("|", Enumerable.Range(0, Width).Select(x => _cells[y, x].Style));
    public string[] Snapshot() => Enumerable.Range(0, Height).Select(Styled).ToArray();
}
