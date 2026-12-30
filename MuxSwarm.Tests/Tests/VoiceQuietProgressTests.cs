using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine.Speech;
using MuxSwarm.Engine.Tui;
using MuxSwarm.Engine.Voice;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Quiet progress: work-in-progress notes update what the voice model knows without a forced reply; milestones (a
/// question on screen, a failure) are spoken, but never over the user or the voice itself.
/// </summary>
[Collection("ConsoleState")]   // VoiceBridge is process-wide
public class VoiceQuietProgressTests
{
    private sealed class Agent : ILiveAgent
    {
        public bool Busy => false;
        public string? Submit(string request) => null;
        public void Steer(string request) { }
        public event Action<string, string, string>? Answered;
        public void Answer(string goal, string text, string outcome) => Answered?.Invoke(goal, text, outcome);
        public string? RunCommand(string line) => null;
    }

    private sealed class Speaker : IAudioOut
    {
        public volatile bool Playing;
        public void Write(string? itemId, byte[] pcm) { }
        public void Clear() => Playing = false;
        public string? CurrentItemId => null;
        public int PlayedMs => 0;
        public bool IsPlaying(int tailMs = 0) => Playing;
    }

    private sealed class Rig : IAsyncDisposable
    {
        public FakeRealtimeServer Server = null!;
        public LiveSpeechSession Live = null!;
        public Agent Agent = new();
        public Speaker Speaker = new();
        private Task _run = Task.CompletedTask;
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(30));

        public static async Task<Rig> StartAsync(bool progress = true)
        {
            VoiceBridge.Reset();
            var r = new Rig { Server = await FakeRealtimeServer.StartAsync() };
            var rt = await RealtimeSession.ConnectAsync(
                new RealtimeTarget("Fake", RealtimeProtocol.BuildSocketUri(r.Server.Endpoint, "m"), null, new Dictionary<string, string>()), CancellationToken.None);
            r.Live = new LiveSpeechSession(new RealtimeBackend(rt), r.Speaker, r.Agent, true, _ => { }, options: new SpeechConfig { ProgressUpdates = progress });
            r._run = r.Live.RunAsync("CodeAgent", null, r._cts.Token);
            r.Server.Expect("session.update");
            return r;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { await _run.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            await Live.DisposeAsync();
            await Server.DisposeAsync();
            VoiceBridge.Reset();
        }
    }

    [Fact]
    public async Task Note_UpdatesContext_WithoutAReply()
    {
        await using var r = await Rig.StartAsync();
        VoiceBridge.Note("Opened the settings file.");
        Assert.Contains("Opened the settings file.", r.Server.Expect("conversation.item.create"));
        Assert.Throws<TimeoutException>(() => r.Server.Expect("response.create", 400));
    }

    [Fact]
    public async Task TypedTurnEnding_Ok_IsContextOnly_Failure_IsSpoken()
    {
        await using var r = await Rig.StartAsync();
        r.Agent.Answer("a typed goal", "All done.", "ok");
        Assert.Contains("All done.", r.Server.Expect("conversation.item.create"));
        Assert.Throws<TimeoutException>(() => r.Server.Expect("response.create", 400));

        r.Agent.Answer("another typed goal", "", "error");
        Assert.Contains("failed", r.Server.Expect("conversation.item.create"));
        r.Server.Expect("response.create");   // a failure is a milestone
    }

    [Fact]
    public async Task Milestone_WaitsUntilTheVoiceStopsSpeaking()
    {
        await using var r = await Rig.StartAsync();
        r.Speaker.Playing = true;
        VoiceBridge.QuestionOpened(PromptModalView.Kind.Select, "Deploy now?", ["Yes", "No"]);
        Assert.Throws<TimeoutException>(() => r.Server.Expect("conversation.item.create", 500));   // not over the reply
        r.Speaker.Playing = false;
        Assert.Contains("Deploy now?", r.Server.Expect("conversation.item.create", 3000));
        r.Server.Expect("response.create");
    }

    [Fact]
    public async Task Milestone_WaitsUntilTheUserStopsTalking()
    {
        await using var r = await Rig.StartAsync();
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_started"}""");
        await Task.Delay(200);
        VoiceBridge.QuestionOpened(PromptModalView.Kind.Select, "Continue?", ["Yes", "No"]);
        Assert.Throws<TimeoutException>(() => r.Server.Expect("conversation.item.create", 500));   // old code dropped it; now it waits
        await r.Server.SendAsync("""{"type":"input_audio_buffer.speech_stopped"}""");
        Assert.Contains("Continue?", r.Server.Expect("conversation.item.create", 3000));
        r.Server.Expect("response.create");
    }

    [Fact]
    public async Task Milestone_QuestionAnsweredWhileWaiting_IsNotSpoken()
    {
        await using var r = await Rig.StartAsync();
        r.Speaker.Playing = true;
        VoiceBridge.QuestionOpened(PromptModalView.Kind.Select, "Deploy now?", ["Yes", "No"]);
        await Task.Delay(300);
        VoiceBridge.QuestionClosed();            // the user answered it on screen while Mux was still talking
        r.Speaker.Playing = false;
        Assert.Throws<TimeoutException>(() => r.Server.Expect("conversation.item.create", 800));   // no stale announcement
    }

    [Fact]
    public async Task Milestone_ReplacedQuestion_OnlyTheCurrentOneIsSpoken()
    {
        await using var r = await Rig.StartAsync();
        r.Speaker.Playing = true;
        VoiceBridge.QuestionOpened(PromptModalView.Kind.Select, "First question?", ["a", "b"]);
        VoiceBridge.QuestionOpened(PromptModalView.Kind.Select, "Second question?", ["c", "d"]);
        await Task.Delay(200);
        r.Speaker.Playing = false;
        var said = r.Server.Expect("conversation.item.create", 3000);
        Assert.Contains("Second question?", said);
        Assert.Throws<TimeoutException>(() => r.Server.Expect("conversation.item.create", 600));
    }

    [Fact]
    public async Task Milestones_AreSpokenInTheOrderRaised()
    {
        await using var r = await Rig.StartAsync();
        r.Speaker.Playing = true;
        for (int i = 1; i <= 5; i++) VoiceBridge.Milestone($"milestone {i}");
        await Task.Delay(150);
        r.Speaker.Playing = false;
        for (int i = 1; i <= 5; i++)
        {
            Assert.Contains($"milestone {i}", r.Server.Expect("conversation.item.create", 3000));
            r.Server.Expect("response.create", 3000);
        }
    }

    [Fact]
    public async Task ProgressUpdatesOff_MilestonesAreContextOnly()
    {
        await using var r = await Rig.StartAsync(progress: false);
        VoiceBridge.QuestionOpened(PromptModalView.Kind.Select, "Ship it?", ["Yes", "No"]);
        Assert.Contains("Ship it?", r.Server.Expect("conversation.item.create"));
        Assert.Throws<TimeoutException>(() => r.Server.Expect("response.create", 400));
    }

    // ---------------------------------------------------------------- local narrator

    private sealed class Narrator : IChatClient
    {
        public readonly ConcurrentQueue<List<ChatMessage>> Seen = new();
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default) => throw new NotSupportedException();
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Seen.Enqueue(messages.ToList());
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Okay.");
        }
        public object? GetService(Type t, object? k = null) => null;
        public void Dispose() { }
    }

    private sealed class Tts : ITextToSpeech
    {
        public Task<byte[]> SynthesizeAsync(string text, CancellationToken ct) => Task.FromResult(new byte[480]);
    }

    private sealed class Stt : ISpeechToText
    {
        public Task<string> TranscribeAsync(byte[] pcm, int sampleRate, CancellationToken ct) => Task.FromResult("hello");
    }

    [Fact]
    public async Task Local_ContextNote_DoesNotWakeTheNarrator_ButRidesAlongNextTime()
    {
        var narrator = new Narrator();
        await using var b = new LocalBackend(new Stt(), new Tts(), narrator, new LocalSpeechConfig());
        await b.StartAsync("i", null, CancellationToken.None);
        await b.ContextAsync("Clicked Save.", CancellationToken.None);
        await Task.Delay(300);
        Assert.Empty(narrator.Seen);   // nothing spoken for a context note

        await b.NotifyAsync("A question is waiting.", CancellationToken.None);
        for (int i = 0; i < 100 && narrator.Seen.IsEmpty; i++) await Task.Delay(20);
        var msgs = narrator.Seen.Single();
        Assert.Contains(msgs, m => m.Text.Contains("Clicked Save."));
        Assert.Equal(RealtimeBackend.UpdatePrefix + "A question is waiting.", msgs.Last().Text);
    }
}
