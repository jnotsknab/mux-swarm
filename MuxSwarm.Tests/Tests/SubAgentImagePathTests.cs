using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// A sub-agent must receive its task text unchanged: image paths in it are attached as pictures when
/// the file exists, but never removed from the text.
/// </summary>
[Collection("ConsoleState")]
public class SubAgentImagePathTests : IDisposable
{
    private readonly AppConfig _config = App.Config;
    private readonly bool _stdio = MuxConsole.StdioMode;
    private readonly TextWriter _output = Console.Out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "muximg-" + Guid.NewGuid().ToString("N"));

    public SubAgentImagePathTests()
    {
        App.Config = new AppConfig();
        MuxConsole.StdioMode = true;
        Console.SetOut(new StringWriter());
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        Console.SetOut(_output);
        MuxConsole.StdioMode = _stdio;
        App.Config = _config;
        Directory.Delete(_dir, recursive: true);
    }

    private sealed class RecordingClient : IChatClient
    {
        public readonly ConcurrentQueue<ChatMessage> Users = new();
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var message in messages.Where(m => m.Role == ChatRole.User)) Users.Enqueue(message);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
        }
        public object? GetService(Type type, object? key = null) => null;
        public void Dispose() { }
    }

    /// <summary>Runs one sub-agent iteration and returns the task message the model was sent.</summary>
    private static async Task<(string Name, ChatMessage Message)> SendAsync(Type orchestrator, string task)
    {
        const string name = "PathAgent";
        var client = new RecordingClient();
        AIAgent agent = client.AsAIAgent(new ChatClientAgentOptions { Name = name });
        var specialist = (agent, await agent.CreateSessionAsync(), new Common.AgentDefinition(name, "test", "unused", false, t => t));

        if (orchestrator == typeof(MultiAgentOrchestrator))
        {
            await MultiAgentOrchestrator.RunSubAgentAsync(specialist, task, 1, CancellationToken.None);
        }
        else
        {
            var run = orchestrator.GetMethod("RunSubAgentAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
            var args = run.GetParameters().Select(p => p.Name switch
            {
                "specialist" => (object?)specialist,
                "subTask" => task,
                "maxIterations" => 1,
                "cancellationToken" => CancellationToken.None,
                "label" => name,
                _ => p.DefaultValue
            }).ToArray();
            await (Task)run.Invoke(null, args)!;
        }

        return (name, Assert.Single(client.Users));
    }

    public static TheoryData<Type, string> Tasks()
    {
        var data = new TheoryData<Type, string>();
        foreach (var orchestrator in new[] { typeof(MultiAgentOrchestrator), typeof(ParallelSwarmOrchestrator) })
        foreach (var task in new[]
        {
            @"Describe C:\shots\missing.png and report back.",
            "Describe C:/shots/missing.png and report back.",
            "Open /srv/shots/missing.jpg and list what is wrong.",
            "Render the chart and save it to /srv/out/chart.png",
            "Download https://example.com/media/logo.webp into the assets folder.",
            "Compare /srv/a/before.png\nwith /srv/a/after.png and summarize.",
            "Look at [image: /srv/shots/missing.gif] first.",
            "No picture here, only words."
        })
            data.Add(orchestrator, task);
        return data;
    }

    [Theory]
    [MemberData(nameof(Tasks))]
    public async Task TaskText_ReachesSubAgentUnchanged(Type orchestrator, string task)
    {
        var (name, message) = await SendAsync(orchestrator, task);

        Assert.Equal(PreambleBuilder.WrapTask(name, task), message.Text);
        Assert.Empty(message.Contents.OfType<DataContent>());
    }

    [Theory]
    [InlineData(typeof(MultiAgentOrchestrator))]
    [InlineData(typeof(ParallelSwarmOrchestrator))]
    public async Task ExistingPicture_IsAttached_AndItsPathStaysInTheText(Type orchestrator)
    {
        string picture = Path.Combine(_dir, "shot.png");
        byte[] bytes = [137, 80, 78, 71, 13, 10, 26, 10];
        await File.WriteAllBytesAsync(picture, bytes);
        string task = $"Describe [image: {picture}] and report back.";

        var (name, message) = await SendAsync(orchestrator, task);

        Assert.Equal(PreambleBuilder.WrapTask(name, task), message.Text);
        var data = Assert.Single(message.Contents.OfType<DataContent>());
        Assert.Equal("image/png", data.MediaType);
        Assert.Equal(bytes, data.Data.ToArray());
    }
}
