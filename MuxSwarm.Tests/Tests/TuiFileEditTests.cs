using MuxSwarm.Engine;
using MuxSwarm.Engine.Extensions;
using MuxSwarm.Engine.Tui;
using MuxSwarm.State;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>Changing a sandbox file by hand in a tile: typed text is never lost, a changed file is never overwritten unasked.</summary>
[Collection("ConsoleState")]
public sealed class TuiFileEditTests : IDisposable
{
    private sealed class Terminal : ITuiTerminal
    {
        public int Width { get; set; } = 120;
        public int Height { get; set; } = 36;
        public void Write(string text) { }
        public void Flush() { }
    }

    private readonly string _root = Directory.CreateTempSubdirectory("mux-edit").FullName;
    private readonly AppConfig _old = App.Config;
    private readonly string _workspace = PlatformContext.WorkspaceRoot;
    private string Sandbox => Path.Combine(_root, "sandbox");

    public TuiFileEditTests()
    {
        Directory.CreateDirectory(Path.Combine(Sandbox, "tools"));
        Directory.CreateDirectory(Path.Combine(Sandbox, "Configs"));
        PlatformContext.WorkspaceRoot = Directory.CreateDirectory(Path.Combine(_root, "workspace")).FullName;   // a short name is looked for there first
        App.Config = new AppConfig();
        App.Config.Filesystem.SandboxPath = Sandbox;
        App.Config.Filesystem.AllowedPaths = [Sandbox, _root];
        App.Config.Filesystem.ConfigDir = Path.Combine(Sandbox, "Configs");
        FileEdit.DraftsOverride = Path.Combine(_root, "drafts");
    }

    public void Dispose()
    {
        App.Config = _old;
        PlatformContext.WorkspaceRoot = _workspace;
        FileEdit.DraftsOverride = null;
        try { Directory.Delete(_root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static TuiDriver Driver() => new(new Terminal(), frameEngine: true);
    private static string Screen(TuiDriver d) => string.Join("\n", d.ComposeFrameRows().Select(TuiMarkup.StripAnsi));
    private static void Press(TuiDriver d, ConsoleKey key, char c = '\0', bool ctrl = false) => d.HandleTileKey(new(c, key, false, false, ctrl));
    private static void Type(TuiDriver d, string text)
    {
        foreach (var c in text) Press(d, c == '\n' ? ConsoleKey.Enter : ConsoleKey.NoName, c == '\n' ? '\r' : c);
    }
    private static void Save(TuiDriver d) => Press(d, ConsoleKey.S, '\u0013', ctrl: true);

    private string File_(string name, string text)
    {
        var path = Path.Combine(Sandbox, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void TypeAndSave_KeepsLineEndsAndByteOrderMark()
    {
        var path = Path.Combine(Sandbox, "a.txt");
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. "one\r\ntwo\r\n"u8]);
        var d = Driver();
        Assert.Null(d.TileCommand(["edit", "a.txt"]));
        Press(d, ConsoleKey.End);
        Type(d, " more\nnew");
        Assert.Contains("* a.txt", Screen(d));
        Assert.Equal("one\r\ntwo\r\n", File.ReadAllText(path));     // nothing is written before saving
        Save(d);
        byte[] expected = [0xEF, 0xBB, 0xBF, .. "one more\r\nnew\r\ntwo\r\n"u8];
        Assert.Equal(expected, File.ReadAllBytes(path));
        Assert.False(d.EditOf(path)!.Dirty);
    }

    [Fact]
    public void UnsavedText_SurvivesClosingTheTileResizingAndAnotherRun()
    {
        var path = File_("a.txt", "start\n");
        var d = Driver();
        d.TileCommand(["edit", path]);
        Type(d, "typed ");
        Assert.Contains("kept", d.TileCommand(["close", "a.txt"]));
        Assert.Contains("Unsaved:", d.TileCommand([]));
        d.TileCommand(["edit", path]);
        Assert.Equal("typed start\n", d.EditOf(path)!.Text);
        d.TileCommand(["resize", "a.txt", "left", "5"]);
        d.ComposeFrameRows();
        d.TileCommand(["reset"]);

        var later = Driver();                                        // Mux was ended and started again
        later.TileCommand(["open", "file", path]);
        Assert.Contains("typed start", Screen(later));
        Assert.Equal("start\n", File.ReadAllText(path));
    }

    [Fact]
    public void AFileChangedOnDisk_IsNotOverwrittenWithoutASecondSave()
    {
        var path = File_("a.txt", "mine\n");
        var d = Driver();
        d.TileCommand(["edit", path]);
        Type(d, "new ");
        File.WriteAllText(path, "somebody else wrote this\n");
        Assert.Contains("changed on disk", Screen(d));
        Save(d);
        Assert.Equal("somebody else wrote this\n", File.ReadAllText(path));
        Assert.Contains("NOT saved", d.EditOf(path)!.Message);
        Assert.Empty(Directory.GetFiles(FileEdit.DraftsDirectory, "*.disk.txt"));
        Save(d);
        Assert.Equal("new mine\n", File.ReadAllText(path));
        // What the second save replaced is still there, and the message says where.
        var copy = Assert.Single(Directory.GetFiles(FileEdit.DraftsDirectory, "*.disk.txt"));
        Assert.Equal("somebody else wrote this\n", File.ReadAllText(copy));
        Assert.Contains(copy, d.EditOf(path)!.Message);
    }

    [Fact]
    public void WithoutACopyOfTheDiskVersion_NothingIsOverwritten()
    {
        var path = File_("a.txt", "mine\n");
        var d = Driver();
        d.TileCommand(["edit", path]);
        Type(d, "new ");
        File.WriteAllText(path, "somebody else wrote this\n");
        FileEdit.DraftsOverride = File_("not-a-folder", "");                       // no copy can be made there
        Save(d);
        Save(d);
        Assert.Equal("somebody else wrote this\n", File.ReadAllText(path));
        Assert.StartsWith("NOT saved: the version on disk could not be copied", d.EditOf(path)!.Message);
        Assert.Equal("new mine\n", d.EditOf(path)!.Text);
        Assert.True(d.EditOf(path)!.Dirty);

        FileEdit.DraftsOverride = Path.Combine(_root, "drafts");
        Save(d);
        Assert.Equal("new mine\n", File.ReadAllText(path));
    }

    [Fact]
    public void Reload_TakesTheDiskAndKeepsTheTypedTextInACopy()
    {
        var path = File_("a.txt", "one\n");
        var d = Driver();
        d.TileCommand(["edit", path]);
        Type(d, "typed ");
        File.WriteAllText(path, "disk\n");
        Press(d, ConsoleKey.R, '\u0012', ctrl: true);
        Assert.Equal("disk\n", d.EditOf(path)!.Text);
        Assert.Equal("typed one\n", File.ReadAllText(Assert.Single(Directory.GetFiles(FileEdit.DraftsDirectory, "*.txt"))));
    }

    [Fact]
    public void APasteGoesIntoTheFile_AndEscapeLeaves()
    {
        var path = File_("a.txt", "");
        var d = Driver();
        d.TileCommand(["edit", path]);
        Assert.True(d.HandleDockPaste("two\r\nlines"));
        Assert.Equal("two\nlines", d.EditOf(path)!.Text);
        Press(d, ConsoleKey.Escape);
        Assert.False(d.HandleDockPaste("x"));
        Assert.False(d.HandleTileKey(new('q', ConsoleKey.Q, false, false, false)));   // typing belongs to the prompt again
    }

    [Fact]
    public void OnlyFilesTheWebPageMayWrite()
    {
        var outside = Path.Combine(_root, "outside.txt");
        var config = File_(Path.Combine("Configs", "Config.json"), "{}");
        File.WriteAllText(outside, "x");
        var d = Driver();
        Assert.Contains("sandbox", d.TileCommand(["edit", outside]));
        Assert.Contains("config folder", d.TileCommand(["edit", config]));
        Assert.Contains("sandbox", d.TileCommand(["edit", Path.Combine("..", "outside.txt")]));
        File.WriteAllBytes(Path.Combine(Sandbox, "b.bin"), [1, 0, 2, 0xFF]);
        Assert.Contains("not", d.TileCommand(["edit", "b.bin"]));
        Assert.Null(d.EditOf(outside));
    }

    [Fact]
    public void APathInTheSandboxOpensByItsShortName()
    {
        File_(Path.Combine("tools", "wordcount.py"), "print(1)\n");
        var d = Driver();
        Assert.Null(d.TileCommand(["open", "file", "tools/wordcount.py"]));
        Assert.Contains("print(1)", Screen(d));
    }

    [Fact]
    public void ADaemonTriggerIsFoundAndFiredByIdFromTheTerminal()
    {
        Assert.Contains("/daemon fire", TuiCommands.All.Select(c => c.Cmd));
        var runner = new DaemonRunner(new DaemonConfig { Triggers = [new DaemonTrigger { Id = "morning", Type = "cron", Goal = "x" }] });
        Assert.Equal("morning", runner.FindTrigger("MORNING")!.Id);
        Assert.Null(runner.FindTrigger("evening"));
    }

    [Fact]
    public void AFileAnotherProgramIsWriting_NeverEndsThePaint_AndIsReadLater()
    {
        var path = File_("busy.txt", "one\n");
        var d = Driver();
        Assert.Null(d.TileCommand(["edit", "busy.txt"]));
        Screen(d);
        using (var other = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            other.Write("two\n"u8);
            other.Flush();
            Assert.Contains("another program is using it", Screen(d));
            Assert.Contains("one", Screen(d));
        }
        Assert.Contains("two", Screen(d));
    }

    [Fact]
    public async Task TypingWhileTheTimerPaints_IsSafe()
    {
        File_("race.txt", string.Join('\n', Enumerable.Range(0, 40)));
        var d = Driver();
        d.TileCommand(["edit", "race.txt"]);
        Screen(d);
        bool done = false;
        var timer = Task.Run(() => { while (!Volatile.Read(ref done)) lock (MuxConsole.ConsoleLock) d.ComposeFrameRows(); });
        for (int i = 0; i < 1500 && !timer.IsFaulted; i++)
        {
            Press(d, i % 3 == 0 ? ConsoleKey.Enter : ConsoleKey.Backspace, i % 3 == 0 ? '\r' : '\b');
            Press(d, i % 2 == 0 ? ConsoleKey.UpArrow : ConsoleKey.End);
        }
        Volatile.Write(ref done, true);
        await timer;
    }
}
