using System.Collections.Concurrent;
using System.Text.Json;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Speech;
using MuxSwarm.Engine.Voice;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Realtime session settings: semantic turn detection, noise reduction, input transcription, reply cap and reasoning
/// from <c>speech</c>; the fallback that sends the session again without a field the provider rejects; and the user's
/// transcribed words reaching the screen.
/// </summary>
[Collection("ConsoleState")]   // the session subscribes to the process-wide VoiceBridge
public class VoiceSessionSettingsTests
{
    private static JsonElement Session(string json) => JsonDocument.Parse(json).RootElement.GetProperty("session").Clone();
    private static JsonElement Input(JsonElement s) => s.GetProperty("audio").GetProperty("input");

    [Fact]
    public void SessionUpdate_Defaults_AskForEverySetting()
    {
        var s = Session(RealtimeProtocol.SessionUpdate("i", null, new SpeechConfig()));
        var turn = Input(s).GetProperty("turn_detection");
        Assert.Equal("semantic_vad", turn.GetProperty("type").GetString());
        Assert.Equal("medium", turn.GetProperty("eagerness").GetString());
        Assert.True(turn.GetProperty("create_response").GetBoolean());
        Assert.False(turn.TryGetProperty("silence_duration_ms", out _));
        Assert.Equal("near_field", Input(s).GetProperty("noise_reduction").GetProperty("type").GetString());
        Assert.Equal("gpt-4o-mini-transcribe", Input(s).GetProperty("transcription").GetProperty("model").GetString());
        Assert.Equal(1500, s.GetProperty("max_output_tokens").GetInt32());
        Assert.Equal("low", s.GetProperty("reasoning").GetProperty("effort").GetString());
    }

    [Fact]
    public void SessionUpdate_SettingsOff_LeaveThePlainSession()
    {
        var cfg = new SpeechConfig { TurnDetection = "server", NoiseReduction = "off", TranscribeModel = "", MaxReplyTokens = 0, Reasoning = "" };
        var s = Session(RealtimeProtocol.SessionUpdate("i", null, cfg));
        Assert.Equal("server_vad", Input(s).GetProperty("turn_detection").GetProperty("type").GetString());
        Assert.False(Input(s).GetProperty("turn_detection").TryGetProperty("eagerness", out _));
        Assert.False(Input(s).TryGetProperty("noise_reduction", out _));
        Assert.False(Input(s).TryGetProperty("transcription", out _));
        Assert.False(s.TryGetProperty("max_output_tokens", out _));
        Assert.False(s.TryGetProperty("reasoning", out _));
    }

    [Fact]
    public void SessionUpdate_CustomValues_AndDroppedFields()
    {
        var cfg = new SpeechConfig { Eagerness = "LOW", NoiseReduction = "far_field", MaxReplyTokens = 120, Reasoning = "medium" };
        var s = Session(RealtimeProtocol.SessionUpdate("i", null, cfg));
        Assert.Equal("low", Input(s).GetProperty("turn_detection").GetProperty("eagerness").GetString());
        Assert.Equal("far_field", Input(s).GetProperty("noise_reduction").GetProperty("type").GetString());
        Assert.Equal(120, s.GetProperty("max_output_tokens").GetInt32());

        var dropped = new HashSet<string> { RealtimeProtocol.SemanticVadField, RealtimeProtocol.ReasoningField };
        var d = Session(RealtimeProtocol.SessionUpdate("i", null, cfg, dropped));
        Assert.Equal("server_vad", Input(d).GetProperty("turn_detection").GetProperty("type").GetString());
        Assert.False(d.TryGetProperty("reasoning", out _));
        Assert.True(Input(d).TryGetProperty("noise_reduction", out _));   // only the rejected ones go
    }

    [Theory]
    [InlineData("session.audio.input.noise_reduction", null, RealtimeProtocol.NoiseReductionField)]
    [InlineData("session.audio.input.turn_detection.eagerness", null, RealtimeProtocol.SemanticVadField)]
    [InlineData(null, "Invalid value: 'semantic_vad'. Supported values are: 'server_vad'.", RealtimeProtocol.SemanticVadField)]
    [InlineData("session.audio.input.transcription.model", null, RealtimeProtocol.TranscriptionField)]
    [InlineData("session.max_output_tokens", null, RealtimeProtocol.MaxOutputTokensField)]
    [InlineData(null, "Unknown parameter: 'session.reasoning'.", RealtimeProtocol.ReasoningField)]
    [InlineData("session.voice", "bad voice", null)]
    [InlineData(null, null, null)]
    public void RejectedField_ReadsParamThenMessage(string? param, string? message, string? expected) =>
        Assert.Equal(expected, RealtimeProtocol.RejectedField(param, message));

    [Fact]
    public void Config_NewKeys_DefaultAndRoundTrip()
    {
        var cfg = JsonSerializer.Deserialize<AppConfig>("{}")!.Speech;
        Assert.Equal("semantic", cfg.TurnDetection);
        Assert.Equal("medium", cfg.Eagerness);
        Assert.Equal("near_field", cfg.NoiseReduction);
        Assert.Equal("gpt-4o-mini-transcribe", cfg.TranscribeModel);
        Assert.Equal(1500, cfg.MaxReplyTokens);   // audio counts too (~25-30 tokens per second of speech): about a minute
        Assert.Equal("low", cfg.Reasoning);
        var round = JsonSerializer.Deserialize<AppConfig>("""{"speech":{"turnDetection":"server","maxReplyTokens":0,"transcribeModel":""}}""")!.Speech;
        Assert.Equal("server", round.TurnDetection);
        Assert.Equal(0, round.MaxReplyTokens);
        Assert.Equal("", round.TranscribeModel);
    }

    // ------------------------------------------------------------------ over the wire

    private sealed class Agent : ILiveAgent
    {
        public bool Busy => false;
        public string? Submit(string request) => null;
        public void Steer(string request) { }
        public event Action<string, string, string>? Answered { add { } remove { } }
        public string? RunCommand(string line) => null;
    }

    private sealed class Speaker : IAudioOut
    {
        public void Write(string? itemId, byte[] pcm) { }
        public void Clear() { }
        public string? CurrentItemId => null;
        public int PlayedMs => 0;
        public bool IsPlaying(int tailMs = 0) => false;
    }

    private sealed class Rig : IAsyncDisposable
    {
        public FakeRealtimeServer Server = null!;
        public RealtimeBackend Backend = null!;
        public LiveSpeechSession Live = null!;
        public ConcurrentQueue<string> Notices = new();
        private Task _run = Task.CompletedTask;
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(30));

        public static async Task<Rig> StartAsync(SpeechConfig? cfg)
        {
            var r = new Rig { Server = await FakeRealtimeServer.StartAsync() };
            var rt = await RealtimeSession.ConnectAsync(
                new RealtimeTarget("Fake", RealtimeProtocol.BuildSocketUri(r.Server.Endpoint, "m"), null, new Dictionary<string, string>()),
                CancellationToken.None);
            r.Backend = new RealtimeBackend(rt, cfg);
            r.Live = new LiveSpeechSession(r.Backend, new Speaker(), new Agent(), true, n => r.Notices.Enqueue(n), options: cfg ?? new SpeechConfig());
            r._run = r.Live.RunAsync("CodeAgent", null, r._cts.Token);
            return r;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { await _run.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            await Live.DisposeAsync();
            await Server.DisposeAsync();
        }
    }

    private static string Error(string code, string? param, string message) =>
        JsonSerializer.Serialize(new { type = "error", error = new { type = "invalid_request_error", code, param, message } });

    private static async Task Until(Func<bool> cond, int ms = 5000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!cond()) { if (DateTime.UtcNow > end) throw new TimeoutException("condition not met"); await Task.Delay(20); }
    }

    [Fact]
    public async Task RejectedField_SessionIsSentAgainWithoutIt_AndTheUserIsTold()
    {
        await using var r = await Rig.StartAsync(new SpeechConfig());
        var first = Session(r.Server.Expect("session.update"));
        Assert.True(Input(first).TryGetProperty("noise_reduction", out _));

        await r.Server.SendAsync(Error("unknown_parameter", "session.audio.input.noise_reduction", "Unknown parameter: 'session.audio.input.noise_reduction'."));
        var second = Session(r.Server.Expect("session.update"));
        Assert.False(Input(second).TryGetProperty("noise_reduction", out _));
        Assert.Equal("semantic_vad", Input(second).GetProperty("turn_detection").GetProperty("type").GetString());   // the rest stays
        Assert.True(second.TryGetProperty("max_output_tokens", out _));
        await Until(() => r.Notices.Any(n => n.Contains("noise_reduction") && n.Contains("continuing without")));
        Assert.DoesNotContain(r.Notices, n => n.Contains("provider error"));

        await r.Server.SendAsync(Error("invalid_value", "session.audio.input.turn_detection.type", "Invalid value: 'semantic_vad'."));
        var third = Session(r.Server.Expect("session.update"));
        Assert.Equal("server_vad", Input(third).GetProperty("turn_detection").GetProperty("type").GetString());
        Assert.False(Input(third).TryGetProperty("noise_reduction", out _));   // remembered for the session
        Assert.Equal(new[] { RealtimeProtocol.NoiseReductionField, RealtimeProtocol.SemanticVadField }.OrderBy(x => x), r.Backend.Dropped.OrderBy(x => x));
    }

    [Fact]
    public async Task UnnamedRejection_DropsEveryOptionalField_Once()
    {
        await using var r = await Rig.StartAsync(new SpeechConfig());
        r.Server.Expect("session.update");
        await r.Server.SendAsync(Error("invalid_request_error", null, "Invalid session."));
        var plain = Session(r.Server.Expect("session.update"));
        Assert.Equal("server_vad", Input(plain).GetProperty("turn_detection").GetProperty("type").GetString());
        Assert.False(Input(plain).TryGetProperty("transcription", out _));
        Assert.False(plain.TryGetProperty("reasoning", out _));

        // A second rejection with nothing left to drop is an ordinary provider error, not another retry.
        await r.Server.SendAsync(Error("invalid_request_error", null, "Still invalid."));
        await Until(() => r.Notices.Any(n => n.Contains("provider error: Still invalid.")));
        Assert.Throws<TimeoutException>(() => r.Server.Expect("session.update", 300));
    }

    [Fact]
    public async Task AfterTheSessionIsAccepted_ErrorsNeverDropSettings()
    {
        await using var r = await Rig.StartAsync(new SpeechConfig());
        r.Server.Expect("session.update");
        await r.Server.SendAsync("""{"type":"session.updated","session":{}}""");
        await r.Server.SendAsync(Error("unknown_parameter", "session.reasoning", "Unknown parameter: 'session.reasoning'."));
        await Until(() => r.Notices.Any(n => n.Contains("provider error")));
        Assert.Empty(r.Backend.Dropped);
        Assert.Throws<TimeoutException>(() => r.Server.Expect("session.update", 300));
    }

    [Fact]
    public async Task NoConfig_NeverRetries()
    {
        await using var r = await Rig.StartAsync(null);
        var s = Session(r.Server.Expect("session.update"));
        Assert.Equal("server_vad", Input(s).GetProperty("turn_detection").GetProperty("type").GetString());
        await r.Server.SendAsync(Error("unknown_parameter", "session.audio.input.noise_reduction", "Unknown parameter."));
        await Until(() => r.Notices.Any(n => n.Contains("provider error")));
        Assert.Throws<TimeoutException>(() => r.Server.Expect("session.update", 300));
    }

    [Fact]
    public async Task InputTranscription_ShowsWhatTheUserSaid()
    {
        await using var r = await Rig.StartAsync(new SpeechConfig());
        r.Server.Expect("session.update");
        await r.Server.SendAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"u1","transcript":" what time is it "}""");
        await Until(() => r.Notices.Contains("[speech] You: what time is it"));
    }

    [Theory]
    [InlineData("""{"type":"response.done","response":{"status":"incomplete","status_details":{"type":"incomplete","reason":"max_output_tokens"}}}""", true)]
    [InlineData("""{"type":"response.done","response":{"status":"completed"}}""", false)]
    [InlineData("""{"type":"response.done","response":{"status":"cancelled","status_details":{"reason":"turn_detected"}}}""", false)]
    public void Map_ReplyCutAtTheCap_IsReported(string json, bool reported)
    {
        var ev = RealtimeBackend.Map(RealtimeProtocol.Parse(json)!);
        if (!reported) { Assert.Null(ev); return; }
        Assert.Equal(SpeechEventKind.Notice, ev!.Kind);
        Assert.Contains("maxReplyTokens", ev.Text);
    }

    [Fact]
    public async Task ReplyCutAtTheCap_ShowsANotice()
    {
        await using var r = await Rig.StartAsync(new SpeechConfig());
        r.Server.Expect("session.update");
        await r.Server.SendAsync("""{"type":"response.done","response":{"status":"incomplete","status_details":{"type":"incomplete","reason":"max_output_tokens"}}}""");
        await Until(() => r.Notices.Any(n => n.Contains("was cut short")));
    }

    [Fact]
    public void Map_InputTranscription_IsAUserTranscript()
    {
        var ev = RealtimeBackend.Map(RealtimeProtocol.Parse("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"u1","transcript":"hi"}""")!);
        Assert.Equal(SpeechEventKind.UserTranscript, ev!.Kind);
        Assert.Equal("hi", ev.Text);
        Assert.Null(RealtimeBackend.Map(RealtimeProtocol.Parse("""{"type":"conversation.item.input_audio_transcription.completed","transcript":"  "}""")!));
    }
}
