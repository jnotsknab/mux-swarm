using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// A background (detached) job must run on its own session: it must neither append its transcript to
/// the shared specialist session nor clear it, since warm blocking delegations keep reusing that session.
/// </summary>
[Collection("ConsoleState")]
public class DetachedJobSessionIsolationTests : IDisposable
{
    private readonly Dictionary<string, (AIAgent Agent, AgentSession Session, Common.AgentDefinition Def)> _specialists = MultiAgentOrchestrator.Specialists;
    private readonly AppConfig _config = App.Config;
    private readonly bool _stdio = MuxConsole.StdioMode;
    private readonly TextWriter _output = Console.Out;
    private readonly string _name = "IsoAgent" + Guid.NewGuid().ToString("N")[..6];

    public DetachedJobSessionIsolationTests()
    {
        App.Config = new AppConfig();
        MultiAgentOrchestrator.Specialists = new();
        MuxConsole.StdioMode = true;
        Console.SetOut(new StringWriter());
        DetachedRunner.ResetForTests();
    }

    public void Dispose()
    {
        DetachedRunner.ResetForTests();
        Console.SetOut(_output);
        MuxConsole.StdioMode = _stdio;
        MultiAgentOrchestrator.Specialists = _specialists;
        App.Config = _config;
    }

    /// <summary>Records every request per caller (an AsyncLocal tag set by the test) and replies "&lt;who&gt;-reply-&lt;n&gt;".</summary>
    private sealed class RecordingClient : IChatClient
    {
        public static readonly AsyncLocal<string?> Who = new();
        public readonly ConcurrentQueue<(string Who, string Request)> Seen = new();
        private readonly ConcurrentDictionary<string, int> _calls = new();
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            string who = Who.Value ?? "?";
            int n = _calls.AddOrUpdate(who, 1, (_, v) => v + 1);
            Seen.Enqueue((who, string.Join("\n", messages.Select(m => m.Text))));
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, $"{who}-reply-{n}");
        }
        public object? GetService(Type type, object? key = null) => null;
        public void Dispose() { }
    }

    private static Task<T> As<T>(string who, Func<Task<T>> run) => Task.Run(() => { RecordingClient.Who.Value = who; return run(); });

    [Fact]
    public async Task BackgroundJobs_UseOwnSession_NeitherGrowNorClearSharedSession()
    {
        var client = new RecordingClient();
        var agent = client.AsAIAgent(new ChatClientAgentOptions { Name = _name });
        var specialist = (agent, await agent.CreateSessionAsync(), new Common.AgentDefinition(_name, "test", "unused", false, t => t));
        MultiAgentOrchestrator.Specialists[_name] = specialist;

        // A warm (non-clean) blocking delegation seeds the shared specialist session.
        await As("W", () => MultiAgentOrchestrator.RunSubAgentAsync(specialist, "warm task", 1, CancellationToken.None));
        Assert.True(specialist.Item2.TryGetInMemoryChatHistory(out var before));
        var warmCount = before!.Count;
        Assert.Contains(before, m => m.Text.Contains("W-reply"));

        foreach (var who in new[] { "J1", "J2" })
        {
            var job = (await As(who, () => DetachedRunner.LaunchAsync(_name, "job " + who, _ => client, new(), CancellationToken.None)))!;
            await job.Task!.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // Each job starts from an empty history: no warm turns, no earlier job's transcript.
        var j2 = client.Seen.Where(s => s.Who == "J2").Select(s => s.Request).ToList();
        Assert.NotEmpty(j2);
        Assert.All(j2, r => { Assert.DoesNotContain("W-reply", r); Assert.DoesNotContain("J1-reply", r); });
        // The shared session is neither cleared nor grown by background jobs.
        Assert.True(MultiAgentOrchestrator.Specialists[_name].Session.TryGetInMemoryChatHistory(out var after));
        Assert.Equal(warmCount, after!.Count);
        Assert.DoesNotContain(after, m => m.Text.Contains("J1-reply") || m.Text.Contains("J2-reply"));
    }
}
