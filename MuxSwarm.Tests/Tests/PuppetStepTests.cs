using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Puppet;

namespace MuxSwarm.Tests.Tests;

/// <summary>Puppet step mode: the puppet_act parser, the image delivery client, /puppet, and a scripted lead turn that
/// drives a fake desktop through the real function-invocation stack. Never touches the real desktop.</summary>
[Collection("ConsoleState")]
public sealed class PuppetStepTests : IDisposable
{
    private readonly Func<PuppetConfig, IPuppetHost>? _override = PuppetHosts.Override;
    private readonly Func<string, bool> _ask = PuppetCommand.Ask;
    private readonly Action<AppConfig> _save = PuppetCommand.Save;
    private readonly FakePuppetHost _host = new();
    private int _saves;

    public PuppetStepTests()
    {
        PuppetHosts.Override = _ => _host;
        PuppetCommand.Ask = _ => true;
        PuppetCommand.Save = _ => _saves++;
    }

    public void Dispose()
    {
        PuppetCommand.Stop("test end");
        PuppetHosts.Override = _override;
        PuppetCommand.Ask = _ask;
        PuppetCommand.Save = _save;
    }

    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    // ---- parser ----

    [Fact]
    public void Parse_OpenAiAndAnthropicStyles()
    {
        var a = PuppetTools.ParseActions(J("""
            [{"type":"click","x":10,"y":20,"reason":"open"},
             {"type":"left_click","coordinate":[3,4]},
             {"type":"click","x":1,"y":2,"button":"right"},
             {"type":"double_click","x":5,"y":6},
             {"type":"type","text":"hello"},
             {"type":"keypress","keys":["CTRL","S"]},
             {"type":"key","text":"Return"},
             {"type":"scroll","x":7,"y":8,"scroll_y":-3},
             {"type":"drag","path":[[1,1],[50,60]]},
             {"type":"wait","ms":300},
             {"type":"wait_for","until":"stable","timeout_ms":1500}]
            """));
        Assert.Equal([PuppetActionKind.Click, PuppetActionKind.Click, PuppetActionKind.RightClick, PuppetActionKind.DoubleClick,
            PuppetActionKind.Type, PuppetActionKind.Keypress, PuppetActionKind.Keypress, PuppetActionKind.Scroll, PuppetActionKind.Drag,
            PuppetActionKind.Wait, PuppetActionKind.Wait], a.Select(x => x.Kind).ToArray());
        Assert.Equal((10, 20, "open"), (a[0].X, a[0].Y, a[0].Reason));
        Assert.Equal((3, 4), (a[1].X, a[1].Y));
        Assert.Equal("CTRL+S", a[5].Keys);
        Assert.Equal("Return", a[6].Keys);
        Assert.Equal(-3, a[7].Amount);
        Assert.Equal((1, 1, 50, 60), (a[8].X, a[8].Y, a[8].X2, a[8].Y2));
        Assert.Equal((null, 300), (a[9].WaitFor, a[9].Amount));
        Assert.Equal(("stable", 1500), (a[10].WaitFor, a[10].Amount));
    }

    [Fact]
    public void Parse_AcceptsAStringifiedArrayOrASingleObject_RejectsJunk()
    {
        Assert.Single(PuppetTools.ParseActions(J("\"[{\\\"type\\\":\\\"click\\\",\\\"x\\\":1,\\\"y\\\":2}]\"")));
        Assert.Single(PuppetTools.ParseActions(J("""{"type":"type","text":"a"}""")));
        Assert.Throws<FormatException>(() => PuppetTools.ParseActions(J("""[{"type":"teleport"}]""")));
        Assert.Throws<FormatException>(() => PuppetTools.ParseActions(J("""[{"type":"click"}]""")));
        Assert.Throws<FormatException>(() => PuppetTools.ParseActions(J("42")));
    }

    // ---- image client ----

    private static ChatMessage ToolShot(string id, string text, byte tag) =>
        new(ChatRole.Tool, [new FunctionResultContent(id, new List<AIContent> { new TextContent(text), PuppetImageClient.Screenshot([tag], "image/png") })]);

    [Fact]
    public void ImageClient_MovesShotsToUserMessages_KeepsTheLatestThree()
    {
        var msgs = new List<ChatMessage> { new(ChatRole.User, "go") };
        for (byte i = 1; i <= 5; i++) msgs.Add(ToolShot("c" + i, "step " + i, i));
        var outp = PuppetImageClient.Rewrite(msgs).ToList();
        // 1 user + 5 tool + 3 image messages.
        Assert.Equal(9, outp.Count);
        var tools = outp.Where(m => m.Role == ChatRole.Tool).Select(m => (string)((FunctionResultContent)m.Contents[0]).Result!).ToList();
        Assert.Contains(PuppetImageClient.DroppedNote, tools[0]);
        Assert.Contains(PuppetImageClient.DroppedNote, tools[1]);
        Assert.DoesNotContain(PuppetImageClient.DroppedNote, tools[2]);
        Assert.StartsWith("step 3", tools[2]);
        var images = outp.Where(m => m.Role == ChatRole.User).SelectMany(m => m.Contents.OfType<DataContent>()).ToList();
        Assert.Equal(new byte[] { 3, 4, 5 }, images.Select(d => d.Data.Span[0]).ToArray());
        Assert.Equal(ChatRole.User, outp[outp.FindIndex(m => m.Role == ChatRole.Tool && ((FunctionResultContent)m.Contents[0]).CallId == "c5") + 1].Role);
    }

    [Fact]
    public void ImageClient_AfterAJsonRoundTrip_StillMovesShotsOut()
    {
        // A saved session (resume, /setmodel) brings tool results back from JSON as a JsonElement array, not a content
        // list; the screenshots must still go out as images (latest three), never as base64 text.
        var msgs = new List<ChatMessage> { new(ChatRole.User, "go") };
        for (byte i = 1; i <= 5; i++) msgs.Add(ToolShot("c" + i, "step " + i, i));
        var json = JsonSerializer.Serialize(msgs, AIJsonUtilities.DefaultOptions);
        var back = JsonSerializer.Deserialize<List<ChatMessage>>(json, AIJsonUtilities.DefaultOptions)!;
        Assert.IsType<JsonElement>(((FunctionResultContent)back[1].Contents[0]).Result);

        var outp = PuppetImageClient.Rewrite(back).ToList();
        Assert.Equal(9, outp.Count);
        var tools = outp.Where(m => m.Role == ChatRole.Tool).Select(m => ((FunctionResultContent)m.Contents[0]).Result as string).ToList();
        Assert.All(tools, t => Assert.NotNull(t));
        Assert.Contains(PuppetImageClient.DroppedNote, tools[0]);
        Assert.StartsWith("step 5", tools[4]);
        Assert.DoesNotContain(tools, t => t!.Contains("data:image", StringComparison.Ordinal));
        var images = outp.Where(m => m.Role == ChatRole.User).SelectMany(m => m.Contents.OfType<DataContent>()).ToList();
        Assert.Equal(new byte[] { 3, 4, 5 }, images.Select(d => d.Data.Span[0]).ToArray());
    }

    [Fact]
    public void ImageClient_PassesThroughWithoutPuppetImages()
    {
        var msgs = new List<ChatMessage>
        {
            new(ChatRole.User, "hi"),
            new(ChatRole.Tool, [new FunctionResultContent("x", new List<AIContent> { new TextContent("t"), new DataContent(new byte[] { 1 }, "image/png") })]),
        };
        Assert.Same(msgs, PuppetImageClient.Rewrite(msgs));
    }

    // ---- /puppet ----

    [Fact]
    public void Command_DisabledRefuses_ConsentOnce_StepOffStatus()
    {
        var cfg = new AppConfig();
        Assert.Contains("disabled", PuppetCommand.Run("/puppet step", cfg));
        Assert.False(PuppetCommand.IsActive);

        cfg.Puppet.Enabled = true;
        PuppetCommand.Ask = _ => false;
        Assert.Contains("no consent", PuppetCommand.Run("/puppet step", cfg));
        Assert.False(cfg.Puppet.Consented);

        PuppetCommand.Ask = _ => true;
        Assert.Contains("Puppet ON", PuppetCommand.Run("/puppet step", cfg));
        Assert.True(cfg.Puppet.Consented);
        Assert.Equal(1, _saves);
        Assert.True(PuppetCommand.IsActive);
        Assert.Contains((1, true), _host.Borders);
        Assert.Contains("ON, step mode", PuppetCommand.Run("/puppet", cfg));
        Assert.Contains("already on", PuppetCommand.Run("/puppet step", cfg));

        Assert.Contains("Puppet off", PuppetCommand.Run("/puppet off", cfg));
        Assert.False(PuppetCommand.IsActive);
        Assert.Contains((1, false), _host.Borders);
        Assert.True(_host.Disposed);
        Assert.Contains("Usage", PuppetCommand.Run("/puppet dance", cfg));
    }

    [Fact]
    public void Command_StopHotkeyDisarms()
    {
        var cfg = new AppConfig { Puppet = { Enabled = true, Consented = true } };
        PuppetCommand.Run("/puppet step", cfg);
        _host.PressStopHotkey();
        Assert.False(PuppetCommand.IsActive);
        Assert.Contains("Puppet: off", PuppetCommand.Run("/puppet status", cfg));
    }

    [Fact]
    public void Secrets_IncludeProviderKeysAndTheServeToken()
    {
        Environment.SetEnvironmentVariable("MUX_TEST_PUPPET_KEY", "sk-puppet-test-key-1");
        try
        {
            var cfg = new AppConfig();
            cfg.LlmProviders.Add(new ProviderConfig { Name = "p", ApiKeyEnvVar = "MUX_TEST_PUPPET_KEY" });
            cfg.Serve.Auth = new ServeAuthConfig { Enabled = true, Token = "serve-token-value-9" };
            var s = PuppetCommand.Secrets(cfg).ToList();
            Assert.Contains("sk-puppet-test-key-1", s);
            Assert.Contains("serve-token-value-9", s);
        }
        finally { Environment.SetEnvironmentVariable("MUX_TEST_PUPPET_KEY", null); }
    }

    // ---- a real tool loop against the fake desktop ----

    /// <summary>Scripted model: asks for a screenshot, then clicks the green box it "sees", then answers DONE.
    /// Records what each request carried, so the test can check the image arrived as a user image part.</summary>
    private sealed class ScriptedModel : IChatClient
    {
        public readonly List<List<ChatMessage>> Requests = [];
        private int _call;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            Requests.Add(messages.ToList());
            switch (_call++)
            {
                case 0:
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("s1", "puppet_screenshot", new Dictionary<string, object?>())]);
                    break;
                case 1:
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("a1", "puppet_act", new Dictionary<string, object?>
                    {
                        ["actions"] = J("""[{"type":"click","x":645,"y":365,"reason":"press the green button"},{"type":"wait_for","until":"change","timeout_ms":500}]"""),
                    })]);
                    break;
                default:
                    yield return new ChatResponseUpdate(ChatRole.Assistant, "DONE");
                    break;
            }
        }

        public object? GetService(Type t, object? k = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task ToolLoop_ScreenshotThenBatch_ImagesReachTheModelAsUserParts()
    {
        var cfg = new AppConfig { Puppet = { Enabled = true, Consented = true } };
        PuppetCommand.Run("/puppet step", cfg);
        _host.Boxes.Add((620, 350, 50, 30, 0, 200, 0));                       // a green "button" in frame pixels
        _host.OnPerform = (a, x, y) => { if (a.Kind == PuppetActionKind.Click) lock (_host.Boxes) _host.Boxes.Add((0, 0, 40, 40, 255, 0, 0)); };

        var model = new ScriptedModel();
        var client = new PuppetImageClient(model).AsBuilder().UseFunctionInvocation().Build();
        var tools = PuppetTools.Create(() => PuppetCommand.Session);
        var text = new System.Text.StringBuilder();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "press the green button")],
            new ChatOptions { Tools = [.. tools] }))
            text.Append(u.Text);

        Assert.Equal("DONE", text.ToString());
        var click = Assert.Single(_host.Performed);
        Assert.Equal((1291, 731), (click.X, click.Y));                       // frame 645,365 -> 2560x1440 screen
        // Request 2 (after the screenshot) and 3 (after the batch) each end with a user message holding the PNG.
        foreach (var req in model.Requests.Skip(1))
        {
            var last = req[^1];
            Assert.Equal(ChatRole.User, last.Role);
            var img = Assert.Single(last.Contents.OfType<DataContent>());
            Assert.Equal("image/png", img.MediaType);
            Assert.Equal(0x89, img.Data.Span[0]);
        }
        var toolText = model.Requests[2].Where(m => m.Role == ChatRole.Tool).SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Last().Result as string;
        Assert.Contains("1. Done: click (645,365).", toolText);
        Assert.Contains("2. The screen changed", toolText);
        Assert.Contains("changed region", toolText);
    }

    [Fact]
    public async Task Tools_BeforeStep_SayNotOn()
    {
        var tools = PuppetTools.Create(() => PuppetCommand.Session);
        var shot = (AIFunction)tools[0];
        var r = await shot.InvokeAsync(new AIFunctionArguments());
        Assert.Contains("not on", Assert.IsType<TextContent>(Assert.Single(Assert.IsAssignableFrom<IList<AIContent>>(r))).Text);
    }

    [Fact]
    public void AfterTheStopHotkey_StepAgain_ReleasesTheOldHost()
    {
        // The hotkey stops the session but nobody disposed it, so its host kept the global stop hotkey registered and
        // the next /puppet step failed with "the stop hotkey is taken" until /puppet off.
        var cfg = new AppConfig();
        cfg.Puppet.Enabled = true;
        cfg.Puppet.Consented = true;
        var first = _host;
        var second = new FakePuppetHost();
        PuppetHosts.Override = _ => first;
        Assert.StartsWith("Puppet ON", PuppetCommand.Start(cfg));
        first.PressStopHotkey();
        Assert.Null(PuppetCommand.Session);            // stopped
        Assert.False(first.Disposed);                  // still held until someone releases it
        PuppetHosts.Override = _ => second;
        Assert.StartsWith("Puppet ON", PuppetCommand.Start(cfg));
        Assert.True(first.Disposed, "starting again must release the hotkey-stopped host first");
        Assert.False(second.Disposed);
    }

    [Fact]
    public void ToolLine_ShowsTheTextOfAMultiPartResult_NotTheListTypeName()
    {
        // puppet tools return text + image parts; .ToString() on that list printed "System.Collections.Generic.List`1[...]".
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "Engine", "SingleAgentOrchestrator.cs"));
        int at = src.IndexOf("var resultText = functionResult.Result is IList<AIContent>", StringComparison.Ordinal);
        Assert.True(at > 0);
        Assert.Contains("ContextPruner.ResultText(functionResult)", src.Substring(at, 300));
        var r = new FunctionResultContent("c1", new List<AIContent> { new TextContent("Clicked (10,20)."), new DataContent(new byte[] { 1 }, "image/png") });
        Assert.Equal("Clicked (10,20).", string.Join("\n", ContextPruner.ResultText(r).Select(p => p.Text)));
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
