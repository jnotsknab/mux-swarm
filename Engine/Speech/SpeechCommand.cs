using System.Diagnostics;
using MuxSwarm.Engine.Proxy;
using MuxSwarm.Engine.Voice;

namespace MuxSwarm.Engine.Speech;

/// <summary>
/// <c>/speech</c>: realtime voice. <c>/speech live</c> (or <c>/speech on</c> with <c>speech.mode</c> live) starts a
/// conversation with a realtime voice model that hands work to the lead agent; <c>/speech off</c> stops it;
/// <c>/speech status</c> (or bare <c>/speech</c>) shows it. One app-wide session; it and <c>/speech dictate</c> share the mic and
/// exclude each other.
/// </summary>
internal static class SpeechCommand
{
    private static readonly object Gate = new();
    private static CancellationTokenSource? _cts;
    private static LiveSpeechSession? _live;
    private static Task? _run;
    private static string _detail = "";
    private static readonly Stopwatch Uptime = new();
    private static volatile LiveState _state = LiveState.Off;

    /// <summary>Current state for the TUI indicator (Off when no session).</summary>
    internal static LiveState State => _live?.State is { } s && _state is not (LiveState.Off or LiveState.Error) ? s : _state;

    /// <summary>True while a speech session runs (or failed and has not been dismissed).</summary>
    internal static bool IsActive => _state != LiveState.Off;

    /// <summary>True for <c>/speech</c> and <c>/speech &lt;arg&gt;</c>, and the old <c>/voice</c> (see <see cref="FromOldVoice"/>).</summary>
    internal static bool Matches(string? input)
    {
        var t = (input ?? "").Trim();
        return t.Equals("/speech", StringComparison.OrdinalIgnoreCase) || t.StartsWith("/speech ", StringComparison.OrdinalIgnoreCase)
            || IsOldVoice(t);
    }

    private static bool IsOldVoice(string t) =>
        t.Equals("/voice", StringComparison.OrdinalIgnoreCase) || t.StartsWith("/voice ", StringComparison.OrdinalIgnoreCase);

    /// <summary>The old <c>/voice [args]</c> as <c>/speech dictate [args]</c> (it was renamed), or null for any other line.</summary>
    internal static string? FromOldVoice(string? input)
    {
        var t = (input ?? "").Trim();
        return IsOldVoice(t) ? ("/speech dictate " + t["/voice".Length..].Trim()).TrimEnd() : null;
    }

    /// <summary>What a <c>/speech</c> line asks for.</summary>
    internal enum Action { Status, Live, Local, Realtime, Setup, Dictate, Model, Off, Usage }

    /// <summary>Parse the argument of a <c>/speech</c> line (<paramref name="mode"/> is what <c>on</c> means).</summary>
    internal static Action Parse(string input, string mode)
    {
        var arg = Arg(input).ToLowerInvariant();
        var head = arg.Split(' ', 2)[0];
        if (head == "dictate") return Action.Dictate;
        if (head == "model") return Action.Model;
        return arg switch
        {
            "" or "status" => Action.Status,
            "live" => Action.Live,
            "local" => Action.Local,
            "realtime" => Action.Realtime,
            "setup" => Action.Setup,
            "on" => string.Equals(mode, "live", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(mode) ? Action.Live : Action.Usage,
            "off" or "stop" => Action.Off,
            _ => Action.Usage,
        };
    }

    /// <summary>Everything after <c>/speech</c>, trimmed (case kept, for model ids).</summary>
    internal static string Arg(string input)
    {
        var t = (input ?? "").Trim();
        return t.Length > "/speech".Length ? t["/speech".Length..].Trim() : "";
    }

    /// <summary>Everything after the first word of <see cref="Arg"/> (e.g. the model id of <c>/speech model &lt;id&gt;</c>).</summary>
    internal static string Rest(string input)
    {
        var parts = Arg(input).Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 ? parts[1].Trim() : "";
    }

    /// <summary>Handle a <c>/speech</c> line.</summary>
    internal static void Run(string input)
    {
        if (FromOldVoice(input) is { } renamed)
        {
            MuxConsole.WriteMuted("/voice is now /speech dictate (same options).");
            input = renamed;
        }
        var cfg = App.Config.Speech ?? new SpeechConfig();
        var action = Parse(input, cfg.Mode);
        switch (action)
        {
            case Action.Off:
                // Off stops whichever voice mode owns the mic.
                if (VoiceSession.IsActive && !IsActive) { MuxConsole.WriteInfo(VoiceSession.Stop()); return; }
                MuxConsole.WriteInfo(Stop()); return;
            case Action.Status: MuxConsole.WriteInfo(Status(cfg)); return;
            case Action.Dictate: CliCmdUtils.HandleDictate(Rest(input)); return;
            case Action.Model: SpeechModel.Run(Rest(input), cfg); return;
            case Action.Usage:
                MuxConsole.WriteMuted("Usage: /speech local | realtime | live | dictate | model | setup | off | status  (local = your own " +
                                      "speech-to-text, narrator and text-to-speech; realtime = a realtime voice model; live = the backend in your " +
                                      "config; dictate = type by voice, nothing spoken back; model = pick the voice model)");
                return;
        }
        if (!MuxConsole.IsTui)
        {
            MuxConsole.WriteWarning(MuxConsole.StdioMode
                ? "/speech runs in the terminal UI, not over --serve/--stdio."
                : "/speech needs the terminal UI (/tui).");
            return;
        }
        if (ResolveStart(action, cfg, new ConsoleSpeechSetupPrompts(), m => MuxConsole.WriteMuted(m)) is { } start)
            MuxConsole.WriteInfo(Start(start));
    }

    /// <summary>Saves the <c>speech</c> block after setup; tests replace it.</summary>
    internal static Action<SpeechConfig> SaveSpeech = s => { App.Config.Speech = s; Common.SaveConfig(App.Config); };

    /// <summary>
    /// The config to start for <paramref name="action"/>, or null when nothing should start. <c>setup</c> (and
    /// <c>local</c> while <c>speech.local</c> has no servers) runs <see cref="SpeechSetup"/> first and saves its result;
    /// <c>local</c> / <c>realtime</c> pick the backend for this session without changing the saved one.
    /// </summary>
    internal static SpeechConfig? ResolveStart(Action action, SpeechConfig cfg, ISpeechSetupPrompts ui, Action<string> notice)
    {
        if (action == Action.Setup || (action == Action.Local && SpeechSetup.NeedsSetup(cfg)))
        {
            if (IsActive) { notice("[speech] stop voice first (/speech off), then run the setup."); return null; }
            var saved = SpeechSetup.RunAsync(cfg, CurrentModel(), ui, notice, CancellationToken.None).GetAwaiter().GetResult();
            if (saved is null) { notice("[speech] setup cancelled; nothing was changed."); return null; }
            // A different managed server (CPU <-> GPU): the running container keeps the old image and answers health
            // checks, so remove it now; the next /speech local creates the one the config asks for.
            if (SpeechServer.IsManaged(cfg.Local?.Server) && !string.Equals(cfg.Local!.Server, saved.Local?.Server, StringComparison.OrdinalIgnoreCase))
                SpeechServer.RemoveContainer(notice);
            SaveSpeech(saved);
            notice($"[speech] saved. {SpeechSetup.Summary(saved)}");
            if (action == Action.Setup && !ui.Confirm("Start voice now?", true)) return null;
            cfg = saved;
            if (action == Action.Local && cfg.Backend != "local") return cfg;   // chose realtime during setup
        }
        if (action is Action.Local or Action.Realtime)
        {
            cfg = SpeechSetup.Copy(cfg);
            cfg.Backend = action == Action.Local ? "local" : "realtime";
        }
        return cfg;
    }

    private static string? CurrentModel()
    {
        try
        {
            var models = Common.LoadAgentModels();
            return SingleAgentOrchestrator.AgentDef?.Name is { } lead && models.TryGetValue(lead, out var m) ? m : models.Values.FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>Status line: mode, model, provider, duplex, state and minutes.</summary>
    internal static string Status(SpeechConfig cfg)
    {
        string head = IsActive
            ? $"Speech: {State.ToString().ToLowerInvariant()} ({Uptime.Elapsed:mm\\:ss}){(_detail.Length > 0 ? " - " + _detail : "")}"
            : "Speech: off";
        string duplex = cfg.DuplexFor(echoCancelled: false) ? "duplex (talk over Mux to interrupt)"
            : cfg.Duplex is null ? "half-duplex (no echo cancellation on the terminal mic: muted while Mux speaks; speech.duplex true with headphones to interrupt)"
            : "half-duplex (mic muted while Mux speaks, no interrupting)";
        if (IsLocal(cfg))
            return $"{head}. Backend local: {(SpeechSetup.NeedsSetup(cfg) ? "not set up yet (/speech local runs the setup)" : SpeechSetup.Summary(cfg))} " +
                   $"{duplex}. /speech local | realtime | setup | off.";
        string prov = !string.IsNullOrWhiteSpace(cfg.Endpoint) ? cfg.Endpoint
            : string.IsNullOrWhiteSpace(cfg.Provider) ? (App.ActiveProvider?.Name ?? "active provider") : cfg.Provider;
        return $"{head}. Backend realtime: model {cfg.Model}, voice {(cfg.Voice.Length > 0 ? cfg.Voice : "default")}, {prov}, " +
               $"{duplex}. /speech local | realtime | setup | off.";
    }

    private static bool IsLocal(SpeechConfig cfg) => string.Equals(cfg.Backend, "local", StringComparison.OrdinalIgnoreCase);

    /// <summary>Start the live session in the background. Returns a status line.</summary>
    internal static string Start(SpeechConfig cfg)
    {
        lock (Gate)
        {
            if (_state is not (LiveState.Off or LiveState.Error)) return "Speech is already live. /speech off to stop.";
            if (VoiceSession.IsActive) MuxConsole.WriteInfo(VoiceSession.Stop());   // dictation and voice share the mic
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            _detail = "";
            _state = LiveState.Connecting;
            Uptime.Restart();
            var ct = _cts.Token;
            _run = Task.Run(() => RunAsync(cfg, ct), CancellationToken.None);
        }
        MuxConsole.TuiRepaintSoon();
        return IsLocal(cfg)
            ? "Speech local: starting your local voice pipeline... Talk when the dot turns solid; /speech off to stop."
            : $"Speech live: connecting to {cfg.Model}... Talk when the dot turns solid; /speech off to stop.";
    }

    /// <summary>Stop the session. Returns a status line.</summary>
    internal static string Stop()
    {
        Task? run;
        lock (Gate)
        {
            if (_state == LiveState.Off) return "Speech is not on.";
            _cts?.Cancel();
            run = _run;
            _state = LiveState.Off;
        }
        try { run?.Wait(TimeSpan.FromSeconds(3)); } catch { }
        MuxConsole.TuiRepaintSoon();
        return "Speech off.";
    }

    private static async Task RunAsync(SpeechConfig cfg, CancellationToken ct)
    {
        MicCapture? mic = null;
        AudioPlayback? speaker = null;
        try
        {
            var (rt, name) = await OpenBackendAsync(cfg, ct).ConfigureAwait(false);

            speaker = new AudioPlayback(SpeechAudio.SampleRate);
            if (!speaker.Start()) { await rt.DisposeAsync(); throw new RealtimeConnectException($"speaker unavailable ({speaker.Error})"); }

            using var agent = new LeadAgent();
            // The terminal mic has no echo cancellation: duplex only when the user asked for it.
            var live = new LiveSpeechSession(rt, speaker, agent, cfg.DuplexFor(echoCancelled: false),
                notice: m => MuxConsole.WriteMuted(m), onState: s => { if (_state != LiveState.Off) _state = s; MuxConsole.TuiRepaintSoon(); },
                options: cfg);
            _live = live;
            await using (live)
            {
                mic = new MicCapture(live.OnMicPcm, SpeechAudio.SampleRate);
                if (!mic.Start()) throw new RealtimeConnectException($"microphone unavailable ({mic.Error})");
                _detail = name;
                await live.RunAsync(SingleAgentOrchestrator.LeadName, cfg.Voice, ct).ConfigureAwait(false);
            }
            if (!ct.IsCancellationRequested) Fail("the provider closed the realtime session");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (RealtimeConnectException ex) { Fail(ex.Message); }
        catch (Exception ex) { Fail(ex.Message); }
        finally
        {
            mic?.Dispose();
            speaker?.Dispose();
            _live = null;
            if (ct.IsCancellationRequested && _state != LiveState.Error) _state = LiveState.Off;
            MuxConsole.TuiRepaintSoon();
        }
    }

    /// <summary>
    /// Open the speech backend <paramref name="cfg"/> selects and return it with a name for status lines. Shared by
    /// <c>/speech live</c> and the web Live relay, so both reach every backend the same way.
    /// </summary>
    internal static async Task<(ISpeechBackend Backend, string Name)> OpenBackendAsync(SpeechConfig cfg, CancellationToken ct)
    {
        if (string.Equals(cfg.Backend, "local", StringComparison.OrdinalIgnoreCase))
        {
            // A server Mux runs: reuse it if any Mux already started it, else start it (one copy per machine).
            if (SpeechServer.IsManaged(cfg.Local?.Server))
                await SpeechServer.EnsureAsync(cfg.Local!, m => MuxConsole.WriteMuted(m), ct).ConfigureAwait(false);
            return OpenLocal(cfg);
        }
        if (!string.IsNullOrWhiteSpace(cfg.Backend) && !string.Equals(cfg.Backend, "realtime", StringComparison.OrdinalIgnoreCase))
            throw new RealtimeConnectException($"speech.backend '{cfg.Backend}' is not known. Use \"realtime\" or \"local\".");
        var target = await ResolveReadyTargetAsync(cfg, ct).ConfigureAwait(false);
        var rt = await RealtimeSession.ConnectAsync(target, ct).ConfigureAwait(false);
        return (new RealtimeBackend(rt, cfg), target.ProviderName);
    }

    /// <summary>Builds the narrator chat client for the local backend; tests replace it.</summary>
    internal static Func<LocalSpeechConfig, Microsoft.Extensions.AI.IChatClient> NarratorClient = l =>
    {
        if (!string.IsNullOrWhiteSpace(l.NarratorEndpoint))
        {
            string key = string.IsNullOrWhiteSpace(l.NarratorApiKeyEnvVar) ? "no-key" : Environment.GetEnvironmentVariable(l.NarratorApiKeyEnvVar) ?? "no-key";
            var client = new OpenAI.OpenAIClient(new System.ClientModel.ApiKeyCredential(key),
                new OpenAI.OpenAIClientOptions { Endpoint = new Uri(l.NarratorEndpoint.Trim()) });
            return Microsoft.Extensions.AI.OpenAIClientExtensions.AsIChatClient(client.GetChatClient(NarratorModelOrDefault(l)));
        }
        return App.CreateChatClient(NarratorModelOrDefault(l));
    };

    private static string NarratorModelOrDefault(LocalSpeechConfig l) =>
        !string.IsNullOrWhiteSpace(l.NarratorModel) ? l.NarratorModel.Trim()
        : SingleAgentOrchestrator.AgentDef?.Name is { } lead && Common.LoadAgentModels().TryGetValue(lead, out var m) ? m
        : Common.LoadAgentModels().Values.FirstOrDefault()
          ?? throw new RealtimeConnectException("speech.local.narratorModel is empty and no agent model is configured.");

    /// <summary>The local pipeline from <c>speech.local</c>: every stage must be set (no hidden fallbacks).</summary>
    internal static (ISpeechBackend Backend, string Name) OpenLocal(SpeechConfig cfg)
    {
        var l = cfg.Local ?? new LocalSpeechConfig();
        var missing = new List<string>();
        if (!Uri.TryCreate(l.SttEndpoint.Trim(), UriKind.Absolute, out var stt)) missing.Add("speech.local.sttEndpoint (an /audio/transcriptions server)");
        if (!Uri.TryCreate(l.TtsEndpoint.Trim(), UriKind.Absolute, out var tts)) missing.Add("speech.local.ttsEndpoint (an /audio/speech server)");
        if (missing.Count > 0)
            throw new RealtimeConnectException($"The local voice pipeline needs {string.Join(" and ", missing)}. See DOCS: speech.local.");
        string? key = string.IsNullOrWhiteSpace(l.ApiKeyEnvVar) ? null : Environment.GetEnvironmentVariable(l.ApiKeyEnvVar);
        string voice = !string.IsNullOrWhiteSpace(l.TtsVoice) ? l.TtsVoice : !string.IsNullOrWhiteSpace(cfg.Voice) ? cfg.Voice : "af_heart";
        var backend = new LocalBackend(
            new EndpointSpeechToText(LocalHttp(stt!), stt!, l.SttModel, key, l.Language),
            new EndpointTextToSpeech(LocalHttp(tts!), tts!, l.TtsModel, voice, key),
            NarratorClient(l), l);
        return (backend, $"local ({stt!.Host}:{stt.Port} + {tts!.Host}:{tts.Port})");
    }

    private static HttpClient LocalHttp(Uri u) =>
        new(new SocketsHttpHandler { UseProxy = !u.IsLoopback, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>Starts the local sidecar; tests replace it.</summary>
    internal static Func<CancellationToken, Task> EnsureSidecar = ct => CliProxyManager.EnsureRunningAsync(ct);

    /// <summary>
    /// The realtime target for <paramref name="cfg"/>, ready to connect. The local sidecar exports its key only when it
    /// starts (and only as the active chat provider at startup), so when the speech provider uses the sidecar key it is
    /// started first and the target is resolved again. Shared by <c>/speech live</c> and the web Live relay.
    /// </summary>
    internal static async Task<RealtimeTarget> ResolveReadyTargetAsync(SpeechConfig cfg, CancellationToken ct)
    {
        var target = RealtimeSession.ResolveTarget(cfg, App.Config.LlmProviders, App.ActiveProvider);
        if (!string.Equals(target.KeyEnvVar, CliProxyManager.ClientKeyEnvVar, StringComparison.Ordinal)) return target;
        try { await EnsureSidecar(ct).ConfigureAwait(false); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        return RealtimeSession.ResolveTarget(cfg, App.Config.LlmProviders, App.ActiveProvider);
    }

    private static void Fail(string message)
    {
        _detail = message;
        _state = LiveState.Error;
        MuxConsole.WriteWarning($"[speech] {message} - /speech off to dismiss.");
    }

    /// <summary>The real lead agent: a spoken request becomes a typed line at the idle prompt, or a mid-turn steer.</summary>
    internal sealed class LeadAgent : ILiveAgent, IDisposable
    {
        public LeadAgent() => SingleAgentOrchestrator.TurnAnswered += Relay;
        public void Dispose() => SingleAgentOrchestrator.TurnAnswered -= Relay;
        public bool Busy => SingleAgentOrchestrator.TurnRunning;
        public string? Submit(string request)
        {
            if (SingleAgentOrchestrator.LeadName is null) return "no agent session is open; start one with run_command /agent (or /agent <name>)";
            return MuxConsole.TryInjectInput("speech", request);
        }
        // Typed-line path: at the idle prompt (menu or session) it runs like a typed command; mid-turn it runs when the turn ends.
        public string? RunCommand(string line) => MuxConsole.TryInjectInput("speech", line);
        public void Steer(string request) => SingleAgentOrchestrator.EnqueueSteer(request);
        public event Action<string, string, string>? Answered;
        private void Relay(string goal, string answer, string outcome) => Answered?.Invoke(goal, answer, outcome);
    }
}
