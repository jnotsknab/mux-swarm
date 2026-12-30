using System.Collections.Concurrent;
using System.Text.Json;
using MuxSwarm.Engine.Speech;
using MuxSwarm.Engine.Voice;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Barge-in that tolerates backchannels: when the user talks over the reply it is ducked at once and cancelled only
/// after <c>bargeInMs</c> of speech or two transcribed words; a stop word always stops speech at once, locally.
/// </summary>
[Collection("ConsoleState")]   // VoiceBridge is process-wide
public class VoiceBargeInTests
{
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
        public volatile bool Playing;
        public int Clears, Writes;
        public readonly ConcurrentQueue<bool> Ducks = new();
        public void Write(string? itemId, byte[] pcm) { Interlocked.Increment(ref Writes); CurrentItemId = itemId; Playing = true; }
        public void Clear() { Interlocked.Increment(ref Clears); Playing = false; CurrentItemId = null; }
        public string? CurrentItemId { get; private set; }
        public int PlayedMs => 300;
        public bool IsPlaying(int tailMs = 0) => Playing;
        public void Duck(bool on) => Ducks.Enqueue(on);
    }

    private sealed class Rig : IAsyncDisposable
    {
        public FakeRealtimeServer Server = null!;
        public LiveSpeechSession Live = null!;
        public Speaker Speaker = new();
        public ConcurrentQueue<string> Notices = new();
        private Task _run = Task.CompletedTask;
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(30));

        public static async Task<Rig> StartAsync(int bargeInMs = 500)
        {
            var r = new Rig { Server = await FakeRealtimeServer.StartAsync() };
            var rt = await RealtimeSession.ConnectAsync(
                new RealtimeTarget("Fake", RealtimeProtocol.BuildSocketUri(r.Server.Endpoint, "m"), null, new Dictionary<string, string>()), CancellationToken.None);
            var cfg = new SpeechConfig { BargeInMs = bargeInMs };
            r.Live = new LiveSpeechSession(new RealtimeBackend(rt, cfg), r.Speaker, new Agent(), true, n => r.Notices.Enqueue(n), options: cfg);
            r._run = r.Live.RunAsync("CodeAgent", null, r._cts.Token);
            r.Server.Expect("session.update");
            return r;
        }

        public async Task PlayAsync()
        {
            await Server.SendAsync("""{"type":"response.output_audio.delta","item_id":"it1","delta":"AAAAAA=="}""");
            await Until(() => Speaker.Writes >= 1);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { await _run.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            await Live.DisposeAsync();
            await Server.DisposeAsync();
        }
    }

    private static async Task Until(Func<bool> cond, int ms = 5000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!cond()) { if (DateTime.UtcNow > end) throw new TimeoutException("condition not met"); await Task.Delay(20); }
    }

    private static string Transcript(string text) =>
        JsonSerializer.Serialize(new { type = "conversation.item.input_audio_transcription.completed", item_id = "u1", transcript = text });

    [Fact]
    public void Session_WithABargeInWindow_LetsMuxDecideWhenToCancel()
    {
        var on = JsonDocument.Parse(RealtimeProtocol.SessionUpdate("i", null, new SpeechConfig())).RootElement;
        Assert.False(on.GetProperty("session").GetProperty("audio").GetProperty("input").GetProperty("turn_detection").GetProperty("interrupt_response").GetBoolean());
        var off = JsonDocument.Parse(RealtimeProtocol.SessionUpdate("i", null, new SpeechConfig { BargeInMs = 0 })).RootElement;
        Assert.True(off.GetProperty("session").GetProperty("audio").GetProperty("input").GetProperty("turn_detection").GetProperty("interrupt_response").GetBoolean());
        Assert.Equal(500, new SpeechConfig().BargeInMs);
    }

    [Fact]
    public async Task Backchannel_DucksButKeepsPlaying()
    {
        await using var r = await Rig.StartAsync();
        await r.PlayAsync();
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_started"}""");
        await Until(() => r.Speaker.Ducks.Contains(true));
        await Task.Delay(150);
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_stopped"}""");   // "mm-hm": shorter than the window
        await Until(() => r.Speaker.Ducks.Count >= 2);
        await Task.Delay(600);
        Assert.Equal([true, false], r.Speaker.Ducks.ToArray());
        Assert.Equal(0, r.Speaker.Clears);
        Assert.DoesNotContain(r.Server.Received, m => m.Contains("response.cancel"));
        await r.Server.SendAsync("""{"type":"response.output_audio.delta","item_id":"it1","delta":"AAAAAA=="}""");
        await Until(() => r.Speaker.Writes >= 2);   // the reply goes on
    }

    [Fact]
    public async Task SustainedSpeech_CancelsAfterTheWindow()
    {
        await using var r = await Rig.StartAsync();
        await r.PlayAsync();
        var t0 = DateTime.UtcNow;
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_started"}""");
        r.Server.Expect("response.cancel", 3000);
        Assert.True(DateTime.UtcNow - t0 >= TimeSpan.FromMilliseconds(450), "cancelled before the window");
        Assert.Contains("\"audio_end_ms\":300", r.Server.Expect("conversation.item.truncate"));
        Assert.Equal(1, r.Speaker.Clears);
        // The rest of the cut reply is dropped while the user keeps talking.
        await r.Server.SendAsync("""{"type":"response.output_audio.delta","item_id":"it1","delta":"AAAAAA=="}""");
        await Task.Delay(200);
        Assert.Equal(1, r.Speaker.Writes);
    }

    [Fact]
    public async Task TwoTranscribedWords_CancelBeforeTheWindow()
    {
        await using var r = await Rig.StartAsync(bargeInMs: 5000);
        await r.PlayAsync();
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_started"}""");
        await r.Server.SendAsync(Transcript("wait actually"));
        r.Server.Expect("response.cancel", 2000);
        Assert.Equal(1, r.Speaker.Clears);
    }

    [Fact]
    public async Task OneWord_IsNotEnough()
    {
        await using var r = await Rig.StartAsync(bargeInMs: 5000);
        await r.PlayAsync();
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_started"}""");
        await r.Server.SendAsync(Transcript("yeah"));
        Assert.Throws<TimeoutException>(() => r.Server.Expect("response.cancel", 500));
        Assert.Equal(0, r.Speaker.Clears);
    }

    [Fact]
    public async Task StopWord_StopsSpeechAtOnce_AndMutesTheRestOfTheReply()
    {
        await using var r = await Rig.StartAsync(bargeInMs: 5000);
        int stops = 0;
        Action h = () => Interlocked.Increment(ref stops);
        VoiceBridge.StopWord += h;
        try
        {
            await r.PlayAsync();
            await r.Server.SendAsync(Transcript("Stop."));
            r.Server.Expect("response.cancel", 2000);
            Assert.Equal(1, r.Speaker.Clears);
            await Until(() => Volatile.Read(ref stops) == 1);
            await Until(() => r.Notices.Contains("[speech] stopped."));
            // A reply already on its way (the model answering "stop") is not played...
            await r.Server.SendAsync("""{"type":"response.output_audio.delta","item_id":"it2","delta":"AAAAAA=="}""");
            await Task.Delay(200);
            Assert.Equal(1, r.Speaker.Writes);
            // ...until the user speaks again.
            await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_started"}""");
            await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_stopped"}""");
            await r.Server.SendAsync("""{"type":"response.output_audio.delta","item_id":"it3","delta":"AAAAAA=="}""");
            await Until(() => r.Speaker.Writes >= 2);
        }
        finally { VoiceBridge.StopWord -= h; }
    }

    [Fact]
    public async Task ReplyInFlight_NotYetAudible_IsCancelledWhenTheUserKeepsTalking()
    {
        await using var r = await Rig.StartAsync();
        await r.Server.SendAsync("""{"type":"response.created","response":{"id":"resp1"}}""");   // generating, no audio yet
        await Task.Delay(100);
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_started"}""");
        r.Server.Expect("response.cancel", 3000);   // old code: nothing cancelled it (server cancel is off with a window)
        // Its late audio is not played over the user.
        await r.Server.SendAsync("""{"type":"response.output_audio.delta","item_id":"it1","delta":"AAAAAA=="}""");
        await Task.Delay(200);
        Assert.Equal(0, r.Speaker.Writes);
    }

    [Fact]
    public async Task ReplyInFlight_TwoWords_CancelAtOnce()
    {
        await using var r = await Rig.StartAsync(bargeInMs: 5000);
        await r.Server.SendAsync("""{"type":"response.created","response":{"id":"resp1"}}""");
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_started"}""");
        await r.Server.SendAsync(Transcript("actually wait"));
        r.Server.Expect("response.cancel", 2000);
    }

    [Fact]
    public async Task StopWord_MutesOnlyTheCutReply_LaterRepliesAreHeard()
    {
        await using var r = await Rig.StartAsync(bargeInMs: 5000);
        await r.PlayAsync();
        await r.Server.SendAsync(Transcript("stop"));
        r.Server.Expect("response.cancel", 2000);
        // The model's reply to "stop" itself stays silent...
        await r.Server.SendAsync("""{"type":"response.created","response":{"id":"r2"}}""");
        await r.Server.SendAsync("""{"type":"response.output_audio.delta","item_id":"it2","delta":"AAAAAA=="}""");
        await r.Server.SendAsync("""{"type":"response.done","response":{"status":"completed"}}""");
        await Task.Delay(200);
        Assert.Equal(1, r.Speaker.Writes);
        // ...but the agent's answer that arrives later (no new speech from the user in between) is heard.
        await Task.Delay(LiveSpeechSession.StopMuteMs + 200);
        await r.Server.SendAsync("""{"type":"response.created","response":{"id":"r3"}}""");
        await r.Server.SendAsync("""{"type":"response.output_audio.delta","item_id":"it3","delta":"AAAAAA=="}""");
        await Until(() => r.Speaker.Writes >= 2);   // old code: muted until the user spoke again
    }

    [Theory]
    [InlineData(500)]
    [InlineData(0)]
    public async Task OwnQuestion_TranscriptAfterItsAnswerStarted_DoesNotCancelTheAnswer(int bargeInMs)
    {
        // The normal order with server-side turn detection: the user speaks, the answer starts, and the separate
        // transcription of the question arrives after response.created.
        await using var r = await Rig.StartAsync(bargeInMs);
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_started"}""");
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_stopped"}""");
        await r.Server.SendAsync("""{"type":"response.created","response":{"id":"answer"}}""");
        await r.Server.SendAsync(Transcript("what is two plus two"));
        await Until(() => r.Notices.Contains("[speech] You: what is two plus two"));
        Assert.Throws<TimeoutException>(() => r.Server.Expect("response.cancel", 700));
        await r.Server.SendAsync("""{"type":"response.output_audio.delta","item_id":"a1","delta":"AAAAAA=="}""");
        await Until(() => r.Speaker.Writes >= 1);   // the answer is heard
    }

    [Fact]
    public async Task InterruptingSentence_DoesNotCancelItsOwnNewReply()
    {
        await using var r = await Rig.StartAsync(bargeInMs: 5000);
        await r.PlayAsync();
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_started"}""");     // over the old reply
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_stopped"}""");
        await r.Server.SendAsync("""{"type":"response.created","response":{"id":"new"}}""");   // the reply to the interruption
        await r.Server.SendAsync(Transcript("no I meant the other file"));
        Assert.Throws<TimeoutException>(() => r.Server.Expect("response.cancel", 700));
    }

    [Fact]
    public async Task ZeroWindow_InFlightReply_IsCancelledAtTheFirstSound()
    {
        await using var r = await Rig.StartAsync(bargeInMs: 0);
        await r.Server.SendAsync("""{"type":"response.created","response":{"id":"r1"}}""");
        await Task.Delay(100);
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_started"}""");
        r.Server.Expect("response.cancel", 1000);
    }

    [Fact]
    public async Task ZeroWindow_CancelsAtTheFirstSound()
    {
        await using var r = await Rig.StartAsync(bargeInMs: 0);
        await r.PlayAsync();
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_started"}""");
        r.Server.Expect("response.cancel", 400);
        Assert.Empty(r.Speaker.Ducks);
    }

    [Theory]
    [InlineData("stop", true)]
    [InlineData("Stop.", true)]
    [InlineData("Mux, stop!", true)]
    [InlineData("okay mux stop please", true)]
    [InlineData("never mind", true)]
    [InlineData("Cancel that.", true)]
    [InlineData("be quiet", true)]
    [InlineData("stop the build", false)]
    [InlineData("don't stop", false)]
    [InlineData("can you cancel my meeting", false)]
    [InlineData("", false)]
    public void IsStopWord_MatchesWholeUtterancesOnly(string text, bool expected) =>
        Assert.Equal(expected, LiveSpeechSession.IsStopWord(text));

    [Fact]
    public void Scale_HalvesPcm16()
    {
        var pcm = new byte[] { 0x00, 0x40, 0x00, 0xC0 };   // 16384, -16384
        var o = AudioPlayback.Scale(pcm, 0.5f);
        Assert.Equal(8192, (short)(o[0] | (o[1] << 8)));
        Assert.Equal(-8192, (short)(o[2] | (o[3] << 8)));
    }
}
