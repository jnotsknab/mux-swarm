using System.Text.Json;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Extensions;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Apps that fail to start or answer oddly, and finding a kept app again. Real processes; needs Python like the other
/// process tests.
/// </summary>
[Collection("ConsoleState")]
public sealed class ExtensionStartFailureTests : IDisposable
{
    private static readonly string Python = OperatingSystem.IsWindows() ? "python" : "python3";

    private readonly string _root = Directory.CreateTempSubdirectory("mux-startfail").FullName;
    private readonly AppConfig _config = new();
    private readonly AppConfig _oldApp = App.Config;
    private readonly Func<AppConfig> _oldConfig = ExtensionHub.Config;
    private readonly Action<object> _oldEmit = ExtensionHub.Emit;
    private readonly Func<int> _oldPages = ExtensionHub.Pages;
    private readonly Action<Action<System.Text.Json.Nodes.JsonObject>> _oldSave = ExtensionHub.SaveConfig;

    private string Apps => Path.Combine(_root, "apps");
    private string Installed => Path.Combine(_root, "installed");

    public ExtensionStartFailureTests()
    {
        _config.Extensions = new ExtensionsConfig { Enabled = true, Dirs = [Installed] };
        App.Config = _config;
        ExtensionHub.ResetForTests();
        ExtensionHub.Config = () => _config;
        ExtensionHub.Emit = _ => { };
        ExtensionHub.Pages = () => 0;
        ExtensionHub.SaveConfig = _ => { };
        ExtensionHub.AppsOverride = Apps;
        ExtensionHub.StateOverride = Path.Combine(_root, "apps.state.json");
        ExtensionHub.KeepOverride = Installed;
        ExtensionGallery.DirectoryOverride = Path.Combine(_root, "gallery");
        Directory.CreateDirectory(Installed);
        Directory.CreateDirectory(Apps);
    }

    public void Dispose()
    {
        ExtensionHost.StopAll();
        ExtensionRegistry.Load(null);
        ExtensionGallery.DirectoryOverride = null;
        ExtensionHub.AppsOverride = ExtensionHub.StateOverride = ExtensionHub.KeepOverride = null;
        (ExtensionHub.Config, ExtensionHub.Emit, ExtensionHub.Pages, ExtensionHub.SaveConfig, App.Config) = (_oldConfig, _oldEmit, _oldPages, _oldSave, _oldApp);
        ExtensionHub.ResetForTests();
        try { Directory.Delete(_root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void WriteApp(string name, string program, string? command = null)
    {
        var dir = Path.Combine(Apps, name);
        Directory.CreateDirectory(Path.Combine(dir, "web"));
        File.WriteAllText(Path.Combine(dir, "extension.json"), $$"""
            { "name": "{{name}}", "description": "test app", "process": { "command": "{{command ?? Python}}", "args": ["-u", "main.py"] },
              "tools": [ { "name": "ping", "description": "ping", "parameters": { "type": "object" } } ],
              "web": { "api": 1, "components": [ { "id": "view", "module": "view.js", "slot": "panel" } ] } }
            """);
        File.WriteAllText(Path.Combine(dir, "main.py"), program);
        File.WriteAllText(Path.Combine(dir, "web", "view.js"), "export default { component: () => null };");
    }

    private Task<ExtensionHub.AppResult> Open(string name)
    {
        ExtensionHub.Load(_config);
        return ExtensionHub.OpenAsync(name, byUser: true);
    }

    private string ErrorsLog(string name)
    {
        var path = Path.Combine(Apps, name, "errors.log");
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    private static async Task<string> Ping(string app)
    {
        var use = AppTools.Build().OfType<AIFunction>().Single(f => f.Name == AppTools.UseName);
        var result = await use.InvokeAsync(new AIFunctionArguments { ["app"] = app, ["tool"] = "ping" });
        return result?.ToString() ?? "";
    }

    // Answers every message that has no id with "id": null, as some JSON-RPC libraries do.
    private const string AnswersNotifications = """
        import json, sys
        def out(o): sys.stdout.write(json.dumps({"jsonrpc": "2.0", **o}) + "\n"); sys.stdout.flush()
        for line in sys.stdin:
            m = json.loads(line)
            if "id" not in m: out({"id": None, "result": {}}); out({"id": "text", "result": {}})
            elif m.get("method") == "tool/call": out({"id": m["id"], "result": {"content": "pong"}})
        """;

    [Fact]
    public async Task AReplyToTheInitializeNotificationIsIgnored()
    {
        WriteApp("dice", AnswersNotifications);
        var opened = await Open("dice");
        Assert.True(opened.Ok, opened.Message);
        Assert.Equal("pong", await Ping("dice"));
        Assert.True(Assert.Single(ExtensionHost.Running).IsRunning);
    }

    [Fact]
    public async Task AProgramThatEndsWhileOpeningSaysWhy()
    {
        WriteApp("broken", "import sys\nprint('ModuleNotFoundError: no module named dice_roller', file=sys.stderr)\nsys.exit(3)\n");
        var opened = await Open("broken");
        Assert.False(opened.Ok);
        Assert.Contains("dice_roller", opened.Message);
        Assert.Contains("code 3", ErrorsLog("broken"));
        Assert.Contains("dice_roller", ErrorsLog("broken"));
        Assert.Contains("dice_roller", await Ping("broken"));      // the agent reads it from the tool too
    }

    [Fact]
    public async Task AProgramThatCannotBeStartedSaysWhy()
    {
        WriteApp("absent", "", command: "mux-no-such-program");
        var opened = await Open("absent");
        Assert.False(opened.Ok);
        Assert.Contains("failed to start", opened.Message);
        Assert.Contains("failed to start", ErrorsLog("absent"));
        Assert.Contains("failed to start", string.Join(" ", ExtensionHub.Find("absent")!.Errors));
    }

    // Opens a panel and updates it many times in one go.
    private const string ManyUpdates = """
        import json, sys
        def out(o): sys.stdout.write(json.dumps({"jsonrpc": "2.0", **o}) + "\n"); sys.stdout.flush()
        for line in sys.stdin:
            m = json.loads(line)
            if m.get("method") == "initialize":
                out({"id": "o", "method": "ui/open", "params": {"id": "view", "view": {"type": "text", "text": "0"}}})
                for i in range(1, 3001):
                    out({"id": i, "method": "ui/update", "params": {"id": "view", "view": {"type": "text", "text": str(i)}}})
        """;

    [Fact]
    public async Task PanelUpdatesArriveInTheOrderTheyWereSent()
    {
        var surface = ExtensionPanels.Surface;
        var seen = new List<int>();
        void Saw(ExtensionPanels.Panel p) { lock (seen) seen.Add(int.Parse(p.Root.Text)); }
        ExtensionPanels.Surface = () => null;
        ExtensionPanels.Changed += Saw;
        try
        {
            WriteApp("many", ManyUpdates);
            Assert.True((await Open("many")).Ok);
            for (int i = 0; i < 200 && !Has(3000); i++) await Task.Delay(50);
            bool Has(int n) { lock (seen) return seen.Contains(n); }
            lock (seen) Assert.Equal(Enumerable.Range(0, 3001), seen);
        }
        finally
        {
            ExtensionPanels.Changed -= Saw;
            ExtensionPanels.CloseAll("many");
            ExtensionPanels.Surface = surface;
        }
    }

    [Fact]
    public async Task AKeptAppIsListedAndOpensByItsName()
    {
        WriteApp("tally", AnswersNotifications.Replace("if \"id\" not in m: out({\"id\": None, \"result\": {}}); out({\"id\": \"text\", \"result\": {}})", "if \"id\" not in m: pass"));
        Assert.True((await Open("tally")).Ok);
        Assert.True(ExtensionHub.Keep("tally").Ok);

        var again = await ExtensionHub.OpenAsync("tally", byUser: false);       // what app_open and /extensions open call
        Assert.True(again.Ok, again.Message);
        Assert.Equal("pong", await Ping("tally"));
        Assert.Contains(ExtensionHub.List(), ExtensionHub.IsKeptApp);
        Assert.Contains("tally", await Ping("no-such-app"));                    // the agent learns that it exists

        var missing = await ExtensionHub.OpenAsync("tallx", byUser: false);
        Assert.False(missing.Ok);
        Assert.Contains("tally", missing.Message);
    }
}
