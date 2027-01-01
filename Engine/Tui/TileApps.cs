using MuxSwarm.Engine.Extensions;

namespace MuxSwarm.Engine.Tui;

/// <summary>An extension that can fill a tile, running or not.</summary>
/// <param name="View">The panel id its terminal view most likely has; the real one replaces it when it opens.</param>
/// <param name="Restarts">False for an installed one without a panel of its own: loading a saved layout does not start it.</param>
/// <param name="HasTerminalView">False when it is known before starting that only the web page can show it.</param>
internal sealed record TileApp(string Name, string Title, string Detail, string State, string Group, string View = "view",
    bool HasTerminalView = true, string? Command = null, bool Web = true, bool Restarts = true)
{
    /// <summary>Why it cannot be opened as a tile right now, or null. An extension is never trusted from here.</summary>
    internal string? Blocked => State switch
    {
        "not trusted" => $"{Title} is not trusted yet. Allow it in /extensions, then open it here.",
        "turned off" => $"{Title} is turned off. Turn it on in /extensions, then open it here.",
        "extensions off" => AppsCommand.Off,
        _ => HasTerminalView ? null : TileApps.NoTerminalView(this),
    };
}

/// <summary>Everything the tile picker and <c>/tiles open</c> can start, and starting it: the same path, trust and
/// approval rules as <c>/extensions open</c>.</summary>
internal static class TileApps
{
    internal const string Shipped = ExtensionCatalog.Included, Installed = ExtensionCatalog.Installed;

    /// <summary>Reads the folders; call it without holding the console lock. Tests replace it.</summary>
    internal static Func<IReadOnlyList<TileApp>> Load = Read;

    /// <summary>Start an app and ask for its terminal view. Null when asked, else why not. Tests replace it.</summary>
    internal static Func<string, CancellationToken, Task<string?>> Start = StartAsync;

    private static IReadOnlyList<TileApp> Read()
    {
        if (ExtensionHub.Config()?.Extensions is not { } config) return [];
        var shipped = ExtensionGallery.List();
        var apps = shipped.Select(i => new TileApp(i.Name, i.Title, i.Description + (i.Needs is null ? "" : $" Needs {i.Needs}."),
            config.Enabled ? State(i.State) : "extensions off", Shipped)).ToList();
        if (!config.Enabled) return apps;
        foreach (var row in ExtensionHub.List().Where(r => shipped.All(i => i.Name != r.Name)))
        {
            bool kept = ExtensionHub.IsKeptApp(row);
            if (row.Commands.Count == 0 && row.Components.Count == 0 && !row.Process) continue;   // themes and styles only
            var manifest = ExtensionHub.ReadManifest(row.Dir, out _);
            var panel = manifest?.Web?.Components?.FirstOrDefault(c => c.Slot == "panel");
            var command = manifest?.Commands?.FirstOrDefault()?.Name;
            string detail = row.Description ?? "";
            if (row.Kind != "app" && !kept && command is not null) detail = $"{detail} Runs /{command}.".TrimStart();
            apps.Add(new(row.Name, panel?.Title is { Length: > 0 } title ? title : row.Name, row.State == "error" && row.Errors.Count > 0 ? row.Errors[0] : detail,
                State(row.State), Installed, panel?.Id ?? "view", row.Process, command, panel is not null, row.Kind == "app" || kept));
        }
        return apps;
    }

    private static string State(string? state) => state switch
    {
        "on" => "on", "new" or "closed" => "ready", "untrusted" => "not trusted", "waiting" => "needs your OK", "disabled" => "turned off", _ => state ?? "",
    };

    /// <summary>Where an app without a terminal view can be used.</summary>
    internal static string NoTerminalView(TileApp app) => $"{app.Title} has no terminal view." + (!app.Web ? ""
        : " Use it in the web page: " + (App.ServePort > 0 ? $"http://{App.ServeBindAddress}:{App.ServePort}" : "mux-swarm --serve starts it."));

    /// <summary>Answer of <see cref="Start"/> for an app that runs but shows nothing in the terminal.</summary>
    internal const string NoView = "no view";

    private static async Task<string?> StartAsync(string name, CancellationToken ct)
    {
        var opened = await AppsCommand.OpenAsync(name, ct);
        if (!opened.Ok) return opened.Message;
        if (ExtensionPanels.All().Any(p => p.Extension == name)) return null;   // it opened its view by itself
        return ExtensionCommands.FirstOf(name) is { } command ? await ExtensionCommands.ShowAsync(command, ct) : NoView;
    }
}
