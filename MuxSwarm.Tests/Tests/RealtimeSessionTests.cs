using MuxSwarm.Engine;
using MuxSwarm.Engine.Speech;

namespace MuxSwarm.Tests.Tests;

/// <summary>RealtimeSession against a loopback fake realtime server: auth/header passing, events both ways, failures.</summary>
public class RealtimeSessionTests
{
    private static RealtimeTarget Target(FakeRealtimeServer srv, string model = "gpt-realtime-2.1", string? key = "secret-key",
        Dictionary<string, string>? headers = null) =>
        new("Fake", RealtimeProtocol.BuildSocketUri(srv.Endpoint, model), key, headers ?? new());

    [Fact]
    public async Task Connect_SendsBearerHeadersAndModel()
    {
        await using var srv = await FakeRealtimeServer.StartAsync();
        await using var s = await RealtimeSession.ConnectAsync(Target(srv, headers: new() { ["api-key"] = "az" }), CancellationToken.None);
        await srv.WaitConnectedAsync();
        Assert.True(s.IsOpen);
        Assert.Equal("Bearer secret-key", srv.Headers!["Authorization"].ToString());
        Assert.Equal("az", srv.Headers!["api-key"].ToString());
        Assert.Equal("?model=gpt-realtime-2.1", srv.Query);
    }

    [Fact]
    public async Task SendAndRead_RoundTripsEvents()
    {
        await using var srv = await FakeRealtimeServer.StartAsync();
        await using var s = await RealtimeSession.ConnectAsync(Target(srv), CancellationToken.None);
        await s.SendAsync(RealtimeProtocol.SessionUpdate("hi", "marin"), CancellationToken.None);
        Assert.Contains("\"instructions\":\"hi\"", srv.Expect("session.update"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var seen = new List<RealtimeEvent>();
        var reader = Task.Run(async () =>
        {
            await foreach (var ev in s.ReadEventsAsync(cts.Token)) { seen.Add(ev); if (ev.Type == "response.done") break; }
        });
        await srv.SendAsync("""{"type":"session.updated","session":{}}""");
        await srv.SendAsync("""{"type":"response.output_audio.delta","item_id":"a","delta":"AQI="}""");
        await srv.SendAsync("{garbage");
        await srv.SendAsync("""{"type":"response.done"}""");
        await reader;
        Assert.Equal(["session.updated", "response.output_audio.delta", "response.done"], seen.Select(e => e.Type).ToArray());
        Assert.Equal(new byte[] { 1, 2 }, seen[1].Audio);
    }

    [Fact]
    public async Task Read_EndsWhenServerCloses()
    {
        await using var srv = await FakeRealtimeServer.StartAsync();
        await using var s = await RealtimeSession.ConnectAsync(Target(srv), CancellationToken.None);
        await srv.WaitConnectedAsync();
        var reader = Task.Run(async () => { int n = 0; await foreach (var _ in s.ReadEventsAsync(CancellationToken.None)) n++; return n; });
        await srv.CloseAsync();
        Assert.Equal(0, await reader.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Connect_404_GivesProviderOptionsMessage()
    {
        await using var srv = await FakeRealtimeServer.StartAsync();
        // A provider whose endpoint has no realtime route (path outside /v1/realtime answers 404).
        var t = new RealtimeTarget("OldProxy", RealtimeProtocol.BuildSocketUri(srv.Endpoint.Replace("/v1", "/nope"), "m"), null, new Dictionary<string, string>());
        var ex = await Assert.ThrowsAsync<RealtimeConnectException>(() => RealtimeSession.ConnectAsync(t, CancellationToken.None));
        Assert.Contains("'OldProxy'", ex.Message);
        Assert.Contains("no realtime endpoint", ex.Message);
        Assert.Contains("/proxy update", ex.Message);
    }

    [Fact]
    public async Task Connect_NothingListening_FailsWithMessage()
    {
        int port;
        using (var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)) { l.Start(); port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop(); }
        var t = new RealtimeTarget("Down", RealtimeProtocol.BuildSocketUri($"http://127.0.0.1:{port}/v1", "m"), null, new Dictionary<string, string>());
        var ex = await Assert.ThrowsAsync<RealtimeConnectException>(() => RealtimeSession.ConnectAsync(t, CancellationToken.None));
        Assert.Contains("'Down'", ex.Message);
        Assert.Contains("speech.provider", ex.Message);
    }
}
