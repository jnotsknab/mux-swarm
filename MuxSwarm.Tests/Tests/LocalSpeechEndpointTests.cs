using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using MuxSwarm.Engine.Speech;

namespace MuxSwarm.Tests.Tests;

/// <summary>The local pipeline's HTTP stages against loopback OpenAI-compatible speech servers.</summary>
public sealed class LocalSpeechEndpointTests
{
    [Fact]
    public async Task SttAndTts_SpeakTheStandardRoutes()
    {
        string? sttModel = null, sttAuth = null, ttsBody = null;
        long wavLen = 0;
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        var app = b.Build();
        app.MapPost("/v1/audio/transcriptions", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            sttModel = form["model"]; sttAuth = ctx.Request.Headers.Authorization;
            wavLen = form.Files["file"]!.Length;
            return Results.Json(new { text = " hello mux " });
        });
        app.MapPost("/v1/audio/speech", async (HttpContext ctx) =>
        {
            ttsBody = await new StreamReader(ctx.Request.Body).ReadToEndAsync();
            return Results.Bytes(EndpointSpeechToText.Wav(new byte[960], 24000), "audio/wav");   // a server that wraps PCM in WAV
        });
        await app.StartAsync();
        try
        {
            var baseUri = new Uri(app.Urls.First() + "/v1");
            var stt = new EndpointSpeechToText(new HttpClient(), baseUri, "whisper-small", "k1", "en");
            Assert.Equal(" hello mux ", await stt.TranscribeAsync(new byte[4800], 24000, CancellationToken.None));
            Assert.Equal("whisper-small", sttModel);
            Assert.Equal("Bearer k1", sttAuth);
            Assert.Equal(44 + 4800, wavLen);

            var tts = new EndpointTextToSpeech(new HttpClient(), baseUri, "kokoro", "af_heart", null);
            var pcm = await tts.SynthesizeAsync("Hi there.", CancellationToken.None);
            Assert.Equal(960, pcm.Length);   // WAV header stripped
            Assert.Contains("\"voice\":\"af_heart\"", ttsBody);
            Assert.Contains("\"response_format\":\"pcm\"", ttsBody);
            Assert.Contains("\"input\":\"Hi there.\"", ttsBody);
        }
        finally { await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Theory]
    [InlineData("http://h:1/v1", "audio/speech", "http://h:1/v1/audio/speech")]
    [InlineData("http://h:1/v1/", "audio/speech", "http://h:1/v1/audio/speech")]
    [InlineData("http://h:1/v1/audio/speech", "audio/speech", "http://h:1/v1/audio/speech")]
    public void Join(string b, string route, string expected) => Assert.Equal(expected, LocalSpeechConfig.Join(new Uri(b), route).ToString());
}
