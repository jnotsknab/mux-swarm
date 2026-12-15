using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Loopback stand-in for an OpenAI Realtime endpoint: accepts <c>/v1/realtime</c> sockets (anything else 404),
/// records the upgrade headers and every client event, and lets a test push server events.
/// </summary>
internal sealed class FakeRealtimeServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private WebSocket? _ws;
    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Client events in arrival order (raw JSON).</summary>
    public BlockingCollection<string> Received { get; } = new();
    /// <summary>Headers and query of the accepted upgrade.</summary>
    public IHeaderDictionary? Headers { get; private set; }
    public string? Query { get; private set; }
    /// <summary>Base endpoint to put in a provider config (<c>http://127.0.0.1:port/v1</c>).</summary>
    public string Endpoint { get; }

    private FakeRealtimeServer(WebApplication app, string endpoint) { _app = app; Endpoint = endpoint; }

    public static async Task<FakeRealtimeServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        FakeRealtimeServer? self = null;
        app.UseWebSockets();
        app.Map("/v1/realtime", async ctx =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
            self!.Headers = ctx.Request.Headers;
            self.Query = ctx.Request.QueryString.Value;
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            self._ws = ws;
            self._connected.TrySetResult();
            var buf = new byte[1 << 20];
            try
            {
                while (ws.State == WebSocketState.Open)
                {
                    using var ms = new MemoryStream();
                    WebSocketReceiveResult r;
                    do
                    {
                        r = await ws.ReceiveAsync(buf, CancellationToken.None);
                        if (r.MessageType == WebSocketMessageType.Close) goto closed;
                        ms.Write(buf, 0, r.Count);
                    } while (!r.EndOfMessage);
                    self.Received.Add(Encoding.UTF8.GetString(ms.ToArray()));
                }
            closed:;
            }
            catch (WebSocketException) { }
            self._done.TrySetResult();
        });
        await app.StartAsync();
        self = new FakeRealtimeServer(app, app.Urls.First().TrimEnd('/') + "/v1");
        return self;
    }

    public Task WaitConnectedAsync() => _connected.Task.WaitAsync(TimeSpan.FromSeconds(10));

    /// <summary>Push one server event (raw JSON) to the connected client.</summary>
    public async Task SendAsync(string json)
    {
        await WaitConnectedAsync();
        await _ws!.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
    }

    /// <summary>Next client event whose type matches, within the timeout (skips others).</summary>
    public string Expect(string type, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero || !Received.TryTake(out var msg, left))
                throw new TimeoutException($"no '{type}' event from the client");
            if (msg.Contains($"\"type\":\"{type}\"", StringComparison.Ordinal)) return msg;
        }
    }

    public async Task CloseAsync()
    {
        if (_ws is { State: WebSocketState.Open })
            // CloseOutputAsync: the handler loop already has a receive pending, so a full CloseAsync would collide with it.
            try { await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
