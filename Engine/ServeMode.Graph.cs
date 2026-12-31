using Microsoft.AspNetCore.Http;

namespace MuxSwarm.Engine;

public static partial class ServeMode
{
    /// <summary>POST /api/daemon/{id}/fire: run one trigger's goal now. Needs a running daemon.</summary>
    private static async Task HandleTriggerFire(HttpContext context)
    {
        var id = context.Request.RouteValues["id"]?.ToString() ?? "";
        var trigger = (App.Config.Daemon?.Triggers ?? []).FirstOrDefault(t =>
            string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
        if (trigger is null)
        {
            await WriteJson(context, 404, new { error = $"No such trigger: {id}" });
            return;
        }

        var result = App.DaemonRunner?.FireNow(trigger) ?? State.DaemonRunner.ManualFire.NotStarted;
        var (status, error) = result switch
        {
            State.DaemonRunner.ManualFire.Started => (202, (string?)null),
            State.DaemonRunner.ManualFire.NoGoal => (400, "This trigger has no goal to run."),
            State.DaemonRunner.ManualFire.Busy => (409, "This trigger is already running."),
            _ => (409, "Start the daemon first."),
        };
        await WriteJson(context, status, error is null ? new { id = trigger.Id, fired = true } : (object)new { error });
    }
}
