using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Session folders are named by the start second. Several Mux processes sharing one Sessions directory
/// (serve threads, ACP sessions, parallel CLI runs) can start in the same second; each must still get
/// its own folder. Also covers <c>--bind</c>, the process-only serve listen address.
/// </summary>
[Collection("ConsoleState")]
public class SessionIdUniqueTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mux-sid-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Second = new(2030, 1, 2, 3, 4, 5);

    public SessionIdUniqueTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void TwoSameSecondSessions_GetDistinctClaimedFolders()
    {
        string a = Common.NewSessionId(_root, claim: true, now: Second);
        string b = Common.NewSessionId(_root, claim: true, now: Second);

        Assert.Equal("2030-01-02_03-04-05", a);
        Assert.Equal("2030-01-02_03-04-05-2", b);
        Assert.True(File.Exists(Path.Combine(_root, a, Common.SessionClaimFile)));
        Assert.True(File.Exists(Path.Combine(_root, b, Common.SessionClaimFile)));
    }

    [Fact]
    public void ConcurrentSameSecondClaims_NeverShareAFolder()
    {
        // Claims race like separate processes: the exclusive marker decides the winner of each name.
        var ids = new string[16];
        Parallel.For(0, ids.Length, i => ids[i] = Common.NewSessionId(_root, claim: true, now: Second));

        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.Equal(ids.Length, Directory.GetDirectories(_root).Length);
    }

    [Fact]
    public void UnclaimedId_SkipsTakenNames_AndCreatesNothing()
    {
        Directory.CreateDirectory(Path.Combine(_root, "2030-01-02_03-04-05"));
        string id = Common.NewSessionId(_root, claim: false, now: Second);

        Assert.Equal("2030-01-02_03-04-05-2", id);
        Assert.False(Directory.Exists(Path.Combine(_root, id)));   // stateless sessions never touch the Sessions dir
    }

    [Fact]
    public void Avoid_SkipsTheCurrentId_EvenWhenItsFolderIsGone()
    {
        string id = Common.NewSessionId(_root, claim: false, now: Second, avoid: "2030-01-02_03-04-05");
        Assert.Equal("2030-01-02_03-04-05-2", id);
    }

    [Fact]
    public async Task FirstSave_RemovesTheClaimMarker_AndReleaseKeepsSavedSessions()
    {
        string id = Common.NewSessionId(_root, claim: true, now: Second);
        string dir = Path.Combine(_root, id);
        AIAgent agent = new NullChatClient().AsAIAgent(new ChatClientAgentOptions { Name = "T" });
        var session = await agent.CreateSessionAsync();

        await Common.PersistChatSessionAsync(agent, session, id, dir, quiet: true);
        Assert.False(File.Exists(Path.Combine(dir, Common.SessionClaimFile)));

        Common.ReleaseUnusedSessionDir(dir);
        Assert.True(File.Exists(Path.Combine(dir, "agent_session.json")));   // a real session is never removed
    }

    [Fact]
    public void Release_RemovesAClaimedFolderThatWasNeverSaved()
    {
        string dir = Path.Combine(_root, Common.NewSessionId(_root, claim: true, now: Second));
        Common.ReleaseUnusedSessionDir(dir);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public async Task ClaimedFolder_IsReleased_WhenTheSessionQuitsBeforeItsFirstPrompt()
    {
        // ACP session/new claims a folder and hands it over as resumedSessionDir; the client then switches
        // sessions (the loop reads /qc) before any prompt. The empty claimed folder must not be left behind.
        string dir = Path.Combine(_root, Common.NewSessionId(_root, claim: true, now: Second));
        var prev = (App.Config, App.McpTools, SingleAgentOrchestrator.AgentDef, MuxConsole.StdioMode, Console.Out, MuxConsole.InputOverride);
        try
        {
            App.Config = new AppConfig();
            App.McpTools = new List<ModelContextProtocol.Client.McpClientTool>();
            SingleAgentOrchestrator.AgentDef = new Common.AgentDefinition("Lead", "test", "unused", false, tools => tools);
            MuxConsole.StdioMode = true;
            Console.SetOut(new StringWriter());
            MuxConsole.InputOverride = new StringReader("/qc\n");
            await SingleAgentOrchestrator.ChatAgentAsync(new NullChatClient(), System.Threading.CancellationToken.None,
                maxIterations: 1, systemPromptOverride: "test", resumedSessionDir: dir).WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            (App.Config, App.McpTools, SingleAgentOrchestrator.AgentDef, MuxConsole.StdioMode, _, MuxConsole.InputOverride) = prev;
            Console.SetOut(prev.Item5);
        }
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void EverySessionFolderStamp_GoesThroughNewSessionId()
    {
        // A raw DateTime stamp anywhere else would reintroduce same-second collisions.
        var root = RepoRoot();
        var offenders = new[] { "App.cs" }
            .Concat(Directory.GetFiles(Path.Combine(root, "Engine"), "*.cs", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(root, f)))
            .Where(f => File.ReadAllText(Path.Combine(root, f)).Contains("ToString(\"yyyy-MM-dd_HH-mm-ss\")"))
            .ToList();
        Assert.Equal(new[] { Path.Combine("Engine", "Common.cs") }, offenders);
    }

    [Fact]
    public void BindFlag_OverridesTheListenAddress_WithoutTouchingConfig()
    {
        var parse = typeof(App).GetMethod("ParseArgs", BindingFlags.Static | BindingFlags.NonPublic)!;
        var prevConfig = App.Config;
        var prevPort = App.ServePort;
        try
        {
            App.Config = new AppConfig { ServeAddress = "0.0.0.0" };
            App.ServeBindOverride = null;
            Assert.Equal("0.0.0.0", App.ServeBindAddress);

            parse.Invoke(null, new object[] { new[] { "--serve", "7001", "--bind", "127.0.0.1" } });

            Assert.Equal("127.0.0.1", App.ServeBindAddress);
            Assert.Equal("0.0.0.0", App.Config.ServeAddress);   // never persisted into Config.json
            Assert.Equal(7001, App.ServePort);
        }
        finally
        {
            App.ServeBindOverride = null;
            App.ServePort = prevPort;
            App.Config = prevConfig;
        }
    }

    [Fact]
    public void BindFlag_WithoutAValue_LeavesTheConfiguredAddress()
    {
        var parse = typeof(App).GetMethod("ParseArgs", BindingFlags.Static | BindingFlags.NonPublic)!;
        var prevConfig = App.Config;
        var prevStdio = MuxConsole.StdioMode;
        var prevOut = Console.Out;
        try
        {
            Console.SetOut(new StringWriter());
            MuxConsole.StdioMode = true;
            App.Config = new AppConfig { ServeAddress = "127.0.0.1" };
            App.ServeBindOverride = null;
            parse.Invoke(null, new object[] { new[] { "--bind", "--prod" } });
            Assert.Null(App.ServeBindOverride);
            Assert.Equal("127.0.0.1", App.ServeBindAddress);
        }
        finally
        {
            Console.SetOut(prevOut);
            MuxConsole.StdioMode = prevStdio;
            App.ServeBindOverride = null;
            App.Config = prevConfig;
        }
    }

    private sealed class NullChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(System.Collections.Generic.IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, System.Threading.CancellationToken ct = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public async System.Collections.Generic.IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            System.Collections.Generic.IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] System.Threading.CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
