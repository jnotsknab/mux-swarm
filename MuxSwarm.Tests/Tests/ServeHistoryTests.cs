using MuxSwarm.Engine;

namespace MuxSwarm.Tests;

public class ServeHistoryTests
{
    [Fact]
    public void StreamedChunks_AreJoined_AndStatusEventsDropped()
    {
        var history = new ServeHistory();
        history.Add("{\"type\":\"stream\",\"text\":\"Hel\",\"agent\":\"A\"}");
        history.Add("{\"type\":\"thinking_update\",\"status\":\"x\"}");
        history.Add("{\"type\":\"stream\",\"text\":\"lo\",\"agent\":\"A\"}");
        history.Add("{\"type\":\"stream\",\"text\":\"why\",\"agent\":\"A\",\"reasoning\":true}");
        history.Add("{\"type\":\"prompt\"}");

        var lines = history.Snapshot().Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(3, lines.Length);
        Assert.Contains("\"Hello\"", lines[0]);
        Assert.Contains("\"reasoning\":true", lines[1]);
        Assert.Contains("prompt", lines[2]);
    }

    [Fact]
    public void PastTheLimit_TheOldestEventsGo()
    {
        var history = new ServeHistory(60);
        for (var i = 0; i < 10; i++) history.Add($"{{\"type\":\"info\",\"message\":\"m{i}\"}}");

        var kept = history.Snapshot();

        Assert.DoesNotContain("m0", kept);
        Assert.Contains("m9", kept);
    }

    [Fact]
    public void PanelUpdates_DoNotPushOutTheConversation()
    {
        var history = new ServeHistory(2_000);
        history.Add("{\"type\":\"user_input\",\"text\":\"hello\"}");
        for (int i = 0; i < 100; i++)
            history.Add($"{{\"type\":\"ext_panel\",\"op\":\"update\",\"extension\":\"vitals\",\"id\":\"live\",\"version\":{i}}}");
        Assert.Equal("{\"type\":\"user_input\",\"text\":\"hello\"}\n", history.Snapshot());
    }

    [Fact]
    public void JoinedChunks_KeepWhoseRunTheyBelongTo()
    {
        var history = new ServeHistory();
        history.Add("{\"type\":\"stream\",\"text\":\"mine\",\"agent\":\"A\"}");
        history.Add("{\"type\":\"stream\",\"text\":\"the \",\"agent\":\"A\",\"origin\":\"daemon\",\"lane\":\"daemon:nightly\"}");
        history.Add("{\"type\":\"stream\",\"text\":\"job\",\"agent\":\"A\",\"origin\":\"daemon\",\"lane\":\"daemon:nightly\"}");

        var lines = history.Snapshot().Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(2, lines.Length);
        Assert.DoesNotContain("origin", lines[0]);
        Assert.Contains("\"text\":\"the job\"", lines[1]);
        Assert.Contains("\"origin\":\"daemon\"", lines[1]);
        Assert.Contains("\"lane\":\"daemon:nightly\"", lines[1]);
    }

    [Fact]
    public void ChunksOfTwoRunsWithOneName_StayApart()
    {
        var history = new ServeHistory();
        foreach (var run in new[] { "bg1", "bg1", "bg2" })
            history.Add($"{{\"type\":\"stream\",\"text\":\"x\",\"agent\":\"A\",\"origin\":\"subagent\",\"lane\":\"sub:A\",\"run\":\"{run}\"}}");

        var lines = history.Snapshot().Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(2, lines.Length);
        Assert.Contains("\"text\":\"xx\"", lines[0]);
        Assert.Contains("\"run\":\"bg1\"", lines[0]);
        Assert.Contains("\"run\":\"bg2\"", lines[1]);
    }
}
