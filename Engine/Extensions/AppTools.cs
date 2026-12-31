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
        return ServeThreads.IsChild ? await ExtensionLink.UseAsync(app, tool, args, cancellationToken) : await UseHere(app, tool, args, cancellationToken);
    }

    /// <summary>Run a tool of <paramref name="app"/>, or describe its tools.</summary>
    internal static async Task<string> UseHere(string app, string? tool, JsonElement args, CancellationToken ct)
    {
        var tools = ExtensionRegistry.Loaded.Extensions.FirstOrDefault(e => e.Name == app)?.Tools ?? [];
        if (ExtensionHost.Running.FirstOrDefault(p => p.Name == app && p.IsRunning) is not { } process || tools.Count == 0)
            return $"FAILED: {app} is not open or has no tools.{(ExtensionHub.Find(app) is { Errors.Count: > 0 } row ? " " + string.Join("; ", row.Errors) + "." : "")} Open apps with tools: "
                + string.Join(", ", ExtensionRegistry.Loaded.Extensions.Where(e => e.Tools.Count > 0 && ExtensionHost.Running.Any(p => p.Name == e.Name && p.IsRunning)).Select(e => e.Name).DefaultIfEmpty("none")) + "." + ExtensionHub.Known();
        if (tools.FirstOrDefault(t => t.Name == tool) is not { } spec)
            return string.Join("\n", tools.Select(t => $"{t.Name}: {t.Description} Arguments: {(t.Parameters.ValueKind == JsonValueKind.Object ? t.Parameters.GetRawText() : "{}")}"));
        var reply = await process.RequestAsync("tool/call", new { name = spec.Name, arguments = args.ValueKind == JsonValueKind.Object ? args : JsonSerializer.SerializeToElement(new { }) },
            TimeSpan.FromSeconds(spec.TimeoutSeconds ?? ExtensionRegistry.DefaultToolTimeoutSeconds), ct);
        if (reply.ValueKind != JsonValueKind.Object) return "FAILED: no answer" + (process.LastOutput is { Length: > 0 } said ? ". Last output: " + said : "");
        if (reply.TryGetProperty("error", out var error)) return "FAILED: " + (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var m) ? m.ToString() : error.ToString());
        return reply.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object && result.TryGetProperty("content", out var content)
            ? content.ValueKind == JsonValueKind.String ? content.GetString()! : content.GetRawText() : "FAILED: the answer has no content";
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
