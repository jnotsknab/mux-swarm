using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace MuxSwarm.Engine.Extensions;

/// <summary>The agent's tools for mini apps and the page layout. Agents get them by listing <c>Apps</c> in mcpServers.</summary>
internal static class AppTools
{
    internal const string Server = "Apps", OpenName = "app_open", UseName = "app_tool", LayoutName = "ui_layout";

    internal static IEnumerable<AITool> Build()
    {
        if (App.Config?.Extensions is not { Enabled: true }) return [];
        return
        [
            AIFunctionFactory.Create(Open, OpenName,
                $"Turn on (or reload) the mini app in {ExtensionHub.AppsDirectory}/<name> and report whether the web page really drew it. " +
                "Write the app's files with your file tools first; read the mini-apps skill. Errors are also in the folder's errors.log. An app the user kept is opened by its name too. An app's own tools are used with app_tool."),
            AIFunctionFactory.Create(Use, UseName,
                "Use a tool of an open app or extension by name, also one opened after this session began. Omit tool to list its tools and their arguments."),
            AIFunctionFactory.Create(Layout, LayoutName,
                "Read or change the panels of the web UI. ops is a JSON array, e.g. [{\"op\":\"open\",\"panel\":\"log\",\"side\":\"bottom\",\"target\":\"chat\"}]; " +
                "ops: " + string.Join(", ", ExtensionLayout.Ops) + ". open puts a panel in a tile; {op:dock,panel,side:left|right|bottom} pins it to the " +
                "window edge in every workspace; {op:float|max|close|focus,panel}; {op:move,panel,target,where:left|right|top|bottom|center}; " +
                "{op:resize,panel,size:0-1}; {op:workspace,n:0-3}; {op:arrange,preset:dwindle|master|columns|grid}. Omit ops to read the current layout."),
        ];
    }

    private static async Task<string> Open([Description("The app's folder name")] string name, CancellationToken cancellationToken)
    {
        var r = ServeThreads.IsChild ? await ExtensionLink.OpenAsync(name, cancellationToken)
            : await ExtensionHub.OpenAsync(name, byUser: false, ct: cancellationToken);
        return (r.Ok ? "OK: " : "FAILED: ") + r.Message;
    }

    private static async Task<string> Use([Description("The app's name")] string app, [Description("One of its tools; omit to list them")] string? tool = null,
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
            return $"FAILED: {app} is not open, has no tools, or is not available to you.{open.Note} Open apps with tools: "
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

    /// <summary>Every tool that runs in this process, which extensions are mini apps, and what to say when <c>app</c> has none.</summary>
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
    /// or by the manifest. Listing <c>Apps</c> stands for the mini apps, which have no entry there.</summary>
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

    private static string Layout([Description("JSON array of operations; omit to read")] string? ops = null)
    {
        if (string.IsNullOrWhiteSpace(ops)) return JsonSerializer.Serialize(ExtensionLayout.Read());
        try
        {
            using var doc = JsonDocument.Parse($"{{\"ops\":{ops}}}");
            return ExtensionLayout.Apply("agent", doc.RootElement) is { } why ? "FAILED: " + why : "OK: sent to the open pages";
        }
        catch (JsonException ex) { return "FAILED: ops is not JSON: " + ex.Message; }
    }
}
