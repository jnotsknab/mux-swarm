using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using MuxSwarm.Engine;
using MuxSwarm.State;

namespace MuxSwarm.Tests.Tests;

/// <summary>A line starting with ! runs a program only when it was typed in the terminal, never when it came through serve.</summary>
[Collection("ConsoleState")]
public sealed class WebShellEscapeTests : IDisposable
{
    private readonly bool _stdio = MuxConsole.StdioMode;
    private readonly TextReader _input = MuxConsole.InputOverride, _in = Console.In;
    private readonly TextWriter _out = Console.Out;
    private readonly StringWriter _said = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("mux-bang-").FullName;

    public WebShellEscapeTests()
    {
        MuxConsole.StdioMode = true;
        ServeMode.UseWebInputForTests(true);
        Console.SetOut(TextWriter.Synchronized(_said));
    }

    public void Dispose()
    {
        ServeMode.UseWebInputForTests(false);
        Console.SetOut(_out);
        Console.SetIn(_in);
        MuxConsole.InputOverride = _input;
        MuxConsole.StdioMode = _stdio;
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static string? Read() => Task.Run(() => MuxConsole.ReadInput()).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    private int Refusals => _said.ToString().Split("only run in the terminal").Length - 1;

    [Theory]
    [InlineData("!whoami")]
    [InlineData("   !whoami")]
    [InlineData("\t! whoami")]
    [InlineData("!!")]
    public void AWebLine_IsRefusedOnce_ThePromptIsFreeAgain_AndTheNextLineIsRead(string line)
    {
        ServeMode.WebLineForTests(line);
        ServeMode.WebLineForTests("hello");

        Assert.Equal("hello", Read());
        Assert.Equal(1, Refusals);
        Assert.Contains("\"type\":\"error\"", _said.ToString());
        Assert.Contains("\"type\":\"prompt\"", _said.ToString());
    }

    [Theory]
    [InlineData("!")]
    [InlineData("wow!")]
    [InlineData("say !whoami")]
    public void OtherLines_PassUnchanged(string line)
    {
        ServeMode.WebLineForTests(line);

        Assert.Equal(line, Read());
        Assert.Equal(0, Refusals);
    }

    [Fact]
    public void ALineAnExtensionOrTheVoicePutIn_IsRefusedToo()
    {
        ServeMode.InjectInput(" !whoami");
        ServeMode.InjectInput("hello");

        Assert.Equal("hello", Read());
        Assert.Equal(1, Refusals);
    }

    [Fact]
    public void AStepOfAWorkflow_IsRefused_AndThePageGetsTheInputBackAfterTheLastStep()
    {
        WorkflowHelper.RunWorkflow(new Workflow { Name = "w", Steps = ["one", "!whoami", "two"] });
        ServeMode.WebLineForTests("from the page");
        ServeMode.WebLineForTests("!whoami");
        ServeMode.WebLineForTests("last");

        Assert.Equal(["one", "two", "from the page", "last"], new[] { Read(), Read(), Read(), Read() });
        Assert.Equal(2, Refusals);
    }

    [Fact]
    public void AnAnswerThatStartsWithIt_IsJustAnAnswer()
    {
        ServeMode.WebLineForTests("!important");

        Assert.Equal("User response: !important", MuxConsole.AskText("Which word?", null));
        Assert.Equal(0, Refusals);
    }

    [Fact]
    public void TheTerminalKeepsIt_AlsoWhileTheSameProcessServes()
    {
        Console.SetIn(new StringReader("!whoami\n"));
        MuxConsole.InputOverride = Console.In;

        Assert.Equal("!whoami", Read());
        Assert.True(MuxConsole.InputIsLocal);
        Assert.Equal(0, Refusals);
    }

    [Fact]
    public async Task WhileATurnRuns_ASteerOrAQueuedLine_IsRefused_AndNeverReachesTheTurn()
    {
        var running = typeof(SingleAgentOrchestrator).GetProperty("TurnRunning", BindingFlags.NonPublic | BindingFlags.Static)!;
        SingleAgentOrchestrator.DrainSteer();
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = b.Build();
        app.UseWebSockets();
        app.Map("/ws", ServeMode.HandleWebSocket);
        await app.StartAsync();
        try
        {
            running.SetValue(null, true);
            var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri(url.Replace("http:", "ws:") + "/ws?replay=0"), default);
            foreach (var line in new[] { "__STEER__   !whoami", "__STEER__ go left", "  !whoami", "next" })
                await ws.SendAsync(Encoding.UTF8.GetBytes(line), WebSocketMessageType.Text, true, default);

            Assert.Equal("next", Read());   // the queued line was read at the next idle prompt
            Assert.Equal("go left", SingleAgentOrchestrator.DrainSteer());
            Assert.Equal(2, Refusals);
        }
        finally
        {
            running.SetValue(null, false);
            SingleAgentOrchestrator.DrainSteer();
            await app.StopAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InASession_NothingRuns_AndTheModelNeverSeesIt_OnTheFirstAndOnLaterTurns(bool saved)
    {
        string first = Path.Combine(_dir, "first.txt"), later = Path.Combine(_dir, "later.txt");
        var client = await Session(saved, [$"!echo x > \"{first}\"", "hello", $" !echo x > \"{later}\"", "again", "/qc"], web: true);

        Assert.False(File.Exists(first));
        Assert.False(File.Exists(later));
        Assert.Equal(["hello", "again"], client.Asked);
        Assert.Equal(2, Refusals);
    }

    [Fact]
    public async Task InATerminalSession_ItStillRuns_OnTheFirstAndOnLaterTurns()
    {
        string first = Path.Combine(_dir, "first.txt"), later = Path.Combine(_dir, "later.txt");
        var client = await Session(false, [$"!echo x > \"{first}\"", $"!echo x > \"{later}\"", "/qc"], web: false);

        Assert.True(File.Exists(first));
        Assert.True(File.Exists(later));
        Assert.Equal(2, client.Asked.Count(t => t.StartsWith("[ran: echo x", StringComparison.Ordinal)));
        Assert.Equal(0, Refusals);
    }

    /// <summary>Every mode takes its lines from ReadInput, and typed text reaches a shell in two guarded places only.</summary>
    [Fact]
    public void EveryMode_ReadsThroughTheOneGuardedPlace()
    {
        var root = Web.FakeServe.RepoRoot();
        string Source(params string[] path) => File.ReadAllText(Path.Combine([root, .. path]));
        foreach (var file in new[] { "MultiAgentOrchestrator.cs", "ParallelSwarmOrchestrator.cs", "SingleAgentOrchestrator.cs" })
        {
            Assert.Contains("MuxConsole.ReadInput(", Source("Engine", file));
            Assert.DoesNotContain("InputOverride.ReadLine", Source("Engine", file));
        }
        Assert.Contains("MuxConsole.ReadInput()", Source("App.cs"));
        var single = Source("Engine", "SingleAgentOrchestrator.cs").Replace("\r\n", "\n");
        var runs = System.Text.RegularExpressions.Regex.Matches(single, @"ShellCapture\.RunAsync\(\s*shellCmd");
        Assert.Equal(2, runs.Count);
        Assert.All(runs, m => Assert.Contains("!MuxConsole.InputIsLocal", single[(m.Index - 400)..m.Index]));
    }

    private static async Task<Recorder> Session(bool saved, string[] lines, bool web)
    {
        var client = new Recorder();
        var (tools, def, sessions) = (App.McpTools, SingleAgentOrchestrator.AgentDef, Directory.Exists(PlatformContext.SessionsDirectory) ? Directory.GetDirectories(PlatformContext.SessionsDirectory) : []);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            App.McpTools = new List<ModelContextProtocol.Client.McpClientTool>();
            SingleAgentOrchestrator.AgentDef = new Common.AgentDefinition("Lead", "test", "unused", false, t => t);
            if (web) foreach (var l in lines) ServeMode.WebLineForTests(l);
            else
            {
                ServeMode.UseWebInputForTests(false);
                MuxConsole.InputOverride = new StringReader(string.Join("\n", lines));
            }
            await Task.Run(() => SingleAgentOrchestrator.ChatAgentAsync(client, cts.Token, maxIterations: 1,
                mcpTools: App.McpTools, systemPromptOverride: "test", persistSession: saved)).WaitAsync(TimeSpan.FromSeconds(60));
            return client;
        }
        finally
        {
            (App.McpTools, SingleAgentOrchestrator.AgentDef) = (tools, def);
            if (Directory.Exists(PlatformContext.SessionsDirectory))
                foreach (var d in Directory.GetDirectories(PlatformContext.SessionsDirectory).Except(sessions))
                    try { Directory.Delete(d, true); } catch (IOException) { }
        }
    }

    /// <summary>A model that says ok and notes the last user message of every request.</summary>
    private sealed class Recorder : IChatClient
    {
        public readonly ConcurrentQueue<string> Asked = new();
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Asked.Enqueue(m.Last(x => x.Role == ChatRole.User).Text);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }
        public object? GetService(Type t, object? k = null) => null;
        public void Dispose() { }
    }
}
