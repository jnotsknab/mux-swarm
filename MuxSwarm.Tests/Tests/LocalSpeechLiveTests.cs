using System.Collections.Concurrent;
using System.Diagnostics;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Speech;
using MuxSwarm.Engine.Voice;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Live end-to-end check of the LOCAL voice pipeline (opt-in: MUX_SPEECH_LOCAL_LIVE=1). Needs an OpenAI-compatible speech
/// server (MUX_SPEECH_LOCAL_URL, e.g. speaches with a faster-whisper and a Kokoro model) and a narrator chat endpoint
/// (MUX_SPEECH_NARRATOR_URL + MUX_SPEECH_NARRATOR_MODEL, both required, e.g. a local llama-server). The TTS server speaks a question;
/// that audio is the microphone for a full LiveSpeechSession, which must hear it, have the narrator call ask_agent, take
/// the scripted answer and speak it back.
/// </summary>
[Collection("ConsoleState")]
public class LocalSpeechLiveTests
{
    private static string? Env(string n) => Environment.GetEnvironmentVariable(n) is { Length: > 0 } v ? v : null;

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
        public readonly Stopwatch FirstAudio = new();
        public void Write(string? itemId, byte[] pcm) { if (Bytes == 0) FirstAudio.Stop(); Interlocked.Add(ref Bytes, pcm.Length); CurrentItemId = itemId; }
        public void Clear() { }
        public string? CurrentItemId { get; private set; }
        public int PlayedMs => 0;
        public bool IsPlaying(int tailMs = 0) => false;
    }

    [Fact]
    public async Task Local_SpeechToNarratorToAgentToSpeech()
    {
        if (Env("MUX_SPEECH_LOCAL_LIVE") != "1" || Env("MUX_SPEECH_NARRATOR_MODEL") is not { } narratorModel) return;
        var url = new Uri(Env("MUX_SPEECH_LOCAL_URL") ?? "http://127.0.0.1:8010/v1");
        var cfg = new LocalSpeechConfig
        {
            SttEndpoint = url.ToString(), SttModel = Env("MUX_SPEECH_STT_MODEL") ?? "Systran/faster-distil-whisper-small.en",
            TtsEndpoint = url.ToString(), TtsModel = Env("MUX_SPEECH_TTS_MODEL") ?? "speaches-ai/Kokoro-82M-v1.0-ONNX", TtsVoice = "af_heart",
            NarratorEndpoint = Env("MUX_SPEECH_NARRATOR_URL") ?? "http://127.0.0.1:8080/v1",
            NarratorModel = narratorModel,
            EndOfTurnMs = 600, Language = "en",
        };
        var tts = new EndpointTextToSpeech(new HttpClient(), url, cfg.TtsModel, cfg.TtsVoice, null);
        var question = await tts.SynthesizeAsync("Hey Mux, how many files are in my sandbox folder?", CancellationToken.None);
        Assert.True(question.Length > 24000, "TTS produced no audio");

        var agent = new Agent();
        var speaker = new Speaker();
        var notices = new ConcurrentQueue<string>();
        var (backend, _) = (new LocalBackend(
            new EndpointSpeechToText(new HttpClient(), url, cfg.SttModel, null, cfg.Language), tts,
            SpeechCommand.NarratorClient(cfg), cfg), "local");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        await using var live = new LiveSpeechSession(backend, speaker, agent, duplex: true, n => notices.Enqueue(n), options: new SpeechConfig { ConfirmBeforeSend = false });
        var run = live.RunAsync("CodeAgent", null, cts.Token);

        // The question, then silence so the turn ends; fed in 100 ms chunks like a mic.
        var mic = question.Concat(new byte[24 * 1500 * 2]).ToArray();
        var sw = Stopwatch.StartNew();
        for (int o = 0; o < mic.Length; o += 4800) { live.OnMicPcm(mic[o..Math.Min(mic.Length, o + 4800)], Math.Min(4800, mic.Length - o)); await Task.Delay(20); }
        var endOfSpeech = sw.Elapsed;

        while (agent.Requests.IsEmpty && !cts.IsCancellationRequested) await Task.Delay(50);
        var heard = string.Join(" | ", notices);
        Assert.False(agent.Requests.IsEmpty, "the narrator never called ask_agent. Notices: " + heard);
        var toAgent = sw.Elapsed - endOfSpeech;
        speaker.FirstAudio.Restart();
        long before = Interlocked.Read(ref speaker.Bytes);
        agent.Answer(agent.Requests.First(), "There are 42 files in the sandbox, mostly reports and scripts.");
        while (Interlocked.Read(ref speaker.Bytes) <= before && !cts.IsCancellationRequested) await Task.Delay(50);
        Assert.True(Interlocked.Read(ref speaker.Bytes) > before, "no spoken answer");
        await Task.Delay(4000);   // let the reply finish for the transcript
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "mux-local-speech-e2e.txt"),
            $"request: {agent.Requests.First()}\nend-of-speech -> ask_agent: {toAgent.TotalMilliseconds:F0} ms\n" +
            $"answer -> first audio: {speaker.FirstAudio.ElapsedMilliseconds} ms\nnotices:\n{string.Join("\n", notices)}\n");
        cts.Cancel();
        try { await run; } catch { }
    }
}
