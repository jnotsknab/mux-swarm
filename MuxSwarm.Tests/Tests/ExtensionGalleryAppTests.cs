using System.Text.Json;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Extensions;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>The shipped Kanban and Live window apps as real processes. Docker is a script that only writes down what it
/// was asked, so nothing is ever started.</summary>
[Collection("ConsoleState")]
public sealed class ExtensionGalleryAppTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mux-gallery").FullName;
    private readonly AppConfig _config = new();
    private readonly AppConfig _oldApp = App.Config;
    private readonly Func<AppConfig> _oldConfig = ExtensionHub.Config;
    private readonly Action<object> _oldEmit = ExtensionHub.Emit;
    private readonly Func<int> _oldPages = ExtensionHub.Pages;
    private readonly Action<Action<System.Text.Json.Nodes.JsonObject>> _oldSave = ExtensionHub.SaveConfig;
    private readonly Func<string?> _surface = ExtensionPanels.Surface;
    private readonly string? _docker = Environment.GetEnvironmentVariable("MUX_BRIDGE_DOCKER");

    public ExtensionGalleryAppTests()
    {
        _config.Extensions = new ExtensionsConfig { Enabled = true, Dirs = [Path.Combine(_root, "installed")] };
        App.Config = _config;
        ExtensionHub.ResetForTests();
        ExtensionHub.Config = () => _config;
        ExtensionHub.Emit = _ => { };
        ExtensionHub.Pages = () => 0;
        ExtensionHub.SaveConfig = _ => { };
        ExtensionHub.AppsOverride = Path.Combine(_root, "apps");
        ExtensionHub.StateOverride = Path.Combine(_root, "apps.state.json");
        ExtensionHub.KeepOverride = Path.Combine(_root, "installed");
        ExtensionPanels.Surface = () => null;
        Directory.CreateDirectory(Path.Combine(_root, "apps"));
    }

    public void Dispose()
    {
        ExtensionHost.StopAll();
        ExtensionRegistry.Load(null);
        ExtensionPanels.Surface = _surface;
        Environment.SetEnvironmentVariable("MUX_BRIDGE_DOCKER", _docker);
        ExtensionHub.AppsOverride = ExtensionHub.StateOverride = ExtensionHub.KeepOverride = null;
        (ExtensionHub.Config, ExtensionHub.Emit, ExtensionHub.Pages, ExtensionHub.SaveConfig, App.Config) = (_oldConfig, _oldEmit, _oldPages, _oldSave, _oldApp);
        ExtensionHub.ResetForTests();
        try { Directory.Delete(_root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<ExtensionProcess> Open(string name)
    {
        var opened = await ExtensionGallery.OpenAsync(name);
        Assert.True(opened.Ok, opened.Message);
        return ExtensionHost.Running.Single(p => p.Name == name);
    }

    private static async Task<JsonElement> Ask(ExtensionProcess app, string method, object @params)
    {
        var reply = await app.RequestAsync(method, @params, TimeSpan.FromSeconds(30));
        Assert.True(reply.TryGetProperty("result", out var result), reply.ToString());
        return result;
    }

    private static async Task<T> Until<T>(Func<Task<T>> get, Func<T, bool> done)
    {
        var value = await get();
        for (int i = 0; i < 100 && !done(value); i++) { await Task.Delay(100); value = await get(); }
        Assert.True(done(value), value?.ToString());
        return value;
    }

    /// <summary>A file that is there but cannot be read (half-written, damaged, held by another program) is the user's work:
    /// nothing is saved over it, the app says so, and it goes on once the file can be read again.</summary>
    [Theory]
    [InlineData("kanban", "board.json", "add", """{"text":"new"}""", """{"cards":[{"id":"x","col":"todo","text":"my own card"}]}""", "my own card")]
    [InlineData("model-studio", "pot.json", "set", """{"height":95}""", """{"params":{"width":44,"depth":44,"height":80},"rev":7}""", "44")]
    public async Task AFileThatCannotBeReadIsNeverReplaced(string name, string file, string tool, string args, string mine, string marker)
    {
        var path = Path.Combine(ExtensionHub.DataDirectory(name), file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var damaged = mine[..^3];
        File.WriteAllText(path, damaged);
        var app = await Open(name);
        async Task<string> Change() => (await app.RequestAsync("tool/call", new { name = tool, arguments = JsonDocument.Parse(args).RootElement }, TimeSpan.FromSeconds(30))).ToString();

        var refused = await Change();
        Assert.Contains("cannot be read, so nothing was changed", refused);
        Assert.Equal(damaged, File.ReadAllText(path));

        File.WriteAllText(path, mine);
        Assert.DoesNotContain("cannot be read", await Change());
        Assert.Contains(marker, File.ReadAllText(path));
        Assert.DoesNotContain("Try moving this card", File.ReadAllText(path));
    }

    /// <summary>"Put my notes next to the chat": the agent shows the user's own folder, but only one it may work in itself.</summary>
    [Fact]
    public async Task TheAgentChoosesTheNotesFolder_InsideItsOwnFoldersOnly()
    {
        var mine = Directory.CreateDirectory(Path.Combine(_root, "box", "notes")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_root, "private")).FullName;
        File.WriteAllText(Path.Combine(mine, "trip.md"), "# Trip");
        _config.Filesystem.SandboxPath = Path.Combine(_root, "box");
        var app = await Open("vault");
        async Task<string> Tool(string name, object arguments) => (await Ask(app, "tool/call", new { name, arguments })).GetProperty("content").GetString()!;
        Assert.Contains("sample notes", await Tool("list", new { }));
        Assert.StartsWith("Not changed", await Tool("folder", new { path = other }));
        Assert.StartsWith("Not changed", await Tool("folder", new { path = Path.Combine(mine, "..", "..", "private") }));
        Assert.Contains(mine, await Tool("folder", new { }));                       // found without a path
        var second = Directory.CreateDirectory(Path.Combine(_root, "box", "work", "journal")).FullName;
        File.WriteAllText(Path.Combine(second, "monday.md"), "# Monday");
        var several = await Tool("folder", new { });
        Assert.StartsWith("Not changed", several);
        Assert.Contains(second, several);
        Assert.Contains("1 notes", await Tool("folder", new { path = mine }));
        var list = await Tool("list", new { });
        Assert.Contains("trip.md", list);
        Assert.DoesNotContain("sample", list);
    }

    private static string Panel(string app) => ExtensionPanels.Get(app, "view")?.View.ToString() ?? "";

    [Fact]
    public void ANarrowSlidePanelIsNotCalledAPhone()
    {
        var view = File.ReadAllText(Path.Combine(PlatformContext.BaseDirectory, "Runtime", "gallery", "studio", "web", "view.js"));
        Assert.DoesNotContain("On a phone", view);
        Assert.Contains("This panel is narrow", view);
    }

    [Fact]
    public async Task KanbanIsOneBoardForThePageTheTerminalAndTheAgent()
    {
        var app = await Open("kanban");
        var added = await Ask(app, "tool/call", new { name = "add", arguments = new { text = "water the plants" } });
        Assert.Contains("[todo]  water the plants", added.ToString());

        // The terminal view: open it, add a card, choose it, move it right and change its text.
        Assert.Contains(ExtensionCommands.Entries, c => c.Cmd == "/board");
        await Ask(app, "command/run", new { name = "board", args = "" });
        await Until(() => Task.FromResult(Panel("kanban")), v => v.Contains("water the plants") && v.Contains("To do (2)"));
        ExtensionPanels.SendEvent("kanban", "view", "add", "submit", "feed the cat");
        var view = await Until(() => Task.FromResult(Panel("kanban")), v => v.Contains("Chosen card: feed the cat"));
        ExtensionPanels.SendEvent("kanban", "view", "right", "press", null);
        view = await Until(() => Task.FromResult(Panel("kanban")), v => v.Contains("In progress (2)"));
        var key = view.Split('"').First(s => s.StartsWith("edit_", StringComparison.Ordinal));
        ExtensionPanels.SendEvent("kanban", "view", key, "submit", "feed both cats");
        await Until(() => Task.FromResult(Panel("kanban")), v => v.Contains("Chosen card: feed both cats"));

        // The page reads and changes the same board.
        var board = (await Ask(app, "app/call", new { method = "board", @params = new { } })).GetProperty("cards");
        var card = board.EnumerateArray().Single(c => c.GetProperty("text").GetString() == "feed both cats");
        Assert.Equal("doing", card.GetProperty("col").GetString());
        await Ask(app, "app/call", new { method = "apply", @params = new { op = "delete", id = card.GetProperty("id").GetString() } });
        await Until(() => Task.FromResult(Panel("kanban")), v => !v.Contains("feed both cats"));
    }

    [Fact]
    public async Task LiveWindowBuildsItsImageOnlyWhenAskedAndSaysWhenDockerIsNotRunning()
    {
        string log = Path.Combine(_root, "docker.log"), built = Path.Combine(_root, "built"), down = Path.Combine(_root, "down");
        var fake = Path.Combine(_root, OperatingSystem.IsWindows() ? "docker.cmd" : "docker.sh");
        File.WriteAllText(fake, OperatingSystem.IsWindows()
            ? $"@echo off\r\necho %*>>\"{log}\"\r\nif exist \"{down}\" (echo cannot connect to the daemon 1>&2 & exit /b 1)\r\nif \"%1\"==\"build\" (findstr \"^\" >nul & echo done>\"{built}\" & exit /b 0)\r\nif exist \"{built}\" exit /b 0\r\necho Error: No such image 1>&2\r\nexit /b 1\r\n"
            : $"#!/bin/sh\necho \"$@\" >> '{log}'\n[ -e '{down}' ] && {{ echo 'cannot connect to the daemon' >&2; exit 1; }}\n[ \"$1\" = build ] && {{ cat > /dev/null; echo done > '{built}'; exit 0; }}\n[ -e '{built}' ] && exit 0\necho 'Error: No such image' >&2; exit 1\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Environment.SetEnvironmentVariable("MUX_BRIDGE_DOCKER", fake);
        File.WriteAllText(down, "");

        var app = await Open("window");
        Task<JsonElement> State(string method = "state") => Ask(app, "app/call", new { method, @params = new { } });
        var where = (await State()).GetProperty("where");
        Assert.False(where.GetProperty("canPrepare").GetBoolean());
        Assert.Contains("not running", where.GetProperty("how").GetString());

        File.Delete(down);
        where = (await State()).GetProperty("where");
        Assert.True(where.GetProperty("canPrepare").GetBoolean(), where.ToString());
        Assert.DoesNotContain("build", File.ReadAllText(log));                  // looking builds nothing

        await State("prepare");
        var ready = await Until(() => State(), s => s.GetProperty("where").GetProperty("found").GetBoolean());
        Assert.Contains("build -t mux-bridge-window -", File.ReadAllText(log));
        Assert.DoesNotContain("run ", File.ReadAllText(log));                   // and preparing starts nothing
        Assert.Equal("", ready.GetProperty("error").GetString());
    }
}
