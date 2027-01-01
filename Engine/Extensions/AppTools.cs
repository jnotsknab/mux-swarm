using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace MuxSwarm.Engine.Extensions;

/// <summary>The agent's tools for extensions, the page layout and the look. Agents get them by listing <c>Extensions</c> in
/// mcpServers, or <c>Apps</c>, the name that setups made before have saved.</summary>
internal static class AppTools
{
    internal const string Server = "Extensions", OldServer = "Apps", OpenName = "app_open", UseName = "app_tool", LayoutName = "ui_layout", LookName = "ui_look";

    /// <summary>True for both names of this group in <c>mcpServers</c>.</summary>
    internal static bool IsServer(string? name) =>
        string.Equals(name, Server, StringComparison.OrdinalIgnoreCase) || string.Equals(name, OldServer, StringComparison.OrdinalIgnoreCase);

    internal static IEnumerable<AITool> Build()
    {
        if (App.Config?.Extensions is not { Enabled: true }) return [];
        return
        [
            AIFunctionFactory.Create(Open, OpenName,
                $"Turn on (or reload) the extension in {ExtensionHub.AppsDirectory}/<name> and report whether the web page really drew it. " +
                "Write its files with your file tools first; read the extensions skill. Errors are also in the folder's errors.log. An installed extension is opened by its name too, and so are those included with Mux: "
                + string.Join(", ", ExtensionGallery.List().Select(i => $"{i.Name} ({i.Title})")) + ". The tools an extension brings are used with app_tool. " +
                (ExtensionGallery.List().Any(i => i.Name == "jobs") ? "\"Do this in the background\" means jobs: open it and add each task; it tells the user when each one is done. " : "") + "An extension may show other sites, play video, bring a theme, or watch something on this computer. For a loose wish about Mux (\"spice it up\", \"I want to see X while you work\") read the mux-guide skill first."),
            AIFunctionFactory.Create(Use, UseName,
                "Use a tool of an open extension by name, also one opened after this session began. Omit tool to list its tools and their arguments."),
            AIFunctionFactory.Create(Layout, LayoutName,
                "Read or change the panels of the web UI, or the tiles when the user is at the terminal. ops is a JSON array, e.g. [{\"op\":\"open\",\"panel\":\"log\",\"side\":\"bottom\",\"target\":\"chat\"}]; " +
                "ops: " + string.Join(", ", ExtensionLayout.Ops) + ". open puts a panel in a tile; {op:dock,panel,side:left|right|bottom} pins it to the " +
                "window edge in every workspace; {op:float|max|close|focus,panel}; {op:move,panel,target,where:left|right|top|bottom|center}; " +
                "{op:resize,panel,size:0-1}; {op:workspace,n:0-3}; {op:arrange,preset:dwindle|master|columns|grid}. Omit ops to read the current layout. " +
                "It moves panels only: colours, fonts and sizes are ui_look. What to do with a loose wish is in the mux-guide skill."),
            AIFunctionFactory.Create(Look, LookName,
                "Read or change how the whole web UI looks, live in the user's page. changes is a JSON object, e.g. {\"theme\":\"nord\",\"fontSize\":16}; omit it to read what is on and the list of themes. " +
                "Keys: theme (an id or name from the list), scheme (light|dark|system), background, text, accent (#rrggbb, over the theme), readingFont, interfaceFont, codeFont (a font name), " +
                "fontSize (11-22, standard 14), lineHeight, spacing, readingWidth (narrow|comfortable|wide), flat, menuOpacity, messageBoxOpacity, messageTimes, agentNames, topBar (true|false), motion (full|less|system). " +
                "null puts a key back to the standard. {\"undo\":true} takes back what your last turn that changed the page did, look and panels. The user sees a notice with Undo in the bottom line. " +
                "For a look of its own (message style, sidebar, background, effects) write a theme: skill extensions, then app_open, then theme here. For a loose wish (\"make it mine\", \"too bright\") read the mux-guide skill first."),
        ];
    }

    private static async Task<string> Open([Description("The extension's folder name")] string name, CancellationToken cancellationToken)
    {
        var r = ServeThreads.IsChild ? await ExtensionLink.OpenAsync(name, cancellationToken) : await ExtensionGallery.OpenForAgentAsync(name, cancellationToken);
        if (!r.Ok) return "FAILED: " + r.Message;
        if (r.State == "on" && AppsInTerminal.Active && ExtensionRegistry.Loaded.Extensions.FirstOrDefault(e => e.Name == name)?.Process is not null)
            return await AppsInTerminal.ShowAsync(name, "right", cancellationToken) is { } why ? "OK: it runs, but " + why
                : "OK: it is on the user's screen, in a tile next to the conversation" + ExtensionHub.Tools(name);
        return "OK: " + r.Message;
    }

    private static async Task<string> Look([Description("JSON object of changes; omit to read")] string? changes = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(changes)) return AppsInTerminal.Active ? AppsInTerminal.Look(null) : await ExtensionLook.AskAsync(null, ct: cancellationToken);
        try
        {
            using var doc = JsonDocument.Parse(changes);
            if (AppsInTerminal.Active) return AppsInTerminal.Look(doc.RootElement);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? await ExtensionLook.AskAsync(doc.RootElement.Clone(), ct: cancellationToken) : "FAILED: changes must be a JSON object";
        }
        catch (JsonException ex) { return "FAILED: changes is not JSON: " + ex.Message; }
    }

    private static async Task<string> Use([Description("The extension's name")] string app, [Description("One of its tools; omit to list them")] string? tool = null,
        [Description("The tool's arguments as a JSON object")] string? arguments = null, CancellationToken cancellationToken = default)
    {
        JsonElement args = default;
        if (!string.IsNullOrWhiteSpace(arguments))
            try { using var doc = JsonDocument.Parse(arguments); args = doc.RootElement.Clone(); }
            catch (JsonException ex) { return "FAILED: arguments is not JSON: " + ex.Message; }
        var open = ServeThreads.IsChild ? await ExtensionLink.ToolsAsync(app, cancellationToken) : OpenTools(app);
        if (open is null) return "FAILED: the main process did not answer";
        var allowed = open.Tools.Select(row => (row.Extension, row.Spec, Tool: Bind(row))).Where(t => Allowed(t.Tool, open.Apps.Contains(t.Extension))).ToList();
        var mine = allowed.Where(t => t.Extension == app).ToList();
        if (mine.Count == 0)
            return $"FAILED: {app} is not open, has no tools, or is not available to you.{open.Note} Open extensions with tools: "
                + string.Join(", ", allowed.Select(t => t.Extension).Distinct().DefaultIfEmpty("none")) + ".";
        var chosen = mine.FirstOrDefault(t => t.Spec.Name == tool);
        if (chosen.Tool is null)
            return string.Join("\n", mine.Select(t => $"{t.Spec.Name}: {t.Spec.Description} Arguments: {(t.Spec.Parameters.ValueKind == JsonValueKind.Object ? t.Spec.Parameters.GetRawText() : "{}")}"));
        // Under its own name and through the same gates as a direct call, in the process where this agent runs.
        var values = args.ValueKind == JsonValueKind.Object ? args.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value) : [];
        var context = new FunctionInvocationContext { Function = chosen.Tool, Arguments = new AIFunctionArguments(values) };
        return (await ToolInterceptor.InvokeAsync(context, cancellationToken))?.ToString() ?? "";
    }

    /// <summary>A tool of a running extension.</summary>
    internal sealed record Row(string Extension, ExtensionToolSpec Spec);

    /// <summary>Every tool that runs in this process, which extensions are extensions from the apps folder, and what to say when <c>app</c> has none.</summary>
    internal sealed record OpenSet(List<Row> Tools, HashSet<string> Apps, string Note);

    internal static OpenSet OpenTools(string app)
    {
        var loaded = ExtensionRegistry.Loaded.Extensions.Where(e => ExtensionHost.Running.Any(p => p.Name == e.Name && p.IsRunning)).ToList();
        var errors = ExtensionHub.Find(app) is { Errors.Count: > 0 } row ? " " + string.Join("; ", row.Errors) + "." : "";
        return new([.. loaded.SelectMany(e => e.Tools.Select(t => new Row(e.Name, t)))],
            [.. loaded.Where(e => ExtensionHub.IsApp(e.Name, e.Dir)).Select(e => e.Name)], errors + ExtensionHub.Known());
    }

    private static ExtensionTool Bind(Row row)
    {
        var process = ExtensionHost.Running.FirstOrDefault(p => p.Name == row.Extension && p.IsRunning);
        if (process is null)                                    // a thread: opened in the main process after this one started
        {
            process = ExtensionProcess.Remote(row.Extension);
            process.Scope = ExtensionHost.ScopeOf(row.Extension, ExtensionHub.Config().Extensions.Agents);
        }
        return new ExtensionTool(process, row.Spec);
    }

    /// <summary>What a direct call would need: the agent is in the extension's scope, and has the tool by its own settings
    /// or by the manifest. Listing the group stands for what was opened from the apps folder, which has no entry there.</summary>
    private static bool Allowed(ExtensionTool tool, bool app)
    {
        var agent = State.HookWorker.Caller().Agent;
        if (ExtensionTool.InScopeFor([tool], agent).Count == 0) return false;
        if (app || ExtensionTool.IsGranted(tool, agent)) return true;
        if (agent is null || App.SwarmConfig is not { } swarm) return false;
        bool Has(string? name, List<string> servers, List<string> patterns) =>
            string.Equals(name, agent, StringComparison.OrdinalIgnoreCase) && Common.ApplyToolFilter([tool], servers, patterns, agentName: agent).Count > 0;
        return (swarm.SingleAgent is { } single && Has(single.Name, single.McpServers, single.ToolPatterns))
            || swarm.Agents.Any(a => Has(a.Name, a.McpServers, a.ToolPatterns));
    }

    private static async Task<string> Layout([Description("JSON array of operations; omit to read")] string? ops = null, CancellationToken cancellationToken = default)
    {
        bool terminal = AppsInTerminal.Active;
        if (string.IsNullOrWhiteSpace(ops))
            return terminal ? $"The user is at the terminal. {AppsInTerminal.Tiles(["list"])}\nPanels: chat, sessions, log, file <path>, and the terminal view of an extension: <name>/<panel>" : JsonSerializer.Serialize(ExtensionLayout.Read());
        if (!terminal && ExtensionHub.Pages() == 0) return "FAILED: no web page is open, and there is no full-screen terminal";
        try
        {
            using var doc = JsonDocument.Parse($"{{\"ops\":{ops}}}");
            if (terminal) return await AppsInTerminal.ApplyAsync(doc.RootElement.GetProperty("ops"), cancellationToken) is { } no ? "FAILED: " + no : "OK: done in the terminal";
            return ExtensionLayout.Apply("agent", doc.RootElement) is { } why ? "FAILED: " + why : "OK: sent to the open pages";
        }
        catch (JsonException ex) { return "FAILED: ops is not JSON: " + ex.Message; }
    }
}
