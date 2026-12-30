namespace MuxSwarm.Engine.Puppet;

/// <summary>
/// The checks every Puppet action passes before it touches the real desktop. There are no approval prompts: once the
/// user turned Puppet on, the agent is in control. Refused: points outside the screenshot, typing a secret from Mux's
/// configuration, input into Mux's own window (or the terminal it runs in), and more than the per-minute rate limit.
/// Pure decision logic: the host supplies the facts.
/// </summary>
internal sealed class PuppetGate
{
    private readonly int _perMinute;
    private readonly Func<IEnumerable<string>> _secrets;
    private readonly Func<int, bool> _isMuxProcess;
    private readonly Queue<long> _recent = new();

    /// <param name="perMinute">Most actions per minute (0 = unlimited).</param>
    /// <param name="secrets">Values that must never be typed (provider keys, auth tokens).</param>
    /// <param name="isMuxProcess">True for a process id that belongs to Mux or the terminal it runs in.</param>
    public PuppetGate(int perMinute, Func<IEnumerable<string>> secrets, Func<int, bool> isMuxProcess)
    {
        _perMinute = perMinute;
        _secrets = secrets;
        _isMuxProcess = isMuxProcess;
    }

    /// <summary>Why <paramref name="a"/> is refused, or null to run it. <paramref name="nowMs"/> is a monotonic clock (rate limit).</summary>
    public string? Refusal(PuppetAction a, PuppetFrame frame, IPuppetHost host, long nowMs)
    {
        if (a.HasPoint && !frame.Contains(a.X, a.Y))
            return $"({a.X},{a.Y}) is outside the {frame.FrameWidth}x{frame.FrameHeight} screenshot";
        if (a.Kind == PuppetActionKind.Drag && !frame.Contains(a.X2, a.Y2))
            return $"({a.X2},{a.Y2}) is outside the {frame.FrameWidth}x{frame.FrameHeight} screenshot";
        if (a.Kind == PuppetActionKind.Drag && a.Via is { } via)
            foreach (var (vx, vy) in via)
                if (!frame.Contains(vx, vy)) return $"({vx},{vy}) is outside the {frame.FrameWidth}x{frame.FrameHeight} screenshot";
        if (a.Kind == PuppetActionKind.Type && ContainsSecret(a.Text))
            return "the text contains a secret from Mux's configuration; Puppet never types secrets";
        if (a.Kind == PuppetActionKind.Wait) return null;
        if (MuxWindow(a, frame, host) is { } mux) return mux;
        if (!TakeRateSlot(nowMs))
            return $"rate limit: more than {_perMinute} actions in a minute; wait and try again";
        return null;
    }

    /// <summary>Input aimed at Mux's own window (keys while it is in front, a point over it): refused, so the agent
    /// never types or clicks into the terminal it runs in.</summary>
    private string? MuxWindow(PuppetAction a, PuppetFrame frame, IPuppetHost host)
    {
        const string Why = "can't act on Mux's own window";
        if (a.Kind is PuppetActionKind.Type or PuppetActionKind.Keypress && _isMuxProcess(host.Foreground().Pid))
            return Why + " (it is in front): click the target window first";
        if (a.HasPoint && frame.ToScreen(a.X, a.Y) is var (sx, sy) && _isMuxProcess(host.ProcessAt(sx, sy)))
            return Why + $" (({a.X},{a.Y}) is on it): pick a point in another window";
        if (a.Kind == PuppetActionKind.Drag && frame.ToScreen(a.X2, a.Y2) is var (ex, ey) && _isMuxProcess(host.ProcessAt(ex, ey)))
            return Why + $" (({a.X2},{a.Y2}) is on it): pick a point in another window";
        return null;
    }

    private bool ContainsSecret(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var s in _secrets())
            if (!string.IsNullOrEmpty(s) && s.Length >= 8 && text.Contains(s, StringComparison.Ordinal)) return true;
        return false;
    }

    private bool TakeRateSlot(long nowMs)
    {
        if (_perMinute <= 0) return true;
        while (_recent.Count > 0 && nowMs - _recent.Peek() >= 60_000) _recent.Dequeue();
        if (_recent.Count >= _perMinute) return false;
        _recent.Enqueue(nowMs);
        return true;
    }
}
