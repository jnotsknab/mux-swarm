using System.Diagnostics;

namespace MuxSwarm.Engine.Puppet;

/// <summary>
/// A screenshot for the model: the raw pixels, the frame they show (every action planned on this shot maps with this
/// frame, never with a session-wide one), which monitor that is, and the PNG, encoded on first use (so a live frame
/// that turns out unchanged is never encoded). Capture/encode timings go to the action log.
/// </summary>
internal sealed class PuppetShot(PuppetPixels pixels, PuppetFrame frame, string view = "")
{
    private byte[]? _image;

    public PuppetPixels Pixels { get; } = pixels;
    public PuppetFrame Frame { get; } = frame;
    /// <summary>Which screen area this is, for the model: <c>Monitor 2 of 3 (2560x1440)</c> (empty when unknown).</summary>
    public string View { get; } = view;
    public string MediaType => "image/png";
    /// <summary>Session clock (ms) when it was captured: the frame age of an action planned on it.</summary>
    public long CapturedAtMs { get; init; }
    /// <summary>How long the capture took.</summary>
    public double CaptureMs { get; init; }
    /// <summary>How long the PNG took, once encoded.</summary>
    public double? EncodeMs { get; private set; }
    /// <summary>True once <see cref="Image"/> was built.</summary>
    public bool IsEncoded => _image is not null;

    /// <summary>The PNG of <see cref="Pixels"/> (encoded on first use).</summary>
    public byte[] Image
    {
        get
        {
            if (_image is { } done) return done;
            long t = Stopwatch.GetTimestamp();
            var png = PuppetImage.Png(Pixels);
            EncodeMs = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            return _image = png;
        }
    }
}

/// <summary>The foreground (focused) top-level window: an opaque handle, its owning process and title.</summary>
internal readonly record struct PuppetWindow(long Handle, int Pid, string Title);

/// <summary>
/// What the OS must provide for Puppet: the screen area, a scaled capture, real input, what is under a point, and the
/// two safety signals (stop hotkey, physical user input). One implementation per OS; tests use a fake.
/// </summary>
internal interface IPuppetHost : IDisposable
{
    /// <summary>Monitors in virtual-screen pixels, primary first.</summary>
    IReadOnlyList<ScreenRect> Monitors { get; }

    /// <summary>Capture the frame's screen area scaled to its frame size, as raw pixels.</summary>
    PuppetPixels Capture(PuppetFrame frame);

    /// <summary>Perform one action at virtual-screen coordinates (already mapped and approved).</summary>
    void Perform(PuppetAction action, int sx, int sy, int sx2, int sy2);

    /// <summary>Process id owning the window under (<paramref name="sx"/>,<paramref name="sy"/>), or 0.</summary>
    int ProcessAt(int sx, int sy);

    /// <summary>The focused (foreground) top-level window (Handle 0 when none).</summary>
    PuppetWindow Foreground();

    /// <summary>True for a process id that is Mux itself or the terminal/app it runs in (its window counts as Mux's).</summary>
    bool IsMuxProcess(int pid);

    /// <summary>Milliseconds since the last PHYSICAL user input (Puppet's own injected input is excluded).</summary>
    long MsSinceUserInput();

    /// <summary>Raised (any thread) when the user presses the stop hotkey.</summary>
    event Action? StopRequested;

    /// <summary>Show or hide the "Puppet is in control" screen-edge border on the given monitors (excluded from capture).</summary>
    void ShowBorder(IReadOnlyList<ScreenRect> monitors, bool on);

    /// <summary>Bounds of a top-level window in virtual-screen pixels (null when unknown or minimized). Picks the monitor
    /// Puppet looks at by default.</summary>
    ScreenRect? WindowBounds(long handle) => null;

    /// <summary>The mouse cursor in virtual-screen pixels (null when unknown): the fallback for picking the monitor.</summary>
    (int X, int Y)? Cursor() => null;
}

/// <summary>The host for this OS, or null with a reason.</summary>
internal static class PuppetHosts
{
    /// <summary>Test seam: replaces the OS host.</summary>
    internal static Func<PuppetConfig, IPuppetHost>? Override;

    /// <summary>Create the host for this OS (with the stop hotkey from <paramref name="cfg"/>), or explain why there is none.</summary>
    public static IPuppetHost? Create(PuppetConfig cfg, out string? why)
    {
        why = null;
        if (Override is { } o) return o(cfg);
        if (!Supported(out why)) return null;
        return OperatingSystem.IsWindows() ? CreateWindows(cfg, out why) : null;
    }

    /// <summary>True when this OS has a Puppet host (or a test host is set); otherwise <paramref name="why"/> says so.</summary>
    public static bool Supported(out string? why)
    {
        why = null;
        if (Override is not null || OperatingSystem.IsWindows()) return true;
        why = PlatformContext.IsMac
            ? "Puppet is not supported on macOS yet."
            : "Puppet is not supported on Linux yet (Windows only for now).";
        return false;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IPuppetHost? CreateWindows(PuppetConfig cfg, out string? why)
    {
        why = null;
        try { return new WindowsPuppetHost(cfg.StopHotkey); }
        catch (Exception ex) { why = "Puppet could not start: " + ex.Message; return null; }
    }
}
