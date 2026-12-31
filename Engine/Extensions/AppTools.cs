using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace MuxSwarm.Engine.Extensions;

/// <summary>The agent's tools for mini apps and the page layout. Agents get them by listing <c>Apps</c> in mcpServers.</summary>
internal static class AppTools
{
    internal const string Server = "Apps", OpenName = "app_open", LayoutName = "ui_layout";

    internal static IEnumerable<AITool> Build()
    {
        if (App.Config?.Extensions is not { Enabled: true }) return [];
        return
        [
            AIFunctionFactory.Create(Open, OpenName,
                $"Turn on (or reload) the mini app in {ExtensionHub.AppsDirectory}/<name> and report whether the web page really drew it. " +
                "Write the app's files with your file tools first; read the mini-apps skill. Errors are also in the folder's errors.log."),
            AIFunctionFactory.Create(Layout, LayoutName,
                "Read or change the panels of the web UI. ops is a JSON array, e.g. [{\"op\":\"open\",\"panel\":\"log\",\"side\":\"bottom\",\"target\":\"chat\"}]; " +
                "ops: " + string.Join(", ", ExtensionLayout.Ops) + ". open puts a panel in a tile; {op:dock,panel,side:left|right|bottom} pins it to the " +
                "window edge in every workspace; {op:float|max|close|focus,panel}; {op:move,panel,target,where:left|right|top|bottom|center}; " +
                "{op:resize,panel,size:0-1}; {op:workspace,n:0-3}; {op:arrange,preset:dwindle|master|columns|grid}. Omit ops to read the current layout."),
        ];
    }

    private static async Task<string> Open([Description("The app's folder name")] string name, CancellationToken cancellationToken)
    {
        var r = await ExtensionHub.OpenAsync(name, byUser: false, ct: cancellationToken);
        return (r.Ok ? "OK: " : "FAILED: ") + r.Message;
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
