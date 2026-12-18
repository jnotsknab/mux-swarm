using System.Diagnostics;

namespace MuxSwarm.Engine.Voice;

/// <summary>
/// Wall-clock model of what the speaker has played, for streamed PCM written faster than real time.
/// Tracks the current item (one spoken reply), how many ms of it were written, and when playback of the
/// written audio ends. Pure logic: times are passed in, so it is testable without a device.
/// </summary>
internal sealed class PlaybackClock(int sampleRate)
{
    private readonly int _bytesPerMs = Math.Max(1, sampleRate * MicCapture.BytesPerSample / 1000);
    private long _endMs;          // wall time the audio written so far finishes playing
    private long _itemStartMs;    // wall time the current item started playing
    private long _itemWrittenMs;  // ms of the current item written

    /// <summary>Item the latest audio belongs to (null after <see cref="Clear"/>).</summary>
    public string? ItemId { get; private set; }

    /// <summary>Record <paramref name="bytes"/> of PCM written at <paramref name="nowMs"/> for <paramref name="itemId"/>.</summary>
    public void Wrote(string? itemId, int bytes, long nowMs)
    {
        if (_endMs < nowMs) _endMs = nowMs;   // speaker was idle: this chunk starts now
        if (itemId != ItemId)
        {
            ItemId = itemId;
            _itemStartMs = _endMs;
            _itemWrittenMs = 0;
        }
        long ms = bytes / _bytesPerMs;
        _endMs += ms;
        _itemWrittenMs += ms;
    }

    /// <summary>Ms of the current item the user has heard by <paramref name="nowMs"/> (never more than was written).</summary>
    public int PlayedMs(long nowMs) => (int)Math.Clamp(nowMs - _itemStartMs, 0, _itemWrittenMs);

    /// <summary>True while written audio is still playing, or within <paramref name="tailMs"/> after it ends.</summary>
    public bool IsPlaying(long nowMs, int tailMs = 0) => nowMs < _endMs + tailMs;

    /// <summary>Forget everything (playback was cut).</summary>
    public void Clear(long nowMs)
    {
        _endMs = nowMs;
        _itemStartMs = nowMs;
        _itemWrittenMs = 0;
        ItemId = null;
    }
}

/// <summary>Streamed speaker output as the realtime voice session sees it (a seam so it is testable without a device).</summary>
internal interface IAudioOut
{
    /// <summary>Queue PCM for one spoken item.</summary>
    void Write(string? itemId, byte[] pcm);
    /// <summary>Stop now and drop queued audio.</summary>
    void Clear();
    /// <summary>Item of the audio played last (null when cleared).</summary>
    string? CurrentItemId { get; }
    /// <summary>Ms of <see cref="CurrentItemId"/> heard so far.</summary>
    int PlayedMs { get; }
    /// <summary>True while audio plays or within <paramref name="tailMs"/> after it ends.</summary>
    bool IsPlaying(int tailMs = 0);
    /// <summary>Lower the volume while the user may be interrupting (<paramref name="on"/>), or restore it. Optional.</summary>
    void Duck(bool on) { }
}

/// <summary>
/// Minimal cross-platform speaker output for streamed 16-bit mono PCM. Windows uses NAudio's WaveOutEvent with a
/// buffered provider; Linux pipes raw PCM into aplay (ALSA). <see cref="Clear"/> cuts audio at once (barge-in).
/// Other OSes report an error from <see cref="Start"/>. Thread-safe.
/// </summary>
internal sealed class AudioPlayback : IAudioOut, IDisposable
{
    private readonly int _rate;
    private readonly object _gate = new();
    private readonly Stopwatch _clockSw = Stopwatch.StartNew();
    private readonly PlaybackClock _clock;
    private NAudio.Wave.WaveOutEvent? _waveOut;               // windows
    private NAudio.Wave.BufferedWaveProvider? _buffer;        // windows
    private Process? _aplay;                                  // linux
    // Linux: aplay reads only at playback speed, so a pipe write can block for a chunk's duration. Write() just
    // queues; one writer thread feeds the pipe outside _gate, so Clear()/IsPlaying never wait behind it.
    private System.Collections.Concurrent.BlockingCollection<(int Gen, byte[] Pcm)>? _pipeQueue;
    private Thread? _pipeWriter;
    private int _pipeGen;                                     // bumped by Clear(): stale queued chunks are dropped
    private bool _started;
    private bool _ducked;

    /// <summary>Volume while ducked (the user started talking over the reply).</summary>
    internal const float DuckVolume = 0.25f;

    /// <summary>Last start/write error, if any.</summary>
    public string? Error { get; private set; }

    /// <summary>Play PCM at <paramref name="sampleRate"/> Hz.</summary>
    public AudioPlayback(int sampleRate)
    {
        _rate = sampleRate;
        _clock = new PlaybackClock(sampleRate);
    }

    private long Now => _clockSw.ElapsedMilliseconds;

    /// <summary>Open the output device. Returns false (with <see cref="Error"/> set) when there is no backend.</summary>
    public bool Start()
    {
        lock (_gate)
        {
            if (_started) return true;
            try
            {
                if (PlatformContext.IsWindows) StartWindows();
                else if (PlatformContext.IsLinux) StartLinux();
                else { Error = "audio playback is not supported on this OS yet"; return false; }
                _started = true;
                return true;
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                StopDevice();
                return false;
            }
        }
    }

    private void StartWindows()
    {
        _buffer = new NAudio.Wave.BufferedWaveProvider(new NAudio.Wave.WaveFormat(_rate, 16, 1))
        {
            BufferDuration = TimeSpan.FromMinutes(2),
            DiscardOnBufferOverflow = true,
        };
        _waveOut = new NAudio.Wave.WaveOutEvent { DesiredLatency = 120 };
        _waveOut.Init(_buffer);
        _waveOut.Play();
    }

    private void StartLinux()
    {
        var psi = new ProcessStartInfo
        {
            FileName = "aplay",
            Arguments = $"-q -f S16_LE -r {_rate} -c 1 -t raw -",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        _aplay = Process.Start(psi) ?? throw new InvalidOperationException("failed to start aplay");
        ProcessCleanup.Instance.Track(_aplay);
        if (_pipeQueue == null)
        {
            _pipeQueue = new();
            _pipeWriter = new Thread(PipeWriterLoop) { IsBackground = true, Name = "mux-aplay-writer" };
            _pipeWriter.Start();
        }
    }

    private void PipeWriterLoop()
    {
        var queue = _pipeQueue;
        if (queue == null) return;
        foreach (var (gen, pcm) in queue.GetConsumingEnumerable())
        {
            Process? target;
            lock (_gate)
            {
                if (gen != _pipeGen || !_started) continue;   // cleared (barge-in) or stopped: drop it
                if (_aplay is { HasExited: true }) { try { _aplay.Dispose(); } catch { } _aplay = null; try { StartLinux(); } catch (Exception ex) { Error = ex.Message; } }
                target = _aplay;
            }
            if (target == null) continue;
            try
            {
                // May block at playback speed; done outside _gate on purpose.
                target.StandardInput.BaseStream.Write(pcm, 0, pcm.Length);
                target.StandardInput.BaseStream.Flush();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Clear() killed this aplay mid-write; the next chunk goes to the restarted one.
                lock (_gate) if (gen == _pipeGen) Error = ex.Message;
            }
        }
    }

    /// <summary>Queue PCM for <paramref name="itemId"/> (one spoken reply). No-op before <see cref="Start"/>.</summary>
    public void Write(string? itemId, byte[] pcm)
    {
        if (pcm.Length == 0) return;
        lock (_gate)
        {
            if (!_started) return;
            try
            {
                if (_buffer != null) _buffer.AddSamples(pcm, 0, pcm.Length);
                else if (_pipeQueue != null) _pipeQueue.Add((_pipeGen, _ducked ? Scale(pcm, DuckVolume) : pcm));   // never blocks (unbounded)
                _clock.Wrote(itemId, pcm.Length, Now);
            }
            catch (Exception ex) { Error = ex.Message; }
        }
    }

    /// <summary>Stop what is playing now and drop queued audio (the user interrupted).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _buffer?.ClearBuffer();
            _pipeGen++;   // queued chunks from before the interruption are dropped by the writer
            if (_aplay != null)
            {
                // aplay has its own buffer: restart it so queued audio stops at once.
                try { if (!_aplay.HasExited) _aplay.Kill(entireProcessTree: true); } catch { }
                try { _aplay.Dispose(); } catch { }
                _aplay = null;
                if (_started) try { StartLinux(); } catch (Exception ex) { Error = ex.Message; }
            }
            _clock.Clear(Now);
        }
    }

    /// <summary>Duck: Windows lowers the device volume at once; Linux plays chunks queued from now on quieter (aplay has no
    /// volume control).</summary>
    public void Duck(bool on)
    {
        lock (_gate)
        {
            _ducked = on;
            try { if (_waveOut != null) _waveOut.Volume = on ? DuckVolume : 1f; } catch (Exception ex) { Error = ex.Message; }
        }
    }

    /// <summary>PCM16 scaled by <paramref name="gain"/> (a copy).</summary>
    internal static byte[] Scale(byte[] pcm, float gain)
    {
        var o = new byte[pcm.Length];
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            int s = (short)(pcm[i] | (pcm[i + 1] << 8));
            short v = (short)Math.Clamp((int)(s * gain), short.MinValue, short.MaxValue);
            o[i] = (byte)v; o[i + 1] = (byte)(v >> 8);
        }
        return o;
    }

    /// <summary>Item of the audio played last (null when nothing is queued or after <see cref="Clear"/>).</summary>
    public string? CurrentItemId { get { lock (_gate) return _clock.ItemId; } }

    /// <summary>Ms of <see cref="CurrentItemId"/> the user has heard so far.</summary>
    public int PlayedMs { get { lock (_gate) return _clock.PlayedMs(Now); } }

    /// <summary>True while audio is playing or within <paramref name="tailMs"/> after it ends (echo guard).</summary>
    public bool IsPlaying(int tailMs = 0) { lock (_gate) return _clock.IsPlaying(Now, tailMs); }

    private void StopDevice()
    {
        try { _waveOut?.Stop(); _waveOut?.Dispose(); } catch { }
        _waveOut = null;
        _buffer = null;
        try { if (_aplay is { HasExited: false }) { _aplay.StandardInput.Close(); _aplay.Kill(entireProcessTree: true); } } catch { }
        try { _aplay?.Dispose(); } catch { }
        _aplay = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _started = false;
            _pipeGen++;
            StopDevice();
        }
        _pipeQueue?.CompleteAdding();
    }
}
