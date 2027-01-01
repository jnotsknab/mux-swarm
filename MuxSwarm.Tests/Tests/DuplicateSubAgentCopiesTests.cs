using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Several concurrent copies of the SAME sub-agent (concurrent delegate_to_agent calls, background
/// jobs, team members) must stay apart: each copy gets its own display label on every emitted frame
/// (the first keeps the bare name, then " 2", " 3", ...), its own background lane, and its own chat
/// history instead of sharing (and clearing) one specialist session.
/// </summary>
[Collection("ConsoleState")]
public class DuplicateSubAgentCopiesTests : IDisposable
{
    private readonly Dictionary<string, (AIAgent Agent, AgentSession Session, Common.AgentDefinition Def)> _specialists = MultiAgentOrchestrator.Specialists;
    private readonly AppConfig _config = App.Config;
    private readonly bool _stdio = MuxConsole.StdioMode;
    private readonly TextWriter _output = Console.Out;
    private readonly StringWriter _sink = new();
    private readonly string _name = "DupAgent" + Guid.NewGuid().ToString("N")[..6];

    public DuplicateSubAgentCopiesTests()
    {
        App.Config = new AppConfig();
        MultiAgentOrchestrator.Specialists = new();
        MuxConsole.StdioMode = true;
        Console.SetOut(_sink);
    }

    public void Dispose()
    {
        Console.SetOut(_output);
        MuxConsole.StdioMode = _stdio;
        MultiAgentOrchestrator.Specialists = _specialists;
        App.Config = _config;
    }

    /// <summary>Records every request per caller (an AsyncLocal tag set by the test) and replies with
    /// "&lt;who&gt;-reply-&lt;n&gt;"; an optional gate can hold a given call open.</summary>
    private sealed class RecordingClient : IChatClient
    {
        public static readonly AsyncLocal<string?> Who = new();
        public readonly ConcurrentQueue<(string Who, string Request)> Seen = new();
        public Func<string, int, CancellationToken, Task>? Gate;
        private readonly ConcurrentDictionary<string, int> _calls = new();
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            string who = Who.Value ?? "?";
            int n = _calls.AddOrUpdate(who, 1, (_, v) => v + 1);
            Seen.Enqueue((who, string.Join("\n", messages.Select(m => m.Text))));
            if (Gate is not null) await Gate(who, n, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, $"{who}-reply-{n}");
        }
        public object? GetService(Type type, object? key = null) => null;
        public void Dispose() { }
    }

    private async Task<(AIAgent Agent, AgentSession Session, Common.AgentDefinition Def)> Register(IChatClient client)
    {
        var agent = client.AsAIAgent(new ChatClientAgentOptions { Name = _name });
        var tuple = (agent, await agent.CreateSessionAsync(), new Common.AgentDefinition(_name, "test", "unused", false, t => t));
        MultiAgentOrchestrator.Specialists[_name] = tuple;
        return tuple;
    }

    private static Task<T> As<T>(string who, Func<Task<T>> run) => Task.Run(() => { RecordingClient.Who.Value = who; return run(); });

    /// <summary>Copy A finishes its first turn and blocks in its second; copy B starts (clean session)
    /// and its first reply waits until A has finished. With one shared session, B's clean start wipes
    /// A's history and A's later turn lands in B's history.</summary>
    private async Task<RecordingClient> RunOverlappingCopies()
    {
        var client = new RecordingClient();
        var aInSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Gate = async (who, n, ct) =>
        {
            if (who == "A" && n == 2) { aInSecond.TrySetResult(); await releaseA.Task.WaitAsync(ct); }
            if (who == "B" && n == 1) { releaseA.TrySetResult(); await aDone.Task.WaitAsync(ct); }
        };
        var specialist = await Register(client);
        var a = As("A", () => MultiAgentOrchestrator.RunSubAgentAsync(specialist, "task A", 2, CancellationToken.None, cleanSession: true));
        await aInSecond.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var b = As("B", () => MultiAgentOrchestrator.RunSubAgentAsync(MultiAgentOrchestrator.Specialists[_name], "task B", 2, CancellationToken.None, cleanSession: true));
        await a.WaitAsync(TimeSpan.FromSeconds(5));
        aDone.TrySetResult();
        await b.WaitAsync(TimeSpan.FromSeconds(5));
        return client;
    }

    private IEnumerable<JsonElement> Frames(string type)
    {
        foreach (var line in _sink.ToString().Split('\n'))
        {
            var t = line.Trim();
            if (t.Length == 0 || t[0] != '{') continue;
            JsonElement root;
            try { root = JsonDocument.Parse(t).RootElement.Clone(); } catch (JsonException) { continue; }
            if (root.TryGetProperty("type", out var ty) && ty.GetString() == type) yield return root;
        }
    }

    private static string Str(JsonElement e, string key) => e.TryGetProperty(key, out var v) ? v.GetString() ?? "" : "";

    [Fact]
    public async Task ConcurrentCopies_DoNotShareChatHistory()
    {
        var client = await RunOverlappingCopies();
        var bRequests = client.Seen.Where(s => s.Who == "B").Select(s => s.Request).ToList();
        Assert.Equal(2, bRequests.Count);
        Assert.All(bRequests, r => Assert.DoesNotContain("A-reply", r));
        var aRequests = client.Seen.Where(s => s.Who == "A").Select(s => s.Request).ToList();
        Assert.All(aRequests, r => Assert.DoesNotContain("B-reply", r));
        // The single-copy path keeps the shared session (warm-session reuse is unchanged).
        Assert.True(MultiAgentOrchestrator.Specialists[_name].Session.TryGetInMemoryChatHistory(out var shared));
        Assert.Contains(shared!, m => m.Text.Contains("A-reply"));
    }

    [Fact]
    public async Task ConcurrentCopies_EmitDistinctAgentLabels_FirstKeepsBareName()
    {
        await RunOverlappingCopies();
        var turnAgents = Frames("agent_turn_start").Select(f => Str(f, "agent")).Distinct().ToList();
        Assert.Equal(new[] { _name, _name + " 2" }.OrderBy(x => x), turnAgents.OrderBy(x => x));
        var streamAgents = Frames("stream").Select(f => Str(f, "agent")).ToHashSet();
        Assert.Contains(_name, streamAgents);
        Assert.Contains(_name + " 2", streamAgents);
        // Labels are released when each copy ends.
        var next = ParallelSwarmOrchestrator.AcquireInstanceLabel(_name);
        try { Assert.Equal(_name, next); } finally { ParallelSwarmOrchestrator.ReleaseInstanceLabel(next); }
    }

    [Fact]
    public async Task SingleCopy_KeepsBareNameEverywhere()
    {
        var client = new RecordingClient();
        var specialist = await Register(client);
        await As("A", () => MultiAgentOrchestrator.RunSubAgentAsync(specialist, "task A", 1, CancellationToken.None, cleanSession: true));
        Assert.Equal(new[] { _name }, Frames("agent_turn_start").Select(f => Str(f, "agent")).Distinct());
    }

    [Fact]
    public async Task EveryFrameOfABackgroundRun_CarriesItsRun_FromDelegationToEnd_AlsoWhenTheNameIsUsedAgain()
    {
        await Register(new RecordingClient());
        var jobs = new List<DetachedJob>();
        try
        {
            for (int i = 1; i <= 2; i++)
            {
                jobs.Add((await DetachedRunner.LaunchAsync(_name, "task " + i, _ => new RecordingClient(), new(), CancellationToken.None))!);
                // Announced when the launch returns, before the agent has said anything.
                Assert.Equal(i, Frames("delegation").Count());
                await jobs[^1].Task!.WaitAsync(TimeSpan.FromSeconds(10));
            }
            Assert.Equal([(_name, "task 1", jobs[0].Id), (_name, "task 2", jobs[1].Id)], Frames("delegation").Select(f => (Str(f, "to"), Str(f, "task"), Str(f, "run"))));
            Assert.Equal(jobs.Select(j => j.Id), Frames("delegation_end").Select(f => Str(f, "run")));
            foreach (var type in new[] { "agent_turn_start", "stream", "stream_end", "agent_turn_end" })
                Assert.Equal(jobs.Select(j => j.Id), Frames(type).Select(f => Str(f, "run")).Distinct());
        }
        finally { Forget(jobs); }
    }

    [Fact]
    public async Task AStoppedBackgroundRun_SaysThatItIsOver()
    {
        var client = new StreamThenBlockClient();
        await Register(client);
        var job = (await DetachedRunner.LaunchAsync(_name, "one", _ => client, new(), CancellationToken.None))!;
        try
        {
            for (int i = 0; i < 200 && Volatile.Read(ref client.Started) == 0; i++) await Task.Delay(20);
            Assert.Empty(Frames("delegation_end"));
            DetachedRunner.Cancel(job.Id);
            await job.Task!.WaitAsync(TimeSpan.FromSeconds(5));
            var end = Assert.Single(Frames("delegation_end"));
            Assert.Equal(("cancelled", job.Id, _name), (Str(end, "status"), Str(end, "run"), Str(end, "to")));
        }
        finally { Forget([job]); }
    }

    private static void Forget(List<DetachedJob> jobs)
    {
        var list = (List<DetachedJob>)typeof(DetachedRunner).GetField("_jobs", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        lock (list) foreach (var j in jobs) list.Remove(j);
    }

    private sealed class StreamThenBlockClient : IChatClient
    {
        public int Started;
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "working");
            Interlocked.Increment(ref Started);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        public object? GetService(Type type, object? key = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task BackgroundJobsOfSameAgent_GetDistinctLanesAndLabels()
    {
        var client = new StreamThenBlockClient();
        await Register(client);
        var jobs = new List<DetachedJob>();
        try
        {
            jobs.Add((await DetachedRunner.LaunchAsync(_name, "one", _ => client, new(), CancellationToken.None))!);
            jobs.Add((await DetachedRunner.LaunchAsync(_name, "two", _ => client, new(), CancellationToken.None))!);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Volatile.Read(ref client.Started) < 2 && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.Equal(2, Volatile.Read(ref client.Started));
            var tagged = Frames("stream").Where(f => Str(f, "origin") == "subagent").ToList();
            Assert.Equal(new[] { "sub:" + _name, "sub:" + _name + " 2" }, tagged.Select(f => Str(f, "lane")).Distinct().OrderBy(x => x));
            Assert.Equal(new[] { _name, _name + " 2" }, tagged.Select(f => Str(f, "agent")).Distinct().OrderBy(x => x));
        }
        finally
        {
            foreach (var j in jobs) { DetachedRunner.Cancel(j.Id); if (j.Task is { } t) await t.WaitAsync(TimeSpan.FromSeconds(5)); }
            var list = (List<DetachedJob>)typeof(DetachedRunner).GetField("_jobs", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            lock (list) foreach (var j in jobs) list.Remove(j);
        }
    }
}
