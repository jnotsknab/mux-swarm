using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using MuxSwarm.Engine;

namespace MuxSwarm.State;

public sealed partial class DaemonRunner
{
    /// <summary>State of a trigger that another Mux process on the same Config.json runs.</summary>
    internal const string Elsewhere = "runs in another Mux process";

    private sealed class Entry(DaemonTrigger trigger, bool saved, string signature, CancellationTokenSource cts)
    {
        public readonly DaemonTrigger Trigger = trigger;
        public readonly bool Saved = saved;
        public readonly string Signature = signature;
        public readonly CancellationTokenSource Cts = cts;
        public Task Work = Task.CompletedTask;
        public volatile bool Owned, Ended;
        public DateTime? Since;      // when it was still another process's
        public volatile string? Why; // why it ended
    }

    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The runner of a real Mux process: saved triggers are owned through a lock shared with the other processes.</summary>
    internal bool Shared { get; init; }

    /// <summary>Test seams: the clock, waiting, and what a fired goal does.</summary>
    internal Func<DateTime> Clock = () => DateTime.Now;
    internal Func<TimeSpan, CancellationToken, Task> Wait = Task.Delay;
    internal Func<DaemonTrigger, string, CancellationToken, Task>? OnFire;

    private static readonly AsyncLocal<bool> InRunFlow = new();

    /// <summary>True on the async flow of a run the daemon started: nobody is there to answer a question.</summary>
    internal static bool InRun => InRunFlow.Value;

    /// <summary>Make what runs match the saved triggers: start new ones, stop removed ones, start changed ones again.</summary>
    internal void Apply(DaemonConfig config)
    {
        lock (_gate)
        {
            if (_cts.IsCancellationRequested) return;
            _config = config;
            var wanted = new Dictionary<string, DaemonTrigger>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in config.Triggers)
            {
                bool works = t.Type?.ToLowerInvariant() is "bridge" or "status";     // these work all the time, the others wait for something
                if (!(works && t.Muted) && !(Shared && DaemonHost.WhyNot(t) is not null)) wanted.TryAdd(t.Id, t);
            }

            foreach (var (id, entry) in _entries)
            {
                if (!entry.Saved)
                {
                    if (!config.Triggers.Any(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) || !_entries.TryRemove(id, out _)) continue;
                    entry.Trigger.Id = FreeId("rt");      // another process saved one with this name
                    _entries[entry.Trigger.Id] = entry;
                    MuxConsole.WriteInfo($"[Daemon] The schedule {id} of this session is now called {entry.Trigger.Id}: a saved one has its name.");
                }
                else if (wanted.TryGetValue(id, out var now) && Signature(now) == entry.Signature) entry.Trigger.Muted = now.Muted;
                else if (!wanted.ContainsKey(id)) { _entries.TryRemove(id, out _); Cancel(entry); }
            }
            foreach (var (id, trigger) in wanted)
            {
                if (_entries.TryGetValue(id, out var old))
                {
                    if (old.Signature == Signature(trigger)) continue;
                    Cancel(old);
                }
                Begin(trigger, saved: true, after: old?.Work);
            }
        }
    }

    // The token is cancelled at once; what hangs on it runs elsewhere, not under our lock.
    private static void Cancel(Entry entry) => _ = entry.Cts.CancelAsync();

    private static string Signature(DaemonTrigger trigger)
    {
        var node = (JsonObject)JsonSerializer.SerializeToNode(trigger)!;
        node.Remove("muted");
        return node.ToJsonString();
    }

    private void Begin(DaemonTrigger trigger, bool saved, Task? after = null)
    {
        var entry = new Entry(trigger, saved, Signature(trigger), CancellationTokenSource.CreateLinkedTokenSource(_cts.Token));
        _entries[trigger.Id] = entry;
        // A schedule belongs to the process, not to the session or request that added it.
        bool suppress = !ExecutionContext.IsFlowSuppressed();
        var flow = suppress ? ExecutionContext.SuppressFlow() : default;
        try { entry.Work = RunEntry(entry, after is { IsCompleted: false } ? after : null); }
        finally { if (suppress) flow.Undo(); }
    }

    private async Task RunEntry(Entry entry, Task? after)
    {
        var (trigger, ct) = (entry.Trigger, entry.Cts.Token);
        IDisposable? own = null;
        try
        {
            if (Fault(trigger) is { } fault)
            {
                entry.Why = fault;
                MuxConsole.WriteWarning($"[Daemon:{trigger.Id}] Does not run: {fault}.");
                return;
            }
            if (after is not null) await after;
            // A webhook request reaches one server only, so every server answers; everything else has one owner.
            bool webhook = string.Equals(trigger.Type, "webhook", StringComparison.OrdinalIgnoreCase);
            if (Shared && entry.Saved && !webhook)
                for (var now = Clock(); (own = DaemonStore.TryOwn(trigger.Id)) is null; now = Clock())
                {
                    entry.Since = now;
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                }
            ct.ThrowIfCancellationRequested();
            entry.Owned = true;
            if (!webhook) await Task.Yield();      // a webhook answers as soon as Start returns; the rest must not run under our lock
            if (entry.Since is not null)
            {
                DaemonHost.Sync();                 // it is free because the other process ended, or because it was removed or turned off there
                ct.ThrowIfCancellationRequested();
            }
            await ((trigger.Type ?? "").ToLowerInvariant() switch
            {
                "watch" => RunWatchLoop(trigger, ct),
                "cron" => RunCronLoop(entry, ct),
                "status" => RunStatusLoop(trigger, ct),
                "bridge" => RunBridgeLoop(trigger, ct),
                "webhook" => RunWebhookLoop(trigger, ct),
                _ => LogUnknownTrigger(trigger)
            });
        }
        catch (OperationCanceledException) { /* stopped */ }
        catch (Exception ex) { entry.Why = ex.Message; MuxConsole.WriteError($"[Daemon:{trigger.Id}] {ex.Message}"); }
        finally { entry.Ended = true; own?.Dispose(); }
    }

    /// <summary>What is missing or wrong in a trigger, so that it can never run, or null. Known before the start line is written.</summary>
    private string? Fault(DaemonTrigger t)
    {
        switch ((t.Type ?? "").ToLowerInvariant())
        {
            case "cron":
                if (string.IsNullOrWhiteSpace(t.Schedule)) return "it has no schedule";
                if (CronExpression.Parse(t.Schedule) is not { } cron) return $"its schedule \"{t.Schedule}\" is not valid";
                return cron.GetNextOccurrence(Clock()) is null ? $"its schedule \"{t.Schedule}\" never comes" : null;
            case "watch":
                if (string.IsNullOrWhiteSpace(t.Path)) return "it has no path";
                return string.IsNullOrEmpty(Path.GetDirectoryName(t.Path)) || string.IsNullOrEmpty(Path.GetFileName(t.Path)) ? $"its path \"{t.Path}\" is not a folder and a file pattern" : null;
            case "status": return string.IsNullOrWhiteSpace(t.Check) ? "it has no check" : null;
            case "bridge": return string.IsNullOrWhiteSpace(t.Command) ? "it has no command" : null;
            case "webhook": return string.IsNullOrWhiteSpace(t.Id) ? "it has no id" : null;
            default: return $"its type \"{t.Type}\" is not known";
        }
    }

    private string FreeId(string prefix)
    {
        for (int n = 1; ; n++)
            if (!_entries.ContainsKey(prefix + n) && !_config.Triggers.Any(t => string.Equals(t.Id, prefix + n, StringComparison.OrdinalIgnoreCase))) return prefix + n;
    }

    /// <summary>
    /// Add and start a trigger for this session only (not saved). Returns its id, or null when the daemon isn't started,
    /// the type is unsupported ("cron", "watch" and "webhook" are) or the id is taken.
    /// </summary>
    public string? AddTriggerRuntime(DaemonTrigger trigger)
    {
        if (!IsStarted) { MuxConsole.WriteWarning("[daemon] Not started yet; cannot add a runtime trigger."); return null; }
        if ((trigger.Type ?? "").ToLowerInvariant() is not ("cron" or "watch" or "webhook"))
        {
            MuxConsole.WriteWarning($"[daemon] Runtime add supports cron|watch|webhook (got '{trigger.Type}').");
            return null;
        }
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(trigger.Id)) trigger.Id = FreeId("rt");
            else if (FindTrigger(trigger.Id) is not null) { MuxConsole.WriteWarning($"[daemon] A trigger named {trigger.Id} already exists."); return null; }
            Begin(trigger, saved: false);
            return trigger.Id;
        }
    }

    /// <summary>Stop a trigger of this session by id. False when there is none; a saved one is muted or removed instead.</summary>
    public bool CancelTrigger(string id)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue((id ?? "").Trim(), out var entry) || entry.Saved) return false;
            _entries.TryRemove(entry.Trigger.Id, out _);
            Cancel(entry);
            return true;
        }
    }

    /// <summary>End what a saved trigger is doing now; it goes on with its schedule.</summary>
    internal void StopRun(string id)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry)) return;
            Cancel(entry);
            Begin(entry.Trigger, entry.Saved, after: entry.Work);
        }
    }

    internal IEnumerable<DaemonTrigger> SessionTriggers() => _entries.Values.Where(e => !e.Saved).Select(e => e.Trigger);

    /// <summary>A configured or runtime trigger by id.</summary>
    internal DaemonTrigger? FindTrigger(string id) => _config.Triggers.Concat(SessionTriggers())
        .FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>What a trigger does right now: "on", "muted", <see cref="Elsewhere"/>, "stopped" with the reason, or why it does not run here.</summary>
    internal string StateOf(DaemonTrigger t)
    {
        if (t.Muted) return "muted";
        if (!_entries.TryGetValue(t.Id, out var entry)) return (Shared ? DaemonHost.WhyNot(t) : null) ?? "stopped";
        return entry.Ended ? "stopped: " + (entry.Why ?? "it ended, see /logs") : entry.Owned ? "on" : Elsewhere;
    }

    /// <summary>Snapshot of all known triggers: saved + of this session, with a flag.</summary>
    public IReadOnlyList<(string Id, string Type, string Detail, bool Runtime)> ListTriggers() =>
        [.. _config.Triggers.Select(t => (t.Id, t.Type, TriggerDetail(t), false)), .. SessionTriggers().Select(t => (t.Id, t.Type, TriggerDetail(t), true))];

    /// <summary>False when the trigger must not fire now: muted, or turned off or removed by another process a moment ago.</summary>
    private bool MayFire(DaemonTrigger trigger, CancellationToken ct)
    {
        if (Shared) DaemonHost.Sync();
        ct.ThrowIfCancellationRequested();
        return !trigger.Muted;
    }

    /// <summary>Routine notes of a trigger: in the daemon lane of the web page, and only in /logs of a terminal. A muted one is silent:
    /// the time it names would not come.</summary>
    private static void Note(DaemonTrigger trigger, string text, bool success = false)
    {
        if (trigger.Muted) return;
        text = $"[Daemon:{trigger.Id}] {text}";
        if (!MuxConsole.StdioMode) { MuxConsole.LogOnly("info", text); return; }
        using (MuxConsole.BeginServeOrigin("daemon", $"daemon:{trigger.Id}"))
            if (success) MuxConsole.WriteSuccess(text); else MuxConsole.WriteMuted(text);
    }

    /// <summary>
    /// Wait for the next time of a schedule. It looks at the clock again and again, so a change to or from
    /// summer time, a corrected clock or a computer that slept neither shifts the run nor makes it happen twice.
    /// False when the clock was set back by more than a minute: the next time has to be worked out again.
    /// </summary>
    private async Task<bool> WaitUntil(DateTime due, CancellationToken ct)
    {
        for (var now = Clock(); now < due;)
        {
            var rest = due - now;
            await Wait(rest < TimeSpan.FromMinutes(1) ? rest : TimeSpan.FromMinutes(1), ct);
            var seen = now;
            now = Clock();
            if (seen - now > TimeSpan.FromMinutes(1)) return false;
        }
        return true;
    }
}
