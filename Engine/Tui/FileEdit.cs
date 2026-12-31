using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MuxSwarm.Engine.NativeTools;

namespace MuxSwarm.Engine.Tui;

/// <summary>
/// A file being changed by hand in a tile. Unsaved text is also written to <c>Drafts/</c> after every change, so closing
/// the tile, resizing, or ending Mux does not lose it. The same files may be written as through the file API of serve:
/// only those in the sandbox, never the config folder. A file that changed on disk is never overwritten without asking.
/// </summary>
internal sealed class FileEdit
{
    private const int MaxBytes = 1_000_000;

    /// <summary>Test seam.</summary>
    internal static string? DraftsOverride;

    internal static string DraftsDirectory => DraftsOverride ?? Path.Combine(
        Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(PlatformContext.ConfigPath)))!, "Drafts");

    internal string FilePath { get; }
    internal List<string> Lines { get; } = [];
    private readonly List<string> _ends = [];                 // the line break after each line; "" for the last one
    private string _newline = "\n";
    private bool _bom;
    private string _base = "";                                // hash of the file the text started from ("" = no file)
    private string? _warned;                                  // hash the user was warned about: saving again overwrites it

    internal int Row { get; private set; }
    internal int Col { get; private set; }
    internal bool Dirty { get; private set; }
    internal string Message { get; private set; } = "";
    private int _top, _left, _goal = -1;
    private (long Ticks, long Size) _stamp;
    private bool _moved;                                      // the file on disk is not the one the text started from

    private FileEdit(string path) => FilePath = path;

    /// <summary>Why this file may not be changed here, or null.</summary>
    internal static string? Refusal(string path)
    {
        var sandbox = App.Config?.Filesystem?.SandboxPath;
        if (string.IsNullOrWhiteSpace(sandbox)) return "No sandbox folder is set, so no file can be changed here.";
        if (!NativeToolSecurity.IsUnderAllowed(path, [sandbox])) return $"Only files in the sandbox can be changed here, as in the web page ({sandbox}).";
        var excluded = ServeMode.FileExcludes();
        return excluded.Count > 0 && NativeToolSecurity.IsUnderAllowed(path, excluded) ? "The config folder is not changed here (serve.configExposed is off)." : null;
    }

    /// <summary>True when unsaved text of this file is waiting.</summary>
    internal static bool HasDraft(string path) => File.Exists(DraftFile(path));

    private static string DraftFile(string path)
    {
        var key = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
        return Path.Combine(DraftsDirectory, $"{Path.GetFileName(path)}.{Hash(Encoding.UTF8.GetBytes(key))[..12]}.json");
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private sealed record Draft(string Path, string Base, string Text, bool Bom);

    /// <summary>Open a file for changing, with its unsaved text when there is one. Null plus the reason when it cannot be.</summary>
    internal static FileEdit? Open(string path, out string? why)
    {
        why = Refusal(path);
        if (why is not null) return null;
        try
        {
            var edit = new FileEdit(path);
            var draft = File.Exists(DraftFile(path)) ? JsonSerializer.Deserialize<Draft>(File.ReadAllText(DraftFile(path))) : null;
            if (draft is null) { why = edit.Load(); return why is null ? edit : null; }
            edit.SetText(draft.Text);
            (edit._base, edit._bom, edit.Dirty) = (draft.Base, draft.Bom, true);
            edit._moved = edit.DiskHash() != edit._base;
            edit.Message = edit._moved ? "Unsaved text is back. The file changed on disk since you wrote it." : "Unsaved text is back.";
            edit._stamp = edit.Stamp();
            return edit;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { why = ex.Message; return null; }
    }

    // Read the file from disk into the buffer; the reason when it is not a text file that can be written back unchanged.
    private string? Load()
    {
        var bytes = File.Exists(FilePath) ? File.ReadAllBytes(FilePath) : [];
        if (bytes.Length > MaxBytes) return "The file is larger than 1 MB; it is shown but not changed here.";
        bool bom = bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]);
        string text;
        try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)); }
        catch (DecoderFallbackException) { return "The file is not UTF-8 text; saving it here would damage it."; }
        if (text.Contains('\0')) return "The file is not text.";
        _bom = bom;
        _base = File.Exists(FilePath) ? Hash(bytes) : "";
        SetText(text);
        _stamp = Stamp();
        (Dirty, _moved, _warned) = (false, false, null);
        return null;
    }

    private void SetText(string text)
    {
        Lines.Clear(); _ends.Clear();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            bool cr = i > start && text[i - 1] == '\r';
            Lines.Add(text[start..(cr ? i - 1 : i)]);
            _ends.Add(cr ? "\r\n" : "\n");
            start = i + 1;
        }
        Lines.Add(text[start..]); _ends.Add("");
        _newline = _ends.Count(e => e == "\r\n") * 2 >= _ends.Count - 1 && _ends.Contains("\r\n") ? "\r\n" : "\n";
        Row = Math.Clamp(Row, 0, Lines.Count - 1);
        Col = Math.Clamp(Col, 0, Lines[Row].Length);
    }

    internal string Text
    {
        get
        {
            var sb = new StringBuilder();
            for (int i = 0; i < Lines.Count; i++) sb.Append(Lines[i]).Append(_ends[i]);
            return sb.ToString();
        }
    }

    private (long, long) Stamp()
    {
        try { var f = new FileInfo(FilePath); return f.Exists ? (f.LastWriteTimeUtc.Ticks, f.Length) : (0, -1); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (0, -1); }
    }

    private string DiskHash()
    {
        try { return File.Exists(FilePath) ? Hash(File.ReadAllBytes(FilePath)) : ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "?"; }
    }

    /// <summary>Look at the file again: an unchanged text follows the disk, changed text stays and a warning shows.</summary>
    internal void CheckDisk()
    {
        var now = Stamp();
        if (now == _stamp) return;
        _stamp = now;
        if (DiskHash() == _base) { _moved = false; return; }
        if (!Dirty)
        {
            // Runs on every paint: a file another program is writing right now is tried again at the next one.
            try { if (Load() is null) Message = "The file changed on disk and was read again."; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _stamp = (-1, -1);
                Message = "The file changed on disk; another program is still using it.";
            }
            return;
        }
        _moved = true;
        Message = "The file changed on disk.";
    }

    // Keep the unsaved text on disk; called after every change.
    private void Keep()
    {
        Dirty = true;
        try
        {
            Directory.CreateDirectory(DraftsDirectory);
            var file = DraftFile(FilePath);
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(new Draft(FilePath, _base, Text, _bom)));
            File.Move(file + ".tmp", file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Message = "The unsaved copy could not be written: " + ex.Message; }
    }

    private void DropDraft()
    {
        try { File.Delete(DraftFile(FilePath)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException) { }
    }

    internal void Save()
    {
        if (Refusal(FilePath) is { } why) { Message = why; return; }
        if (Share.RemoteInput.TypistCount > 0) { Message = "A guest can type: take that back (Ctrl+]) before saving."; return; }
        var disk = DiskHash();
        if (disk != _base && disk != _warned)
        {
            (_warned, _moved) = (disk, true);
            Message = disk.Length == 0 ? "NOT saved: the file was deleted. Ctrl+S again writes it anew."
                : "NOT saved: the file changed on disk. Ctrl+S again overwrites it, Ctrl+R reads the file instead.";
            return;
        }
        // The version about to be replaced is somebody else's work: without a copy of it nothing is overwritten.
        string? kept = null;
        if (disk != _base && disk.Length > 0)
        {
            try
            {
                var theirs = File.ReadAllBytes(FilePath);
                if (Hash(theirs) != disk)
                {
                    _warned = null;
                    Message = "NOT saved: the file on disk changed again just now. Ctrl+S to try again.";
                    return;
                }
                kept = CopyPath("disk.txt");
                File.WriteAllBytes(kept, theirs);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Message = "NOT saved: the version on disk could not be copied first. " + ex.Message;
                return;
            }
        }
        try
        {
            var body = new UTF8Encoding(false).GetBytes(Text);
            var bytes = _bom ? [0xEF, 0xBB, 0xBF, .. body] : body;
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllBytes(FilePath, bytes);       // in place: keeps permissions and links
            (_base, _warned, _moved, Dirty) = (Hash(bytes), null, false, false);
            _stamp = Stamp();
            DropDraft();
            Message = kept is null ? "Saved." : "Saved. The version that was on disk is in " + kept;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Message = "NOT saved: " + ex.Message; }
    }

    // A new file beside the drafts for a text that is about to be replaced.
    private string CopyPath(string ending)
    {
        Directory.CreateDirectory(DraftsDirectory);
        return Path.Combine(DraftsDirectory, $"{Path.GetFileName(FilePath)}.{DateTime.Now:yyyyMMdd-HHmmss-fff}.{ending}");
    }

    /// <summary>Take the file from disk; typed text that would be lost goes into a copy beside the drafts first.</summary>
    internal void Reload()
    {
        try
        {
            string? kept = null;
            if (Dirty)
            {
                kept = CopyPath("txt");
                File.WriteAllText(kept, Text);
            }
            if (Load() is { } why) { Message = why; return; }
            DropDraft();
            Message = kept is null ? "Read again." : "Read again. Your text is in " + kept;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Message = ex.Message; }
    }

    /// <summary>Put text at the cursor (typing or a paste).</summary>
    internal void Insert(string text)
    {
        var parts = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (Text.Length + text.Length > MaxBytes) { Message = "Too large to add here."; return; }
        string tail = Lines[Row][Col..];
        Lines[Row] = Lines[Row][..Col] + parts[0];
        for (int i = 1; i < parts.Length; i++)
        {
            string end = _ends[Row];
            _ends[Row] = _newline;
            Lines.Insert(++Row, parts[i]);
            _ends.Insert(Row, end);
        }
        Col = Lines[Row].Length;
        Lines[Row] += tail;
        _goal = -1;
        Message = "";
        Keep();
    }

    // Remove the line break after line i.
    private void Join(int i)
    {
        Lines[i] += Lines[i + 1];
        _ends[i] = _ends[i + 1];
        Lines.RemoveAt(i + 1);
        _ends.RemoveAt(i + 1);
    }

    /// <summary>A key while the tile has the keyboard. False for keys the editor does not use.</summary>
    internal bool Handle(ConsoleKeyInfo key, int page)
    {
        bool ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control) && !key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        if (ctrl && key.Key == ConsoleKey.S || key.Key == ConsoleKey.F2) { Save(); return true; }
        if (ctrl && key.Key == ConsoleKey.R) { Reload(); return true; }
        var line = Lines[Row];
        int step = Col > 1 && char.IsLowSurrogate(line[Col - 1]) ? 2 : 1;
        int next = Col + 1 < line.Length && char.IsHighSurrogate(line[Col]) ? 2 : 1;
        switch (key.Key)
        {
            case ConsoleKey.UpArrow: Vertical(-1); return true;
            case ConsoleKey.DownArrow: Vertical(1); return true;
            case ConsoleKey.PageUp: Vertical(-page); return true;
            case ConsoleKey.PageDown: Vertical(page); return true;
            case ConsoleKey.LeftArrow:
                _goal = -1;
                if (Col > 0) Col -= step; else if (Row > 0) Col = Lines[--Row].Length;
                return true;
            case ConsoleKey.RightArrow:
                _goal = -1;
                if (Col < line.Length) Col += next; else if (Row < Lines.Count - 1) { Row++; Col = 0; }
                return true;
            case ConsoleKey.Home: _goal = -1; if (ctrl) Row = 0; Col = 0; return true;
            case ConsoleKey.End: _goal = -1; if (ctrl) Row = Lines.Count - 1; Col = Lines[Row].Length; return true;
            case ConsoleKey.Backspace:
                _goal = -1;
                if (Col > 0) { Lines[Row] = line.Remove(Col - step, step); Col -= step; }
                else if (Row > 0) { Col = Lines[--Row].Length; Join(Row); }
                else return true;
                Keep(); return true;
            case ConsoleKey.Delete:
                _goal = -1;
                if (Col < line.Length) Lines[Row] = line.Remove(Col, next);
                else if (Row < Lines.Count - 1) Join(Row);
                else return true;
                Keep(); return true;
            case ConsoleKey.Enter: Insert("\n"); return true;
            case ConsoleKey.Tab: Insert("\t"); return true;
        }
        if (key.KeyChar >= ' ' && !char.IsControl(key.KeyChar)) { Insert(key.KeyChar.ToString()); return true; }
        return false;
    }

    private void Vertical(int rows)
    {
        if (_goal < 0) _goal = Col;
        Row = Math.Clamp(Row + rows, 0, Lines.Count - 1);
        Col = Math.Min(_goal, Lines[Row].Length);
    }

    /// <summary>The editor as markup rows: a status line, then the text around the cursor.</summary>
    internal List<string> Render(int width, int height, bool focused)
    {
        CheckDisk();
        string Esc(string s) => Spectre.Console.Markup.Escape(s);
        static string Shown(string s) => string.Concat(s.Select(c => c == '\t' ? "    " : char.IsControl(c) ? "\u00b7" : c.ToString()));
        string status = Message.Length > 0 ? Message : Dirty ? "Unsaved. Ctrl+S saves." : focused ? "Ctrl+S saves, Esc leaves." : "Enter edits.";
        var rows = new List<string> { $"[{(_moved || Message.StartsWith("NOT", StringComparison.Ordinal) ? TuiComponents.Warn : TuiComponents.Muted)}]{Esc((Dirty ? "* " : "") + status)}[/]" };
        // A long status is wrapped, so a warning is readable in a narrow tile.
        if (TuiMarkup.Width((Dirty ? "* " : "") + status) > width && height > 3)
            rows = TuiMarkup.WrapPlain((Dirty ? "* " : "") + status, width).Take(height / 2)
                .Select(p => $"[{(_moved ? TuiComponents.Warn : TuiComponents.Muted)}]{Esc(p)}[/]").ToList();
        int room = Math.Max(1, height - rows.Count);
        _top = Math.Clamp(_top, Math.Max(0, Row - room + 1), Row);
        int cursor = TuiMarkup.Width(Shown(Lines[Row][..Col]));
        _left = Math.Clamp(_left, Math.Max(0, cursor - width + 2), cursor);
        for (int i = _top; i < Lines.Count && i < _top + room; i++)
        {
            bool here = focused && i == Row;
            string before = Shown(here ? Lines[i][..Col] : Lines[i]);
            int skip = 0;
            for (int w = 0; skip < before.Length && w < _left;)
            {
                int n = char.IsHighSurrogate(before[skip]) && skip + 1 < before.Length ? 2 : 1;
                w += TuiMarkup.Width(before.Substring(skip, n));
                skip += n;
            }
            string visible = before[skip..];
            if (!here) { rows.Add(Esc(visible)); continue; }
            int len = Col < Lines[i].Length && char.IsHighSurrogate(Lines[i][Col]) && Col + 1 < Lines[i].Length ? 2 : 1;
            string at = Col >= Lines[i].Length || Lines[i][Col] == '\t' ? " " : Shown(Lines[i].Substring(Col, len));
            string after = Col >= Lines[i].Length ? "" : Shown(Lines[i][(Col + len)..]);
            if (Col < Lines[i].Length && Lines[i][Col] == '\t') after = "   " + after;
            rows.Add($"{Esc(visible)}[black on {TuiComponents.Accent}]{Esc(at)}[/]{Esc(after)}");
        }
        return rows;
    }
}
