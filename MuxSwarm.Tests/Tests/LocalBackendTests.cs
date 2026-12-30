using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine.Speech;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// The local voice pipeline: VAD cuts utterances, speech-to-text, a narrator chat model that speaks and calls the voice
/// tools, text-to-speech per sentence, barge-in. Everything scripted in-process (no servers, no models).
/// </summary>
public sealed class LocalBackendTests
{
    private sealed class FakeStt(string text) : ISpeechToText
    {
        public int Calls;
        public Task<string> TranscribeAsync(byte[] pcm, int sampleRate, CancellationToken ct) { Interlocked.Increment(ref Calls); return Task.FromResult(text); }
    }

    private sealed class FakeTts : ITextToSpeech
    {
        public readonly ConcurrentQueue<string> Spoken = new();
        public int DelayMs;
        public async Task<byte[]> SynthesizeAsync(string text, CancellationToken ct)
        {
            if (DelayMs > 0) await Task.Delay(DelayMs, ct);
            Spoken.Enqueue(text);
            return new byte[480];
        }
    }

    /// <summary>Narrator that replies from a script: each call takes the next step (text chunks and/or tool calls).</summary>
    private sealed class ScriptedNarrator(params Func<IList<ChatMessage>, IEnumerable<ChatResponseUpdate>>[] steps) : IChatClient
    {
        private int _i;
        public ChatOptions? Options;
        public readonly List<List<ChatMessage>> Seen = new();
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default) => throw new NotSupportedException();
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var list = messages.ToList();
            Options = options;
            lock (Seen) Seen.Add(list);
            var step = steps[Math.Min(_i++, steps.Length - 1)];
            foreach (var u in step(list)) { ct.ThrowIfCancellationRequested(); await Task.Yield(); yield return u; }
        }
        public object? GetService(Type t, object? k = null) => null;
        public void Dispose() { }
    }

    private static ChatResponseUpdate Text(string t) => new(ChatRole.Assistant, t);
    private static ChatResponseUpdate Call(string id, string name, string arg, string val) =>
        new(ChatRole.Assistant, [new FunctionCallContent(id, name, new Dictionary<string, object?> { [arg] = val })]);

    private static byte[] Tone(int ms, short amp = 8000)
    {
        var b = new byte[24 * ms * 2];
        for (int i = 0; i < b.Length / 2; i++) { short s = (short)(i % 20 < 10 ? amp : -amp); b[2 * i] = (byte)s; b[2 * i + 1] = (byte)(s >> 8); }
        return b;
    }

    private static async Task<List<SpeechEvent>> Collect(LocalBackend b, Func<List<SpeechEvent>, bool> until, int ms = 5000)
    {
        var got = new List<SpeechEvent>();
        using var cts = new CancellationTokenSource(ms);
        try { await foreach (var e in b.ReadEventsAsync(cts.Token)) { got.Add(e); if (until(got)) break; } }
        catch (OperationCanceledException) { throw new TimeoutException("events: " + string.Join(", ", got.Select(g => g.Kind))); }
        return got;
    }

    [Fact]
    public async Task Utterance_IsTranscribed_NarratorSpeaksSentenceBySentence()
    {
        var stt = new FakeStt("what time is it");
        var tts = new FakeTts();
        var narrator = new ScriptedNarrator(_ => [Text("It is noon."), Text(" Anything"), Text(" else?")]);
        await using var b = new LocalBackend(stt, tts, narrator, new LocalSpeechConfig { EndOfTurnMs = 200 });
        await b.StartAsync("be the voice", null, CancellationToken.None);

        await b.SendAudioAsync(Tone(600), CancellationToken.None);
        await b.SendAudioAsync(new byte[24 * 400 * 2], CancellationToken.None);   // silence ends the turn

        var ev = await Collect(b, g => g.Any(e => e.Kind == SpeechEventKind.ReplyTranscript));
        Assert.Equal(SpeechEventKind.SpeechStarted, ev[0].Kind);
        Assert.Contains(ev, e => e.Kind == SpeechEventKind.SpeechStopped);
        Assert.Contains(ev, e => e.Kind == SpeechEventKind.UserTranscript && e.Text == "what time is it");
        Assert.Equal(2, ev.Count(e => e.Kind == SpeechEventKind.AudioDelta));
        Assert.Equal(["It is noon.", "Anything else?"], tts.Spoken.ToArray());
        Assert.Equal(1, stt.Calls);
        // The narrator got the voice instructions plus its own note, and the user's words.
        Assert.Contains(LocalBackend.NarratorNote, narrator.Seen[0][0].Text);
        Assert.Equal(ReasoningEffort.None, narrator.Options!.Reasoning!.Effort);   // no thinking before speaking
        Assert.Equal("what time is it", narrator.Seen[0].Last().Text);
    }

    [Fact]
    public async Task NarratorToolCall_IsSurfaced_AndItsResultLetsTheNarratorSpeak()
    {
        var tts = new FakeTts();
        var narrator = new ScriptedNarrator(
            _ => [Text("On it."), Call("c1", "ask_agent", "request", "list files")],
            msgs => [Text(msgs.Last().Contents.OfType<FunctionResultContent>().Single().Result + " Done.")]);
        await using var b = new LocalBackend(new FakeStt("list files"), tts, narrator, new LocalSpeechConfig { EndOfTurnMs = 200 });
        await b.StartAsync("i", null, CancellationToken.None);
        await b.SendAudioAsync(Tone(400), CancellationToken.None);
        await b.SendAudioAsync(new byte[24 * 400 * 2], CancellationToken.None);

        var ev = await Collect(b, g => g.Any(e => e.Kind == SpeechEventKind.ToolCall));
        var call = ev.Single(e => e.Kind == SpeechEventKind.ToolCall);
        Assert.Equal("ask_agent", call.Name);
        Assert.Contains("list files", call.Arguments);

        await b.ToolResultAsync("c1", "Three files.", CancellationToken.None);
        await Collect(b, g => g.Any(e => e.Kind == SpeechEventKind.ReplyTranscript && e.Text!.Contains("Three files")));
        Assert.Equal(["On it.", "Three files.", "Done."], tts.Spoken.ToArray());   // sentence by sentence
    }

    [Fact]
    public async Task BargeIn_StopsTheReply_AndRemembersWhereItWasCut()
    {
        var tts = new FakeTts { DelayMs = 300 };
        var narrator = new ScriptedNarrator(
            _ => [Text("First sentence here. "), Text("Second sentence here. "), Text("Third sentence here.")],
            _ => [Text("Sure.")]);
        await using var b = new LocalBackend(new FakeStt("talk"), tts, narrator, new LocalSpeechConfig { EndOfTurnMs = 200 });
        await b.StartAsync("i", null, CancellationToken.None);
        await b.SendAudioAsync(Tone(400), CancellationToken.None);
        await b.SendAudioAsync(new byte[24 * 400 * 2], CancellationToken.None);
        await Collect(b, g => g.Any(e => e.Kind == SpeechEventKind.AudioDelta));
        await b.InterruptAsync(null, 0, CancellationToken.None);
        await Task.Delay(500);
        Assert.True(tts.Spoken.Count < 3, "speech should stop at barge-in");

        await b.NotifyAsync("ping", CancellationToken.None);   // the next response sees the cut reply in its history
        await Collect(b, g => g.Any(e => e.Kind == SpeechEventKind.ReplyTranscript && e.Text == "Sure."));
        Assert.Contains(narrator.Seen[1], m => m.Role == ChatRole.Assistant && m.Text.Contains("[interrupted]"));
    }

    /// <summary>
    /// Throws like a strict provider (Anthropic via an OpenAI-compatible proxy): every assistant tool call must be answered
    /// by a tool result before any other message, and every tool result must answer a known call.
    /// </summary>
    private static void AssertProviderValid(IList<ChatMessage> msgs)
    {
        var open = new List<string>();
        var known = new HashSet<string>();
        foreach (var m in msgs)
        {
            if (m.Role == ChatRole.Tool)
            {
                foreach (var r in m.Contents.OfType<FunctionResultContent>())
                {
                    if (!known.Contains(r.CallId)) throw new InvalidOperationException($"tool_result {r.CallId} answers no tool_use");
                    open.Remove(r.CallId);
                }
                continue;
            }
            if (open.Count > 0)
                throw new InvalidOperationException($"'tool_use' ids were found without 'tool_result' blocks immediately after: {string.Join(",", open)}");
            foreach (var c in m.Contents.OfType<FunctionCallContent>()) { open.Add(c.CallId); known.Add(c.CallId); }
        }
    }

    [Fact]
    public async Task UserSpeaksWhileACallRuns_HistoryStaysValid_AndTheLateResultIsSpoken()
    {
        var tts = new FakeTts();
        var narrator = new ScriptedNarrator(
            m => { AssertProviderValid(m); return [Text("On it."), Call("c1", "ask_agent", "request", "run the tests")]; },
            m => { AssertProviderValid(m); return [Text("Yes, the agent is still running your tests.")]; },
            m => { AssertProviderValid(m); return [Text("The tests passed.")]; });
        await using var b = new LocalBackend(new FakeStt("run the tests"), tts, narrator, new LocalSpeechConfig { EndOfTurnMs = 200 });
        await b.StartAsync("i", null, CancellationToken.None);
        await b.SendAudioAsync(Tone(400), CancellationToken.None);
        await b.SendAudioAsync(new byte[24 * 400 * 2], CancellationToken.None);
        await Collect(b, g => g.Any(e => e.Kind == SpeechEventKind.ToolCall));

        // The agent is still working (no result for c1) and the user asks something else.
        await b.NotifyAsync("is there an agent working right now?", CancellationToken.None);
        await Collect(b, g => g.Any(e => e.Kind == SpeechEventKind.ReplyTranscript && e.Text!.Contains("still running")));
        var second = narrator.Seen[1];
        Assert.Contains(second, m => m.Contents.OfType<FunctionResultContent>().Any(r => r.CallId == "c1" && (string?)r.Result == LocalBackend.StillWorking));

        // The real result arrives later: spoken as an update, and the history is still one a strict provider accepts.
        await b.ToolResultAsync("c1", "All 12 tests passed.", CancellationToken.None);
        await Collect(b, g => g.Any(e => e.Kind == SpeechEventKind.ReplyTranscript && e.Text == "The tests passed."));
        var third = narrator.Seen[2];
        Assert.Contains("All 12 tests passed.", third.Last().Text);
        Assert.Equal(ChatRole.User, third.Last().Role);
        Assert.Single(third.SelectMany(m => m.Contents.OfType<FunctionResultContent>()), r => r.CallId == "c1");   // answered exactly once
    }

    [Fact]
    public async Task InstantToolBesideAskAgent_IsSpokenAtOnce_NotAfterTheAgent()
    {
        // "what's it doing, and also run the tests": mux_status answers at once, ask_agent takes minutes.
        var narrator = new ScriptedNarrator(
            m => { AssertProviderValid(m); return [Call("s1", "mux_status", "detail", "brief"), Call("a1", "ask_agent", "request", "run the tests")]; },
            m => { AssertProviderValid(m); return [Text("Idle right now; I asked the agent to run the tests.")]; },
            m => { AssertProviderValid(m); return [Text("The tests passed.")]; });
        await using var b = new LocalBackend(new FakeStt("status and run the tests"), new FakeTts(), narrator, new LocalSpeechConfig { EndOfTurnMs = 200 });
        await b.StartAsync("i", null, CancellationToken.None);
        await b.SendAudioAsync(Tone(400), CancellationToken.None);
        await b.SendAudioAsync(new byte[24 * 400 * 2], CancellationToken.None);
        await Collect(b, g => g.Count(e => e.Kind == SpeechEventKind.ToolCall) >= 2);

        await b.ToolResultAsync("s1", "Agent: MuxAgent. Idle.", CancellationToken.None);   // ask_agent still running
        await Collect(b, g => g.Any(e => e.Kind == SpeechEventKind.ReplyTranscript && e.Text!.Contains("Idle right now")));
        Assert.Contains(narrator.Seen[1], m => m.Contents.OfType<FunctionResultContent>().Any(r => r.CallId == "a1" && (string?)r.Result == LocalBackend.StillWorking));

        await b.ToolResultAsync("a1", "All tests passed.", CancellationToken.None);
        await Collect(b, g => g.Any(e => e.Kind == SpeechEventKind.ReplyTranscript && e.Text == "The tests passed."));
    }

    [Fact]
    public async Task ShortNoise_EndsTheTurn_WithoutTranscribing()
    {
        var stt = new FakeStt("x");
        await using var b = new LocalBackend(stt, new FakeTts(), new ScriptedNarrator(_ => []), new LocalSpeechConfig { EndOfTurnMs = 200 });
        await b.StartAsync("i", null, CancellationToken.None);
        await b.SendAudioAsync(Tone(160), CancellationToken.None);     // above the 120 ms start, below the 250 ms minimum
        await b.SendAudioAsync(new byte[24 * 400 * 2], CancellationToken.None);
        await Collect(b, g => g.Any(e => e.Kind == SpeechEventKind.SpeechStopped));
        await Task.Delay(200);
        Assert.Equal(0, stt.Calls);
    }

    [Theory]
    [InlineData("Hello there. How are", new[] { "Hello there." }, "How are")]
    [InlineData("Version 3.5 is out! Yes", new[] { "Version 3.5 is out!" }, "Yes")]
    [InlineData("no end mark yet", new string[0], "no end mark yet")]
    public void TakeSentences_SplitsOnSentenceEnds(string input, string[] expected, string rest)
    {
        var sb = new StringBuilder(input);
        Assert.Equal(expected, LocalBackend.TakeSentences(sb));
        Assert.Equal(rest, sb.ToString().Trim());
    }

    [Theory]
    [InlineData("[BLANK_AUDIO]", true)]
    [InlineData("(music)", true)]
    [InlineData(" . ", true)]
    [InlineData("hi", false)]
    public void IsNoise(string t, bool noise) => Assert.Equal(noise, LocalBackend.IsNoise(t));

    [Fact]
    public void Narrator_GetsEveryVoiceTool()
    {
        var names = LocalBackend.ToolDeclarations().Select(t => t.Name).ToList();
        Assert.Equal(["ask_agent", "mux_status", "answer_prompt", "steer", "stop", "run_command", "panel_keys", "wait_for_user"], names);
    }

    [Fact]
    public void Wav_And_StripWavHeader_RoundTrip()
    {
        var pcm = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        var wav = EndpointSpeechToText.Wav(pcm, 24000);
        Assert.Equal(44 + pcm.Length, wav.Length);
        Assert.Equal(pcm, EndpointTextToSpeech.StripWavHeader(wav));
        Assert.Equal(pcm, EndpointTextToSpeech.StripWavHeader(pcm));   // raw PCM untouched
    }

    [Fact]
    public void OpenLocal_NamesWhatIsMissing()
    {
        var ex = Assert.Throws<RealtimeConnectException>(() => SpeechCommand.OpenLocal(new SpeechConfig { Backend = "local" }));
        Assert.Contains("sttEndpoint", ex.Message);
        Assert.Contains("ttsEndpoint", ex.Message);
    }
}
