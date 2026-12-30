using System.Net;
using System.Text.Json;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Speech;

namespace MuxSwarm.Tests.Tests;

/// <summary>Realtime protocol builders/parser, socket URI mapping, provider resolution and the speech config defaults.</summary>
public class RealtimeProtocolTests
{
    [Theory]
    [InlineData("http://127.0.0.1:49317/v1", "gpt-realtime-2.1", "ws://127.0.0.1:49317/v1/realtime?model=gpt-realtime-2.1")]
    [InlineData("https://api.openai.com/v1/", "gpt-realtime", "wss://api.openai.com/v1/realtime?model=gpt-realtime")]
    [InlineData("https://api.x.ai/v1", "grok-voice-latest", "wss://api.x.ai/v1/realtime?model=grok-voice-latest")]
    [InlineData("https://res.openai.azure.com/openai/v1", "my-deploy", "wss://res.openai.azure.com/openai/v1/realtime?model=my-deploy")]
    [InlineData("http://localhost:8080/v1/chat/completions", "m", "ws://localhost:8080/v1/realtime?model=m")]
    [InlineData("https://host/v1/responses", "m", "wss://host/v1/realtime?model=m")]
    [InlineData("https://host/v1/realtime", "m", "wss://host/v1/realtime?model=m")]
    [InlineData("https://host", "a b", "wss://host/realtime?model=a%20b")]
    public void BuildSocketUri_MapsEndpoints(string endpoint, string model, string expected)
    {
        Assert.Equal(expected, RealtimeProtocol.BuildSocketUri(endpoint, model).AbsoluteUri);
    }

    [Theory]
    [InlineData("", "m")]
    [InlineData("not a url", "m")]
    [InlineData("ftp://host/v1", "m")]
    [InlineData("https://host/v1", " ")]
    public void BuildSocketUri_RejectsBadInput(string endpoint, string model)
    {
        Assert.Throws<ArgumentException>(() => RealtimeProtocol.BuildSocketUri(endpoint, model));
    }

    [Fact]
    public void SessionUpdate_HasAudioVadToolAndVoice()
    {
        using var doc = JsonDocument.Parse(RealtimeProtocol.SessionUpdate("be brief", "marin"));
        var r = doc.RootElement;
        Assert.Equal("session.update", r.GetProperty("type").GetString());
        var s = r.GetProperty("session");
        Assert.Equal("realtime", s.GetProperty("type").GetString());
        Assert.Equal("be brief", s.GetProperty("instructions").GetString());
        var audio = s.GetProperty("audio");
        Assert.Equal("audio/pcm", audio.GetProperty("input").GetProperty("format").GetProperty("type").GetString());
        Assert.Equal(24000, audio.GetProperty("input").GetProperty("format").GetProperty("rate").GetInt32());
        Assert.Equal(24000, audio.GetProperty("output").GetProperty("format").GetProperty("rate").GetInt32());
        Assert.Equal("marin", audio.GetProperty("output").GetProperty("voice").GetString());
        var vad = audio.GetProperty("input").GetProperty("turn_detection");
        Assert.Equal("server_vad", vad.GetProperty("type").GetString());
        Assert.True(vad.GetProperty("interrupt_response").GetBoolean());
        Assert.True(vad.GetProperty("create_response").GetBoolean());
        var tool = s.GetProperty("tools")[0];
        Assert.Equal("function", tool.GetProperty("type").GetString());
        Assert.Equal(RealtimeProtocol.AskAgentTool, tool.GetProperty("name").GetString());
        Assert.Equal("request", tool.GetProperty("parameters").GetProperty("required")[0].GetString());
    }

    [Fact]
    public void SessionUpdate_NoVoice_OmitsVoice()
    {
        using var doc = JsonDocument.Parse(RealtimeProtocol.SessionUpdate("x", " "));
        Assert.False(doc.RootElement.GetProperty("session").GetProperty("audio").GetProperty("output").TryGetProperty("voice", out _));
    }

    [Fact]
    public void ClientEvents_HaveExpectedShapes()
    {
        using (var d = JsonDocument.Parse(RealtimeProtocol.AppendAudio(new byte[] { 1, 2, 3, 4 })))
        {
            Assert.Equal("input_audio_buffer.append", d.RootElement.GetProperty("type").GetString());
            Assert.Equal(Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }), d.RootElement.GetProperty("audio").GetString());
        }
        using (var d = JsonDocument.Parse(RealtimeProtocol.FunctionOutput("call_1", "done")))
        {
            var item = d.RootElement.GetProperty("item");
            Assert.Equal("function_call_output", item.GetProperty("type").GetString());
            Assert.Equal("call_1", item.GetProperty("call_id").GetString());
            Assert.Equal("done", item.GetProperty("output").GetString());
        }
        using (var d = JsonDocument.Parse(RealtimeProtocol.Truncate("item_9", -5)))
        {
            Assert.Equal("conversation.item.truncate", d.RootElement.GetProperty("type").GetString());
            Assert.Equal("item_9", d.RootElement.GetProperty("item_id").GetString());
            Assert.Equal(0, d.RootElement.GetProperty("audio_end_ms").GetInt32());
        }
        using (var d = JsonDocument.Parse(RealtimeProtocol.UserText("hi")))
            Assert.Equal("hi", d.RootElement.GetProperty("item").GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("""{"type":"response.create"}""", RealtimeProtocol.ResponseCreate());
        Assert.Equal("""{"type":"response.cancel"}""", RealtimeProtocol.ResponseCancel());
    }

    [Fact]
    public void Parse_AudioDelta_DecodesPcm()
    {
        var ev = RealtimeProtocol.Parse("""{"type":"response.output_audio.delta","item_id":"it","delta":"AQIDBA=="}""");
        Assert.NotNull(ev);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, ev!.Audio);
        Assert.Equal("it", ev.ItemId);
    }

    [Fact]
    public void Parse_FunctionCallDone_KeepsCall()
    {
        var ev = RealtimeProtocol.Parse("""{"type":"response.function_call_arguments.done","call_id":"c1","name":"ask_agent","arguments":"{\"request\":\"list files\"}"}""");
        Assert.Equal("c1", ev!.CallId);
        Assert.Equal("ask_agent", ev.Name);
        Assert.Equal("list files", RealtimeProtocol.AskAgentRequest(ev.Arguments));
    }

    [Fact]
    public void Parse_ErrorAndTranscriptsAndUnknown()
    {
        var err = RealtimeProtocol.Parse("""{"type":"error","error":{"code":"bad","message":"nope"}}""");
        Assert.Equal("nope", err!.ErrorMessage);
        Assert.Equal("bad", err.ErrorCode);
        Assert.Equal("hel", RealtimeProtocol.Parse("""{"type":"response.output_audio_transcript.delta","delta":"hel"}""")!.Text);
        Assert.Equal("you said", RealtimeProtocol.Parse("""{"type":"conversation.item.input_audio_transcription.completed","transcript":"you said"}""")!.Text);
        Assert.Equal("session.created", RealtimeProtocol.Parse("""{"type":"session.created","session":{}}""")!.Type);
        Assert.Null(RealtimeProtocol.Parse("{not json"));
        Assert.Null(RealtimeProtocol.Parse("""{"type":"response.output_audio.delta","delta":"%%%"}"""));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("plain words", "plain words")]
    [InlineData("{\"request\":\"  do it \"}", "do it")]
    [InlineData("{\"other\":1}", "{\"other\":1}")]
    public void AskAgentRequest_ReadsRequestArgument(string? args, string expected)
    {
        Assert.Equal(expected, RealtimeProtocol.AskAgentRequest(args));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "no realtime endpoint")]
    [InlineData(HttpStatusCode.NotImplemented, "no realtime endpoint")]
    [InlineData(HttpStatusCode.Unauthorized, "key was rejected")]
    [InlineData(HttpStatusCode.BadGateway, "HTTP 502")]
    public void DescribeConnectFailure_NamesOptions(HttpStatusCode status, string why)
    {
        var msg = RealtimeProtocol.DescribeConnectFailure("prov", status, null);
        Assert.Contains("'prov'", msg);
        Assert.Contains(why, msg);
        Assert.Contains("speech.endpoint", msg);   // any compatible server, not one vendor
        Assert.Contains("speech.provider", msg);
        Assert.Contains("llama-server", msg);
    }

    [Fact]
    public void SpeechConfig_AbsentBlock_UsesDefaults()
    {
        var cfg = JsonSerializer.Deserialize<AppConfig>("{}")!;
        Assert.Equal("live", cfg.Speech.Mode);
        Assert.Equal("gpt-realtime-2.1", cfg.Speech.Model);
        Assert.Equal("", cfg.Speech.Voice);
        Assert.Equal("", cfg.Speech.Provider);
        Assert.Null(cfg.Speech.Duplex);   // auto: duplex only where echo cancellation is on
        Assert.False(cfg.Speech.DuplexFor(echoCancelled: false));   // the terminal's raw mic: half-duplex, no self-interrupts
        Assert.True(cfg.Speech.DuplexFor(echoCancelled: true));     // the browser's echo-cancelled mic: barge-in works
        Assert.True(new SpeechConfig { Duplex = true }.DuplexFor(echoCancelled: false));    // forced duplex (headphones)
        Assert.False(new SpeechConfig { Duplex = false }.DuplexFor(echoCancelled: true));
        Assert.Equal(1200, cfg.Speech.Local.EndOfTurnMs);   // a normal pause mid-sentence does not end the turn
        var round = JsonSerializer.Deserialize<AppConfig>("""{"speech":{"model":"grok-voice-latest","duplex":false}}""")!;
        Assert.Equal("grok-voice-latest", round.Speech.Model);
        Assert.False(round.Speech.Duplex!.Value);
        Assert.Equal("live", round.Speech.Mode);
    }

    [Fact]
    public void ResolveTarget_PicksNamedProviderAndHeaders()
    {
        Environment.SetEnvironmentVariable("MUX_TEST_RT_KEY", "k-123");
        Environment.SetEnvironmentVariable("MUX_TEST_RT_HDR", "h-456");
        try
        {
            var providers = new List<ProviderConfig>
            {
                new() { Name = "Chat", Enabled = true, Endpoint = "http://127.0.0.1:1/v1" },
                new() { Name = "Azure", Endpoint = "https://res.openai.azure.com/openai/v1", ApiKeyEnvVar = "MUX_TEST_RT_KEY",
                        Headers = new() { ["api-key"] = "${MUX_TEST_RT_HDR}" } },
            };
            var t = RealtimeSession.ResolveTarget(new SpeechConfig { Provider = "azure", Model = "dep" }, providers, providers[0]);
            Assert.Equal("Azure", t.ProviderName);
            Assert.Equal("wss://res.openai.azure.com/openai/v1/realtime?model=dep", t.Uri.AbsoluteUri);
            Assert.Equal("k-123", t.ApiKey);
            Assert.Equal("h-456", t.Headers["api-key"]);
            Assert.Equal("MUX_TEST_RT_KEY", t.KeyEnvVar);

            var active = RealtimeSession.ResolveTarget(new SpeechConfig(), providers, providers[0]);
            Assert.Equal("Chat", active.ProviderName);
            Assert.Null(active.ApiKey);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUX_TEST_RT_KEY", null);
            Environment.SetEnvironmentVariable("MUX_TEST_RT_HDR", null);
        }
    }

    [Fact]
    public void ResolveTarget_UnknownOrMissing_Throws()
    {
        var providers = new List<ProviderConfig> { new() { Name = "Only", Enabled = true, Endpoint = "https://x/v1" } };
        var ex = Assert.Throws<RealtimeConnectException>(() => RealtimeSession.ResolveTarget(new SpeechConfig { Provider = "nope" }, providers, null));
        Assert.Contains("Only", ex.Message);
        Assert.Throws<RealtimeConnectException>(() => RealtimeSession.ResolveTarget(new SpeechConfig(), [], null));
        Assert.Throws<RealtimeConnectException>(() => RealtimeSession.ResolveTarget(new SpeechConfig(),
            [new ProviderConfig { Name = "NoEp", Enabled = true }], null));
    }
}
