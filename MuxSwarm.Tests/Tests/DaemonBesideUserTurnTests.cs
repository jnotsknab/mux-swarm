using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine;

namespace MuxSwarm.Tests.Tests;

/// <summary>A daemon job that runs during the user's turn: messages and Stop still belong to the user's turn.</summary>
[Collection("ConsoleState")]
public sealed class DaemonBesideUserTurnTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    private readonly (AppConfig, IList<ModelContextProtocol.Client.McpClientTool>?, Common.AgentDefinition?, bool, TextWriter, TextReader) _prev =
        (App.Config, App.McpTools, SingleAgentOrchestrator.AgentDef, MuxConsole.StdioMode, Console.Out, MuxConsole.InputOverride);
    private readonly StdinCancelMonitor? _monitor = StdinCancelMonitor.Instance is null ? StdinCancelMonitor.Start(startPaused: true) : null;

    public DaemonBesideUserTurnTests()
    {
        App.Config = new AppConfig();
        App.McpTools = new List<ModelContextProtocol.Client.McpClientTool>();
        SingleAgentOrchestrator.AgentDef = new Common.AgentDefinition("Lead", "test", "unused", false, tools => tools);
        MuxConsole.StdioMode = true;
        Console.SetOut(new StringWriter());
        SingleAgentOrchestrator.DrainSteer();
        SingleAgentOrchestrator.ClearAfterTurn();
    }

    public void Dispose()
    {
        SingleAgentOrchestrator.DrainSteer();
        SingleAgentOrchestrator.ClearAfterTurn();
        _monitor?.Dispose();
        (App.Config, App.McpTools, SingleAgentOrchestrator.AgentDef, MuxConsole.StdioMode, _, MuxConsole.InputOverride) = _prev;
        Console.SetOut(_prev.Item5);
    }

    private static Task User(IChatClient client) => Task.Run(() => SingleAgentOrchestrator.ChatAgentAsync(client, CancellationToken.None,
        maxIterations: 3, systemPromptOverride: "test", persistSession: false, incomingGoal: "the user's goal"));

    private static Task Job(IChatClient client, bool ownAgent) => Task.Run(async () =>
    {
        using (MuxConsole.BeginServeOrigin("daemon", "daemon:job"))
            await SingleAgentOrchestrator.ChatAgentAsync(client, CancellationToken.None, maxIterations: 3, systemPromptOverride: "test",
                persistSession: false, incomingGoal: "the job's goal", daemonRun: true,
                agentDef: ownAgent ? new Common.AgentDefinition("Worker", "test", "unused", false, tools => tools) : null);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // a trigger without an agent of its own runs the default agent
    public async Task AMessageSentWhileAJobRuns_ReachesTheUsersAgent(bool ownAgent)
    {
        GatedClient mine = new(), job = new();
        var user = User(mine);
        await mine.Started.Task.WaitAsync(Limit);
        SingleAgentOrchestrator.RouteTurnLine("before the job");
        SingleAgentOrchestrator.RouteTurnLine("/status");

        var run = Job(job, ownAgent);
        await job.Started.Task.WaitAsync(Limit);
        SingleAgentOrchestrator.RouteTurnLine("use tabs");
        job.Release.SetResult();
        await run.WaitAsync(Limit);

        Assert.True(SingleAgentOrchestrator.TurnRunning);          // the page still steers instead of queueing a prompt
        Assert.Equal("Lead", SingleAgentOrchestrator.LeadName);
        Assert.Equal("/status", SingleAgentOrchestrator.NextInputOrQueued(() => null));
        mine.Release.SetResult();
        await user.WaitAsync(Limit);

        Assert.DoesNotContain(job.UserMessages, m => m.Contains("tabs") || m.Contains("before"));
        Assert.Contains("before the job\n\nuse tabs", mine.UserMessages);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_EndsTheUsersTurn_NotTheJob(bool ownAgent)
    {
        GatedClient mine = new(), job = new();
        var user = User(mine);
        await mine.Started.Task.WaitAsync(Limit);
        var run = Job(job, ownAgent);
        await job.Started.Task.WaitAsync(Limit);

        StdinCancelMonitor.Instance!.FireCancel();

        await user.WaitAsync(Limit);                               // never ends when Stop hit the job
        Assert.True(mine.Cancelled);
        job.Release.SetResult();
        await run.WaitAsync(Limit);
        Assert.False(job.Cancelled);
    }

    // The swarm modes register their goal with the same two calls.
    [Fact]
    public void AJobOfAnyMode_NeverTakesOrClearsTheStopSlot()
    {
        using CancellationTokenSource user = new(), job = new();
        var monitor = StdinCancelMonitor.Instance!;
        monitor.SetActiveTurnCts(user);
        using (MuxConsole.BeginServeOrigin("daemon", "daemon:job"))
        {
            monitor.SetActiveTurnCts(job);
            monitor.ClearActiveTurnCts();
        }
        monitor.FireCancel();
        monitor.ClearActiveTurnCts();
        Assert.True(user.IsCancellationRequested);
        Assert.False(job.IsCancellationRequested);
    }

    [Fact]
    public async Task AfterCompact_AJobInBetween_DoesNotCostTheUserTheSummary()
    {
        // The compaction model is looked up in the file at this fixed path.
        var path = MultiAgentOrchestrator.SwarmConfPath;
        var before = File.Exists(path) ? File.ReadAllBytes(path) : null;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{ "compactionAgent": { "model": "compactor" } }""");
        GatedClient mine = new(), job = new();
        mine.Release.SetResult();
        job.Release.SetResult();
        // The job runs at the prompt between /compact and the next message.
        MuxConsole.InputOverride = new Script(() => "hello", () => "/compact", () => { Job(job, ownAgent: true).Wait(Limit); return "what now?"; }, () => "/qc");

        try
        {
            await Task.Run(() => SingleAgentOrchestrator.ChatAgentAsync(mine, CancellationToken.None, maxIterations: 3, systemPromptOverride: "test",
                chatClientFactory: _ => new GatedClient(), persistSession: false)).WaitAsync(Limit);
        }
        finally { if (before is null) File.Delete(path); else File.WriteAllBytes(path, before); }

        Assert.NotEmpty(job.UserMessages);
        Assert.Contains("what now?", mine.UserMessages);
        Assert.Contains(mine.UserMessages, m => m.Contains("SUMMARY"));
    }

    private sealed class Script(params Func<string>[] lines) : TextReader
    {
        private int _next;
        public override string? ReadLine() => _next < lines.Length ? lines[_next++]() : null;
    }

    /// <summary>Waits in its answers until released; remembers what the last call was sent and whether one was cancelled.</summary>
    private sealed class GatedClient : IChatClient
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile List<string> UserMessages = [];
        public volatile bool Cancelled;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "[CONTEXT SUMMARY]\nwe spoke\n[END SUMMARY]")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            UserMessages = messages.Where(m => m.Role == ChatRole.User).Select(m => m.Text).ToList();
            Started.TrySetResult();
            try { await Release.Task.WaitAsync(ct); }
            catch (OperationCanceledException) { Cancelled = true; throw; }
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
