using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Tui;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// One model step can request several tools; their results stream back only after every call was seen.
/// Each result must be labelled with (and rendered under) ITS OWN call, never the most recent call.
/// Before the fix every tool loop labelled results with the last call's name, so a parallel batch
/// [list_skills, read_skill, mux_refresh] produced three "mux_refresh" results.
/// </summary>
public class ToolCallNamesTests
{
    [Fact]
    public void ParallelBatch_EachResultGetsItsOwnCallsName()
    {
        var names = new ToolCallNames();
        names.Remember(new FunctionCallContent("a", "list_skills"));
        names.Remember(new FunctionCallContent("b", "read_skill"));
        names.Remember(new FunctionCallContent("c", "mux_refresh"));
        Assert.Equal("list_skills", names.NameFor("a"));
        Assert.Equal("read_skill", names.NameFor("b"));
        Assert.Equal("mux_refresh", names.NameFor("c"));
    }

    [Fact]
    public void UnknownOrMissingId_FallsBackToTheLatestCall_ThenUnknown()
    {
        var names = new ToolCallNames();
        Assert.Equal("unknown", names.NameFor(null));
        names.Remember(new FunctionCallContent("a", "read_file"));
        Assert.Equal("read_file", names.NameFor("zzz"));
        Assert.Equal("read_file", names.NameFor(null));
    }
}

/// <summary>
/// TUI: the lead loop does not announce calls in the TUI, so each merged line is labelled with the name the
/// engine passes with the result. A parallel batch must commit one line per tool, each with its own output.
/// </summary>
[Collection("ConsoleState")]
public class TuiToolPairingTests
{
    private sealed class Term : ITuiTerminal
    {
        public int Width { get; set; } = 120;
        public int Height { get; set; } = 20;
        public System.Text.StringBuilder Out { get; } = new();
        public void Write(string text) => Out.Append(text);
        public void Flush() { }
    }

    private static string Plain(string s) => System.Text.RegularExpressions.Regex.Replace(s, "\u001b\\[[0-9;?]*[A-Za-z]", "");

    [Fact]
    public void ParallelBatch_EachMergedLineCarriesItsOwnToolAndOutput()
    {
        var d = new TuiDriver(new Term(), frameEngine: true);
        var names = new ToolCallNames();
        string[] tools = ["list_skills", "read_skill", "mux_refresh"];
        for (int i = 0; i < tools.Length; i++) names.Remember(new FunctionCallContent("c" + i, tools[i]));
        for (int i = 0; i < tools.Length; i++)
            d.ResolveMergedToolResult("output #" + i, toolName: names.NameFor("c" + i));
        d.CommitLine("next");   // flushes the last settling result
        var rows = d.ComposeFrameRows().Select(Plain).ToList();
        for (int i = 0; i < tools.Length; i++)
        {
            string tool = tools[i], output = "output #" + i;
            Assert.Contains(rows, r => r.Contains(tool) && r.Contains(output));          // old code: every line said mux_refresh
            Assert.DoesNotContain(rows, r => r.Contains(output) && !r.Contains(tool));
        }
    }
}

/// <summary>End to end through the real tool loops: NDJSON tool_result events of a parallel batch.</summary>
[Collection("ConsoleState")]
public class ToolResultPairingTurnTests : IDisposable
{
    private readonly FieldInfo _swarmPath = typeof(PlatformContext).GetField("_swarmPathOverride", BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly object? _oldPath;
    private readonly AppConfig _config = App.Config;
    private readonly SwarmConfig? _swarm = App.SwarmConfig;
    private readonly ExecutionLimits _limits = ExecutionLimits.Current;
    private readonly Common.AgentDefinition? _def = SingleAgentOrchestrator.AgentDef;
    private readonly IList<ModelContextProtocol.Client.McpClientTool>? _mcp = App.McpTools;
    private readonly AutoInject.Mode _inject = AutoInject.Current;
    private readonly bool _giga = App.GigaMode;
    private readonly bool _stdio = MuxConsole.StdioMode;
    private readonly TextWriter _out = Console.Out;
    private readonly StringWriter _sink = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mux-toolpair-" + Guid.NewGuid().ToString("N"));

    private static readonly string[] Tools = ["alpha_tool", "beta_tool", "gamma_tool"];

    public ToolResultPairingTurnTests()
    {
        _oldPath = _swarmPath.GetValue(null);
        Directory.CreateDirectory(_dir);
        App.Config = new AppConfig();
        App.SwarmConfig = new SwarmConfig();
        string path = Path.Combine(_dir, "Swarm.json");
        File.WriteAllText(path, JsonSerializer.Serialize(App.SwarmConfig));
        _swarmPath.SetValue(null, path);
        ExecutionLimits.Current = new ExecutionLimits();
        App.McpTools = new List<ModelContextProtocol.Client.McpClientTool>();
        AutoInject.Current = AutoInject.Mode.None;
        App.GigaMode = false;
        MuxConsole.StdioMode = true;
        Console.SetOut(_sink);
        SingleAgentOrchestrator.AgentDef = new Common.AgentDefinition("Lead", "test", "unused", false,
            tools => [.. tools, .. MakeTools()]);
    }

    public void Dispose()
    {
        _swarmPath.SetValue(null, _oldPath);
        App.Config = _config; App.SwarmConfig = _swarm; ExecutionLimits.Current = _limits;
        SingleAgentOrchestrator.AgentDef = _def; App.McpTools = _mcp; AutoInject.Current = _inject; App.GigaMode = _giga;
        MuxConsole.StdioMode = _stdio; Console.SetOut(_out);
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private static AITool[] MakeTools() =>
        [.. Tools.Select(n => (AITool)AIFunctionFactory.Create(() => "output of " + n, n))];

    /// <summary>First call: all three tools in ONE step (parallel batch). Then a plain answer.</summary>
    private sealed class BatchModel : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            bool haveResults = messages.SelectMany(x => x.Contents).OfType<FunctionResultContent>().Any();
            if (!haveResults)
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                    [.. Tools.Select((n, i) => (AIContent)new FunctionCallContent("call-" + i, n, new Dictionary<string, object?>()))]);
            else
                yield return new ChatResponseUpdate(ChatRole.Assistant, "DONE");
        }

        public object? GetService(Type t, object? k = null) => null;
        public void Dispose() { }
    }

    private List<(string Tool, string? CallId, string Result)> Results()
    {
        var list = new List<(string, string?, string)>();
        foreach (var line in _sink.ToString().Split('\n'))
        {
            var t = line.Trim();
            if (t.Length == 0 || t[0] != '{') continue;
            using var doc = JsonDocument.Parse(t);
            var r = doc.RootElement;
            if (!r.TryGetProperty("type", out var ty) || ty.GetString() != "tool_result") continue;
            list.Add((r.GetProperty("tool").GetString()!,
                r.TryGetProperty("callId", out var c) ? c.GetString() : null,
                r.TryGetProperty("result", out var res) ? res.GetString() ?? "" : ""));
        }
        return list;
    }

    private void AssertEachResultUnderItsOwnCall(bool expectCallIds)
    {
        var results = Results();
        Assert.Equal(3, results.Count);
        foreach (var (tool, callId, result) in results)
        {
            Assert.Equal("output of " + tool, result);   // old code: every result labelled "gamma_tool"
            if (expectCallIds) Assert.Equal("call-" + Array.IndexOf(Tools, tool), callId);
        }
    }

    [Fact]
    public async Task LeadTurn_ParallelBatch_EachToolResultCarriesItsOwnCallsName()
    {
        var client = new BatchModel().AsBuilder().UseFunctionInvocation().Build();
        await SingleAgentOrchestrator.ChatAgentAsync(client, CancellationToken.None, maxIterations: 3,
            systemPromptOverride: "test", persistSession: false, incomingGoal: "run all three")
            .WaitAsync(TimeSpan.FromSeconds(30));
        AssertEachResultUnderItsOwnCall(expectCallIds: true);
    }

    [Fact]
    public async Task SwarmSpecialist_ParallelBatch_EachToolResultCarriesItsOwnCallsNameAndCallId()
    {
        // The agent wraps its client with function invocation itself (as the real specialists do).
        var agent = new BatchModel().AsAIAgent(new ChatClientAgentOptions
        {
            Name = "Worker",
            ChatOptions = new ChatOptions { Tools = [.. MakeTools()] },
        });
        var spec = (agent, await agent.CreateSessionAsync(),
            new Common.AgentDefinition("Worker", "test", "unused", false, t => t));
        // The per-tool counter (mux.tool.calls) must count each tool once, not the last tool three times.
        var counted = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (inst, l) => { if (inst.Name == "mux.tool.calls") l.EnableMeasurementEvents(inst); };
        listener.SetMeasurementEventCallback<long>((inst, v, tags, _) =>
        {
            string? agentTag = null, toolTag = null;
            foreach (var t in tags) { if (t.Key == "agent") agentTag = t.Value as string; else if (t.Key == "tool") toolTag = t.Value as string; }
            if (agentTag == "Worker" && toolTag is not null) counted.Add(toolTag);
        });
        listener.Start();
        await MultiAgentOrchestrator.RunSubAgentAsync(spec, "run all three", 1, CancellationToken.None, cleanSession: true)
            .WaitAsync(TimeSpan.FromSeconds(30));
        AssertEachResultUnderItsOwnCall(expectCallIds: true);
        Assert.Equal(Tools.Order(), counted.Order());
    }
}
