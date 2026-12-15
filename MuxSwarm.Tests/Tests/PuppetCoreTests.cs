using System.Text.Json;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Puppet;

namespace MuxSwarm.Tests.Tests;

/// <summary>Puppet core against a fake host: coordinate mapping, the safety gate, user-input-wins, stop, and the log.</summary>
public sealed class PuppetCoreTests : IDisposable
{
    private readonly string _log = Path.Combine(Path.GetTempPath(), "mux-puppet-log-" + Guid.NewGuid().ToString("N") + ".jsonl");
    public void Dispose() { try { File.Delete(_log); } catch { } }

    private static PuppetAction Click(int x, int y, string? reason = null) => new(PuppetActionKind.Click) { X = x, Y = y, Reason = reason };
    private static PuppetAction Key(string k) => new(PuppetActionKind.Keypress) { Keys = k };
    private static PuppetAction Type(string t) => new(PuppetActionKind.Type) { Text = t };

    private PuppetSession Session(FakePuppetHost host, string policy = "risky", Func<string, bool>? ask = null,
        int perMinute = 120, string monitor = "all", Func<int, bool>? isMux = null, string[]? secrets = null)
    {
        var cfg = new PuppetConfig { Approval = policy, MaxActionsPerMinute = perMinute, Monitor = monitor, MaxEdge = 1280 };
        var gate = new PuppetGate(policy, perMinute, () => secrets ?? [], isMux ?? (_ => false));
        return new PuppetSession(host, cfg, gate, ask ?? (_ => true), _log) { Sleep = _ => { } };
    }

    // ---- frame mapping ----

    [Fact]
    public void Frame_ScalesLongEdgeAndMapsBack()
    {
        var f = PuppetFrame.For(new ScreenRect(-1920, 0, 4480, 1440), 1280);
        Assert.Equal(1280, f.FrameWidth);
        Assert.Equal(411, f.FrameHeight);
        Assert.Equal((-1920 + 1, 1), f.ToScreen(0, 0));                    // pixel centre of the first frame pixel
        var (sx, sy) = f.ToScreen(640, 205);
        Assert.InRange(sx, 320 - 4, 320 + 4);                              // middle of the virtual desktop
        Assert.InRange(sy, 718 - 4, 720 + 4);
        Assert.True(f.Contains(1279, 410));
        Assert.False(f.Contains(1280, 0));
        Assert.False(f.Contains(-1, 5));
        Assert.Equal((640, 205), f.ToFrame(sx, sy));
        Assert.Null(f.ToFrame(5000, 10));
    }

    [Fact]
    public void Frame_SmallScreenIsNotUpscaled()
    {
        var f = PuppetFrame.For(new ScreenRect(0, 0, 1024, 768), 1280);
        Assert.Equal((1024, 768), (f.FrameWidth, f.FrameHeight));
        Assert.Equal((10, 20), f.ToScreen(10, 20));
    }

    [Theory]
    [InlineData("all", -1920, 0, 4480, 1440, 2)]
    [InlineData("primary", 0, 0, 2560, 1440, 1)]
    [InlineData("2", -1920, 0, 1920, 1080, 1)]
    [InlineData("9", -1920, 0, 4480, 1440, 2)]
    [InlineData(null, -1920, 0, 4480, 1440, 2)]
    public void ResolveArea_AllPrimaryOrNumbered(string? monitor, int l, int t, int w, int h, int count)
    {
        var mons = new[] { new ScreenRect(0, 0, 2560, 1440), new ScreenRect(-1920, 0, 1920, 1080) };
        var (area, controlled) = PuppetSession.ResolveArea(mons, monitor);
        Assert.Equal(new ScreenRect(l, t, w, h), area);
        Assert.Equal(count, controlled.Count);
    }

    // ---- gate ----

    [Theory]
    [InlineData("enter", true)]
    [InlineData("ctrl+enter", true)]
    [InlineData("Enter+Ctrl", false)]       // main key must be last
    [InlineData("alt + F4", true)]
    [InlineData("shift+ctrl+w", true)]      // modifier order does not matter
    [InlineData("ctrl+shift+w", true)]
    [InlineData("control+w", true)]
    [InlineData("cmd+q", false)]            // win+q is not a quit combo
    [InlineData("delete", true)]
    [InlineData("ctrl+s", false)]
    [InlineData("tab", false)]
    [InlineData("", false)]
    public void IsRiskyKey_Combos(string keys, bool risky)
        => Assert.Equal(risky, PuppetGate.IsRiskyKey(keys));

    [Fact]
    public void Risky_AsksForSubmitDeleteDragPasswordMuxAndRiskyReasons_AllowsPlainClicks()
    {
        var host = new FakePuppetHost();
        var gate = new PuppetGate("risky", 0, () => [], pid => pid == 42);
        var f = PuppetFrame.For(host.Screens[0], 1280);
        Assert.Equal(PuppetVerdict.Allow, gate.Check(Click(100, 100), f, host, 0).Verdict);
        Assert.Equal(PuppetVerdict.Allow, gate.Check(Type("hello"), f, host, 0).Verdict);
        Assert.Equal(PuppetVerdict.Ask, gate.Check(Key("enter"), f, host, 0).Verdict);
        Assert.Equal(PuppetVerdict.Ask, gate.Check(Type("line\n"), f, host, 0).Verdict);
        Assert.Equal(PuppetVerdict.Ask, gate.Check(new PuppetAction(PuppetActionKind.Drag) { X = 1, Y = 1, X2 = 5, Y2 = 5 }, f, host, 0).Verdict);
        Assert.Contains("send", gate.Check(Click(10, 10, "Send the email"), f, host, 0).Why);
        Assert.Equal(PuppetVerdict.Allow, gate.Check(Click(10, 10, "open the settings"), f, host, 0).Verdict);

        host.Password = true;
        Assert.Contains("password", gate.Check(Type("x"), f, host, 0).Why);
        host.Password = false;

        host.Front = new PuppetWindow(9, 42, "Mux");
        Assert.Contains("Mux's own window", gate.Check(Type("x"), f, host, 0).Why);
        host.Front = new PuppetWindow(1, 7, "Notepad");
        host.ProcessAtFn = (x, y) => x < 500 ? 42 : 7;
        Assert.Contains("clicks in Mux", gate.Check(Click(10, 10), f, host, 0).Why);
        Assert.Equal(PuppetVerdict.Allow, gate.Check(Click(1000, 10), f, host, 0).Verdict);
    }

    [Fact]
    public void Policies_AllAsksEverything_NoneAsksNothing_RefusalsAlwaysApply()
    {
        var host = new FakePuppetHost();
        var f = PuppetFrame.For(host.Screens[0], 1280);
        var all = new PuppetGate("all", 0, () => [], _ => false);
        var none = new PuppetGate("none", 0, () => ["sk-secret-value-123"], _ => false);
        Assert.Equal(PuppetVerdict.Ask, all.Check(Click(1, 1), f, host, 0).Verdict);
        Assert.Equal(PuppetVerdict.Allow, none.Check(Key("enter"), f, host, 0).Verdict);
        Assert.Equal(PuppetVerdict.Refuse, none.Check(Click(5000, 1), f, host, 0).Verdict);
        Assert.Equal(PuppetVerdict.Refuse, none.Check(Type("my key is sk-secret-value-123"), f, host, 0).Verdict);
        Assert.Equal("risky", new PuppetGate("bogus", 0, () => [], _ => false).Policy);
    }

    [Fact]
    public void RateLimit_RefusesPastTheCap_ThenRecovers()
    {
        var host = new FakePuppetHost();
        var f = PuppetFrame.For(host.Screens[0], 1280);
        var g = new PuppetGate("none", 3, () => [], _ => false);
        for (int i = 0; i < 3; i++) Assert.Equal(PuppetVerdict.Allow, g.Check(Click(1, 1), f, host, i * 10).Verdict);
        Assert.Contains("rate limit", g.Check(Click(1, 1), f, host, 100).Why);
        Assert.Equal(PuppetVerdict.Allow, g.Check(Click(1, 1), f, host, 60_001).Verdict);
        Assert.Equal(PuppetVerdict.Allow, g.Check(new PuppetAction(PuppetActionKind.Wait) { Amount = 1 }, f, host, 100).Verdict);
    }

    // ---- session ----

    [Fact]
    public void Act_MapsToScreen_PerformsAndLogs()
    {
        var host = new FakePuppetHost();
        using var s = Session(host);
        var r = s.Act(Click(640, 360, "open the menu"));
        Assert.True(r.Done);
        var p = Assert.Single(host.Performed);
        Assert.Equal((1281, 721), (p.X, p.Y));                              // 2560x1440 at 1280x720: x2 + centre
        var line = JsonDocument.Parse(File.ReadAllLines(_log).Single()).RootElement;
        Assert.Equal("click", line.GetProperty("action").GetString());
        Assert.Equal("done", line.GetProperty("outcome").GetString());
        Assert.Equal((1, true), host.Borders[0]);
    }

    [Fact]
    public void Act_TypedTextIsLoggedByLengthOnly()
    {
        var host = new FakePuppetHost();
        using var s = Session(host);
        Assert.True(s.Act(Type("private words")).Done);
        var log = File.ReadAllText(_log);
        Assert.DoesNotContain("private words", log);
        Assert.Contains("\"textLength\":13", log);
    }

    [Fact]
    public void Act_RiskyAsks_DeclineDoesNothing_ApproveRuns()
    {
        var host = new FakePuppetHost();
        var asked = new List<string>();
        bool answer = false;
        using var s = Session(host, ask: q => { asked.Add(q); return answer; });
        var r = s.Act(Key("enter"));
        Assert.False(r.Done);
        Assert.Contains("declined", r.Message);
        Assert.Empty(host.Performed);
        answer = true;
        Assert.True(s.Act(Key("enter")).Done);
        Assert.Single(host.Performed);
        Assert.Equal(2, asked.Count);
        Assert.Contains("presses enter", asked[0]);
        Assert.Contains("\"approved\"", File.ReadAllText(_log));
    }

    [Fact]
    public void Act_UserInputWins_PausesWithoutActing()
    {
        var host = new FakePuppetHost { UserIdleMs = 500 };
        using var s = Session(host);
        var r = s.Act(Click(10, 10));
        Assert.False(r.Done);
        Assert.Contains("Paused", r.Message);
        Assert.Empty(host.Performed);
        host.UserIdleMs = PuppetSession.UserQuietMs + 1;
        Assert.True(s.Act(Click(10, 10)).Done);
    }

    [Fact]
    public void Act_OutOfFrame_IsRefusedNotClamped()
    {
        var host = new FakePuppetHost();
        using var s = Session(host);
        var r = s.Act(Click(1500, 10));
        Assert.False(r.Done);
        Assert.Contains("outside the 1280x720", r.Message);
        Assert.Empty(host.Performed);
    }

    [Fact]
    public void StopHotkey_StopsTheSession_AndHidesTheBorder()
    {
        var host = new FakePuppetHost();
        using var s = Session(host);
        host.PressStopHotkey();
        Assert.True(s.Stopped.IsCancellationRequested);
        Assert.Equal("stop hotkey", s.StopReason);
        Assert.Contains((1, false), host.Borders);
        var r = s.Act(Click(1, 1));
        Assert.False(r.Done);
        Assert.Contains("stopped", r.Message);
        Assert.Empty(host.Performed);
    }

    [Fact]
    public void Monitor_Numbered_ControlsOnlyIt()
    {
        var host = new FakePuppetHost();
        host.Screens.Add(new ScreenRect(2560, 0, 1920, 1080));
        using var s = Session(host, monitor: "2");
        Assert.Equal(new ScreenRect(2560, 0, 1920, 1080), s.Area);
        Assert.True(s.Act(Click(0, 0)).Done);
        Assert.Equal(2560, host.Performed[0].X);   // 1920 -> 1280 frame: scale 1.5, pixel 0 maps into the first screen pixels
    }


    // ---- image + batch ----

    [Fact]
    public void Png_IsValidAndDecodesToTheSameSize()
    {
        var px = new PuppetPixels(Enumerable.Repeat((byte)0x40, 7 * 3 * 4).ToArray(), 7, 3);
        var png = PuppetImage.Png(px);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png[..4]);
        Assert.Equal(7, png[16] << 24 | png[17] << 16 | png[18] << 8 | png[19]);    // IHDR width
        Assert.Equal(3, png[20] << 24 | png[21] << 16 | png[22] << 8 | png[23]);    // IHDR height
        Assert.Equal(0xCBF43926u, PuppetImage.Crc32("123456789"u8));               // standard CRC-32 check value
    }

    [Fact]
    public void Changed_FindsTheBoundingBox_OrNull()
    {
        var host = new FakePuppetHost();
        var f = PuppetFrame.For(new ScreenRect(0, 0, 200, 100), 1280);
        var a = host.Capture(f);
        Assert.Null(PuppetImage.Changed(a, host.Capture(f)));
        host.Boxes.Add((10, 20, 5, 4, 0, 0, 255));
        Assert.Equal(new ScreenRect(10, 20, 5, 4), PuppetImage.Changed(a, host.Capture(f)));
        Assert.Equal(new ScreenRect(0, 0, 200, 100), PuppetImage.Changed(null, a));
        var c = PuppetImage.Crop(a, 190, 90, 50, 50);
        Assert.Equal((10, 10), (c.Width, c.Height));
    }

    [Fact]
    public void Batch_RunsInOrder_StopsAtFirstFailure_AndSummarizes()
    {
        var host = new FakePuppetHost { OnPerform = null };
        host.OnPerform = (a, x, y) => { if (a.Kind == PuppetActionKind.Click) host.Boxes.Add((100, 100, 20, 10, 0, 255, 0)); };
        using var s = Session(host);
        s.Capture();
        var r = s.ActBatch([Click(110, 105), Type("hi"), Click(5000, 1), Type("never")]);
        Assert.Equal(2, host.Performed.Count);
        Assert.True(r.Steps[0].Done && r.Steps[1].Done);
        Assert.Contains("outside", r.Steps[2].Message);
        Assert.Contains("Skipped the remaining 1", r.Steps[3].Message);
        Assert.Contains("still \"Notepad\"", r.Summary);
        Assert.Contains("changed region x=100 y=100 w=20 h=10", r.Summary);
        Assert.Equal("image/png", r.Shot.MediaType);
        Assert.StartsWith("1. Done: click (110,105).", r.Text());
    }

    [Fact]
    public void Batch_StaleTarget_StopsBeforeInput()
    {
        var host = new FakePuppetHost();
        using var s = Session(host);
        s.Capture();                                          // the model saw Notepad in front
        host.Front = new PuppetWindow(2, 200, "Save As");     // a dialog popped up since
        var r = s.ActBatch([Click(10, 10), Type("x")]);
        Assert.Empty(host.Performed);
        Assert.Contains("changed to \"Save As\"", r.Steps[0].Message);
        Assert.Contains("still \"Save As\"", r.Summary);    // the fresh screenshot is the new state
        var again = s.ActBatch([Click(10, 10)]);              // after looking again, it proceeds
        Assert.True(again.Steps[0].Done);
    }

    [Fact]
    public void Batch_ForegroundChangeCausedByTheBatchItself_IsReported()
    {
        var host = new FakePuppetHost();
        host.OnPerform = (_, _, _) => host.Front = new PuppetWindow(3, 300, "Settings");
        using var s = Session(host);
        s.Capture();
        var r = s.ActBatch([Click(10, 10), Click(20, 20)]);
        Assert.Single(host.Performed);                        // the second click is guarded: a new window is in front
        Assert.Contains("changed from \"Notepad\" to \"Settings\"", r.Summary);
    }

    [Fact]
    public void Batch_TooManyOrEmpty_IsRefused()
    {
        var host = new FakePuppetHost();
        using var s = Session(host);
        Assert.Contains("No actions", s.ActBatch([]).Steps[0].Message);
        Assert.Contains("at most 16", s.ActBatch(Enumerable.Repeat(Click(1, 1), 17).ToList()).Steps[0].Message);
        Assert.Empty(host.Performed);
    }

    [Fact]
    public void WaitFor_ChangeAndStable()
    {
        var host = new FakePuppetHost();
        using var s = Session(host);
        int n = 0;
        s.Sleep = _ => { if (++n == 2) lock (host.Boxes) host.Boxes.Add((0, 0, 5, 5, 0, 0, 0)); };
        var r = s.Act(new PuppetAction(PuppetActionKind.Wait) { WaitFor = "change", Amount = 2000 });
        Assert.True(r.Done);
        Assert.Contains("changed after 500 ms", r.Message);
        var st = s.Act(new PuppetAction(PuppetActionKind.Wait) { WaitFor = "stable", Amount = 2000 });
        Assert.Contains("stable after 250 ms", st.Message);
        s.Sleep = _ => { };                                    // nothing changes now
        var timeout = s.Act(new PuppetAction(PuppetActionKind.Wait) { WaitFor = "change", Amount = 1000 });
        Assert.False(timeout.Done);
        Assert.Contains("Nothing changed within 1000 ms", timeout.Message);
    }

    [Fact]
    public void Config_AbsentBlock_IsOffWithSafeDefaults()
    {
        var c = JsonSerializer.Deserialize<AppConfig>("{}")!.Puppet;
        Assert.False(c.Enabled);
        Assert.False(c.Consented);
        Assert.Equal("all", c.Monitor);
        Assert.Equal("risky", c.Approval);
        Assert.Equal("gpt-realtime-2.1", c.LiveModel);
        Assert.Equal(1280, c.MaxEdge);
        Assert.Equal(120, c.MaxActionsPerMinute);
        Assert.Equal("ctrl+alt+end", c.StopHotkey);
    }

    [Fact]
    public void Hosts_NoAdapter_ExplainsWhy()
    {
        var prior = PuppetHosts.Override;
        try
        {
            // Never build a real OS host here (it would install global input hooks): only check the "not supported"
            // reason off Windows, and the override everywhere.
            PuppetHosts.Override = null;
            if (!OperatingSystem.IsWindows())
            {
                Assert.Null(PuppetHosts.Create(new PuppetConfig(), out var why));
                Assert.Contains("not supported", why);
            }
            PuppetHosts.Override = _ => new FakePuppetHost();
            Assert.IsType<FakePuppetHost>(PuppetHosts.Create(new PuppetConfig(), out _));
        }
        finally { PuppetHosts.Override = prior; }
    }
}
