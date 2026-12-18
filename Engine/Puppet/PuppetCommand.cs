namespace MuxSwarm.Engine.Puppet;

/// <summary>
/// <c>/puppet</c>: Mux computer use, a toggle like <c>/ultra</c>. <c>/puppet</c> turns Puppet on (step mode: the lead gets
/// <c>puppet_screenshot</c> / <c>puppet_act</c>) or off; <c>/puppet live</c> toggles live mode (adds <c>puppet_live</c>, a
/// realtime screen-watching loop; turning it on also turns Puppet on); <c>/puppet off</c> stops; <c>/puppet status</c>
/// shows the state. No goal argument: while on, the user just chats and the agent decides when to use the desktop.
/// The very first start ever asks once for consent (persisted in <c>puppet.consented</c>). One app-wide session.
/// </summary>
internal static class PuppetCommand
{
    private static readonly object Gate = new();
    private static PuppetSession? _session;
    private static IPuppetHost? _host;
    private static bool _live;

    /// <summary>The armed session, or null.</summary>
    internal static PuppetSession? Session => _session is { Stopped.IsCancellationRequested: false } s ? s : null;

    /// <summary>True while Puppet is on (drives the footer chip and the lead's desktop tools).</summary>
    internal static bool IsActive => Session is not null;

    /// <summary>True while Puppet is on in live mode (the lead also gets <c>puppet_live</c>).</summary>
    internal static bool IsLive => _live && IsActive;

    /// <summary>Test seam: true when a person is at this terminal (not --serve/--stdio, ACP, a bridge, the daemon or a
    /// sub-agent lane). Puppet only turns on then: its safety (user input pauses it, the stop hotkey, Esc) needs someone
    /// at the desk, so a remote session can never start desktop control.</summary>
    internal static Func<bool> HumanPresent = () => NativeTools.NativeToolSecurity.IsInteractive;

    /// <summary>Test seam: asks the user for the one-time consent. Default: the native confirm prompt (No by default).</summary>
    internal static Func<string, bool> Ask = q => NativeTools.NativeToolSecurity.IsInteractive && MuxConsole.Confirm(q, defaultValue: false);

    /// <summary>Test seam: persists the consent flag.</summary>
    internal static Action<AppConfig> Save = cfg => Common.SaveConfig(cfg);

    private static readonly IReadOnlyList<Microsoft.Extensions.AI.AITool> StepTools = PuppetTools.Create(() => Session);
    private static readonly Microsoft.Extensions.AI.AITool LiveTool = PuppetTools.CreateLive((task, ct) => RunLiveAsync(App.Config, task, ct));

    /// <summary>The desktop tools the lead gets for its next turn: none while off, the step tools while on, plus
    /// <c>puppet_live</c> in live mode.</summary>
    internal static IReadOnlyList<Microsoft.Extensions.AI.AITool> Tools() =>
        !IsActive ? [] : IsLive ? [.. StepTools, LiveTool] : StepTools;

    /// <summary>True for <c>/puppet</c> and <c>/puppet &lt;arg&gt;</c>.</summary>
    internal static bool Matches(string? input)
    {
        var t = (input ?? "").Trim();
        return t.Equals("/puppet", StringComparison.OrdinalIgnoreCase) || t.StartsWith("/puppet ", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Handle a <c>/puppet</c> line; returns the line to show. Text after the subcommand is ignored with a hint.</summary>
    internal static string Run(string input, AppConfig config)
    {
        var rest = input.Trim().Length > "/puppet".Length ? input.Trim()["/puppet".Length..].Trim() : "";
        var words = rest.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        var sub = words.Length > 0 ? words[0].ToLowerInvariant() : "";
        string? extra = sub is "live" or "status" or "off" or "stop" ? (words.Length > 1 ? words[1] : null) : (rest.Length > 0 ? rest : null);
        bool wasOn = IsActive;
        string result = sub switch
        {
            "live" => ToggleLive(config),
            "status" => Status(config.Puppet),
            "off" or "stop" => Stop("/puppet off"),
            _ => Toggle(config),
        };
        if (!wasOn && IsActive && OfferVoice(config) is { } offer) result += "\n" + offer;
        return extra is null ? result
            : result + $"\n(Ignored \"{extra}\": /puppet takes no task. Just tell the agent what to do in the chat.)";
    }

    private static string? _voiceOfferedFor;   // the Mux session the live-voice offer was made in (once per session)

    /// <summary>
    /// Once per Mux session, when Puppet turns on: offer live voice through <see cref="PuppetVoice.Offer"/> (talk to the
    /// agent while it works). Skipped when voice already runs or no offer hook is set. Returns a line to show, or null.
    /// </summary>
    internal static string? OfferVoice(AppConfig config)
    {
        if (PuppetVoice.Offer is not { } offer || PuppetVoice.Listener is not null) return null;
        var session = MuxConsole.CurrentSessionId ?? "";
        lock (Gate)
        {
            if (_voiceOfferedFor == session) return null;
            _voiceOfferedFor = session;
        }
        try { return offer(config); }
        catch (Exception ex) { return "Live voice offer failed: " + ex.Message; }
    }

    /// <summary>Forget that the voice offer was made (tests).</summary>
    internal static void ResetVoiceOffer() { lock (Gate) _voiceOfferedFor = null; }

    /// <summary><c>/puppet</c>: on (step mode) when off, otherwise off.</summary>
    internal static string Toggle(AppConfig config) => IsActive ? Stop("/puppet") : Start(config);

    /// <summary><c>/puppet live</c>: live mode on (turning Puppet on first when needed), or back to step mode.</summary>
    internal static string ToggleLive(AppConfig config)
    {
        lock (Gate)
        {
            if (IsLive)
            {
                _live = false;
                MuxConsole.TuiRepaintSoon();
                return "Puppet live off. Puppet stays on in step mode (/puppet turns it off).";
            }
            if (!IsActive)
            {
                var started = Start(config);
                if (!IsActive) return started;
            }
            _live = true;
            MuxConsole.TuiRepaintSoon();
            return $"Puppet LIVE on (experimental): the agent can also hand desktop work to {config.Puppet.LiveModel}, which watches the screen in realtime. " + Status(config.Puppet);
        }
    }

    /// <summary>Test seam: opens the realtime session for live mode.</summary>
    internal static Func<PuppetConfig, AppConfig, CancellationToken, Task<Speech.RealtimeSession>> ConnectLive = async (cfg, app, ct) =>
    {
        var speech = new Speech.SpeechConfig { Model = cfg.LiveModel, Provider = cfg.LiveProvider };
        var target = Speech.RealtimeSession.ResolveTarget(speech, app.LlmProviders, App.ActiveProvider);
        if (string.Equals(target.KeyEnvVar, Proxy.CliProxyManager.ClientKeyEnvVar, StringComparison.Ordinal))
        {
            try { await Proxy.CliProxyManager.EnsureRunningAsync(ct).ConfigureAwait(false); } catch (Exception ex) when (ex is not OperationCanceledException) { }
            target = Speech.RealtimeSession.ResolveTarget(speech, app.LlmProviders, App.ActiveProvider);
        }
        return await Speech.RealtimeSession.ConnectAsync(target, ct).ConfigureAwait(false);
    };

    /// <summary>Longest a live run may take.</summary>
    internal static TimeSpan LiveBudget = TimeSpan.FromMinutes(10);

    /// <summary>
    /// EXPERIMENTAL (the <c>puppet_live</c> tool): run <paramref name="task"/> with Puppet Live (realtime frames) on the
    /// current session. <paramref name="ct"/> is the turn (Esc cancels it); returns the outcome for the agent, which can
    /// continue with the step tools when live mode fails.
    /// </summary>
    internal static async Task<string> RunLiveAsync(AppConfig config, string task, CancellationToken ct)
    {
        if (Session is not { } s) return "Puppet is off. Ask the user to turn it on with /puppet live.";
        if (!IsLive) return "Puppet live mode is off (the user can turn it on with /puppet live). Use puppet_screenshot and puppet_act.";
        if (string.IsNullOrWhiteSpace(task)) return "puppet_live needs a task.";
        try
        {
            await using var rt = await ConnectLive(config.Puppet, config, ct).ConfigureAwait(false);
            var live = new PuppetLive(rt, s, m => MuxConsole.WriteMuted(m));
            await live.RunAsync(task, config.Puppet.Fps, LiveBudget, ct).ConfigureAwait(false);
            return live.Completed
                ? $"Puppet live finished: {live.Outcome}"
                : $"Puppet live ended ({live.Outcome}). Continue with puppet_screenshot and puppet_act.";
        }
        catch (Speech.RealtimeConnectException ex) { return $"Puppet live unavailable: {ex.Message} Use puppet_screenshot and puppet_act instead."; }
        catch (OperationCanceledException) { return "Puppet live cancelled."; }
        catch (Exception ex) { return $"Puppet live failed: {ex.Message}. Use puppet_screenshot and puppet_act instead."; }
    }

    /// <summary>State, area and how to stop.</summary>
    internal static string Status(PuppetConfig cfg)
    {
        if (Session is not { } s) return $"Puppet: off. /puppet lets the agent see and use the desktop (monitor {cfg.Monitor}); /puppet live adds realtime mode.";
        return $"Puppet: ON, {(IsLive ? "live" : "step")} mode. {(s.View.Length > 0 ? s.View + ", area" : "Area")} {s.Area.Width}x{s.Area.Height} at ({s.Area.Left},{s.Area.Top}), " +
               $"screenshots {s.Frame.FrameWidth}x{s.Frame.FrameHeight}, {s.ActionCount} actions. Stop: {cfg.StopHotkey}, Esc (cancels the turn too), or /puppet off.";
    }

    /// <summary>Turn Puppet on in step mode: one-time consent, host, session. Returns a status line.</summary>
    internal static string Start(AppConfig config)
    {
        var cfg = config.Puppet;
        lock (Gate)
        {
            if (Session is not null) return "Puppet is already on. " + Status(cfg);
            if (!HumanPresent())
                return "Puppet only turns on from the terminal on this computer, with someone at the desk (not from the web UI, " +
                       "a chat bridge, ACP or the daemon).";
            ReleaseStopped();   // a session stopped by the hotkey still holds its host (stop hotkey, hooks): free it first
            if (!PuppetHosts.Supported(out var unsupported)) return unsupported!;   // never ask (and save) consent where it cannot run
            if (!cfg.Consented)
            {
                bool ok = Ask("[consent] Puppet lets the agent SEE YOUR WHOLE DESKTOP (screenshots go to the model provider) and use your real " +
                              "mouse and keyboard without asking before each action. Stop it any time with " +
                              $"{cfg.StopHotkey}, Esc or /puppet off; using your mouse or keyboard pauses it. Allow? (asked only this once)");
                if (!ok) return "Puppet not started (no consent).";
                cfg.Consented = true;
                try { Save(config); } catch { /* consent still holds for this run */ }
            }
            var host = PuppetHosts.Create(cfg, out var why);
            if (host is null) return why ?? "Puppet is not available here.";
            try
            {
                var gate = new PuppetGate(cfg.MaxActionsPerMinute, () => Secrets(config), host.IsMuxProcess);
                _session = new PuppetSession(host, cfg, gate, LogPath());
                _host = host;
                _live = false;
            }
            catch (Exception ex)
            {
                host.Dispose();
                return "Puppet could not start: " + ex.Message;
            }
            MuxConsole.TuiRepaintSoon();
            return "Puppet ON: the agent is in control of the desktop and decides when to use it. " + Status(cfg);
        }
    }

    /// <summary>Dispose a session that stopped on its own (stop hotkey) and its host. Call under <see cref="Gate"/>.</summary>
    private static void ReleaseStopped()
    {
        if (_session is null) return;
        try { _session.Dispose(); } catch { }
        try { _host?.Dispose(); } catch { }
        _session = null;
        _host = null;
        _live = false;
    }

    /// <summary>The user cancelled the turn (Esc / Ctrl+Q): Puppet stops too. Returns a status line, or null when it was off.</summary>
    internal static string? StopOnTurnCancel() => IsActive ? Stop("Esc") + " Esc hands the desktop back; /puppet turns it on again." : null;

    /// <summary>Stop and release control (live mode too). Returns a status line.</summary>
    internal static string Stop(string reason)
    {
        lock (Gate)
        {
            if (_session is null) return "Puppet is not on.";
            var n = _session.ActionCount;
            _session.Stop(reason);
            _session.Dispose();
            _host?.Dispose();
            _session = null;
            _host = null;
            _live = false;
            MuxConsole.TuiRepaintSoon();
            return $"Puppet off ({n} actions).";
        }
    }

    /// <summary>Values Puppet must never type: provider keys (from their env vars) and the serve auth token.</summary>
    internal static IEnumerable<string> Secrets(AppConfig config)
    {
        foreach (var p in config.LlmProviders)
            if (!string.IsNullOrWhiteSpace(p.ApiKeyEnvVar) && Environment.GetEnvironmentVariable(p.ApiKeyEnvVar) is { Length: > 0 } k)
                yield return k;
        if (ServeMode.ResolvedAuthToken(config.Serve?.Auth) is { } t) yield return t;
        if (Environment.GetEnvironmentVariable(Proxy.CliProxyManager.ClientKeyEnvVar) is { Length: > 0 } ck) yield return ck;
    }

    private static string? LogPath()
    {
        try
        {
            var id = MuxConsole.CurrentSessionId;
            var dir = id is not null ? Common.FindSessionDirectory(id) : null;
            dir ??= PlatformContext.SessionsDirectory;
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "puppet-actions.jsonl");
        }
        catch { return null; }
    }
}
