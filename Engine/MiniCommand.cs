namespace MuxSwarm.Engine;

/// <summary><c>/mini [on|off]</c>: show or set mini mode (persisted to config.json as <c>minimal</c>).</summary>
internal static class MiniCommand
{
    /// <summary>True for <c>/mini</c> and <c>/mini &lt;arg&gt;</c>.</summary>
    internal static bool Matches(string input) =>
        input.Equals("/mini", StringComparison.OrdinalIgnoreCase)
        || input.StartsWith("/mini ", StringComparison.OrdinalIgnoreCase);

    /// <summary>Bare: toggle. <c>on</c>/<c>off</c>: set. <c>status</c>: print. Applies to the next session.</summary>
    internal static void Run(string input)
    {
        var parts = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        string arg = parts.Length > 1 ? parts[1].Trim().ToLowerInvariant() : "";
        if (arg == "status")
        {
            MuxConsole.WriteInfo($"Mini mode: {(MiniMode.Enabled ? "on" : "off")}. Set with /mini on|off.");
            return;
        }
        bool next = arg switch
        {
            "on" or "true" => true,
            "off" or "false" => false,
            "" => !MiniMode.Enabled,
            _ => MiniMode.Enabled,
        };
        if (arg is not ("" or "on" or "off" or "true" or "false"))
        {
            MuxConsole.WriteWarning($"Unknown /mini option '{arg}'. Use /mini on, /mini off or /mini status.");
            return;
        }
        MiniMode.Enabled = next;
        App.Config.Minimal = next;
        try { Common.SaveConfig(App.Config); }
        catch (Exception ex) { MuxConsole.WriteWarning($"Mini mode set for this run, but saving failed: {ex.Message}"); }
        if (next)
        {
            MuxConsole.WriteSuccess("Mini mode on (next session): short built-in prompt, shell + file tools only.");
            MuxConsole.WriteMuted("No BRAIN/MEMORY, rules, skills, MCP or delegation. Single-agent only (/swarm, /pswarm, /teams, /giga are off while it is on).");
        }
        else
            MuxConsole.WriteSuccess("Mini mode off (next session): full prompt and tools.");
    }
}
