using System.Collections.Concurrent;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Puppet;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Puppet's voice seam (Stage A): Puppet never narrates. Normal work is context only (no speech); it speaks only when it
/// is stuck, and announces a send / delete / pay action with a pause the user can cancel; /puppet offers live voice once
/// per session. Never touches the real desktop.
/// </summary>
[Collection("ConsoleState")]   // PuppetVoice and PuppetCommand are process-wide
public sealed class PuppetVoiceTests : IDisposable
{
    private sealed class Voice : IPuppetVoice
    {
        public readonly ConcurrentQueue<string> Notes = new(), Milestones = new(), Said = new();
        public void Note(string text) => Notes.Enqueue(text);
        public void Milestone(string text) => Milestones.Enqueue(text);
        public void Say(string text) => Said.Enqueue(text);
        /// <summary>Everything that would be spoken out loud.</summary>
        public int Spoken => Milestones.Count + Said.Count;
    }

    private readonly Func<PuppetConfig, IPuppetHost>? _override = PuppetHosts.Override;
    private readonly Func<string, bool> _ask = PuppetCommand.Ask;
    private readonly Action<AppConfig> _save = PuppetCommand.Save;
    private readonly Func<bool> _human = PuppetCommand.HumanPresent;
    private readonly Func<AppConfig, string?>? _offer = PuppetVoice.Offer;
    private readonly IPuppetVoice? _listener = PuppetVoice.Listener;
    private readonly FakePuppetHost _host = new();
    private readonly Voice _voice = new();

    public PuppetVoiceTests()
    {
        PuppetHosts.Override = _ => _host;
        PuppetCommand.Ask = _ => true;
        PuppetCommand.Save = _ => { };
        PuppetCommand.HumanPresent = () => true;
        PuppetCommand.ResetVoiceOffer();
        PuppetVoice.Listener = _voice;
        PuppetVoice.Offer = null;
    }

    public void Dispose()
    {
        PuppetCommand.Stop("test end");
        PuppetHosts.Override = _override;
        PuppetCommand.Ask = _ask;
        PuppetCommand.Save = _save;
        PuppetCommand.HumanPresent = _human;
        PuppetVoice.Listener = _listener;
        PuppetVoice.Offer = _offer;
        PuppetCommand.ResetVoiceOffer();
    }

    private PuppetSession Session(Func<int, CancellationToken, bool>? pause = null)
    {
        var cfg = new PuppetConfig { MaxActionsPerMinute = 0, MaxEdge = 1280 };
        var s = new PuppetSession(_host, cfg, new PuppetGate(0, () => [], _ => false), null) { Sleep = _ => { } };
        if (pause != null) s.Pause = pause;
        return s;
    }

    private static PuppetAction Click(int x, int y, string? reason = null) => new(PuppetActionKind.Click) { X = x, Y = y, Reason = reason };

    [Fact]
    public void NormalActions_ProduceNoSpeech_OnlyContext()
    {
        using var s = Session(pause: (_, _) => throw new InvalidOperationException("no pause for ordinary actions"));
        s.Capture();
        for (int i = 0; i < 4; i++)
        {
            var r = s.ActBatch([
                Click(100, 100, "the File menu"),
                new(PuppetActionKind.Type) { Text = "quarterly notes" },
                new(PuppetActionKind.Keypress) { Keys = "ctrl+s" },
                new(PuppetActionKind.Scroll) { X = 300, Y = 300, Amount = 3 },
                new(PuppetActionKind.Keypress) { Keys = "tab" },
                Click(200, 50, "Save button"),
            ]);
            Assert.All(r.Steps, st => Assert.True(st.Done, st.Message));
        }
        Assert.Equal(0, _voice.Spoken);          // Puppet never narrates its actions
        Assert.Equal(4, _voice.Notes.Count);     // the voice still knows, for "what are you doing?"
        Assert.Contains("did 6 of 6 actions", _voice.Notes.First());
        Assert.Equal(24, _host.Performed.Count);
    }

    [Fact]
    public void NoVoice_NoNotes_NoPause()
    {
        PuppetVoice.Listener = null;
        using var s = Session(pause: (_, _) => throw new InvalidOperationException("no pause without voice"));
        s.Capture();
        var r = s.ActBatch([Click(10, 10, "Send button"), new(PuppetActionKind.Keypress) { Keys = "delete" }]);
        Assert.All(r.Steps, st => Assert.True(st.Done));
        Assert.Empty(_voice.Notes);
    }

    [Fact]
    public void Stuck_AfterThreeFailedBatches_IsSpokenOnce()
    {
        using var s = Session();
        s.Capture();
        var outside = Click(5000, 5000, "a button");   // refused: outside the screenshot
        s.ActBatch([outside]);
        s.ActBatch([outside]);
        Assert.Empty(_voice.Milestones);
        s.ActBatch([outside]);
        Assert.Single(_voice.Milestones);
        Assert.Contains("stuck", _voice.Milestones.Single());
        s.ActBatch([outside]);
        Assert.Single(_voice.Milestones);        // said once, not every batch after
        s.ActBatch([Click(10, 10)]);             // a success resets it
        s.ActBatch([outside]); s.ActBatch([outside]); s.ActBatch([outside]);
        Assert.Equal(2, _voice.Milestones.Count);
    }

    [Fact]
    public void UserInputPauses_AreNotStuck()
    {
        using var s = Session();
        s.Capture();
        _host.UserIdleMs = 10;   // the user is using the mouse: Puppet pauses, that is not a failure
        for (int i = 0; i < 5; i++) s.ActBatch([Click(10, 10)]);
        Assert.Empty(_voice.Milestones);
    }

    [Fact]
    public void Risky_Send_IsAnnounced_ThenRunsAfterThePause()
    {
        int pausedMs = 0;
        using var s = Session(pause: (ms, _) => { pausedMs = ms; return true; });
        s.Capture();
        var r = s.ActBatch([Click(10, 10, "Send button")]);
        Assert.True(r.Steps[0].Done);
        Assert.Equal("Sending in 3 seconds. Say stop to cancel.", Assert.Single(_voice.Said));
        Assert.Equal(PuppetVoice.ConfirmPauseMs, pausedMs);
        Assert.Single(_host.Performed);
    }

    [Fact]
    public void Risky_Delete_StoppedDuringThePause_NeverRuns()
    {
        PuppetSession? self = null;
        using var s = Session(pause: (_, stop) => { self!.Stop("voice"); return !stop.IsCancellationRequested; });
        self = s;
        s.Capture();
        var r = s.ActBatch([new(PuppetActionKind.Keypress) { Keys = "shift+delete" }, Click(10, 10)]);
        Assert.False(r.Steps[0].Done);
        Assert.Contains("stopped (voice)", r.Steps[0].Message);
        Assert.StartsWith("Deleting in 3 seconds", Assert.Single(_voice.Said));
        Assert.Empty(_host.Performed);   // neither the delete nor anything after it
    }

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
        public bool IsMuxProcess(int pid) => false;
        public long MsSinceUserInput() => long.MaxValue;
        public event Action? StopRequested { add { } remove { } }
        public void ShowBorder(IReadOnlyList<ScreenRect> m, bool on) { }
        public void Dispose() { }
    }

    [Theory]
    [InlineData("Send", "reply to the thread", "Sending")]
    [InlineData("Delete", "confirm", "Deleting")]
    [InlineData("Send", null, "Sending")]
    [InlineData("Save", "send the draft later", "Sending")]   // the reason still counts
    [InlineData("Save", "confirm", null)]
    public void Risky_ClickByElement_UsesTheElementName_EvenWithAReason(string name, string? reason, string? verb)
    {
        var host = new TreeHost { Tree = [new PuppetElement("", "button", name, null, new ScreenRect(200, 100, 80, 40), true)] };
        int paused = 0;
        using var s = new PuppetSession(host, new PuppetConfig { MaxEdge = 1280, MaxActionsPerMinute = 0 }, new PuppetGate(0, () => [], _ => false), null)
            { Sleep = _ => { }, Pause = (_, _) => { paused++; return true; } };
        s.CaptureWithElements();
        var r = s.ActBatch([new PuppetAction(PuppetActionKind.Click) { Element = "e1", Reason = reason }]);
        Assert.True(r.Steps[0].Done, r.Steps[0].Message);
        if (verb is null) { Assert.Empty(_voice.Said); Assert.Equal(0, paused); }
        else { Assert.StartsWith(verb + " in 3 seconds", Assert.Single(_voice.Said)); Assert.Equal(1, paused); }
    }

    [Fact]
    public void RealPause_EndsAtOnceWhenStopped()
    {
        using var s = Session();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _ = Task.Run(async () => { await Task.Delay(150); s.Stop("voice"); });
        Assert.False(s.Pause(PuppetVoice.ConfirmPauseMs, s.Stopped));
        Assert.True(sw.ElapsedMilliseconds < 2000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Theory]
    [InlineData("click", null, "Send button", "Sending")]
    [InlineData("click", null, "button \"Reply all\"", "Sending")]
    [InlineData("click", null, "Delete forever", "Deleting")]
    [InlineData("click", null, "Empty Recycle Bin", "Deleting")]
    [InlineData("click", null, "Place order", "Paying")]
    [InlineData("doubleclick", null, "Submit form", "Sending")]
    [InlineData("keypress", "delete", null, "Deleting")]
    [InlineData("keypress", "Shift+Delete", null, "Deleting")]
    [InlineData("keypress", "ctrl+enter", null, "Sending")]
    [InlineData("click", null, "Sender field", null)]
    [InlineData("click", null, "the File menu", null)]
    [InlineData("click", null, null, null)]
    [InlineData("keypress", "ctrl+s", null, null)]
    [InlineData("type", null, "send it", null)]
    [InlineData("move", null, "Send button", null)]
    public void Risky_MatchesSendDeletePayOnly(string kind, string? keys, string? reason, string? expected) =>
        Assert.Equal(expected, PuppetVoice.Risky(new PuppetAction(Enum.Parse<PuppetActionKind>(kind, ignoreCase: true)) { Keys = keys, Reason = reason, Text = "x" }));

    [Fact]
    public void Offer_IsMadeOncePerSession_AndNotWhileVoiceRuns()
    {
        var cfg = new AppConfig { Puppet = { Consented = true } };
        int offers = 0;
        PuppetVoice.Offer = _ => { offers++; return "Live voice is on."; };
        PuppetVoice.Listener = null;

        Assert.Contains("Live voice is on.", PuppetCommand.Run("/puppet", cfg));
        PuppetCommand.Run("/puppet off", cfg);
        Assert.DoesNotContain("Live voice", PuppetCommand.Run("/puppet live", cfg));   // asked once per session
        Assert.Equal(1, offers);
        PuppetCommand.Run("/puppet off", cfg);

        PuppetCommand.ResetVoiceOffer();
        PuppetVoice.Listener = _voice;                                          // voice already runs
        Assert.DoesNotContain("Live voice", PuppetCommand.Run("/puppet", cfg));
        Assert.Equal(1, offers);
    }

    [Fact]
    public void Offer_NotMadeWhenPuppetDidNotStart_OrForStatus()
    {
        var cfg = new AppConfig { Puppet = { Consented = true } };
        int offers = 0;
        PuppetVoice.Offer = _ => { offers++; return "x"; };
        PuppetVoice.Listener = null;
        PuppetCommand.HumanPresent = () => false;
        PuppetCommand.Run("/puppet", cfg);
        PuppetCommand.Run("/puppet status", cfg);
        Assert.Equal(0, offers);
        PuppetCommand.HumanPresent = () => true;
        PuppetCommand.Run("/puppet live", cfg);
        Assert.Equal(1, offers);
    }
}
