using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>Each thread is a process of its own. However the server ends, none of them may stay behind, also not one
/// that is in the middle of a turn.</summary>
public sealed class ThreadChildrenEndTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mux-threads-").FullName;
    private readonly TcpListener _model = new(IPAddress.Loopback, 0);
    private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly HashSet<int> _mine = [];

    public void Dispose()
    {
        _model.Stop();
        _http.Dispose();
        foreach (var pid in _mine)
            try { using var p = Process.GetProcessById(pid); p.Kill(entireProcessTree: true); p.WaitForExit(5000); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        try { Directory.Delete(_root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData("terminate")]
    [InlineData("ctrl-c")]
    [InlineData("killed")]
    [InlineData("restart")]
    public async Task WhenTheServerEnds_NoThreadStaysBehind(string how)
    {
        if (OperatingSystem.IsWindows() && how is ("terminate" or "ctrl-c")) return;   // no such signals there
        _model.Start();
        _ = AnswerNever();
        var port = FreePort();
        using var mux = StartServer(port);
        var url = $"http://127.0.0.1:{port}";
        await Until(async () => (await _http.GetAsync(url + "/api/health")).IsSuccessStatusCode, 40, "the server did not start");

        string busy = "";
        for (int i = 0; i < 2; i++)
        {
            var made = await _http.PostAsync(url + "/api/threads", new StringContent("{}", Encoding.UTF8, "application/json"));
            var text = await made.Content.ReadAsStringAsync();
            Assert.True(made.IsSuccessStatusCode, text);
            busy = JsonDocument.Parse(text).RootElement.GetProperty("thread").GetProperty("id").GetString()!;
        }
        var children = ChildrenOf(mux.Id);
        _mine.UnionWith(children);
        Assert.True(children.Count >= 2, $"expected two thread processes, found {children.Count}");
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws?thread={busy}&replay=0"), CancellationToken.None);
        await ws.SendAsync(Encoding.UTF8.GetBytes("hello"), WebSocketMessageType.Text, true, CancellationToken.None);
        var said = Listen(ws);
        await Task.WhenAny(_asked.Task, Task.Delay(30_000));
        Assert.True(_asked.Task.IsCompleted, "the thread did not ask the model:\n" + said);   // from here the turn waits for the model

        switch (how)
        {
            case "terminate": Assert.Equal(0, kill(mux.Id, 15)); break;
            case "ctrl-c": Assert.Equal(0, kill(mux.Id, 2)); break;
            case "killed": mux.Kill(entireProcessTree: false); break;
            default: await _http.PostAsync(url + "/api/restart", null); break;
        }
        await Until(() => Task.FromResult(!children.Any(IsRunning)), 20, "still running: " + string.Join(", ", children.Where(IsRunning)));
        if (how == "restart")
        {
            await Until(async () => (await _http.GetAsync(url + "/api/health")).IsSuccessStatusCode, 40, "the server did not come back");
            WindowsLines = Read();
            foreach (var p in Process.GetProcesses())
                using (p)
                    if (CommandLine(p.Id).Contains(_root) || p.Id == mux.Id) _mine.Add(p.Id);
            using var threads = JsonDocument.Parse(await _http.GetStringAsync(url + "/api/threads"));
            Assert.DoesNotContain(busy, threads.RootElement.ToString());
        }
    }

    private Process StartServer(int port)
    {
        string config = Path.Combine(_root, "Config.json"), swarm = Path.Combine(_root, "Swarm.json");
        File.WriteAllText(config, JsonSerializer.Serialize(new
        {
            setupCompleted = true, serveAddress = "127.0.0.1", filesystem = new { sandboxPath = _root, allowedPaths = new[] { _root } },
            llmProviders = new[] { new { name = "none", enabled = true, endpoint = $"http://127.0.0.1:{((IPEndPoint)_model.LocalEndpoint).Port}/v1", apiKeyEnvVar = "MUX_TEST_KEY" } },
        }));
        File.WriteAllText(swarm, """{"singleAgent":{"name":"A","model":"m"},"orchestrator":{"model":"m"},"agents":[{"name":"A","description":"a","model":"m"}]}""");
        var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["MUX_TEST_KEY"] = "none";
        foreach (var a in new[] { typeof(App).Assembly.Location, "--cfg", config, "--swarmcfg", swarm, "--serve", port.ToString() }) start.ArgumentList.Add(a);
        var mux = Process.Start(start)!;
        _mine.Add(mux.Id);
        mux.OutputDataReceived += (_, _) => { };
        mux.ErrorDataReceived += (_, _) => { };
        mux.BeginOutputReadLine();
        mux.BeginErrorReadLine();
        return mux;
    }

    private static StringBuilder Listen(ClientWebSocket ws)
    {
        var said = new StringBuilder();
        _ = Task.Run(async () =>
        {
            var buffer = new byte[16 * 1024];
            try
            {
                while (ws.State == WebSocketState.Open)
                    if (await ws.ReceiveAsync(buffer, CancellationToken.None) is { MessageType: WebSocketMessageType.Text } r) lock (said) said.Append(Encoding.UTF8.GetString(buffer, 0, r.Count));
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { }
        });
        return said;
    }

    /// <summary>A model that takes the question and never answers.</summary>
    private async Task AnswerNever()
    {
        var open = new List<TcpClient>();
        try
        {
            while (true)
            {
                var client = await _model.AcceptTcpClientAsync();
                open.Add(client);
                var buffer = new byte[4096];
                _ = client.GetStream().ReadAsync(buffer).AsTask().ContinueWith(r =>
                {
                    if (r.IsCompletedSuccessfully && Encoding.ASCII.GetString(buffer, 0, r.Result).Contains("chat/completions")) _asked.TrySetResult();
                }, TaskScheduler.Default);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        foreach (var c in open) c.Dispose();
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static async Task Until(Func<Task<bool>> done, int seconds, string otherwise)
    {
        for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; await Task.Delay(300))
            try { if (await done()) return; }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
        Assert.Fail(otherwise);
    }

    /// <summary>The thread processes of our server: they are started with its config and <c>--agent-mode</c>.</summary>
    private List<int> ChildrenOf(int server)
    {
        WindowsLines = Read();
        return [.. Process.GetProcesses().Select(p => { using (p) return p.Id; }).Where(id => id != server && CommandLine(id) is var c && c.Contains(_root) && c.Contains("--agent-mode"))];
    }

    private static string CommandLine(int pid)
    {
        if (!OperatingSystem.IsWindows())
            try { return File.ReadAllText($"/proc/{pid}/cmdline").Replace('\0', ' '); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
        return WindowsLines.Value.GetValueOrDefault(pid, "");
    }

    private static Lazy<Dictionary<int, string>> WindowsLines = Read();

    private static Lazy<Dictionary<int, string>> Read() => new(() =>
    {
        var ask = new ProcessStartInfo("powershell", ["-NoProfile", "-Command",
            "Get-CimInstance Win32_Process -Filter \"Name='dotnet.exe' or Name='MuxSwarm.exe'\" | ForEach-Object { '{0} {1}' -f $_.ProcessId, $_.CommandLine }"])
            { RedirectStandardOutput = true, CreateNoWindow = true };
        using var p = Process.Start(ask)!;
        return p.StandardOutput.ReadToEnd().Split('\n').Select(l => l.Trim().Split(' ', 2)).Where(l => l.Length == 2)
            .ToDictionary(l => int.Parse(l[0]), l => l[1]);
    });

    private static bool IsRunning(int pid)
    {
        if (!OperatingSystem.IsWindows())
            try { return !File.ReadAllText($"/proc/{pid}/stat").Split(')')[^1].TrimStart().StartsWith('Z'); }   // ended, only not collected yet
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);
}
