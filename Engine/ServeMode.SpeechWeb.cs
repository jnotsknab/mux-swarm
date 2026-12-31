using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MuxSwarm.Engine.Speech;

namespace MuxSwarm.Engine;

public static partial class ServeMode
{
    /// <summary>
    /// <c>GET /api/speech/voice</c> returns <c>{ voice, backend }</c>; <c>POST</c> with <c>{ "voice": "name" }</c> saves it
    /// (<c>speech.voice</c>, or <c>speech.local.ttsVoice</c> for the local backend; empty = the default voice). It is
    /// used from the next voice session. Behind the serve auth gate like every <c>/api</c> route.
    /// </summary>
    internal static void MapSpeechVoice(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/speech/voice", () => SpeechVoice(App.Config.Speech ?? new SpeechConfig()));
        app.MapPost("/api/speech/voice", async (HttpContext ctx) =>
        {
            // A JSON body only: another site's form cannot post one without the browser asking first.
            if (!ctx.Request.HasJsonContentType())
                return Results.Json(new { error = "Send JSON." }, statusCode: 415);
            string? voice;
            try
            {
                using var body = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                voice = body.RootElement.GetProperty("voice").GetString()?.Trim();
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { voice = null; }
            if (voice is null || voice.Length > 100 || voice.Any(char.IsControl))
                return Results.Json(new { error = "voice must be text of at most 100 characters" }, statusCode: 400);

            var speech = App.Config.Speech ?? new SpeechConfig();
            bool local = IsLocalSpeech(speech);
            try
            {
                ConfigFile.Update(root =>
                {
                    var saved = root.Section("speech");
                    if (local) saved.Section("local")["ttsVoice"] = voice;
                    else saved["voice"] = voice;
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return Results.Json(new { error = $"Config.json was not changed: {ex.Message}" }, statusCode: 500);
            }
            if (local) speech.Local.TtsVoice = voice;
            else speech.Voice = voice;
            App.Config.Speech = speech;
            return SpeechVoice(speech);
        });
    }

    private static bool IsLocalSpeech(SpeechConfig speech) => string.Equals(speech.Backend, "local", StringComparison.OrdinalIgnoreCase);

    private static IResult SpeechVoice(SpeechConfig speech) => Results.Json(IsLocalSpeech(speech)
        ? new { voice = speech.Local.TtsVoice.Length > 0 ? speech.Local.TtsVoice : speech.Voice, backend = "local" }
        : new { voice = speech.Voice, backend = "realtime" });
}
