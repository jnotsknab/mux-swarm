using MuxSwarm.Engine;
using MuxSwarm.State;

namespace MuxSwarm.Tests.Web;

/// <summary>"Fire now" for a daemon trigger: what it refuses, before any model call.</summary>
public sealed class DaemonFireNowTests
{
    private static DaemonTrigger Trigger(string? goal) => new() { Id = "t", Type = "cron", Goal = goal };

    [Fact]
    public async Task A_daemon_that_is_not_running_fires_nothing()
    {
        await using var runner = new DaemonRunner(new DaemonConfig());
        Assert.Equal(DaemonRunner.ManualFire.NotStarted, runner.FireNow(Trigger("say hello")));
    }

    [Fact]
    public async Task A_trigger_without_a_goal_is_refused()
    {
        await using var runner = new DaemonRunner(new DaemonConfig());
        runner.Start(_ => null!, [], []);
        Assert.Equal(DaemonRunner.ManualFire.NoGoal, runner.FireNow(Trigger(" ")));
    }
}
