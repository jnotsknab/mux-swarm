using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MuxSwarm.State;

namespace MuxSwarm.Tests;

[Collection("ConsoleState")]
public class RelauncherTests
{
    [Fact]
    public void SuccessorArgs_DropsAnEarlierRelaunchPairOnly()
    {
        Assert.Equal(["--serve", "8000"], Relauncher.SuccessorArgs(["--serve", "8000"]));
        Assert.Equal(["--serve", "--daemon"], Relauncher.SuccessorArgs(["--serve", "--relaunch-after", "12", "--daemon"]));
        Assert.Equal(["--serve"], Relauncher.SuccessorArgs(["--serve", "--relaunch-after"]));
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("", "\"\"")]
    [InlineData("two words", "\"two words\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"C:\a dir\", "\"C:\\a dir\\\\\"")]
    [InlineData(@"C:\dir\", @"C:\dir\")]
    public void Quote_FollowsTheCommandLineRules(string arg, string expected)
        => Assert.Equal(expected, Relauncher.Quote(arg));

    // The start reads Swarm.json strictly: what it cannot read must stop the restart, not the server.
    [Theory]
    [InlineData("{ \"agents\": [], }")]
    [InlineData("{ // note\n \"agents\": [] }")]
    public void Preflight_RefusesASwarmFileTheStartCannotRead(string swarm)
    {
        var field = typeof(MuxSwarm.Engine.PlatformContext).GetField("_swarmPathOverride", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var before = field.GetValue(null);
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, swarm);
            field.SetValue(null, path);
            Assert.StartsWith(Path.GetFileName(path) + " cannot be read", Relauncher.Preflight());
        }
        finally { field.SetValue(null, before); File.Delete(path); }
    }

    [Fact]
    public void Preflight_SaysWhyASuccessorCouldNotStart()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{ \"setupCompleted\": true, // comment\n }");
            Assert.Null(Relauncher.CheckConfig<MuxSwarm.Engine.AppConfig>(path));
            File.WriteAllText(path, "{ broken");
            Assert.Contains("cannot be read", Relauncher.CheckConfig<MuxSwarm.Engine.AppConfig>(path));
            Assert.Contains("binary not found", Relauncher.CheckBinary(path + ".missing"));
            Assert.NotNull(Relauncher.CheckBinary(path));   // exists, but is no program
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// A real server with redirected standard streams is restarted twice. The successor must still be
    /// there after the old process has exited (it used to die with it), with sign-in still on.
    /// </summary>
    [Fact]
    public async Task Restart_ServeComesBack_Twice()
    {
        var name = OperatingSystem.IsWindows() ? "MuxSwarm.exe" : "MuxSwarm";
        var dir = Directory.CreateTempSubdirectory("mux-relaunch-").FullName;
        Process? server = null;
        try
        {
            CopyProgram(AppContext.BaseDirectory, dir);
            var port = FreePort();
            WriteConfig(dir);

            var psi = new ProcessStartInfo(Path.Combine(dir, name))
            {
                WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in new[] { "--serve", port.ToString() }) psi.ArgumentList.Add(a);
            psi.Environment["MUX_RELAUNCH_TEST_KEY"] = "x";
            psi.Environment["MUX_CLIPROXY_HOME"] = Path.Combine(dir, "cliproxy");
            server = Process.Start(psi)!;
            var output = new System.Text.StringBuilder();
            server.OutputDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
            server.ErrorDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
            server.BeginOutputReadLine();
            server.BeginErrorReadLine();

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.Authorization = new("Bearer", "relaunch-test-token");
            Assert.True(await Listening(http, port, null), "first start: " + output);

            for (var round = 1; round <= 2; round++)
            {
                var before = Uptime();
                Assert.Equal(HttpStatusCode.Accepted, (await http.PostAsync("/api/restart", null)).StatusCode);
                Assert.True(await Listening(http, port, before), $"restart {round} did not come back: {output}");
                await Task.Delay(1500);
                Assert.Single(Instances(dir));
            }

            using var anonymous = new HttpClient { BaseAddress = http.BaseAddress };
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/sessions")).StatusCode);

            // A config the successor could not read: refused, and this server stays up.
            var config = Path.Combine(dir, "Configs", "Config.json");
            File.WriteAllText(config, "{ broken");
            var refused = await http.PostAsync("/api/restart", null);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("Config.json cannot be read", await refused.Content.ReadAsStringAsync());
            await Task.Delay(1000);
            Assert.Single(Instances(dir));

            // Start time of the one server process: changes with a new PID (Windows) or a new image (Unix).
            string Uptime() => Identity(Instances(dir));
            async Task<bool> Listening(HttpClient client, int p, string? previous)
            {
                var until = DateTime.UtcNow.AddSeconds(60);
                var wentDown = false;
                while (DateTime.UtcNow < until)
                {
                    try
                    {
                        (await client.GetAsync("/api/health")).EnsureSuccessStatusCode();
                        // Unix keeps PID and start time, so wait until the old server has stopped answering.
                        var now = Instances(dir);
                        if (previous == null || wentDown || (now.Count == 1 && Identity(now) != previous)) return true;
                    }
                    catch { wentDown = true; }
                    await Task.Delay(100);
                }
                return false;
            }
        }
        finally
        {
            foreach (var p in Instances(dir)) { try { p.Kill(true); p.WaitForExit(10_000); } catch { /* gone */ } }
            server?.Dispose();
            try { Directory.Delete(dir, true); } catch { /* a file still open */ }
        }
    }

    private static string Identity(List<Process> processes)
    {
        try { return string.Join(',', processes.Select(p => p.Id)); }
        catch { return ""; }
    }

    /// <summary>Server processes running from <paramref name="dir"/> (only ever the ones this test started).</summary>
    private static List<Process> Instances(string dir) =>
        [.. Process.GetProcessesByName("MuxSwarm").Where(p =>
        {
            try { return p.MainModule?.FileName.StartsWith(dir, StringComparison.OrdinalIgnoreCase) == true; }
            catch { return false; }
        })];

    private static void CopyProgram(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(from, file);
            var top = relative.Split(Path.DirectorySeparatorChar)[0];
            if (top is "Configs" or "Context" or "Sessions" or "Telemetry") continue;
            var target = Path.Combine(to, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, File.GetUnixFileMode(file));
        }
    }

    private static void WriteConfig(string dir)
    {
        var sandbox = Directory.CreateDirectory(Path.Combine(dir, "sandbox")).FullName;
        Directory.CreateDirectory(Path.Combine(dir, "Configs"));
        File.WriteAllText(Path.Combine(dir, "Configs", "Config.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            setupCompleted = true,
            serveAddress = "127.0.0.1",
            mcpServers = new { },
            llmProviders = new[] { new { name = "test", enabled = true, apiKeyEnvVar = "MUX_RELAUNCH_TEST_KEY", endpoint = "http://127.0.0.1:9/v1" } },
            filesystem = new { sandboxPath = sandbox, allowedPaths = new[] { sandbox } },
            serve = new { auth = new { enabled = true, token = "relaunch-test-token" }, editor = new { autoFetch = false } },
        }));
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
