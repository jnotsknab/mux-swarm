using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MuxSwarm.Engine;

/// <summary>
/// Serve threads: several independent agent sessions at once behind one <c>--serve</c>. Each thread is a child
/// <c>MuxSwarm --serve &lt;port&gt; --bind 127.0.0.1</c> process with its own session. The main serve lists, starts and
/// stops them (<c>/api/threads</c>) and forwards <c>/ws?thread=&lt;id&gt;</c> and <c>/api/*?thread=&lt;id&gt;</c> to the child.
/// Forwarding runs after the main serve's auth check, so clients keep one origin, one token and one public port;
/// children listen on loopback only. Requests without <c>thread</c> are unchanged.
/// </summary>
internal static class ServeThreads
{
    /// <summary>A running thread: its child process, loopback port, per-child token and measured memory cost.</summary>
    internal sealed record ThreadInfo(string Id, string Agent, int Port, string Token, DateTime StartedUtc)
    {
        /// <summary>The child process (null for a fake child registered by tests).</summary>
        public Process? Process { get; init; }

        /// <summary>This child's own working set when it became ready (bytes; 0 = unknown).</summary>
        public long FootprintBytes { get; init; }

        /// <summary>The name a user gave the thread (empty = none; clients show their default).</summary>
        public string Name { get; init; } = "";
    }

    /// <summary>Longest thread name accepted by <c>PATCH /api/threads/{id}</c>.</summary>
    internal const int MaxNameLength = 80;

    /// <summary>Marks a process as a thread child (set only in a child's environment, cleared at its startup).</summary>
    internal const string ChildEnv = "MUX_THREAD_CHILD";
    private const string ParentEnv = "MUX_THREAD_PARENT";

    /// <summary>Path of the one-shot file holding a thread child's serve token (read and deleted by the child).</summary>
    internal const string ChildTokenFileEnv = "MUX_THREAD_TOKEN_FILE";

    private static readonly ConcurrentDictionary<string, ThreadInfo> _threads = new();
    private static readonly SemaphoreSlim _startGate = new(1, 1);
    private static DateTime _lastStartUtc = DateTime.MinValue;
    private static long _freeBeforeThreads;   // free memory when the first thread started (0 = unknown)
    private static string? _childTokenFile;
    private static readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>Minimum gap between two child starts: simultaneous starts race on shared install files.</summary>
    internal static TimeSpan StartStagger = TimeSpan.FromSeconds(2);

    /// <summary>How long a child may take to answer <c>/api/health</c> before its start fails.</summary>
    internal static TimeSpan ReadyTimeout = TimeSpan.FromSeconds(90);

    /// <summary>Test seam: the executable children run (default: this process's own executable).</summary>
    internal static string? ExecutableOverride;

    /// <summary>Test seam: builds a child's start info from (port, agent, token file); default <see cref="BuildStartInfo"/>.</summary>
    internal static Func<int, string?, string?, ProcessStartInfo>? StartInfoOverride;

    /// <summary>True when this process is a thread child (it never hosts threads itself or runs the daemon).</summary>
    internal static bool IsChild { get; private set; }

    /// <summary>The configured cap on running threads (<c>serve.threads.max</c>).</summary>
    internal static int MaxThreads => Math.Max(0, App.Config.Serve?.Threads?.Max ?? 4);

    /// <summary>
    /// Read once at startup: notes whether this process is a thread child and takes its token-file path, then
    /// removes both markers from the environment so processes this one starts never inherit them.
    /// </summary>
    internal static void CaptureChildEnvironment()
    {
        IsChild = Environment.GetEnvironmentVariable(ChildEnv) == "1";
        _childTokenFile = IsChild ? Environment.GetEnvironmentVariable(ChildTokenFileEnv) : null;
        if (IsChild && int.TryParse(Environment.GetEnvironmentVariable(ParentEnv), out int parent)) EndWith(parent);
        Environment.SetEnvironmentVariable(ChildEnv, null);
        Environment.SetEnvironmentVariable(ChildTokenFileEnv, null);
        Environment.SetEnvironmentVariable(ParentEnv, null);
    }

    /// <summary>
    /// A server that is killed (or ends on SIGTERM) cannot stop its threads, so each one ends by itself when its server is
    /// gone. On Windows the job object does that. Elsewhere the system gives an orphan another parent, which also shows when
    /// the dead server was not collected yet.
    /// </summary>
    private static void EndWith(int parent)
    {
        if (OperatingSystem.IsWindows()) return;
        new Thread(() =>
        {
            while (getppid() == parent) Thread.Sleep(1000);
            // The exit handlers stop what this thread started (its MCP servers), but never take longer than this.
            new Thread(() => { Thread.Sleep(10_000); Process.GetCurrentProcess().Kill(); }) { IsBackground = true }.Start();
            Environment.Exit(0);
        }) { IsBackground = true, Name = "thread-parent-watch" }.Start();
    }

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern int getppid();

    /// <summary>
    /// A thread child's serve token: read from its token file, which is then deleted. Null when the parent runs
    /// without auth. Fails closed: an unreadable file yields a random token nobody holds.
    /// </summary>
    internal static string? TakeChildToken()
    {
        if (!IsChild || string.IsNullOrEmpty(_childTokenFile)) return null;
        string path = _childTokenFile;
        _childTokenFile = null;
        try
        {
            var token = File.ReadAllText(path).Trim();
            return token.Length > 0 ? token : NewToken();
        }
        catch { return NewToken(); }
        finally { try { File.Delete(path); } catch { /* best-effort */ } }
    }

    /// <summary>A snapshot of the running threads, oldest first.</summary>
    internal static IReadOnlyList<ThreadInfo> List() => _threads.Values.OrderBy(t => t.StartedUtc).ToList();

    /// <summary>Test seam: register an already running child (a fake serve) without spawning.</summary>
    internal static ThreadInfo AddForTests(string agent, int port, string token = "")
    {
        var t = new ThreadInfo(NewId(), agent, port, token, DateTime.UtcNow);
        _threads[t.Id] = t;
        return t;
    }

    /// <summary>Test seam: forget every registered thread (does not stop processes).</summary>
    internal static void ClearForTests() => _threads.Clear();

    /// <summary>Map <c>/api/threads</c> and the thread forwarder. Call after the auth middleware.</summary>
    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/threads", HandleList);
        app.MapPost("/api/threads", HandleStart);
        app.MapDelete("/api/threads/{id}", HandleStop);
        app.MapMethods("/api/threads/{id}", new[] { "PATCH" }, HandleRename);
        // Middleware, so a request naming a thread never reaches the main serve's own handler for that path.
        app.Use(async (context, next) =>
        {
            if (TryGetThreadId(context, out var id)) await ForwardAsync(context, id);
            else await next();
        });
        ProcessCleanup.BeforeShutdown += StopAll;   // runs first on every exit path of the serve process
    }

    /// <summary>
    /// True when the request targets a thread: <c>/ws</c> or an auth-gated <c>/api/*</c> path with <c>?thread=</c>.
    /// <c>/api/threads</c> itself and <c>/api/hook</c> (authenticated per trigger, not by the serve token) are never forwarded.
    /// </summary>
    internal static bool TryGetThreadId(HttpContext context, out string id)
    {
        id = context.Request.Query["thread"].ToString();
        if (string.IsNullOrEmpty(id)) return false;
        var path = context.Request.Path;
        if (path.StartsWithSegments("/api/threads", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/api/hook", StringComparison.OrdinalIgnoreCase)) return false;
        return path.Equals("/ws", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase);
    }

    private static object Describe(ThreadInfo t) => new
    {
        id = t.Id,
        agent = t.Agent,
        name = t.Name,
        pid = t.Process?.Id,
        startedUtc = t.StartedUtc.ToString("o"),
        footprintMb = t.FootprintBytes / (1024 * 1024),
    };

    private static async Task HandleList(HttpContext context)
    {
        Prune();
        await WriteJson(context, 200, new { max = MaxThreads, items = List().Select(Describe).ToList() });
    }

    private static async Task HandleStart(HttpContext context)
    {
        string? agent = null;
        if (context.Request.ContentLength is > 0 || context.Request.Headers.TransferEncoding.Count > 0)
        {
            try
            {
                using var doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("agent", out var a)
                    && a.ValueKind == JsonValueKind.String)
                    agent = a.GetString()?.Trim();
            }
            catch (JsonException)
            {
                await WriteJson(context, 400, new { error = "Invalid JSON body" });
                return;
            }
        }

        if (!string.IsNullOrEmpty(agent) && !CliCmdUtils.LeadAgentChoices().Any(d => d.Name.Equals(agent, StringComparison.OrdinalIgnoreCase)))
        {
            await WriteJson(context, 404, new { error = $"No such agent: {agent}" });
            return;
        }

        var (thread, error, status) = await StartAsync(string.IsNullOrEmpty(agent) ? null : agent, context.RequestAborted);
        if (thread is null)
        {
            await WriteJson(context, status, new { error });
            return;
        }
        await WriteJson(context, 201, new { thread = Describe(thread), warning = RamWarning() });
    }

    private static async Task HandleStop(HttpContext context)
    {
        var id = context.Request.RouteValues["id"]?.ToString() ?? "";
        if (!_threads.TryRemove(id, out var t))
        {
            await WriteJson(context, 404, new { error = $"No such thread: {id}" });
            return;
        }
        await StopAsync(t);
        await WriteJson(context, 200, new { stopped = id });
    }

    /// <summary>
    /// <c>PATCH /api/threads/{id}</c> with <c>{"name": "..."}</c>: rename a thread. The name is plain text: control
    /// characters and whitespace runs become one space, then it is trimmed; at most <see cref="MaxNameLength"/>
    /// characters; an empty name clears it. Kept on the main serve's thread record only (never sent to the child).
    /// </summary>
    private static async Task HandleRename(HttpContext context)
    {
        var id = context.Request.RouteValues["id"]?.ToString() ?? "";
        if (!_threads.ContainsKey(id))
        {
            await WriteJson(context, 404, new { error = $"No such thread: {id}" });
            return;
        }
        string? name = null;
        try
        {
            using var doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("name", out var n)
                && n.ValueKind == JsonValueKind.String)
                name = CleanName(n.GetString());
        }
        catch (JsonException) { /* reported below */ }
        if (name is null)
        {
            await WriteJson(context, 400, new { error = "Expected a JSON body like {\"name\": \"...\"}" });
            return;
        }
        if (name.Length > MaxNameLength)
        {
            await WriteJson(context, 400, new { error = $"The name is longer than {MaxNameLength} characters." });
            return;
        }
        while (_threads.TryGetValue(id, out var t))
        {
            var renamed = t with { Name = name };
            if (_threads.TryUpdate(id, renamed, t))
            {
                await WriteJson(context, 200, new { thread = Describe(renamed) });
                return;
            }
        }
        await WriteJson(context, 404, new { error = $"No such thread: {id}" });   // stopped meanwhile
    }

    /// <summary>A thread name as plain text: control characters and whitespace runs become one space, then trimmed.</summary>
    internal static string CleanName(string? name)
    {
        var sb = new StringBuilder();
        foreach (char c in name ?? "")
        {
            if (!char.IsWhiteSpace(c) && !char.IsControl(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
        }
        return sb.ToString().Trim();
    }

    /// <summary>Start a child serve and wait until it answers. Returns the thread, or an error and HTTP status.</summary>
    internal static async Task<(ThreadInfo? Thread, string? Error, int Status)> StartAsync(string? agent, CancellationToken ct)
    {
        await _startGate.WaitAsync(ct);
        string? tokenFile = null;
        Process? process = null;
        bool registered = false;
        try
        {
            Prune();
            if (_threads.Count >= MaxThreads)
                return (null, $"Thread limit reached ({MaxThreads}). Stop a thread or raise serve.threads.max.", 409);

            var wait = _lastStartUtc + StartStagger - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);

            string id = NewId();
            int port = FreeLoopbackPort();
            string token = "";
            if (ServeMode.ResolvedAuthToken(App.Config.Serve?.Auth) is not null)
            {
                token = NewToken();
                tokenFile = WriteTokenFile(id, token);
            }

            if (_threads.IsEmpty) _freeBeforeThreads = AvailableMemoryBytes();
            process = Process.Start((StartInfoOverride ?? BuildStartInfo)(port, agent, tokenFile))
                      ?? throw new InvalidOperationException("the child process did not start");
            _lastStartUtc = DateTime.UtcNow;
            ProcessCleanup.Instance.Track(process);   // Windows: kill-on-close job; elsewhere: stopped on exit
            try { process.StandardInput.Close(); } catch { /* the child never reads stdin */ }
            process.OutputDataReceived += (_, _) => { };   // drain: a full pipe would stall the child
            process.ErrorDataReceived += (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var thread = new ThreadInfo(id, agent ?? ServeMode.ActiveSingleAgent(App.SwarmConfig).Agent ?? "", port, token, DateTime.UtcNow)
            {
                Process = process,
            };
            if (!await WaitReadyAsync(thread, ct))
                return (null, "The thread did not become ready in time.", 504);
            thread = thread with { FootprintBytes = WorkingSet(process) };
            _threads[thread.Id] = thread;
            _ = Extensions.ExtensionLink.ServeAsync(port, token, () => _threads.ContainsKey(id) && !process.HasExited);
            registered = true;
            return (thread, null, 201);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (null, $"Could not start a thread: {ex.Message}", 500);
        }
        finally
        {
            // Any path that did not register the thread (not ready, error, caller gone) must not leave its process.
            if (!registered && process is not null) Kill(process);
            if (tokenFile is not null) { try { File.Delete(tokenFile); } catch { /* the child deletes it first */ } }
            _startGate.Release();
        }
    }

    /// <summary>
    /// The child command line: a loopback-only serve on <paramref name="port"/> booted into an agent session, on this
    /// process's config files and workspace. The child never runs the daemon (triggers and bridges stay in the main
    /// process). The token travels in a user-only file; only its path is in the environment.
    /// </summary>
    internal static ProcessStartInfo BuildStartInfo(int port, string? agent, string? tokenFile)
    {
        string exe = ExecutableOverride ?? Environment.ProcessPath ?? "MuxSwarm";
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Directory.GetCurrentDirectory(),
        };
        // `dotnet MuxSwarm.dll` (a dev run): the host needs the app path first.
        if (ExecutableOverride is null && Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "MuxSwarm.dll"));
        foreach (var a in new[] { "--serve", port.ToString(), "--bind", "127.0.0.1", "--agent-mode",
                     "--cfg", PlatformContext.ConfigPath, "--swarmcfg", PlatformContext.SwarmPath,
                     "--workspace", PlatformContext.WorkspaceRoot })
            psi.ArgumentList.Add(a);
        if (!string.IsNullOrWhiteSpace(agent)) { psi.ArgumentList.Add("--agent"); psi.ArgumentList.Add(agent); }
        psi.Environment[ChildEnv] = "1";
        psi.Environment[ParentEnv] = Environment.ProcessId.ToString();
        if (tokenFile is not null) psi.Environment[ChildTokenFileEnv] = tokenFile;
        else psi.Environment.Remove(ChildTokenFileEnv);
        return psi;
    }

    /// <summary>Write a child token to a fresh file readable only by the current user; returns its path.</summary>
    internal static string WriteTokenFile(string id, string token)
    {
        string path = Path.Combine(Path.GetTempPath(), $"mux-thread-{id}-{NewId()}.token");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var fs = new FileStream(path, options)) fs.Write(Encoding.UTF8.GetBytes(token));
        return path;   // Windows: the per-user temp folder is already private to this user
    }

    private static async Task<bool> WaitReadyAsync(ThreadInfo t, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + ReadyTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (t.Process is { HasExited: true }) return false;
            if (await GetAsync(t, "/api/health", ct) is not null) return true;
            await Task.Delay(250, ct);
        }
        return false;
    }

    /// <summary>GET a child endpoint; the body on success, null on any failure (2 s cap).</summary>
    private static async Task<string?> GetAsync(ThreadInfo t, string path, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{t.Port}{path}");
            if (t.Token.Length > 0) req.Headers.Authorization = new("Bearer", t.Token);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            using var res = await _http.SendAsync(req, cts.Token);
            return res.IsSuccessStatusCode ? await res.Content.ReadAsStringAsync(cts.Token) : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { return null; }
    }

    /// <summary>
    /// Stop a child: end its session the normal way (<c>/qc</c>, so it is saved), ask the process to exit, then kill
    /// its process tree by its own PID if it is still running.
    /// </summary>
    private static async Task StopAsync(ThreadInfo t)
    {
        var p = t.Process;
        if (p is null) return;
        if (p.HasExited) { Kill(p); return; }
        try
        {
            using var ws = NewLoopbackSocket();
            if (t.Token.Length > 0) ws.Options.SetRequestHeader("Authorization", "Bearer " + t.Token);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{t.Port}/ws?replay=0"), cts.Token);
            foreach (var line in new[] { "__CANCEL__", "/qc" })
                await ws.SendAsync(Encoding.UTF8.GetBytes(line), WebSocketMessageType.Text, true, cts.Token);
            for (int i = 0; i < 20 && !(await GetAsync(t, "/api/status") ?? "").Contains("\"interactive\""); i++)
                await Task.Delay(250);
            await CloseQuietly(ws);
        }
        catch { /* not answering: stopped below */ }
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{t.Port}/api/shutdown");
            if (t.Token.Length > 0) req.Headers.Authorization = new("Bearer", t.Token);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var _ = await _http.SendAsync(req, cts.Token);
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await p.WaitForExitAsync(wait.Token);
        }
        catch { /* killed below */ }
        Kill(p);
    }

    /// <summary>Kill a child's whole process tree (its MCP servers too) by its own PID and stop tracking that PID.</summary>
    private static void Kill(Process p)
    {
        int pid = -1;
        try { pid = p.Id; } catch { /* never started */ }
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { /* already gone */ }
        if (pid > 0) ProcessCleanup.Instance.Untrack(pid);   // a reused PID must never be killed later
    }

    /// <summary>
    /// Kill every child (the main serve is exiting). PID-scoped: only processes this serve started. Runs before
    /// <see cref="ProcessCleanup"/> kills tracked PIDs, which on Unix would end a child alone and orphan its MCP servers.
    /// </summary>
    internal static void StopAll()
    {
        foreach (var id in _threads.Keys.ToList())
            if (_threads.TryRemove(id, out var t) && t.Process is { } p) Kill(p);
    }

    /// <summary>Forget threads whose child exited on its own (e.g. <c>/exit</c> typed in it).</summary>
    private static void Prune()
    {
        foreach (var t in _threads.Values)
            if (t.Process is { HasExited: true } p && _threads.TryRemove(t.Id, out _)) Kill(p);
    }

    /// <summary>A WebSocket client for a loopback child: never routed through a system or environment proxy.</summary>
    private static ClientWebSocket NewLoopbackSocket()
    {
        var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        return ws;
    }

    // ---- forwarding ---------------------------------------------------------------------------------------

    private static async Task ForwardAsync(HttpContext context, string id)
    {
        if (!_threads.TryGetValue(id, out var t))
        {
            await WriteJson(context, 404, new { error = $"No such thread: {id}" });
            return;
        }
        if (context.WebSockets.IsWebSocketRequest) await ForwardWebSocketAsync(context, t);
        else await ForwardHttpAsync(context, t);
    }

    /// <summary>The child URL for a forwarded request: same path and query, minus <c>thread</c> and <c>token</c>.</summary>
    internal static string ChildUrl(ThreadInfo t, HttpRequest request, string scheme = "http")
    {
        var query = string.Join("&", request.Query
            .Where(kv => !kv.Key.Equals("thread", StringComparison.OrdinalIgnoreCase) && !kv.Key.Equals("token", StringComparison.OrdinalIgnoreCase))
            .SelectMany(kv => kv.Value.Select(v => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(v ?? ""))));
        return $"{scheme}://127.0.0.1:{t.Port}{request.Path}{(query.Length > 0 ? "?" + query : "")}";
    }

    internal static readonly HashSet<string> HopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Authorization", "Connection", "Keep-Alive", "Transfer-Encoding", "Upgrade", "Proxy-Connection", "TE", "Trailer",
    };

    private static async Task ForwardHttpAsync(HttpContext context, ThreadInfo t)
    {
        using var req = new HttpRequestMessage(new HttpMethod(context.Request.Method), ChildUrl(t, context.Request));
        if (context.Request.ContentLength is > 0 || context.Request.Headers.TransferEncoding.Count > 0)
            req.Content = new StreamContent(context.Request.Body);
        foreach (var h in context.Request.Headers)
        {
            if (HopHeaders.Contains(h.Key)) continue;
            if (!req.Headers.TryAddWithoutValidation(h.Key, h.Value.ToArray()))
                req.Content?.Headers.TryAddWithoutValidation(h.Key, h.Value.ToArray());
        }
        // The caller already passed the main serve's auth check; the child gets its own token.
        if (t.Token.Length > 0) req.Headers.Authorization = new("Bearer", t.Token);

        HttpResponseMessage res;
        try { res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted); }
        catch (HttpRequestException)
        {
            await WriteJson(context, 502, new { error = "The thread is not answering." });
            return;
        }
        using (res)
        {
            context.Response.StatusCode = (int)res.StatusCode;
            foreach (var h in res.Headers.Concat(res.Content.Headers))
                if (!HopHeaders.Contains(h.Key)) context.Response.Headers[h.Key] = h.Value.ToArray();
            await res.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
    }

    private static async Task ForwardWebSocketAsync(HttpContext context, ThreadInfo t)
    {
        using var upstream = NewLoopbackSocket();
        if (t.Token.Length > 0) upstream.Options.SetRequestHeader("Authorization", "Bearer " + t.Token);
        try { await upstream.ConnectAsync(new Uri(ChildUrl(t, context.Request, "ws")), context.RequestAborted); }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException)
        {
            context.Response.StatusCode = 502;
            return;
        }
        using var client = await context.WebSockets.AcceptWebSocketAsync();
        await BridgeAsync(client, upstream, context.RequestAborted);
    }

    /// <summary>
    /// Connect two sockets until either side closes. The close is passed on and the other side gets a moment to answer it:
    /// cancelling a pending receive aborts the connection, which would lose the last message and the closing code.
    /// </summary>
    internal static async Task BridgeAsync(WebSocket a, WebSocket b, CancellationToken ct)
    {
        using var done = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task there = PumpAsync(a, b, done.Token), back = PumpAsync(b, a, done.Token);
        await Task.WhenAny(there, back);
        await Task.WhenAny(Task.WhenAll(there, back), Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None));
        done.Cancel();
        await CloseQuietly(a);
        await CloseQuietly(b);
    }

    /// <summary>Copy messages from <paramref name="from"/> to <paramref name="to"/> until either side closes.</summary>
    internal static async Task PumpAsync(WebSocket from, WebSocket to, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        try
        {
            while (from.State == WebSocketState.Open && to.State == WebSocketState.Open)
            {
                var r = await from.ReceiveAsync(buf, ct);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    await to.CloseOutputAsync(r.CloseStatus ?? WebSocketCloseStatus.NormalClosure, r.CloseStatusDescription, ct);
                    break;
                }
                await to.SendAsync(buf.AsMemory(0, r.Count), r.MessageType, r.EndOfMessage, ct);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
    }

    internal static async Task CloseQuietly(WebSocket ws)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token);
            }
        }
        catch { /* already closed */ }
    }

    // ---- memory warning ------------------------------------------------------------------------------------

    /// <summary>
    /// A warning when another thread likely does not fit in free memory. Each thread is a full Mux process that starts
    /// every enabled MCP server, so its cost is measured, not assumed: the drop in free memory since before the first
    /// thread, averaged over the running threads (this includes their MCP servers), and at least the largest child's own
    /// working set. Null when another thread fits.
    /// </summary>
    internal static string? RamWarning()
    {
        var threads = List();
        if (threads.Count == 0) return null;
        long free = AvailableMemoryBytes();
        long own = threads.Max(t => t.FootprintBytes);
        long averageDrop = _freeBeforeThreads > 0 && free > 0 ? Math.Max(0, _freeBeforeThreads - free) / threads.Count : 0;
        return RamWarning(Math.Max(own, averageDrop), free);
    }

    private static long WorkingSet(Process p)
    {
        try { p.Refresh(); return p.HasExited ? 0 : p.WorkingSet64; } catch { return 0; }
    }

    /// <summary>The warning for one more thread of <paramref name="perThreadBytes"/> against <paramref name="availableBytes"/>.</summary>
    internal static string? RamWarning(long perThreadBytes, long availableBytes)
    {
        if (perThreadBytes <= 0 || availableBytes <= 0 || availableBytes >= perThreadBytes * 2) return null;
        return $"A thread uses about {perThreadBytes / (1024 * 1024)} MB (it runs its own MCP servers) and about "
            + $"{availableBytes / (1024 * 1024)} MB is free: another thread may not fit in memory.";
    }

    /// <summary>Free physical memory in bytes (0 when unknown).</summary>
    internal static long AvailableMemoryBytes()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                foreach (var line in File.ReadLines("/proc/meminfo"))
                    if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                        return long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) * 1024;
            }
            else if (OperatingSystem.IsWindows())
            {
                var s = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                if (GlobalMemoryStatusEx(ref s)) return (long)s.AvailPhys;
            }
            var gc = GC.GetGCMemoryInfo();
            return Math.Max(0, gc.TotalAvailableMemoryBytes - gc.MemoryLoadBytes);
        }
        catch { return 0; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    // ---- helpers -------------------------------------------------------------------------------------------

    private static int FreeLoopbackPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    private static async Task WriteJson(HttpContext context, int status, object data)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(JsonSerializer.Serialize(data));
    }
}
