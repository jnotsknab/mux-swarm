using System.Collections.Concurrent;
using System.Text.Json;
using MuxSwarm.Engine.Speech;
using MuxSwarm.Engine.Tui;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Voice tweaks from dogfooding: the voice sees and drives full-screen panels (/resume, /history...), knows Mux, keeps
/// replies short, and asks "Ready to send, or anything to add?" before a spoken request goes to the agent.
/// </summary>
[Collection("ConsoleState")]
public sealed class VoiceTweakTests : IDisposable
{
    private readonly Func<ConsoleKeyInfo, bool> _send = VoiceBridge.SendKey;
    private readonly Action _wait = VoiceBridge.WaitForPanel;
    public VoiceTweakTests() { VoiceBridge.Reset(); VoiceBridge.WaitForPanel = () => { }; }
    public void Dispose() { VoiceBridge.Reset(); VoiceBridge.SendKey = _send; VoiceBridge.WaitForPanel = _wait; }

    /// <summary>A fake panel: records keys and closes (PanelClosed) on any key <paramref name="closes"/> says, like the
    /// real loops do on Enter/Escape or a text panel on "q".</summary>
    private static List<ConsoleKeyInfo> FakePanel(string title, Func<ConsoleKeyInfo, bool> closes)
    {
        var sent = new List<ConsoleKeyInfo>();
        VoiceBridge.PanelShown(title, ["row"]);
        VoiceBridge.SendKey = k => { sent.Add(k); if (closes(k)) VoiceBridge.PanelClosed(); return true; };
        return sent;
    }

    // ---------------------------------------------------------------- panels

    [Fact]
    public void OpenPanel_IsInTheStatus_AsPlainText_AndGoneWhenClosed()
    {
        VoiceBridge.PanelShown("history / resume list",
            ["\u256d\u2500 History \u2500\u256e", "[bold]\u2502 > 1. fix login bug  2 h ago \u2502[/]", "\u2502   2. speech buildout  1 d ago \u2502", "\u2570\u2500\u2500\u2500\u256f"]);
        var s = VoiceBridge.Status();
        Assert.Contains("history / resume list panel is open", s);
        Assert.Contains("1. fix login bug", s);
        Assert.Contains("2. speech buildout", s);
        Assert.DoesNotContain("[bold]", s);                 // markup stripped
        Assert.DoesNotContain("\u256d", s);                 // frame borders dropped
        Assert.DoesNotContain("\u2502", s);
        Assert.Contains("History", s);                     // a border's title is kept
        VoiceBridge.PanelClosed();
        Assert.DoesNotContain("panel is open", VoiceBridge.Status());
    }

    [Fact]
    public void PanelText_IsCapped()
    {
        VoiceBridge.PanelShown("text", Enumerable.Range(0, 500).Select(i => $"line {i} with some words in it"));
        Assert.True(VoiceBridge.Panel!.Value.Text.Length <= VoiceBridge.MaxPanelChars + 5);
    }

    [Fact]
    public void PanelKeys_SendsKeysInOrder_OnlyWhileAPanelIsOpen()
    {
        var sent = new List<ConsoleKeyInfo>();
        VoiceBridge.SendKey = k => { sent.Add(k); return true; };
        Assert.Contains("No panel is open", VoiceBridge.PanelKeys("down"));
        Assert.Empty(sent);

        VoiceBridge.PanelShown("history / resume list", ["1. a", "2. b", "3. c"]);
        Assert.StartsWith("Pressed 4 key(s)", VoiceBridge.PanelKeys("down x2, enter escape"));   // panel stays open here: all sent
        Assert.Equal([ConsoleKey.DownArrow, ConsoleKey.DownArrow, ConsoleKey.Enter, ConsoleKey.Escape], sent.Select(k => k.Key).ToArray());
        sent.Clear();
        VoiceBridge.PanelKeys("up3 pagedown*2");
        Assert.Equal([ConsoleKey.UpArrow, ConsoleKey.UpArrow, ConsoleKey.UpArrow, ConsoleKey.PageDown, ConsoleKey.PageDown], sent.Select(k => k.Key).ToArray());

        sent.Clear();
        VoiceBridge.PanelKeys("type:Speech");
        Assert.Equal("Speech", new string(sent.Select(k => k.KeyChar).ToArray()));
        Assert.True(sent[0].Modifiers.HasFlag(ConsoleModifiers.Shift));   // capital S typed with shift

        sent.Clear();
        Assert.Contains("Unknown key \"sideways\"", VoiceBridge.PanelKeys("down sideways"));
        Assert.Empty(sent);                                                  // nothing sent when any key is unknown
    }

    [Fact]
    public void PanelKeys_TypedTextEndsAtAComma_AndKeepsTheOrder()
    {
        var sent = new List<ConsoleKeyInfo>();
        VoiceBridge.SendKey = k => { sent.Add(k); return true; };
        VoiceBridge.PanelShown("history / resume list", ["1. a"]);

        VoiceBridge.PanelKeys("type:release notes, enter");   // search, then open (enter is last, so it is sent)
        Assert.Equal("release notes", new string(sent.Take(13).Select(k => k.KeyChar).ToArray()));
        Assert.Equal(ConsoleKey.Enter, sent[^1].Key);
        Assert.Equal(14, sent.Count);

        sent.Clear();
        VoiceBridge.PanelKeys("down, type:ab");                // a key before the text goes first
        Assert.Equal(ConsoleKey.DownArrow, sent[0].Key);
        Assert.Equal("ab", new string(sent.Skip(1).Select(k => k.KeyChar).ToArray()));
    }

    [Fact]
    public void PanelKeys_StopWhenThePanelCloses_SoNothingOutlivesIt()
    {
        // escape closes the panel; the shell escape and Enter after it must never reach the main input box
        var sent = FakePanel("settings", k => k.Key is ConsoleKey.Enter or ConsoleKey.Escape);
        var r = VoiceBridge.PanelKeys("escape, type:!whoami, enter");
        Assert.Equal([ConsoleKey.Escape], sent.Select(k => k.Key).ToArray());
        Assert.Contains("were not sent", r);

        // a text panel (/help) closes on a typed "q": nothing after it is sent either
        sent = FakePanel("text", k => k.KeyChar == 'q');
        VoiceBridge.PanelKeys("type:q!whoami, enter");
        Assert.Equal("q", new string(sent.Select(k => k.KeyChar).ToArray()));

        // a key that opens another view (title changes) also ends the call
        sent = FakePanel("history / resume list", _ => false);
        VoiceBridge.SendKey = k => { sent.Add(k); if (k.Key == ConsoleKey.Enter) VoiceBridge.PanelShown("session reader", ["x"]); return true; };
        VoiceBridge.PanelKeys("down, enter, type:!x, enter");
        Assert.Equal([ConsoleKey.DownArrow, ConsoleKey.Enter], sent.Select(k => k.Key).ToArray());
    }

    [Fact]
    public void PanelKeys_RefusedInTheExtensionsPanels()
    {
        var sent = new List<ConsoleKeyInfo>();
        VoiceBridge.SendKey = k => { sent.Add(k); return true; };
        VoiceBridge.PanelShown("extensions", ["demo  untrusted"], voiceKeys: false);
        Assert.Contains("only the user can use it", VoiceBridge.PanelKeys("type:tt"));
        Assert.Contains("only the user can use it", VoiceBridge.PanelKeys("space"));
        Assert.Empty(sent);
        Assert.Contains("demo", VoiceBridge.Panel!.Value.Text);   // still readable
        VoiceBridge.PanelClosed();
        VoiceBridge.PanelShown("settings", ["a"]);
        VoiceBridge.PanelKeys("down");
        Assert.Single(sent);                                      // other panels still take keys
    }

    [Fact]
    public void PanelDrivers_ReportWhatTheyShow()
    {
        // Every full-screen panel driver reports its rows to the voice and clears them when it closes.
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Engine", "Tui"));
        if (!Directory.Exists(dir)) return;   // tests run from a copied output without sources
        foreach (var f in new[] { "AgentPicker", "ExtensionPanel", "ExtensionsPanel", "History", "KeybindsPanel", "ModelPicker", "SettingsPicker", "TextPanel", "ThemePicker" })
        {
            var src = File.ReadAllText(Path.Combine(dir, $"TuiDriver.{f}.cs"));
            Assert.True(src.Contains("Speech.VoiceBridge.PanelShown("), $"{f} does not report its rows");
            Assert.True(src.Contains("Speech.VoiceBridge.PanelClosed();"), $"{f} does not clear them on close");
            if (f.StartsWith("Extension", StringComparison.Ordinal))
                Assert.True(src.Contains("voiceKeys: false"), $"{f} must be read-only to the voice");
        }
    }

    [Fact]
    public void PanelKeys_ToolIsDeclared_AndRoutedByTheSession()
    {
        Assert.Contains("\"name\":\"panel_keys\"", RealtimeProtocol.SessionUpdate("i", null));
        Assert.Contains(LocalBackend.ToolDeclarations(), t => t.Name == "panel_keys");
    }

    // ---------------------------------------------------------------- knowledge + brevity

    [Fact]
    public void Instructions_KnowMux_AndKeepItShort()
    {
        var i = LiveSpeechSession.Instructions("CodeAgent");
        foreach (var cmd in new[] { "/resume", "/history", "/agent", "/setmodel", "/help", "/plan", "/compact", "/qc", "/speech off" })
            Assert.Contains(cmd, i);
        Assert.Contains("one short sentence; two at most", i);
        Assert.Contains("panel_keys", i);
        Assert.Contains("keep them short", LocalBackend.NarratorNote);
    }

    // ---------------------------------------------------------------- ready to send?

    private sealed class Agent : ILiveAgent
    {
        public bool Busy { get; set; }
        public ConcurrentQueue<string> Submitted { get; } = new();
        public string? Submit(string request) { Submitted.Enqueue(request); return null; }
        public void Steer(string request) { }
        public string? RunCommand(string line) => null;
        public event Action<string, string, string>? Answered { add { } remove { } }
    }

    private sealed class Backend : ISpeechBackend
    {
        public readonly System.Threading.Channels.Channel<SpeechEvent> Events = System.Threading.Channels.Channel.CreateUnbounded<SpeechEvent>();
        public readonly ConcurrentQueue<(string CallId, string Output)> Results = new();
        public string? Instructions;
        public Task StartAsync(string instructions, string? voice, CancellationToken ct) { Instructions = instructions; return Task.CompletedTask; }
        public Task SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct) => Task.CompletedTask;
        public async IAsyncEnumerable<SpeechEvent> ReadEventsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        { await foreach (var e in Events.Reader.ReadAllAsync(ct)) yield return e; }
        public Task InterruptAsync(string? itemId, int heardMs, CancellationToken ct) => Task.CompletedTask;
        public Task ToolResultAsync(string callId, string output, CancellationToken ct) { Results.Enqueue((callId, output)); return Task.CompletedTask; }
        public Task NotifyAsync(string note, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Speaker : MuxSwarm.Engine.Voice.IAudioOut
    {
        public void Write(string? itemId, byte[] pcm) { }
        public void Clear() { }
        public string? CurrentItemId => null;
        public int PlayedMs => 0;
        public bool IsPlaying(int tailMs = 0) => false;
    }

    private static SpeechEvent Ask(string id, object args) =>
        new(SpeechEventKind.ToolCall) { CallId = id, Name = RealtimeProtocol.AskAgentTool, Arguments = JsonSerializer.Serialize(args) };

    private static async Task Until(Func<bool> cond)
    {
        for (int i = 0; i < 250 && !cond(); i++) await Task.Delay(20);
        Assert.True(cond(), "condition not met");
    }

    [Fact]
    public async Task ConfirmBeforeSend_HoldsTheRequest_ThenSendsTheConfirmedOne()
    {
        var be = new Backend(); var agent = new Agent(); var notes = new ConcurrentQueue<string>();
        await using var live = new LiveSpeechSession(be, new Speaker(), agent, true, notes.Enqueue, options: new SpeechConfig { ConfirmBeforeSend = true });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = live.RunAsync("CodeAgent", null, cts.Token);
        await Until(() => be.Instructions != null);
        Assert.Contains("Ready to send, or anything to add?", be.Instructions);

        await be.Events.Writer.WriteAsync(Ask("c1", new { request = "summarize the latest" }));
        await Until(() => be.Results.Count == 1);
        Assert.Empty(agent.Submitted);                                        // not sent yet
        var held = be.Results.Single();
        Assert.Equal("c1", held.CallId);
        Assert.Contains("Ready to send, or anything to add?", held.Output);
        Assert.Contains("summarize the latest", held.Output);
        Assert.Contains(notes, n => n.Contains("ready to send?"));

        // The user added detail and then said send: the whole request goes through once.
        await be.Events.Writer.WriteAsync(Ask("c2", new { request = "summarize the latest release notes", confirmed = true }));
        await Until(() => agent.Submitted.Count == 1);
        Assert.Equal("summarize the latest release notes", agent.Submitted.Single());
        Assert.True(live.AwaitingAgent);
        cts.Cancel();
        try { await run; } catch { }
    }

    [Fact]
    public async Task ConfirmBeforeSend_Off_SendsAtOnce_AndOtherToolsAreNeverHeld()
    {
        var be = new Backend(); var agent = new Agent();
        await using var live = new LiveSpeechSession(be, new Speaker(), agent, true, _ => { }, options: new SpeechConfig { ConfirmBeforeSend = false });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = live.RunAsync("CodeAgent", null, cts.Token);
        await Until(() => be.Instructions != null);
        Assert.DoesNotContain("Ready to send", be.Instructions);
        await be.Events.Writer.WriteAsync(Ask("c1", new { request = "list files" }));
        await Until(() => agent.Submitted.Count == 1);
        cts.Cancel();
        try { await run; } catch { }

        // With confirm on, status/stop/panel tools still answer right away (only agent requests are held).
        var be2 = new Backend();
        await using var live2 = new LiveSpeechSession(be2, new Speaker(), new Agent(), true, _ => { }, options: new SpeechConfig { ConfirmBeforeSend = true });
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run2 = live2.RunAsync("CodeAgent", null, cts2.Token);
        await be2.Events.Writer.WriteAsync(new SpeechEvent(SpeechEventKind.ToolCall) { CallId = "s1", Name = RealtimeProtocol.StatusTool, Arguments = "{}" });
        await Until(() => be2.Results.Count == 1);
        Assert.Contains("agent session", be2.Results.Single().Output);   // the status itself, answered at once
        Assert.DoesNotContain("Ready to send", be2.Results.Single().Output);
        cts2.Cancel();
        try { await run2; } catch { }
    }

    [Fact]
    public void ConfirmBeforeSend_DefaultsOff_AndRoundTrips()
    {
        Assert.False(new SpeechConfig().ConfirmBeforeSend);
        var cfg = JsonSerializer.Deserialize<SpeechConfig>("""{"confirmBeforeSend":true}""")!;
        Assert.True(cfg.ConfirmBeforeSend);
    }
}
