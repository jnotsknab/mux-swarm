using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using System.Threading;
using System.Threading.Tasks;
using MuxSwarm.Engine;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>A daemon job runs beside the user's session and must not change what that session reports.</summary>
[Collection("ConsoleState")]
public class DaemonSessionStateTests
{
    [Fact]
    public async Task ADaemonRun_LeavesEffortSessionAndContextMeterAlone()
    {
        var prev = (App.Config, App.McpTools, SingleAgentOrchestrator.AgentDef, MuxConsole.StdioMode, Console.Out, MuxConsole.InputOverride);
        int threshold = SingleAgentOrchestrator.AutoCompactThreshold;
        try
        {
            App.Config = new AppConfig();
            App.McpTools = new List<ModelContextProtocol.Client.McpClientTool>();
            SingleAgentOrchestrator.AgentDef = new Common.AgentDefinition("Lead", "test", "unused", false, tools => tools);
            MuxConsole.StdioMode = true;
            var output = new StringWriter();
            Console.SetOut(output);
            MuxConsole.InputOverride = new StringReader("/qc\n");
            MuxConsole.SetTuiEffort("high");
            MuxConsole.SetTuiSessionId("the-users-session");
            SingleAgentOrchestrator.SetAutoCompactThreshold(1_000_000);

            using (MuxConsole.BeginServeOrigin("daemon", "daemon:job"))
                await SingleAgentOrchestrator.ChatAgentAsync(new NullChatClient(), CancellationToken.None,
                    maxIterations: 1, systemPromptOverride: "test", persistSession: false, incomingGoal: "go", daemonRun: true)
                    .WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Contains("ok", output.ToString());   // the run really ran
            Assert.Equal("high", MuxConsole.CurrentEffort);
            Assert.Equal("the-users-session", MuxConsole.CurrentSessionId);
            Assert.Equal(1_000_000, SingleAgentOrchestrator.AutoCompactThreshold);
        }
        finally
        {
            (App.Config, App.McpTools, SingleAgentOrchestrator.AgentDef, MuxConsole.StdioMode, _, MuxConsole.InputOverride) = prev;
            Console.SetOut(prev.Item5);
            MuxConsole.SetTuiEffort(null);
            MuxConsole.SetTuiSessionId(null);
            SingleAgentOrchestrator.SetAutoCompactThreshold(threshold);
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
}
