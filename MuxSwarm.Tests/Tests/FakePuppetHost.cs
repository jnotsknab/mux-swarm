using MuxSwarm.Engine.Puppet;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// In-memory Puppet host for tests: fixed monitors, a synthetic screen (pixels the test can paint), recorded actions
/// instead of real input. Never touches the real mouse, keyboard or screen.
/// </summary>
internal sealed class FakePuppetHost : IPuppetHost
{
    public List<ScreenRect> Screens { get; } = [new ScreenRect(0, 0, 2560, 1440)];
    public List<(PuppetAction Action, int X, int Y, int X2, int Y2)> Performed { get; } = [];
    public List<(int Count, bool On)> Borders { get; } = [];
    public Func<int, int, int> ProcessAtFn { get; set; } = (_, _) => 0;
    public PuppetWindow Front { get; set; } = new(1, 100, "Notepad");
    public long UserIdleMs { get; set; } = long.MaxValue;
    public Func<int, bool> MuxFn { get; set; } = _ => false;
    public int Captures { get; private set; }
    /// <summary>The frame of every capture, in order (which monitor was looked at).</summary>
    public List<PuppetFrame> CapturedFrames { get; } = [];
    /// <summary>The pixels of every capture, in order.</summary>
    public List<PuppetPixels> CapturedPixels { get; } = [];
    /// <summary>Bounds per window handle (null/absent = unknown, like a minimized window).</summary>
    public Dictionary<long, ScreenRect> WindowRects { get; } = [];
    public (int X, int Y)? CursorAt { get; set; }
    /// <summary>Called on every capture before painting (e.g. an app that repaints a moment after input).</summary>
    public Action? OnCapture { get; set; }
    /// <summary>Called on every Perform (e.g. to change the screen or the foreground window like a real app would).</summary>
    public Action<PuppetAction, int, int>? OnPerform { get; set; }
    /// <summary>Paints the synthetic screen for a capture (frame-size BGRA). Default: solid grey, plus any painted boxes.</summary>
    public List<(int X, int Y, int W, int H, byte B, byte G, byte R)> Boxes { get; } = [];
    public bool Disposed { get; private set; }

    public IReadOnlyList<ScreenRect> Monitors => Screens;

    public PuppetPixels Capture(PuppetFrame frame)
    {
        Captures++;
        lock (CapturedFrames) CapturedFrames.Add(frame);
        OnCapture?.Invoke();
        int w = frame.FrameWidth, h = frame.FrameHeight;
        var px = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = 0x80; px[i + 1] = 0x80; px[i + 2] = 0x80; px[i + 3] = 0xFF; }
        lock (Boxes)
            foreach (var (bx, by, bw, bh, b, g, r) in Boxes)
                for (int y = Math.Max(0, by); y < Math.Min(h, by + bh); y++)
                    for (int x = Math.Max(0, bx); x < Math.Min(w, bx + bw); x++)
                    {
                        int i = (y * w + x) * 4;
                        px[i] = b; px[i + 1] = g; px[i + 2] = r;
                    }
        var shot = new PuppetPixels(px, w, h);
        lock (CapturedPixels) CapturedPixels.Add(shot);
        return shot;
    }

    public void Perform(PuppetAction action, int sx, int sy, int sx2, int sy2)
    {
        lock (Performed) Performed.Add((action, sx, sy, sx2, sy2));
        OnPerform?.Invoke(action, sx, sy);
    }

    public int ProcessAt(int sx, int sy) => ProcessAtFn(sx, sy);
    public PuppetWindow Foreground() => Front;
    public bool IsMuxProcess(int pid) => MuxFn(pid);
    public long MsSinceUserInput() => UserIdleMs;
    public event Action? StopRequested;
    public void PressStopHotkey() => StopRequested?.Invoke();
    public void ShowBorder(IReadOnlyList<ScreenRect> monitors, bool on) => Borders.Add((monitors.Count, on));
    public ScreenRect? WindowBounds(long handle) => WindowRects.TryGetValue(handle, out var r) ? r : null;
    public (int X, int Y)? Cursor() => CursorAt;
    public void Dispose() => Disposed = true;
}
