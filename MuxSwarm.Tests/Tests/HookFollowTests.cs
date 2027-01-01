using MuxSwarm.Engine;
using MuxSwarm.State;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>Hooks saved while Mux runs: they start without a restart, but never without the user's yes.</summary>
[Collection("ConsoleState")]
public sealed class HookFollowTests : IDisposable
{
    private readonly List<HookConfig> _before = [.. HookWorker.Loaded];
    private readonly string _state = Path.Combine(Path.GetTempPath(), "mux-hooks-" + Guid.NewGuid().ToString("N")[..8] + ".json");

    public HookFollowTests() { HookTrust.PathOverride = _state; HookTrust.Forget(); HookTrust.Begin([]); HookWorker.Replace([]); }
    public void Dispose() { HookWorker.Replace(_before); HookTrust.PathOverride = null; HookTrust.Forget(); File.Delete(_state); }

    private static bool Never(string q, IReadOnlyList<string> programs) => throw new InvalidOperationException(q);
    private static bool Yes(string q, IReadOnlyList<string> programs) => true;
    private static bool No(string q, IReadOnlyList<string> programs) => false;

    private static HookConfig Hook(string id, string command = "python") =>
        new() { Id = id, Command = command, Args = ["/tmp/say it.py"], When = new HookClause { Events = ["turn_complete"] } };

    [Fact]
    public void ANewHook_RunsOnlyAfterAYes_ToTheWholeCommand()
    {
        IReadOnlyList<string> shown = [];
        var said = HookWorker.Follow([Hook("bell")], (_, programs) => { shown = programs; return false; });
        Assert.Contains("did not allow: bell", said);
        Assert.Equal(0, HookWorker.Count);
        Assert.Equal("bell, on turn_complete:\npython \"/tmp/say it.py\"", Assert.Single(shown));

        Assert.Contains("active now: bell", HookWorker.Follow([Hook("bell")], Yes));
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
        HookWorker.Follow([Hook("a"), Hook("b")], Yes);
        Assert.Null(HookWorker.Follow([Hook("a"), Hook("b")], Never));
        Assert.Contains("active now: a.", HookWorker.Follow([Hook("a")], Never));
        Assert.Contains("did not allow: a", HookWorker.Follow([Hook("a", "other")], No));
        Assert.Equal("python", Assert.Single(HookWorker.Loaded).Command);
    }

    /// <summary>What an undo or an edit brings back is no reason to run it: a refused or removed hook is asked about again.</summary>
    [Fact]
    public void ARefusedOrRemovedHook_ThatComesBack_IsAskedAbout()
    {
        HookWorker.Follow([Hook("bell")], No);
        Assert.Contains("did not allow: bell", HookWorker.Follow([Hook("bell")], No));
        HookWorker.Follow([Hook("bell")], Yes);
        HookWorker.Follow([], Never);
        HookWorker.Follow([Hook("bell")], null);
        Assert.Equal(0, HookWorker.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARestart_StartsOnlyAcceptedHooks(bool accepted)
    {
        bool stdio = MuxConsole.StdioMode;
        HookWorker.Follow([Hook("old")], Yes);
        HookWorker.Follow([Hook("old"), Hook("bell")], accepted ? Yes : No);
        HookWorker.Stop();
        HookTrust.Forget();                                        // a new process knows only the file
        try
        {
            MuxConsole.StdioMode = true;                           // serve: nobody is asked at the start
            HookWorker.Start([Hook("old"), Hook("bell")]);
            Assert.Equal(accepted ? ["old", "bell"] : ["old"], HookWorker.Loaded.Select(h => h.Id));
        }
        finally { HookWorker.Stop(); MuxConsole.StdioMode = stdio; }
    }

    [Fact]
    public void HooksFromBeforeTheListExisted_GoOn()
    {
        File.Delete(_state);
        HookTrust.Forget();
        HookTrust.Begin([Hook("old")]);
        HookTrust.Forget();
        Assert.True(HookTrust.Accepted(Hook("old")));
        Assert.False(HookTrust.Accepted(Hook("old", "other")));
        File.WriteAllText(_state, "{ damaged");
        Assert.False(HookTrust.Accepted(Hook("old")));
    }
}
