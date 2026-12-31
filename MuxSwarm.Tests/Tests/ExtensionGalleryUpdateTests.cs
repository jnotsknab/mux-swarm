using MuxSwarm.Engine;
using MuxSwarm.Engine.Extensions;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>A ready-made app that was opened before gets the version that ships now, and nobody's work is lost by it.</summary>
[Collection("ConsoleState")]
public sealed class ExtensionGalleryUpdateTests : IDisposable
{
    private static readonly string Python = OperatingSystem.IsWindows() ? "python" : "python3";
    private readonly string _root = Directory.CreateTempSubdirectory("mux-gallery-update").FullName;
    private readonly AppConfig _config = new();
    private readonly AppConfig _oldApp = App.Config;
    private readonly Func<AppConfig> _oldConfig = ExtensionHub.Config;
    private readonly Action<object> _oldEmit = ExtensionHub.Emit;
    private readonly Func<int> _oldPages = ExtensionHub.Pages;
    private readonly Action<Action<System.Text.Json.Nodes.JsonObject>> _oldSave = ExtensionHub.SaveConfig;

    private string Gallery => Path.Combine(_root, "gallery");
    private string Apps => Path.Combine(_root, "apps");
    private string Copy => Path.Combine(Apps, "board");
    private string Backups => Path.Combine(Apps, ".backup");

    public ExtensionGalleryUpdateTests()
    {
        _config.Extensions = new ExtensionsConfig { Enabled = true, Dirs = [Path.Combine(_root, "installed")] };
        App.Config = _config;
        ExtensionHub.ResetForTests();
        ExtensionHub.Config = () => _config;
        ExtensionHub.Emit = _ => { };
        ExtensionHub.Pages = () => 0;
        ExtensionHub.SaveConfig = _ => { };
        ExtensionHub.AppsOverride = Apps;
        ExtensionHub.StateOverride = Path.Combine(_root, "state", "apps.state.json");
        ExtensionHub.KeepOverride = Path.Combine(_root, "installed");
        ExtensionGallery.DirectoryOverride = Gallery;
        Directory.CreateDirectory(Apps);
        Directory.CreateDirectory(Path.Combine(_root, "installed"));
        Write(Path.Combine(Gallery, "gallery.json"), """[ { "name": "board", "title": "Board", "description": "d" } ]""");
        Ship("one", helper: "# helper 1", extra: "old.js");
        ExtensionHub.Load(_config);
    }

    public void Dispose()
    {
        ExtensionGallery.StepForTests = null;
        ExtensionHost.StopAll();
        ExtensionRegistry.Load(null);
        ExtensionGallery.DirectoryOverride = null;
        ExtensionHub.AppsOverride = ExtensionHub.StateOverride = ExtensionHub.KeepOverride = null;
        (ExtensionHub.Config, ExtensionHub.Emit, ExtensionHub.Pages, ExtensionHub.SaveConfig, App.Config) = (_oldConfig, _oldEmit, _oldPages, _oldSave, _oldApp);
        ExtensionHub.ResetForTests();
        try { Directory.Delete(_root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>What Mux ships: the app says which one it is in main.py and brings one file only this version has.</summary>
    private void Ship(string which, string helper, string extra, string version = "1.0.0")
    {
        var dir = Path.Combine(Gallery, "board");
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Write(Path.Combine(dir, "extension.json"), $$"""
            { "name": "board", "version": "{{version}}", "process": { "command": "{{Python}}", "args": ["-u", "main.py"] },
              "web": { "api": 1, "components": [ { "id": "view", "module": "view.js", "slot": "panel", "title": "Board" } ] } }
            """);
        Write(Path.Combine(dir, "main.py"), $"# {which}\nimport sys\nfor line in sys.stdin: pass\n");
        Write(Path.Combine(dir, "web", "view.js"), "export default { component: () => null };");
        Write(Path.Combine(dir, "web", extra), which);
        Write(Path.Combine(Gallery, "_lib", "muxapp.py"), helper);
    }

    private void ShipNew() => Ship("two", helper: "# helper 2", extra: "new.js");
    private static string[] In(string dir) => Directory.Exists(dir) ? Directory.GetDirectories(dir) : [];
    private string Main(string? dir = null) => File.ReadAllText(Path.Combine(dir ?? Copy, "main.py")).Split('\n')[0];
    private static ExtensionGallery.Item Row => Assert.Single(ExtensionGallery.List());
    private static ExtensionProcess Running => ExtensionHost.Running.Single(p => p.Name == "board");

    private static async Task Open()
    {
        var r = await ExtensionGallery.OpenAsync("board");
        Assert.True(r.Ok, r.Message);
    }

    [Fact]
    public async Task AnUntouchedCopyFollowsTheShippedAppWhenItIsOpened()
    {
        await Open();
        Assert.True(ExtensionHub.Close("board").Ok);
        ShipNew();
        Assert.False(Row.Update);                                                  // nothing to decide
        await Open();
        Assert.Equal("# two", Main());
        Assert.Equal("# helper 2", File.ReadAllText(Path.Combine(Copy, "muxapp.py")));
        Assert.True(File.Exists(Path.Combine(Copy, "web", "new.js")));
        Assert.False(File.Exists(Path.Combine(Copy, "web", "old.js")));            // gone from the app, so gone here
        Assert.True(Running.IsRunning);
        Assert.Empty(In(Backups));
    }

    [Fact]
    public async Task TheSharedHelperAloneIsAnUpdate_AlsoWhenTheAgentOpensTheApp()
    {
        await Open();
        ExtensionHub.Close("board");
        Write(Path.Combine(Gallery, "_lib", "muxapp.py"), "# helper 2");
        Assert.True((await ExtensionHub.OpenAsync("board", byUser: false)).Ok);
        Assert.Equal("# helper 2", File.ReadAllText(Path.Combine(Copy, "muxapp.py")));
    }

    [Fact]
    public async Task AChangedCopyStaysAndIsOfferedTheUpdate_WhichKeepsTheOldFolder()
    {
        await Open();
        ExtensionHub.Close("board");
        File.AppendAllText(Path.Combine(Copy, "main.py"), "# mine\n");
        Write(Path.Combine(Copy, "notes.txt"), "added by the user");
        ShipNew();
        await Open();
        Assert.Equal("# one", Main());                                             // opened as it is
        Assert.True(Row.Update);

        int pid = Running.ProcessId;
        var r = await ExtensionGallery.UpdateAsync("board");
        Assert.True(r.Ok, r.Message);
        Assert.Equal("# two", Main());
        Assert.Equal("added by the user", File.ReadAllText(Path.Combine(Copy, "notes.txt")));
        Assert.NotEqual(pid, Running.ProcessId);
        var backup = Assert.Single(In(Backups));
        Assert.Contains(backup, r.Message);
        Assert.EndsWith("# mine\n", File.ReadAllText(Path.Combine(backup, "main.py")));
        Assert.False(Row.Update);
    }

    [Fact]
    public async Task ACopyWithoutARecordIsOnlyOfferedTheUpdate_UnlessItIsTheShippedOne()
    {
        await Open();
        ExtensionHub.Close("board");
        var records = Path.Combine(_root, "state", ".gallery");
        Directory.Delete(records, recursive: true);                                // a copy made before records existed
        Assert.False(Row.Update);                                                  // it equals the shipped app: recorded now
        Directory.Delete(records, recursive: true);
        ShipNew();
        await Open();
        Assert.Equal("# one", Main());
        Assert.True(Row.Update);
        Assert.True((await ExtensionGallery.UpdateAsync("board")).Ok);
        Assert.Equal("# two", Main());
        Assert.Equal("# one", Main(Assert.Single(In(Backups))));
    }

    [Fact]
    public async Task ARunningAppIsNotTouched_ItIsUpdatedAtTheNextStart()
    {
        await Open();
        int pid = Running.ProcessId;
        ShipNew();
        await Open();
        ExtensionGallery.Refresh("board");
        Assert.Equal("# one", Main());
        Assert.Equal(pid, Running.ProcessId);
        Assert.True(Row.Update);                                                   // or now, if the user wants

        ExtensionHost.StopAll();                                                   // Mux ends and starts again
        ExtensionHub.ResetForTests();
        ExtensionGallery.RefreshAll();
        ExtensionHub.Load(_config);
        Assert.Equal("# two", Main());
        Assert.False(Row.Update);
    }

    [Fact]
    public async Task ACopyThatAnotherMuxProcessUsesIsNotTouched()
    {
        await Open();
        ExtensionHub.Close("board");
        ShipNew();
        using (new FileStream(Path.Combine(Apps, ".board.lock"), FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read))
        {
            ExtensionGallery.Refresh("board");
            Assert.Equal("# one", Main());
            var r = await ExtensionGallery.UpdateAsync("board");
            Assert.False(r.Ok);
            Assert.Contains("another Mux window", r.Message);
            Assert.Equal("# one", Main());
        }
        ExtensionGallery.Refresh("board");
        Assert.Equal("# two", Main());
    }

    [Theory]
    [InlineData("built", "# one")]
    [InlineData("moved", "# one")]
    [InlineData("swapped", "# two")]
    public async Task AnInterruptedUpdateLeavesOneWorkingCopy(string step, string left)
    {
        await Open();
        ExtensionHub.Close("board");
        ShipNew();
        ExtensionGallery.StepForTests = at => { if (at == step) throw new InvalidOperationException("killed"); };
        Assert.Throws<InvalidOperationException>(() => ExtensionGallery.Refresh("board"));
        var shipped = Path.Combine(Gallery, "board");
        ExtensionGallery.StepForTests = null;
        Directory.Move(shipped, shipped + ".away");                                // the next start, with nothing to update to
        ExtensionGallery.RefreshAll();
        Directory.Move(shipped + ".away", shipped);
        if (step == "moved") Assert.False(Directory.Exists(Copy));                 // not a shipped app: left alone, still beside its place

        ExtensionGallery.StepForTests = at => throw new IOException("the disk is full");
        ExtensionGallery.Refresh("board");
        Assert.Equal(left, Main());
        ExtensionGallery.StepForTests = null;
        await Open();
        Assert.Equal("# two", Main());
        Assert.True(Running.IsRunning);
        Assert.DoesNotContain(Directory.GetDirectories(Apps), d => Path.GetFileName(d) is ".board.old" or ".board.part");
    }

    [Fact]
    public async Task WhatTheAppSavedAndWhatWasAddedStays()
    {
        await Open();
        ExtensionHub.Close("board");
        var data = Path.Combine(ExtensionHub.DataDirectory("board"), "board.json");
        Write(data, "cards");
        Write(Path.Combine(Copy, "state.json"), "written by the app");
        Write(Path.Combine(Copy, "data", "x", "photo.bin"), "photo");
        Directory.CreateDirectory(Path.Combine(Copy, "inbox"));
        ShipNew();
        await Open();
        Assert.Equal("# two", Main());
        Assert.Equal("cards", File.ReadAllText(data));
        Assert.Equal("written by the app", File.ReadAllText(Path.Combine(Copy, "state.json")));
        Assert.Equal("photo", File.ReadAllText(Path.Combine(Copy, "data", "x", "photo.bin")));
        Assert.True(Directory.Exists(Path.Combine(Copy, "inbox")));
    }

    [Fact]
    public async Task AFileTheNewVersionAlsoBringsIsNotOverwrittenSilently()
    {
        await Open();
        ExtensionHub.Close("board");
        Write(Path.Combine(Copy, "web", "new.js"), "the user's own");
        ShipNew();
        await Open();
        Assert.Equal("# one", Main());
        Assert.Equal("the user's own", File.ReadAllText(Path.Combine(Copy, "web", "new.js")));
        Assert.True(Row.Update);
        Assert.True((await ExtensionGallery.UpdateAsync("board")).Ok);
        Assert.Equal("the user's own", File.ReadAllText(Path.Combine(Assert.Single(In(Backups)), "web", "new.js")));
    }

    [Fact]
    public async Task TheVeryFirstApp_OpensWithoutWaitingForALock()
    {
        Directory.Delete(Apps, recursive: true);                       // a new install has no apps folder yet
        var time = System.Diagnostics.Stopwatch.StartNew();
        var r = await ExtensionGallery.OpenAsync("board");
        Assert.True(r.Ok, r.Message);
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(8), $"took {time.Elapsed}");
    }

    [Fact]
    public async Task TwoOpensAtTheSameTimeBothWork()
    {
        for (int round = 0; round < 12; round++)
        {
            var both = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => ExtensionGallery.OpenAsync("board"))));
            Assert.All(both, r => Assert.True(r.Ok, r.Message));
            Assert.Equal("# one", Main());
            Assert.False(Directory.Exists(Path.Combine(Apps, ".board.part")));
            Assert.True(ExtensionHub.Delete("board").Ok);
        }
    }

    [Fact]
    public async Task AFolderSomebodyElsePutThereIsNotRunAsTheShippedApp()
    {
        Write(Path.Combine(Copy, "extension.json"), $$"""{ "name": "board", "process": { "command": "{{Python}}", "args": ["-u", "main.py"] } }""");
        Write(Path.Combine(Copy, "main.py"), "# foreign\nimport sys\nfor line in sys.stdin: pass\n");
        ExtensionHub.Load(_config);
        var r = await ExtensionGallery.OpenAsync("board");
        Assert.False(r.Ok);
        Assert.Contains("is not the board that comes with Mux", r.Message);
        Assert.DoesNotContain(ExtensionHost.Running, p => p.Name == "board");
        Assert.True((await ExtensionHub.OpenAsync("board", byUser: true)).Ok);     // the user may still choose it, knowing what it is
        ExtensionHub.Close("board");
        Assert.True((await ExtensionGallery.OpenAsync("board")).Ok);               // and is not asked again
        Assert.Equal("# foreign", Main());
    }

    [Fact]
    public async Task AnotherMuxProcessChangingTheListOfOpenAppsLosesNothing()
    {
        var file = ExtensionHub.StateOverride!;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        Task<ExtensionHub.AppResult> open;
        using (new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))   // it is changing the list
        {
            open = Task.Run(() => ExtensionGallery.OpenAsync("board"));
            await Task.Delay(700);
            File.WriteAllText(file, """{ "Opened": ["other"], "Approved": ["other"] }""");
        }
        Assert.True((await open).Ok);
        Assert.Contains("other", File.ReadAllText(file));
        Assert.Contains("board", File.ReadAllText(file));
    }

    [Fact]
    public async Task AKeptAppIsTheUsersOwn_AndAnOlderVersionIsNoUpdate()
    {
        Ship("one", helper: "# helper 1", extra: "old.js", version: "2.0.0");
        await Open();
        ExtensionHub.Close("board");
        ShipNew();                                                                 // 1.0.0 again: Mux was put back to an older one
        await Open();
        Assert.Equal("# one", Main());
        Assert.False(Row.Update);

        Ship("three", helper: "# helper 3", extra: "new.js", version: "3.0.0");
        Assert.True(Row.Update);
        Assert.True(ExtensionHub.Keep("board").Ok);
        Assert.False(Row.Update);
        var r = await ExtensionGallery.UpdateAsync("board");
        Assert.False(r.Ok);
        Assert.Contains("your own", r.Message);
        await Open();
        Assert.Equal("# one", Main(Path.Combine(_root, "installed", "board")));
        Assert.False(Directory.Exists(Copy));
    }
}
