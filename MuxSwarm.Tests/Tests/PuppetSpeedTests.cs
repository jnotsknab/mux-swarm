using System.Text.Json;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine.Puppet;
using MuxSwarm.Engine.Speech;

namespace MuxSwarm.Tests.Tests;

/// <summary>Puppet speed round against a fake desktop: one monitor per screenshot (auto = the window in front, with
/// hysteresis), geometry that travels with the shot, the settle wait and "no visible change" note, the live loop reusing
/// the after-batch shot, and the timing clocks in the action log. Never touches the real desktop.</summary>
public sealed class PuppetSpeedTests : IDisposable
{
    private readonly string _log = Path.Combine(Path.GetTempPath(), "mux-puppet-speed-" + Guid.NewGuid().ToString("N") + ".jsonl");
    public void Dispose() { try { File.Delete(_log); } catch { } }

    // Three monitors, primary first: 4K above-left with a negative origin (150% scaling), a 16:10 monitor on the left
    // (negative x), a 1440p primary. Physical pixels, like the Windows host reports them.
    private static readonly ScreenRect Primary = new(0, 0, 2560, 1440);
    private static readonly ScreenRect Left = new(-1920, 0, 1920, 1200);
    private static readonly ScreenRect Top4K = new(-1000, -2160, 3840, 2160);

    private static FakePuppetHost ThreeMonitors()
    {
        var host = new FakePuppetHost();
        host.Screens.Clear();
        host.Screens.AddRange([Primary, Left, Top4K]);
        return host;
    }

    private PuppetSession Session(IPuppetHost host, string monitor = "auto", int settleMs = 0, List<int>? sleeps = null) =>
        new(host, new PuppetConfig { Monitor = monitor, MaxEdge = 1280, SettleMs = settleMs }, new PuppetGate(0, () => [], _ => false), _log)
        { Sleep = ms => sleeps?.Add(ms) };

    private static PuppetAction Click(int x, int y) => new(PuppetActionKind.Click) { X = x, Y = y };

    // ---------------------------------------------------------------- 1. per-monitor frames

    [Fact]
    public void PickMonitor_WindowInFront_ThenCursor_WithHysteresisAtTheEdge()
    {
        ScreenRect[] mons = [Primary, Left, Top4K];
        Assert.Equal(1, PuppetSession.PickMonitor(mons, new ScreenRect(-1500, 100, 800, 600), null, -1));      // fully on the left one
        Assert.Equal(2, PuppetSession.PickMonitor(mons, new ScreenRect(0, -1500, 1200, 800), null, 0));        // moved up to the 4K one
        // Straddling: 60% on the left monitor, 40% on the primary that is in view -> stays (no flapping).
        var straddle = new ScreenRect(-600, 100, 1000, 500);
        Assert.Equal(0, PuppetSession.PickMonitor(mons, straddle, null, 0));
        Assert.Equal(1, PuppetSession.PickMonitor(mons, straddle, null, -1));                                  // nothing in view yet: largest share
        Assert.Equal(1, PuppetSession.PickMonitor(mons, new ScreenRect(-900, 100, 1000, 500), null, 0));       // 90% across: switch
        Assert.Equal(2, PuppetSession.PickMonitor(mons, null, (100, -100), 0));                                // no window: the cursor's monitor
        Assert.Equal(1, PuppetSession.PickMonitor(mons, null, null, 1));                                       // nothing known: keep
        Assert.Equal(0, PuppetSession.PickMonitor(mons, null, null, -1));                                      // else primary
    }

    [Fact]
    public void Auto_ShootsTheMonitorOfTheWindowInFront_SaysWhichOne_AndMapsWithIts_OwnScale()
    {
        var host = ThreeMonitors();
        host.WindowRects[1] = new ScreenRect(-1000, -2000, 2000, 1500);   // Notepad on the 4K monitor
        using var s = Session(host);
        var shot = s.Capture();
        Assert.Equal("Monitor 3 of 3 (3840x2160)", shot.View);
        Assert.Equal(PuppetFrame.For(Top4K, 1280), shot.Frame);           // one monitor, not the 6400x3360 bounding box
        Assert.Equal((1280, 720), (shot.Frame.FrameWidth, shot.Frame.FrameHeight));
        Assert.True(s.Act(Click(640, 360)).Done);
        var (x, y) = (host.Performed[0].X, host.Performed[0].Y);
        Assert.InRange(x, -1000 + 1920 - 3, -1000 + 1920 + 3);              // middle of the 4K monitor (scale 3)
        Assert.InRange(y, -2160 + 1080 - 3, -2160 + 1080 + 3);
        Assert.Contains((1, true), host.Borders);                         // the border is on that one monitor only

        host.WindowRects[1] = new ScreenRect(-1800, 200, 800, 600);       // the window moved to the left monitor
        var next = s.Capture();
        Assert.Equal("Monitor 2 of 3 (1920x1200)", next.View);
        Assert.Equal((1280, 800), (next.Frame.FrameWidth, next.Frame.FrameHeight));   // 16:10, scale 1.5
    }

    [Fact]
    public void Auto_MuxOwnWindowInFront_DoesNotPullTheView_TheCursorDecides()
    {
        var host = ThreeMonitors();
        host.Front = new PuppetWindow(9, 4242, "Mux");
        host.MuxFn = pid => pid == 4242;
        host.WindowRects[9] = Primary;
        host.CursorAt = (-100, 50);
        using var s = Session(host);
        Assert.Equal("Monitor 2 of 3 (1920x1200)", s.Capture().View);
    }

    [Fact]
    public void ExplicitMonitorSetting_StillPins_AndAllKeepsTheWholeDesktop()
    {
        var host = ThreeMonitors();
        host.WindowRects[1] = Top4K;
        using (var s = Session(host, monitor: "2")) Assert.Equal(PuppetFrame.For(Left, 1280), s.Capture().Frame);
        using (var s = Session(host, monitor: "primary")) Assert.Equal(PuppetFrame.For(Primary, 1280), s.Capture().Frame);
        using var all = Session(host, monitor: "all");
        var shot = all.Capture();
        Assert.Equal(new ScreenRect(-1920, -2160, 4760, 3600), all.Area);
        Assert.Equal("All 3 monitors (4760x3600)", shot.View);
    }

    [Fact]
    public async Task ScreenshotTool_MonitorArgument_Switches_AndRejectsUnknown()
    {
        var host = ThreeMonitors();
        host.WindowRects[1] = Primary;
        using var s = Session(host);
        var shot = (AIFunction)PuppetTools.Create(() => s).Single(t => t.Name == "puppet_screenshot");
        var r = (List<AIContent>)(await shot.InvokeAsync(new AIFunctionArguments { ["monitor"] = "3" }))!;
        Assert.StartsWith("Monitor 3 of 3 (3840x2160). Screenshot 1280x720 px (scaled from 3840x2160)", r.OfType<TextContent>().First().Text);
        Assert.Equal(PuppetFrame.For(Top4K, 1280), host.CapturedFrames[^1]);
        var bad = (List<AIContent>)(await shot.InvokeAsync(new AIFunctionArguments { ["monitor"] = "7" }))!;
        Assert.Contains("there is no monitor \"7\"", Assert.Single(bad.OfType<TextContent>()).Text);
        var back = (List<AIContent>)(await shot.InvokeAsync(new AIFunctionArguments { ["monitor"] = "auto" }))!;
        Assert.StartsWith("Monitor 1 of 3", back.OfType<TextContent>().First().Text);
    }

    [Fact]
    public async Task Zoom_KeepsTheMonitorTheModelSaw_AndDoesNotMoveThePlanFrame()
    {
        // The model saw the left monitor; then the window moves to the primary. A zoom must crop the left monitor (the
        // region is in its coordinates) and the next act must still map there; the zoom must not silently move the view.
        var host = ThreeMonitors();
        host.WindowRects[1] = new ScreenRect(-1800, 200, 800, 600);
        using var s = Session(host);
        var tool = (AIFunction)PuppetTools.Create(() => s).Single(t => t.Name == "puppet_screenshot");
        await tool.InvokeAsync(new AIFunctionArguments());
        host.WindowRects[1] = new ScreenRect(200, 200, 800, 600);
        var zoom = (List<AIContent>)(await tool.InvokeAsync(new AIFunctionArguments { ["region"] = new[] { 0, 700, 200, 100 } }))!;
        Assert.Contains("Monitor 2 of 3", zoom.OfType<TextContent>().First().Text);
        Assert.Equal(PuppetFrame.For(Left, 1280), host.CapturedFrames[^1]);
        var r = s.ActBatch([Click(100, 780)]);
        Assert.True(r.Steps[0].Done, r.Steps[0].Message);
        Assert.InRange(host.Performed[0].X, -1920 + 150, -1920 + 152);  // still the left monitor
    }

    [Fact]
    public void Batch_MapsWithTheFrameOfTheShotTheModelSaw_NotTheMonitorInViewNow()
    {
        // The model planned on the left monitor (1280x800 frame). The live watcher then peeks after the window moved to the
        // primary (1280x720 frame): the batch must still use the 16:10 frame for the gate and for mapping.
        var host = ThreeMonitors();
        host.WindowRects[1] = new ScreenRect(-1800, 200, 800, 600);
        using var s = Session(host);
        var (planned, front) = s.Peek();
        s.Saw(planned, front);
        host.WindowRects[1] = new ScreenRect(200, 200, 800, 600);
        var (watched, _) = s.Peek();
        Assert.NotEqual(planned.Frame, watched.Frame);                  // the view moved on

        var r = s.ActBatch([Click(100, 780)]);                           // inside 1280x800, outside 1280x720
        Assert.True(r.Steps[0].Done, r.Steps[0].Message);
        var (x, y) = (host.Performed[0].X, host.Performed[0].Y);
        Assert.InRange(x, -1920 + 150, -1920 + 152);                     // scale 1.5 on the left monitor
        Assert.InRange(y, 1170, 1172);
        Assert.Contains("the view moved to Monitor 1 of 3", r.Summary);  // the after-shot is the new monitor, and it says so
        Assert.Equal(PuppetFrame.For(Primary, 1280), r.Shot!.Frame);
    }

    private sealed class TreeHost(FakePuppetHost inner) : IPuppetHost, IPuppetUiTree
    {
        public List<PuppetElement> Tree { get; } = [];
        public IReadOnlyList<PuppetElement> Elements() => Tree;
        public IReadOnlyList<ScreenRect> Monitors => inner.Monitors;
        public PuppetPixels Capture(PuppetFrame f) => inner.Capture(f);
        public void Perform(PuppetAction a, int sx, int sy, int sx2, int sy2) => inner.Perform(a, sx, sy, sx2, sy2);
        public int ProcessAt(int x, int y) => 0;
        public PuppetWindow Foreground() => inner.Front;
        public bool IsMuxProcess(int pid) => false;
        public long MsSinceUserInput() => long.MaxValue;
        public event Action? StopRequested { add { } remove { } }
        public void ShowBorder(IReadOnlyList<ScreenRect> m, bool on) { }
        public ScreenRect? WindowBounds(long handle) => inner.WindowBounds(handle);
        public (int X, int Y)? Cursor() => inner.Cursor();
        public void Dispose() { }
    }

    [Fact]
    public void ElementClick_ResolvesWithTheShotFrame_EvenAfterTheViewMoved()
    {
        var inner = ThreeMonitors();
        inner.WindowRects[1] = new ScreenRect(-1800, 200, 800, 600);
        var host = new TreeHost(inner);
        host.Tree.Add(new PuppetElement("", "button", "Save", null, new ScreenRect(-1500, 900, 100, 40), true));
        using var s = Session(host);
        var (shot, elements) = s.CaptureWithElements();
        Assert.Contains("e1 button \"Save\"", elements);                 // listed in the left monitor's frame
        inner.WindowRects[1] = new ScreenRect(200, 200, 800, 600);
        s.Peek();                                                         // the watcher looks at the primary now
        var r = s.ActBatch([new PuppetAction(PuppetActionKind.Click) { Element = "e1" }]);
        Assert.True(r.Steps[0].Done, r.Steps[0].Message);
        Assert.InRange(inner.Performed[0].X, -1452, -1448);              // the element's centre on the left monitor
        Assert.InRange(inner.Performed[0].Y, 918, 922);
    }

    // ---------------------------------------------------------------- 2. live loop: no second capture, encode late

    [Fact]
    public void Differs_MatchesChanged()
    {
        var host = new FakePuppetHost();
        var f = PuppetFrame.For(Primary, 1280);
        var a = host.Capture(f);
        Assert.False(PuppetImage.Differs(a, host.Capture(f)));
        host.Boxes.Add((1279, 719, 1, 1, 0, 0, 255));                    // one pixel, the very last one
        var b = host.Capture(f);
        Assert.True(PuppetImage.Differs(a, b));
        Assert.Equal(PuppetImage.Changed(a, b) is not null, PuppetImage.Differs(a, b));
        Assert.True(PuppetImage.Differs(null, b));
    }

    [Fact]
    public void Peek_ReturnsPixelsOnly_EncodesOnFirstUse()
    {
        using var s = Session(new FakePuppetHost());
        var (shot, _) = s.Peek();
        Assert.False(shot.IsEncoded);
        Assert.Null(shot.EncodeMs);
        Assert.Equal(0x89, shot.Image[0]);
        Assert.True(shot.IsEncoded);
        Assert.NotNull(shot.EncodeMs);
    }

    [Fact]
    public async Task Live_SendsTheAfterBatchShot_InsteadOfCapturingAgain()
    {
        var srv = await FakeRealtimeServer.StartAsync();
        await using var _s = srv;
        await using var rt = await RealtimeSession.ConnectAsync(
            new RealtimeTarget("Fake", RealtimeProtocol.BuildSocketUri(srv.Endpoint, "gpt-realtime-2.1"), "k", new Dictionary<string, string>()),
            CancellationToken.None);
        var host = new FakePuppetHost();
        // Every capture paints its own stripe, so each capture's PNG is unique.
        host.OnCapture = () => { lock (host.Boxes) host.Boxes.Add((host.Captures * 3 % 1270, 700, 2, 2, 0, 0, 255)); };
        int performedAt = -1;
        host.OnPerform = (_, _, _) => performedAt = host.Captures;
        using var session = Session(host);
        var live = new PuppetLive(rt, session, _ => { });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = live.RunAsync("click", fps: 0.2, TimeSpan.FromSeconds(30), cts.Token);
        srv.Expect("response.create");
        await srv.SendAsync("""{"type":"response.function_call_arguments.done","call_id":"c1","name":"act","arguments":"{\"actions\":[{\"type\":\"click\",\"x\":10,\"y\":10}]}"}""");
        srv.Expect("conversation.item.create");                          // function output
        var after = srv.Expect("conversation.item.create");
        Assert.Contains("After the actions", after);
        // The capture right after the input is the batch's after-shot (the session lock keeps the watcher out); the frame
        // sent is exactly that one, not a later re-capture.
        PuppetPixels afterShot;
        lock (host.CapturedPixels) afterShot = host.CapturedPixels[performedAt];
        using var doc = JsonDocument.Parse(after);
        var sent = doc.RootElement.GetProperty("item").GetProperty("content")[1].GetProperty("image_url").GetString();
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(PuppetImage.Png(afterShot)), sent);
        cts.Cancel();
        try { await run.WaitAsync(TimeSpan.FromSeconds(10)); } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task Live_WatcherBurstsAfterAnAct_SoTheAppsReactionArrivesWithoutWaitingTheSlowInterval()
    {
        var srv = await FakeRealtimeServer.StartAsync();
        await using var _s = srv;
        await using var rt = await RealtimeSession.ConnectAsync(
            new RealtimeTarget("Fake", RealtimeProtocol.BuildSocketUri(srv.Endpoint, "gpt-realtime-2.1"), "k", new Dictionary<string, string>()),
            CancellationToken.None);
        var host = new FakePuppetHost();
        using var session = Session(host);
        var live = new PuppetLive(rt, session, _ => { });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = live.RunAsync("click", fps: 0.2, TimeSpan.FromSeconds(30), cts.Token);   // idle: one frame per 5 s
        srv.Expect("response.create");
        await srv.SendAsync("""{"type":"response.function_call_arguments.done","call_id":"c1","name":"act","arguments":"{\"actions\":[{\"type\":\"keypress\",\"keys\":\"tab\"}]}"}""");
        srv.Expect("conversation.item.create");                          // function output
        srv.Expect("conversation.item.create");                          // the after-batch frame
        srv.Expect("response.create");
        await Task.Delay(600);                                           // the app paints its reaction a moment later
        lock (host.Boxes) host.Boxes.Add((300, 300, 60, 30, 0, 0, 255));
        Assert.Contains("input_image", srv.Expect("conversation.item.create", timeoutMs: PuppetLive.BurstMs));
        cts.Cancel();
        try { await run.WaitAsync(TimeSpan.FromSeconds(10)); } catch (OperationCanceledException) { }
    }

    // ---------------------------------------------------------------- 3. settle + no-change feedback

    [Fact]
    public void Settle_WaitsForTheAppToRepaint_BeforeTheAfterShot()
    {
        var host = new FakePuppetHost();
        int repaintAt = int.MaxValue;
        host.OnPerform = (_, _, _) => repaintAt = host.Captures + 3;     // the app reacts on the 3rd frame after the click
        host.OnCapture = () => { if (host.Captures >= repaintAt) lock (host.Boxes) if (host.Boxes.Count == 0) host.Boxes.Add((200, 200, 40, 20, 0, 255, 0)); };
        var sleeps = new List<int>();
        using var s = Session(host, settleMs: 500, sleeps: sleeps);
        s.Capture();
        var r = s.ActBatch([Click(10, 10)]);
        Assert.Contains("changed region x=200 y=200 w=40 h=20", r.Summary);   // the after-shot shows the reaction
        Assert.DoesNotContain("No visible change", r.Text());
        Assert.Equal([PuppetSession.SettleStepMs, PuppetSession.SettleStepMs], sleeps);   // stopped at the first change
        var settle = File.ReadAllLines(_log).Select(l => JsonDocument.Parse(l).RootElement).Single(e => e.GetProperty("action").GetString() == "settle");
        Assert.Equal("changed", settle.GetProperty("outcome").GetString());
        Assert.True(settle.GetProperty("appResponseMs").GetInt64() >= 0);
    }

    [Theory]
    [InlineData("click", true)]
    [InlineData("enter", true)]
    [InlineData("type", false)]
    public void NoChange_AfterClickOrEnter_IsReported_WaitIsBounded(string kind, bool noted)
    {
        var host = new FakePuppetHost();
        var sleeps = new List<int>();
        using var s = Session(host, settleMs: 500, sleeps: sleeps);
        s.Capture();
        PuppetAction a = kind switch
        {
            "click" => Click(10, 10),
            "enter" => new PuppetAction(PuppetActionKind.Keypress) { Keys = "enter" },
            _ => new PuppetAction(PuppetActionKind.Type) { Text = "x" },
        };
        var r = s.ActBatch([a]);
        Assert.Single(r.Steps);
        Assert.Equal(noted, r.Summary.Contains($"No visible change after {a.Describe()}"));
        Assert.Equal(500, sleeps.Sum());                                 // waited up to settleMs, no longer
    }

    [Fact]
    public void Settle_SkippedWhenAWaitFollows_OrWhenOff_OrForAFailedAction()
    {
        var host = new FakePuppetHost();
        var sleeps = new List<int>();
        using (var s = Session(host, settleMs: 500, sleeps: sleeps))
        {
            s.Capture();
            s.ActBatch([Click(10, 10), new PuppetAction(PuppetActionKind.Wait) { WaitFor = "stable", Amount = 250 }]);
            Assert.DoesNotContain(PuppetSession.SettleStepMs, sleeps);
            s.ActBatch([Click(5000, 10)]);                               // refused: no input ran, nothing to wait for
            Assert.DoesNotContain(PuppetSession.SettleStepMs, sleeps);
        }
        using var off = Session(host, settleMs: 0, sleeps: sleeps);
        off.Capture();
        Assert.DoesNotContain("No visible change", off.ActBatch([Click(10, 10)]).Summary);
        Assert.DoesNotContain(PuppetSession.SettleStepMs, sleeps);
    }

    // ---------------------------------------------------------------- 4. timing clocks

    [Fact]
    public void Log_HasTimingClocks_AndTypedTextByLengthOnly()
    {
        var host = new FakePuppetHost();
        using var s = Session(host);
        var shot = s.Capture();
        _ = shot.Image;                                                  // encoded, as when it goes to the model
        s.ActBatch([new PuppetAction(PuppetActionKind.Type) { Text = "private words" }]);
        var line = JsonDocument.Parse(File.ReadAllLines(_log).First()).RootElement;
        Assert.Equal("type", line.GetProperty("action").GetString());
        Assert.True(line.GetProperty("captureMs").GetDouble() >= 0);
        Assert.True(line.GetProperty("encodeMs").GetDouble() >= 0);
        Assert.True(line.GetProperty("frameAgeMs").GetInt64() >= 0);
        Assert.True(line.GetProperty("dispatchMs").GetDouble() >= 0);
        Assert.Equal(13, line.GetProperty("textLength").GetInt32());
        Assert.DoesNotContain("private", File.ReadAllText(_log));
    }
}
