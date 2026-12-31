using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>A service manager stops Mux with SIGTERM. The web server installs a handler of its own that only stops the
/// server, so the process has to end through ours, also long after the start.</summary>
public sealed class TerminateSignalTests
{
    [Fact]
    public async Task AServer_EndsWhenItIsAskedToTerminate()
    {
        if (OperatingSystem.IsWindows()) return;   // no such signal there
        var root = Directory.CreateTempSubdirectory("mux-term-").FullName;
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        string config = Path.Combine(root, "Config.json"), swarm = Path.Combine(root, "Swarm.json");
        File.WriteAllText(config, JsonSerializer.Serialize(new
        {
            setupCompleted = true, serveAddress = "127.0.0.1", filesystem = new { sandboxPath = root, allowedPaths = new[] { root } },
            llmProviders = new[] { new { name = "none", enabled = true, endpoint = "http://127.0.0.1:9/v1", apiKeyEnvVar = "PATH" } },
        }));
        File.WriteAllText(swarm, """{"singleAgent":{"name":"A","model":"m"},"orchestrator":{"model":"m"},"agents":[{"name":"A","description":"a","model":"m"}]}""");
        var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { typeof(App).Assembly.Location, "--cfg", config, "--swarmcfg", swarm, "--serve", port.ToString() }) start.ArgumentList.Add(a);
        using var mux = Process.Start(start)!;
        var said = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        mux.OutputDataReceived += (_, e) => said.Enqueue(e.Data);
        mux.ErrorDataReceived += (_, e) => said.Enqueue(e.Data);
        mux.BeginOutputReadLine();
        mux.BeginErrorReadLine();
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            var up = false;
            for (int i = 0; i < 60 && !up && !mux.HasExited; i++)
            {
                await Task.Delay(500);
                try { up = (await http.GetAsync($"http://127.0.0.1:{port}/api/health")).IsSuccessStatusCode; }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
            }
            Assert.True(up, "the server did not start:\n" + string.Join('\n', said.TakeLast(12)));
            Assert.Equal(0, kill(mux.Id, 15));
            Assert.True(mux.WaitForExit(10_000), "still running 10 s after SIGTERM");
        }
        finally
        {
            if (!mux.HasExited) { mux.Kill(entireProcessTree: true); mux.WaitForExit(5000); }
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);
}
