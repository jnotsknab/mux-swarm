using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace MuxSwarm.Engine.Extensions;

/// <summary>
/// One owner per app: the web page talks to the app processes of the main serve, so a thread (its own Mux process)
/// must use those too instead of starting a second copy that works on other data. The main serve opens one loopback
/// WebSocket to each thread child; the child sends its requests over it and gets the answers back.
/// </summary>
internal static class ExtensionLink
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly string[] Methods = ["tool/call", "command/run", "ui/event"];

    // ---- in the thread child ------------------------------------------------------------------------
    private sealed record Call(TaskCompletionSource<JsonElement> Reply, Action<string>? Output);
    private static readonly TimeSpan ConnectWait = TimeSpan.FromSeconds(15);
    private static readonly ConcurrentDictionary<long, Call> Waiting = new();
    private static readonly SemaphoreSlim SendLock = new(1);
    private static TaskCompletionSource<WebSocket> _socket = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static long _ids;

    /// <summary>The child's end: accepts the main serve's connection and hands out its answers.</summary>
    internal static async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
        using var ws = await context.WebSockets.AcceptWebSocketAsync();
        var mine = _socket;
        mine.TrySetResult(ws);
        try
        {
            while (await ReadAsync(ws, context.RequestAborted) is { } message)
            {
                long id = message.GetProperty("id").GetInt64();
                if (message.TryGetProperty("output", out var text))
                {
                    if (Waiting.TryGetValue(id, out var running)) running.Output?.Invoke(text.GetString() ?? "");
                }
                else if (Waiting.TryRemove(id, out var call))
                    call.Reply.TrySetResult(message.TryGetProperty("reply", out var reply) ? reply.Clone() : default);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or JsonException) { }
        _socket = new(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var id in Waiting.Keys.ToList()) if (Waiting.TryRemove(id, out var call)) call.Reply.TrySetResult(default);
    }

    /// <summary>Ask the app process in the main serve; <c>default</c> on timeout or when it is not running there.</summary>
    internal static Task<JsonElement> RequestAsync(string name, string method, object? args, TimeSpan timeout, CancellationToken ct, Action<string>? output = null) =>
        SendAsync(new { name, method, @params = args, timeoutMs = (long)timeout.TotalMilliseconds }, timeout, ct, output);

    /// <summary>Open a mini app in the main serve, where the page is, and return its result.</summary>
    internal static async Task<ExtensionHub.AppResult> OpenAsync(string name, CancellationToken ct)
    {
        var reply = await SendAsync(new { name, method = "open" }, TimeSpan.FromSeconds(30), ct);
        return reply.ValueKind == JsonValueKind.Object ? reply.Deserialize<ExtensionHub.AppResult>(Json)! : new(false, "the main process did not answer");
    }

    /// <summary>Update a ready-made app in the main serve, which runs it.</summary>
    internal static async Task<ExtensionHub.AppResult> UpdateAsync(string name, CancellationToken ct)
    {
        var reply = await SendAsync(new { name, method = "update" }, TimeSpan.FromSeconds(60), ct);
        return reply.ValueKind == JsonValueKind.Object ? reply.Deserialize<ExtensionHub.AppResult>(Json)! : new(false, "the main process did not answer");
    }

    /// <summary>Run a tool of an app that lives in the main serve.</summary>
    internal static async Task<string> UseAsync(string app, string? tool, JsonElement args, CancellationToken ct)
    {
        var reply = await SendAsync(new { name = app, method = "use", tool, @params = args.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : args }, TimeSpan.FromMinutes(11), ct);
        return reply.ValueKind == JsonValueKind.String ? reply.GetString()! : "FAILED: the main process did not answer";
    }

    private static async Task<JsonElement> SendAsync(object request, TimeSpan timeout, CancellationToken ct, Action<string>? output = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        long id = Interlocked.Increment(ref _ids);
        var waiter = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        Waiting[id] = new(waiter, output);
        WebSocket? ws = null;
        async Task Send(byte[] bytes, CancellationToken stop)
        {
            await SendLock.WaitAsync(stop);
            try { await ws!.SendAsync(bytes, WebSocketMessageType.Text, true, stop); }
            finally { SendLock.Release(); }
        }
        try
        {
            ws = await _socket.Task.WaitAsync(ConnectWait, limit.Token);   // the main serve connects right after this process is ready
            var node = JsonSerializer.SerializeToNode(request, Json)!;
            node["id"] = id;
            await Send(JsonSerializer.SerializeToUtf8Bytes(node), CancellationToken.None);   // cancelling a send would end the connection for every call
            return await waiter.Task.WaitAsync(limit.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or WebSocketException or ObjectDisposedException)
        {
            // Stopped by the user: the app's work ends too.
            if (ws is not null && ct.IsCancellationRequested)
                try { await Send(JsonSerializer.SerializeToUtf8Bytes(new { id, method = "cancel" }), CancellationToken.None); }
                catch (Exception e) when (e is WebSocketException or ObjectDisposedException) { }
            return default;
        }
        finally { Waiting.TryRemove(id, out _); }
    }

    // ---- in the main serve --------------------------------------------------------------------------

    /// <summary>Answer a thread's requests until it ends. <paramref name="alive"/> says whether it still runs.</summary>
    internal static async Task ServeAsync(int port, string token, Func<bool> alive)
    {
        while (alive())
        {
            using var ws = new ClientWebSocket();
            ws.Options.Proxy = null;
            if (token.Length > 0) ws.Options.SetRequestHeader("Authorization", "Bearer " + token);
            using var gate = new SemaphoreSlim(1);
            var running = new ConcurrentDictionary<long, CancellationTokenSource>();
            async Task Send(object message)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
                try
                {
                    await gate.WaitAsync();
                    try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None); }
                    finally { gate.Release(); }
                }
                catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException) { }
            }
            try
            {
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/api/ext-link"), CancellationToken.None);
                while (await ReadAsync(ws, CancellationToken.None) is { } request)
                {
                    long id = request.GetProperty("id").GetInt64();
                    if (request.GetProperty("method").GetString() == "cancel") { if (running.TryGetValue(id, out var call)) call.Cancel(); continue; }
                    var stop = running[id] = new CancellationTokenSource();
                    _ = Task.Run(async () =>
                    {
                        object? reply = null;
                        try { reply = await AnswerAsync(request, stop.Token, text => _ = Send(new { id, output = text })); }
                        catch (Exception ex) { MuxConsole.WriteMuted($"App request from a thread: {ex.Message}"); }
                        running.TryRemove(id, out _);
                        await Send(new { id, reply });
                    });
                }
            }
            catch (Exception ex) when (ex is WebSocketException or HttpRequestException or JsonException or InvalidOperationException) { }
            foreach (var call in running.Values) call.Cancel();       // the thread is gone: nobody waits for these
            await Task.Delay(500);
        }
    }

    internal static async Task<object?> AnswerAsync(JsonElement request, CancellationToken ct = default, Action<string>? output = null)
    {
        string name = request.GetProperty("name").GetString() ?? "", method = request.GetProperty("method").GetString() ?? "";
        if (method == "open") return await ExtensionGallery.OpenForAgentAsync(name, ct);
        if (method == "update") return await ExtensionGallery.UpdateAsync(name, ct);
        if (method == "use")
            return await AppTools.UseHere(name, request.TryGetProperty("tool", out var t) ? t.GetString() : null,
                request.TryGetProperty("params", out var a) ? a : default, ct);
        if (!Methods.Contains(method) || ExtensionHost.Running.FirstOrDefault(p => p.Name == name && p.IsRunning) is not { } process) return null;
        var timeout = TimeSpan.FromMilliseconds(Math.Clamp(request.GetProperty("timeoutMs").GetInt64(), 100, 3_600_000));
        if (method == "command/run") process.CommandOutput = output;
        JsonElement reply;
        try { reply = await process.RequestAsync(method, request.TryGetProperty("params", out var p) ? p : null, timeout, ct); }
        finally { if (method == "command/run") process.CommandOutput = null; }
        return reply.ValueKind == JsonValueKind.Undefined ? null : reply;
    }

    private static async Task<JsonElement?> ReadAsync(WebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[32 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var part = await ws.ReceiveAsync(buffer, ct);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, part.Count);
            if (!part.EndOfMessage) continue;
            using var doc = JsonDocument.Parse(message.ToArray());
            return doc.RootElement.Clone();
        }
    }
}
