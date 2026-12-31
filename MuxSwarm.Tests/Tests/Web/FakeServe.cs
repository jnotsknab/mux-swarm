using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using MuxSwarm.Engine;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>
/// The web app's server side, scripted: the real page files, the real auth gate, and a /ws that behaves like serve
/// (replays earlier lines to a new socket, echoes each accepted line as user_input) but only says what a test tells
/// it to. A "channel" is one session: "" is the main one, any other is a thread id.
/// </summary>
internal sealed class FakeServe : IAsyncDisposable
{
    private sealed class Channel_
    {
        public readonly List<string> Lines = [];
        public readonly List<(WebSocket Ws, SemaphoreSlim Gate)> Sockets = [];
        public readonly Channel<string> Received = Channel.CreateUnbounded<string>();
        public int Connections;
    }

    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, Channel_> _channels = new();

    public string Url { get; private set; } = "";
    /// <summary>JSON bodies for API paths (without query); anything else under /api answers {}.</summary>
    public ConcurrentDictionary<string, string> Api { get; } = new();
    /// <summary>Every /api request: method, path with query, Authorization header, body.</summary>
    public ConcurrentQueue<(string Method, string Path, string Auth, string Body)> Requests { get; } = new();

    private FakeServe(WebApplication app) => _app = app;

    /// <summary>The web app folder: MUX_TEST_WEB_ROOT (to run the suite against a modified copy), else the repo's.</summary>
    public static string WebRoot => Environment.GetEnvironmentVariable("MUX_TEST_WEB_ROOT") is { Length: > 0 } r
        ? r : Path.Combine(RepoRoot(), "Runtime", "mux-web-app");

    public static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    public static async Task<FakeServe> StartAsync(string? token = null)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1));
        var app = b.Build();
        var fake = new FakeServe(app);
        app.UseWebSockets();
        ServeMode.SetAuthForTests(token);
        ServeMode.UseAuthGate(app);
        app.Map("/ws", fake.HandleWs);
        app.Map("/api/{**path}", fake.HandleApi);
        var files = new PhysicalFileProvider(WebRoot);
        app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
        app.MapFallback(async ctx =>
        {
            ctx.Response.ContentType = "text/html";
            await ctx.Response.SendFileAsync(files.GetFileInfo("index.html"));
        });
        fake.Defaults(token is not null);
        await app.StartAsync();
        fake.Url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return fake;
    }

    private void Defaults(bool auth)
    {
        SetServerVersion(PageVersion());
        Api["/api/status"] = """{"mode":"interactive","inSession":false,"agent":"Tester","model":"test-model","tokens":0}""";
        Api["/api/config"] = $$$"""{"serve":{"authRequired":{{{(auth ? "true" : "false")}}}}}""";
        Api["/api/agents"] = "[]";
        Api["/api/models"] = "[]";
        Api["/api/commands"] = """{"items":[],"keybinds":[]}""";
        Api["/api/skills"] = """{"items":[]}""";
        Api["/api/sessions"] = """{"items":[]}""";
        Api["/api/threads"] = """{"max":0,"items":[]}""";
        Api["/api/themes"] = """{"themes":[]}""";
        Api["/api/ext/panels"] = """{"panels":[]}""";
    }

    public void SetServerVersion(string version) =>
        Api["/api/health"] = JsonSerializer.Serialize(new { version, mode = "interactive", agentCount = 1, daemon = "off" });

    /// <summary>The build the page says it was made for; a server reporting another one makes the page reload itself.</summary>
    private static string PageVersion()
    {
        var m = Regex.Match(File.ReadAllText(Path.Combine(WebRoot, "index.html")), @"APP_VERSION\s*=\s*'([^']+)'");
        return m.Success ? m.Groups[1].Value : "0.0.0-test";
    }

    private Channel_ Get(string channel) => _channels.GetOrAdd(channel, _ => new Channel_());

    private async Task HandleApi(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "";
        using var body = new StreamReader(ctx.Request.Body);
        var text = await body.ReadToEndAsync();
        Requests.Enqueue((ctx.Request.Method, path + ctx.Request.QueryString, ctx.Request.Headers.Authorization.ToString(), text));
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(Api.GetValueOrDefault(path, "{}"));
    }

    private async Task HandleWs(HttpContext ctx)
    {
        var ch = Get(ctx.Request.Query["thread"].ToString());
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        var client = (ws, new SemaphoreSlim(1, 1));
        string[] replay;
        // The gate is taken before the socket is listed, so live lines queue behind the replay.
        await client.Item2.WaitAsync();
        lock (ch) { replay = [.. ch.Lines]; ch.Sockets.Add(client); ch.Connections++; }
        try
        {
            foreach (var line in replay) await Write(ws, line);
        }
        finally { client.Item2.Release(); }

        var buf = new byte[8192];
        using var message = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buf, _app.Lifetime.ApplicationStopping);
                if (r.MessageType == WebSocketMessageType.Close) break;
                message.Write(buf, 0, r.Count);
                if (!r.EndOfMessage) continue;
                var msg = Encoding.UTF8.GetString(message.ToArray()).Trim();
                message.SetLength(0);
                if (msg.Length == 0) continue;   // keep-alive
                await ch.Received.Writer.WriteAsync(msg);
                if (msg != "__CANCEL__") await Send(ch, JsonSerializer.Serialize(new { type = "user_input", text = msg }));
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException) { /* page closed or server stopping */ }
        finally { lock (ch) ch.Sockets.Remove(client); }
    }

    private static Task Write(WebSocket ws, string line) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(line + "\n"), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task Send(Channel_ ch, string line)
    {
        (WebSocket Ws, SemaphoreSlim Gate)[] sockets;
        lock (ch) { ch.Lines.Add(line); sockets = [.. ch.Sockets]; }
        foreach (var (ws, gate) in sockets)
        {
            await gate.WaitAsync();
            try { if (ws.State == WebSocketState.Open) await Write(ws, line); }
            catch (WebSocketException) { }
            finally { gate.Release(); }
        }
    }

    /// <summary>The frames of a recorded fixture, one per line.</summary>
    public static string[] Fixture(string name) =>
        File.ReadAllLines(Path.Combine(RepoRoot(), "MuxSwarm.Tests", "Tests", "Web", "Fixtures", name))
            .Where(l => l.Length > 0).ToArray();

    public async Task Play(IEnumerable<string> frames, string channel = "")
    {
        foreach (var f in frames) await Send(Get(channel), f);
    }

    public Task Emit(object frame, string channel = "") => Send(Get(channel), JsonSerializer.Serialize(frame));

    /// <summary>The next line the page sent on a channel.</summary>
    public async Task<string> Received(string channel = "")
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { return await Get(channel).Received.Reader.ReadAsync(cts.Token); }
        catch (OperationCanceledException) { throw new Xunit.Sdk.XunitException("The page sent nothing within 10 s."); }
    }

    public void AssertNothingSent(string channel = "") =>
        Assert.False(Get(channel).Received.Reader.TryRead(out var line), $"The page sent: {line}");

    public int Connections(string channel = "") => Get(channel).Connections;

    /// <summary>Cut every socket of a channel, as a network drop does.</summary>
    public void Drop(string channel = "")
    {
        var ch = Get(channel);
        lock (ch) foreach (var (ws, _) in ch.Sockets) ws.Abort();
    }

    public async ValueTask DisposeAsync()
    {
        ServeMode.SetAuthForTests(null);
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
