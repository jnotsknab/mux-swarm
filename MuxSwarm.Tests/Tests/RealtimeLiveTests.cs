using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Speech;
using MuxSwarm.Engine.Voice;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Live end-to-end check of /speech live against a real realtime endpoint (opt-in: MUX_SPEECH_LIVE=1; endpoint
/// MUX_SPEECH_ENDPOINT, default the local sidecar; key env MUX_SPEECH_KEY_ENV, default MUX_CLIPROXY_KEY; model
/// MUX_SPEECH_MODEL, default gpt-realtime-2.1). A first session speaks a fixed question; that audio is then fed as
/// the microphone into a LiveSpeechSession, which must call ask_agent, take the scripted answer and speak it back.
/// </summary>
public class RealtimeLiveTests
{
    private static bool Enabled => Environment.GetEnvironmentVariable("MUX_SPEECH_LIVE") == "1";
    private static string Env(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    private sealed class Agent : ILiveAgent
    {
        public bool Busy => false;
        public ConcurrentQueue<string> Requests { get; } = new();
        public string? Submit(string request) { Requests.Enqueue(request); return null; }
        public void Steer(string request) => Requests.Enqueue(request);
        public string? RunCommand(string line) => null;
        public event Action<string, string, string>? Answered;
        public void Answer(string goal, string text) => Answered?.Invoke(goal, text, "ok");
    }

    private sealed class Speaker : IAudioOut
    {
        public long Bytes;
        public void Write(string? itemId, byte[] pcm) { Interlocked.Add(ref Bytes, pcm.Length); CurrentItemId = itemId; }
        public void Clear() { }
        public string? CurrentItemId { get; private set; }
        public int PlayedMs => 0;
        public bool IsPlaying(int tailMs = 0) => false;   // never gate the mic: the "user" audio is a recording
    }

    private static RealtimeTarget Target() => RealtimeSession.ResolveTarget(
        new SpeechConfig { Model = Env("MUX_SPEECH_MODEL", "gpt-realtime-2.1") },
        [new ProviderConfig { Name = "live", Enabled = true, Endpoint = Env("MUX_SPEECH_ENDPOINT", "http://127.0.0.1:49317/v1"),
            ApiKeyEnvVar = Env("MUX_SPEECH_KEY_ENV", "MUX_CLIPROXY_KEY") }], null);

    /// <summary>Have the realtime model say <paramref name="text"/> and return the PCM16 24 kHz audio.</summary>
    private static async Task<byte[]> SpeakAsync(string text, CancellationToken ct)
    {
        await using var rt = await RealtimeSession.ConnectAsync(Target(), ct);
        var session = new JsonObject
        {
            ["type"] = "realtime",
            ["instructions"] = "You are a text-to-speech reader. Say exactly the user's text, word for word, and nothing else.",
            ["output_modalities"] = new JsonArray("audio"),
            ["audio"] = new JsonObject
            {
                ["input"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "audio/pcm", ["rate"] = 24000 }, ["turn_detection"] = null },
                ["output"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "audio/pcm", ["rate"] = 24000 } },
            },
        };
        await rt.SendAsync(new JsonObject { ["type"] = "session.update", ["session"] = session }.ToJsonString(), ct);
        await rt.SendAsync(RealtimeProtocol.UserText(text), ct);
        await rt.SendAsync(RealtimeProtocol.ResponseCreate(), ct);
        using var pcm = new MemoryStream();
        await foreach (var ev in rt.ReadEventsAsync(ct))
        {
            if (ev.Audio is { Length: > 0 }) pcm.Write(ev.Audio);
            if (ev.Type == "error") throw new Exception("provider error: " + ev.ErrorMessage);
            if (ev.Type == "response.done") break;
        }
        return pcm.ToArray();
    }

    [Fact]
    public async Task SpokenRequest_ReachesTheAgent_AndTheAnswerIsSpoken()
    {
        if (!Enabled) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var question = await SpeakAsync("Please ask the agent how many files are in my project folder.", cts.Token);
        Assert.True(question.Length > 24000 * 2, $"question audio too short ({question.Length} bytes)");

        var agent = new Agent();
        var speaker = new Speaker();
        var notices = new ConcurrentQueue<string>();
        var rt = await RealtimeSession.ConnectAsync(Target(), cts.Token);
        await using var live = new LiveSpeechSession(new RealtimeBackend(rt), speaker, agent, duplex: false, n => notices.Enqueue(n), options: new SpeechConfig { ConfirmBeforeSend = false });
        var run = live.RunAsync("CodeAgent", null, cts.Token);
        await Task.Delay(500, cts.Token);

        // Feed the recorded question as the mic at real-time pace, then 1.5 s of silence so server VAD ends the turn.
        const int chunk = 24000 * 2 / 10;   // 100 ms
        var all = question.Concat(new byte[24000 * 2 * 3 / 2]).ToArray();
        for (int off = 0; off < all.Length; off += chunk)
        {
            int n = Math.Min(chunk, all.Length - off);
            live.OnMicPcm(all[off..(off + n)], n);
            await Task.Delay(100, cts.Token);
        }

        var end = DateTime.UtcNow.AddSeconds(40);
        while (agent.Requests.IsEmpty && DateTime.UtcNow < end) await Task.Delay(100, cts.Token);
        Assert.False(agent.Requests.IsEmpty, "the voice model never called ask_agent; notices: " + string.Join(" | ", notices));
        string request = agent.Requests.First();
        Assert.Contains("file", request, StringComparison.OrdinalIgnoreCase);

        long before = Interlocked.Read(ref speaker.Bytes);
        agent.Answer(request, "There are exactly seven files in the project folder.");
        end = DateTime.UtcNow.AddSeconds(40);
        while (!notices.Any(n => n.StartsWith("[speech] Mux:")
                   && n.Contains("seven", StringComparison.OrdinalIgnoreCase)) && DateTime.UtcNow < end)
            await Task.Delay(100, cts.Token);
        Assert.True(Interlocked.Read(ref speaker.Bytes) > before, "no spoken reply after the answer");
        Assert.Contains(notices, n => n.StartsWith("[speech] Mux:") && n.Contains("seven", StringComparison.OrdinalIgnoreCase));
        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "mux-speech-live-e2e.txt"),
            [$"request: {request}", $"question_bytes: {question.Length}", $"reply_bytes: {Interlocked.Read(ref speaker.Bytes)}", .. notices]);
        cts.Cancel();
        try { await run; } catch { }
    }
}
