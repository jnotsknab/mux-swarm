using System.Text.Json;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Extensions;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>Stopping a turn stops what a ready-made app's tool is doing (the shared helper, real processes).</summary>
[Collection("ConsoleState")]
public sealed class ExtensionCancelTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mux-cancel").FullName;
    private readonly AppConfig _config = new();
    private readonly AppConfig _oldApp = App.Config;
    private readonly Func<AppConfig> _oldConfig = ExtensionHub.Config;
    private readonly Action<object> _oldEmit = ExtensionHub.Emit;
    private readonly Func<int> _oldPages = ExtensionHub.Pages;

    public ExtensionCancelTests()
    {
        _config.Extensions = new ExtensionsConfig { Enabled = true, Dirs = [Path.Combine(_root, "installed")] };
        App.Config = _config;
        ExtensionHub.ResetForTests();
        ExtensionHub.Config = () => _config;
        ExtensionHub.Emit = _ => { };
        ExtensionHub.Pages = () => 0;
        ExtensionHub.AppsOverride = Path.Combine(_root, "apps");
        ExtensionHub.StateOverride = Path.Combine(_root, "apps.state.json");
        ExtensionHub.KeepOverride = Path.Combine(_root, "installed");
    }

    public void Dispose()
    {
        ExtensionHost.StopAll();
        ExtensionRegistry.Load(null);
        ExtensionHub.AppsOverride = ExtensionHub.StateOverride = ExtensionHub.KeepOverride = null;
        (ExtensionHub.Config, ExtensionHub.Emit, ExtensionHub.Pages, App.Config) = (_oldConfig, _oldEmit, _oldPages, _oldApp);
        ExtensionHub.ResetForTests();
        try { Directory.Delete(_root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // A tool that starts a long program, as the render and convert tools do.
    private const string Program = """
        import sys
        import muxapp as m

        def tool(p):
            proc = m.popen([sys.executable, "-c", "import time; time.sleep(120)"])
            (m.DATA / "started").write_text(str(proc.pid))
            m.on_cancel(lambda: m.end_tree(proc.pid))
            proc.wait()
            (m.DATA / "ended").write_text("cancelled" if m.cancelled() else "by itself")
            return {"content": "done"}

        m.serve({"tool/call": tool})
        """;

    [Fact]
    public async Task StoppingTheTurnEndsTheProgramTheToolStarted()
    {
        var dir = Path.Combine(_root, "apps", "slow");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "extension.json"), $$"""
            { "name": "slow", "process": { "command": "{{(OperatingSystem.IsWindows() ? "python" : "python3")}}", "args": ["-u", "main.py"] },
              "tools": [ { "name": "work", "description": "work", "parameters": { "type": "object" } } ], "web": { "api": 1 } }
            """);
        File.WriteAllText(Path.Combine(dir, "main.py"), Program);
        Directory.CreateDirectory(Path.Combine(dir, "web"));
        File.Copy(Path.Combine(PlatformContext.BaseDirectory, "Runtime", "gallery", "_lib", "muxapp.py"), Path.Combine(dir, "muxapp.py"));
        ExtensionHub.Load(_config);
        var opened = await ExtensionHub.OpenAsync("slow", byUser: true);
        Assert.True(opened.Ok, opened.Message);

        using var stop = new CancellationTokenSource();
        var use = AppTools.Build().OfType<AIFunction>().Single(f => f.Name == AppTools.UseName);
        var call = use.InvokeAsync(new AIFunctionArguments { ["app"] = "slow", ["tool"] = "work" }, stop.Token).AsTask();
        var data = ExtensionHub.DataDirectory("slow");
        await Until(() => File.Exists(Path.Combine(data, "started")));
        stop.Cancel();
        try { await call; } catch (OperationCanceledException) { }
        await Until(() => File.Exists(Path.Combine(data, "ended")));
        Assert.Equal("cancelled", File.ReadAllText(Path.Combine(data, "ended")));
    }

    private static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 150 && !done(); i++) await Task.Delay(100);
        Assert.True(done());
    }
}
