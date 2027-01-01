using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using MuxSwarm.State;

namespace MuxSwarm.Engine;

/// <summary>
/// Starts an embedded Kestrel server that serves the web UI and bridges
/// WebSocket connections to the agent loop via MuxConsole's existing
/// StdioMode NDJSON protocol.
///
/// Integration:
///   1. Redirects Console.Out -> WebSocket broadcast (NDJSON lines)
///   2. Sets MuxConsole.InputOverride -> reads from WebSocket messages
///   3. The normal AppLoop interactive while-loop runs unchanged
///
/// Endpoints:
///   /ws                              WebSocket bridge to agent NDJSON
///   /api/list/{type}[/{path}]        File browser (sandbox | sessions)
///   /api/download/{type}/{path}      File download
///   /api/upload?dir=subdir           File upload (multipart or base64 JSON)
///   /*                               Static files from wwwroot
/// </summary>
public static partial class ServeMode
{
    private static readonly ConcurrentDictionary<string, WebSocket> _clients = new();
    private static readonly Channel<string> _inputChannel = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true }
    );

    private static readonly JsonSerializerOptions _jsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static string _sandboxRoot = "";
    private static string _sessionsRoot = "";

    /// <summary>Process/serve start time (UTC), for /api/health uptime.</summary>
    private static readonly DateTime _startedAtUtc = DateTime.UtcNow;

    /// <summary>True once serve mode has started. Gates structured-event emission
    /// so orchestrators can call <see cref="EmitEvent"/> unconditionally; it is a
    /// no-op when running as a plain CLI (no WS clients).</summary>
    internal static bool IsServing { get; private set; }

    /// <summary>Resolved auth token (literal or env-var expanded). Empty when auth disabled.</summary>
    private static string _authToken = "";
    private static bool _isThreadChild;
    private static bool _loopbackOnly;
    /// <summary>True when serve-layer auth is active (enabled AND a non-empty token resolved).</summary>
    private static bool _authEnabled;

    /// <summary>
    /// Start Kestrel in the background, redirect I/O, then return.
    /// The caller (AppLoop) continues with its normal interactive loop,
    /// which now reads from WebSocket input and writes NDJSON to WebSocket clients.
    /// </summary>
    public static async Task StartAsync(int port = 6723)
    {
        MuxConsole.StdioMode = true;
        IsServing = true;

        InitAuth();

        _sandboxRoot = App.Config.Filesystem?.SandboxPath ?? "";
        _sessionsRoot = PlatformContext.SessionsDirectory;

        if (!string.IsNullOrEmpty(_sandboxRoot))
        {
            try { Directory.CreateDirectory(Path.Combine(_sandboxRoot, "uploads")); }
            catch { /* non-fatal */ }
        }

        var originalOut = Console.Out;
        Console.SetOut(new BroadcastWriter(originalOut));

        TakeInput();
        WirePanels();
        WireExtensionHub();

        var wwwroot = ResolveWwwroot();

        // Provision the Monaco editor asset tree on first startup (background,
        // non-blocking). No-op when already present or disabled via serve.editor.
        MonacoAssets.EnsureInBackground(wwwroot, App.Config.Serve.Editor);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://{App.ServeBindAddress}:{port}");
        builder.Logging.ClearProviders();

        var app = builder.Build();

        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30),
        });

        UseAuthGate(app);
        UseWebUi(app); // the web UI (/ and /ui/*); /?ui=classic goes on to the classic page; see ServeMode.WebUi.cs

        // Threads: list/start/stop + forwarding of ?thread= requests to the child (after the auth gate above).
        // A thread child never hosts threads itself.
        if (!ServeThreads.IsChild) ServeThreads.Map(app);

        app.Map("/ws", HandleWebSocket);

        app.MapGet("/api/list/{type}", HandleListFiles);
        app.MapGet("/api/list/{type}/{**path}", HandleListFiles);
        app.MapGet("/api/download/{type}/{**path}", HandleDownload);
        app.MapPost("/api/upload", HandleUpload);

        MapApiRoutes(app);
        Browser.BrowserRelay.Map(app);

        if (wwwroot != null && Directory.Exists(wwwroot))
        {
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(wwwroot),
                RequestPath = "",
                // The SPA shell (index.html / any .html) must never be cached: after a
                // build the served HTML changes but the WS/event contract may change with
                // it, and a stale cached shell diverges from the backend (interactive
                // panels like /setmodel hang because the old frontend never round-trips
                // the answer). The MapFallback path already sets no-cache, but a direct
                // /index.html hit is served here by the static middleware with an ETag
                // instead -- close that leak. Other assets (Monaco, fonts) keep caching.
                OnPrepareResponse = ctx =>
                {
                    if (ctx.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                    {
                        var headers = ctx.Context.Response.Headers;
                        headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
                        headers["Pragma"] = "no-cache";
                        headers["Expires"] = "0";
                    }
                },
            });

            app.MapFallback(async context =>
            {
                // Unmatched /api/* must not fall through to the SPA shell.
                // Kestrel normalizes "../" before routing, which can leave a
                // traversal attempt unmatched; return a clean 404 JSON here.
                if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteJson(context, 404, new { error = "Not found" });
                    return;
                }

                var indexPath = Path.Combine(wwwroot, "index.html");
                if (File.Exists(indexPath))
                {
                    context.Response.ContentType = "text/html";
                    context.Response.Headers.Append("Cache-Control", "no-cache, no-store, must-revalidate");
                    await context.Response.SendFileAsync(indexPath);
                }
                else
                {
                    context.Response.StatusCode = 404;
                    await context.Response.WriteAsync("index.html not found");
                }
            });
        }
        else
        {
            MuxConsole.WriteWarning("wwwroot not found -- web UI will not be available");
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        var running = Task.Run(async () =>
        {
            try { await app.RunAsync(); }
            catch (Exception ex) { MuxConsole.WriteError($"Kestrel error: {ex.Message}"); }
        });

        // A failed start ends `running` instead (the error is already printed): nothing listens, nothing to warn about.
        await Task.WhenAny(started.Task, running);
        // An earlier server may still be listening then (a restart trigger fired by mistake), so what is recorded about it stays.
        if (!started.Task.IsCompleted) return;
        _app = app;

        // What Kestrel really listens on: Kestrel:Endpoints settings (appsettings.json in the start folder,
        // Kestrel__* variables) replace the address given to UseUrls.
        RecordBoundAddresses(BoundAddresses(app));
        MuxConsole.WriteSuccess($"Web UI available at http://{App.ServeBindAddress}:{port}");

        // Show all network interfaces if bound to 0.0.0.0
        try
        {
            if (App.ServeBindAddress == "0.0.0.0")
            {
                foreach (var ip in System.Net.Dns.GetHostAddresses(System.Net.Dns.GetHostName())
                             .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
                {
                    MuxConsole.WriteInfo($"  Also available at http://{ip}:{port}");
                }
            }
        }
        catch { /* non-fatal */ }

        WarnIfExposed(app.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any());
    }

    internal static async Task HandleWebSocket(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = 400;
            return;
        }

        var ws = await context.WebSockets.AcceptWebSocketAsync();
        var id = Guid.NewGuid().ToString("N")[..8];
        var full = context.Request.Query["replay"] == "all";
        if (!full) _clients[id] = ws;

        try
        {
            if (full)
                JoinWithHistory(id, ws);
            // Replay buffer (skipped with ?replay=0: bridges that reconnect must not resend old output)
            else if (WantsReplay(context.Request.Query))
            foreach (var line in _replayBuffer.ToArray())
            {
                if (ws.State != WebSocketState.Open) break;
                var bytes = Encoding.UTF8.GetBytes(line + "\n");
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }

            // Read loop. A message longer than the buffer arrives in pieces: collect them until EndOfMessage, and decode
            // only then (a piece can end in the middle of a character).
            var buf = new byte[8192];
            using var message = new MemoryStream();
            while (ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buf, CancellationToken.None);

                if (result.MessageType == WebSocketMessageType.Close)
                    break;

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    message.Write(buf, 0, result.Count);
                    if (!result.EndOfMessage) continue;
                    var msg = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length).Trim();
                    message.SetLength(0);

                    if (msg == "__CANCEL__")
                    {
                        StdinCancelMonitor.Instance?.FireCancel();
                        continue;
                    }

                    if (string.IsNullOrEmpty(msg))
                        continue;

                    // Steer the running turn (new web UI). With nothing running it is an ordinary prompt.
                    if (msg.StartsWith(SteerPrefix, StringComparison.Ordinal))
                    {
                        msg = msg[SteerPrefix.Length..].Trim();
                        if (msg.Length == 0) continue;
                        if (SingleAgentOrchestrator.TurnRunning)
                        {
                            bool shell = SingleAgentOrchestrator.IsShellEscape(msg);
                            if (!shell) SingleAgentOrchestrator.RouteTurnLine(msg);
                            BroadcastLine(JsonSerializer.Serialize(new { type = "user_input", text = msg, steer = true }));
                            if (shell) MuxConsole.WriteError(MuxConsole.ShellRefused);
                            continue;
                        }
                    }

                    // No hook event here: the orchestrator that consumes this line emits user_input
                    // (with the real agent) for goals, and command_executed for slash commands.
                    // An immediate extension command runs now, even mid-turn, instead of waiting in the queue.
                    // Echoed first: the answer to a line (a refusal, for example) must never reach the clients before it.
                    BroadcastLine(JsonSerializer.Serialize(new { type = "user_input", text = msg }));
                    if (!Extensions.ExtensionCommands.TryRunImmediate(msg))
                        await _inputChannel.Writer.WriteAsync(msg);
                }
            }
        }
        catch (WebSocketException) { /* client disconnected */ }
        finally
        {
            _clients.TryRemove(id, out _);
            if (ws.State == WebSocketState.Open)
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); }
                catch { /* ignore */ }
            }
        }
    }

    private static async Task HandleListFiles(HttpContext context)
    {
        var type = context.Request.RouteValues["type"]?.ToString() ?? "sandbox";
        var subpath = context.Request.RouteValues["path"]?.ToString() ?? "";

        var root = GetRoot(type);
        if (root == null)
        {
            await WriteJson(context, 400, new { error = $"Unknown type: {type}", items = Array.Empty<object>() });
            return;
        }

        if (!Directory.Exists(root))
        {
            await WriteJson(context, 200, new { error = $"Directory not found: {root}", path = "", items = Array.Empty<object>() });
            return;
        }

        var target = string.IsNullOrEmpty(subpath) ? root : SafeJoin(root, subpath);
        if (target == null || !Directory.Exists(target))
        {
            await WriteJson(context, 404, new { error = "Path not found", items = Array.Empty<object>() });
            return;
        }

        try
        {
            var items = new List<object>();
            var di = new DirectoryInfo(target);

            foreach (var entry in di.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                items.Add(new
                {
                    name = entry.Name,
                    path = Path.GetRelativePath(root, entry.FullName).Replace('\\', '/'),
                    isDir = true,
                    size = (long?)null,
                    mtime = entry.LastWriteTimeUtc.ToString("o"),
                    ext = (string?)null,
                });
            }

            foreach (var entry in di.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    items.Add(new
                    {
                        name = entry.Name,
                        path = Path.GetRelativePath(root, entry.FullName).Replace('\\', '/'),
                        isDir = false,
                        size = (long?)entry.Length,
                        mtime = entry.LastWriteTimeUtc.ToString("o"),
                        ext = entry.Extension.ToLowerInvariant(),
                    });
                }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
            }

            var relPath = target == root ? "" : Path.GetRelativePath(root, target).Replace('\\', '/');
            await WriteJson(context, 200, new { path = relPath, items });
        }
        catch (UnauthorizedAccessException)
        {
            await WriteJson(context, 403, new { error = "Permission denied", items = Array.Empty<object>() });
        }
    }


    private static async Task HandleDownload(HttpContext context)
    {
        var type = context.Request.RouteValues["type"]?.ToString() ?? "sandbox";
        var subpath = context.Request.RouteValues["path"]?.ToString() ?? "";

        var root = GetRoot(type);
        if (root == null)
        {
            await WriteJson(context, 400, new { error = $"Unknown type: {type}" });
            return;
        }

        if (string.IsNullOrEmpty(subpath))
        {
            await WriteJson(context, 400, new { error = "No file specified" });
            return;
        }

        var filepath = SafeJoin(root, subpath);
        if (filepath == null || !File.Exists(filepath))
        {
            await WriteJson(context, 404, new { error = "File not found" });
            return;
        }

        var filename = Path.GetFileName(filepath);
        context.Response.Headers.Append("Content-Disposition", $"attachment; filename=\"{filename}\"");
        await context.Response.SendFileAsync(filepath);
    }


    private static async Task HandleUpload(HttpContext context)
    {
        var targetSubdir = context.Request.Query["dir"].FirstOrDefault() ?? "uploads";

        if (string.IsNullOrEmpty(_sandboxRoot))
        {
            await WriteJson(context, 500, new { error = "Sandbox not configured" });
            return;
        }

        var targetDir = SafeJoin(_sandboxRoot, targetSubdir);
        if (targetDir == null)
        {
            await WriteJson(context, 400, new { error = "Invalid upload directory" });
            return;
        }

        try
        {
            Directory.CreateDirectory(targetDir);
        }
        catch (Exception ex)
        {
            await WriteJson(context, 500, new { error = $"Cannot create directory: {ex.Message}" });
            return;
        }

        var contentType = context.Request.ContentType ?? "";

        if (contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var doc = await JsonDocument.ParseAsync(context.Request.Body);
                var root = doc.RootElement;

                var b64 = root.TryGetProperty("base64", out var b64El) ? b64El.GetString() ?? "" : "";
                var filename = root.TryGetProperty("filename", out var fnEl) ? fnEl.GetString() ?? "upload.bin" : "upload.bin";

                if (string.IsNullOrEmpty(b64))
                {
                    await WriteJson(context, 400, new { error = "Missing base64 data" });
                    return;
                }

                if (b64.Contains(','))
                    b64 = b64[(b64.IndexOf(',') + 1)..];

                var fileBytes = Convert.FromBase64String(b64);
                var uniqueName = UniqueFilename(filename);
                var filepath = Path.Combine(targetDir, uniqueName);
                await File.WriteAllBytesAsync(filepath, fileBytes);

                EmitAttachment(filepath, uniqueName);
                await WriteJson(context, 200, new { filename = filepath, name = uniqueName, size = fileBytes.Length });
            }
            catch (FormatException)
            {
                await WriteJson(context, 400, new { error = "Invalid base64 data" });
            }
            catch (JsonException)
            {
                await WriteJson(context, 400, new { error = "Invalid JSON" });
            }
            return;
        }

        if (!context.Request.HasFormContentType)
        {
            await WriteJson(context, 400, new { error = "Expected multipart form or JSON" });
            return;
        }

        try
        {
            var form = await context.Request.ReadFormAsync();
            var uploaded = new List<object>();

            foreach (var file in form.Files)
            {
                if (file.Length == 0) continue;

                var uniqueName = UniqueFilename(file.FileName);
                var filepath = Path.Combine(targetDir, uniqueName);

                await using (var stream = new FileStream(filepath, FileMode.Create))
                {
                    await file.CopyToAsync(stream);
                }

                EmitAttachment(filepath, uniqueName);
                uploaded.Add(new
                {
                    filename = filepath,
                    name = uniqueName,
                    originalName = file.FileName,
                    size = file.Length,
                });
            }

            if (uploaded.Count == 0)
            {
                await WriteJson(context, 400, new { error = "No files in request" });
                return;
            }

            var first = (dynamic)uploaded[0];
            await WriteJson(context, 200, new { filename = (string)first.filename, files = uploaded });
        }
        catch (Exception ex)
        {
            await WriteJson(context, 500, new { error = $"Upload failed: {ex.Message}" });
        }
    }

    //helpers
    private static string? GetRoot(string type) => type.ToLowerInvariant() switch
    {
        "sandbox" => string.IsNullOrEmpty(_sandboxRoot) ? null : _sandboxRoot,
        "sessions" => string.IsNullOrEmpty(_sessionsRoot) ? null : _sessionsRoot,
        _ => null,
    };

    /// <summary>
    /// Safely join <paramref name="root"/> + <paramref name="subpath"/>, confining the result to
    /// the root subtree. Returns <c>null</c> when the resolved path escapes the root.
    /// </summary>
    /// <param name="root">Containment root. Canonicalized before use.</param>
    /// <param name="subpath">Untrusted relative path (query/route supplied).</param>
    /// <returns>The canonical absolute path inside <paramref name="root"/>, or <c>null</c> if outside.</returns>
    /// <remarks>
    /// Containment requires a path-component boundary: the resolved path must equal the root, or
    /// begin with root + <see cref="Path.DirectorySeparatorChar"/>. A bare prefix test is NOT
    /// sufficient -- a sibling directory named <c>&lt;root&gt;_escape</c> string-prefix-matches the
    /// root and would otherwise pass (CWE-22). Comparison is case-insensitive only on Windows;
    /// on case-sensitive filesystems <c>/root</c> and <c>/ROOT</c> are distinct directories.
    /// </remarks>
    internal static string? SafeJoin(string root, string subpath)
    {
        try
        {
            var rootFull = Path.GetFullPath(root);
            var full = Path.GetFullPath(Path.Combine(rootFull, subpath));

            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            // TrimEndingDirectorySeparator intentionally does NOT trim a filesystem root
            // ("C:\" and "/" come back unchanged), so only append a separator when one is absent.
            var rootTrimmed = Path.TrimEndingDirectorySeparator(rootFull);
            var rootWithSeparator = rootTrimmed.EndsWith(Path.DirectorySeparatorChar)
                ? rootTrimmed
                : rootTrimmed + Path.DirectorySeparatorChar;

            return string.Equals(Path.TrimEndingDirectorySeparator(full), rootTrimmed, comparison)
                   || full.StartsWith(rootWithSeparator, comparison)
                ? full : null;
        }
        catch
        {
            return null;
        }
    }

    private static string UniqueFilename(string original)
    {
        var ext = Path.GetExtension(original);
        if (string.IsNullOrEmpty(ext)) ext = ".bin";
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var uid = Guid.NewGuid().ToString("N")[..8];
        return $"{stamp}_{uid}{ext}";
    }

    private static async Task WriteJson(HttpContext context, int status, object data)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(JsonSerializer.Serialize(data, _jsonOpts));
    }


    private static readonly ConcurrentQueue<string> _replayBuffer = new();
    private const int MaxReplay = 500;

    private static void BufferLine(string line)
    {
        _replayBuffer.Enqueue(line);
        while (_replayBuffer.Count > MaxReplay)
            _replayBuffer.TryDequeue(out _);
    }

    // ---- Exposure warning ------------------------------------------------
    // Exposed = the web UI listens beyond this computer with no login. It only warns (console + web strip):
    // the security boundary stays the bind address plus serve.auth, and nothing is blocked or refused.

    /// <summary>The first address Kestrel bound that reaches beyond this computer, or null. Captured at start, so a
    /// later config edit cannot hide the warning while the old listener is still up.</summary>
    private static BindingAddress? _openAddress;

    private static WebApplication? _app;

    /// <summary>True while the running web UI is reachable from other devices and asks for no token.
    /// Reported as <c>exposed</c> by <c>GET /api/health</c>.</summary>
    internal static bool Exposed => _openAddress is not null && !_authEnabled;

    /// <summary>Test seam: how <see cref="StartAsync"/> reads what the started server listens on.</summary>
    internal static Func<WebApplication, ICollection<string>> BoundAddresses = app => app.Urls;

    /// <summary>
    /// Whether a bound server address only accepts connections from this computer: <c>localhost</c>, a loopback
    /// IP, a unix socket or a named pipe. Kestrel reports wildcard and host name binds as <c>[::]</c>.
    /// </summary>
    internal static bool IsLoopbackUrl(string url)
    {
        try
        {
            var address = BindingAddress.Parse(url);
            if (address.IsUnixPipe || address.IsNamedPipe) return true;
            if (address.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
            if (!IPAddress.TryParse(address.Host, out var ip)) return false;
            return IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
        }
        catch (FormatException) { return false; }
    }

    /// <summary>Record what the server listens on (empty: not listening).</summary>
    internal static void RecordBoundAddresses(IEnumerable<string> urls)
    {
        var bound = urls.ToList();
        _loopbackOnly = bound.Count > 0 && bound.All(IsLoopbackUrl);   // unknown until the server has started
        var open = bound.FirstOrDefault(url => !IsLoopbackUrl(url));
        _openAddress = open is null ? null : BindingAddress.Parse(open);
    }

    /// <summary>Test seam: stop the server <see cref="StartAsync"/> started.</summary>
    internal static async Task StopForTestsAsync()
    {
        if (_app is not null) await _app.StopAsync();
        _app = null;
        IsServing = false;
        RecordBoundAddresses([]);
    }

    /// <summary>The startup warning, as plain lines.</summary>
    /// <param name="address">The address that was bound.</param>
    /// <param name="port">The port that was bound.</param>
    /// <param name="authConfigured">serve.auth.enabled is set, but no token resolved.</param>
    /// <param name="fromBindFlag">The address came from <c>--bind</c>, so editing serveAddress would not help.</param>
    /// <param name="fromKestrelConfig">A Kestrel endpoint setting replaced both, so neither would help.</param>
    internal static string ExposureWarning(string address, int port, bool authConfigured, bool fromBindFlag,
        bool fromKestrelConfig = false)
    {
        var rule = new string('!', 78);
        var auth = authConfigured ? "serve.auth is enabled but its token is empty" : "serve.auth is off";
        var local = fromKestrelConfig
            ? "remove the Kestrel endpoint setting that overrides serveAddress (appsettings.json in the\n"
              + "       start folder, or Kestrel__* environment variables)"
            : fromBindFlag
            ? "start with --bind 127.0.0.1 (--bind overrides serveAddress)"
            : "set \"serveAddress\": \"127.0.0.1\"";
        return string.Join(Environment.NewLine,
            "",
            rule,
            "  WARNING: THE MUX-SWARM WEB UI IS OPEN TO THE NETWORK WITHOUT A LOGIN",
            rule,
            $"  It listens on {address} port {port}, and {auth}.",
            "  ANYONE who can reach that port can run any command on this computer as the",
            "  user running Mux-Swarm, read and change its files, and use its model accounts.",
            "",
            fromKestrelConfig ? "  FIX (either one), then restart:" : "  FIX (either one in Configs/Config.json), then restart:",
            "    1. Require a login:  \"serve\": { \"auth\": { \"enabled\": true, \"token\": \"{MUX_SERVE_TOKEN}\" } }",
            "       and set the MUX_SERVE_TOKEN environment variable to a long random secret.",
            $"    2. Or stay local:    {local}",
            rule,
            "");
    }

    /// <summary>
    /// Print the startup warning when <see cref="Exposed"/>. The banner goes to stderr: stdout carries NDJSON in
    /// serve and stdio mode, and the banner must stay readable when stdout is redirected. A one-line
    /// <c>warning</c> event also goes to stdout for clients and logs that only read the stream.
    /// </summary>
    internal static void WarnIfExposed(bool fromKestrelConfig = false)
    {
        if (!Exposed) return;
        var banner = ExposureWarning(_openAddress!.Host, _openAddress.Port, App.Config.Serve?.Auth?.Enabled == true,
            !string.IsNullOrWhiteSpace(App.ServeBindOverride), fromKestrelConfig);
        // Console colors are process-wide terminal state: only touch them when both streams are the terminal.
        var color = !Console.IsErrorRedirected && !Console.IsOutputRedirected;
        MuxConsole.WriteWarning("The web UI is open to the network without a login: anyone who can reach it can run "
            + "commands on this computer. Turn on serve.auth or bind to 127.0.0.1.");
        if (color) Console.ForegroundColor = ConsoleColor.Red;
        Console.Error.WriteLine(banner);
        if (color) Console.ResetColor();
    }

    // ---- Opt-in auth (D2/D3) ----------------------------------------------

    /// <summary>
    /// Resolve auth config at startup. The token may be a literal or an env-var
    /// reference: <c>{VAR}</c>, <c>${VAR}</c>, or <c>$VAR</c>. Auth is only active
    /// when enabled AND a non-empty token resolves.
    /// </summary>
    private static void InitAuth()
    {
        // A thread child authenticates with its own one-shot token from the parent, never the shared one.
        if (ServeThreads.TakeChildToken() is { } childToken)
        {
            _isThreadChild = true;
            _authToken = childToken;
            _authEnabled = true;
            return;
        }

        var auth = App.Config.Serve?.Auth;
        if (auth is null || !auth.Enabled) { _authEnabled = false; _authToken = ""; return; }

        _authToken = ResolveTokenValue(auth.Token);
        _authEnabled = !string.IsNullOrEmpty(_authToken);

        if (auth.Enabled && !_authEnabled)
            MuxConsole.WriteWarning("serve.auth.enabled is true but no token resolved; auth is INACTIVE.");
        else if (_authEnabled)
            MuxConsole.WriteSuccess("Serve auth enabled (bearer token required for /api and /ws).");
    }

    /// <summary>
    /// Whether a <c>/ws</c> client gets the replay buffer on connect. <c>?replay=0</c> (or <c>false</c>) skips it;
    /// anything else, including no parameter, replays as before.
    /// </summary>
    internal static bool WantsReplay(IQueryCollection query) =>
        !(query.TryGetValue("replay", out var v) && (v.ToString() == "0" || v.ToString().Equals("false", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The <c>/ws</c> URL a local child process (a daemon bridge) can reach: the bound <paramref name="serveAddress"/>,
    /// or loopback when it is a wildcard (<c>0.0.0.0</c>, <c>::</c>, <c>*</c>, <c>+</c>) or empty.
    /// </summary>
    internal static string LocalWsUrl(string? serveAddress, int port)
    {
        var host = (serveAddress ?? "").Trim();
        if (host is "" or "0.0.0.0" or "*" or "+") host = "127.0.0.1";
        else if (host is "::" or "[::]") host = "[::1]";
        else if (host.Contains(':') && !host.StartsWith('[')) host = $"[{host}]";   // IPv6 literal
        return $"ws://{host}:{port}/ws";
    }

    /// <summary>The resolved serve auth token when <c>serve.auth</c> is enabled, else null (for local bridges).</summary>
    internal static string? ResolvedAuthToken(ServeAuthConfig? auth) =>
        auth is { Enabled: true } && ResolveTokenValue(auth.Token) is { Length: > 0 } t ? t : null;

    /// <summary>Expand an env-var reference if present; otherwise return the literal.</summary>
    private static string ResolveTokenValue(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        raw = raw.Trim();
        string? name = null;
        if (raw.Length > 2 && raw[0] == '{' && raw[^1] == '}') name = raw[1..^1];
        else if (raw.Length > 3 && raw.StartsWith("${") && raw[^1] == '}') name = raw[2..^1];
        else if (raw.Length > 1 && raw[0] == '$') name = raw[1..];
        if (name != null)
            return Environment.GetEnvironmentVariable(name)?.Trim() ?? "";
        return raw;
    }

    /// <summary>
    /// Opt-in auth gate (D2/D3). When enabled, every /api/* request and the /ws upgrade must carry the bearer
    /// token. Static assets stay open so the web app can load and present its token prompt. No-op when auth is off.
    /// Registered before every route, thread forwarding included.
    /// A host that runs without the web UI (telemetry) passes the <paramref name="token"/> to require.
    /// </summary>
    internal static void UseAuthGate(WebApplication app, string? token = null)
    {
        app.Use(async (context, next) =>
        {
            var expected = token ?? (_authEnabled ? _authToken : null);
            if (expected is not null && RequiresAuth(context) && !Presents(context, expected))
            {
                if (context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = 401; // upgrade refused
                    return;
                }
                context.Response.Headers.Append("WWW-Authenticate", "Bearer");
                await WriteJson(context, 401, new { error = "Unauthorized" });
                return;
            }
            await next();
        });
    }

    /// <summary>
    /// Sign-in as <c>GET /api/config</c> reports it (<c>serve.auth</c>), from what this server enforces and not from
    /// the setting: <c>"on"</c>, <c>"no-token"</c> (turned on, but no token resolves, so nothing is protected) or
    /// <c>"off"</c>. A setting changed since the start counts as <c>"off"</c> until the restart that applies it.
    /// </summary>
    internal static string AuthState
    {
        get
        {
            var auth = App.Config.Serve?.Auth;
            bool token = ResolvedAuthToken(auth) is not null;
            // A thread always asks for its own token; what the user meets is the sign-in of the server in front of it.
            if (_isThreadChild ? token : _authEnabled) return "on";
            return auth is { Enabled: true } && !token ? "no-token" : "off";
        }
    }

    /// <summary>Test seam: turn the serve auth gate on with <paramref name="token"/>, or off with null.</summary>
    internal static void SetAuthForTests(string? token)
    {
        _authToken = token ?? "";
        _authEnabled = !string.IsNullOrEmpty(token);
    }

    /// <summary>Strict gate: all /api/* and the /ws upgrade require auth.</summary>
    private static bool RequiresAuth(HttpContext context)
    {
        var path = context.Request.Path;
        // Inbound webhook endpoints authenticate per-trigger via HMAC (or the bearer, in-handler),
        // NOT via the runtime bearer middleware -- an external sender (GitHub/Stripe) can't present
        // the Mux token. So /api/hook/* is excluded here and does its own auth in HandleWebhook.
        if (path.StartsWithSegments("/api/hook", StringComparison.OrdinalIgnoreCase))
            return false;
        return path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/ws", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Validate the presented token (constant-time). Accepts:
    /// <c>Authorization: Bearer &lt;token&gt;</c>, WS <c>?token=</c> query param, or
    /// the <c>Sec-WebSocket-Protocol</c> header value <c>bearer,&lt;token&gt;</c>.
    /// </summary>
    private static bool IsAuthorized(HttpContext context) => !_authEnabled || Presents(context, _authToken);

    /// <summary>Whether the request carries <paramref name="token"/> in one of the accepted places.</summary>
    private static bool Presents(HttpContext context, string token)
    {
        string? presented = null;

        var authHeader = context.Request.Headers.Authorization.ToString();
        if (!string.IsNullOrEmpty(authHeader) &&
            authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            presented = authHeader["Bearer ".Length..].Trim();

        if (presented == null && context.Request.Query.TryGetValue("token", out var qt))
            presented = qt.ToString();

        if (presented == null)
        {
            var proto = context.Request.Headers["Sec-WebSocket-Protocol"].ToString();
            if (!string.IsNullOrEmpty(proto))
            {
                var parts = proto.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && parts[0].Equals("bearer", StringComparison.OrdinalIgnoreCase))
                    presented = parts[1];
            }
        }

        if (string.IsNullOrEmpty(presented)) return false;

        var a = Encoding.UTF8.GetBytes(presented);
        var b = Encoding.UTF8.GetBytes(token);
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>
    /// Emit a structured JSON event frame to all WS clients (camelCase, NDJSON).
    /// Additive: these frames sit alongside the existing text frames so legacy
    /// clients (which try/catch JSON.parse) are unaffected. No-op when not serving.
    /// </summary>
    internal static void EmitEvent(object payload)
    {
        if (!IsServing) return;
        try { BroadcastLine(JsonSerializer.Serialize(payload, _jsonOpts)); }
        catch { /* serialization must never break the agent loop */ }
    }

    // Extension input (prompt/submit, command/run) waits here, apart from the web input channel, so a
    // Confirm, Prompt, Select or ask_user answer (read from InputOverride) can never take it. Only the
    // idle read (MuxConsole.ReadInput -> ReadIdleLine) drains it, like the TUI's TryTakeInjected.
    // A channel, not a queue + semaphore: WaitToReadAsync never consumes, so a wait abandoned when a web
    // line wins cannot swallow the wake-up of a later extension line.
    private static readonly Channel<string> _extChannel = Channel.CreateUnbounded<string>();

    /// <summary>Test seam: route MuxConsole input through the web channel as <see cref="StartAsync"/> does,
    /// without Kestrel. <paramref name="on"/> false restores the console.</summary>
    internal static void UseWebInputForTests(bool on)
    {
        IsServing = on;
        MuxConsole.InputOverride = on ? new WsChannelReader(_inputChannel.Reader) : Console.In;
        while (_extChannel.Reader.TryRead(out _)) { }
        while (_inputChannel.Reader.TryRead(out _)) { }
    }

    /// <summary>Test seam: a line as if a web client sent it.</summary>
    internal static void WebLineForTests(string line) => _inputChannel.Writer.TryWrite(line);

    /// <summary>Make the web clients' lines the input of the program.</summary>
    internal static void TakeInput() => MuxConsole.InputOverride = new WsChannelReader(_inputChannel.Reader);

    /// <summary>True while MuxConsole reads its input from the web channel (not a workflow's own reader).</summary>
    internal static bool OwnsInput => MuxConsole.InputOverride is WsChannelReader;

    /// <summary>
    /// Queue <paramref name="line"/> from an extension (prompt/submit or command/run) for the session's next
    /// idle read; it is echoed to every client as <c>user_input</c> when it is taken.
    /// </summary>
    internal static void InjectInput(string line)
    {
        _extChannel.Writer.TryWrite(line);
    }

    /// <summary>
    /// The session's next turn at the idle prompt: a queued extension line first, else the next web line.
    /// Blocks until either arrives; null when the web input channel completed.
    /// </summary>
    internal static string? ReadIdleLine()
    {
        while (true)
        {
            if (_extChannel.Reader.TryRead(out var line))
            {
                BroadcastLine(JsonSerializer.Serialize(new { type = "user_input", text = line }));
                return line;
            }
            if (_inputChannel.Reader.TryRead(out var web)) return web;
            if (_inputChannel.Reader.Completion.IsCompleted) return null;
            // Wake on a web line or an extension line, whichever comes first.
            Task.WaitAny(_inputChannel.Reader.WaitToReadAsync().AsTask(), _extChannel.Reader.WaitToReadAsync().AsTask());
        }
    }

    /// <summary>Classify an extension as an image for the attachment event.</summary>
    private static bool IsImageExt(string ext) => ext.ToLowerInvariant() switch
    {
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".svg" or ".ico" => true,
        _ => false,
    };

    /// <summary>Emit a B3 attachment event for an uploaded/saved file.</summary>
    private static void EmitAttachment(string fullPath, string name)
    {
        var ext = Path.GetExtension(name);
        EmitEvent(new { type = "attachment", path = fullPath, name, ext, isImage = IsImageExt(ext) });
    }

    private static void BroadcastLine(string line)
    {
        if (string.IsNullOrEmpty(line)) return;

        BufferLine(line);
        lock (_history) { _history.Add(line); SendToClients(line); }
    }

    private static void SendToClients(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        var stale = new List<string>();

        foreach (var (id, ws) in _clients)
        {
            if (ws.State != WebSocketState.Open)
            {
                stale.Add(id);
                continue;
            }

            try
            {
                ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None)
                    .ContinueWith(t =>
                    {
                        if (t.IsFaulted) _clients.TryRemove(id, out _);
                    });
            }
            catch
            {
                stale.Add(id);
            }
        }

        foreach (var id in stale)
            _clients.TryRemove(id, out _);
    }

    private const string SteerPrefix = "__STEER__ ";

    /// <summary>The conversation as events, kept whole for <c>/ws?replay=all</c> (streamed text joined).</summary>
    private static readonly ServeHistory _history = new();

    /// <summary>
    /// <c>/ws?replay=all</c>: send <c>replay_start</c>, everything kept and <c>replay_end</c> as one message, then
    /// join the live stream. Both happen under the history lock, so no event is lost or sent twice.
    /// </summary>
    private static void JoinWithHistory(string id, WebSocket ws)
    {
        lock (_history)
        {
            var bytes = Encoding.UTF8.GetBytes("{\"type\":\"replay_start\"}\n" + _history.Snapshot() + "{\"type\":\"replay_end\"}\n");
            _ = ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None)
                .ContinueWith(t => { if (t.IsFaulted) _clients.TryRemove(id, out _); });
            _clients[id] = ws;
        }
    }

    private static string? ResolveWwwroot()
    {
        var runtimeDir = Path.Combine(PlatformContext.BaseDirectory, "Runtime", "mux-web-app");
        if (Directory.Exists(runtimeDir)) return Path.GetFullPath(runtimeDir);

        var binDir = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (Directory.Exists(binDir)) return Path.GetFullPath(binDir);

        var cwd = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
        if (Directory.Exists(cwd)) return Path.GetFullPath(cwd);

        return null;
    }

    private sealed class BroadcastWriter : TextWriter
    {
        private readonly TextWriter _passthrough;
        private readonly StringBuilder _lineBuffer = new();
        private readonly object _lock = new();

        public override Encoding Encoding => Encoding.UTF8;

        public BroadcastWriter(TextWriter passthrough)
        {
            _passthrough = passthrough;
        }

        public override void Write(char value)
        {
            lock (_lock)
            {
                if (value == '\n')
                {
                    var line = _lineBuffer.ToString();
                    _lineBuffer.Clear();
                    BroadcastLine(line);
                    _passthrough.WriteLine(line);
                }
                else if (value != '\r')
                {
                    _lineBuffer.Append(value);
                }
            }
        }

        public override void Write(string? value)
        {
            if (value == null) return;
            foreach (var c in value) Write(c);
        }

        public override void WriteLine(string? value)
        {
            Write(value);
            Write('\n');
        }

        public override void Flush()
        {
            lock (_lock)
            {
                if (_lineBuffer.Length > 0)
                {
                    var line = _lineBuffer.ToString();
                    _lineBuffer.Clear();
                    BroadcastLine(line);
                    _passthrough.WriteLine(line);
                }
                _passthrough.Flush();
            }
        }
    }

    private sealed class WsChannelReader : TextReader
    {
        private readonly ChannelReader<string> _channel;

        public WsChannelReader(ChannelReader<string> channel)
        {
            _channel = channel;
        }

        public override string? ReadLine()
        {
            try
            {
                return _channel.ReadAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }
    }
}