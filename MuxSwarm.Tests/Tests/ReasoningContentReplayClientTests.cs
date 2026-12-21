using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine;
using OpenAI;
using OpenAI.Chat;
using Xunit;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Covers ReasoningContentReplayClient: unit behavior (zero-alloc pass-through, concatenation,
/// Claude proactive skip, strict-gateway 400/422 retry + latch, unrelated-400 isolation) and
/// real end-to-end OpenAIChatClient wire serialization through HttpClientPipelineTransport.
/// </summary>
public class ReasoningContentReplayClientTests : IDisposable
{
    public ReasoningContentReplayClientTests() => ReasoningContentReplayClient.ResetDisabledForTests();
    public void Dispose() => ReasoningContentReplayClient.ResetDisabledForTests();

    private sealed class FakeStatusException : Exception
    {
        public int Status { get; }
        public FakeStatusException(int status, string message) : base(message) => Status = status;
    }

    private sealed class CapturingInner : IChatClient
    {
        public List<IEnumerable<ChatMessage>> Calls { get; } = [];
        public Func<int, IEnumerable<ChatMessage>, Exception?>? ThrowOnCall { get; set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            int idx = Calls.Count;
            Calls.Add(messages);
            if (ThrowOnCall?.Invoke(idx, messages) is { } ex)
                return Task.FromException<ChatResponse>(ex);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            int idx = Calls.Count;
            Calls.Add(messages);
            if (ThrowOnCall?.Invoke(idx, messages) is { } ex)
                throw ex;
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class RecordingHttpHandler(Func<int, string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        private int _turn;
        public ConcurrentQueue<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            Bodies.Enqueue(body);
            int idx = Interlocked.Increment(ref _turn) - 1;
            return responder(idx, body);
        }
    }

    [Fact]
    public async Task CleanHistory_PassesSameReference_NoAllocation()
    {
        var history = new[]
        {
            new ChatMessage(ChatRole.User, "hi"),
            new ChatMessage(ChatRole.Assistant, "hello"),
        };

        var inner = new CapturingInner();
        var client = new ReasoningContentReplayClient(inner, "qwen4-35b-a3b-local");
        await client.GetResponseAsync(history);

        Assert.Same(history, inner.Calls[0]);
    }

    [Fact]
    public async Task AssistantWithReasoning_AttachesNativeMessageWithoutMutatingCaller()
    {
        var originalAssistant = new ChatMessage(ChatRole.Assistant, new List<AIContent>
        {
            new TextReasoningContent("step 1; "),
            new TextReasoningContent("step 2"),
            new FunctionCallContent("call_1", "lookup", new Dictionary<string, object?> { ["id"] = 7 }),
        });
        var history = new[]
        {
            new ChatMessage(ChatRole.User, "find 7"),
            originalAssistant,
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_1", "42")]),
        };

        var inner = new CapturingInner();
        var client = new ReasoningContentReplayClient(inner, "qwen4-35b-a3b-local");
        await client.GetResponseAsync(history);

        Assert.Null(originalAssistant.RawRepresentation);

        var sent = inner.Calls[0].ToList();
        Assert.Equal(3, sent.Count);
        var native = Assert.IsType<AssistantChatMessage>(sent[1].RawRepresentation);
        Assert.Single(native.ToolCalls);
        Assert.Equal("call_1", native.ToolCalls[0].Id);
        Assert.Equal("lookup", native.ToolCalls[0].FunctionName);
#pragma warning disable SCME0001
        Assert.True(native.Patch.TryGetValue("$.reasoning_content"u8, out string? rc));
#pragma warning restore SCME0001
        Assert.Equal("step 1; step 2", rc);
    }

    [Fact]
    public async Task ClaudeModel_ProactivelySkipped()
    {
        var history = new[]
        {
            new ChatMessage(ChatRole.User, "hi"),
            new ChatMessage(ChatRole.Assistant, new List<AIContent>
            {
                new TextReasoningContent("thought"),
                new TextContent("answer"),
            }),
            new ChatMessage(ChatRole.User, "next"),
        };

        var inner = new CapturingInner();
        var client = new ReasoningContentReplayClient(inner, "claude-opus-4-8");
        await client.GetResponseAsync(history);

        Assert.Same(history, inner.Calls[0]);
    }

    [Fact]
    public async Task StrictGateway400_RetriesWithoutReasoningContentAndLatches()
    {
        var history = new[]
        {
            new ChatMessage(ChatRole.User, "hi"),
            new ChatMessage(ChatRole.Assistant, new List<AIContent>
            {
                new TextReasoningContent("thought"),
                new TextContent("answer"),
            }),
            new ChatMessage(ChatRole.User, "follow up"),
        };

        var inner = new CapturingInner
        {
            ThrowOnCall = (idx, _) => idx == 0
                ? new FakeStatusException(400, "Unrecognized key: \"reasoning_content\"")
                : null,
        };
        var client = new ReasoningContentReplayClient(inner, "strict-model-a", "https://api.example.com/v1");

        var chunks = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync(history))
            chunks.Add(u);

        Assert.Single(chunks);
        Assert.Equal(2, inner.Calls.Count);
        Assert.IsType<AssistantChatMessage>(inner.Calls[0].ElementAt(1).RawRepresentation);
        Assert.Null(inner.Calls[1].ElementAt(1).RawRepresentation);
        Assert.True(ReasoningContentReplayClient.IsDisabled("strict-model-a", "https://api.example.com/v1"));

        await client.GetResponseAsync(history);
        Assert.Equal(3, inner.Calls.Count);
        Assert.Same(history, inner.Calls[2]);
    }

    [Fact]
    public async Task Unrelated400_ContextOverflow_DoesNotTriggerFallbackOrLatch()
    {
        var history = new[]
        {
            new ChatMessage(ChatRole.User, "hi"),
            new ChatMessage(ChatRole.Assistant, new List<AIContent>
            {
                new TextReasoningContent("thought"),
                new TextContent("answer"),
            }),
        };

        var inner = new CapturingInner
        {
            ThrowOnCall = (_, _) => new FakeStatusException(400, "Prompt exceeds the context window of 524288 tokens"),
        };
        var client = new ReasoningContentReplayClient(inner, "qwen4-35b-a3b-local", "http://127.0.0.1:8091/v1");

        await Assert.ThrowsAsync<FakeStatusException>(() => client.GetResponseAsync(history));
        Assert.Single(inner.Calls);
        Assert.False(ReasoningContentReplayClient.IsDisabled("qwen4-35b-a3b-local", "http://127.0.0.1:8091/v1"));
    }

    [Fact]
    public async Task EndToEnd_OpenAIChatClient_StreamingToolLoop_SendsReasoningContentOnWire()
    {
        using var handler = new RecordingHttpHandler((reqIdx, _) =>
        {
            string sse = reqIdx == 0
                ? string.Concat(
                    "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"qwen-test\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"reasoning_content\":\"part A \"},\"finish_reason\":null}]}\n\n",
                    "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"qwen-test\",\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"part B\"},\"finish_reason\":null}]}\n\n",
                    "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"qwen-test\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_wire_1\",\"type\":\"function\",\"function\":{\"name\":\"ping\",\"arguments\":\"{}\"}}]},\"finish_reason\":null}]}\n\n",
                    "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"qwen-test\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n",
                    "data: [DONE]\n\n")
                : string.Concat(
                    "data: {\"id\":\"c2\",\"object\":\"chat.completion.chunk\",\"created\":2,\"model\":\"qwen-test\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"all done\"},\"finish_reason\":null}]}\n\n",
                    "data: {\"id\":\"c2\",\"object\":\"chat.completion.chunk\",\"created\":2,\"model\":\"qwen-test\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n",
                    "data: [DONE]\n\n");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
        });
        using var httpClient = new HttpClient(handler);

        const string endpoint = "http://localhost/v1";
        var openAi = new OpenAIClient(
            new ApiKeyCredential("test-key"),
            new OpenAIClientOptions
            {
                Endpoint = new Uri(endpoint),
                Transport = new HttpClientPipelineTransport(httpClient),
            });

        IChatClient client = openAi
            .GetChatClient("qwen-test")
            .AsIChatClient()
            .AsBuilder()
            .UseFunctionInvocation()
            .Use(inner => new EmptyContentSanitizerClient(inner))
            .Use(inner => new ReasoningContentReplayClient(inner, "qwen-test", endpoint))
            .Build();

        var pingTool = AIFunctionFactory.Create(() => "pong", name: "ping", description: "returns pong");
        var options = new ChatOptions { Tools = [pingTool] };

        var text = new StringBuilder();
        await foreach (var update in client.GetStreamingResponseAsync("call ping", options))
            text.Append(update.Text);

        Assert.Equal("all done", text.ToString());
        var bodies = handler.Bodies.ToArray();
        Assert.Equal(2, bodies.Length);

        var secondReq = JsonNode.Parse(bodies[1])!.AsObject();
        var msgs = secondReq["messages"]!.AsArray();
        var assistantMsg = msgs.First(m => m?["role"]?.GetValue<string>() == "assistant")!.AsObject();

        Assert.Equal("part A part B", assistantMsg["reasoning_content"]?.GetValue<string>());
        Assert.Equal("call_wire_1", assistantMsg["tool_calls"]![0]!["id"]?.GetValue<string>());
    }
}
