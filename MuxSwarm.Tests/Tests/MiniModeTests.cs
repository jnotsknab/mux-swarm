using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine;
using MuxSwarm.Engine.NativeTools;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>Mini mode: one short prompt, a fixed shell + file toolset, single-agent only.</summary>
[Collection("ConsoleState")]
public class MiniModeTests
{
    [Fact]
    public void Prompt_IsShort_AndCarriesNoInjectedContext()
    {
        string p = MiniMode.BuildPrompt(@"C:\work\repo");
        int words = p.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        Assert.InRange(words, 80, 300);
        Assert.Contains(@"C:\work\repo", p);
        foreach (var marker in new[] { "INJECTED CONTEXT", "BRAIN", "MEMORY", "Planning Mode", "Memory Layers", "skill" })
            Assert.DoesNotContain(marker, p, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Tools_AreExactlyTheMiniSet_FromTheRealNativePool()
    {
        // The session pool can hold the native tools twice (agent-filtered + the raw native pool): names must stay unique.
        var pool = FilesystemTools.Build().Concat(ReplShellTools.Build()).Concat(FilesystemTools.Build()).Concat(ReplShellTools.Build()).ToList();
        pool.Add(AIFunctionFactory.Create(() => "x", "list_skills"));
        pool.Add(AIFunctionFactory.Create(() => "x", "delegate_parallel"));
        pool.Add(AIFunctionFactory.Create(() => "x", "BraveSearchMCP_brave_web_search"));
        var names = MiniMode.FilterTools(pool).Select(t => ((AIFunction)t).Name).OrderBy(n => n).ToArray();
        Assert.Equal(MiniMode.ToolNames.OrderBy(n => n).ToArray(), names);   // every mini tool exists natively
        Assert.Equal(8, names.Length);
    }

    [Fact]
    public void OnlyTheUsersOwnLeadSession_IsReplaced()
    {
        bool prev = MiniMode.Enabled;
        try
        {
            MiniMode.Enabled = true;
            Assert.True(MiniMode.AppliesTo(null, daemonRun: false));
            Assert.False(MiniMode.AppliesTo("onboarding brief", daemonRun: false));   // /onboard, agent-creation helper
            Assert.False(MiniMode.AppliesTo(null, daemonRun: true));                  // daemon/webhook run
            MiniMode.Enabled = false;
            Assert.False(MiniMode.AppliesTo(null, daemonRun: false));
        }
        finally { MiniMode.Enabled = prev; }
    }

    [Fact]
    public void AgentWithoutShellOrFilesystem_GetsNoTools()
    {
        // An agent whose swarm.json grants no Shell/Filesystem has only non-native tools after its ToolFilter.
        var agentFiltered = new List<AITool> { AIFunctionFactory.Create(() => "x", "list_skills"), AIFunctionFactory.Create(() => "x", "BraveSearchMCP_brave_web_search") };
        Assert.Empty(MiniMode.FilterTools(agentFiltered));
    }

    [Theory]
    [InlineData("/swarm", true)]
    [InlineData("/pswarm", true)]
    [InlineData("/teams", true)]
    [InlineData("/teams myteam", true)]
    [InlineData("/giga", true)]
    [InlineData("/agent", false)]
    [InlineData("/stateless", false)]
    [InlineData("/mini off", false)]
    public void MultiAgentInterfaces_AreBlocked(string cmd, bool blocked) =>
        Assert.Equal(blocked, MiniMode.BlocksCommand(cmd));

    [Fact]
    public void Config_RoundTripsMinimal_DefaultOff()
    {
        Assert.False(new AppConfig().Minimal);
        var cfg = JsonSerializer.Deserialize<AppConfig>("{\"minimal\": true}")!;
        Assert.True(cfg.Minimal);
    }

    [Fact]
    public void Orchestrator_ReplacesPromptAndTools_WhenOn()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "Engine", "SingleAgentOrchestrator.cs"));
        int at = src.IndexOf("if (MiniMode.AppliesTo(", StringComparison.Ordinal);
        Assert.True(at > 0);
        string block = src.Substring(at, 900);
        Assert.Contains("systemPrompt = MiniMode.BuildPrompt();", block);
        // narrows the agent's already-filtered tools; never re-adds the raw native pool (that bypassed swarm.json gating)
        Assert.Contains("MiniMode.FilterTools(singleAgentTools)", block);
        Assert.DoesNotContain("nativePool", block);
        // applied right before the agent's options are built, after every other prompt/tool addition
        Assert.True(at < src.IndexOf("Instructions = systemPrompt", StringComparison.Ordinal));
        Assert.True(at > src.IndexOf("systemPrompt += GigaMode.Preamble();", StringComparison.Ordinal));
    }

    [Fact]
    public void CliFlag_IsAppliedAfterArgsAreParsed()
    {
        // --mini only sets a field in ParseArgs, so MiniMode.Enabled must be resolved after it (it was read
        // before ParseArgs once, and --mini silently did nothing).
        var app = File.ReadAllText(Path.Combine(RepoRoot(), "App.cs"));
        int parse = app.IndexOf("var parsed = ParseArgs(args);", StringComparison.Ordinal);
        int apply = app.IndexOf("MiniMode.Enabled = _cliMini || Config.Minimal;", StringComparison.Ordinal);
        Assert.True(parse > 0 && apply > parse, "MiniMode.Enabled must be set after ParseArgs");
        Assert.Contains("case \"--mini\":", app);
    }

    [Fact]
    public void DaemonRuns_AreMarked_EvenWithoutANamedAgent()
    {
        // An agent-mode trigger without "agent" passes agentDef: null, so the daemon signal must be explicit.
        var daemon = File.ReadAllText(Path.Combine(RepoRoot(), "State", "DaemonRunner.cs"));
        int call = daemon.IndexOf("SingleAgentOrchestrator.ChatAgentAsync(", StringComparison.Ordinal);
        Assert.True(call > 0);
        Assert.Contains("daemonRun: true", daemon.Substring(call, 1200));
        var orch = File.ReadAllText(Path.Combine(RepoRoot(), "Engine", "SingleAgentOrchestrator.cs"));
        Assert.Contains("MiniMode.AppliesTo(systemPromptOverride, daemonRun)", orch);
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
