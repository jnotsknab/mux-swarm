using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using MuxSwarm.Engine;
using MuxSwarm.State;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>Saved schedules: what runs, where, how often, and what is written to Config.json.</summary>
[Collection("ConsoleState")]
public sealed class DaemonScheduleTests : IDisposable
{
    private static readonly FieldInfo PathOverride = typeof(PlatformContext).GetField("_configPathOverride", BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly string _root = Directory.CreateTempSubdirectory("mux-schedules-").FullName;
    private readonly object? _path = PathOverride.GetValue(null);
    private readonly AppConfig _config = App.Config;
    private readonly DaemonRunner? _runner = App.DaemonRunner;
    private readonly bool _stdio = MuxConsole.StdioMode;
    private readonly int _port = App.ServePort;
    private readonly TextReader? _input = MuxConsole.InputOverride;
    private readonly TextWriter _out = Console.Out;
    private readonly StringWriter _said = new();
    private readonly List<DaemonRunner> _mine = [];

    public DaemonScheduleTests()
    {
        PathOverride.SetValue(null, Path.Combine(_root, "Config.json"));
        App.Config = new AppConfig();
        App.DaemonRunner = null;
        App.ServePort = 0;
        MuxConsole.StdioMode = true;
        Console.SetOut(TextWriter.Synchronized(_said));
        DaemonHost.ResetForTests();
    }

    public void Dispose()
    {
        foreach (var r in _mine) r.DisposeAsync().AsTask().Wait(5000);
        DaemonHost.ResetForTests();
        PathOverride.SetValue(null, _path);
        (App.Config, App.DaemonRunner, App.ServePort) = (_config, _runner, _port);
        (MuxConsole.StdioMode, MuxConsole.InputOverride) = (_stdio, _input);
        Console.SetOut(_out);
        try { Directory.Delete(_root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Save(bool enabled, params DaemonTrigger[] triggers)
    {
        App.Config.Daemon = new DaemonConfig { Enabled = enabled, Triggers = [.. triggers] };
        File.WriteAllText(PlatformContext.ConfigPath, JsonSerializer.Serialize(App.Config, Setup.Setup.CfgSerialOpts));
    }

    private static DaemonConfig Saved() => DaemonStore.Read()!;
    private static DaemonTrigger Cron(string id, string schedule = "* * * * *") => new() { Id = id, Type = "cron", Schedule = schedule, Goal = "go" };

    /// <summary>A clock that jumps to the end of every wait.</summary>
    private sealed class FastClock(DateTime start)
    {
        private DateTime _now = start;
        public TimeSpan Early;
        public int Waits;
        public DateTime Now { get { lock (this) return _now; } }
        /// <summary>When the clock reaches the first time it is set to the second, once.</summary>
        public (DateTime At, DateTime To)? Back;
        public async Task Wait(TimeSpan time, CancellationToken ct)
        {
            await Task.Delay(1, ct);
            lock (this)
            {
                _now += Waits++ == 0 ? time - Early : time;
                if (Back is { } b && _now >= b.At) (_now, Back) = (b.To, null);
            }
        }
    }

    private DaemonRunner Runner(bool shared, FastClock clock, ConcurrentQueue<DateTime> fired, int max, string id = "a")
    {
        var runner = new DaemonRunner(App.Config.Daemon!) { Shared = shared };
        runner.Clock = () => clock.Now;
        runner.Wait = clock.Wait;
        runner.OnFire = async (_, _, ct) => { fired.Enqueue(clock.Now); if (fired.Count >= max) await Task.Delay(Timeout.Infinite, ct); };
        _mine.Add(runner);
        return runner;
    }

    private static void Start(DaemonRunner r) => r.Start(_ => throw new InvalidOperationException("no model in tests"), [], new Dictionary<string, string> { ["Orchestrator"] = "m" });

    private static async Task Until(Func<bool> done, int seconds = 15)
    {
        for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; await Task.Delay(20)) if (done()) return;
        Assert.Fail("timed out");
    }

    [Fact]
    public async Task ATimerThatEndsEarly_DoesNotFireTheSameMinuteTwice()
    {
        Save(true, Cron("a", "*/5 * * * *"));
        var fired = new ConcurrentQueue<DateTime>();
        var clock = new FastClock(new DateTime(2030, 1, 1, 10, 3, 30));
        var runner = Runner(false, clock, fired, 3);
        int waits = 0;
        runner.Wait = (time, ct) => clock.Wait(++waits == 2 ? time - TimeSpan.FromMilliseconds(3) : time, ct);
        Start(runner);
        await Until(() => fired.Count == 3);
        Assert.Equal([5, 10, 15], fired.Select(t => (int)Math.Round(t.TimeOfDay.TotalMinutes) % 60));
    }

    /// <summary>Mux ran once as another user: its lock files cannot be written by this one. The schedule stopped for good.</summary>
    [Fact]
    public async Task ALockFileOfAnotherUser_StopsNoSchedule_AndStillHasOneOwner()
    {
        Save(true, Cron("a"));
        DaemonStore.TryOwn("a")!.Dispose();
        Assert.Null(DaemonStore.SetMuted(["a"], false));
        var files = Directory.GetFiles(Path.Combine(_root, "daemon.state"), "*.lock");
        Assert.Equal(2, files.Length);                       // the schedule's and the one for changes of Config.json
        foreach (var f in files) File.SetAttributes(f, FileAttributes.ReadOnly);
        try
        {
            using (DaemonStore.TryOwn("a")) Assert.Null(DaemonStore.TryOwn("a"));
            var fired = new ConcurrentQueue<DateTime>();
            Start(Runner(true, new FastClock(new DateTime(2030, 1, 1, 10, 0, 30)), fired, 2));
            await Until(() => fired.Count == 2);
            Assert.Null(DaemonStore.TryOwn("a"));
            Assert.Null(DaemonStore.SetMuted(["a"], true));
            Assert.True(Saved().Triggers[0].Muted);
        }
        finally { foreach (var f in files) File.SetAttributes(f, FileAttributes.Normal); }
    }

    /// <summary>Not even readable (left by a strict umask): the processes of this user still keep each other out.</summary>
    [Fact]
    public void ALockFileThatCannotBeRead_StillHasOneOwner()
    {
        if (OperatingSystem.IsWindows()) return;             // modes of files are a matter of Linux and macOS
        Save(true, Cron("a"));
        DaemonStore.TryOwn("a")!.Dispose();
        File.SetUnixFileMode(Assert.Single(Directory.GetFiles(Path.Combine(_root, "daemon.state"), "*.lock")), UnixFileMode.None);
        using (var own = DaemonStore.TryOwn("a"))
        {
            Assert.NotNull(own);
            Assert.Null(DaemonStore.TryOwn("a"));
        }
        DaemonStore.TryOwn("a")!.Dispose();

        var folder = Path.Combine(_root, "daemon.state");     // the whole folder is the other user's, and the file was never made
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            using var own = DaemonStore.TryOwn("b");
            Assert.NotNull(own);
            Assert.Null(DaemonStore.TryOwn("b"));
        }
        finally { File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    /// <summary>The end of summer time, or a corrected clock: an every-minute schedule was silent until the clock came to the old time again.</summary>
    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task AClockSetBack_DoesNotSilenceAFrequentSchedule(bool shared)
    {
        Save(true, Cron("a"));
        var fired = new ConcurrentQueue<DateTime>();
        var day = new DateTime(2030, 10, 27);
        Start(Runner(shared, new FastClock(day.AddHours(2).AddMinutes(57.5)) { Back = (day.AddHours(3), day.AddHours(2)) }, fired, 4));
        await Until(() => fired.Count == 4);
        Assert.Equal(["02:58", "02:59", "02:01", "02:02"], fired.Select(t => t.ToString("HH:mm")));
    }

    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task AClockSetBack_DoesNotRunATimeTwice(bool shared)
    {
        Save(true, Cron("a", "15,30 2,4 * * *"));
        var fired = new ConcurrentQueue<DateTime>();
        var day = new DateTime(2030, 10, 27);
        Start(Runner(shared, new FastClock(day.AddHours(2).AddMinutes(13.5)) { Back = (day.AddHours(3), day.AddHours(2)) }, fired, 3));
        await Until(() => fired.Count == 3, 60);
        Assert.Equal(["02:15", "02:30", "04:15"], fired.Select(t => t.ToString("HH:mm")));
    }

    [Fact]
    public async Task TheStartLine_NamesWhatIsStopped_AndWhy()
    {
        Save(true, Cron("typo", "every day"), Cron("never", "0 0 31 2 *"), new DaemonTrigger { Id = "inbox", Type = "watch" }, new DaemonTrigger { Id = "odd", Type = "crn" });
        DaemonHost.Follow(null);
        await DaemonHost.BootAsync(asked: false);
        Assert.Contains("No saved schedule runs here: stopped: typo (its schedule \"every day\" is not valid), never (its schedule \"0 0 31 2 *\" never comes), inbox (it has no path), odd (its type \"crn\" is not known).", _said.ToString().Replace("\\u0022", "\"").Replace("\\\"", "\""));
        Assert.Equal("stopped: it has no path", App.DaemonRunner!.StateOf(App.Config.Daemon!.Triggers[2]));
    }

    [Fact]
    public async Task TwoProcessesOnOneConfig_FireOnce_AndTheOtherTakesOver()
    {
        Save(true, Cron("a"));
        var (one, two) = (new ConcurrentQueue<DateTime>(), new ConcurrentQueue<DateTime>());
        var start = new DateTime(2030, 1, 1, 10, 0, 30);
        var first = Runner(true, new FastClock(start), one, 3);
        var second = Runner(true, new FastClock(start.AddMinutes(2)), two, 3);      // it was waiting when the first one ran 10:03
        Start(first);
        await Until(() => one.Count == 3);
        Start(second);
        await Task.Delay(300);
        Assert.Empty(two);
        Assert.Equal(DaemonRunner.Elsewhere, second.StateOf(App.Config.Daemon!.Triggers[0]));

        await first.DisposeAsync();
        await Until(() => two.Count >= 1);
        Assert.Equal(3, one.Last().Minute);
        Assert.Equal(4, two.First().Minute);      // 10:03 is not run again
    }

    [Fact]
    public void AScheduledTime_IsTakenOnce()
    {
        var due = new DateTime(2030, 1, 1, 10, 0, 0);
        Assert.True(DaemonStore.Claim("a", due));
        Assert.False(DaemonStore.Claim("A", due));
        Assert.True(DaemonStore.Claim("b", due));
        Assert.True(DaemonStore.Claim("a", due.AddMinutes(1)));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "daemon.state")), f => f.EndsWith("1001.due"));
    }

    [Fact]
    public async Task AMutedSchedule_DoesNotFire_ButFireNowRunsIt()
    {
        var trigger = Cron("a");
        trigger.Muted = true;
        Save(true, trigger);
        var fired = new ConcurrentQueue<DateTime>();
        var clock = new FastClock(new DateTime(2030, 1, 1, 10, 0, 30));
        var runner = Runner(false, clock, fired, 9);
        Start(runner);
        await Until(() => clock.Waits > 20);
        Assert.Empty(fired);
        Assert.Equal("muted", runner.StateOf(trigger));
        Assert.Equal(DaemonRunner.ManualFire.Started, runner.FireNow(trigger));
        await Until(() => fired.Count == 1);
        trigger.Muted = false;
        await Until(() => fired.Count > 2);
    }

    /// <summary>The server took a schedule over the moment the terminal that owned it let go, and announced its next run although
    /// that terminal had just removed, muted or turned it off.</summary>
    [Theory]
    [InlineData("removed", false)]
    [InlineData("off", false)]
    [InlineData("muted", false)]
    [InlineData("kept", true)]
    public async Task AScheduleTakenOver_IsAnnouncedOnlyWhenItWillRun(string what, bool announced)
    {
        Save(true, Cron("a"));
        var terminal = DaemonStore.TryOwn("a")!;
        await DaemonHost.BootAsync(asked: false);
        var runner = App.DaemonRunner!;
        _mine.Add(runner);
        runner.OnFire = (_, _, _) => Task.CompletedTask;
        await Until(() => runner.StateOf(App.Config.Daemon!.Triggers[0]) == DaemonRunner.Elsewhere);
        if (what != "kept") Assert.Null(what switch { "removed" => DaemonStore.Remove("a"), "off" => DaemonStore.SetEnabled(false), _ => DaemonStore.SetMuted(["a"], true) });
        terminal.Dispose();
        if (announced) await Until(() => _said.ToString().Contains("Next fire"));
        else await Task.Delay(3500);
        Assert.Equal(announced, _said.ToString().Contains("Cron scheduled"));
        Assert.Equal(announced, _said.ToString().Contains("Next fire"));
    }

    [Fact]
    public void Mute_IsSaved_AndReadByTheNextStart()
    {
        Save(true, Cron("a"), Cron("b"));
        DaemonHost.Follow(null);
        Assert.Null(DaemonHost.SetMuted(DaemonHost.Find("A")!, true));
        Assert.Equal([true, false], Saved().Triggers.Select(t => t.Muted));
        Assert.Equal([true, false], App.Config.Daemon!.Triggers.Select(t => t.Muted));
        DaemonCommand.Run("/daemon unmute a");
        Assert.DoesNotContain("muted", File.ReadAllText(PlatformContext.ConfigPath));
    }

    [Theory]
    [InlineData(false, false, false, false, false, false, null)]
    [InlineData(true, false, false, false, false, true, "a thread")]
    [InlineData(false, true, true, false, false, true, "a job")]
    [InlineData(false, false, true, false, false, true, "an ACP session")]
    [InlineData(false, false, false, true, true, true, "a --goal run")]
    [InlineData(false, false, false, false, true, false, "a --stdio run")]
    [InlineData(false, false, false, false, true, true, null)]      // --stdio --daemon typed together: a headless daemon
    public void ChildProcesses_RunNoSchedules(bool thread, bool job, bool acp, bool goal, bool stdio, bool daemon, string? kind)
        => Assert.Equal(kind, DaemonHost.KindOfChild(thread, job, acp, goal, stdio, daemon));

    [Fact]
    public async Task AChild_FollowsTheSetting_ButStartsNothing()
    {
        Save(true, Cron("a"));
        DaemonHost.Follow("a thread");
        await DaemonHost.BootAsync(asked: true);
        Assert.Null(DaemonHost.TurnOn());
        Assert.Null(App.DaemonRunner);
    }

    [Fact]
    public async Task OffAndOn_AreSaved_AndRespectedAtTheNextStart()
    {
        Save(false, Cron("old", "0 3 1 1 *"));
        DaemonHost.Follow(null);
        await DaemonHost.BootAsync(asked: false);
        Assert.Null(App.DaemonRunner);                 // never turned on: nothing starts
        DaemonCommand.Run("/daemon on");
        Assert.True(Saved().Enabled);
        Assert.Contains("Running saved schedules: old", _said.ToString());

        DaemonHost.ResetForTests();                    // a new process
        DaemonHost.Follow(null);
        await DaemonHost.BootAsync(asked: false);
        Assert.True(App.DaemonRunner!.IsStarted);
        DaemonCommand.Run("/daemon off");
        Assert.False(Saved().Enabled);
        Assert.Null(App.DaemonRunner);

        DaemonHost.ResetForTests();
        DaemonHost.Follow(null);
        await DaemonHost.BootAsync(asked: true);       // --daemon does not overrule it
        Assert.Null(App.DaemonRunner);
    }

    [Fact]
    public void Ids_AreDistinct_AlsoForWhatIsSavedAlready()
    {
        Assert.Equal(["rt1", "rt1-3", "rt1-2", "cron1", ""], DaemonStore.DistinctIds([("rt1", "cron"), ("RT1", "cron"), ("rt1-2", "cron"), (null, "cron"), ("", "webhook")]).Select(i => i.ToLowerInvariant()));
        Save(true, Cron("rt1"), Cron("rt1"));
        Assert.Equal("rt2", DaemonHost.FreeId("rt"));
        Assert.Equal(["rt1", "rt1-2"], App.Config.Daemon!.Triggers.Select(t => t.Id));
        Assert.Null(DaemonHost.Remove("rt1-2"));
        Assert.Equal(["rt1"], Saved().Triggers.Select(t => t.Id));
    }

    [Fact]
    public void ANewSchedule_GetsAFreeId_AndOldOnesAreNotStartedBehindTheUsersBack()
    {
        Save(false, Cron("rt1", "0 3 1 1 *"));
        DaemonHost.Follow(null);
        MuxConsole.InputOverride = new StringReader("y\nn\n");        // save it: yes; also start the old one: no
        DaemonCommand.Run("/daemon cron \"0 4 1 1 *\" agent water the plants");
        var saved = Saved();
        Assert.True(saved.Enabled);
        Assert.Equal([("rt1", true), ("rt2", false)], saved.Triggers.Select(t => (t.Id, t.Muted)));
        Assert.Equal("on", App.DaemonRunner!.StateOf(App.Config.Daemon!.Triggers[1]));
    }

    [Fact]
    public async Task Cancel_StopsASavedSchedule_AndRemovesItWhenAsked()
    {
        Save(true, Cron("a", "0 3 1 1 *"), Cron("b", "0 3 1 1 *"));
        DaemonHost.Follow(null);
        await DaemonHost.BootAsync(asked: false);
        MuxConsole.InputOverride = new StringReader("n\ny\n");
        DaemonCommand.Run("/daemon cancel a");
        Assert.True(Saved().Triggers[0].Muted);
        DaemonCommand.Run("/daemon cancel b");
        Assert.Equal(["a"], Saved().Triggers.Select(t => t.Id));
        _said.GetStringBuilder().Clear();
        DaemonCommand.Run("/daemon jobs");
        Assert.Contains("a [cron, saved] muted", _said.ToString());
        Assert.DoesNotContain("b [cron", _said.ToString());
    }

    [Fact]
    public void AnotherProcessesSchedule_SurvivesASaveOfTheWholeConfig()
    {
        Save(true, Cron("a"));
        DaemonHost.Follow("a test");
        Assert.Null(DaemonStore.Add(Cron("fromelsewhere"), turnOn: false));
        App.Config.ShowReasoning = "none";
        Common.SaveConfig(App.Config);
        Assert.Equal(["a", "fromelsewhere"], Saved().Triggers.Select(t => t.Id));
    }

    /// <summary>Also with <c>--daemon</c> or after <c>/daemon on</c>: a terminal that took the bridge while the server started again kept it, without an address to connect to.</summary>
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task ATerminal_LeavesBridgesAndWebhooksToTheServer(bool asked)
    {
        Save(true, new DaemonTrigger { Id = "chat", Type = "bridge", Command = "none" }, new DaemonTrigger { Id = "hook", Type = "webhook" }, Cron("a", "0 3 1 1 *"));
        DaemonHost.Follow(null);
        await DaemonHost.BootAsync(asked);
        if (asked) DaemonCommand.Run("/daemon on");
        Assert.Equal(["needs --serve", "needs --serve", "on"], App.Config.Daemon!.Triggers.Select(App.DaemonRunner!.StateOf));
        Assert.Contains("Running saved schedules: a; not in this terminal (needs --serve): chat, hook.", _said.ToString());
    }

    [Theory] [InlineData(false, "needs --serve or --daemon")] [InlineData(true, null)]
    public async Task ABridgeThatIsToldItsServer_RunsInATerminalWhenTheDaemonWasAskedFor(bool asked, string? why)
    {
        Save(false);
        DaemonHost.Follow(null);
        await DaemonHost.BootAsync(asked);
        App.Config.Daemon!.Enabled = true;
        Assert.Equal(why, DaemonHost.WhyNot(new DaemonTrigger { Id = "chat", Type = "bridge", Env = new() { ["MUX_WS_URL"] = "ws://127.0.0.1:6723/ws" } }));
    }
}
