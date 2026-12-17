using System.Runtime.Versioning;
using System.Text.Json;
using MuxSwarm.Engine.Puppet;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Fixes from the 2026-12-16 desktop end-to-end run: drags that apps can see (held press, the whole path, small timed
/// steps), modifier keys on mouse actions, more key names, a batch that never fails as a bare tool error, pop-up menus in
/// the element list, and Enter in typed text. Never touches the real cursor: SendInput is a recorder, sleeps are no-ops.
/// </summary>
public sealed class PuppetE2EFixTests
{
    private static readonly ScreenRect Virt = new(0, 0, 1920, 1080);
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static PuppetSession Session(IPuppetHost host) =>
        new(host, new PuppetConfig { MaxEdge = 1920 }, new PuppetGate(0, () => [], _ => false), null) { Sleep = _ => { } };

    // ---------------------------------------------------------------- 1. drag

    [Fact]
    public void Parse_DragKeepsEveryPathPoint_AndModifiers()
    {
        var a = PuppetTools.ParseActions(J("""[{"type":"drag","path":[[10,10],[40,10],[40,90],[200,90]],"keys":"ctrl"}]"""))[0];
        Assert.Equal((10, 10, 200, 90), (a.X, a.Y, a.X2, a.Y2));
        Assert.Equal([(40, 10), (40, 90)], a.Via!);
        Assert.Equal("ctrl", a.Modifiers);
        Assert.Contains("via 2 point(s)", a.Describe());
    }

    [Fact]
    public void DragPath_FollowsTheCorners_EndsExactly_AndStaysBounded()
    {
        var pts = WindowsPuppetHost.DragPath(0, 0, [(100, 0)], 100, 100);
        Assert.Equal((100, 100), pts[^1]);
        Assert.Contains(pts, p => p.X == 100 && p.Y < 60);          // goes along the top edge first, not the diagonal
        Assert.DoesNotContain(pts, p => p.X < 90 && p.Y > 10);      // never cuts the corner
        Assert.InRange(pts.Count, 3, WindowsPuppetHost.DragSteps);
        Assert.True(pts[0].X <= 6 && pts[0].Y == 0, $"first move is a small nudge, got {pts[0]}");
        var far = WindowsPuppetHost.DragPath(0, 0, null, 1900, 1000);
        Assert.InRange(far.Count, 2, WindowsPuppetHost.DragSteps);   // long drags stay at a bounded number of moves
        Assert.Equal([(5, 5)], WindowsPuppetHost.DragPath(5, 5, null, 5, 5));
    }

    [Fact]
    public void DragPath_LandsOnEveryViaPoint_EvenOnLongPaths()
    {
        // A via point marks a target to pass over (a tab, a folder): it must be landed on, not skipped by even spacing.
        var pts = WindowsPuppetHost.DragPath(0, 0, [(600, 0)], 600, 400);
        Assert.Contains((600, 0), pts);
        Assert.Equal((600, 400), pts[^1]);
        Assert.InRange(pts.Count, 3, WindowsPuppetHost.DragSteps);
        var many = WindowsPuppetHost.DragPath(0, 0, [(500, 0), (500, 500), (0, 500)], 0, 900);
        Assert.Contains((500, 0), many); Assert.Contains((500, 500), many); Assert.Contains((0, 500), many);
        Assert.InRange(many.Count, 5, WindowsPuppetHost.DragSteps);
    }

    [Fact]
    public void DragSteps_PressHoldThenStepsThenRelease()
    {
        if (!OperatingSystem.IsWindows()) return;
        var steps = WindowsPuppetHost.BuildSteps(new PuppetAction(PuppetActionKind.Drag), 100, 100, 400, 100, Virt);
        Assert.Equal(Win32.MOUSEEVENTF_LEFTDOWN, steps[1].Events.Single().U.mi.dwFlags);
        Assert.Equal(WindowsPuppetHost.DragHoldMs, steps[1].PauseMs);            // holds before moving
        var moves = steps.Skip(2).Take(steps.Count - 3).ToList();
        Assert.True(moves.Count >= 3, $"expected several moves, got {moves.Count}");
        Assert.All(moves, m => Assert.True(m.PauseMs > 0));                      // spread over time
        Assert.Equal(Win32.MOUSEEVENTF_LEFTUP, steps[^1].Events.Single().U.mi.dwFlags);
        Assert.Equal(WindowsPuppetHost.DragDropMs, steps[^2].PauseMs);           // settles on the drop target
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Host_DragIsSentAsTimedSteps_AndAFailureNeverLeavesTheButtonDown()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var host = new WindowsPuppetHost("ctrl+alt+end", installHooks: false);
        var sent = new List<Win32.INPUT[]>(); var slept = new List<int>();
        host.SendInputFn = b => { sent.Add(b); return (uint)b.Length; };
        host.SleepFn = slept.Add;
        host.Perform(new PuppetAction(PuppetActionKind.Drag), 10, 10, 300, 10);
        Assert.True(sent.Count >= 5, $"a drag must be several SendInput calls, got {sent.Count}");
        Assert.Contains(WindowsPuppetHost.DragHoldMs, slept);

        // Windows refuses input half way: the button is released before the error surfaces.
        sent.Clear(); int calls = 0;
        host.SendInputFn = b => { sent.Add(b); return ++calls == 3 ? 0u : (uint)b.Length; };
        Assert.Throws<InvalidOperationException>(() => host.Perform(new PuppetAction(PuppetActionKind.Drag) { Modifiers = "shift" }, 10, 10, 300, 10));
        var last = sent[^1];
        Assert.Contains(last, e => e.type == Win32.INPUT_MOUSE && e.U.mi.dwFlags == Win32.MOUSEEVENTF_LEFTUP);
        Assert.Contains(last, e => e.type == Win32.INPUT_KEYBOARD && e.U.ki.wVk == Win32.VK_SHIFT && e.U.ki.dwFlags == Win32.KEYEVENTF_KEYUP);
        // The drag is cancelled (Esc while the button is down) BEFORE the button goes up, so nothing is dropped mid-path.
        int esc = Array.FindIndex(last, e => e.type == Win32.INPUT_KEYBOARD && e.U.ki.wVk == 0x1B && e.U.ki.dwFlags == 0);
        int up = Array.FindIndex(last, e => e.type == Win32.INPUT_MOUSE && e.U.mi.dwFlags == Win32.MOUSEEVENTF_LEFTUP);
        Assert.True(esc >= 0 && esc < up, $"Esc ({esc}) must come before left-up ({up})");
        int modUp = Array.FindIndex(last, e => e.type == Win32.INPUT_KEYBOARD && e.U.ki.wVk == Win32.VK_SHIFT && e.U.ki.dwFlags == Win32.KEYEVENTF_KEYUP);
        Assert.True(modUp >= 0 && modUp < esc, $"held modifiers ({modUp}) must be released before Esc ({esc}): ctrl+Esc / alt+Esc are system shortcuts");
    }

    [Fact]
    public void Session_MapsTheDragPathToScreenPixels_AndTheGateChecksEveryPoint()
    {
        var host = new FakePuppetHost { Screens = { } };
        host.Screens.Clear(); host.Screens.Add(new ScreenRect(0, 0, 3840, 2160));   // frame 1920x1080: scale 2
        using var s = Session(host);
        s.Capture();
        var r = s.ActBatch(PuppetTools.ParseActions(J("""[{"type":"drag","path":[[10,10],[50,10],[100,100]]}]""")));
        Assert.True(r.Steps[0].Done, r.Steps[0].Message);
        var via = host.Performed.Single().Action.ScreenVia!;
        Assert.InRange(via[0].X, 100, 102);                                         // 50 -> ~101 on a 2x screen
        var bad = s.ActBatch(PuppetTools.ParseActions(J("""[{"type":"drag","path":[[10,10],[5000,10],[100,100]]}]""")));
        Assert.Contains("(5000,10) is outside", bad.Steps[0].Message);
        Assert.Single(host.Performed);                                              // refused before any input
    }

    // ---------------------------------------------------------------- 2. modifiers on mouse actions

    [Fact]
    public void Parse_ModifiersOnClickAndScroll_RejectsNonModifiers()
    {
        var a = PuppetTools.ParseActions(J("""
            [{"type":"scroll","x":5,"y":5,"scroll_y":-2,"keys":"ctrl"},
             {"type":"click","x":5,"y":5,"keys":["ctrl","shift"]},
             {"type":"click","element":"e3","modifiers":"shift"},
             {"type":"click","x":5,"y":5}]
            """));
        Assert.Equal(["ctrl", "ctrl+shift", "shift", null], a.Select(x => x.Modifiers).ToArray());
        Assert.StartsWith("ctrl+scroll", a[0].Describe());
        var ex = Assert.Throws<FormatException>(() => PuppetTools.ParseActions(J("""[{"type":"click","x":1,"y":1,"keys":"a"}]""")));
        Assert.Contains("not a modifier", ex.Message);
    }

    [Fact]
    public void ModifiersWrapTheMouseAction()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ev = WindowsPuppetHost.BuildSteps(new PuppetAction(PuppetActionKind.Scroll) { Amount = -1, Modifiers = "ctrl" }, 50, 50, 0, 0, Virt)
            .Single().Events;
        Assert.Equal(Win32.VK_CONTROL, ev[0].U.ki.wVk);
        Assert.Equal(0u, ev[0].U.ki.dwFlags);                                        // ctrl down first
        Assert.Contains(ev, e => e.type == Win32.INPUT_MOUSE && e.U.mi.dwFlags == Win32.MOUSEEVENTF_WHEEL);
        Assert.Equal((Win32.VK_CONTROL, Win32.KEYEVENTF_KEYUP), (ev[^1].U.ki.wVk, ev[^1].U.ki.dwFlags));   // released last
        var plain = WindowsPuppetHost.BuildSteps(new PuppetAction(PuppetActionKind.Click), 50, 50, 0, 0, Virt).Single().Events;
        Assert.All(plain, e => Assert.Equal(Win32.INPUT_MOUSE, e.type));
    }

    // ---------------------------------------------------------------- 3. key names

    [Theory]
    [InlineData("equal", 0xBB)]
    [InlineData("ctrl+equal", 0xBB)]
    [InlineData("plus", 0xBB)]
    [InlineData("add", 0x6B)]
    [InlineData("numpad_add", 0x6B)]
    [InlineData("ctrl+numpad_add", 0x6B)]
    [InlineData("subtract", 0x6D)]
    [InlineData("numpad_subtract", 0x6D)]
    [InlineData("multiply", 0x6A)]
    [InlineData("divide", 0x6F)]
    [InlineData("decimal", 0x6E)]
    [InlineData("numpad0", 0x60)]
    [InlineData("numpad_7", 0x67)]
    [InlineData("oem_plus", 0xBB)]
    [InlineData("oem_3", 0xC0)]
    [InlineData("capslock", 0x14)]
    [InlineData("printscreen", 0x2C)]
    [InlineData("backslash", 0xDC)]
    public void ParseCombo_MoreKeyNames(string combo, int vk)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal((ushort)vk, WindowsPuppetHost.ParseCombo(combo).Main);
    }

    // ---------------------------------------------------------------- 4. never a bare "Function failed"

    private sealed class FlakyHost : IPuppetHost, IPuppetUiTree
    {
        public readonly FakePuppetHost Inner = new();
        public bool FailCapture, FailElements, FailPerform, FailIdle;
        public IReadOnlyList<PuppetElement> Elements() => FailElements ? throw new System.Runtime.InteropServices.COMException("UIA busy") : [];
        public IReadOnlyList<ScreenRect> Monitors => Inner.Monitors;
        public PuppetPixels Capture(PuppetFrame f) => FailCapture ? throw new InvalidOperationException("screen capture failed (a menu has the desktop)") : Inner.Capture(f);
        public void Perform(PuppetAction a, int sx, int sy, int sx2, int sy2)
        {
            if (FailPerform) throw new NullReferenceException("host glitch");
            Inner.Perform(a, sx, sy, sx2, sy2);
        }
        public int ProcessAt(int x, int y) => 0;
        public PuppetWindow Foreground() => Inner.Front;
        public bool IsMuxProcess(int pid) => false;
        public long MsSinceUserInput() => FailIdle ? throw new NullReferenceException("host glitch") : long.MaxValue;
        public event Action? StopRequested { add { } remove { } }
        public void ShowBorder(IReadOnlyList<ScreenRect> m, bool on) { }
        public void Dispose() { }
    }

    [Fact]
    public void Batch_ScreenshotFailsAfterTheActions_StepsAreStillReported()
    {
        var host = new FlakyHost();
        using var s = Session(host);
        s.Capture();
        host.FailCapture = true;                       // e.g. a shell menu or modal right after the click
        var r = s.ActBatch([new PuppetAction(PuppetActionKind.Keypress) { Keys = "delete" }, new PuppetAction(PuppetActionKind.RightClick) { X = 5, Y = 5 }]);
        Assert.Equal(2, host.Inner.Performed.Count);   // both ran
        Assert.All(r.Steps, st => Assert.True(st.Done, st.Message));
        Assert.Null(r.Shot);
        Assert.Contains("could not take a screenshot (screen capture failed", r.Text());
        Assert.Contains("1. Done: keypress delete.", r.Text());
    }

    [Fact]
    public void Batch_ElementReadFails_ScreenshotStillReturned()
    {
        var host = new FlakyHost();
        using var s = Session(host);
        s.Capture();
        host.FailElements = true;
        var r = s.ActBatch([new PuppetAction(PuppetActionKind.Click) { X = 5, Y = 5 }]);
        Assert.NotNull(r.Shot);
        Assert.True(r.Steps[0].Done);
    }

    [Fact]
    public void Batch_UnexpectedHostException_StopsTheBatchWithItsMessage()
    {
        var host = new FlakyHost();
        using var s = Session(host);
        s.Capture();
        host.FailIdle = true;                          // throws outside Perform (the user-input check), not caught there
        var r = s.ActBatch([new PuppetAction(PuppetActionKind.Click) { X = 5, Y = 5 }, new PuppetAction(PuppetActionKind.Click) { X = 6, Y = 6 }]);
        Assert.Contains("Failed: click (5,5): host glitch", r.Steps[0].Message);
        Assert.Contains("Skipped the remaining 1", r.Steps[1].Message);
        Assert.NotNull(r.Shot);                        // still returns the screenshot
        Assert.Empty(host.Inner.Performed);
        host.FailIdle = false; host.FailPerform = true; // Perform's own errors keep their old "Failed:" path
        Assert.Contains("Failed: click (5,5): host glitch", s.ActBatch([new PuppetAction(PuppetActionKind.Click) { X = 5, Y = 5 }]).Steps[0].Message);
    }

    [Fact]
    public void Diff_DuplicateLookalikeElements_DoNotThrow()
    {
        var frame = PuppetFrame.For(new ScreenRect(0, 0, 1000, 800), 1280);
        PuppetElement El(string name) => new("", "button", name, null, new ScreenRect(10, 10, 20, 20), true);
        var before = PuppetUi.Assign([El(""), El("")], null);            // two unnamed buttons on the same spot
        var after = PuppetUi.Assign([El(""), El(""), El("OK")], before);
        var d = PuppetUi.Diff(before, after, frame);
        Assert.Contains("+ ", d);
        Assert.Contains("\"OK\"", d);
    }

    // ---------------------------------------------------------------- 5. pop-up menus in the element list

    [Fact]
    public void PopupsToRead_OpenMenusAndTheFrontAppsPopups_AboveTheFrontWindow()
    {
        var front = new PuppetWindow(10, 500, "notes.txt - Notepad++");
        var z = new List<PuppetTopWindow>
        {
            new(1, 999, "tooltips_class32", new ScreenRect(0, 0, 50, 20), true, true),          // tooltip: skipped
            new(2, 777, "#32768", new ScreenRect(400, 300, 200, 300), true, true),               // shell-owned menu: read
            new(3, 500, "Xaml_WindowedPopupClass", new ScreenRect(300, 300, 200, 100), true, false), // app's flyout: read
            new(4, 600, "Chrome_WidgetWin_1", new ScreenRect(0, 0, 800, 600), false, false),    // another app: skipped
            new(10, 500, "Notepad++", new ScreenRect(0, 0, 1600, 900), false, false),          // the front window
            new(11, 500, "#32768", new ScreenRect(0, 0, 10, 10), true, true),                    // below the front: skipped
        };
        Assert.Equal([2L, 3L], PuppetUi.PopupsToRead(front, z));
        var many = Enumerable.Range(100, 6).Select(i => new PuppetTopWindow(i, 1, "#32768", new ScreenRect(0, 0, 10, 10), true, true)).ToList();
        Assert.Equal(PuppetUi.MaxPopups, PuppetUi.PopupsToRead(new PuppetWindow(1, 1, ""), many).Count);
    }

    // ---------------------------------------------------------------- 6. Enter in typed text

    [Theory]
    [InlineData("ab\n")]
    [InlineData("ab\r\n")]
    [InlineData("ab\r")]
    public void Type_TrailingNewlineIsAnEnterKeyWithItsScanCode(string text)
    {
        if (!OperatingSystem.IsWindows()) return;
        var ev = WindowsPuppetHost.BuildInput(new PuppetAction(PuppetActionKind.Type) { Text = text }, 0, 0, 0, 0, Virt);
        Assert.Equal(6, ev.Length);
        Assert.Equal((Win32.VK_RETURN, (ushort)0x1C, 0u), (ev[4].U.ki.wVk, ev[4].U.ki.wScan, ev[4].U.ki.dwFlags));
        Assert.Equal(Win32.KEYEVENTF_KEYUP, ev[5].U.ki.dwFlags);
        Assert.DoesNotContain(ev, e => e.U.ki.wScan == '\r' && (e.U.ki.dwFlags & Win32.KEYEVENTF_UNICODE) != 0);   // never a raw CR char
    }
}
