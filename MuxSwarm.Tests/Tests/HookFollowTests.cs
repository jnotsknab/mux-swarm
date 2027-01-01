using MuxSwarm.Engine;
using MuxSwarm.State;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>Hooks saved while Mux runs: they start without a restart, but never without the user's yes.</summary>
[Collection("ConsoleState")]
public sealed class HookFollowTests : IDisposable
{
    private readonly List<HookConfig> _before = [.. HookWorker.Loaded];

    public HookFollowTests() => HookWorker.Replace([]);
    public void Dispose() => HookWorker.Replace(_before);

    private static HookConfig Hook(string id, string command = "python") =>
        new() { Id = id, Command = command, Args = ["/tmp/say it.py"], When = new HookClause { Events = ["turn_complete"] } };

    [Fact]
    public void ANewHook_RunsOnlyAfterAYes_ToTheWholeCommand()
    {
        string? asked = null;
        var said = HookWorker.Follow([Hook("bell")], q => { asked = q; return false; });
        Assert.Contains("did not allow: bell", said);
        Assert.Equal(0, HookWorker.Count);
        Assert.Contains("bell, on turn_complete: python /tmp/say it.py", asked);

        Assert.Contains("active now: bell", HookWorker.Follow([Hook("bell")], _ => true));
        Assert.Equal("bell", Assert.Single(HookWorker.Loaded).Id);
    }

    [Fact]
    public void WhereNobodyCanBeAsked_NothingNewRuns()
    {
        Assert.Contains("not active yet: bell", HookWorker.Follow([Hook("bell")], null));
        Assert.Equal(0, HookWorker.Count);
    }

    [Fact]
    public void AKnownHookIsNotAskedAgain_AChangedOneIs_AndTakingOneAwayNeedsNoYes()
    {
        HookWorker.Replace([Hook("a"), Hook("b")]);
        static bool Never(string q) => throw new InvalidOperationException(q);
        Assert.Null(HookWorker.Follow([Hook("a"), Hook("b")], Never));
        Assert.Contains("active now: a.", HookWorker.Follow([Hook("a")], Never));
        Assert.Contains("did not allow: a", HookWorker.Follow([Hook("a", "other")], _ => false));
        Assert.Equal("python", Assert.Single(HookWorker.Loaded).Command);
    }
}
