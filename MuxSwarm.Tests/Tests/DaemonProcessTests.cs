using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>Saved triggers with real Mux processes on one Config.json. A file watch stands in for a schedule: same
/// ownership, but it fires in seconds.</summary>
public sealed class DaemonProcessTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mux-daemons-").FullName;
    private readonly HttpListener _model = new();
    private readonly int _modelPort = FreePort();
    private readonly List<string> _asked = [];
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly List<(Process Mux, StringBuilder Said)> _mine = [];

    private string Config => Path.Combine(_root, "Config.json");
    private string Inbox => Path.Combine(_root, "inbox");

    public DaemonProcessTests()
    {
        Directory.CreateDirectory(Inbox);
        _model.Prefixes.Add($"http://127.0.0.1:{_modelPort}/");
        _model.Start();
        _ = Answer();
        File.WriteAllText(Path.Combine(_root, "Swarm.json"), """{"singleAgent":{"name":"A","model":"m"},"orchestrator":{"model":"m"},"agents":[{"name":"A","description":"a","model":"m"}]}""");
    }

    public void Dispose()
    {
        foreach (var (mux, _) in _mine)
        {
            try { if (!mux.HasExited) { mux.Kill(entireProcessTree: true); mux.WaitForExit(5000); } } catch (InvalidOperationException) { }
            mux.Dispose();
        }
        _model.Close();
        _http.Dispose();
        try { Directory.Delete(_root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Save(bool enabled) => File.WriteAllText(Config, JsonSerializer.Serialize(new
    {
        setupCompleted = true, serveAddress = "127.0.0.1", filesystem = new { sandboxPath = _root, allowedPaths = new[] { _root } },
        llmProviders = new[] { new { name = "none", enabled = true, endpoint = $"http://127.0.0.1:{_modelPort}/v1", apiKeyEnvVar = "MUX_TEST_KEY" } },
        daemon = new { enabled, triggers = new[] { new { id = "inbox", type = "watch", path = Path.Combine(Inbox, "*.txt"), goal = "FIRED {filename}", cooldown = 30 } } },
    }));

    [Fact]
    public async Task ASavedTrigger_RunsInEveryStart_OnceForAllProcesses_AndTheNextOneTakesOver()
    {
        Save(enabled: true);
        var (first, _) = await Serve();
        var (_, second) = await Serve();
        await Serve("--stdio");                       // a child of some program
        await Drop("one.txt");
        await Until(() => Runs("one.txt") > 0, "the saved trigger did not run");
        await Task.Delay(3000);
        Assert.Equal(1, Runs("one.txt"));

        first.Kill();
        first.WaitForExit();
        await Until(async () => (await Triggers(second))[0].GetProperty("state").GetString() == "on", "nobody took over");
        await Until(() => { var said = _mine[1].Said; lock (said) return said.ToString().Contains("Watching:"); }, "the second process does not watch");
        await Drop("two.txt");
        await Until(() => Runs("two.txt") > 0, "the second process did not run it");
        await Task.Delay(2000);
        Assert.Equal(1, Runs("two.txt"));
    }

    [Fact]
    public async Task Mute_StopsTheFiring_AndSurvivesARestart_AndFireNowStillRuns()
    {
        Save(enabled: true);
        var (first, port) = await Serve("--daemon");
        await Post(port, "/api/daemon/inbox/toggle", """{"enabled":false}""");
        await Drop("muted.txt");
        await Task.Delay(3000);
        Assert.Equal(0, Runs("muted.txt"));
        first.Kill();
        first.WaitForExit();

        (_, port) = await Serve("--daemon");
        Assert.False((await Triggers(port))[0].GetProperty("enabled").GetBoolean());
        await Post(port, "/api/daemon/inbox/fire", "{}");
        await Until(() => Runs("FIRED") > 0, "fire now did not run");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TurningTheDaemonOnOrOff_IsSaved(bool on)
    {
        Save(enabled: !on);
        var (first, port) = await Serve("--daemon");
        await Post(port, "/api/daemon", on ? """{"enabled":true}""" : """{"enabled":false}""");
        first.Kill();
        first.WaitForExit();
        (_, port) = await Serve();
        await Until(async () => (await Json(port, "/api/health")).GetProperty("daemon").GetString() == (on ? "ready" : "off"), "the daemon is not as it was left");
    }

    private int Runs(string what) { lock (_asked) return _asked.Count(a => a.Contains("FIRED") && a.Contains(what)); }
    private Task Drop(string name) => File.WriteAllTextAsync(Path.Combine(Inbox, name), "x");

    private async Task<(Process, int)> Serve(params string[] more)
    {
        bool serve = !more.Contains("--stdio");
        var port = FreePort();
        var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["MUX_TEST_KEY"] = "none";
        foreach (var a in (string[])[typeof(App).Assembly.Location, "--cfg", Config, "--swarmcfg", Path.Combine(_root, "Swarm.json"), .. serve ? ["--serve", port.ToString()] : Array.Empty<string>(), .. more]) start.ArgumentList.Add(a);
        var mux = Process.Start(start)!;
        var said = new StringBuilder();
        _mine.Add((mux, said));
        DataReceivedEventHandler hear = (_, e) => { lock (said) said.AppendLine(e.Data); };
        mux.OutputDataReceived += hear;
        mux.ErrorDataReceived += hear;
        mux.BeginOutputReadLine();
        mux.BeginErrorReadLine();
        if (serve) await Until(async () => (await Json(port, "/api/health")).TryGetProperty("daemon", out var d) && d.GetString() != "starting", "the server did not start");
        await Task.Delay(serve ? 1500 : 5000);
        return (mux, port);
    }

    private async Task<JsonElement> Json(int port, string path) => JsonDocument.Parse(await _http.GetStringAsync($"http://127.0.0.1:{port}{path}")).RootElement;
    private async Task<JsonElement[]> Triggers(int port) => [.. (await Json(port, "/api/daemon")).GetProperty("items").EnumerateArray()];

    private async Task Post(int port, string path, string json)
    {
        var answer = await _http.PostAsync($"http://127.0.0.1:{port}{path}", new StringContent(json, Encoding.UTF8, "application/json"));
        Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync());
    }

    private async Task Answer()
    {
        try
        {
            while (true)
            {
                var c = await _model.GetContextAsync();
                using var reader = new StreamReader(c.Request.InputStream);
                var body = await reader.ReadToEndAsync();
                if (c.Request.Url!.AbsolutePath.Contains("chat/completions")) lock (_asked) _asked.Add(body);
                c.Response.ContentType = "text/event-stream";
                var text = "data: {\"id\":\"1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"done\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
                await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(text));
                c.Response.Close();
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private Task Until(Func<bool> done, string otherwise) => Until(() => Task.FromResult(done()), otherwise);
    private async Task Until(Func<Task<bool>> done, string otherwise)
    {
        for (var end = DateTime.UtcNow.AddSeconds(40); DateTime.UtcNow < end; await Task.Delay(200))
            try { if (await done()) return; }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or KeyNotFoundException) { }
        Assert.Fail(otherwise + "\n" + string.Join("\n----\n", _mine.Select(m => { lock (m.Said) return m.Said.ToString()[Math.Max(0, m.Said.Length - 1500)..]; })));
    }
}
