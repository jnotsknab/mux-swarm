using MuxSwarm.Engine.Tui;

namespace MuxSwarm.Tests.Tests;

/// <summary>The Agent View draws a window of rows that scrolls with the selection: the header
/// counts every listed agent and the arrows reach all of them.</summary>
public class AgentViewScrollTests
{
    private static List<(string, string, string)> Snap(params string[] names)
        => names.Select(n => (n, "working", TuiComponents.AgentTint(n))).ToList();

    private static string[] Names(int count)
        => Enumerable.Range(1, count).Select(i => $"agent-{i:00}").ToArray();

    // The window as drawn: its agents plus the two "+N more" counts (0 when the hint is absent).
    private static (List<string> Agents, int Above, int Below, string Header) Draw(AgentView view, DateTime now)
    {
        var lanes = new List<(int Row, string Agent)>();
        var rows = view.RenderDashboard(80, now, 0, null, lanes);
        foreach (var (row, agent) in lanes) Assert.Contains(agent, rows[row]);   // mouse hit rows follow the window
        return (lanes.Select(l => l.Agent).ToList(), Hint(rows, "\u2191 +"), Hint(rows, "\u2193 +"), rows[0]);
    }

    private static int Hint(List<string> rows, string prefix)
    {
        var row = rows.FirstOrDefault(r => r.Contains(prefix));
        if (row is null) return 0;
        string tail = row[(row.IndexOf(prefix, StringComparison.Ordinal) + prefix.Length)..];
        return int.Parse(tail[..tail.IndexOf(' ')]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(9)]
    [InlineData(30)]
    public void Arrows_ReachEveryAgent_AndTheWindowFollows(int count)
    {
        var view = new AgentView();
        var now = DateTime.UtcNow;
        var names = Names(count);
        view.SetRows(Snap(names), now);
        view.Open();
        int drawn = Math.Min(count, AgentView.MaxVisible);

        // Down to the last agent and past it, then back up to the first and past that.
        var path = Enumerable.Range(0, count).Concat(Enumerable.Range(0, count).Reverse()).ToList();
        int at = 0, top = 0;
        foreach (int target in path)
        {
            view.Move(target - at, now);
            at = target;
            top = Math.Clamp(top, Math.Max(0, at - drawn + 1), at);
            var screen = Draw(view, now);
            Assert.Equal(names[at], view.SelectedAgent(now));
            Assert.Equal(names.Skip(top).Take(drawn), screen.Agents);
            Assert.Equal(top, screen.Above);
            Assert.Equal(count - top - drawn, screen.Below);
            Assert.Contains($" {count} running", screen.Header);
        }

        view.Move(-1, now);
        Assert.Equal(count == 0 ? null : names[0], view.SelectedAgent(now));
        view.Move(count + 5, now);
        view.Move(+1, now);
        Assert.Equal(count == 0 ? null : names[^1], view.SelectedAgent(now));
        Assert.Contains($" {count} running", Draw(view, now).Header);
    }

    [Fact]
    public void Refresh_KeepsTheSelectedAgent_WhenTheListGrowsShrinksOrReorders()
    {
        var view = new AgentView();
        var now = DateTime.UtcNow;
        var names = Names(9);
        view.SetRows(Snap(names), now);
        view.Open();
        view.Move(+7, now);
        Draw(view, now);

        foreach (var next in new[] { Names(30), names.Reverse().ToArray(), new[] { "agent-08", "agent-09" }, Names(9) })
        {
            view.SetRows(Snap(next), now);
            var screen = Draw(view, now);
            Assert.Equal("agent-08", view.SelectedAgent(now));
            Assert.Contains("agent-08", screen.Agents);
            Assert.Equal(Math.Min(view.VisibleRows(now, out int outside).Count, AgentView.MaxVisible), screen.Agents.Count);
            Assert.Equal(outside, screen.Above + screen.Below);
        }
    }

    [Fact]
    public void HiddenAgentBelowTheFifthRow_IsReachableAndTagged()
    {
        var view = new AgentView();
        var now = DateTime.UtcNow;
        var snap = Snap(Names(9));
        snap[8] = ("agent-09", "hidden \u00b7 working", snap[8].Item3);
        view.SetRows(snap, now);
        view.Open();
        view.Move(+6, now);
        view.MarkHidden("agent-07", hidden: true);      // what 'h' does to the selected lane
        Assert.Contains(view.RenderDashboard(80, now, 0), r => r.Contains("agent-07") && r.Contains("[hidden]"));
        view.Move(+2, now);
        Assert.Equal("agent-09", view.SelectedAgent(now));
        Assert.Contains(view.RenderDashboard(80, now, 0), r => r.Contains("agent-09") && r.Contains("[hidden]"));
    }

    [Fact]
    public void Reopen_KeepsTheSelectionInTheDrawnWindow()
    {
        var view = new AgentView();
        var now = DateTime.UtcNow;
        view.SetRows(Snap(Names(9)), now);
        view.Open();
        view.Move(+8, now);
        view.Close();
        view.SetRows(Snap(Names(9)), now);
        view.Open();
        Assert.Contains(view.SelectedAgent(now)!, Draw(view, now).Agents);
    }

    [Fact]
    public void FinishedRows_StayReachable_ButAreNotCountedAsRunning()
    {
        var view = new AgentView();
        var t0 = DateTime.UtcNow;
        var names = Names(9);
        view.SetRows(Snap(names), t0);
        view.Open();
        view.Move(+8, t0);
        Draw(view, t0);
        view.SetRows(Snap(names.Take(6).ToArray()), t0);   // the last three finish, the selection among them

        var screen = Draw(view, t0);
        Assert.Contains(" 6 running", screen.Header);
        Assert.Equal(4, screen.Above);
        Assert.Equal("agent-09", view.SelectedAgent(t0));
        Assert.Equal("agent-09", screen.Agents[^1]);

        // Past the idle window only the selected finished row is left, until the selection leaves it.
        var later = t0 + AgentView.IdleHideAfter + TimeSpan.FromSeconds(1);
        Assert.Equal(2, Draw(view, later).Above);
        view.Move(-1, later);
        Assert.Equal("agent-06", view.SelectedAgent(later));
        var after = Draw(view, later);
        Assert.Equal(1, after.Above);
        Assert.Equal(0, after.Below);
        Assert.DoesNotContain("agent-09", after.Agents);
    }
}
