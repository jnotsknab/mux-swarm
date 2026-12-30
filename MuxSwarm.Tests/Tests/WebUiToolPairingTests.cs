namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Static guards: the web UI pairs a tool result with its call row by callId (browser behavior is covered
/// by the PR's Playwright run). Before the fix attachToolDetail always used the LATEST call row, so with a
/// parallel batch one tool's output opened under a different call.
/// </summary>
public class WebUiToolPairingTests
{
    private static readonly string Html = File.ReadAllText(Path.Combine(RepoRoot(), "Runtime", "mux-web-app", "index.html"));

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    [Fact]
    public void MainViewport_RegistersCallRowsByCallId_AndAttachesTheResultToThatRow()
    {
        Assert.Contains("_rowCallId = ev.callId || null;", Html);
        Assert.Contains("_toolRowsById.set(_rowCallId, row); _rowCallId = null;", Html);
        Assert.Contains("_pairedRow = ev.callId ? _toolRowsById.get(ev.callId) : null;", Html);
        Assert.Contains("attachToolDetail(rawResult, _pairedRow)", Html);
        Assert.Contains("const row = target || _lastToolCallRow;", Html);
    }

    [Fact]
    public void SubAgentCardsAndDaemonLane_PairByCallId()
    {
        Assert.Contains("subToolCall(ev.agent, tn, ev.callId)", Html);
        Assert.Contains("subToolResult(ev.agent, subRaw, ev.summary, ev.callId)", Html);
        Assert.Contains("const byId = callId && r._cards ? r._cards.get(callId) : null;", Html);
        Assert.Contains("const byId = ev.callId && r._cards ? r._cards.get(ev.callId) : null;", Html);
    }
}
