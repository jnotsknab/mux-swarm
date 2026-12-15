using MuxSwarm.Engine.Voice;

namespace MuxSwarm.Tests.Tests;

/// <summary>Speaker-side logic that needs no device: the playback clock (barge-in truncation point, echo guard)
/// and the capture/playback defaults. Device output is validated by live probe.</summary>
public class AudioPlaybackTests
{
    private const int Rate = 24000;
    private static int Bytes(int ms) => Rate * 2 / 1000 * ms;

    [Fact]
    public void Clock_TracksPlayedMsOfCurrentItem()
    {
        var c = new PlaybackClock(Rate);
        c.Wrote("a", Bytes(1000), nowMs: 0);      // 1 s queued at t=0
        Assert.Equal("a", c.ItemId);
        Assert.Equal(400, c.PlayedMs(400));
        Assert.True(c.IsPlaying(400));
        Assert.Equal(1000, c.PlayedMs(5000));     // never more than was written
        Assert.False(c.IsPlaying(1001));
        Assert.True(c.IsPlaying(1100, tailMs: 300));
    }

    [Fact]
    public void Clock_QueuedChunksPlayBackToBack()
    {
        var c = new PlaybackClock(Rate);
        c.Wrote("a", Bytes(500), 0);
        c.Wrote("a", Bytes(500), 100);            // written early: queued after the first chunk
        Assert.True(c.IsPlaying(999));
        Assert.False(c.IsPlaying(1000));
        Assert.Equal(700, c.PlayedMs(700));
    }

    [Fact]
    public void Clock_NewItemStartsAfterQueuedAudio()
    {
        var c = new PlaybackClock(Rate);
        c.Wrote("a", Bytes(1000), 0);
        c.Wrote("b", Bytes(1000), 200);           // second reply queued behind the first
        Assert.Equal("b", c.ItemId);
        Assert.Equal(0, c.PlayedMs(800));         // b has not started yet
        Assert.Equal(300, c.PlayedMs(1300));
    }

    [Fact]
    public void Clock_IdleGapRestartsAtWriteTime()
    {
        var c = new PlaybackClock(Rate);
        c.Wrote("a", Bytes(100), 0);
        c.Wrote("b", Bytes(100), 5000);           // speaker idle since t=100
        Assert.Equal(50, c.PlayedMs(5050));
        Assert.True(c.IsPlaying(5099));
        Assert.False(c.IsPlaying(5100));
    }

    [Fact]
    public void Clock_ClearStopsAndForgets()
    {
        var c = new PlaybackClock(Rate);
        c.Wrote("a", Bytes(2000), 0);
        c.Clear(300);
        Assert.Null(c.ItemId);
        Assert.False(c.IsPlaying(301));
        Assert.Equal(0, c.PlayedMs(1000));
    }

    [Fact]
    public void Playback_WriteBeforeStart_IsNoOp()
    {
        using var p = new AudioPlayback(Rate);
        p.Write("a", new byte[Bytes(100)]);
        Assert.Null(p.CurrentItemId);
        Assert.False(p.IsPlaying());
        p.Clear();
        Assert.Equal(0, p.PlayedMs);
    }

    [Fact]
    public void MicCapture_DefaultRateIsWhisperRate()
    {
        Assert.Equal(16000, MicCapture.SampleRate);
        using var mic = new MicCapture((_, _) => { });
        Assert.Equal(16000, mic.Rate);
        using var rt = new MicCapture((_, _) => { }, 24000);
        Assert.Equal(24000, rt.Rate);
    }
}
