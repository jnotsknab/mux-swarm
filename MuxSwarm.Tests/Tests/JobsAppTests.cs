using System.Text.Json;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Extensions;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>The shipped Jobs app as a real process. The Mux it starts is a script that speaks the same protocol, so no model is asked.</summary>
[Collection("ConsoleState")]
public sealed class JobsAppTests : IDisposable
{
    // The task decides: "ask" asks a typed question, "fail" ends in a failed turn, "wait" runs until it is cancelled.
    private const string Mux = """
        import json, os, sys
        sessions, n = sys.argv[1], 0
        def out(**m): print(json.dumps({"jsonrpc": "2.0", **m}), flush=True)
        def say(t): out(method="session/update", params={"update": {"sessionUpdate": "agent_message_chunk", "content": {"type": "text", "text": t}}})
        def end(outcome="ok", **more): out(id=prompt, result={"stopReason": "end_turn", "_meta": {"mux": {"outcome": outcome, **more}}})
        assert sys.argv[2:] == ["--serve", "0", "--acp"] and os.environ["MUX_JOB"] == "1"
        for line in sys.stdin:
            m = json.loads(line); method = m.get("method")
            if method == "initialize":
                assert m["params"]["clientCapabilities"]["_meta"]["mux"]["askUser"] is True
                out(id=m["id"], result={})
            elif method == "session/new":
                sid = f"s{os.getpid()}"; os.makedirs(os.path.join(sessions, sid)); out(id=m["id"], result={"sessionId": sid})
            elif method == "session/prompt":
                prompt, task = m["id"], m["params"]["prompt"][0]["text"]
                open(os.path.join(sessions, sid, "agent_session.json"), "w").write("{}")
                if task == "ask": out(id=77, method="_mux/ask_user", params={"question": "Which name?", "type": "text", "options": []})
                elif task == "fail": end("failed", error="no credit")
                elif task == "wait": say("still going")
                else: say("did " + task); end()
            elif method == "session/cancel": out(id=prompt, result={"stopReason": "cancelled"})
            elif m.get("id") == 77: say("named " + str(m["result"].get("text"))); end()
        """;

    private readonly string _root = Directory.CreateTempSubdirectory("mux-jobs").FullName;
    private readonly AppConfig _config = new(), _oldApp = App.Config;
    private readonly Func<AppConfig> _oldConfig = ExtensionHub.Config;
    private readonly Action<object> _oldEmit = ExtensionHub.Emit;
    private readonly Func<int> _oldPages = ExtensionHub.Pages;
    private readonly Action<Action<System.Text.Json.Nodes.JsonObject>> _oldSave = ExtensionHub.SaveConfig;
    private readonly Func<string?> _surface = ExtensionPanels.Surface;
    private readonly Func<MuxCommand.Info> _mux = MuxCommand.Current;

    public JobsAppTests()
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
        string script = Path.Combine(_root, "mux.py"), sessions = Directory.CreateDirectory(Path.Combine(_root, "sessions")).FullName;
        File.WriteAllText(script, Mux);
        MuxCommand.Current = () => new([OperatingSystem.IsWindows() ? "python" : "python3", "-u", script, sessions], _root, sessions);
    }

    public void Dispose()
    {
        ExtensionHost.StopAll();
        ExtensionRegistry.Load(null);
        ExtensionPanels.Surface = _surface;
        MuxCommand.Current = _mux;
        ExtensionHub.AppsOverride = ExtensionHub.StateOverride = ExtensionHub.KeepOverride = null;
        (ExtensionHub.Config, ExtensionHub.Emit, ExtensionHub.Pages, ExtensionHub.SaveConfig, App.Config) = (_oldConfig, _oldEmit, _oldPages, _oldSave, _oldApp);
        ExtensionHub.ResetForTests();
        try { Directory.Delete(_root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static ExtensionProcess Jobs => ExtensionHost.Running.Single(p => p.Name == "jobs");

    private static async Task<JsonElement> Ask(string method, object @params)
    {
        var reply = await Jobs.RequestAsync(method, @params, TimeSpan.FromSeconds(30));
        return reply.TryGetProperty("result", out var result) ? result : reply;
    }

    private static Task<JsonElement> Call(string method, object? @params = null) => Ask("app/call", new { method, @params = @params ?? new { } });

    private static async Task Open()
    {
        var opened = await ExtensionGallery.OpenAsync("jobs");
        Assert.True(opened.Ok, opened.Message);
    }

    private static string State(JsonElement job) => job.GetProperty("state").GetString()!;

    private static async Task<int> Add(string task) =>
        (await Call("add", new { task })).GetProperty("jobs").EnumerateArray().Last().GetProperty("id").GetInt32();

    private static async Task<JsonElement> Until(int id, params string[] states)
    {
        JsonElement job = default;
        for (int i = 0; i < 200; i++)
        {
            job = (await Call("list")).GetProperty("jobs").EnumerateArray().Single(j => j.GetProperty("id").GetInt32() == id);
            if (states.Contains(State(job))) return job;
            await Task.Delay(100);
        }
        throw new Xunit.Sdk.XunitException(job.ToString());
    }

    [Fact]
    public async Task AJobRunsInItsOwnSessionOneAfterTheOther()
    {
        await Open();
        int first = await Add("wait"), second = await Add("the washing");
        var running = await Until(first, "running");
        await Task.Delay(2500);
        Assert.Equal("waiting", State(await Until(second, "waiting", "running", "done")));

        await Call("stop", new { id = first });
        var stopped = await Until(first, "stopped");
        var done = await Until(second, "done");
        Assert.Equal("did the washing", done.GetProperty("result").GetString());
        Assert.True(done.GetProperty("saved").GetBoolean());
        Assert.NotEqual(stopped.GetProperty("session").GetString(), done.GetProperty("session").GetString());
    }

    [Fact]
    public async Task AQuestionWaitsForTheUserAndTheAgentCannotAnswerIt()
    {
        await Open();
        int id = await Add("ask");
        var ask = (await Until(id, "asks", "done")).GetProperty("ask");
        Assert.Equal("Which name?", ask.GetProperty("text").GetString());
        await Task.Delay(1500);
        Assert.Equal("asks", State(await Until(id, "asks", "done")));
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(PlatformContext.BaseDirectory, "Runtime", "gallery", "jobs", "extension.json")));
        Assert.Equal(["add", "list", "result"], manifest.RootElement.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()));

        await Call("answer", new { id, ask = ask.GetProperty("id").GetInt32(), value = "/qc plan.txt" });
        Assert.Equal("named /qc plan.txt", (await Until(id, "done")).GetProperty("result").GetString());
    }

    [Fact]
    public async Task AFailedTurnIsAFailedJobAndCommandsAreNoTasks()
    {
        await Open();
        Assert.Equal("no credit", (await Until(await Add("fail"), "failed", "done")).GetProperty("error").GetString());
        foreach (var bad in new[] { "/qc", " !dir", " " })
            Assert.True((await Call("add", new { task = bad })).TryGetProperty("error", out _), bad);
        Assert.Contains("[Failed]", (await Ask("tool/call", new { name = "list", arguments = new { } })).ToString());
    }

    [Fact]
    public async Task ARestartSaysWhatWasInterruptedAndGoesOnWithTheRest()
    {
        await Open();
        int first = await Add("wait"), second = await Add("the dishes");
        for (int i = 0; i < 100 && !(await Until(first, "running")).TryGetProperty("session", out _); i++) await Task.Delay(100);
        ExtensionHub.Reload("jobs");
        var job = await Until(first, "interrupted");
        Assert.Contains("restarted", job.GetProperty("error").GetString());
        Assert.True(job.GetProperty("saved").GetBoolean());
        await Until(second, "done");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAppThatStopsTogetherWithMuxIsNoError(bool ending)
    {
        await Open();
        string log = Path.Combine(_root, "apps", "jobs", "errors.log");
        int pid = ExtensionHub.Find("jobs")!.Pid!.Value;
        ProcessCleanup.Ending = ending;
        try
        {
            var app = Jobs;
            System.Diagnostics.Process.GetProcessById(pid).Kill();
            for (int i = 0; i < 100 && (app.IsRunning || (!ending && !File.Exists(log))); i++) await Task.Delay(50);
            Assert.False(app.IsRunning);
            await Task.Delay(300);
            Assert.Equal(!ending, File.Exists(log));
        }
        finally { ProcessCleanup.Ending = false; }
    }

    [Fact]
    public async Task TheCommandOpensTheListInTheTerminal()
    {
        await Open();
        await Ask("command/run", new { name = "jobs", args = "add the washing" });
        await Ask("command/run", new { name = "jobs", args = "" });
        for (int i = 0; i < 100 && ExtensionPanels.Get("jobs", "view")?.View.ToString().Contains("the washing") != true; i++) await Task.Delay(100);
        Assert.Contains("the washing", ExtensionPanels.Get("jobs", "view")?.View.ToString());
    }

    [Fact]
    public void TheCommandForAnotherMuxNamesThisConfigAndWorkspace()
    {
        var mux = _mux();
        Assert.Contains("--cfg", mux.Command);
        Assert.Equal(Path.GetFullPath(PlatformContext.SwarmPath), mux.Command[mux.Command.ToList().IndexOf("--swarmcfg") + 1]);
        Assert.Equal(PlatformContext.SessionsDirectory, mux.Sessions);
    }
}
