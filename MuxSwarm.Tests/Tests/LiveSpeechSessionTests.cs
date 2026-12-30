using System.Collections.Concurrent;
using System.Text.Json;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Speech;
using MuxSwarm.Engine.Voice;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// /speech live session logic against a loopback realtime server, with a scripted agent and a fake speaker:
/// handoff of ask_agent to the agent (idle -> submit, busy -> steer), the answer returned as the function result,
/// barge-in (cancel + truncate at the heard ms), the half-duplex mic gate, and the /speech command parsing.
/// </summary>
[Collection("ConsoleState")]   // the session subscribes to the process-wide VoiceBridge
public class LiveSpeechSessionTests
{
    private sealed class FakeAgent : ILiveAgent
    {
        public bool Busy { get; set; }
        public string? Refuse { get; set; }
        public ConcurrentQueue<string> Submitted { get; } = new();
        public ConcurrentQueue<string> Steered { get; } = new();
        public string? Submit(string request) { if (Refuse != null) return Refuse; Submitted.Enqueue(request); return null; }
        public void Steer(string request) => Steered.Enqueue(request);
        public ConcurrentQueue<string> Commands { get; } = new();
        public string? RunCommand(string line) { Commands.Enqueue(line); return null; }
        public event Action<string, string, string>? Answered;
        public void Answer(string goal, string text, string outcome = "ok") => Answered?.Invoke(goal, text, outcome);
    }

    private sealed class FakeSpeaker : IAudioOut
    {
        public readonly List<(string? Item, int Bytes)> Writes = new();
        public int Clears;
        public bool Playing;
        public int Played = 450;
        public void Write(string? itemId, byte[] pcm) { lock (Writes) Writes.Add((itemId, pcm.Length)); CurrentItemId = itemId; Playing = true; }
        public void Clear() { Clears++; Playing = false; CurrentItemId = null; }
        public string? CurrentItemId { get; private set; }
        public int PlayedMs => Played;
        public bool IsPlaying(int tailMs = 0) => Playing;
    }

    private sealed class Rig : IAsyncDisposable
    {
        public FakeRealtimeServer Server = null!;
        public LiveSpeechSession Live = null!;
        public FakeAgent Agent = new();
        public FakeSpeaker Speaker = new();
        public ConcurrentQueue<string> Notices = new();
        public Task Run = Task.CompletedTask;
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(30));

        public static async Task<Rig> StartAsync(bool duplex = false, bool confirm = false)
        {
            var r = new Rig { Server = await FakeRealtimeServer.StartAsync() };
            var rt = await RealtimeSession.ConnectAsync(
                new RealtimeTarget("Fake", RealtimeProtocol.BuildSocketUri(r.Server.Endpoint, "m"), "k", new Dictionary<string, string>()),
                CancellationToken.None);
            r.Live = new LiveSpeechSession(new RealtimeBackend(rt), r.Speaker, r.Agent, duplex, n => r.Notices.Enqueue(n),
                options: new SpeechConfig { ConfirmBeforeSend = confirm });
            r.Run = r.Live.RunAsync("CodeAgent", "marin", r._cts.Token);
            r.Server.Expect("session.update");
            return r;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { await Run.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            await Live.DisposeAsync();
            await Server.DisposeAsync();
        }
    }

    private static string Call(string id, string request) =>
        JsonSerializer.Serialize(new { type = "response.function_call_arguments.done", call_id = id, name = "ask_agent",
            arguments = JsonSerializer.Serialize(new { request }) });

    private static async Task Until(Func<bool> cond, int ms = 5000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!cond()) { if (DateTime.UtcNow > end) throw new TimeoutException("condition not met"); await Task.Delay(20); }
    }

    [Fact]
    public async Task SessionUpdate_CarriesInstructionsVoiceAndTool()
    {
        await using var srv = await FakeRealtimeServer.StartAsync();
        var rt = await RealtimeSession.ConnectAsync(
            new RealtimeTarget("Fake", RealtimeProtocol.BuildSocketUri(srv.Endpoint, "m"), null, new Dictionary<string, string>()), CancellationToken.None);
        await using var live = new LiveSpeechSession(new RealtimeBackend(rt), new FakeSpeaker(), new FakeAgent(), false, _ => { });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = live.RunAsync("CodeAgent", "marin", cts.Token);
        var upd = srv.Expect("session.update");
        Assert.Contains("CodeAgent", upd);
        Assert.Contains("\"voice\":\"marin\"", upd);
        Assert.Contains("\"name\":\"ask_agent\"", upd);
        cts.Cancel();
        try { await run; } catch { }
    }

    [Fact]
    public async Task AskAgent_Idle_SubmitsAndReturnsTheAnswer()
    {
        await using var r = await Rig.StartAsync();
        await r.Server.SendAsync(Call("c1", "list the files"));
        await Until(() => r.Agent.Submitted.Count == 1);
        Assert.Equal("list the files", r.Agent.Submitted.Single());
        Assert.True(r.Live.AwaitingAgent);

        r.Agent.Answer("some other typed goal", "not this one");   // a different turn does not answer the call...
        Assert.True(r.Live.AwaitingAgent);
        var note = r.Server.Expect("conversation.item.create");     // ...but the voice model learns it finished
        Assert.Contains("[Mux update", note);
        Assert.DoesNotContain("call_id", note);
        Assert.Throws<TimeoutException>(() => r.Server.Expect("response.create", 300));   // without being made to speak

        r.Agent.Answer("list the files", "There are 3 files.");
        var output = r.Server.Expect("conversation.item.create");
        Assert.Contains("\"call_id\":\"c1\"", output);
        Assert.Contains("There are 3 files.", output);   // the gist of the shaped result
        r.Server.Expect("response.create");
        Assert.False(r.Live.AwaitingAgent);
    }

    [Fact]
    public async Task AskAgent_Busy_SteersTheRunningTurn_AndAnyTurnEndAnswers()
    {
        await using var r = await Rig.StartAsync();
        r.Agent.Busy = true;
        await r.Server.SendAsync(Call("c2", "also check the tests"));
        await Until(() => r.Agent.Steered.Count == 1);
        Assert.Empty(r.Agent.Submitted);
        r.Agent.Answer("the earlier typed goal", "Done, tests pass.");
        var output = r.Server.Expect("conversation.item.create");
        Assert.Contains("\"call_id\":\"c2\"", output);
        Assert.Contains("tests pass", output);
    }

    [Fact]
    public async Task AskAgent_WhileAnotherWaits_SteersAndRepliesAtOnce()
    {
        await using var r = await Rig.StartAsync();
        await r.Server.SendAsync(Call("c1", "first"));
        await Until(() => r.Agent.Submitted.Count == 1);
        await r.Server.SendAsync(Call("c2", "second"));
        await Until(() => r.Agent.Steered.Count == 1);
        var output = r.Server.Expect("conversation.item.create");
        Assert.Contains("\"call_id\":\"c2\"", output);
        Assert.Contains("Added to the task", output);
        Assert.True(r.Live.AwaitingAgent);   // c1 still waits for its answer
    }

    [Fact]
    public async Task AskAgent_Refused_RepliesWithTheReason()
    {
        await using var r = await Rig.StartAsync();
        r.Agent.Refuse = "no agent session is open";
        await r.Server.SendAsync(Call("c3", "do it"));
        var output = r.Server.Expect("conversation.item.create");
        Assert.Contains("no agent session is open", output);
        Assert.False(r.Live.AwaitingAgent);
    }

    [Fact]
    public async Task AudioDelta_PlaysUntilTheUserBargesIn_ThenCancelsAndTruncates()
    {
        await using var r = await Rig.StartAsync();
        await r.Server.SendAsync("""{"type":"response.output_audio.delta","item_id":"it1","delta":"AAAAAA=="}""");
        await Until(() => r.Speaker.Writes.Count == 1);
        Assert.Equal(("it1", 4), r.Speaker.Writes[0]);

        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_started","item_id":"u1"}""");
        r.Server.Expect("response.cancel");
        var trunc = r.Server.Expect("conversation.item.truncate");
        Assert.Contains("\"item_id\":\"it1\"", trunc);
        Assert.Contains("\"audio_end_ms\":450", trunc);
        Assert.Equal(1, r.Speaker.Clears);

        // Audio still arriving from the cancelled reply while the user talks is dropped.
        await r.Server.SendAsync("""{"type":"response.output_audio.delta","item_id":"it1","delta":"AAAAAA=="}""");
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_stopped"}""");
        await r.Server.SendAsync("""{"type":"response.output_audio.delta","item_id":"it2","delta":"AAAA"}""");
        await Until(() => r.Speaker.Writes.Count == 2);
        Assert.Equal("it2", r.Speaker.Writes[1].Item);
    }

    [Fact]
    public async Task SpeechStarted_WhileSilent_DoesNotCancel()
    {
        await using var r = await Rig.StartAsync();
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_started"}""");
        r.Agent.Refuse = "marker";   // the refusal reply proves the session processed the event before it
        await r.Server.SendAsync(Call("c9", "ping"));
        Assert.Contains("marker", r.Server.Expect("conversation.item.create"));
        Assert.DoesNotContain(r.Server.Received, m => m.Contains("response.cancel"));
        Assert.Equal(0, r.Speaker.Clears);
    }

    [Theory]
    [InlineData("!del /q *", "Spoken: !del /q *")]
    [InlineData("  /qc", "Spoken: /qc")]
    [InlineData("/agent CodeAgent", "Spoken: /agent CodeAgent")]
    [InlineData("list the files", "list the files")]
    [InlineData("what is 3/4?", "what is 3/4?")]
    public void AsSpokenGoal_NeverReadsAsShellOrCommand(string request, string expected)
    {
        var goal = LiveSpeechSession.AsSpokenGoal(request);
        Assert.Equal(expected, goal);
        Assert.False(SingleAgentOrchestrator.IsShellEscape(goal));
        Assert.NotEqual('/', goal[0]);
    }

    private static string Tool(string id, string name, object args) =>
        JsonSerializer.Serialize(new { type = "response.function_call_arguments.done", call_id = id, name, arguments = JsonSerializer.Serialize(args) });

    [Fact]
    public async Task VoiceTools_RunCommand_ConfirmGate_And_Answer_OverTheWire()
    {
        VoiceBridge.Reset();
        await using var r = await Rig.StartAsync();
        await r.Server.SendAsync(Tool("t1", "run_command", new { command = "/agent CodeAgent" }));
        await Until(() => r.Agent.Commands.Count == 1);
        Assert.Equal("/agent CodeAgent", r.Agent.Commands.Single());
        Assert.Contains("Ran /agent CodeAgent", r.Server.Expect("conversation.item.create"));
        r.Server.Expect("response.create");

        await r.Server.SendAsync(Tool("t2", "run_command", new { command = "/qc" }));
        Assert.Contains("confirm out loud", r.Server.Expect("conversation.item.create"));
        r.Server.Expect("response.create");
        Assert.Single(r.Agent.Commands);   // not run without the spoken yes

        await r.Server.SendAsync(Tool("t3", "run_command", new { command = "/qc", confirmed = true }));
        await Until(() => r.Agent.Commands.Count == 2);
        r.Server.Expect("conversation.item.create"); r.Server.Expect("response.create");

        VoiceBridge.QuestionOpened(MuxSwarm.Engine.Tui.PromptModalView.Kind.Select, "Ship it?", ["Yes", "No"]);
        Assert.Contains("Ship it?", r.Server.Expect("conversation.item.create"));   // progress update reaches the model
        r.Server.Expect("response.create");
        await r.Server.SendAsync(Tool("t4", "answer_prompt", new { answer = "yes" }));
        Assert.Contains("Selected: Yes", r.Server.Expect("conversation.item.create"));
        Assert.True(VoiceBridge.TryTakeAnswer(out var a));
        Assert.Equal(0, a.Index);
        VoiceBridge.Reset();
    }

    [Fact]
    public async Task AskAgent_ShellOrSlashRequest_IsSubmittedAsPlainText_AndStillAnswered()
    {
        await using var r = await Rig.StartAsync();
        await r.Server.SendAsync(Call("c1", "!echo pwned"));
        await Until(() => r.Agent.Submitted.Count == 1);
        Assert.Equal("Spoken: !echo pwned", r.Agent.Submitted.Single());

        r.Agent.Answer("Spoken: !echo pwned", "I will not run that.");   // the turn's goal is the neutralized text
        var output = r.Server.Expect("conversation.item.create");
        Assert.Contains("\"call_id\":\"c1\"", output);
    }

    [Fact]
    public async Task Default_WithEchoCancellation_IsDuplex_SoMicReachesTheProviderWhileMuxSpeaks()
    {
        // Barge-in needs the provider to hear the user while playback runs; with echo cancellation the default allows it.
        await using var r = await Rig.StartAsync(duplex: new SpeechConfig().DuplexFor(echoCancelled: true));
        r.Speaker.Playing = true;
        r.Live.OnMicPcm(new byte[480], 480);
        r.Server.Expect("input_audio_buffer.append");
    }

    [Fact]
    public async Task MicGate_HalfDuplexDropsWhileSpeaking_DuplexSends()
    {
        await using var half = await Rig.StartAsync(duplex: false);
        half.Speaker.Playing = true;
        half.Live.OnMicPcm(new byte[480], 480);
        half.Speaker.Playing = false;
        half.Live.OnMicPcm(new byte[480], 480);
        var first = half.Server.Expect("input_audio_buffer.append");
        Assert.Throws<TimeoutException>(() => half.Server.Expect("input_audio_buffer.append", 300));
        Assert.Contains(Convert.ToBase64String(new byte[480]), first);

        await using var full = await Rig.StartAsync(duplex: true);
        full.Speaker.Playing = true;
        full.Live.OnMicPcm(new byte[480], 480);
        full.Server.Expect("input_audio_buffer.append");
    }

    [Theory]
    [InlineData("Short answer.", "ok", "Short answer.")]
    [InlineData("", "ok", "gave no text answer")]
    [InlineData("partial", "interrupted", "stopped before it finished")]
    [InlineData("x", "timeout", "(timeout)")]
    public void AnswerForVoice_MapsOutcomes(string answer, string outcome, string expected)
    {
        Assert.Contains(expected, LiveSpeechSession.AnswerForVoice(answer, outcome));
    }

    [Fact]
    public void AnswerForVoice_CapsLongAnswers()
    {
        var text = LiveSpeechSession.AnswerForVoice(new string('a', 10_000), "ok");
        Assert.True(text.Length <= LiveSpeechSession.MaxAnswerChars);
        Assert.Contains("\"more_on_screen\":true", text);
    }

    [Theory]
    [InlineData("/speech", "live", "Status")]
    [InlineData("/speech status", "live", "Status")]
    [InlineData("/speech live", "live", "Live")]
    [InlineData("/speech LIVE", "other", "Live")]
    [InlineData("/speech on", "live", "Live")]
    [InlineData("/speech on", "", "Live")]
    [InlineData("/speech on", "local", "Usage")]
    [InlineData("/speech off", "live", "Off")]
    [InlineData("/speech nonsense", "live", "Usage")]
    [InlineData("/speech local", "live", "Local")]
    [InlineData("/speech Realtime", "live", "Realtime")]
    [InlineData("/speech setup", "live", "Setup")]
    [InlineData("/speech dictate", "live", "Dictate")]
    [InlineData("/speech dictate auto", "live", "Dictate")]
    [InlineData("/speech Dictate vol 7", "live", "Dictate")]
    [InlineData("/speech model", "live", "Model")]
    [InlineData("/speech model gpt-realtime-2.1", "live", "Model")]
    public void Parse_MapsArguments(string line, string mode, string expected)
    {
        Assert.Equal(expected, SpeechCommand.Parse(line, mode).ToString());
    }

    [Theory]
    [InlineData("/speech", true)]
    [InlineData("/speech live", true)]
    [InlineData("/SPEECH off", true)]
    [InlineData("/speechx", false)]
    [InlineData("speech", false)]
    public void Matches_OnlyTheCommand(string line, bool expected) => Assert.Equal(expected, SpeechCommand.Matches(line));
}
