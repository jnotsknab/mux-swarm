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
    private static readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> Waiting = new();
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
                if (Waiting.TryRemove(message.GetProperty("id").GetInt64(), out var waiter))
                    waiter.TrySetResult(message.TryGetProperty("reply", out var reply) ? reply.Clone() : default);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or JsonException) { }
        _socket = new(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var id in Waiting.Keys.ToList()) if (Waiting.TryRemove(id, out var waiter)) waiter.TrySetResult(default);
    }

    /// <summary>Ask the app process in the main serve; <c>default</c> on timeout or when it is not running there.</summary>
    internal static Task<JsonElement> RequestAsync(string name, string method, object? args, TimeSpan timeout, CancellationToken ct) =>
        SendAsync(new { name, method, @params = args, timeoutMs = (long)timeout.TotalMilliseconds }, timeout, ct);

    /// <summary>Open a mini app in the main serve, where the page is, and return its result.</summary>
    internal static async Task<ExtensionHub.AppResult> OpenAsync(string name, CancellationToken ct)
    {
        var reply = await SendAsync(new { name, method = "open" }, TimeSpan.FromSeconds(30), ct);
        return reply.ValueKind == JsonValueKind.Object ? reply.Deserialize<ExtensionHub.AppResult>(Json)! : new(false, "the main process did not answer");
    }

    /// <summary>Run a tool of an app that lives in the main serve.</summary>
    internal static async Task<string> UseAsync(string app, string? tool, JsonElement args, CancellationToken ct)
    {
        var reply = await SendAsync(new { name = app, method = "use", tool, @params = args.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : args }, TimeSpan.FromMinutes(11), ct);
        return reply.ValueKind == JsonValueKind.String ? reply.GetString()! : "FAILED: the main process did not answer";
    }

    private static async Task<JsonElement> SendAsync(object request, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        long id = Interlocked.Increment(ref _ids);
        var waiter = Waiting[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var ws = await _socket.Task.WaitAsync(limit.Token);       // the main serve connects right after this process is ready
            var node = JsonSerializer.SerializeToNode(request, Json)!;
            node["id"] = id;
            await SendLock.WaitAsync(limit.Token);
            try { await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(node), WebSocketMessageType.Text, true, limit.Token); }
            finally { SendLock.Release(); }
            return await waiter.Task.WaitAsync(limit.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException) { return default; }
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
            try
            {
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/api/ext-link"), CancellationToken.None);
                while (await ReadAsync(ws, CancellationToken.None) is { } request)
                    _ = Task.Run(async () =>
                    {
                        object? reply = await AnswerAsync(request);
                        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { id = request.GetProperty("id").GetInt64(), reply }, Json);
                        await gate.WaitAsync();
                        try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None); }
                        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException) { }
                        finally { try { gate.Release(); } catch (ObjectDisposedException) { } }
                    });
            }
            catch (Exception ex) when (ex is WebSocketException or HttpRequestException or JsonException or InvalidOperationException) { }
            await Task.Delay(500);
        }
    }

    internal static async Task<object?> AnswerAsync(JsonElement request)
    {
        string name = request.GetProperty("name").GetString() ?? "", method = request.GetProperty("method").GetString() ?? "";
        if (method == "open") return await ExtensionHub.OpenAsync(name, byUser: false);
        if (method == "use")
            return await AppTools.UseHere(name, request.TryGetProperty("tool", out var t) ? t.GetString() : null,
                request.TryGetProperty("params", out var a) ? a : default, CancellationToken.None);
        if (!Methods.Contains(method) || ExtensionHost.Running.FirstOrDefault(p => p.Name == name && p.IsRunning) is not { } process) return null;
        var timeout = TimeSpan.FromMilliseconds(Math.Clamp(request.GetProperty("timeoutMs").GetInt64(), 100, 3_600_000));
        var reply = await process.RequestAsync(method, request.TryGetProperty("params", out var p) ? p : null, timeout);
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
