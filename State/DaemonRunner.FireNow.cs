using System.Collections.Concurrent;
using MuxSwarm.Engine;

namespace MuxSwarm.State;

public sealed partial class DaemonRunner
{
    internal enum ManualFire { Started, NotStarted, NoGoal, Busy }

    private readonly ConcurrentDictionary<string, byte> _manual = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A configured or runtime trigger by id.</summary>
    internal DaemonTrigger? FindTrigger(string id) => _config.Triggers.Concat(_runtimeTriggers.Values)
        .FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Run a trigger's goal now, outside its schedule. One manual run per trigger at a time.</summary>
    internal ManualFire FireNow(DaemonTrigger trigger)
    {
        if (!IsStarted) return ManualFire.NotStarted;
        if (string.IsNullOrWhiteSpace(trigger.Goal)) return ManualFire.NoGoal;
        if (!_manual.TryAdd(trigger.Id, 0)) return ManualFire.Busy;

        var goal = SubstituteGoalTemplate(trigger.Goal, new Dictionary<string, string>
        {
            ["{timestamp}"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            ["{id}"] = trigger.Id
        });
        HookWorker.Enqueue(new HookEvent
        {
            Event = "daemon_trigger",
            Agent = trigger.Agent ?? "Daemon",
            Summary = $"manual:{trigger.Id}",
            Text = goal,
            Timestamp = DateTimeOffset.UtcNow
        });

        // The run belongs to the daemon, not to the request that asked for it.
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(async () =>
            {
                try { await FireGoal(trigger, goal, _cts.Token); }
                catch (OperationCanceledException) { /* the daemon stopped */ }
                catch (Exception ex) { MuxConsole.WriteError($"[Daemon:{trigger.Id}] Manual run failed: {ex.Message}"); }
                finally { _manual.TryRemove(trigger.Id, out _); }
            });
        }
        return ManualFire.Started;
    }
}
