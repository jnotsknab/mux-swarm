using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using MuxSwarm.Engine.Voice;

namespace MuxSwarm.Engine.Speech;

/// <summary>
/// <c>/api/speech/live</c>: the web UI's Live mode. The browser sends mic audio (binary frames, PCM16 24 kHz mono,
/// echo-cancelled by the browser when it can; <c>?aec=1</c> says it did) and gets the voice reply back the same way; text frames carry
/// <c>{"type":"status"|"transcript"|"clear"|"duck"|"error"}</c> (<c>duck</c> has <c>on</c>: lower the reply's volume
/// while the user may be interrupting). The engine holds the provider socket (no key reaches the
/// browser) and runs the same <see cref="LiveSpeechSession"/> as the terminal, handing requests to the lead agent.
/// Behind the serve auth gate like every <c>/api</c> route. One live session at a time.
/// </summary>
internal static class SpeechLiveRelay
{
    private static int _active;

    /// <summary>Opens the provider session; tests replace it.</summary>
    internal static Func<SpeechConfig, CancellationToken, Task<ISpeechBackend>> Connect = async (cfg, ct) =>
        (await SpeechCommand.OpenBackendAsync(cfg, ct)).Backend;

    /// <summary>The agent requests go to; tests replace it.</summary>
    internal static Func<ILiveAgent> Agent = () => new SpeechCommand.LeadAgent();

    /// <summary>Handle one browser socket.</summary>
    internal static async Task Handle(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0) { ctx.Response.StatusCode = 409; return; }
        try
        {
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            // The page reports whether the browser really applied echo cancellation to the mic (?aec=1 / ?aec=0); a client
            // that does not say is taken at its word that it cancels echo (the browser default).
            bool aec = ctx.Request.Query["aec"] != "0";
            await RunAsync(ws, App.Config.Speech ?? new SpeechConfig(), ctx.RequestAborted, aec);
        }
        finally { Interlocked.Exchange(ref _active, 0); }
    }

    /// <param name="echoCancelled">The browser applied echo cancellation to the mic: the session runs duplex (unless
    /// <c>speech.duplex</c> says otherwise); without it the mic is gated while Mux speaks.</param>
    internal static async Task RunAsync(WebSocket ws, SpeechConfig cfg, CancellationToken aborted, bool echoCancelled = true)
    {
        var sendLock = new SemaphoreSlim(1, 1);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        async Task Send(ReadOnlyMemory<byte> data, WebSocketMessageType type)
        {
            await sendLock.WaitAsync(CancellationToken.None);
            try { if (ws.State == WebSocketState.Open) await ws.SendAsync(data, type, true, CancellationToken.None); }
            catch { }
            finally { sendLock.Release(); }
        }
        Task SendJson(object o) => Send(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(o)), WebSocketMessageType.Text);

        ISpeechBackend rt;
        try { rt = await Connect(cfg, cts.Token); }
        catch (Exception ex) when (ex is RealtimeConnectException or OperationCanceledException)
        {
            await SendJson(new { type = "error", message = ex.Message });
            await CloseAsync(ws);
            return;
        }

        var agent = Agent();
        var speaker = new BrowserSpeaker((pcm) => Send(pcm, WebSocketMessageType.Binary), () => SendJson(new { type = "clear" }),
            on => SendJson(new { type = "duck", on }));
        await using (var live = new LiveSpeechSession(rt, speaker, agent, duplex: cfg.DuplexFor(echoCancelled),
                         notice: n => _ = SendJson(new { type = "transcript", text = n }),
                         onState: s => _ = SendJson(new { type = "status", state = s.ToString().ToLowerInvariant() }),
                         options: cfg))
        {
            var run = live.RunAsync(SingleAgentOrchestrator.LeadName, cfg.Voice, cts.Token);
            var buf = new byte[64 * 1024];
            try
            {
                while (ws.State == WebSocketState.Open && !cts.IsCancellationRequested && !run.IsCompleted)
                {
                    var r = await ws.ReceiveAsync(buf, cts.Token);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    if (r.MessageType == WebSocketMessageType.Binary && r.Count > 0) live.OnMicPcm(buf, r.Count & ~1);
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
            cts.Cancel();
            try { await run; } catch { }
        }
        (agent as IDisposable)?.Dispose();
        await CloseAsync(ws);
    }

    private static async Task CloseAsync(WebSocket ws)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var t = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", t.Token);
            }
        }
        catch { }
    }

    /// <summary>Speaker that forwards PCM to the browser, which plays it. Barge-in tells the browser to clear its queue.
    /// With the browser's echo cancellation on, the mic is never gated (the session runs duplex).</summary>
    private sealed class BrowserSpeaker(Func<byte[], Task> send, Func<Task> clear, Func<bool, Task> duck) : IAudioOut
    {
        private readonly PlaybackClock _clock = new(SpeechAudio.SampleRate);
        private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
        private readonly object _gate = new();

        public void Write(string? itemId, byte[] pcm)
        {
            lock (_gate) _clock.Wrote(itemId, pcm.Length, _sw.ElapsedMilliseconds);
            _ = send(pcm);
        }

        public void Clear()
        {
            lock (_gate) _clock.Clear(_sw.ElapsedMilliseconds);
            _ = clear();
        }

        public void Duck(bool on) => _ = duck(on);

        public string? CurrentItemId { get { lock (_gate) return _clock.ItemId; } }
        public int PlayedMs { get { lock (_gate) return _clock.PlayedMs(_sw.ElapsedMilliseconds); } }
        public bool IsPlaying(int tailMs = 0) { lock (_gate) return _clock.IsPlaying(_sw.ElapsedMilliseconds, tailMs); }
    }
}
