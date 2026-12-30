using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using MuxSwarm.Engine.Speech;

namespace MuxSwarm.Tests.Tests;

/// <summary>/api/speech/live (web Live mode): browser socket <-> engine <-> realtime provider, with a scripted agent.</summary>
[Collection("ConsoleState")]   // the live session listens to the process-wide VoiceBridge: notes from parallel tests would land here
public sealed class SpeechLiveRelayTests : IAsyncLifetime
{
    private sealed class FakeAgent : ILiveAgent
    {
        public bool Busy => false;
        public ConcurrentQueue<string> Submitted { get; } = new();
        public string? Submit(string request) { Submitted.Enqueue(request); return null; }
        public void Steer(string request) { }
        public string? RunCommand(string line) => null;
        public event Action<string, string, string>? Answered;
        public void Answer(string goal, string text) => Answered?.Invoke(goal, text, "ok");
    }

    private readonly Func<SpeechConfig, CancellationToken, Task<ISpeechBackend>> _connect = SpeechLiveRelay.Connect;
    private readonly Func<ILiveAgent> _agentFactory = SpeechLiveRelay.Agent;
    private FakeRealtimeServer _provider = null!;
    private WebApplication _app = null!;
    private Uri _relay = null!;
    private readonly FakeAgent _agent = new();

    public async Task InitializeAsync()
    {
        _provider = await FakeRealtimeServer.StartAsync();
        SpeechLiveRelay.Connect = async (cfg, ct) => new RealtimeBackend(await RealtimeSession.ConnectAsync(
            new RealtimeTarget("Fake", RealtimeProtocol.BuildSocketUri(_provider.Endpoint, cfg.Model), "k", new Dictionary<string, string>()), ct));
        SpeechLiveRelay.Agent = () => _agent;
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        _app = b.Build();
        _app.UseWebSockets();
        _app.Map("/api/speech/live", SpeechLiveRelay.Handle);
        await _app.StartAsync();
        _relay = new Uri(_app.Urls.First().Replace("http://", "ws://") + "/api/speech/live");
    }

    public async Task DisposeAsync()
    {
        SpeechLiveRelay.Connect = _connect;
        SpeechLiveRelay.Agent = _agentFactory;
        await _app.StopAsync();
        await _app.DisposeAsync();
        await _provider.DisposeAsync();
    }

    private static async Task<(WebSocketMessageType Type, byte[] Data)> Receive(ClientWebSocket ws, int ms = 10000)
    {
        using var cts = new CancellationTokenSource(ms);
        var buf = new byte[1 << 16];
        using var msg = new MemoryStream();
        WebSocketReceiveResult r;
        do { r = await ws.ReceiveAsync(buf, cts.Token); msg.Write(buf, 0, r.Count); } while (!r.EndOfMessage);
        return (r.MessageType, msg.ToArray());
    }

    private static async Task<byte[]> ReceiveUntil(ClientWebSocket ws, Func<WebSocketMessageType, byte[], bool> match)
    {
        for (int i = 0; i < 50; i++)
        {
            var (t, d) = await Receive(ws);
            if (match(t, d)) return d;
        }
        throw new TimeoutException("frame not seen");
    }

    [Fact]
    public async Task Relay_StreamsAudioBothWays_HandsOffToTheAgent_AndClearsOnBargeIn()
    {
        using var browser = new ClientWebSocket();
        await browser.ConnectAsync(_relay, CancellationToken.None);
        _provider.Expect("session.update");

        // Browser mic -> provider input buffer.
        await browser.SendAsync(new byte[] { 1, 0, 2, 0 }, WebSocketMessageType.Binary, true, CancellationToken.None);
        Assert.Contains(Convert.ToBase64String(new byte[] { 1, 0, 2, 0 }), _provider.Expect("input_audio_buffer.append"));

        // Provider voice -> browser speaker (raw PCM). One second, so it is still "playing" when the user cuts in.
        var second = new byte[48000];
        second[0] = 5; second[47999] = 9;
        await _provider.SendAsync($$"""{"type":"response.output_audio.delta","item_id":"it","delta":"{{Convert.ToBase64String(second)}}"}""");
        var pcm = await ReceiveUntil(browser, (t, _) => t == WebSocketMessageType.Binary);
        Assert.Equal(second, pcm);

        // User talks over it: the browser is told to drop queued audio; the provider gets cancel + truncate.
        await _provider.SendAsync("""{"type":"input_audio_buffer.speech_started"}""");
        await ReceiveUntil(browser, (t, d) => t == WebSocketMessageType.Text && Encoding.UTF8.GetString(d).Contains("\"clear\""));
        _provider.Expect("response.cancel");
        Assert.Contains("\"item_id\":\"it\"", _provider.Expect("conversation.item.truncate"));

        // ask_agent -> agent -> function result back to the provider.
        await _provider.SendAsync("""{"type":"response.function_call_arguments.done","call_id":"c1","name":"ask_agent","arguments":"{\"request\":\"what time is it\",\"confirmed\":true}"}""");
        for (int i = 0; i < 100 && _agent.Submitted.IsEmpty; i++) await Task.Delay(20);
        Assert.Equal("what time is it", Assert.Single(_agent.Submitted));
        _agent.Answer("what time is it", "It is noon.");
        Assert.Contains("It is noon.", _provider.Expect("conversation.item.create"));

        // A second Live socket while one is open is refused.
        using var other = new ClientWebSocket();
        other.Options.CollectHttpResponseDetails = true;
        await Assert.ThrowsAnyAsync<WebSocketException>(() => other.ConnectAsync(_relay, CancellationToken.None));
        Assert.Equal(System.Net.HttpStatusCode.Conflict, other.HttpStatusCode);

        await browser.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
    }

    [Fact]
    public async Task Relay_ProviderUnavailable_SendsErrorAndCloses()
    {
        SpeechLiveRelay.Connect = (_, _) => throw new RealtimeConnectException("Realtime voice is not available from provider 'X' (it has no realtime endpoint).");
        using var browser = new ClientWebSocket();
        await browser.ConnectAsync(_relay, CancellationToken.None);
        var (t, d) = await Receive(browser);
        Assert.Equal(WebSocketMessageType.Text, t);
        var text = Encoding.UTF8.GetString(d);
        Assert.Contains("\"error\"", text);
        Assert.Contains("no realtime endpoint", text);
        var (closeType, _) = await Receive(browser);
        Assert.Equal(WebSocketMessageType.Close, closeType);
    }

    [Theory]
    [InlineData("?aec=0", false)]
    [InlineData("?aec=1", true)]
    [InlineData("", true)]
    public async Task Relay_WithoutEchoCancellation_GatesTheMicWhileMuxSpeaks(string query, bool expectMic)
    {
        using var browser = new ClientWebSocket();
        await browser.ConnectAsync(new Uri(_relay + query), CancellationToken.None);
        _provider.Expect("session.update");
        var second = new byte[48000];
        await _provider.SendAsync($$"""{"type":"response.output_audio.delta","item_id":"it","delta":"{{Convert.ToBase64String(second)}}"}""");
        await ReceiveUntil(browser, (t, _) => t == WebSocketMessageType.Binary);   // Mux is speaking now
        await browser.SendAsync(new byte[] { 7, 0, 7, 0 }, WebSocketMessageType.Binary, true, CancellationToken.None);
        if (expectMic) _provider.Expect("input_audio_buffer.append", 3000);
        else Assert.Throws<TimeoutException>(() => _provider.Expect("input_audio_buffer.append", 500));
        await browser.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
    }

    [Fact]
    public async Task Relay_PlainHttp_Is400()
    {
        using var http = new HttpClient();
        var r = await http.GetAsync(_relay.AbsoluteUri.Replace("ws://", "http://"));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, r.StatusCode);
    }
}
