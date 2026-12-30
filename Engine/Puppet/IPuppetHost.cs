namespace MuxSwarm.Engine.Puppet;

/// <summary>A screenshot for the model: encoded image bytes (frame size) plus its media type, frame and raw pixels.</summary>
internal sealed record PuppetShot(byte[] Image, string MediaType, PuppetFrame Frame, PuppetPixels Pixels);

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
