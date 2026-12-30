using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;

namespace MuxSwarm.Engine.Speech;

/// <summary>A realtime connect/protocol failure with a user-facing message.</summary>
internal sealed class RealtimeConnectException(string message) : Exception(message);

/// <summary>Where a realtime socket goes: provider name (for messages), socket URI, bearer key, extra headers, and the
/// environment variable the key came from (so a caller can start a local sidecar that exports it, then re-read it).</summary>
internal sealed record RealtimeTarget(string ProviderName, Uri Uri, string? ApiKey, IReadOnlyDictionary<string, string> Headers,
    string? KeyEnvVar = null);

/// <summary>
/// One OpenAI Realtime protocol WebSocket: connect (with the provider's key and headers), send JSON events
/// (serialized, safe from several threads), and read parsed server events. Transport only: what to do with the
/// events is up to the caller.
/// </summary>
internal sealed class RealtimeSession : IAsyncDisposable
{
    private readonly ClientWebSocket _ws;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private RealtimeSession(ClientWebSocket ws) => _ws = ws;

    /// <summary>True while the socket is open.</summary>
    public bool IsOpen => _ws.State == WebSocketState.Open;

    /// <summary>
    /// Pick the realtime socket: <paramref name="speech"/>.Endpoint when set (its own key env var and headers, no chat
    /// provider needed), else <paramref name="speech"/>.Provider by name (case-insensitive), else the active provider.
    /// Header values get environment variables expanded, the same as chat requests.
    /// </summary>
    public static RealtimeTarget ResolveTarget(SpeechConfig speech, IReadOnlyList<ProviderConfig> providers, ProviderConfig? active)
    {
        ProviderConfig? p;
        if (!string.IsNullOrWhiteSpace(speech.Endpoint))
            p = new ProviderConfig { Name = "speech.endpoint", Endpoint = speech.Endpoint.Trim(), ApiKeyEnvVar = speech.ApiKeyEnvVar, Headers = speech.Headers };
        else if (!string.IsNullOrWhiteSpace(speech.Provider))
        {
            p = providers.FirstOrDefault(x => x.Name.Equals(speech.Provider.Trim(), StringComparison.OrdinalIgnoreCase));
            if (p == null)
                throw new RealtimeConnectException(
                    $"speech.provider '{speech.Provider}' is not in llmProviders. Known: {string.Join(", ", providers.Select(x => x.Name))}.");
        }
        else
        {
            p = active ?? providers.FirstOrDefault(x => x.Enabled)
                ?? throw new RealtimeConnectException("No LLM provider is configured, so there is no realtime endpoint.");
        }

        Uri uri;
        try { uri = RealtimeProtocol.BuildSocketUri(p.Endpoint ?? "", speech.Model); }
        catch (ArgumentException ex) { throw new RealtimeConnectException($"Provider '{p.Name}': {ex.Message}"); }

        string? key = string.IsNullOrWhiteSpace(p.ApiKeyEnvVar) ? null : Environment.GetEnvironmentVariable(p.ApiKeyEnvVar);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (p.Headers != null)
            foreach (var kv in p.Headers) headers[kv.Key] = Common.ExpandEnvVars(kv.Value);
        return new RealtimeTarget(p.Name, uri, string.IsNullOrWhiteSpace(key) ? null : key, headers, p.ApiKeyEnvVar);
    }

    /// <summary>
    /// Open the socket (10 s timeout). An HTTP status on the upgrade (404, 501, 401...) or a network error becomes a
    /// <see cref="RealtimeConnectException"/> whose message names the options for a realtime-capable provider.
    /// </summary>
    public static async Task<RealtimeSession> ConnectAsync(RealtimeTarget target, CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        ws.Options.CollectHttpResponseDetails = true;
        if (target.Uri.IsLoopback) ws.Options.Proxy = null;   // a local sidecar must not go through HTTP(S)_PROXY
        if (target.ApiKey != null) ws.Options.SetRequestHeader("Authorization", "Bearer " + target.ApiKey);
        foreach (var kv in target.Headers) ws.Options.SetRequestHeader(kv.Key, kv.Value);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await ws.ConnectAsync(target.Uri, cts.Token).ConfigureAwait(false);
            return new RealtimeSession(ws);
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            HttpStatusCode? status = ws.HttpStatusCode == 0 ? null : ws.HttpStatusCode;
            string? detail = ex is OperationCanceledException ? "timed out" : (ex.InnerException ?? ex).Message;
            ws.Dispose();
            throw new RealtimeConnectException(RealtimeProtocol.DescribeConnectFailure(target.ProviderName, status, detail));
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    /// <summary>Send one JSON event. Thread-safe; a closed socket is a no-op.</summary>
    public async Task SendAsync(string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_ws.State != WebSocketState.Open) return;
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally { _sendLock.Release(); }
    }

    /// <summary>Read parsed server events until the socket closes or <paramref name="ct"/> fires. Binary frames and
    /// malformed JSON are skipped. Must be called by one reader at a time.</summary>
    public async IAsyncEnumerable<RealtimeEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var buf = new byte[64 * 1024];
        using var msg = new MemoryStream();
        while (_ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            WebSocketReceiveResult r;
            msg.SetLength(0);
            try
            {
                do
                {
                    r = await _ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) yield break;
                    msg.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { yield break; }

            if (r.MessageType != WebSocketMessageType.Text) continue;
            if (RealtimeProtocol.Parse(Encoding.UTF8.GetString(msg.GetBuffer(), 0, (int)msg.Length)) is { } ev)
                yield return ev;
        }
    }

    /// <summary>Close the socket politely (2 s), then release it.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token).ConfigureAwait(false);
            }
        }
        catch { /* already gone */ }
        _ws.Dispose();
        _sendLock.Dispose();
    }
}
