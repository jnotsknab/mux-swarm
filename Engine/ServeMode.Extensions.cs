using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;
using MuxSwarm.Engine.Extensions;

namespace MuxSwarm.Engine;

// Web UI components, extensions from the apps folder and the layout: files, endpoints and events.
public static partial class ServeMode
{
    private const int MaxAppMessage = ExtensionBus.MaxBinaryBytes + 64 * 1024;
    private static int _hubWired;

    private sealed class Backlog { internal long Bytes; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<WebSocket, Backlog> Behind = new();
    internal const long MaxBehindBytes = 16_000_000;

    /// <summary>Connected /ws clients.</summary>
    internal static int PageCount => _clients.Count;

    /// <summary>Like <see cref="EmitEvent"/> but not kept in the replay buffer (live-only and high-rate events).</summary>
    /// <param name="payload">The event.</param>
    /// <param name="skippable">Left out for a page that is far behind (it stopped reading), so an app that never stops
    /// sending cannot fill the memory. The page gets the newer ones once it reads again.</param>
    internal static void EmitTransient(object payload, bool skippable = false)
    {
        if (!IsServing) return;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, _jsonOpts) + "\n");
            foreach (var (id, ws) in _clients)
                if (ws.State == WebSocketState.Open)
                {
                    var behind = Behind.GetOrCreateValue(ws);
                    if (skippable && Interlocked.Read(ref behind.Bytes) > MaxBehindBytes) continue;
                    Interlocked.Add(ref behind.Bytes, bytes.Length);
                    _ = ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None)
                        .ContinueWith(t => { Interlocked.Add(ref behind.Bytes, -bytes.Length); if (t.IsFaulted) _clients.TryRemove(id, out _); });
                }
        }
        catch { /* a failed send must never break the caller */ }
    }

    internal static void WireExtensionHub()
    {
        if (Interlocked.Exchange(ref _hubWired, 1) != 0) return;
        ExtensionBus.Emitted += e => { if (!e.SocketOnly) EmitTransient(new
        {
            type = "ext_event", extension = e.Extension, @event = e.Name,
            data = e.Data.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : e.Data,
            base64 = e.Bytes is null ? null : Convert.ToBase64String(e.Bytes),
        }, skippable: true); };
        ExtensionHub.StartWatching();
    }

    internal static void MapExtensionRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("/ext/{name}/@{rev}/{**path}", HandleVersionedAsset);
        app.MapGet("/api/ext", (HttpContext c) => WriteJson(c, 200, new
        {
            enabled = App.Config.Extensions.Enabled, appsDir = ExtensionHub.AppsDirectory, templates = ExtensionHub.Templates,
            extensions = ExtensionHub.List(), withoutTools = AppsSetup.WithoutTools(), thinking = Thinking(),
        }));
        app.MapPost("/api/extensions-on", HandleExtensionsOn);
        app.MapPost("/api/ext/{name}/call", HandleAppCall);
        app.Map("/api/ext/{name}/ws", HandleAppSocket);
        app.MapPost("/api/ext/{name}/report", HandleAppReport);
        app.MapPost("/api/ext/{name}/enable", HandleAppEnable);
        app.MapPost("/api/ext/{name}/reload", async (HttpContext c, string name) =>
        {
            if (ExtensionHub.Find(name) is null) { await WriteJson(c, 404, new { error = "no such extension" }); return; }
            ExtensionHub.Reload(name);
            await WriteJson(c, 200, ExtensionHub.Find(name)!);
        });
        app.MapGet("/api/ext/{name}/log", HandleAppLog);
        app.MapGet("/api/ext/{name}/files", HandleAppFiles);
        app.MapGet("/api/ext/{name}/file", HandleAppFile);
        app.MapPut("/api/ext/{name}/file", HandleAppFile);

        app.MapGet("/ext/{name}/@{rev}/~data/{**path}", HandleAppData);
        if (ServeThreads.IsChild) app.Map("/api/ext-link", ExtensionLink.HandleAsync);
        app.MapGet("/api/gallery", (HttpContext c) => WriteJson(c, 200, ExtensionGallery.List()));
        app.MapPost("/api/gallery/{name}/open", async (HttpContext c, string name) => await WriteResult(c, await ExtensionGallery.OpenAsync(name, c.RequestAborted)));
        app.MapPost("/api/gallery/{name}/update", async (HttpContext c, string name) => await WriteResult(c, await ExtensionGallery.UpdateAsync(name)));

        app.MapGet("/api/apps", (HttpContext c) => WriteJson(c, 200, ExtensionHub.List().Where(e => e.Kind == "app")));
        app.MapPost("/api/apps", async (HttpContext c) =>
        {
            var body = await ReadBody(c);
            var name = Str(body, "name") ?? "";
            var made = ExtensionHub.Create(name, Str(body, "template") ?? "blank");
            var result = made.Ok ? await ExtensionHub.OpenAsync(name, byUser: true, ct: c.RequestAborted) : made;
            await WriteJson(c, made.Ok ? 200 : 409, result);
        });
        app.MapPost("/api/apps/{name}/open", async (HttpContext c, string name) =>
            await WriteResult(c, await ExtensionHub.OpenAsync(name, byUser: true, ct: c.RequestAborted)));
        app.MapPost("/api/apps/{name}/close", (HttpContext c, string name) => WriteResult(c, ExtensionHub.Close(name)));
        app.MapPost("/api/apps/{name}/keep", (HttpContext c, string name) => WriteResult(c, ExtensionHub.Keep(name)));
        app.MapDelete("/api/apps/{name}", (HttpContext c, string name) => WriteResult(c, ExtensionHub.Delete(name)));

        app.MapPost("/api/look", async (HttpContext c) => await WriteJson(c, 200, new { waiting = ExtensionLook.Answer(await ReadBody(c)) }));
        app.MapGet("/api/layout", (HttpContext c) => WriteJson(c, 200, ExtensionLayout.Read()));
        app.MapPost("/api/layout/state", async (HttpContext c) =>
        {
            var why = ExtensionLayout.Save(await ReadBody(c));
            await WriteJson(c, why is null ? 200 : 400, new { error = why });
        });
        app.MapPost("/api/layout", async (HttpContext c) =>
        {
            var why = ExtensionLayout.Apply("api", await ReadBody(c));
            await WriteJson(c, why is null ? 200 : 400, new { error = why });
        });
    }

    /// <summary><c>POST /api/extensions-on</c> <c>{"agent": name}</c> (optional): what <c>/extensions on</c> does. Only for a
    /// signed-in user or on a server for this computer alone, like the other switches (<see cref="AccessChangeAllowed"/>).</summary>
    private static async Task HandleExtensionsOn(HttpContext context)
    {
        if (!AccessChangeAllowed)
        {
            await WriteJson(context, 403, new { error = "This server is reachable from other devices without sign-in, so this cannot be changed from the page. On the computer that runs Mux, type /extensions on." });
            return;
        }
        var (ok, message) = AppsSetup.TurnOn(Str(await ReadBody(context), "agent"));
        if (ok) MuxConsole.WriteSuccess(message);
        await WriteJson(context, ok ? 200 : 409, ok ? new { message } : new { error = message });
    }

    /// <summary>The words of the activity indicator: <c>words</c> in the order the terminal shows them, <c>intervalMs</c>, <c>suffix</c>.
    /// A change by an extension reaches open pages with <c>ui_apps_changed</c>, after which they read <c>/api/ext</c> again.</summary>
    internal static object Thinking()
    {
        var (words, intervalMs, suffix) = ThinkingIndicator.Current();
        return new { words, intervalMs, suffix };
    }

    private static Task WriteResult(HttpContext c, ExtensionHub.AppResult r) => WriteJson(c, r.Ok ? 200 : 409, r);

    private static string? Str(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Flag(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

    private static async Task<JsonElement> ReadBody(HttpContext context)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            return doc.RootElement.Clone();
        }
        catch (JsonException) { return default; }
    }

    // GET /ext/{name}/@{rev}/{path}: the web folder of a trusted extension or an opened app; of any other enabled one only
    // styles, fonts and images, which need no trust (as on the unversioned address). The revision is random
    // and only listed behind the auth gate, so module imports need no header.
    internal static async Task HandleVersionedAsset(HttpContext context)
    {
        var name = context.Request.RouteValues["name"]?.ToString() ?? "";
        var rev = context.Request.RouteValues["rev"]?.ToString() ?? "";
        var rel = context.Request.RouteValues["path"]?.ToString() ?? "";
        var ext = ExtensionRegistry.Loaded.Extensions.FirstOrDefault(e => e.Name == name);
        string? path = null;
        if (ext is not null && rev == ExtensionHub.Rev(name)
            && (ExtensionWeb.ContentTypes.ContainsKey(Path.GetExtension(rel)) || ExtensionHub.Trusted(App.Config).Contains(name))
            && WebComponents.AssetsDirectory(ext.Dir, ext.Manifest?.Web) is { } assets)
            path = ExtensionWeb.ResolveInside(assets, rel);
        if (path is null || !WebComponents.ContentTypes.TryGetValue(Path.GetExtension(path), out var type))
        {
            context.Response.StatusCode = 404;
            return;
        }
        var headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "no-cache";
        if (type == "image/svg+xml") headers.ContentSecurityPolicy = "script-src 'none'";
        var file = new FileInfo(path);
        await TypedResults.PhysicalFile(path, type, lastModified: file.LastWriteTimeUtc,
            entityTag: new EntityTagHeaderValue($"\"{file.LastWriteTimeUtc.Ticks:x}-{file.Length:x}\""),
            enableRangeProcessing: true).ExecuteAsync(context);
    }

    // GET /ext/{name}/@{rev}/~data/{path}: a file the app keeps in its data folder (a rendered picture, a PDF). Behind the
    // same unguessable address as its scripts; anything a browser could run gets a sandbox, so it never acts as the page.
    internal static async Task HandleAppData(HttpContext context)
    {
        string Route(string key) => context.Request.RouteValues[key]?.ToString() ?? "";
        string name = Route("name"), rel = Route("path");
        var path = Route("rev") == ExtensionHub.Rev(name) && ExtensionHub.Trusted(App.Config).Contains(name)
            && ExtensionRegistry.Loaded.Extensions.Any(e => e.Name == name) && !rel.Split('/', '\\').Any(s => s.StartsWith('.'))
            ? ExtensionWeb.ResolveInside(ExtensionHub.DataDirectory(name), rel) : null;
        if (path is null || !WebComponents.ContentTypes.TryGetValue(Path.GetExtension(path), out var type)) { context.Response.StatusCode = 404; return; }
        var headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "no-cache";
        if (type is not "application/pdf") headers.ContentSecurityPolicy = "sandbox";
        await TypedResults.PhysicalFile(path, type, lastModified: File.GetLastWriteTimeUtc(path), enableRangeProcessing: true).ExecuteAsync(context);
    }

    private static ExtensionProcess? AppProcess(string name) =>
        ExtensionHost.Running.FirstOrDefault(p => p.Name == name && p.IsRunning);

    // One app/call: (result, error).
    private static async Task<(JsonElement? Result, string? Error)> CallApp(string name, string method, JsonElement? args, string? base64,
        int timeoutMs, CancellationToken ct)
    {
        if (AppProcess(name) is not { } process) return (null, $"{name} has no running process");
        var reply = await process.RequestAsync("app/call", new { method, @params = AppParams(args, base64) },
            TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 100, 600_000)), ct);
        if (reply.ValueKind != JsonValueKind.Object) return (null, process.IsRunning ? $"no answer to {method}" : "the process stopped");
        if (reply.TryGetProperty("error", out var error)) return (null, Str(error, "message") ?? error.ToString());
        return (reply.TryGetProperty("result", out var result) ? result.Clone() : null, null);
    }

    private static object AppParams(JsonElement? args, string? base64)
    {
        if (base64 is null) return args is { ValueKind: not JsonValueKind.Undefined } a ? a : new { };
        var merged = new Dictionary<string, object?>();
        if (args is { ValueKind: JsonValueKind.Object } o)
            foreach (var p in o.EnumerateObject()) merged[p.Name] = p.Value;
        merged["base64"] = base64;
        return merged;
    }

    // POST /api/ext/{name}/call { method, params?, timeoutMs? }, or raw bytes with ?method=&params=.
    private static async Task HandleAppCall(HttpContext context)
    {
        var name = context.Request.RouteValues["name"]?.ToString() ?? "";
        string? method, base64 = null;
        JsonElement? args = null;
        int timeout = 30_000;
        if (context.Request.ContentType?.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase) == true)
        {
            method = context.Request.Query["method"];
            try
            {
                if (context.Request.Query["params"].ToString() is { Length: > 0 } json)
                {
                    using var doc = JsonDocument.Parse(json);
                    args = doc.RootElement.Clone();
                }
            }
            catch (JsonException) { await WriteJson(context, 400, new { error = "params is not JSON" }); return; }
            var bytes = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
            {
                if (bytes.Length + read > ExtensionBus.MaxBinaryBytes) { await WriteJson(context, 413, new { error = "larger than 8 MB" }); return; }
                bytes.Write(buffer, 0, read);
            }
            base64 = Convert.ToBase64String(bytes.GetBuffer(), 0, (int)bytes.Length);
        }
        else
        {
            var body = await ReadBody(context);
            method = Str(body, "method");
            if (body.ValueKind == JsonValueKind.Object)
            {
                if (body.TryGetProperty("params", out var p)) args = p;
                if (body.TryGetProperty("timeoutMs", out var t))
                {
                    if (t.ValueKind != JsonValueKind.Number || !t.TryGetInt32(out timeout)) { await WriteJson(context, 400, new { error = "'timeoutMs' must be a whole number" }); return; }
                }
            }
        }
        if (string.IsNullOrEmpty(method)) { await WriteJson(context, 400, new { error = "'method' is required" }); return; }
        var (result, error) = await CallApp(name, method, args, base64, timeout, context.RequestAborted);
        await WriteJson(context, error is null ? 200 : 502, error is null ? new { result } : (object)new { error });
    }

    // WebSocket /api/ext/{name}/ws: calls and events at a high rate, with binary frames
    // [uint32 LE header length][header JSON][bytes].
    private static async Task HandleAppSocket(HttpContext context)
    {
        var name = context.Request.RouteValues["name"]?.ToString() ?? "";
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
        if (ExtensionHub.Find(name) is not { State: "on" }) { context.Response.StatusCode = 404; return; }
        var protocol = context.WebSockets.WebSocketRequestedProtocols.Contains("bearer") ? "bearer" : null;
        using var ws = await context.WebSockets.AcceptWebSocketAsync(protocol);
        using var sendLock = new SemaphoreSlim(1);
        using var inFlight = new SemaphoreSlim(32);
        using var done = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);

        async Task Send(byte[] data, WebSocketMessageType type)
        {
            await sendLock.WaitAsync(done.Token);
            try { await ws.SendAsync(data, type, true, done.Token); }
            finally { sendLock.Release(); }
        }

        var events = Channel.CreateBounded<ExtensionBus.Event>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
        void OnEvent(ExtensionBus.Event e) { if (e.Extension == name) events.Writer.TryWrite(e); }
        ExtensionBus.Emitted += OnEvent;
        var pump = Task.Run(async () =>
        {
            try
            {
                await foreach (var e in events.Reader.ReadAllAsync(done.Token))
                {
                    var header = JsonSerializer.SerializeToUtf8Bytes(new { @event = e.Name, data = e.Data.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : e.Data }, _jsonOpts);
                    if (e.Bytes is null) { await Send(header, WebSocketMessageType.Text); continue; }
                    var frame = new byte[4 + header.Length + e.Bytes.Length];
                    BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)header.Length);
                    header.CopyTo(frame, 4);
                    e.Bytes.CopyTo(frame, 4 + header.Length);
                    await Send(frame, WebSocketMessageType.Binary);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException) { }
        });

        var pending = new List<Task>();
        try
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            while (ws.State == WebSocketState.Open)
            {
                var received = await ws.ReceiveAsync(buffer, done.Token);
                if (received.MessageType == WebSocketMessageType.Close) break;
                if (message.Length + received.Count > MaxAppMessage)
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "larger than 8 MB", done.Token);
                    break;
                }
                message.Write(buffer, 0, received.Count);
                if (!received.EndOfMessage) continue;
                var data = message.ToArray();
                message.SetLength(0);

                JsonElement header;
                string? base64 = null;
                try
                {
                    var json = data.AsMemory();
                    if (received.MessageType == WebSocketMessageType.Binary)
                    {
                        int length = data.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(data) : -1;
                        if (length < 0 || length > data.Length - 4) continue;
                        json = data.AsMemory(4, length);
                        base64 = Convert.ToBase64String(data, 4 + length, data.Length - 4 - length);
                    }
                    using var doc = JsonDocument.Parse(json);
                    header = doc.RootElement.Clone();
                }
                catch (JsonException) { continue; }
                if (Str(header, "method") is not { Length: > 0 } method) continue;
                JsonElement? args = header.TryGetProperty("params", out var p) ? p : null;

                if (!header.TryGetProperty("id", out var id))
                {
                    // One-way: waits when the process reads slowly, which pushes back on the page.
                    if (AppProcess(name) is { } process)
                        await process.NotifyWhenReadyAsync("app/call", new { method, @params = AppParams(args, base64) });
                    continue;
                }
                await inFlight.WaitAsync(done.Token);
                pending.RemoveAll(t => t.IsCompleted);
                pending.Add(Task.Run(async () =>
                {
                    try
                    {
                        var (result, error) = await CallApp(name, method, args, base64, 30_000, done.Token);
                        await Send(JsonSerializer.SerializeToUtf8Bytes(error is null ? new { id, result } : (object)new { id, error }, _jsonOpts),
                            WebSocketMessageType.Text);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException) { }
                    finally { inFlight.Release(); }
                }));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        finally
        {
            ExtensionBus.Emitted -= OnEvent;
            done.Cancel();
            await Task.WhenAll([pump, .. pending]);
        }
    }

    private static async Task HandleAppReport(HttpContext context)
    {
        var name = context.Request.RouteValues["name"]?.ToString() ?? "";
        var body = await ReadBody(context);
        if (Str(body, "component") is not { Length: > 0 } component || Str(body, "rev") is not { } rev)
        {
            await WriteJson(context, 400, new { error = "'component', 'rev' and 'ok' are required" });
            return;
        }
        bool stale = !ExtensionHub.AddReport(name, component, rev, Flag(body, "ok"), Str(body, "message"));
        await WriteJson(context, 200, new { stale });
    }

    // POST /api/ext/{name}/enable { on, trust? }. Trusting runs code, so it needs serve.configExposed like other config edits.
    private static async Task HandleAppEnable(HttpContext context)
    {
        var name = context.Request.RouteValues["name"]?.ToString() ?? "";
        var body = await ReadBody(context);
        if (ExtensionHub.Find(name) is null) { await WriteJson(context, 404, new { error = "no such extension" }); return; }
        bool on = Flag(body, "on"), trust = Flag(body, "trust");
        if (trust && !ConfigEditingEnabled) { await WriteJson(context, 403, new { error = "Trusting from the web needs sign-in (serve.auth) and serve.configExposed=true" }); return; }
        try
        {
            ExtensionHub.SaveConfig(root =>
            {
                var saved = root.Section("extensions");
                saved.SetListed("disabled", name, !on);
                if (trust) saved.SetListed("trusted", name, true);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            await WriteJson(context, 500, new { error = $"Config.json was not changed: {ex.Message}" });
            return;
        }
        var extensions = App.Config.Extensions;
        if (on) extensions.Disabled.Remove(name);
        else if (!extensions.Disabled.Contains(name)) extensions.Disabled.Add(name);
        if (trust && !extensions.Trusted.Contains(name)) extensions.Trusted.Add(name);
        ExtensionHub.Reload(name);
        await WriteJson(context, 200, ExtensionHub.Find(name)!);
    }

    private static async Task HandleAppLog(HttpContext context)
    {
        var name = context.Request.RouteValues["name"]?.ToString() ?? "";
        if (ExtensionHub.Find(name) is not { } row) { await WriteJson(context, 404, new { error = "no such extension" }); return; }
        var path = Path.Combine(row.Dir, "errors.log");
        await WriteJson(context, 200, new { log = row.Log, errors = File.Exists(path) ? await File.ReadAllTextAsync(path) : "" });
    }

    private static async Task HandleAppFiles(HttpContext context)
    {
        var name = context.Request.RouteValues["name"]?.ToString() ?? "";
        if (ExtensionHub.Find(name) is not { } row) { await WriteJson(context, 404, new { error = "no such extension" }); return; }
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        await WriteJson(context, 200, Directory.EnumerateFiles(row.Dir, "*", options)
            .Select(f => Path.GetRelativePath(row.Dir, f).Replace('\\', '/'))
            .Where(f => !f.Contains("__pycache__") && !f.Contains("node_modules/")).Order(StringComparer.Ordinal).Take(500));
    }

    // GET / PUT /api/ext/{name}/file?path= : read, or overwrite an existing source file.
    private static async Task HandleAppFile(HttpContext context)
    {
        var name = context.Request.RouteValues["name"]?.ToString() ?? "";
        var path = ExtensionHub.Find(name) is { } row ? ExtensionWeb.ResolveInside(row.Dir, context.Request.Query["path"].ToString()) : null;
        if (path is null || new FileInfo(path).Length > 1024 * 1024) { await WriteJson(context, 404, new { error = "not found (or larger than 1 MB)" }); return; }
        if (HttpMethods.IsGet(context.Request.Method))
        {
            context.Response.ContentType = "text/plain; charset=utf-8";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            await context.Response.WriteAsync(await File.ReadAllTextAsync(path));
            return;
        }
        if (ExtensionHub.Find(name)!.Kind != "app" && !ConfigEditingEnabled)
        {
            await WriteJson(context, 403, new { error = "Editing an installed extension needs sign-in (serve.auth) and serve.configExposed=true" });
            return;
        }
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(context.RequestAborted);
        if (text.Length > 1024 * 1024) { await WriteJson(context, 413, new { error = "larger than 1 MB" }); return; }
        await File.WriteAllTextAsync(path, text);
        await WriteJson(context, 200, new { ok = true });
    }
}
