using System.Reflection;
using System.Text.Json;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Acp;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>A client that announces that it can answer questions (the Jobs app): every kind reaches it, and it learns how a turn ended.</summary>
[Collection("ConsoleState")]
public sealed class AcpMuxClientTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly TextWriter _oldOut = Console.Out;
    private readonly StringWriter _text = new();
    private readonly TextWriter _out;
    private readonly SemaphoreSlim _turn = new(0);
    private AcpInputReader? _reader;

    public AcpMuxClientTests() => Console.SetOut(_out = TextWriter.Synchronized(_text));

    public void Dispose()
    {
        _turn.Release(10);
        _reader?.CloseSession();
        Send(new AcpServer("test", (_, _) => Task.CompletedTask), new { id = 9, method = "initialize", @params = new { } });   // the flag is process-wide
        Console.SetOut(_oldOut);
    }

    private static void Send(AcpServer server, object message) =>
        typeof(AcpServer).GetMethod("Dispatch", Private)!.Invoke(server, [JsonSerializer.Serialize(message)]);

    private AcpServer Start(bool answers, Func<AcpInputReader, Task>? session = null)
    {
        var server = new AcpServer("test", (reader, _) => session is null ? Loop(_reader = reader) : session(_reader = reader));
        Send(server, new { id = 1, method = "initialize", @params = new { clientCapabilities = answers ? (object)new { _meta = new { mux = new { askUser = true } } } : new { } } });
        Send(server, new { id = 2, method = "session/new", @params = new { cwd = Path.GetTempPath() } });
        return server;
    }

    private async Task Loop(AcpInputReader reader)
    {
        while (await Task.Run(reader.ReadLine) is { } line && line != "/qc") await _turn.WaitAsync();
    }

    private JsonElement Wait(Func<JsonElement, bool> match)
    {
        for (int i = 0; i < 500; i++)
        {
            string text;
            lock (_out) text = _text.ToString();
            foreach (var line in text.Split('\n').Where(l => l.StartsWith("{\"jsonrpc\"", StringComparison.Ordinal)))
                if (JsonDocument.Parse(line).RootElement is var m && match(m)) return m;
            Thread.Sleep(10);
        }
        throw new Xunit.Sdk.XunitException("the message never came");
    }

    private static bool Is(JsonElement m, string method) => m.TryGetProperty("method", out var v) && v.GetString() == method;
    private static bool Answers(JsonElement m, int id) => !m.TryGetProperty("method", out _) && m.TryGetProperty("id", out var v) && v.GetInt32() == id;

    private static Task<string> Ask(AcpServer server, string type, params string[] choices) =>
        (Task<string>)typeof(AcpServer).GetMethod("AskUserAsync", Private)!.Invoke(server, ["Which?", type, choices, "call_1"])!;

    [Theory]
    [InlineData("select", """{"selected":[1]}""", "User selected: b")]
    [InlineData("multi_select", """{"selected":[0,2]}""", "User selected: a, c")]
    [InlineData("select", """{"text":"none of them"}""", "User entered a custom response (outside the offered options): none of them")]
    [InlineData("select", """{"selected":[7]}""", "User cancelled the prompt without choosing (no option selected).")]
    [InlineData("confirm", """{"selected":[1]}""", "User declined: no")]
    [InlineData("confirm", """{"cancelled":true}""", "User cancelled the prompt (no yes/no answer given).")]
    [InlineData("text", """{"text":"report.txt"}""", "User response: report.txt")]
    [InlineData("text", """{"cancelled":true}""", "User provided no input.")]
    public async Task EveryKindOfQuestionIsAnsweredInTheTurn(string type, string answer, string expected)
    {
        var server = Start(answers: true);
        var asked = Ask(server, type, type is "select" or "multi_select" ? ["a", "b", "c"] : []);
        var request = Wait(m => Is(m, "_mux/ask_user"));
        Assert.Equal(type, request.GetProperty("params").GetProperty("type").GetString());
        Assert.False(asked.IsCompleted);
        Send(server, new { id = request.GetProperty("id").GetInt64(), result = JsonDocument.Parse(answer).RootElement });
        Assert.Equal(expected, await asked.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task CancelReleasesATypedQuestion()
    {
        var server = Start(answers: true);
        var asked = Ask(server, "text");
        Wait(m => Is(m, "_mux/ask_user"));
        Send(server, new { method = "session/cancel", @params = new { sessionId = "x" } });
        Assert.Equal("User provided no input.", await asked.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyThatClientHearsHowTheTurnEnded(bool answers)
    {
        var server = Start(answers);
        Assert.Equal(answers, AcpServer.ClientAnswersQuestions);
        Send(server, new { id = 3, method = "session/prompt", @params = new { sessionId = "x", prompt = new[] { new { type = "text", text = "go" } } } });
        typeof(AcpServer).GetMethod("OnMuxEvent", Private)!.Invoke(server, ["error", new Dictionary<string, object?> { ["message"] = "no credit" }]);
        typeof(AcpServer).GetMethod("OnTurnAnswered", Private)!.Invoke(server, ["go", "", "failed"]);
        _turn.Release();
        var result = Wait(m => Answers(m, 3)).GetProperty("result");
        Assert.Equal("end_turn", result.GetProperty("stopReason").GetString());
        Assert.Equal(answers, result.TryGetProperty("_meta", out var meta));
        if (!answers) return;
        Assert.Equal("failed", meta.GetProperty("mux").GetProperty("outcome").GetString());
        Assert.Equal("no credit", meta.GetProperty("mux").GetProperty("error").GetString());
    }

    [Fact]
    public void APromptToASessionThatCouldNotStartIsAnswered()
    {
        var server = Start(answers: true, session: _ => throw new InvalidOperationException("no model"));
        Send(server, new { id = 3, method = "session/prompt", @params = new { sessionId = "x", prompt = new[] { new { type = "text", text = "go" } } } });
        Assert.True(Wait(m => Answers(m, 3)).TryGetProperty("error", out _));
    }
}
