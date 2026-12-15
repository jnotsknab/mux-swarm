using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using MuxSwarm.Engine.Voice;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Linux only: a fake aplay (reads stdin at about playback speed) on PATH, audio written faster than real time,
/// then Clear() (barge-in) must return at once instead of waiting behind a blocked pipe write.
/// </summary>
[Collection("ConsoleState")]
public class AudioPlaybackLinuxPipeTests
{
    [Fact]
    public void Clear_DoesNotWaitBehindASlowAplayPipe()
    {
        if (!OperatingSystem.IsLinux()) return;
        string dir = Path.Combine(Path.GetTempPath(), "muxfakeaplay_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        string fake = Path.Combine(dir, "aplay");
        // ~48 KB/s = 24 kHz mono PCM16: read 4800 bytes every 100 ms.
        File.WriteAllText(fake, "#!/bin/sh\nwhile dd bs=4800 count=1 of=/dev/null 2>/dev/null; do sleep 0.1; done\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string? oldPath = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", dir + ":" + oldPath);
        try
        {
            using var p = new AudioPlayback(24000);
            Assert.True(p.Start(), p.Error);
            var chunk = new byte[4800];                      // 100 ms
            // 8 s of audio written as fast as the realtime socket delivers it: Write() must only queue. Blocking at
            // playback speed here stalls the caller (the realtime receive loop, so barge-in events wait).
            var w = Stopwatch.StartNew();
            for (int i = 0; i < 80; i++) p.Write("a", chunk);
            Assert.True(w.ElapsedMilliseconds < 1000, $"80 Write() calls took {w.ElapsedMilliseconds} ms (blocked on the pipe)");
            Thread.Sleep(300);
            var sw = Stopwatch.StartNew();
            p.Clear();
            Assert.True(sw.ElapsedMilliseconds < 400, $"Clear took {sw.ElapsedMilliseconds} ms (waited behind the pipe write)");
            sw.Restart();
            _ = p.IsPlaying();
            Assert.True(sw.ElapsedMilliseconds < 200, $"IsPlaying took {sw.ElapsedMilliseconds} ms");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", oldPath);
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
