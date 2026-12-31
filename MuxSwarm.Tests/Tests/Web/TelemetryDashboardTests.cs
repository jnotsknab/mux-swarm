using System.Net;
using System.Text.Json;
using Microsoft.Playwright;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Telemetry;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>The dashboard shows recorded names as text: a tool, model or agent name must never run as script there,
/// because that page holds the serve token.</summary>
[Collection("ConsoleState")]
public sealed class TelemetryDashboardTests(BrowserFixture browser) : IClassFixture<BrowserFixture>, IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mux-telemetry-page-").FullName;
    private readonly AppConfig _prevConfig = App.Config;
    private readonly string? _prevBind = App.ServeBindOverride;

    public void Dispose()
    {
        App.Config = _prevConfig;
        App.ServeBindOverride = _prevBind;
        TelemetrySink.OverrideDirectoryForTests(null);
        TraceStore.OverrideDirectoryForTests(null);
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [BrowserFact]
    public async Task RecordedNames_AreShownAsText_AndCannotReadTheToken()
    {
        TelemetrySink.OverrideDirectoryForTests(_dir);
        TraceStore.OverrideDirectoryForTests(_dir);
        App.Config = new AppConfig();
        App.ServeBindOverride = "127.0.0.1";
        App.Config.Serve.Auth.Enabled = true;
        App.Config.Serve.Auth.Token = "s3cret";
        static string Hostile(string field) =>
            $"HOSTILE-{field}<img src=x onerror=\"window.__pwned=(window.__pwned||'')+'{field} '+sessionStorage.getItem('mux.auth.token')\">";
        var now = DateTime.UtcNow;
        File.WriteAllLines(Path.Combine(_dir, $"metrics-{now:yyyyMM}.jsonl"),
        [
            JsonSerializer.Serialize(new { ts = now, kind = "tool", model = Hostile("model"), agent = Hostile("agent"), tool = Hostile("tool") }),
            JsonSerializer.Serialize(new { ts = now, kind = "turn", model = Hostile("model"), agent = Hostile("agent"), ms = 5 }),
        ]);

        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        await TelemetryServer.StartAsync(port);
        try
        {
            await using var context = await browser.Browser.NewContextAsync();
            context.SetDefaultTimeout(10_000);
            await context.AddInitScriptAsync("sessionStorage.setItem('mux.auth.token', 's3cret')");
            var page = await context.NewPageAsync();
            await page.GotoAsync($"http://127.0.0.1:{port}/");
            foreach (var (table, field) in new[] { ("#modelTable", "model"), ("#agentTable", "agent"), ("#toolTable", "tool") })
                await Assertions.Expect(page.Locator(table)).ToContainTextAsync("HOSTILE-" + field);
            await page.WaitForTimeoutAsync(300);
            Assert.Null(await page.EvaluateAsync<string?>("window.__pwned === undefined ? null : window.__pwned"));
            Assert.Equal(0, await page.Locator("td img").CountAsync());
        }
        finally { await TelemetryServer.StopAsync(); }
    }
}
