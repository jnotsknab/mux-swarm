using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MuxSwarm.Engine.Puppet;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Windows Puppet adapter. These tests NEVER move the real cursor or type: SendInput is replaced by a recorder, and the
/// host is built without hooks, hotkey or border. They check the INPUT events built for each action, key parsing, a
/// tiny real screen capture, monitors and the Mux process facts. Skipped (pass trivially) off Windows.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPuppetHostTests
{
    private static readonly ScreenRect Virt = new(-1920, 0, 4480, 1440);

    [Fact]
    public void Click_IsAbsoluteVirtualDeskMoveThenDownUp_AllTagged()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ev = WindowsPuppetHost.BuildInput(new PuppetAction(PuppetActionKind.Click), 320, 720, 0, 0, Virt);
        Assert.Equal(3, ev.Length);
        var move = ev[0].U.mi;
        Assert.Equal(Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK, move.dwFlags);
        Assert.InRange(move.dx, 32760, 32775);                // (320 - -1920) / 4479 of 65535: the middle
        Assert.InRange(move.dy, 32765, 32790);
        Assert.Equal(Win32.MOUSEEVENTF_LEFTDOWN, ev[1].U.mi.dwFlags);
        Assert.Equal(Win32.MOUSEEVENTF_LEFTUP, ev[2].U.mi.dwFlags);
        Assert.All(ev, e => Assert.Equal(Win32.PuppetTag, e.type == Win32.INPUT_MOUSE ? e.U.mi.dwExtraInfo : e.U.ki.dwExtraInfo));
    }

    [Fact]
    public void Corners_MapToZeroAnd65535()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tl = WindowsPuppetHost.BuildInput(new PuppetAction(PuppetActionKind.Move), -1920, 0, 0, 0, Virt)[0].U.mi;
        var br = WindowsPuppetHost.BuildInput(new PuppetAction(PuppetActionKind.Move), 2559, 1439, 0, 0, Virt)[0].U.mi;
        Assert.Equal((0, 0), (tl.dx, tl.dy));
        Assert.Equal((65535, 65535), (br.dx, br.dy));
    }

    [Fact]
    public void Type_IsUnicodeDownUp_AndNewlineIsEnter()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ev = WindowsPuppetHost.BuildInput(new PuppetAction(PuppetActionKind.Type) { Text = "hé\n" }, 0, 0, 0, 0, Virt);
        Assert.Equal(6, ev.Length);
        Assert.Equal('h', ev[0].U.ki.wScan);
        Assert.Equal(Win32.KEYEVENTF_UNICODE, ev[0].U.ki.dwFlags);
        Assert.Equal(Win32.KEYEVENTF_UNICODE | Win32.KEYEVENTF_KEYUP, ev[1].U.ki.dwFlags);
        Assert.Equal('é', ev[2].U.ki.wScan);
        Assert.Equal(Win32.VK_RETURN, ev[4].U.ki.wVk);
        Assert.Equal(Win32.KEYEVENTF_KEYUP, ev[5].U.ki.dwFlags);
    }

    [Fact]
    public void Keypress_ModifiersWrapTheMainKey()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ev = WindowsPuppetHost.BuildInput(new PuppetAction(PuppetActionKind.Keypress) { Keys = "ctrl+shift+s" }, 0, 0, 0, 0, Virt);
        Assert.Equal(new ushort[] { Win32.VK_CONTROL, Win32.VK_SHIFT, (ushort)'S', (ushort)'S', Win32.VK_SHIFT, Win32.VK_CONTROL },
            ev.Select(e => e.U.ki.wVk).ToArray());
        Assert.Equal(0u, ev[0].U.ki.dwFlags);
        Assert.Equal(Win32.KEYEVENTF_KEYUP, ev[5].U.ki.dwFlags);
        var end = WindowsPuppetHost.BuildInput(new PuppetAction(PuppetActionKind.Keypress) { Keys = "end" }, 0, 0, 0, 0, Virt);
        Assert.Equal(Win32.KEYEVENTF_EXTENDEDKEY, end[0].U.ki.dwFlags);
    }

    [Theory]
    [InlineData("enter", 0x0D)]
    [InlineData("F5", 0x74)]
    [InlineData("pagedown", 0x22)]
    [InlineData("a", 'A')]
    [InlineData("7", '7')]
    public void ParseCombo_MainKeys(string combo, int vk)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal((ushort)vk, WindowsPuppetHost.ParseCombo(combo).Main);
    }

    [Theory]
    [InlineData("ctrl+nosuchkey")]
    [InlineData("hyper+a")]
    [InlineData("")]
    public void ParseCombo_RejectsUnknown(string combo)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Throws<ArgumentException>(() => WindowsPuppetHost.ParseCombo(combo));
    }

    [Fact]
    public void ScrollAndDrag_Shape()
    {
        if (!OperatingSystem.IsWindows()) return;
        var sc = WindowsPuppetHost.BuildInput(new PuppetAction(PuppetActionKind.Scroll) { Amount = 2 }, 0, 0, 0, 0, Virt);
        Assert.Equal(Win32.MOUSEEVENTF_WHEEL, sc[1].U.mi.dwFlags);
        Assert.Equal(-240, unchecked((int)sc[1].U.mi.mouseData));   // positive amount = scroll down
        var dr = WindowsPuppetHost.BuildInput(new PuppetAction(PuppetActionKind.Drag), 0, 0, 100, 100, Virt);
        Assert.Equal(new[] { Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK, Win32.MOUSEEVENTF_LEFTDOWN,
            Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK, Win32.MOUSEEVENTF_LEFTUP },
            dr.Select(e => e.U.mi.dwFlags).ToArray());
    }

    [Fact]
    public void Host_PerformUsesTheRecorder_NeverTheRealSendInput()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var host = new WindowsPuppetHost("ctrl+alt+end", installHooks: false);
        var sent = new List<Win32.INPUT[]>();
        host.SendInputFn = b => { sent.Add(b); return (uint)b.Length; };
        host.Perform(new PuppetAction(PuppetActionKind.Click), 5, 5, 0, 0);
        Assert.Single(sent);
        host.SendInputFn = b => 0;   // Windows refusing input (UIPI / secure desktop) is reported, not ignored
        Assert.Throws<InvalidOperationException>(() => host.Perform(new PuppetAction(PuppetActionKind.Click), 5, 5, 0, 0));
    }

    [Fact]
    public void MuxProcessTree_StopsAtTheShell_AndAtAReusedParentId()
    {
        if (!OperatingSystem.IsWindows()) return;
        // self 100 -> terminal 50 -> shell 10 (explorer) -> 4: explorer and above are not Mux.
        var parents = new Dictionary<int, int> { [100] = 50, [50] = 10, [10] = 8, [8] = 4 };
        var starts = new Dictionary<int, long> { [100] = 300, [50] = 200, [10] = 100, [8] = 50 };
        var set = WindowsPuppetHost.MuxProcessTree(100, shell: 10, p => parents.TryGetValue(p, out var x) ? x : null, p => starts.TryGetValue(p, out var t) ? t : null);
        Assert.Equal(new HashSet<int> { 100, 50 }, set);

        // The terminal's recorded parent 70 exited and its id now belongs to an app started later: stop there.
        parents = new() { [100] = 50, [50] = 70, [70] = 60 };
        starts = new() { [100] = 300, [50] = 200, [70] = 900, [60] = 10 };
        set = WindowsPuppetHost.MuxProcessTree(100, shell: 1, p => parents.TryGetValue(p, out var x) ? x : null, p => starts.TryGetValue(p, out var t) ? t : null);
        Assert.Equal(new HashSet<int> { 100, 50 }, set);
    }

    [Fact]
    public void PhysicalPixels_MakesTheThreadPerMonitorAware_ThenRestores()
    {
        if (!OperatingSystem.IsWindows()) return;
        var before = GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext());
        using (PhysicalPixels.Enter())
            Assert.Equal(2, GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext()));   // DPI_AWARENESS_PER_MONITOR_AWARE
        Assert.Equal(before, GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext()));
    }

    [Fact]
    public void EveryScreenCoordinateEntryPoint_RunsInPhysicalPixels()
    {
        // Monitors, Capture, Perform and ProcessAt (the own-window check) must all use the same coordinate space.
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "Engine", "Puppet", "WindowsPuppetHost.cs"));
        foreach (var member in new[] { "public IReadOnlyList<ScreenRect> Monitors", "public PuppetPixels Capture(", "public void Perform(", "public int ProcessAt(" })
        {
            int at = src.IndexOf(member, StringComparison.Ordinal);
            Assert.True(at >= 0, member);
            Assert.Contains("PhysicalPixels.Enter()", src.Substring(at, Math.Min(400, src.Length - at)));
        }
    }

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    [DllImport("user32.dll")] private static extern IntPtr GetThreadDpiAwarenessContext();
    [DllImport("user32.dll")] private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr ctx);

    [Fact]
    public void Host_MonitorsCaptureAndFacts()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var host = new WindowsPuppetHost("ctrl+alt+end", installHooks: false);
        var mons = host.Monitors;
        if (mons.Count == 0) return;                     // a service session with no display: nothing to capture
        Assert.True(mons[0].Width > 0 && mons[0].Height > 0);
        // Tiny capture of a 16x16 corner, scaled to 8x8: real pixels, never written to disk.
        var px = host.Capture(new PuppetFrame(mons[0].Left, mons[0].Top, 16, 16, 8, 8));
        Assert.Equal((8, 8, 8 * 8 * 4), (px.Width, px.Height, px.Bgra.Length));
        Assert.True(host.IsMuxProcess(Environment.ProcessId));
        Assert.False(host.IsMuxProcess(0));
        _ = host.Foreground();                           // no throw, even with no foreground window
        _ = host.FocusIsPassword();
        Assert.True(host.MsSinceUserInput() > 0);        // without hooks nothing counts as user input
    }

    [Fact]
    public void InputStructSize_MatchesWin32()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(IntPtr.Size == 8 ? 40 : 28, Marshal.SizeOf<Win32.INPUT>());
    }

    [Fact]
    public void Input_MarshalsMouseFlagsToNative_TheBytesSendInputReads()
    {
        // The records above check the managed structs, but SendInput reads the MARSHALLED bytes. A non-blittable field
        // (KEYBDINPUT.wScan as char) made the union marshal field-by-field and zeroed mouse dwFlags: every mouse action
        // was a silent no-op on a real desktop while it reported Done. Check what native code actually receives.
        if (!OperatingSystem.IsWindows()) return;
        var ev = WindowsPuppetHost.BuildInput(new PuppetAction(PuppetActionKind.Click), 320, 720, 0, 0, Virt);
        int size = Marshal.SizeOf<Win32.INPUT>();
        Assert.Equal(IntPtr.Size == 8 ? 40 : 28, size);                       // the size SendInput expects
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(ev[0], buf, false);
            int unionOffset = IntPtr.Size == 8 ? 8 : 4;                       // type (uint) + padding to pointer alignment
            Assert.Equal((int)Win32.INPUT_MOUSE, Marshal.ReadInt32(buf, 0));
            Assert.Equal(ev[0].U.mi.dx, Marshal.ReadInt32(buf, unionOffset + 0));
            Assert.Equal(ev[0].U.mi.dy, Marshal.ReadInt32(buf, unionOffset + 4));
            Assert.Equal((int)ev[0].U.mi.dwFlags, Marshal.ReadInt32(buf, unionOffset + 12));   // dx, dy, mouseData, dwFlags
            Assert.NotEqual(0, Marshal.ReadInt32(buf, unionOffset + 12));
            Marshal.StructureToPtr(ev[1], buf, true);
            Assert.Equal((int)Win32.MOUSEEVENTF_LEFTDOWN, Marshal.ReadInt32(buf, unionOffset + 12));
        }
        finally { Marshal.FreeHGlobal(buf); }
    }
}
