using System.Text;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Puppet;
using MuxSwarm.Engine.Speech;
using OpenAI;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Opt-in end-to-end checks with REAL models against a SYNTHETIC desktop (the fake host: no real cursor, no real
/// screen). MUX_PUPPET_LIVE=1 enables them; the endpoint is the local sidecar (MUX_PUPPET_ENDPOINT, key env
/// MUX_CLIPROXY_KEY). The synthetic screen shows a big green "button"; clicking inside it turns it blue.
/// Step: a chat model (MUX_PUPPET_STEP_MODEL, default claude-haiku-5-5) uses puppet_screenshot + puppet_act.
/// Live: gpt-realtime-2.1 (MUX_PUPPET_LIVE_MODEL) watches frames and acts.
/// </summary>
[Collection("ConsoleState")]
public sealed class PuppetRealModelTests
{
    private static bool Enabled => Environment.GetEnvironmentVariable("MUX_PUPPET_LIVE") == "1";
    private static string Env(string n, string d) => Environment.GetEnvironmentVariable(n) is { Length: > 0 } v ? v : d;
    private static string Endpoint => Env("MUX_PUPPET_ENDPOINT", "http://127.0.0.1:49317/v1");

    // Button at frame pixels (520..760, 300..420) of a 1280x720 frame (screen 2560x1440).
    private const int BX = 520, BY = 300, BW = 240, BH = 120;

    private static FakePuppetHost Desktop(List<string> log)
    {
        var host = new FakePuppetHost();
        host.Boxes.Add((BX, BY, BW, BH, 40, 180, 40));          // green button
        host.Boxes.Add((BX + 60, BY + 50, 120, 20, 255, 255, 255)); // a white "label" bar on it
        host.OnPerform = (a, sx, sy) =>
        {
            log.Add($"{a.Kind} ({sx},{sy})");
            int fx = sx / 2, fy = sy / 2;
            if (a.Kind is PuppetActionKind.Click or PuppetActionKind.DoubleClick && fx >= BX && fx < BX + BW && fy >= BY && fy < BY + BH)
                lock (host.Boxes) { host.Boxes.Clear(); host.Boxes.Add((BX, BY, BW, BH, 200, 60, 20)); }   // blue (BGR): pressed
        };
        return host;
    }

    private static bool Pressed(FakePuppetHost h) { lock (h.Boxes) return h.Boxes.Count == 1 && h.Boxes[0].B == 200; }

    private static PuppetSession Session(FakePuppetHost host) =>
        new(host, new PuppetConfig { MaxEdge = 1280 }, new PuppetGate("risky", 120, () => [], _ => false), _ => true,
            Path.Combine(Path.GetTempPath(), "mux-puppet-e2e-actions.jsonl"));

    [Fact]
    public async Task Step_RealChatModel_PressesTheGreenButton()
    {
        if (!Enabled) return;
        var log = new List<string>();
        var host = Desktop(log);
        using var session = Session(host);
        var key = Environment.GetEnvironmentVariable("MUX_CLIPROXY_KEY") ?? "none";
        IChatClient chat = new OpenAIClient(new System.ClientModel.ApiKeyCredential(key), new OpenAIClientOptions { Endpoint = new Uri(Endpoint) })
            .GetChatClient(Env("MUX_PUPPET_STEP_MODEL", "claude-haiku-5-5")).AsIChatClient();
        var client = new PuppetImageClient(chat).AsBuilder().UseFunctionInvocation(configure: c => c.MaximumIterationsPerRequest = 8).Build();
        var tools = PuppetTools.Create(() => session);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var text = new StringBuilder();
        await foreach (var u in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.System, "You operate a computer with the puppet tools." + PuppetTools.Preamble),
             new ChatMessage(ChatRole.User, "Take a screenshot, then press the big green button on the screen. Reply PRESSED when the button turned blue.")],
            new ChatOptions { Tools = [.. tools], MaxOutputTokens = 800 }))
            text.Append(u.Text);
        sw.Stop();
        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "mux-puppet-e2e-step.txt"),
            [$"model: {Env("MUX_PUPPET_STEP_MODEL", "claude-haiku-5-5")}", $"seconds: {sw.Elapsed.TotalSeconds:F1}", $"actions: {session.ActionCount}", $"answer: {text}", .. log]);
        Assert.True(Pressed(host), "the model did not press the button. Actions: " + string.Join("; ", log) + " Answer: " + text);
    }

    [Fact]
    public async Task Live_RealtimeModel_PressesTheGreenButton()
    {
        if (!Enabled) return;
        var log = new List<string>();
        var host = Desktop(log);
        using var session = Session(host);
        var target = RealtimeSession.ResolveTarget(new SpeechConfig { Model = Env("MUX_PUPPET_LIVE_MODEL", "gpt-realtime-2.1") },
            [new ProviderConfig { Name = "live", Enabled = true, Endpoint = Endpoint, ApiKeyEnvVar = "MUX_CLIPROXY_KEY" }], null);
        await using var rt = await RealtimeSession.ConnectAsync(target, CancellationToken.None);
        var notices = new List<string>();
        var live = new PuppetLive(rt, session, n => { lock (notices) notices.Add(n); });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await live.RunAsync("Press the big green button in the middle of the screen, then call done.", fps: 2, TimeSpan.FromSeconds(60), CancellationToken.None);
        sw.Stop();
        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "mux-puppet-e2e-live.txt"),
            [$"model: {Env("MUX_PUPPET_LIVE_MODEL", "gpt-realtime-2.1")}", $"seconds: {sw.Elapsed.TotalSeconds:F1}", $"completed: {live.Completed}",
             $"outcome: {live.Outcome}", $"actions: {session.ActionCount}", .. log, .. notices]);
        Assert.True(Pressed(host), "the realtime model did not press the button. Outcome: " + live.Outcome + " Actions: " + string.Join("; ", log));
    }
}
