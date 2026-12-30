using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>Web UI voice input: server transcription failures and empty results are shown, never only logged.</summary>
public class WebVoiceFeedbackTests
{
    private static string VoiceSource()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) d = d.Parent;
        var html = File.ReadAllText(Path.Combine(d!.FullName, "Runtime", "mux-web-app", "index.html"));
        int a = html.IndexOf("async function stopCapture()", StringComparison.Ordinal);
        int b = html.IndexOf("const statusDot = $('statusDot');", a, StringComparison.Ordinal);
        Assert.True(a > 0 && b > a, "voice capture block not found");
        return html[a..b];
    }

    [Fact]
    public void ServerTranscribeFailure_ShowsTheServersReason()
    {
        var src = VoiceSource();
        // 503 (whisper not installed) / 415 (needs ffmpeg) carry an { error } body: it must reach the user.
        Assert.Contains("(await r.json()).error", src);
        Assert.Contains("showToast(why, 'error')", src);
        Assert.Contains("showToast('Voice: no speech detected', 'error')", src);
        Assert.DoesNotContain("console.log('No speech detected')", src);
    }

    private static string Html()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) d = d.Parent;
        return File.ReadAllText(Path.Combine(d!.FullName, "Runtime", "mux-web-app", "index.html"));
    }

    [Fact]
    public void Dictation_AddsEachPhraseWhileTheMicIsOn_NotOnlyWhenItStops()
    {
        // Server/desktop dictation used to record one clip and transcribe it only on the second click. Now each phrase
        // (ended by a pause) is transcribed and appended while the mic stays on; the click only turns it off.
        var html = Html();
        int a = html.IndexOf("function makePhraseSegmenter(", StringComparison.Ordinal);
        Assert.True(a > 0, "no phrase segmenter (pause detection) in the web app");
        int s = html.IndexOf("async function startDictation()", StringComparison.Ordinal);
        Assert.True(s > a, "no streaming dictation start");
        var start = html[s..html.IndexOf("async function stopDictation()", s, StringComparison.Ordinal)];
        Assert.Contains("makePhraseSegmenter(", start);
        Assert.Contains("dictPhrase(st,", start);
        int p = html.IndexOf("function dictPhrase(", StringComparison.Ordinal);
        Assert.True(p > 0, "no per-phrase handler");
        var phrase = html[p..html.IndexOf("async function startHostDictation(", p, StringComparison.Ordinal)];
        Assert.Contains("appendTranscript(await transcribeClip(phraseWav(", phrase);  // each phrase lands in the composer
        Assert.DoesNotContain("send(", phrase + start);                             // never auto-sent
        var click = html[html.IndexOf("micBtn.addEventListener('click'", StringComparison.Ordinal)..];
        click = click[..click.IndexOf("// ─── Live", StringComparison.Ordinal)];
        Assert.Contains("await startDictation()", click);
        // The desktop shell's native capture is polled with take() while recording, through the same segmenter.
        Assert.Contains("await startHostDictation(hv)", click);
        int h = html.IndexOf("async function startHostDictation(", StringComparison.Ordinal);
        var host = html[h..html.IndexOf("async function startDictation()", h, StringComparison.Ordinal)];
        Assert.Contains("hv.take()", host);
        Assert.Contains("makePhraseSegmenter(", host);
    }

    [Fact]
    public void Dictation_FailedLiveStart_FallsBackToTheRecorder_UnlessTheMicWasRefused()
    {
        var html = Html();
        var click = html[html.IndexOf("micBtn.addEventListener('click'", StringComparison.Ordinal)..];
        int a = click.IndexOf("await startDictation()", StringComparison.Ordinal);
        var fallback = click[a..click.IndexOf("await startCapture()", a, StringComparison.Ordinal)];
        Assert.Contains("NotAllowedError", fallback);        // a refused mic stays an error in the browser
        Assert.Contains("window.MediaRecorder", fallback);   // server mode only falls back when the recorder exists
        Assert.Contains("_streamUnavailable = true", fallback);
        Assert.DoesNotContain("if (mode !== 'host') {", fallback);   // the old server-mode dead end
        // A desktop shell always falls back to its native capture, even when its webview refuses the in-page mic:
        // the refusal check is limited to non-host modes.
        Assert.Contains("if (mode !== 'host' && (denied || !window.MediaRecorder))", fallback);
    }
}
