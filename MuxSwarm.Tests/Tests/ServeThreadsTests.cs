using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using MuxSwarm.Engine;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Serve threads: the main serve forwards <c>?thread=</c> requests (HTTP and /ws) to a child serve on loopback,
/// only after its own auth check, with the child's own token. Uses a fake child serve, never a real Mux process.
/// </summary>
[Collection("ConsoleState")]
public sealed class ServeThreadsTests : IAsyncLifetime
{
    private WebApplication _child = null!;
    private WebApplication _main = null!;
    private int _childPort;
    private string _mainUrl = "";
    private int _childHits;
    private int _mainStatusHits;
    private readonly AppConfig _prevConfig = App.Config;

    public async Task InitializeAsync()
    {
        App.Config = new AppConfig();
        ServeThreads.ClearForTests();

        // Fake child serve: echoes what it received (path, query, bearer) on HTTP and over /ws.
        var cb = WebApplication.CreateSlimBuilder();
        cb.WebHost.UseUrls("http://127.0.0.1:0");
        cb.Logging.ClearProviders();
        _child = cb.Build();
        _child.UseWebSockets();
        _child.Map("/ws", async ctx =>
        {
            Interlocked.Increment(ref _childHits);
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            string hello = $"auth={ctx.Request.Headers.Authorization};query={ctx.Request.QueryString}";
            await ws.SendAsync(Encoding.UTF8.GetBytes(hello), WebSocketMessageType.Text, true, CancellationToken.None);
            var buf = new byte[4096];
            while (ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                if (r.MessageType == WebSocketMessageType.Close) break;
                await ws.SendAsync(Encoding.UTF8.GetBytes("echo:" + Encoding.UTF8.GetString(buf, 0, r.Count)),
                    WebSocketMessageType.Text, true, CancellationToken.None);
            }
        });
        _child.MapMethods("/api/{**rest}", new[] { "GET", "POST" }, async ctx =>
        {
            Interlocked.Increment(ref _childHits);
            string body = await new StreamReader(ctx.Request.Body).ReadToEndAsync();
            ctx.Response.Headers["X-Child"] = "1";
            await ctx.Response.WriteAsJsonAsync(new
            {
                path = ctx.Request.Path.Value,
                query = ctx.Request.QueryString.Value,
                auth = ctx.Request.Headers.Authorization.ToString(),
                body,
            });
        });
        await _child.StartAsync();
        _childPort = new Uri(_child.Urls.First()).Port;

        // Main serve: the real auth gate + threads, and its own /api/status to prove unforwarded requests stay here.
        var mb = WebApplication.CreateSlimBuilder();
        mb.WebHost.UseUrls("http://127.0.0.1:0");
        mb.Logging.ClearProviders();
        _main = mb.Build();
        _main.UseWebSockets();
        ServeMode.UseAuthGate(_main);
        ServeThreads.Map(_main);
        _main.MapGet("/api/status", async ctx =>
        {
            Interlocked.Increment(ref _mainStatusHits);
            await ctx.Response.WriteAsJsonAsync(new { main = true });
        });
        await _main.StartAsync();
        _mainUrl = _main.Urls.First();
    }

    public async Task DisposeAsync()
    {
        ServeMode.SetAuthForTests(null);
        ServeThreads.ClearForTests();
        App.Config = _prevConfig;
        await _main.StopAsync();
        await _main.DisposeAsync();
        await _child.StopAsync();
        await _child.DisposeAsync();
    }

    private static HttpClient Client() => new(new SocketsHttpHandler { UseProxy = false });

    [Fact]
    public async Task ThreadRequest_IsForwardedToTheChild_WithoutThreadOrTokenParams()
    {
        var t = ServeThreads.AddForTests("CodeAgent", _childPort);
        using var http = Client();

        var res = await http.GetAsync($"{_mainUrl}/api/status?thread={t.Id}&x=1");
        var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("1", res.Headers.GetValues("X-Child").Single());
        Assert.Equal("/api/status", json.GetProperty("path").GetString());
        Assert.Equal("?x=1", json.GetProperty("query").GetString());
        Assert.Equal(0, _mainStatusHits);
    }

    [Fact]
    public async Task RequestWithoutThread_StaysOnTheMainServe()
    {
        ServeThreads.AddForTests("CodeAgent", _childPort);
        using var http = Client();

        var json = JsonDocument.Parse(await http.GetStringAsync($"{_mainUrl}/api/status")).RootElement;

        Assert.True(json.GetProperty("main").GetBoolean());
        Assert.Equal(0, _childHits);
    }

    [Fact]
    public async Task PostBody_IsForwarded()
    {
        var t = ServeThreads.AddForTests("CodeAgent", _childPort);
        using var http = Client();

        var res = await http.PostAsync($"{_mainUrl}/api/model?thread={t.Id}",
            new StringContent("""{"model":"m"}""", Encoding.UTF8, "application/json"));
        var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal("""{"model":"m"}""", json.GetProperty("body").GetString());
    }

    [Fact]
    public async Task UnknownThread_Is404_AndNothingIsForwarded()
    {
        using var http = Client();
        var res = await http.GetAsync($"{_mainUrl}/api/status?thread=nope");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Equal(0, _childHits);
    }

    [Fact]
    public async Task WithAuthOn_AThreadRequestWithoutTheMainToken_IsRejectedBeforeForwarding()
    {
        ServeMode.SetAuthForTests("main-secret");
        var t = ServeThreads.AddForTests("CodeAgent", _childPort, token: "child-secret");
        using var http = Client();

        var denied = await http.GetAsync($"{_mainUrl}/api/status?thread={t.Id}");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Equal(0, _childHits);

        using var ws = new ClientWebSocket();
        await Assert.ThrowsAnyAsync<WebSocketException>(() =>
            ws.ConnectAsync(new Uri($"{_mainUrl.Replace("http", "ws")}/ws?thread={t.Id}"), CancellationToken.None));
        Assert.Equal(0, _childHits);
    }

    [Fact]
    public async Task WithAuthOn_TheChildGetsItsOwnToken_NeverTheMainOne()
    {
        ServeMode.SetAuthForTests("main-secret");
        var t = ServeThreads.AddForTests("CodeAgent", _childPort, token: "child-secret");
        using var http = Client();

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{_mainUrl}/api/status?thread={t.Id}&token=main-secret");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "main-secret");
        var json = JsonDocument.Parse(await (await http.SendAsync(req)).Content.ReadAsStringAsync()).RootElement;

        Assert.Equal("Bearer child-secret", json.GetProperty("auth").GetString());
        Assert.Equal("", json.GetProperty("query").GetString());   // ?token= is not passed on
    }

    [Fact]
    public async Task WebSocket_IsPumpedBothWays_WithTheChildToken()
    {
        ServeMode.SetAuthForTests("main-secret");
        var t = ServeThreads.AddForTests("CodeAgent", _childPort, token: "child-secret");
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"{_mainUrl.Replace("http", "ws")}/ws?thread={t.Id}&token=main-secret&replay=0"), CancellationToken.None);

        string hello = await ReceiveText(ws);
        Assert.Equal("auth=Bearer child-secret;query=?replay=0", hello);

        await ws.SendAsync(Encoding.UTF8.GetBytes("hi"), WebSocketMessageType.Text, true, CancellationToken.None);
        Assert.Equal("echo:hi", await ReceiveText(ws));
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
    }

    [Fact]
    public async Task ThreadsEndpoint_ListsThreads_AndHookAndThreadsPathsAreNeverForwarded()
    {
        var t = ServeThreads.AddForTests("CodeAgent", _childPort);
        using var http = Client();

        var json = JsonDocument.Parse(await http.GetStringAsync($"{_mainUrl}/api/threads?thread={t.Id}")).RootElement;
        Assert.Equal(4, json.GetProperty("max").GetInt32());
        Assert.Equal(t.Id, json.GetProperty("items")[0].GetProperty("id").GetString());
        Assert.Equal("CodeAgent", json.GetProperty("items")[0].GetProperty("agent").GetString());

        await http.PostAsync($"{_mainUrl}/api/hook/x?thread={t.Id}", new StringContent("{}"));
        Assert.Equal(0, _childHits);
    }

    [Fact]
    public async Task Start_AtTheCap_Is409_WithoutStartingAProcess()
    {
        App.Config.Serve.Threads.Max = 1;
        ServeThreads.AddForTests("CodeAgent", _childPort);
        ServeThreads.ExecutableOverride = Path.Combine(Path.GetTempPath(), "must-not-run-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var http = Client();
            var res = await http.PostAsync($"{_mainUrl}/api/threads", null);
            Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
            Assert.Contains("serve.threads.max", await res.Content.ReadAsStringAsync());
        }
        finally { ServeThreads.ExecutableOverride = null; }
    }

    [Fact]
    public async Task Stop_UnknownThread_Is404()
    {
        using var http = Client();
        var res = await http.DeleteAsync($"{_mainUrl}/api/threads/nope");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public void ChildCommandLine_IsLoopbackOnly_NoDaemon_AndCarriesNoTokenValue()
    {
        ServeThreads.ExecutableOverride = "mux-test-exe";
        try
        {
            var psi = ServeThreads.BuildStartInfo(41234, "CodeAgent", "/tmp/t.token");
            var args = psi.ArgumentList.ToList();

            Assert.Equal("mux-test-exe", psi.FileName);
            Assert.True(psi.RedirectStandardInput);   // stdin is closed right after start
            Assert.Equal(new[] { "--serve", "41234", "--bind", "127.0.0.1", "--agent-mode" }, args.Take(5));
            Assert.Equal("CodeAgent", args[args.IndexOf("--agent") + 1]);
            Assert.Equal(PlatformContext.ConfigPath, args[args.IndexOf("--cfg") + 1]);
            Assert.DoesNotContain("--daemon", args);
            Assert.DoesNotContain("--watchdog", args);
            Assert.Equal("1", psi.Environment[ServeThreads.ChildEnv]);
            Assert.Equal("/tmp/t.token", psi.Environment[ServeThreads.ChildTokenFileEnv]);
        }
        finally { ServeThreads.ExecutableOverride = null; }
    }

    [Fact]
    public void ChildToken_IsReadOnce_FileDeleted_AndMarkersClearedFromTheEnvironment()
    {
        string file = ServeThreads.WriteTokenFile("t1", "child-secret");
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        try
        {
            Environment.SetEnvironmentVariable(ServeThreads.ChildEnv, "1");
            Environment.SetEnvironmentVariable(ServeThreads.ChildTokenFileEnv, file);
            ServeThreads.CaptureChildEnvironment();

            Assert.True(ServeThreads.IsChild);
            Assert.Null(Environment.GetEnvironmentVariable(ServeThreads.ChildEnv));            // never inherited further
            Assert.Null(Environment.GetEnvironmentVariable(ServeThreads.ChildTokenFileEnv));
            Assert.Equal("child-secret", ServeThreads.TakeChildToken());
            Assert.False(File.Exists(file));
            Assert.Null(ServeThreads.TakeChildToken());                                       // one shot
        }
        finally
        {
            Environment.SetEnvironmentVariable(ServeThreads.ChildEnv, null);
            Environment.SetEnvironmentVariable(ServeThreads.ChildTokenFileEnv, null);
            ServeThreads.CaptureChildEnvironment();   // back to "not a child"
            try { File.Delete(file); } catch { }
        }
        Assert.False(ServeThreads.IsChild);
    }

    [Fact]
    public void ChildToken_UnreadableFile_FailsClosed()
    {
        try
        {
            Environment.SetEnvironmentVariable(ServeThreads.ChildEnv, "1");
            Environment.SetEnvironmentVariable(ServeThreads.ChildTokenFileEnv, Path.Combine(Path.GetTempPath(), "missing-" + Guid.NewGuid().ToString("N")));
            ServeThreads.CaptureChildEnvironment();
            string? token = ServeThreads.TakeChildToken();
            Assert.False(string.IsNullOrEmpty(token));   // auth stays on with a token nobody holds
        }
        finally
        {
            Environment.SetEnvironmentVariable(ServeThreads.ChildEnv, null);
            Environment.SetEnvironmentVariable(ServeThreads.ChildTokenFileEnv, null);
            ServeThreads.CaptureChildEnvironment();
        }
    }

    [Theory]
    [InlineData(500L, 4000L, false)]   // plenty free
    [InlineData(500L, 900L, true)]     // less than two threads' worth free
    [InlineData(0L, 100L, false)]      // not measured yet
    public void RamWarning_OnlyWhenAnotherThreadMayNotFit(long perMb, long freeMb, bool warns)
    {
        const long Mb = 1024 * 1024;
        var w = ServeThreads.RamWarning(perMb * Mb, freeMb * Mb);
        Assert.Equal(warns, w is not null);
        if (warns) Assert.Contains($"{perMb} MB", w);
    }

    private static async Task<string> ReceiveText(ClientWebSocket ws)
    {
        using var cts = new CancellationTokenSource(5000);
        var buf = new byte[4096];
        var r = await ws.ReceiveAsync(buf, cts.Token);
        return Encoding.UTF8.GetString(buf, 0, r.Count);
    }
}
