using System.Net;
using System.Net.Http.Headers;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Telemetry;

namespace MuxSwarm.Tests.Tests;

// The dashboard serves agent responses and tool calls on its own port, so serve.auth has to cover it too.
[Collection("ConsoleState")]
public sealed class TelemetryServerAuthTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mux-telemetry-auth-" + Guid.NewGuid().ToString("N"));
    private readonly AppConfig _prevConfig = App.Config;
    private readonly string? _prevBind = App.ServeBindOverride;
    private HttpClient _client = null!;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        TelemetrySink.OverrideDirectoryForTests(_dir);
        TraceStore.OverrideDirectoryForTests(_dir);
        App.Config = new AppConfig();
        App.ServeBindOverride = "127.0.0.1";
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        await TelemetryServer.StopAsync();
        App.Config = _prevConfig;
        App.ServeBindOverride = _prevBind;
        TelemetrySink.OverrideDirectoryForTests(null);
        TraceStore.OverrideDirectoryForTests(null);
        try { Directory.Delete(_dir, true); } catch { }
    }

    private async Task StartAsync(bool enabled, string token)
    {
        App.Config.Serve.Auth.Enabled = enabled;
        App.Config.Serve.Auth.Token = token;
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        await TelemetryServer.StartAsync(port);
        _client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    }

    private async Task<HttpStatusCode> Get(string url, string? bearer = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await _client.SendAsync(request);
        return response.StatusCode;
    }

    [Theory]
    [InlineData("/api/telemetry/summary")]
    [InlineData("/api/telemetry/series")]
    [InlineData("/api/telemetry/models")]
    [InlineData("/api/telemetry/tools")]
    [InlineData("/api/telemetry/otel/metrics")]
    [InlineData("/api/telemetry/otel/traces")]
    [InlineData("/api/telemetry/otel/trace?id=abc")]
    [InlineData("/api/telemetry/otel/logs")]
    [InlineData("/API/Telemetry/otel/logs")]
    public async Task Data_routes_need_the_serve_token(string url)
    {
        await StartAsync(enabled: true, "s3cret");
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(url));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(url, "wrong"));
        Assert.NotEqual(HttpStatusCode.Unauthorized, await Get(url, "s3cret"));
        Assert.NotEqual(HttpStatusCode.Unauthorized, await Get(url + (url.Contains('?') ? "&" : "?") + "token=s3cret"));
    }

    [Fact]
    public async Task The_page_loads_without_a_token_and_can_ask_for_one()
    {
        await StartAsync(enabled: true, "s3cret");
        var html = await _client.GetStringAsync("/");
        Assert.Contains("requires an access token", html);
        Assert.Contains("Authorization: 'Bearer ' + token", html);
    }

    [Theory]
    [InlineData(false, "s3cret")]
    [InlineData(true, "")]      // no token resolves: auth is inactive, as for the web UI
    public async Task Without_active_auth_nothing_changes(bool enabled, string token)
    {
        await StartAsync(enabled, token);
        Assert.Equal(HttpStatusCode.OK, await Get("/api/telemetry/summary"));
    }
}
