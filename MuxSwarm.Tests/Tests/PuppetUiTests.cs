using System.Diagnostics;
using MuxSwarm.Engine.Puppet;

namespace MuxSwarm.Tests.Tests;

/// <summary>Puppet element view: compact list, stable ids, diff, click-by-id through the session (fake host), and a
/// read-only UI Automation read of a window the test starts itself (Windows only; never sends input).</summary>
public sealed class PuppetUiTests
{
    private sealed class TreeHost : IPuppetHost, IPuppetUiTree
    {
        public readonly FakePuppetHost Inner = new();
        public List<PuppetElement> Tree { get; set; } = [];
        public IReadOnlyList<PuppetElement> Elements() => Tree;
        public IReadOnlyList<ScreenRect> Monitors => Inner.Monitors;
        public PuppetPixels Capture(PuppetFrame f) => Inner.Capture(f);
        public void Perform(PuppetAction a, int sx, int sy, int sx2, int sy2) => Inner.Perform(a, sx, sy, sx2, sy2);
        public int ProcessAt(int x, int y) => 0;
        public PuppetWindow Foreground() => Inner.Front;
        public bool FocusIsPassword() => false;
        public bool IsMuxProcess(int pid) => false;
        public long MsSinceUserInput() => long.MaxValue;
        public event Action? StopRequested { add { } remove { } }
        public void ShowBorder(IReadOnlyList<ScreenRect> m, bool on) { }
        public void Dispose() { }
    }

    private static PuppetElement El(string role, string name, int x, int y, int w = 80, int h = 24, string? value = null, bool enabled = true) =>
        new("", role, name, value, new ScreenRect(x, y, w, h), enabled);

    private static PuppetSession Session(IPuppetHost host) =>
        new(host, new PuppetConfig { MaxEdge = 1280 }, new PuppetGate("none", 0, () => [], _ => false), _ => true, null) { Sleep = _ => { } };

    [Fact]
    public void List_IsCompact_InFrameCoordinates_SkipsOffArea()
    {
        var frame = PuppetFrame.For(new ScreenRect(0, 0, 2560, 1440), 1280);   // scale 0.5
        var els = PuppetUi.Assign([El("button", "Save", 200, 100), El("edit", "Name", 400, 300, value: "Ann"), El("button", "Far", 9000, 9000)], null);
        var text = PuppetUi.List(els, frame);
        Assert.Contains("e1 button \"Save\" [100,50,40,12]", text);
        Assert.Contains("e2 edit \"Name\" = \"Ann\" [200,150,40,12]", text);
        Assert.DoesNotContain("Far", text);
    }

    [Fact]
    public void Assign_KeepsIdsForSameElements_NewOnesGetNewIds()
    {
        var a = PuppetUi.Assign([El("button", "OK", 10, 10), El("button", "Cancel", 100, 10)], null);
        var b = PuppetUi.Assign([El("button", "Cancel", 100, 10), El("checkbox", "Remember", 10, 50), El("button", "OK", 10, 10)], a);
        Assert.Equal("e2", b[0].Id);
        Assert.Equal("e3", b[1].Id);
        Assert.Equal("e1", b[2].Id);
    }

    [Fact]
    public void Diff_SameRoleNameAndCell_DoesNotThrow()
    {
        // Two unnamed buttons starting in the same 8 px cell (nested/split buttons): the role/name/position key repeats.
        var frame = PuppetFrame.For(new ScreenRect(0, 0, 1000, 800), 1280);
        var before = PuppetUi.Assign([El("button", "", 10, 10, w: 40), El("button", "", 12, 12, w: 20)], null);
        var after = PuppetUi.Assign([El("button", "", 10, 10, w: 40), El("button", "", 12, 12, w: 20), El("button", "OK", 300, 10)], before);
        var d = PuppetUi.Diff(before, after, frame);
        Assert.Contains("+ ", d);
        Assert.Contains("\"OK\"", d);
    }

    [Fact]
    public void UiaReads_RunOffTheHotkeyAndHookThread()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var host = new WindowsPuppetHost("ctrl+alt+end", installHooks: false);
        _ = host.Elements();
        Assert.NotEqual(0, host.TreeThreadId);
        Assert.NotEqual(Environment.CurrentManagedThreadId, host.TreeThreadId);
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "Engine", "Puppet", "WindowsPuppetHost.cs"));
        Assert.DoesNotContain("WM_APP_TREE", src);   // the message loop no longer runs UIA work
    }

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    [Fact]
    public void Diff_ReportsAddedRemovedAndChanged()
    {
        var frame = PuppetFrame.For(new ScreenRect(0, 0, 1000, 800), 1280);
        var before = PuppetUi.Assign([El("button", "Next", 10, 10), El("edit", "Search", 10, 50, value: ""), El("button", "Go", 10, 90)], null);
        var after = PuppetUi.Assign([El("button", "Next", 10, 10, enabled: false), El("edit", "Search", 10, 50, value: "cats"), El("link", "Result 1", 10, 130)], before);
        var d = PuppetUi.Diff(before, after, frame);
        Assert.Contains("+ e4 link \"Result 1\"", d);
        Assert.Contains("- button \"Go\"", d);
        Assert.Contains("~ e2 edit \"Search\" value \"\" -> \"cats\"", d);
        Assert.Contains("~ e1 button \"Next\" now disabled", d);
        Assert.Equal("Elements: no change.", PuppetUi.Diff(after, after, frame));
        Assert.Equal("", PuppetUi.Diff(null, after, frame));
    }

    [Fact]
    public void Session_ClickByElementId_UsesItsCentre_AndBatchReturnsTheDiff()
    {
        var host = new TreeHost { Tree = [El("button", "Save", 200, 100, 80, 40)] };
        using var s = Session(host);
        var (_, list) = s.CaptureWithElements();
        Assert.Contains("e1 button \"Save\"", list);
        host.Tree = [El("button", "Save", 200, 100, 80, 40), El("text", "Saved!", 300, 100)];   // "text" role is not interactable in UIA projection, but the fake returns it
        var r = s.ActBatch([new PuppetAction(PuppetActionKind.Click) { Element = "e1" }]);
        var p = Assert.Single(host.Inner.Performed);
        Assert.InRange(p.X, 238, 242);                       // centre of [200..280] after frame round trip
        Assert.InRange(p.Y, 118, 122);
        Assert.Contains("+ e2 text \"Saved!\"", r.Text());
        Assert.Contains("Done: click e1", r.Steps[0].Message);
    }

    [Fact]
    public void Session_UnknownElement_IsRefusedWithoutInput()
    {
        var host = new TreeHost();
        using var s = Session(host);
        s.CaptureWithElements();
        var r = s.ActBatch([new PuppetAction(PuppetActionKind.Click) { Element = "e9" }]);
        Assert.Empty(host.Inner.Performed);
        Assert.Contains("no element e9", r.Steps[0].Message);
    }

    [Fact]
    public void HostWithoutUiTree_GivesNoElementText()
    {
        var host = new FakePuppetHost();
        using var s = Session(host);
        Assert.Equal("", s.CaptureWithElements().Elements);
        Assert.Equal("", s.ActBatch([new PuppetAction(PuppetActionKind.Click) { X = 1, Y = 1 }]).Elements);
    }

    [Fact]
    public void Windows_UiAutomation_ReadsAWindowTheTestStarted()
    {
        if (!OperatingSystem.IsWindows()) return;
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "charmap.exe");
        if (!File.Exists(exe)) return;
        using var p = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false });
        if (p is null) return;
        try
        {
            IntPtr hwnd = IntPtr.Zero;
            for (int i = 0; i < 100 && hwnd == IntPtr.Zero; i++) { Thread.Sleep(100); p.Refresh(); hwnd = p.MainWindowHandle; }
            if (hwnd == IntPtr.Zero) return;                  // no desktop (service session): nothing to read
            Thread.Sleep(500);
            var sw = Stopwatch.StartNew();
            var els = new WindowsUiTree().Read(hwnd);
            sw.Stop();
            Assert.Contains(els, e => e.Role == "button" && e.Name == "Copy");
            Assert.Contains(els, e => e.Role == "edit");
            Assert.True(sw.Elapsed < WindowsUiTree.Budget + TimeSpan.FromSeconds(1), $"UIA read took {sw.ElapsedMilliseconds} ms");
        }
        finally { try { p.Kill(entireProcessTree: true); } catch { } }
    }
}
