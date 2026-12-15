using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine;
using MuxSwarm.Engine.NativeTools;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Output-cap cut-offs: a tool call that does not fit the model's output limit is dropped, so the loop must
/// tell the model (not just "continue") and stop retrying when cut-offs keep producing nothing; and the write
/// tool can append, so a large file can be written in parts.
/// </summary>
[Collection("ConsoleState")]
public class OutputCapContinueTests : IDisposable
{
    private readonly string _root;
    private readonly AppConfig _prevConfig;

    public OutputCapContinueTests()
    {
        _prevConfig = App.Config;
        _root = Path.Combine(Path.GetTempPath(), "muxcap_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        App.Config = new AppConfig();
        App.Config.Filesystem.AllowedPaths = new() { _root };
        App.Config.Filesystem.SecurityMode = "standard";
    }

    public void Dispose()
    {
        App.Config = _prevConfig;
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void Nudge_TellsTheModelACutOffToolCallDidNotRun()
    {
        Assert.StartsWith("continue", OutputCapContinue.Nudge);
        Assert.Contains("NOT executed", OutputCapContinue.Nudge);
        Assert.Contains("append=true", OutputCapContinue.Nudge);
    }

    [Fact]
    public void RepeatedEmptyCutoffs_StopRetrying_ProseKeepsGoing()
    {
        // Long prose: every pass streams text, so it keeps auto-continuing up to the cap.
        Assert.True(OutputCapContinue.ShouldContinue(autoContinues: 5, maxAutoContinues: 10, producedOutput: true, emptyCutoffsInARow: 0));
        // A first empty cut-off still gets one informed retry.
        Assert.True(OutputCapContinue.ShouldContinue(0, 10, producedOutput: false, emptyCutoffsInARow: 1));
        // Two in a row with nothing produced (the same oversized write again): stop, don't burn the budget.
        Assert.False(OutputCapContinue.ShouldContinue(1, 10, producedOutput: false, emptyCutoffsInARow: 2));
        // The configured cap still wins.
        Assert.False(OutputCapContinue.ShouldContinue(10, 10, producedOutput: true, emptyCutoffsInARow: 0));
    }

    private static async Task<string> Write(string path, string content, bool? append = null)
    {
        var fn = (AIFunction)FilesystemTools.Build().First(t => ((AIFunction)t).Name == "Filesystem_write_file");
        var args = new AIFunctionArguments { ["path"] = path, ["content"] = content };
        if (append is bool a) args["append"] = a;
        var res = await fn.InvokeAsync(args, CancellationToken.None);
        return res?.ToString() ?? "";
    }

    [Fact]
    public async Task WriteFile_AppendAddsToTheEnd_DefaultStillOverwrites()
    {
        string f = Path.Combine(_root, "big.py");
        Assert.Contains("Wrote", await Write(f, "part1\n"));
        var r = await Write(f, "part2\n", append: true);
        Assert.Contains("Appended", r);
        Assert.Equal("part1\npart2\n", File.ReadAllText(f));
        await Write(f, "fresh\n");
        Assert.Equal("fresh\n", File.ReadAllText(f));
        string g = Path.Combine(_root, "new.txt");
        await Write(g, "x", append: true);   // append to a missing file creates it
        Assert.Equal("x", File.ReadAllText(g));
    }

    [Fact]
    public void Loop_SendsTheNudge_NotABareContinue()
    {
        // The orchestrator must resume with the explanatory nudge (source pin: a bare "continue" told the
        // model nothing and it retried the same dropped call until the auto-continue budget ran out).
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "Engine", "SingleAgentOrchestrator.cs"));
        int capBranch = src.IndexOf("OutputCapContinue.ShouldContinue(", StringComparison.Ordinal);
        Assert.True(capBranch > 0, "the output-cap branch must use OutputCapContinue.ShouldContinue");
        string branch = src.Substring(capBranch, 600);
        Assert.Contains("new ChatMessage(ChatRole.User, OutputCapContinue.Nudge)", branch);
        Assert.DoesNotContain("new ChatMessage(ChatRole.User, \"continue\")", branch);
    }

    [Fact]
    public void ReasoningOnlyCutoff_CountsAsProgress()
    {
        // A reasoning model cut off mid-thought streams reasoning, not text: that is progress (it keeps
        // auto-continuing as before), not a dropped tool call.
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "Engine", "SingleAgentOrchestrator.cs"));
        Assert.Contains("bool passProduced = passToolResult || passReasoning ||", src);
        Assert.Contains("passReasoning = true;", src);
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
