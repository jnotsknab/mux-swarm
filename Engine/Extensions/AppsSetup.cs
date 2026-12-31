using System.Text.Json;
using System.Text.Json.Nodes;

namespace MuxSwarm.Engine.Extensions;

/// <summary>
/// <c>/apps on</c>: extensions on, and the lead agent gets the <c>Apps</c> tools. A setup made before apps existed has
/// neither; new ones get both from <c>/setup</c>.
/// </summary>
internal static class AppsSetup
{
    /// <summary>Add <c>Apps</c> to the agent named <paramref name="agent"/>, or to the default one. Everything else in the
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
        if (servers.Any(s => string.Equals((string?)s, AppTools.Server, StringComparison.OrdinalIgnoreCase))) return (null, name);
        servers.Add(AppTools.Server);
        return (swarm.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), name);
    }

    internal static void Run(string? agent)
    {
        if (ServeThreads.IsChild) { MuxConsole.WriteWarning("Type this in the main conversation: the web page and its apps belong to it."); return; }
        agent ??= SingleAgentOrchestrator.AgentDef?.Name;             // the agent the user talks to; before one was chosen, the default one
        try
        {
            var (text, name) = Grant(File.ReadAllText(PlatformContext.SwarmPath), agent);
            if (name is null) { MuxConsole.WriteWarning(agent is null ? "Swarm.json has no default agent." : $"No agent is named {agent}."); return; }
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
            MuxConsole.WriteSuccess(was && text is null ? $"Apps are already on for {name}."
                : $"Apps are on: {name} can build and open apps, arrange panels and change the look. It has these tools from its next session on (/qc, then go on).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { MuxConsole.WriteWarning("Apps were not turned on: " + ex.Message); }
    }
}
