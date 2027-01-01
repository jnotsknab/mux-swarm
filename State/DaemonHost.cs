using MuxSwarm.Engine;

namespace MuxSwarm.State;

/// <summary>
/// The daemon of this process. Started at every start of Mux when <c>daemon.enabled</c> is saved as true, it follows
/// Config.json, so what one process turns on, off, mutes, adds or removes is the same in all of them. Child processes
/// (threads, jobs, ACP, <c>--goal</c>, <c>--stdio</c>) only keep the setting current and never run anything.
/// </summary>
internal static class DaemonHost
{
    private static readonly Lock Gate = new();
    private static (DateTime, long)? _seen;
    private static bool _onDisk, _booted, _asked;
    private static Timer? _timer;
    private static Task? _ending;

    /// <summary>What this process is when it must not run schedules ("a thread"), else null.</summary>
    internal static string? ChildKind { get; private set; }

    /// <summary>Which processes run no schedules. <c>--stdio</c> does when <c>--daemon</c> was typed with it, not when that came from saved start arguments.</summary>
    internal static string? KindOfChild(bool thread, bool job, bool acp, bool goal, bool stdio, bool daemonTyped) =>
        thread ? "a thread" : job ? "a job" : acp ? "an ACP session" : goal ? "a --goal run" : stdio && !daemonTyped ? "a --stdio run" : null;

    /// <summary>Keep the saved daemon section current from here on.</summary>
    internal static void Follow(string? childKind)
    {
        lock (Gate)
        {
            ChildKind = childKind;
            _onDisk = App.Config.Daemon?.Enabled == true;
            _timer ??= new Timer(_ =>
            {
                try { Sync(); }
                catch (Exception ex) { OtelLogger.Warn($"[daemon] Could not follow Config.json: {ex.Message}"); }
            }, null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>Start what is saved, once the start of this process is through. <paramref name="asked"/>: <c>--daemon</c> was given.</summary>
    internal static async Task BootAsync(bool asked)
    {
        try
        {
            lock (Gate) { Sync(force: true); _booted = true; _asked |= asked; }
            if (ChildKind is not null) return;
            if (App.Config.Daemon is not { Enabled: true })
            {
                if (asked) MuxConsole.WriteInfo("[Daemon] Running nothing: the daemon is turned off in Config.json. /daemon on turns it on.");
                return;
            }
            await App.McpSettledAsync();
            lock (Gate) if (App.Config.Daemon is { Enabled: true }) Start();
        }
        catch (Exception ex) { MuxConsole.WriteWarning($"[daemon] Could not start: {ex.Message}"); }
        finally { App.DaemonPending = false; }
    }

    /// <summary>Take over what was changed in Config.json, by this or another process or by hand.</summary>
    internal static void Sync(bool force = false)
    {
        lock (Gate)
        {
            var stamp = DaemonStore.Stamp();
            if (!force && stamp == _seen) return;
            if (DaemonStore.Read() is not { } saved) return;   // being written, or broken: keep what we have and look again
            _seen = stamp;
            App.Config.Daemon = saved;
            bool was = _onDisk;
            _onDisk = saved.Enabled;
            if (!_booted || ChildKind is not null) return;
            if (!saved.Enabled && was) Stop();
            else if (App.DaemonRunner is { IsStarted: true } runner) runner.Apply(saved);
            else if (saved.Enabled && !was) _ = BootAsync(asked: false);
        }
    }

    /// <summary>Before the whole config is written from memory: take over what another process saved since, or it would be lost.</summary>
    internal static void BeforeSave(AppConfig config)
    {
        if (_timer is not null && ReferenceEquals(config, App.Config)) Sync();
    }

    /// <summary>Why this process does not run a saved trigger, or null. A webhook arrives at the web server and a bridge
    /// connects to it, so a terminal never takes them: it would hold them while the server starts again. Only a bridge that
    /// is told its address runs without a server, when the daemon was asked for right here; so does a status check.</summary>
    internal static string? WhyNot(DaemonTrigger t) =>
        App.Config.Daemon is not { Enabled: true } ? "the daemon is off"
        : App.ServePort > 0 ? null
        : t.Type?.ToLowerInvariant() == "webhook" || t.Type?.ToLowerInvariant() == "bridge" && !KnowsItsServer(t) ? "needs --serve"
        : t.Type?.ToLowerInvariant() is "bridge" or "status" && !_asked ? "needs --serve or --daemon"
        : null;

    private static bool KnowsItsServer(DaemonTrigger bridge) =>
        bridge.Env?.ContainsKey("MUX_WS_URL") == true || Environment.GetEnvironmentVariable("MUX_WS_URL") is { Length: > 0 };

    /// <summary>The runner of this process, started when there is none. Saved triggers run only when <c>daemon.enabled</c> is on.</summary>
    internal static DaemonRunner? Start()
    {
        lock (Gate)
        {
            if (ChildKind is not null) return null;
            if (App.DaemonRunner is { IsStarted: true } running) { running.Apply(App.Config.Daemon ??= new DaemonConfig()); return running; }
            try
            {
                _ending?.Wait(TimeSpan.FromSeconds(1));      // the one before still holds its locks; a run that goes on is waited for per trigger
                var runner = new DaemonRunner(App.Config.Daemon ??= new DaemonConfig()) { Shared = true };
                if (App.ServePort > 0)
                    foreach (var t in App.Config.Daemon.Triggers.Where(t => t.Type == "status" && t.Restart && t.Check?.Contains($":{App.ServePort}") == true))
                        runner.RegisterRestart(t.Check!, () => ServeMode.StartAsync(App.ServePort));
                App.DaemonRunner = runner;
                _booted = true;
                runner.Start(model => App.CreateChatClient(model), [], Common.LoadAgentModels());      // tools are read when something fires
                if (App.Config.Daemon.Enabled && (_asked || App.Config.Daemon.Triggers.Count > 0)) MuxConsole.WriteInfo(Summary(runner));
                OtelLogger.Info("Daemon started");
                return runner;
            }
            catch (Exception ex)
            {
                App.DaemonRunner = null;
                MuxConsole.WriteWarning($"[daemon] Could not start: {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>One line for the start: what runs here, and what does not.</summary>
    internal static string Summary(DaemonRunner runner)
    {
        var saved = App.Config.Daemon?.Triggers ?? [];
        if (saved.Count == 0) return "[Daemon] On, no schedules saved yet. /daemon cron adds one.";
        string Named(string state) => string.Join(", ", saved.Where(t => runner.StateOf(t) == state).Select(t => t.Id));
        var parts = new List<string>();
        if (Named("on") is { Length: > 0 } on) parts.Add(on);
        if (Named(DaemonRunner.Elsewhere) is { Length: > 0 } other) parts.Add($"in another Mux process: {other}");
        if (Named("muted") is { Length: > 0 } muted) parts.Add($"muted: {muted}");
        if (string.Join(", ", saved.Where(t => WhyNot(t) is not null).Select(t => t.Id)) is { Length: > 0 } not) parts.Add($"not in this terminal (needs --serve): {not}");
        if (string.Join(", ", saved.Select(t => (t, State: runner.StateOf(t))).Where(x => x.State.StartsWith("stopped", StringComparison.Ordinal))
                .Select(x => $"{(string.IsNullOrWhiteSpace(x.t.Id) ? $"a {x.t.Type} without a name" : x.t.Id)} ({(x.State.Length > 9 ? x.State[9..] : x.State)})")) is { Length: > 0 } stopped) parts.Add($"stopped: {stopped}");
        string head = Named("on").Length > 0 ? "Running saved schedules" : "No saved schedule runs here";
        return $"[Daemon] {head}: {string.Join("; ", parts)}. /daemon jobs shows them, /daemon off stops them.";
    }

    /// <summary>Turn the daemon on for good. Returns why it could not be saved, or null.</summary>
    internal static string? TurnOn()
    {
        lock (Gate)
        {
            _asked |= ChildKind is null;
            var error = DaemonStore.SetEnabled(true);
            if (error is null) { _onDisk = true; Sync(force: true); }      // started below, not by Sync
            (App.Config.Daemon ??= new DaemonConfig()).Enabled = true;
            Start();
            return error;
        }
    }

    /// <summary>Turn the daemon off for good, in every process. Returns why it could not be saved, or null.</summary>
    internal static string? TurnOff()
    {
        lock (Gate)
        {
            var error = DaemonStore.SetEnabled(false);
            Stop();
            if (error is null) { _onDisk = false; Sync(force: true); }
            if (App.Config.Daemon is { } daemon) daemon.Enabled = false;
            return error;
        }
    }

    private static void Stop()
    {
        if (App.DaemonRunner is not { } runner) return;
        App.DaemonRunner = null;
        _ending = runner.DisposeAsync().AsTask();
    }

    /// <summary>End everything and start again with the saved setting (<c>mux_refresh</c>).</summary>
    internal static async Task RestartAsync()
    {
        DaemonRunner? old;
        lock (Gate) { old = App.DaemonRunner; App.DaemonRunner = null; }
        if (old is not null) await old.DisposeAsync();
        lock (Gate)
        {
            Sync(force: true);
            if (App.Config.Daemon is { Enabled: true }) Start();
        }
    }

    /// <summary>Test seam: forget everything, as a new process.</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _timer?.Dispose();
            Stop();
            (_timer, _seen, _onDisk, _booted, _asked, ChildKind) = (null, null, false, false, false, null);
        }
    }

    /// <summary>A trigger by id: saved, or only of this session.</summary>
    internal static DaemonTrigger? Find(string id) =>
        (App.Config.Daemon?.Triggers ?? []).FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) ?? App.DaemonRunner?.FindTrigger(id);

    internal static bool IsSaved(string id) => App.Config.Daemon?.Triggers.Any(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>All triggers: the saved ones, then those of this session only.</summary>
    internal static List<DaemonTrigger> All() => [.. App.Config.Daemon?.Triggers ?? [], .. App.DaemonRunner?.SessionTriggers().Where(t => !IsSaved(t.Id)) ?? []];

    /// <summary>Mute or unmute. A saved trigger keeps it over a restart. Returns why it could not be saved, or null.</summary>
    internal static string? SetMuted(DaemonTrigger trigger, bool muted)
    {
        if (!IsSaved(trigger.Id)) { trigger.Muted = muted; return null; }
        var error = DaemonStore.SetMuted([trigger.Id], muted);
        if (error is null) Sync(force: true);
        return error;
    }

    /// <summary>Save a trigger; it starts here or, when the daemon is off, with the next <c>/daemon on</c>. Returns why it could not be saved, or null.</summary>
    internal static string? Save(DaemonTrigger trigger, bool turnOn = false)
    {
        lock (Gate)
        {
            var error = DaemonStore.Add(trigger, turnOn);
            if (error is not null) return error;
            _onDisk |= turnOn;      // started here, not by Sync
            Sync(force: true);
            if (turnOn) Start();
            return null;
        }
    }

    /// <summary>Remove a saved trigger and stop it. Returns why it could not be saved, or null.</summary>
    internal static string? Remove(string id)
    {
        var error = DaemonStore.Remove(id);
        if (error is null) Sync(force: true);
        return error;
    }

    /// <summary>The first free id: not saved, and not used in this session.</summary>
    internal static string FreeId(string prefix)
    {
        Sync(force: true);
        var used = All().Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int n = 1; ; n++) if (!used.Contains(prefix + n)) return prefix + n;
    }
}
