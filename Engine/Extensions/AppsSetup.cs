using System.Text.Json;
using System.Text.Json.Nodes;

namespace MuxSwarm.Engine.Extensions;

/// <summary>
/// <c>/extensions on</c>: extensions on, and the lead agent gets the tools for them. A setup made before apps existed has
/// neither; new ones get both from <c>/setup</c>.
/// </summary>
internal static class AppsSetup
{
    /// <summary>Add <c>Extensions</c> to the agent named <paramref name="agent"/>, or to the default one. Everything else in the
    /// file stays. Returns the changed text and the agent's name; the text is null when it already had them.</summary>
    internal static (string? Text, string? Agent) Grant(string swarmJson, string? agent = null)
    {
        if (JsonNode.Parse(swarmJson, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) is not JsonObject swarm) return (null, null);
        var single = swarm["singleAgent"] as JsonObject;
        var target = agent is null ? single
            : (swarm["agents"] as JsonArray ?? []).OfType<JsonObject>().Prepend(single)
                .FirstOrDefault(a => string.Equals((string?)a?["name"], agent, StringComparison.OrdinalIgnoreCase));
        if (target is null) return (null, null);
        var name = (string?)target["name"] ?? "the default agent";
        if (target["mcpServers"] is not JsonArray servers) target["mcpServers"] = servers = [];
        if (servers.Any(s => AppTools.IsServer((string?)s))) return (null, name);
        servers.Add(AppTools.Server);
        return (swarm.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), name);
    }

    /// <summary>The agents a conversation can run with whose settings do not give them the tools for extensions.</summary>
    internal static string[] WithoutTools()
    {
        try { return [.. CliCmdUtils.LeadAgentChoices().Where(d => d.ToolFilter([new Probe()]).Count == 0).Select(d => d.Name)]; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    /// <summary>Stands for <c>app_open</c> while extensions are off and the tool itself does not exist.</summary>
    private sealed class Probe : Microsoft.Extensions.AI.AITool { public override string Name => AppTools.OpenName; }

    /// <summary>Does it and says so in the conversation.</summary>
    internal static void Run(string? agent)
    {
        var (ok, message) = TurnOn(agent);
        if (ok) MuxConsole.WriteSuccess(message); else MuxConsole.WriteWarning(message);
    }

    /// <summary>Extensions on, and the tools for the agent named <paramref name="agent"/> (null: the one the user talks to).</summary>
    internal static (bool Ok, string Message) TurnOn(string? agent)
    {
        if (ServeThreads.IsChild) return (false, "Type this in the main conversation: the web page and its extensions belong to it.");
        agent ??= SingleAgentOrchestrator.AgentDef?.Name;             // the agent the user talks to; before one was chosen, the default one
        try
        {
            var (text, name) = Grant(File.ReadAllText(PlatformContext.SwarmPath), agent);
            if (name is null) return (false, agent is null ? "Swarm.json has no default agent." : $"No agent is named {agent}.");
            if (text is not null)
            {
                ConfigFile.Write(PlatformContext.SwarmPath, text);
                App.SwarmConfig = Setup.Setup.LoadSwarm();
            }
            // The lead's definition is read once and kept: the next session must see the new one.
            if (SingleAgentOrchestrator.AgentDef is { } lead && CliCmdUtils.LeadAgentChoices().FirstOrDefault(d => d.Name == lead.Name) is { } fresh)
                SingleAgentOrchestrator.AgentDef = fresh;
            bool was = App.Config.Extensions.Enabled;
            if (!was)
            {
                ExtensionHub.SaveConfig(root => root.Section("extensions")["enabled"] = true);
                App.Config.Extensions.Enabled = true;
                App.LoadExtensions(announce: false);
            }
            return (true, was && text is null ? $"Extensions are already on for {name}."
                : $"Extensions are on: {name} can build and open them, arrange panels and change the look. It has these tools from its next session on (/qc, then go on).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return (false, "Extensions were not turned on: " + ex.Message); }
    }
}
