using MuxSwarm.Engine;
using MuxSwarm.Engine.Speech;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// The speech backend seam: a direct <c>speech.endpoint</c> works with no chat provider at all (no lock-in), and the
/// OpenAI Realtime events map onto backend-neutral events the session understands.
/// </summary>
[Collection("ConsoleState")]
public sealed class SpeechBackendTests
{
    [Fact]
    public async Task DirectEndpoint_ConnectsWithoutAnyChatProvider_UsingItsOwnKeyAndHeaders()
    {
        await using var srv = await FakeRealtimeServer.StartAsync();
        var saved = (App.Config, App.ActiveProvider, Environment.GetEnvironmentVariable("MUX_TEST_VOICE_KEY"));
        try
        {
            App.Config = new AppConfig();          // no llmProviders at all
            App.ActiveProvider = null;
            Environment.SetEnvironmentVariable("MUX_TEST_VOICE_KEY", "voice-key");
            var cfg = new SpeechConfig
            {
                Model = "local-voice", Endpoint = srv.Endpoint, ApiKeyEnvVar = "MUX_TEST_VOICE_KEY",
                Headers = new() { ["x-voice"] = "on" },
            };
            var (backend, name) = await SpeechCommand.OpenBackendAsync(cfg, CancellationToken.None);
            await using (backend)
            {
                await srv.WaitConnectedAsync();
                Assert.Equal("speech.endpoint", name);
                Assert.Equal("Bearer voice-key", srv.Headers!["Authorization"].ToString());
                Assert.Equal("on", srv.Headers!["x-voice"].ToString());
                Assert.Contains("model=local-voice", srv.Query);
            }
        }
        finally
        {
            (App.Config, App.ActiveProvider) = (saved.Item1, saved.Item2);
            Environment.SetEnvironmentVariable("MUX_TEST_VOICE_KEY", saved.Item3);
        }
    }

    [Fact]
    public void DirectEndpoint_WinsOverProvider()
    {
        var providers = new List<ProviderConfig> { new() { Name = "chat", Endpoint = "https://chat.example/v1" } };
        var t = RealtimeSession.ResolveTarget(new SpeechConfig { Endpoint = "http://127.0.0.1:8080/v1", Provider = "chat", Model = "m" }, providers, providers[0]);
        Assert.Equal("ws://127.0.0.1:8080/v1/realtime?model=m", t.Uri.ToString());
        Assert.Null(t.ApiKey);   // no key env var = no auth header (local servers)
    }

    [Theory]
    [InlineData("""{"type":"response.output_audio.delta","delta":"AAA=","item_id":"i1"}""", "AudioDelta")]
    [InlineData("""{"type":"input_audio_buffer.speech_started"}""", "SpeechStarted")]
    [InlineData("""{"type":"input_audio_buffer.speech_stopped"}""", "SpeechStopped")]
    [InlineData("""{"type":"response.output_audio_transcript.done","transcript":"hi"}""", "ReplyTranscript")]
    [InlineData("""{"type":"response.function_call_arguments.done","call_id":"c","name":"ask_agent","arguments":"{}"}""", "ToolCall")]
    [InlineData("""{"type":"error","error":{"message":"bad","code":"x"}}""", "Error")]
    public void RealtimeEvents_MapToBackendEvents(string json, string kind)
    {
        Assert.Equal(kind, RealtimeBackend.Map(RealtimeProtocol.Parse(json)!)!.Kind.ToString());
    }

    [Theory]
    [InlineData("""{"type":"error","error":{"message":"none","code":"response_cancel_not_active"}}""")]
    [InlineData("""{"type":"response.created"}""")]
    public void RoutineOrUnusedEvents_AreDropped(string json)
    {
        Assert.Null(RealtimeBackend.Map(RealtimeProtocol.Parse(json)!));
    }
}
