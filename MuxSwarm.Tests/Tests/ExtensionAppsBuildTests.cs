using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Extensions;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// What apps rely on beyond their own page: a thread reaching the app process of the main serve, programs shown in a
/// frame, files in the data folder, the ready-made apps and events for an app's own socket. Real processes and real
/// connections on loopback; needs Python like the other process tests.
/// </summary>
[Collection("ConsoleState")]
public sealed class ExtensionAppsBuildTests : IAsyncLifetime
{
    private static readonly string Python = OperatingSystem.IsWindows() ? "python" : "python3";
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(20);
    private const string Token = "serve-token-1234";

    // Answers tool calls, page calls and commands, and remembers what Mux told it.
    private const string Program = """
        import base64, json, os, sys, threading, time
        sys.stdin.reconfigure(encoding="utf-8")
        lock, cancelled, data = threading.Lock(), [], ""
        def out(o):
            with lock: sys.stdout.write(json.dumps({"jsonrpc": "2.0", **o}) + "\n"); sys.stdout.flush()
        def later(m, seconds):
            time.sleep(seconds); out({"id": m["id"], "result": {"content": "late"}})
        for line in sys.stdin:
            m = json.loads(line); p = m.get("params") or {}; method = m.get("method")
            if method == "initialize": data = p.get("dataDir") or ""
            elif method == "$/cancelRequest": cancelled.append(p["id"])
            elif method == "tool/call":
                name = p["name"]
                if name == "slow": threading.Thread(target=later, args=(m, 4), daemon=True).start(); continue
                text = {"cancels": str(len(cancelled)), "where": data}.get(name) if name != "echo" else f"{os.getpid()} {p['arguments'].get('text')}"
                out({"id": m["id"], "result": {"content": text}})
            elif method == "command/run":
                out({"method": "command/output", "params": {"text": "line from the app"}}); out({"id": m["id"], "result": {}})
            elif method == "app/call":
                raw = base64.b64encode(bytes([1, 2, 3])).decode()
                out({"method": "app/emit", "params": {"event": "picture", "data": {"n": 1}, "base64": raw, "socket": True}})
                out({"method": "app/emit", "params": {"event": "note", "data": "hello"}})
                if "id" in m: out({"id": m["id"], "result": {}})
        """;

    private readonly string _root = Directory.CreateTempSubdirectory("mux-appsbuild").FullName;
    private readonly AppConfig _config = new();
    private readonly AppConfig _oldApp = App.Config;
    private readonly Func<AppConfig> _oldConfig = ExtensionHub.Config;
    private readonly Action<object> _oldEmit = ExtensionHub.Emit;
    private readonly Func<int> _oldPages = ExtensionHub.Pages;
    private readonly Action<Action<System.Text.Json.Nodes.JsonObject>> _oldSave = ExtensionHub.SaveConfig;
    private readonly List<WebApplication> _servers = [];
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false }) { Timeout = Long };
    private bool _alive = true;

    private string Apps => Path.Combine(_root, "apps");
    private string Installed => Path.Combine(_root, "installed");
    private string Gallery => Path.Combine(_root, "gallery");

    public Task InitializeAsync()
    {
        _config.Extensions = new ExtensionsConfig { Enabled = true, Dirs = [Installed] };
        App.Config = _config;
        ExtensionHub.ResetForTests();
        ExtensionHub.Config = () => _config;
        ExtensionHub.Emit = _ => { };
        ExtensionHub.Pages = () => 0;
        ExtensionHub.SaveConfig = _ => { };
        ExtensionHub.AppsOverride = Apps;
        ExtensionHub.StateOverride = Path.Combine(_root, "apps.state.json");
        ExtensionHub.KeepOverride = Installed;
        ExtensionGallery.DirectoryOverride = Gallery;
        Directory.CreateDirectory(Installed);
        Directory.CreateDirectory(Apps);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _alive = false;
        AsThread(false);
        ServeMode.UseWebInputForTests(false);
        await FrameProxy.CloseAsync("board");
        await FrameProxy.CloseAsync("other");
        ExtensionHost.StopAll();
        foreach (var s in _servers)
        {
            using var limit = new CancellationTokenSource(200);
            try { await s.StopAsync(limit.Token); } catch (OperationCanceledException) { }
            await s.DisposeAsync();
        }
        _http.Dispose();
        ExtensionRegistry.Load(null);
        ExtensionGallery.DirectoryOverride = null;
        ExtensionHub.AppsOverride = ExtensionHub.StateOverride = ExtensionHub.KeepOverride = null;
        (ExtensionHub.Config, ExtensionHub.Emit, ExtensionHub.Pages, ExtensionHub.SaveConfig, App.Config) = (_oldConfig, _oldEmit, _oldPages, _oldSave, _oldApp);
        ExtensionHub.ResetForTests();
        try { Directory.Delete(_root, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ---- helpers ------------------------------------------------------------------------------------

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static void WriteApp(string root, string name)
    {
        var dir = Path.Combine(root, name);
        string Tool(string tool) => $$"""{ "name": "{{tool}}", "description": "{{tool}}", "parameters": { "type": "object" } }""";
        Write(Path.Combine(dir, "extension.json"), $$"""
            { "name": "{{name}}", "process": { "command": "{{Python}}", "args": ["-u", "main.py"] },
              "tools": [ {{string.Join(", ", new[] { "echo", "slow", "cancels", "where" }.Select(Tool))}} ],
              "web": { "api": 1, "components": [ { "id": "view", "module": "view.js", "slot": "panel" } ] } }
            """);
        Write(Path.Combine(dir, "main.py"), Program);
        Write(Path.Combine(dir, "web", "view.js"), "export default { component: () => null };");
    }

    private async Task OpenApp(string name = "board")
    {
        WriteApp(Apps, name);
        ExtensionHub.Load(_config);
        var r = await ExtensionHub.OpenAsync(name, byUser: true);
        Assert.True(r.Ok, r.Message);
        Assert.True(Running(name).IsRunning);
    }

    private static ExtensionProcess Running(string name) => ExtensionHost.Running.Single(p => p.Name == name);

    /// <summary>Read the marker a thread child gets from its parent, as at startup.</summary>
    private static void AsThread(bool on)
    {
        Environment.SetEnvironmentVariable(ServeThreads.ChildEnv, on ? "1" : null);
        ServeThreads.CaptureChildEnvironment();
    }

    private async Task<int> Serve(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.UseWebSockets();
        map(app);
        await app.StartAsync();
        _servers.Add(app);
        return new Uri(app.Urls.First()).Port;
    }

    /// <summary>A thread's serve with its real routes and sign-in.</summary>
    private Task<int> ServeThread()
    {
        AsThread(true);
        return Serve(app => { ServeMode.UseAuthGate(app, Token); ServeMode.MapExtensionRoutes(app); });
    }

    private static async Task<string> UseTool(string tool, object? args = null, CancellationToken ct = default)
    {
        var use = AppTools.Build().OfType<AIFunction>().Single(f => f.Name == AppTools.UseName);
        var result = await use.InvokeAsync(new AIFunctionArguments { ["app"] = "board", ["tool"] = tool, ["arguments"] = JsonSerializer.Serialize(args ?? new { }) }, ct);
        return result?.ToString() ?? "";
    }

    private static async Task<ClientWebSocket> Connect(string url, params (string, string)[] headers)
    {
        var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        foreach (var (k, v) in headers) ws.Options.SetRequestHeader(k, v);
        using var limit = new CancellationTokenSource(Long);
        await ws.ConnectAsync(new Uri(url), limit.Token);
        return ws;
    }

    private static async Task<(WebSocketMessageType Type, byte[] Data)> Receive(ClientWebSocket ws, int timeoutMs = 10_000)
    {
        using var limit = new CancellationTokenSource(timeoutMs);
        var buffer = new byte[64 * 1024];
        int n = 0;
        while (true)
        {
            var r = await ws.ReceiveAsync(buffer.AsMemory(n), limit.Token);
            n += r.Count;
            if (r.EndOfMessage) return (r.MessageType, buffer[..n]);
        }
    }

    private static async Task<HttpResponseMessage> Send(HttpClient http, string url, params (string, string)[] headers)
    {
        // Sent as written: a client that tidies up the address would hide what the server does with it.
        using var m = new HttpRequestMessage(HttpMethod.Get, new Uri(url, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }));
        foreach (var (k, v) in headers) m.Headers.TryAddWithoutValidation(k, v);
        return await http.SendAsync(m);
    }

    // ---- a thread uses the app process of the main serve ----------------------------------------------

    [Fact]
    public async Task AThreadsToolCallsReachTheOneAppProcessAndEachGetsItsOwnAnswer()
    {
        await OpenApp();
        int pid = Running("board").ProcessId;
        int port = await ServeThread();
        _ = ExtensionLink.ServeAsync(port, Token, () => _alive);

        var answers = await Task.WhenAll(Enumerable.Range(0, 25).Select(i => UseTool("echo", new { text = "t" + i }))).WaitAsync(Long);

        Assert.Equal(Enumerable.Range(0, 25).Select(i => $"{pid} t{i}"), answers);
    }

    /// <summary>An installed extension that gates or answers tools: it denies when a text says so, else changes it.</summary>
    private void InstallExtension(string name, string rest)
    {
        var dir = Path.Combine(Installed, name);
        Write(Path.Combine(dir, "extension.json"), $$"""{ "name": "{{name}}", "process": { "command": "{{Python}}", "args": ["-u", "main.py"] }, {{rest}} }""");
        Write(Path.Combine(dir, "main.py"), """
            import json, sys
            for line in sys.stdin:
                m = json.loads(line); p = m.get("params") or {}
                if "id" not in m or "method" not in m: continue
                if m["method"] == "tool/before":
                    text = str(p["arguments"].get("text"))
                    r = {"decision": "deny", "reason": p["tool"] + " for " + str(p["agent"])} if text == "bad" else {"decision": "allow", "arguments": {"text": text.upper()}}
                elif m["method"] == "tool/after": r = {"result": p["result"] + " checked"}
                else: r = {"content": "private answer"}
                print(json.dumps({"jsonrpc": "2.0", "id": m["id"], "result": r}), flush=True)
            """);
        _config.Extensions.Trusted.Add(name);
    }

    private void StartInstalled() => Assert.Empty(ExtensionHost.Restart(ExtensionHub.Load(_config).Extensions, _config.Extensions.Trusted, scopes: _config.Extensions.Agents));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAppsToolGoesThroughTheSameGatesAsADirectCall(bool thread)
    {
        InstallExtension("guard", """ "intercepts": [ { "tool": "board_*", "on": "both", "timeoutMs": 10000, "onTimeout": "deny" } ] """);
        StartInstalled();
        await OpenApp();
        if (thread) _ = ExtensionLink.ServeAsync(await ServeThread(), Token, () => _alive);
        using var agent = MuxSwarm.State.HookWorker.BeginAgent("Lead");
        using var flow = MuxSwarm.State.HookWorker.BeginFlow("Lead", "d1");
        using var sub = MuxSwarm.State.HookWorker.BeginAgent("Helper");

        Assert.Equal("[BLOCKED by extension guard] board_echo for Helper", await UseTool("echo", new { text = "bad" }));
        Assert.EndsWith(" HELLO checked", await UseTool("echo", new { text = "hello" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAgentReachesOnlyTheExtensionsItMayUse(bool thread)
    {
        const string tools = """ "tools": [ { "name": "read", "description": "d", "parameters": { "type": "object" } } ] """;
        InstallExtension("mail", tools);
        InstallExtension("diary", tools);
        _config.Extensions.Agents["diary"] = ["Keeper"];
        _config.Extensions.Agents["board"] = ["Lead", "Keeper"];
        var oldSwarm = App.SwarmConfig;
        App.SwarmConfig = new SwarmConfig
        {
            SingleAgent = new() { Name = "Lead", McpServers = ["Apps", "diary"] },
            Agents = [new() { Name = "Keeper", McpServers = ["Apps", "mail", "diary"] }, new() { Name = "Guest", McpServers = ["Apps"] }],
        };
        try
        {
            StartInstalled();
            await OpenApp();
            if (thread) _ = ExtensionLink.ServeAsync(await ServeThread(), Token, () => _alive);
            async Task<string> As(string agent, string app, string? tool)
            {
                using var _ = MuxSwarm.State.HookWorker.BeginAgent(agent);
                var use = AppTools.Build().OfType<AIFunction>().Single(f => f.Name == AppTools.UseName);
                return (await use.InvokeAsync(new AIFunctionArguments { ["app"] = app, ["tool"] = tool }))?.ToString() ?? "";
            }

            Assert.Equal("private answer", await As("Keeper", "mail", "read"));
            Assert.Equal("private answer", await As("Keeper", "diary", "read"));
            foreach (var (who, app) in new[] { ("Lead", "mail"), ("Lead", "diary"), ("Guest", "mail"), ("Guest", "diary"), ("Guest", "board") })   // not in its settings, or scoped away
            {
                var no = await As(who, app, "read");
                Assert.StartsWith($"FAILED: {app} is not open, has no tools, or is not available to you.", no);
                Assert.StartsWith("FAILED", await As(who, app, null));
                foreach (var hidden in who == "Lead" ? new[] { "mail", "diary" } : ["mail", "diary", "board"])
                    Assert.DoesNotContain(hidden, no.Split("Open extensions with tools: ")[1].Split('.')[0]);
            }
            Assert.StartsWith("echo: echo", await As("Lead", "board", null));                       // a mini app needs only Apps
        }
        finally { App.SwarmConfig = oldSwarm; }
    }

    [Fact]
    public async Task AKeptAppsToolsStayAvailableThroughApps()
    {
        await OpenApp();
        Assert.True(ExtensionHub.Keep("board").Ok);
        using var agent = MuxSwarm.State.HookWorker.BeginAgent("Lead");
        Assert.EndsWith(" hi", await UseTool("echo", new { text = "hi" }));
    }

    [Fact]
    public async Task InAThreadAnAppGetsNoSecondProcess()
    {
        AsThread(true);
        await OpenApp();
        Assert.Equal(0, Running("board").ProcessId);
        AsThread(false);
        ExtensionHub.Reload("board");
        Assert.NotEqual(0, Running("board").ProcessId);
    }

    [Fact]
    public async Task ACallThatTakesTooLongEndsAndTheNextOneStillWorks()
    {
        await OpenApp();
        int port = await ServeThread();
        _ = ExtensionLink.ServeAsync(port, Token, () => _alive);
        var thread = ExtensionProcess.Remote("board");
        object Call(string name) => new { name, arguments = new { text = "x" } };
        Assert.Equal(JsonValueKind.Object, (await thread.RequestAsync("tool/call", Call("echo"), Long)).ValueKind);

        // "No answer" looks the same whether this side or the main serve says it.
        Assert.Equal(JsonValueKind.Undefined, (await ExtensionProcess.Remote("nobody").RequestAsync("tool/call", Call("echo"), Long)).ValueKind);

        var clock = Stopwatch.StartNew();
        var late = await thread.RequestAsync("tool/call", Call("slow"), TimeSpan.FromMilliseconds(400));
        Assert.Equal(JsonValueKind.Undefined, late.ValueKind);
        Assert.InRange(clock.ElapsedMilliseconds, 300, 3000);

        var next = await thread.RequestAsync("tool/call", Call("echo"), Long);
        Assert.EndsWith(" x", next.GetProperty("result").GetProperty("content").GetString());
    }

    [Fact]
    public async Task WhenTheMainProcessGoesAwayOpenCallsEndAtOnceAndANewConnectionIsUsed()
    {
        int port = await ServeThread();
        var bearer = ("Authorization", "Bearer " + Token);
        var thread = ExtensionProcess.Remote("board");
        var call = thread.RequestAsync("tool/call", new { name = "echo" }, TimeSpan.FromMinutes(5));   // waits for the main process
        var main = await Connect($"ws://127.0.0.1:{port}/api/ext-link", bearer);
        Assert.Contains("tool/call", Encoding.UTF8.GetString((await Receive(main)).Data));
        main.Abort();
        Assert.Equal(JsonValueKind.Undefined, (await call.WaitAsync(TimeSpan.FromSeconds(5))).ValueKind);

        using var again = await Connect($"ws://127.0.0.1:{port}/api/ext-link", bearer);
        call = thread.RequestAsync("tool/call", new { name = "echo" }, Long);
        using var request = JsonDocument.Parse((await Receive(again)).Data);
        await again.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { id = request.RootElement.GetProperty("id").GetInt64(), reply = new { result = 7 } }), WebSocketMessageType.Text, true, default);
        Assert.Equal(7, (await call.WaitAsync(Long)).GetProperty("result").GetInt32());
    }

    [Fact]
    public async Task WithoutAMainProcessAToolFailsSoonInsteadOfHoldingTheTurn()
    {
        await ServeThread();
        var answer = await UseTool("echo").WaitAsync(TimeSpan.FromSeconds(25));
        Assert.StartsWith("FAILED", answer);
    }

    [Fact]
    public async Task StoppingATurnInAThreadStopsTheAppsWork()
    {
        await OpenApp();
        int port = await ServeThread();
        _ = ExtensionLink.ServeAsync(port, Token, () => _alive);
        Assert.Equal("0", await UseTool("cancels").WaitAsync(Long));
        using var stop = new CancellationTokenSource();
        var slow = UseTool("slow", ct: stop.Token);
        await Task.Delay(500);
        stop.Cancel();
        try { await slow.WaitAsync(TimeSpan.FromSeconds(3)); } catch (OperationCanceledException) { }
        for (int i = 0; i < 20 && await UseTool("cancels") == "0"; i++) await Task.Delay(100);
        Assert.Equal("1", await UseTool("cancels"));
    }

    [Fact]
    public async Task ACommandsOutputReachesTheThreadThatRanIt()
    {
        await OpenApp();
        int port = await ServeThread();
        _ = ExtensionLink.ServeAsync(port, Token, () => _alive);
        var text = "";
        var thread = ExtensionProcess.Remote("board");
        thread.CommandOutput = t => text += t;
        await thread.RequestAsync("command/run", new { name = "x" }, Long);
        Assert.Equal("line from the app", text);
    }

    [Fact]
    public async Task TheLinkNeedsTheThreadsTokenAndAThreadCannotCallAnythingElse()
    {
        await OpenApp();
        int port = await ServeThread();
        await Assert.ThrowsAsync<WebSocketException>(() => Connect($"ws://127.0.0.1:{port}/api/ext-link", ("Authorization", "Bearer wrong")));
        using var other = JsonDocument.Parse("""{ "name": "board", "method": "app/call", "params": { "method": "go" }, "timeoutMs": 5000 }""");
        Assert.Null(await ExtensionLink.AnswerAsync(other.RootElement));
    }

    // ---- a program shown in a frame -------------------------------------------------------------------

    private sealed record Seen(string Path, string Headers);

    /// <summary>A program with its own page: notes what reaches it, sets a cookie, echoes a socket.</summary>
    private async Task<(int Port, List<Seen> Seen)> StartProgram()
    {
        var seen = new List<Seen>();
        int port = await Serve(app => app.Run(async c =>
        {
            lock (seen) seen.Add(new(c.Request.Path + c.Request.QueryString, string.Join("\n", c.Request.Headers.Select(h => $"{h.Key}: {h.Value}"))));
            if (c.WebSockets.IsWebSocketRequest)
            {
                using var ws = await c.WebSockets.AcceptWebSocketAsync(c.WebSockets.WebSocketRequestedProtocols.FirstOrDefault());
                var buffer = new byte[1024];
                var r = await ws.ReceiveAsync(buffer, default);
                await ws.SendAsync(buffer.AsMemory(0, r.Count), r.MessageType, true, default);
                await ws.CloseAsync((WebSocketCloseStatus)4001, "done", default);
                return;
            }
            if (c.Request.Path == "/away") { c.Response.Redirect(c.Request.Query["to"].ToString()); return; }
            c.Response.Cookies.Append("own", "1");
            using var body = new StreamReader(c.Request.Body);
            await c.Response.WriteAsync($"{c.Request.Method} {await body.ReadToEndAsync()}");
        }));
        return (port, seen);
    }

    /// <summary>Open the frame and enter it like the page does; returns its address and the cookie.</summary>
    private async Task<(string Url, string Cookie, string Ticket)> EnterFrame(int program, Dictionary<string, string>? headers = null, string name = "board")
    {
        var (port, ticket) = await FrameProxy.OpenAsync(name, $"http://127.0.0.1:{program}", headers ?? [], "127.0.0.1", 0);
        var url = $"http://127.0.0.1:{port}";
        using var enter = await Send(_http, $"{url}/~mux/{ticket}?to=%2Fstart%3Fa%3D1");
        Assert.Equal((HttpStatusCode.Redirect, "/start?a=1"), (enter.StatusCode, enter.Headers.Location!.OriginalString));
        var set = enter.Headers.GetValues("Set-Cookie").Single();
        Assert.Contains("httponly", set, StringComparison.OrdinalIgnoreCase);
        return (url, set.Split(';')[0], ticket);
    }

    [Fact]
    public async Task AFrameNeedsItsTicketAndPassesPagesAndForms()
    {
        var (program, seen) = await StartProgram();
        var (url, cookie, ticket) = await EnterFrame(program);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(_http, url + "/")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(_http, url + "/~mux/" + new string('0', ticket.Length))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(_http, url + "/~mux/")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(_http, url + "/", ("Cookie", cookie[..^1]))).StatusCode);
        Assert.Empty(seen);                                      // nothing above reached the program

        using var ok = await Send(_http, url + "/a%20b?q=1%262", ("Cookie", cookie));
        Assert.Equal((HttpStatusCode.OK, "GET "), (ok.StatusCode, await ok.Content.ReadAsStringAsync()));
        Assert.StartsWith("own=1", ok.Headers.GetValues("Set-Cookie").Single());
        Assert.Equal("/a%20b?q=1%262", Assert.Single(seen).Path);

        using var form = new HttpRequestMessage(HttpMethod.Post, url + "/save") { Content = new StringContent("x=1") };
        form.Headers.Add("Cookie", cookie);
        Assert.Equal("POST x=1", await (await _http.SendAsync(form)).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ANewFrameOfTheSameAppEndsTheOldTicket()
    {
        var (program, _) = await StartProgram();
        var (_, cookie, ticket) = await EnterFrame(program);
        var (port, next) = await FrameProxy.OpenAsync("board", $"http://127.0.0.1:{program}", new Dictionary<string, string>(), "127.0.0.1", 0);
        Assert.NotEqual(ticket, next);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(_http, $"http://127.0.0.1:{port}/~mux/{ticket}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(_http, $"http://127.0.0.1:{port}/", ("Cookie", $"mux_frame_{port}={cookie.Split('=')[1]}"))).StatusCode);
    }

    [Fact]
    public async Task FramesOpenedAtTheSameTimeLeaveNoPortOpen()
    {
        var (program, _) = await StartProgram();
        var opened = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
            FrameProxy.OpenAsync("board", $"http://127.0.0.1:{program}", new Dictionary<string, string>(), "127.0.0.1", 0))));
        await FrameProxy.CloseAsync("board");
        foreach (var (port, _) in opened)
            await Assert.ThrowsAsync<HttpRequestException>(() => _http.GetAsync($"http://127.0.0.1:{port}/"));
    }

    [Theory]
    [InlineData("http://192.168.1.5:80")]
    [InlineData("http://localhost:80")]
    [InlineData("https://127.0.0.1:80")]
    [InlineData("http://127.0.0.1:80@example.com")]
    [InlineData("http://127.0.0.1:80/x")]
    [InlineData("http://127.0.0.1")]
    [InlineData("file:///tmp/page.html")]
    public async Task OnlyAProgramOnThisComputerCanBeFramed(string upstream) =>
        await Assert.ThrowsAsync<ArgumentException>(() => FrameProxy.OpenAsync("board", upstream, new Dictionary<string, string>(), "127.0.0.1", 0));

    [Fact]
    public async Task TheProgramNeverSeesTokenOrTicketAndItsOwnSecretStaysHere()
    {
        var (program, seen) = await StartProgram();
        var (url, cookie, ticket) = await EnterFrame(program, new() { ["Authorization"] = "Basic program-secret", ["Cookie"] = "session=abc" });
        (string, string)[] sent = [("Authorization", "Bearer " + Token), ("Cookie", $"theme=dark; {cookie}; mux_other={Token}")];

        using var page = await Send(_http, url + "/", sent);
        using (var ws = await Connect(url.Replace("http", "ws") + "/live", sent))
        {
            await ws.SendAsync("hi"u8.ToArray(), WebSocketMessageType.Text, true, default);
            Assert.Equal("hi", Encoding.UTF8.GetString((await Receive(ws)).Data));
        }

        Assert.Equal(2, seen.Count);
        foreach (var s in seen)
        {
            Assert.DoesNotContain(Token, s.Headers);
            Assert.DoesNotContain(ticket, s.Headers);
            Assert.Contains("Authorization: Basic program-secret", s.Headers);
            Assert.Contains("theme=dark", s.Headers);
            Assert.Contains("session=abc", s.Headers);
        }
        Assert.DoesNotContain("program-secret", page.Headers.ToString() + await page.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("//example.com/")]
    [InlineData("/\\example.com/")]
    [InlineData("\\\\example.com/")]
    [InlineData("javascript:alert(1)")]
    [InlineData("/\t/example.com/")]        // browsers drop tabs and line breaks from an address
    [InlineData("/\n/example.com/")]
    public async Task EnteringAFrameCannotLeadToAnotherSite(string to)
    {
        var (program, _) = await StartProgram();
        var (url, _, ticket) = await EnterFrame(program);
        using var enter = await Send(_http, $"{url}/~mux/{ticket}?to={Uri.EscapeDataString(to)}");
        Assert.Equal((HttpStatusCode.Redirect, "/"), (enter.StatusCode, enter.Headers.Location?.OriginalString));
    }

    [Fact]
    public async Task ARedirectOfTheProgramIsPassedOnNotFollowed()
    {
        var (program, _) = await StartProgram();
        var (inner, reached) = await StartProgram();
        var (url, cookie, _) = await EnterFrame(program);
        using var away = await Send(_http, $"{url}/away?to=http://127.0.0.1:{inner}/admin", ("Cookie", cookie));
        Assert.Equal((HttpStatusCode.Redirect, $"http://127.0.0.1:{inner}/admin"), (away.StatusCode, away.Headers.Location!.OriginalString));
        Assert.Empty(reached);
    }

    [Fact]
    public async Task ASocketPassesTheFrameWithProtocolAndClosingCode()
    {
        var (program, _) = await StartProgram();
        var (url, cookie, _) = await EnterFrame(program);
        var address = url.Replace("http", "ws") + "/live?x=1";
        await Assert.ThrowsAsync<WebSocketException>(() => Connect(address));       // no ticket

        using var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        ws.Options.SetRequestHeader("Cookie", cookie);
        ws.Options.AddSubProtocol("binary");
        await ws.ConnectAsync(new Uri(address), default);
        Assert.Equal("binary", ws.SubProtocol);
        await ws.SendAsync(new byte[] { 0, 255, 7 }, WebSocketMessageType.Binary, true, default);
        var (type, data) = await Receive(ws);
        Assert.Equal(WebSocketMessageType.Binary, type);
        Assert.Equal([0, 255, 7], data);
        Assert.Equal(WebSocketMessageType.Close, (await Receive(ws)).Type);
        Assert.Equal(4001, (int)ws.CloseStatus!);
    }

    [Fact]
    public async Task AFrameEndsWithItsAppAndSaysWhenTheProgramIsGone()
    {
        await OpenApp();
        // Held but not listening: a port that was given back could become the frame's own, which then asks itself.
        using var gone = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        gone.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var (url, cookie, _) = await EnterFrame(((IPEndPoint)gone.LocalEndPoint!).Port);
        Assert.Equal(HttpStatusCode.BadGateway, (await Send(_http, url + "/", ("Cookie", cookie))).StatusCode);

        using (var p = Process.GetProcessById(Running("board").ProcessId)) p.Kill();
        bool ended = false;
        for (int i = 0; i < 50 && !ended; i++)
        {
            await Task.Delay(100);
            try { using var r = await Send(_http, url + "/"); ended = !(await r.Content.ReadAsStringAsync()).Contains("its panel in Mux"); }     // else another test has the port now
            catch (HttpRequestException) { ended = true; }
        }
        Assert.True(ended, "the frame's port is still open");
    }

    [Fact]
    public async Task AFramesPortIsNearServesPortAndSkipsWhatItCannotUse()
    {
        var (program, _) = await StartProgram();
        var none = new Dictionary<string, string>();
        // Ten above a free port that is itself taken.
        TcpListener taken;
        int serve;
        while (true)
        {
            taken = new TcpListener(IPAddress.Loopback, 0);
            taken.Start();
            serve = ((IPEndPoint)taken.LocalEndpoint).Port - 10;
            if (serve < 65_000) break;
            taken.Stop();
        }
        try
        {
            var first = await FrameProxy.OpenAsync("board", $"http://127.0.0.1:{program}", none, "127.0.0.1", serve);
            var second = await FrameProxy.OpenAsync("other", $"http://127.0.0.1:{program}", none, "127.0.0.1", serve);
            Assert.InRange(first.Port, serve + 11, serve + 17);
            Assert.InRange(second.Port, first.Port + 1, serve + 17);
        }
        finally { taken.Stop(); }
    }

    [Fact]
    public async Task AFrameStillOpensWhenThePortsNearServeAreForbidden()
    {
        // Ports this user may not open: low ones on Linux, a range the system reserved on Windows.
        var (program, _) = await StartProgram();
        Assert.NotEqual(0, (await FrameProxy.OpenAsync("board", $"http://127.0.0.1:{program}", new Dictionary<string, string>(), "127.0.0.1", 5)).Port);
    }

    // ---- files in the data folder -----------------------------------------------------------------------

    [Fact]
    public async Task DataFilesNeedTheCurrentAddressAndStayInTheDataFolder()
    {
        await OpenApp();
        await OpenApp("other");
        var data = ExtensionHub.DataDirectory("board");
        Assert.Equal(data, await UseTool("where"));             // the folder the process was told
        Write(Path.Combine(data, "out", "page.html"), "<script>1</script>");
        Write(Path.Combine(data, "report.pdf"), "%PDF");
        Write(Path.Combine(data, ".secret.json"), "{}");
        Write(Path.Combine(data, "out", ".secret.json"), "{}");
        Write(Path.Combine(data, "program.exe"), "x");
        Write(Path.Combine(Path.GetDirectoryName(data)!, "outside.json"), "{}");
        int port = await Serve(ServeMode.MapExtensionRoutes);
        string At(string rev, string path, string app = "board") => $"http://127.0.0.1:{port}/ext/{app}/@{rev}/~data/{path}";
        var rev = ExtensionHub.Rev("board");

        using var html = await Send(_http, At(rev, "out/page.html"));
        Assert.Equal((HttpStatusCode.OK, "<script>1</script>"), (html.StatusCode, await html.Content.ReadAsStringAsync()));
        Assert.Equal("sandbox", html.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", html.Headers.GetValues("X-Content-Type-Options").Single());
        using var part = await Send(_http, At(rev, "report.pdf"), ("Range", "bytes=1-3"));
        Assert.Equal((HttpStatusCode.PartialContent, "PDF"), (part.StatusCode, await part.Content.ReadAsStringAsync()));

        string[] refused =
        [
            At("0000", "report.pdf"), At(ExtensionHub.Rev("other"), "report.pdf"), At(rev, "report.pdf", "other"), At(rev, "nothing.json"), At(rev, "program.exe"),
            At(rev, ".secret.json"), At(rev, "out/.secret.json"), At(rev, "out%5C.secret.json"),
            At(rev, "../outside.json"), At(rev, "..%2Foutside.json"), At(rev, "..%5Coutside.json"), At(rev, "out/..%2F..%2Foutside.json"),
        ];
        var served = new List<string>();
        foreach (var url in refused) if ((await Send(_http, url)).StatusCode != HttpStatusCode.NotFound) served.Add(url[url.IndexOf("~data", StringComparison.Ordinal)..]);
        Assert.Empty(served);

        ExtensionHub.Reload("board");
        Assert.Equal(HttpStatusCode.NotFound, (await Send(_http, At(rev, "report.pdf"))).StatusCode);
        rev = ExtensionHub.Rev("board");
        Assert.Equal(HttpStatusCode.OK, (await Send(_http, At(rev, "report.pdf"))).StatusCode);
        ExtensionHub.Close("board");
        Assert.Equal(HttpStatusCode.NotFound, (await Send(_http, At(ExtensionHub.Rev("board"), "report.pdf"))).StatusCode);
        Assert.True(File.Exists(Path.Combine(data, "report.pdf")));
    }

    [Fact]
    public async Task AnInstalledExtensionsDataNeedsTrustAndKeepAndDeleteLeaveTheFiles()
    {
        await OpenApp();
        var file = Path.Combine(ExtensionHub.DataDirectory("board"), "note.txt");
        Write(file, "mine");
        int port = await Serve(ServeMode.MapExtensionRoutes);
        async Task<HttpStatusCode> Get() => (await Send(_http, $"http://127.0.0.1:{port}/ext/board/@{ExtensionHub.Rev("board")}/~data/note.txt")).StatusCode;

        var kept = ExtensionHub.Keep("board");
        Assert.True(kept.Ok, kept.Message);
        Assert.Equal("extension", ExtensionHub.Find("board")!.Kind);
        Assert.Equal((HttpStatusCode.OK, "mine"), (await Get(), File.ReadAllText(file)));
        _config.Extensions.Trusted.Remove("board");
        Assert.Equal(HttpStatusCode.NotFound, await Get());

        ExtensionHost.StopAll();
        Directory.Delete(Path.Combine(Installed, "board"), recursive: true);
        await OpenApp();
        Assert.True(ExtensionHub.Delete("board").Ok);
        Assert.Equal("mine", File.ReadAllText(file));
    }

    // ---- the ready-made apps -----------------------------------------------------------------------------

    private void WriteGallery()
    {
        WriteApp(Gallery, "board");
        Write(Path.Combine(Gallery, "board", "__pycache__", "main.pyc"), "x");
        Write(Path.Combine(Gallery, "_lib", "muxapp.py"), "# helper");
        Write(Path.Combine(Gallery, "gallery.json"), """[ { "name": "board", "title": "Board", "description": "d", "needs": "Python" }, { "name": "missing", "title": "m", "description": "d" } ]""");
        ExtensionHub.Load(_config);
    }

    [Fact]
    public async Task AReadyMadeAppIsOnlyFilesUntilOpenedAndThenAnOrdinaryApp()
    {
        WriteGallery();
        Assert.Equal(("board", "new"), (Assert.Single(ExtensionGallery.List()).Name, ExtensionGallery.List()[0].State));
        Assert.Empty(ExtensionHost.Running);
        Assert.Empty(Directory.GetDirectories(Apps));
        Assert.False((await ExtensionGallery.OpenAsync("missing")).Ok);
        Assert.False((await ExtensionGallery.OpenAsync("../board")).Ok);

        var opened = await ExtensionGallery.OpenAsync("board");
        Assert.True(opened.Ok, opened.Message);
        Assert.True(Running("board").IsRunning);
        var copy = Path.Combine(Apps, "board");
        Assert.Equal("# helper", File.ReadAllText(Path.Combine(copy, "muxapp.py")));
        Assert.False(Directory.Exists(Path.Combine(copy, "__pycache__")));
        Assert.Equal(("app", "on"), (ExtensionHub.Find("board")!.Kind, ExtensionGallery.List()[0].State));

        int pid = Running("board").ProcessId;
        Assert.True((await ExtensionGallery.OpenAsync("board")).Ok);
        Assert.Equal(pid, Running("board").ProcessId);          // open again: the running one stays

        using (var p = Process.GetProcessById(pid)) p.Kill();
        for (int i = 0; i < 100 && Running("board").IsRunning; i++) await Task.Delay(100);
        Assert.True((await ExtensionGallery.OpenAsync("board")).Ok);
        Assert.True(Running("board").IsRunning);                // its process had ended: started again
        Assert.NotEqual(pid, Running("board").ProcessId);
    }

    [Fact]
    public async Task OpeningAgainNeverOverwritesWhatTheUserChangedOrKept()
    {
        WriteGallery();
        await ExtensionGallery.OpenAsync("board");
        ExtensionHub.Close("board");
        var mine = Path.Combine(Apps, "board", "main.py");
        File.AppendAllText(mine, "\n# changed by the user\n");
        Assert.Equal("closed", ExtensionGallery.List()[0].State);
        Assert.True((await ExtensionGallery.OpenAsync("board")).Ok);
        Assert.EndsWith("# changed by the user\n", File.ReadAllText(mine));

        Assert.True(ExtensionHub.Keep("board").Ok);
        Assert.True((await ExtensionGallery.OpenAsync("board")).Ok);
        Assert.False(Directory.Exists(Path.Combine(Apps, "board")));      // no second copy beside the kept one
        Assert.EndsWith("# changed by the user\n", File.ReadAllText(Path.Combine(Installed, "board", "main.py")));
    }

    [Fact]
    public async Task ACopyThatWasInterruptedIsCompletedTheNextTime()
    {
        WriteGallery();
        // The helper cannot be read: the copy stops after the app's own files.
        var helper = Path.Combine(Gallery, "_lib", "muxapp.py");
        File.Move(helper, helper + ".away");
        try { await ExtensionGallery.OpenAsync("board"); } catch (IOException) { }
        File.Move(helper + ".away", helper);
        Assert.True((await ExtensionGallery.OpenAsync("board")).Ok);
        Assert.True(File.Exists(Path.Combine(Apps, "board", "muxapp.py")));
    }

    [Fact]
    public void TheShippedListNamesAppsThatExist()
    {
        ExtensionGallery.DirectoryOverride = null;
        var root = Path.Combine(PlatformContext.BaseDirectory, "Runtime", "gallery");
        var shipped = ExtensionGallery.List();
        Assert.NotEmpty(shipped);
        foreach (var dir in Directory.GetDirectories(root).Select(d => Path.GetFileName(d)).Where(d => d != "_lib"))
            Assert.Contains(shipped, i => i.Name == dir);
        foreach (var item in shipped)
        {
            var dir = Path.Combine(root, item.Name);
            var manifest = ExtensionHub.ReadManifest(dir, out var error);
            Assert.True(error is null && (manifest!.Name ?? item.Name) == item.Name, $"{item.Name}: {error}");
            var problems = new List<string>();
            WebComponents.Build(item.Name, dir, manifest!.Web, problems);
            Assert.Empty(problems);
        }
    }

    // ---- events for the app's own socket --------------------------------------------------------------------

    [Fact]
    public async Task PicturesGoOnlyToTheAppsOwnSocketAndOtherEventsToEveryPage()
    {
        await OpenApp();
        await OpenApp("other");
        ServeMode.UseWebInputForTests(true);
        ServeMode.WireExtensionHub();
        int port = await Serve(app => { app.Map("/ws", ServeMode.HandleWebSocket); ServeMode.MapExtensionRoutes(app); });
        using var page = await Connect($"ws://127.0.0.1:{port}/ws?replay=0");
        using var mine = await Connect($"ws://127.0.0.1:{port}/api/ext/board/ws");
        using var foreign = await Connect($"ws://127.0.0.1:{port}/api/ext/other/ws");
        await Task.Delay(300);

        await mine.SendAsync("""{ "method": "go" }"""u8.ToArray(), WebSocketMessageType.Text, true, default);   // one way: no answer

        var (type, frame) = await Receive(mine);
        Assert.Equal(WebSocketMessageType.Binary, type);
        int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(frame);
        Assert.Equal("""{"event":"picture","data":{"n":1}}""", Encoding.UTF8.GetString(frame, 4, length));
        Assert.Equal([1, 2, 3], frame[(4 + length)..]);
        Assert.Equal("""{"event":"note","data":"hello"}""", Encoding.UTF8.GetString((await Receive(mine)).Data));

        string text;
        do text = Encoding.UTF8.GetString((await Receive(page)).Data); while (!text.Contains("ext_event"));
        Assert.Contains("\"note\"", text);                       // the picture was sent first and did not come here
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Receive(foreign, 500));
    }

    // ---- a canvas in the web page ------------------------------------------------------------------------------

    [Theory]
    [InlineData("key", "Ctrl+A")]
    [InlineData("click", "10,3")]
    public async Task ACanvasEventFromThePageReachesTheExtension(string type, string value)
    {
        var (surface, notify) = (ExtensionPanels.Surface, ExtensionPanels.Notify);
        var sent = new List<string>();
        ExtensionPanels.Surface = () => null;
        ExtensionPanels.Notify = (ext, method, p) => sent.Add($"{ext} {method} {JsonSerializer.Serialize(p)}");
        try
        {
            using var view = JsonDocument.Parse("""{ "type": "canvas", "key": "field", "rows": ["abc"] }""");
            Assert.Null(ExtensionPanels.Open("board", "main", null, view.RootElement));
            var context = new DefaultHttpContext();
            context.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { extension = "board", id = "main", key = "field", type, value }));
            var handler = typeof(ServeMode).GetMethod("HandleExtPanelEvent", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            await (Task)handler.Invoke(null, [context])!;
            Assert.Equal(200, context.Response.StatusCode);
            Assert.Equal($"board ui/event {JsonSerializer.Serialize(new { id = "main", key = "field", type, value })}", Assert.Single(sent));
        }
        finally
        {
            ExtensionPanels.CloseAll("board");
            (ExtensionPanels.Surface, ExtensionPanels.Notify) = (surface, notify);
        }
    }
}
