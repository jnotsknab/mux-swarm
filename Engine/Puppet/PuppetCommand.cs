namespace MuxSwarm.Engine.Puppet;

/// <summary>
/// <c>/puppet</c>: Mux computer use. <c>/puppet step</c> arms the desktop tools for the lead agent (screenshot ->
/// batched actions loop), <c>/puppet live &lt;task&gt;</c> (experimental) lets a realtime model watch frames and act,
/// <c>/puppet off</c> stops and releases control, <c>/puppet status</c> (or bare) shows it.
/// Requires <c>puppet.enabled</c>; the first start asks once for consent. One app-wide session.
/// </summary>
internal static class PuppetCommand
{
    private static readonly object Gate = new();
    private static PuppetSession? _session;
    private static IPuppetHost? _host;

    /// <summary>The armed session, or null.</summary>
    internal static PuppetSession? Session => _session is { Stopped.IsCancellationRequested: false } s ? s : null;

    /// <summary>True while Puppet is armed (drives the footer chip).</summary>
    internal static bool IsActive => Session is not null;

    /// <summary>Test seam: asks the user (consent + approvals). Default: the native confirm prompt (No by default).</summary>
    internal static Func<string, bool> Ask = q => NativeTools.NativeToolSecurity.IsInteractive && MuxConsole.Confirm(q, defaultValue: false);

    /// <summary>Test seam: persists the consent flag.</summary>
    internal static Action<AppConfig> Save = cfg => Common.SaveConfig(cfg);

    /// <summary>True for <c>/puppet</c> and <c>/puppet &lt;arg&gt;</c>.</summary>
    internal static bool Matches(string? input)
    {
        var t = (input ?? "").Trim();
        return t.Equals("/puppet", StringComparison.OrdinalIgnoreCase) || t.StartsWith("/puppet ", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Handle a <c>/puppet</c> line; returns the line to show.</summary>
    internal static string Run(string input, AppConfig config)
    {
        var rest = input.Trim().Length > "/puppet".Length ? input.Trim()["/puppet".Length..].Trim() : "";
        var arg = rest.ToLowerInvariant();
        if (arg == "live" || arg.StartsWith("live ", StringComparison.Ordinal))
        {
            var task = rest.Length > 4 ? rest[4..].Trim() : "";
            if (task.Length == 0) return "Usage: /puppet live <task>  (experimental: a realtime model watches the screen and acts)";
            return RunLiveBlocking(config, task);
        }
        return arg switch
        {
            "" or "status" => Status(config.Puppet),
            "step" or "on" => Start(config),
            "off" or "stop" => Stop("/puppet off"),
            _ => "Usage: /puppet step | /puppet live <task> | /puppet off | /puppet status",
        };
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
    /// EXPERIMENTAL: run <paramref name="task"/> with Puppet Live (realtime frames). Arms Puppet if needed; Esc cancels;
    /// on failure, step mode stays armed so the agent can continue with screenshots.
    /// </summary>
    internal static string RunLiveBlocking(AppConfig config, string task)
    {
        if (Session is null)
        {
            var started = Start(config);
            if (Session is null) return started;
        }
        var s = Session!;
        using var cts = new CancellationTokenSource();
        using var esc = EscapeKeyListener.Start(cts, CancellationToken.None);
        MuxConsole.WriteMuted($"[puppet live] experimental: {config.Puppet.LiveModel} watches the screen. Stop: {config.Puppet.StopHotkey}, Esc, or move the mouse.");
        try
        {
            var rt = ConnectLive(config.Puppet, config, cts.Token).GetAwaiter().GetResult();
            var live = new PuppetLive(rt, s, m => MuxConsole.WriteMuted(m));
            try { live.RunAsync(task, config.Puppet.Fps, LiveBudget, cts.Token).GetAwaiter().GetResult(); }
            finally { rt.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            return live.Completed
                ? $"Puppet live finished: {live.Outcome}"
                : $"Puppet live ended ({live.Outcome}). Step mode is still on: ask the agent to continue with screenshots.";
        }
        catch (Speech.RealtimeConnectException ex) { return $"Puppet live unavailable: {ex.Message} Step mode is on instead."; }
        catch (OperationCanceledException) { return "Puppet live cancelled. Step mode is still on."; }
        catch (Exception ex) { return $"Puppet live failed: {ex.Message}. Step mode is still on."; }
    }

    /// <summary>State, area, policy and how to stop.</summary>
    internal static string Status(PuppetConfig cfg)
    {
        if (!cfg.Enabled) return "Puppet is disabled. Set puppet.enabled to true in the config to allow computer use.";
        if (Session is not { } s) return $"Puppet: off. /puppet step to let the agent use the desktop (monitor {cfg.Monitor}, approval {cfg.Approval}).";
        return $"Puppet: ON, step mode. Area {s.Area.Width}x{s.Area.Height} at ({s.Area.Left},{s.Area.Top}), screenshots {s.Frame.FrameWidth}x{s.Frame.FrameHeight}, " +
               $"approval {cfg.Approval}, {s.ActionCount} actions. Stop: {cfg.StopHotkey}, Esc, or /puppet off.";
    }

    /// <summary>Arm step mode: consent, host, session. Returns a status line.</summary>
    internal static string Start(AppConfig config)
    {
        var cfg = config.Puppet;
        if (!cfg.Enabled) return Status(cfg);
        lock (Gate)
        {
            if (Session is not null) return "Puppet is already on. " + Status(cfg);
            ReleaseStopped();   // a session stopped by the hotkey/Esc still holds its host (stop hotkey, hooks): free it first
            if (!cfg.Consented)
            {
                bool ok = Ask("Puppet lets the agent SEE YOUR WHOLE DESKTOP (screenshots go to the model provider) and use your real " +
                              $"mouse and keyboard. Stop it any time with {cfg.StopHotkey}, Esc, /puppet off, or by moving the mouse. Allow?");
                if (!ok) return "Puppet not started (no consent).";
                cfg.Consented = true;
                try { Save(config); } catch { /* consent still holds for this run */ }
            }
            var host = PuppetHosts.Create(cfg, out var why);
            if (host is null) return why ?? "Puppet is not available here.";
            try
            {
                var gate = new PuppetGate(cfg.Approval, cfg.MaxActionsPerMinute, () => Secrets(config), host.IsMuxProcess);
                _session = new PuppetSession(host, cfg, gate, Ask, LogPath());
                _host = host;
            }
            catch (Exception ex)
            {
                host.Dispose();
                return "Puppet could not start: " + ex.Message;
            }
            MuxConsole.TuiRepaintSoon();
            return "Puppet ON (step mode): the agent can now see and use the desktop. " + Status(cfg);
        }
    }

    /// <summary>Dispose a session that stopped on its own (stop hotkey, Esc) and its host. Call under <see cref="Gate"/>.</summary>
    private static void ReleaseStopped()
    {
        if (_session is null) return;
        try { _session.Dispose(); } catch { }
        try { _host?.Dispose(); } catch { }
        _session = null;
        _host = null;
    }

    /// <summary>Stop and release control. Returns a status line.</summary>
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
