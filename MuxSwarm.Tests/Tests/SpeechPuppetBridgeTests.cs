using System.Collections.Concurrent;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Puppet;
using MuxSwarm.Engine.Speech;
using MuxSwarm.Engine.Voice;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Live voice + Puppet end to end over a loopback realtime server and a fake desktop: Puppet's normal work never makes the
/// voice speak (no response.create), stuck does, the pause before a send is said at once, "stop" stops Puppet, and
/// /puppet offers live voice (local speech when no realtime model is set up).
/// </summary>
[Collection("ConsoleState")]   // VoiceBridge, PuppetVoice and PuppetCommand are process-wide
public sealed class SpeechPuppetBridgeTests : IAsyncLifetime
{
    private sealed class Agent : ILiveAgent
    {
        public bool Busy => false;
        public string? Submit(string request) => null;
        public void Steer(string request) { }
        public event Action<string, string, string>? Answered { add { } remove { } }
        public string? RunCommand(string line) => null;
    }

    private sealed class Speaker : IAudioOut
    {
        public void Write(string? itemId, byte[] pcm) { }
        public void Clear() { }
        public string? CurrentItemId => null;
        public int PlayedMs => 0;
        public volatile bool Playing;
        public bool IsPlaying(int tailMs = 0) => Playing;
    }

    private readonly Func<PuppetConfig, IPuppetHost>? _override = PuppetHosts.Override;
    private readonly Func<string, bool> _ask = PuppetCommand.Ask;
    private readonly Action<AppConfig> _save = PuppetCommand.Save;
    private readonly Func<bool> _human = PuppetCommand.HumanPresent;
    private readonly Func<string, bool> _bridgeAsk = SpeechPuppetBridge.Ask;
    private readonly Action<string> _runSpeech = SpeechPuppetBridge.RunSpeech;
    private readonly Func<AppConfig, string?>? _offer = PuppetVoice.Offer;
    private readonly FakePuppetHost _host = new();
    private FakeRealtimeServer _srv = null!;
    private LiveSpeechSession _live = null!;
    private readonly Speaker _speaker = new();
    private Task _run = Task.CompletedTask;
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(30));
    private readonly ConcurrentQueue<string> _notices = new();
    private readonly AppConfig _cfg = new() { Puppet = { Consented = true } };

    public async Task InitializeAsync()
    {
        PuppetHosts.Override = _ => _host;
        PuppetCommand.Ask = _ => true;
        PuppetCommand.Save = _ => { };
        PuppetCommand.HumanPresent = () => true;
        PuppetCommand.ResetVoiceOffer();
        VoiceBridge.Reset();
        _srv = await FakeRealtimeServer.StartAsync();
        var rt = await RealtimeSession.ConnectAsync(
            new RealtimeTarget("Fake", RealtimeProtocol.BuildSocketUri(_srv.Endpoint, "m"), null, new Dictionary<string, string>()), CancellationToken.None);
        _live = new LiveSpeechSession(new RealtimeBackend(rt), _speaker, new Agent(), duplex: false, _notices.Enqueue, options: new SpeechConfig());
        _run = _live.RunAsync("CodeAgent", null, _cts.Token);
        _srv.Expect("session.update");
        PuppetCommand.Run("/puppet", _cfg);
    }

    public async Task DisposeAsync()
    {
        PuppetCommand.Stop("test end");
        _cts.Cancel();
        try { await _run.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        await _live.DisposeAsync();
        await _srv.DisposeAsync();
        PuppetHosts.Override = _override;
        PuppetCommand.Ask = _ask;
        PuppetCommand.Save = _save;
        PuppetCommand.HumanPresent = _human;
        SpeechPuppetBridge.Ask = _bridgeAsk;
        SpeechPuppetBridge.RunSpeech = _runSpeech;
        PuppetVoice.Offer = _offer;
        PuppetCommand.ResetVoiceOffer();
        VoiceBridge.Reset();
    }

    private static PuppetAction Click(int x, int y, string? reason = null) => new(PuppetActionKind.Click) { X = x, Y = y, Reason = reason };

    [Fact]
    public void Attached_WhileVoiceRuns_DetachedAfter()
    {
        Assert.NotNull(PuppetVoice.Listener);
        Assert.Contains("# Computer use", LiveSpeechSession.Instructions("CodeAgent"));
    }

    [Fact]
    public void BatchOfNormalActions_ProducesNoSpeech()
    {
        var s = PuppetCommand.Session!;
        s.Sleep = _ => { };
        s.Capture();
        for (int i = 0; i < 3; i++)
            Assert.All(s.ActBatch([Click(100, 100, "File menu"), new(PuppetActionKind.Type) { Text = "notes" }, new(PuppetActionKind.Keypress) { Keys = "ctrl+s" }]).Steps,
                st => Assert.True(st.Done, st.Message));
        // The voice model learns what happened (context items)...
        for (int i = 0; i < 3; i++) Assert.Contains("Puppet (computer use) did 3 of 3", _srv.Expect("conversation.item.create"));
        // ...and is never made to speak about it.
        Assert.Throws<TimeoutException>(() => _srv.Expect("response.create", 700));
        Assert.DoesNotContain(_notices, n => n.Contains("Sending") || n.Contains("Deleting"));
    }

    [Fact]
    public void Stuck_IsSpoken()
    {
        var s = PuppetCommand.Session!;
        s.Sleep = _ => { };
        s.Capture();
        for (int i = 0; i < PuppetVoice.StuckAfter; i++) s.ActBatch([Click(9000, 9000, "a button")]);
        string? stuck = null;
        for (int i = 0; i < 10 && stuck is null; i++)
        {
            var m = _srv.Expect("conversation.item.create", 3000);
            if (m.Contains("seems stuck")) stuck = m;
        }
        Assert.NotNull(stuck);
        _srv.Expect("response.create", 3000);
    }

    [Fact]
    public void SendPause_IsSpokenAtOnce_AndStopWordCancelsTheSend()
    {
        var s = PuppetCommand.Session!;
        s.Sleep = _ => { };
        s.Capture();
        var batch = Task.Run(() => s.ActBatch([Click(10, 10, "Send button")]));
        // The pause is announced right away (a reply is requested with exactly that line)...
        string? said = null;
        for (int i = 0; i < 10 && said is null; i++)
        {
            var m = _srv.Expect("conversation.item.create", 3000);
            if (m.Contains("Sending in 3 seconds")) said = m;
        }
        Assert.NotNull(said);
        _srv.Expect("response.create", 3000);
        // ...and saying "stop" during it stops Puppet before the click.
        _srv.SendAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"u1","transcript":"Stop!"}""").Wait();
        Assert.True(batch.Wait(TimeSpan.FromSeconds(5)), "the pause did not end on stop");
        Assert.False(batch.Result.Steps[0].Done);
        Assert.Empty(_host.Performed);
        Assert.False(PuppetCommand.IsActive);
    }

    /// <summary>Starts a send and waits until the voice was asked to announce it.</summary>
    private Task<PuppetBatchResult> AnnouncedSend(PuppetSession s)
    {
        s.Sleep = _ => { };
        s.Capture();
        var batch = Task.Run(() => s.ActBatch([Click(10, 10, "Send button")]));
        while (!_srv.Expect("conversation.item.create", 3000).Contains("Sending in 3 seconds")) { }
        _srv.Expect("response.create", 3000);
        return batch;
    }

    [Fact]
    public async Task SendPause_StartsAfterTheLineWasHeard_SoStopWorksWithAHalfDuplexMic()
    {
        // The terminal mic is muted while Mux speaks: a countdown that runs meanwhile leaves no time to say "stop".
        var s = PuppetCommand.Session!;
        s.Pause = (_, stop) => { try { return !stop.WaitHandle.WaitOne(2000); } catch (ObjectDisposedException) { return false; } };
        var batch = AnnouncedSend(s);
        _speaker.Playing = true;
        await _srv.SendAsync("""{"type":"response.created","response":{"id":"r1"}}""");
        await Task.Delay(2600);                       // longer than the whole pause
        Assert.Empty(_host.Performed);
        await _srv.SendAsync("""{"type":"response.done","response":{"id":"r1","status":"completed"}}""");
        _speaker.Playing = false;                     // the line ends; only now can the user be heard
        await _srv.SendAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"u1","transcript":"Stop."}""");
        Assert.False((await batch.WaitAsync(TimeSpan.FromSeconds(10))).Steps[0].Done);
        Assert.Empty(_host.Performed);
    }

    [Fact]
    public async Task SendPause_UserStillTalkingAtTheEnd_WaitsForTheirWords()
    {
        // "Stop" said in the last moment: its transcript arrives after the countdown, and must still win.
        var s = PuppetCommand.Session!;
        using var ended = new ManualResetEventSlim();
        s.Pause = (_, _) =>
        {
            _srv.SendAsync("""{"type":"input_audio_buffer.speech_started","item_id":"u1"}""").Wait();
            Thread.Sleep(300);
            ended.Set();
            return true;
        };
        var batch = AnnouncedSend(s);
        await _srv.SendAsync("""{"type":"response.created","response":{"id":"r1"}}""");
        await _srv.SendAsync("""{"type":"response.done","response":{"id":"r1","status":"completed"}}""");
        Assert.True(ended.Wait(TimeSpan.FromSeconds(10)));
        await _srv.SendAsync("""{"type":"input_audio_buffer.speech_stopped","item_id":"u1"}""");
        await Task.Delay(300);                        // transcription takes a moment
        await _srv.SendAsync("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"u1","transcript":"Stop."}""");
        Assert.False((await batch.WaitAsync(TimeSpan.FromSeconds(10))).Steps[0].Done);
        Assert.Empty(_host.Performed);
    }

    [Fact]
    public void Offer_RealtimeReady_StartsSpeechLive_Else_RecommendsLocal()
    {
        string? asked = null, ran = null;
        SpeechPuppetBridge.Ask = q => { asked = q; return true; };
        SpeechPuppetBridge.RunSpeech = l => ran = l;
        PuppetVoice.Offer = SpeechPuppetBridge.Offer;

        // Local backend configured: live starts it.
        Assert.Null(SpeechPuppetBridge.Offer(new AppConfig { Speech = new SpeechConfig { Backend = "local" } }));
        Assert.Equal("/speech live", ran);
        Assert.Contains("Turn on live voice?", asked);
        Assert.DoesNotContain("recommends local", asked);

        // Realtime backend with nowhere to reach a realtime model: recommend local speech (guided setup).
        if (App.ActiveProvider is null)
        {
            Assert.Null(SpeechPuppetBridge.Offer(new AppConfig { Speech = new SpeechConfig { Model = "gpt-realtime-2.1" } }));
            Assert.Equal("/speech local", ran);
            Assert.Contains("recommends local speech", asked);
        }
        Assert.Null(SpeechPuppetBridge.Offer(new AppConfig { Speech = new SpeechConfig { Model = "" } }));
        Assert.Equal("/speech local", ran);

        Assert.Null(SpeechPuppetBridge.Offer(new AppConfig { Speech = new SpeechConfig { Endpoint = "http://127.0.0.1:1/v1" } }));
        Assert.Equal("/speech live", ran);

        Assert.True(SpeechPuppetBridge.HasRealtimeModel(new SpeechConfig { Provider = "p" }));
        Assert.False(SpeechPuppetBridge.HasRealtimeModel(new SpeechConfig { Model = "" }));

        SpeechPuppetBridge.Ask = _ => false;
        ran = null;
        Assert.Contains("not started", SpeechPuppetBridge.Offer(new AppConfig { Speech = new SpeechConfig { Backend = "local" } }));
        Assert.Null(ran);
    }

    [Fact]
    public void Offer_DismissedWithoutAnAnswer_DoesNotTurnTheMicOn()
    {
        // Esc and an empty answer both take the prompt's default: opening the microphone needs an explicit yes.
        bool stdio = MuxConsole.StdioMode; var input = MuxConsole.InputOverride;
        try
        {
            MuxConsole.StdioMode = true;
            MuxConsole.InputOverride = new StringReader("\n");
            Assert.False(_bridgeAsk("Turn on live voice?"));
        }
        finally { MuxConsole.StdioMode = stdio; MuxConsole.InputOverride = input; }
    }

    [Fact]
    public void Offer_IsInstalledByDefault()
    {
        Assert.NotNull(PuppetVoice.Offer);
    }
}
