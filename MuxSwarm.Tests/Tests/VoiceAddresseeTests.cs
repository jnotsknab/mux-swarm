using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine.Speech;
using MuxSwarm.Engine.Voice;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Speech not meant for the voice (side talk, thinking aloud, background audio): the model calls <c>wait_for_user</c>
/// and stays silent. On the realtime path the result goes back without <c>response.create</c>; on the local path the
/// narrator is not asked again, so nothing is spoken.
/// </summary>
[Collection("ConsoleState")]   // the session subscribes to the process-wide VoiceBridge
public class VoiceAddresseeTests
{
    private sealed class Agent : ILiveAgent
    {
        public bool Busy => false;
        public ConcurrentQueue<string> Submitted { get; } = new();
        public string? Submit(string request) { Submitted.Enqueue(request); return null; }
        public void Steer(string request) { }
        public event Action<string, string, string>? Answered { add { } remove { } }
        public string? RunCommand(string line) => null;
    }

    private sealed class Speaker : IAudioOut
    {
        public int Writes;
        public void Write(string? itemId, byte[] pcm) => Interlocked.Increment(ref Writes);
        public void Clear() { }
        public string? CurrentItemId => null;
        public int PlayedMs => 0;
        public bool IsPlaying(int tailMs = 0) => false;
    }

    private static async Task Until(Func<bool> cond, int ms = 5000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!cond()) { if (DateTime.UtcNow > end) throw new TimeoutException("condition not met"); await Task.Delay(20); }
    }

    [Fact]
    public void Tools_And_Instructions_OfferTheSilentPath()
    {
        Assert.Contains(RealtimeProtocol.Tools(), t => t!["name"]!.GetValue<string>() == RealtimeProtocol.WaitTool);
        var wait = RealtimeProtocol.Tools().Single(t => t!["name"]!.GetValue<string>() == RealtimeProtocol.WaitTool)!;
        Assert.Contains("not addressed to you", wait["description"]!.GetValue<string>());
        var text = LiveSpeechSession.Instructions("CodeAgent");
        Assert.Contains("call wait_for_user and say nothing", text);
        Assert.Contains("When unsure whether it was meant for you, stay silent", text);
        Assert.Contains("wait_for_user", LocalBackend.NarratorNote);
        Assert.Contains(LocalBackend.ToolDeclarations(), t => t.Name == RealtimeProtocol.WaitTool);
    }

    [Fact]
    public async Task Realtime_WaitForUser_ReturnsTheResult_WithoutAResponse()
    {
        await using var srv = await FakeRealtimeServer.StartAsync();
        var rt = await RealtimeSession.ConnectAsync(
            new RealtimeTarget("Fake", RealtimeProtocol.BuildSocketUri(srv.Endpoint, "m"), null, new Dictionary<string, string>()), CancellationToken.None);
        var agent = new Agent();
        var notices = new ConcurrentQueue<string>();
        await using var live = new LiveSpeechSession(new RealtimeBackend(rt), new Speaker(), agent, true, notices.Enqueue,
            options: new SpeechConfig { ConfirmBeforeSend = false });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = live.RunAsync("CodeAgent", null, cts.Token);
        srv.Expect("session.update");

        await srv.SendAsync(JsonSerializer.Serialize(new { type = "response.function_call_arguments.done", call_id = "w1", name = "wait_for_user", arguments = "{}" }));
        var output = srv.Expect("conversation.item.create");
        Assert.Contains("\"call_id\":\"w1\"", output);
        Assert.Throws<TimeoutException>(() => srv.Expect("response.create", 500));   // no forced reply: silence
        Assert.Empty(agent.Submitted);
        Assert.DoesNotContain(notices, n => n.Contains("Unknown tool") || n.Contains("failed"));

        cts.Cancel();
        try { await run; } catch { }
    }

    /// <summary>Narrator that replies from a script, one step per call.</summary>
    private sealed class ScriptedNarrator(params Func<IList<ChatMessage>, IEnumerable<ChatResponseUpdate>>[] steps) : IChatClient
    {
        private int _i;
        public int Calls => _i;
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default) => throw new NotSupportedException();
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var list = messages.ToList();
            var step = steps[Math.Min(Interlocked.Increment(ref _i) - 1, steps.Length - 1)];
            foreach (var u in step(list)) { ct.ThrowIfCancellationRequested(); await Task.Yield(); yield return u; }
        }
        public object? GetService(Type t, object? k = null) => null;
        public void Dispose() { }
    }

    private sealed class FakeStt(string text) : ISpeechToText
    {
        public Task<string> TranscribeAsync(byte[] pcm, int sampleRate, CancellationToken ct) => Task.FromResult(text);
    }

    private sealed class FakeTts : ITextToSpeech
    {
        public readonly ConcurrentQueue<string> Spoken = new();
        public Task<byte[]> SynthesizeAsync(string text, CancellationToken ct) { Spoken.Enqueue(text); return Task.FromResult(new byte[480]); }
    }

    private static byte[] Tone(int ms, short amp = 8000)
    {
        var b = new byte[24 * ms * 2];
        for (int i = 0; i < b.Length / 2; i++) { short s = (short)(i % 20 < 10 ? amp : -amp); b[2 * i] = (byte)s; b[2 * i + 1] = (byte)(s >> 8); }
        return b;
    }

    [Fact]
    public async Task Local_NarratorWaitForUser_SpeaksNothing_AndIsNotAskedAgain()
    {
        var tts = new FakeTts();
        var narrator = new ScriptedNarrator(
            _ => [new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("w1", RealtimeProtocol.WaitTool, new Dictionary<string, object?>())])],
            _ => [new ChatResponseUpdate(ChatRole.Assistant, "This must never be said.")]);
        var backend = new LocalBackend(new FakeStt("hey can you pass me that"), tts, narrator, new LocalSpeechConfig { EndOfTurnMs = 200 });
        var speaker = new Speaker();
        var agent = new Agent();
        await using var live = new LiveSpeechSession(backend, speaker, agent, true, _ => { }, options: new SpeechConfig { ConfirmBeforeSend = false });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = live.RunAsync("CodeAgent", null, cts.Token);

        live.OnMicPcm(Tone(500), 24 * 500 * 2);
        live.OnMicPcm(new byte[24 * 400 * 2], 24 * 400 * 2);
        await Until(() => narrator.Calls >= 1);
        await Task.Delay(600);   // time for a forced follow-up reply, if one were made

        Assert.Equal(1, narrator.Calls);
        Assert.Empty(tts.Spoken);
        Assert.Equal(0, speaker.Writes);
        Assert.Empty(agent.Submitted);
        cts.Cancel();
        try { await run; } catch { }
    }
}
