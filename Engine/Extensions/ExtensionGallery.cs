using System.Text.Json;

namespace MuxSwarm.Engine.Extensions;

/// <summary>
/// The apps that ship with Mux (<c>Runtime/gallery</c>). They are only files until the user opens one: then its folder
/// is copied into the mini apps folder and it is an ordinary mini app, with the same Keep, Close, Delete and Source.
/// </summary>
internal static partial class ExtensionGallery
{
    /// <summary>One entry of <c>gallery.json</c>, plus where the app is now. <c>Update</c>: a newer one ships than the copy
    /// here, and the user decides about it.</summary>
    internal sealed record Item(string Name, string Title, string Description, string? Needs = null, string? State = null, bool Update = false);

    /// <summary>Test seam.</summary>
    internal static string? DirectoryOverride;

    private static string Root => DirectoryOverride ?? Path.Combine(PlatformContext.BaseDirectory, "Runtime", "gallery");

    internal static IReadOnlyList<Item> List()
    {
        try
        {
            var items = JsonSerializer.Deserialize<List<Item>>(File.ReadAllText(Path.Combine(Root, "gallery.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
            var known = ExtensionHub.List();
            return [.. items.Where(i => Ships(i.Name)).Select(i => known.FirstOrDefault(k => k.Name == i.Name) is not { } here ? i with { State = "new" }
                : i with { State = here.State, Update = here.Kind == "app" && Offers(i.Name, here.State) })];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    /// <summary>Copy the app if it is not there yet, and open it. An app the user kept or changed is never
    /// overwritten; an untouched copy is brought up to date first (see <see cref="Refresh"/>).</summary>
    internal static async Task<ExtensionHub.AppResult> OpenAsync(string name, CancellationToken ct = default)
    {
        if (List().FirstOrDefault(i => i.Name == name) is not { } item) return new(false, $"no ready-made app is named {name}");
        if (item.State == "on")
        {
            // An app whose process ended is still listed as open: opening it again starts it again.
            var has = ExtensionRegistry.Loaded.Extensions.FirstOrDefault(e => e.Name == name)?.Process is not null;
            if (!has || ExtensionHost.Running.Any(p => p.Name == name && p.IsRunning))
            {
                ExtensionHub.ShowPanel(name);
                return new(true, "already open", "on");
            }
            ExtensionHub.Reload(name);
            return new(true, "started again", "on");
        }
        if (ExtensionHub.Find(name) is { Kind: "extension" }) return new(false, $"{name} is installed but not running; turn it on in the extensions list");
        Refresh(name);                                                 // also puts back a copy whose update was interrupted
        var target = Target(name);
        if (!File.Exists(Path.Combine(target, "extension.json")))
        {
            // Copied beside its place and then moved: a copy that stops halfway never looks like a finished app.
            if (Directory.Exists(target)) return new(false, $"{target} exists but is not an app; move it away first");
            try
            {
                Build(name, Beside(name, "part"));
                Directory.Move(Beside(name, "part"), target);
                WriteRecord(name, Sources(name).ToDictionary(f => f.Key, f => Hash(f.Value)!));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(false, $"could not copy {name}: {ex.Message}"); }
        }
        return await ExtensionHub.OpenAsync(name, byUser: true, ct: ct);
    }
}

/// <summary><c>/apps</c>: list, open and close mini apps and the ready-made ones, in the terminal and anywhere else.</summary>
internal static class AppsCommand
{
    internal static bool Matches(string line) =>
        line.Equals("/apps", StringComparison.OrdinalIgnoreCase) || line.StartsWith("/apps ", StringComparison.OrdinalIgnoreCase);

    /// <summary>Open a ready-made, own or kept app because the user asked for it.</summary>
    internal static async Task<ExtensionHub.AppResult> OpenAsync(string name, CancellationToken ct = default)
    {
        if (!ExtensionHub.Config().Extensions.Enabled) return new(false, "Extensions are off: /set extensions.enabled on, then /refresh");
        bool gallery = ExtensionGallery.List().Any(i => i.Name == name) && ExtensionHub.Find(name) is null or { Kind: "app" };
        return gallery ? await ExtensionGallery.OpenAsync(name, ct) : await ExtensionHub.OpenAsync(name, byUser: true, ct: ct);
    }

    // The name as typed, in any case, or an app's title.
    private static string Named(IEnumerable<string> words)
    {
        string typed = string.Join(' ', words);
        return ExtensionGallery.List().FirstOrDefault(i => i.Name.Equals(typed, StringComparison.OrdinalIgnoreCase) || i.Title.Equals(typed, StringComparison.OrdinalIgnoreCase))?.Name
            ?? ExtensionHub.List().FirstOrDefault(i => i.Name.Equals(typed, StringComparison.OrdinalIgnoreCase))?.Name ?? typed;
    }

    internal static async Task RunAsync(string line, CancellationToken ct = default)
    {
        var args = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Skip(1).ToArray();
        if (!ExtensionHub.Config().Extensions.Enabled) { MuxConsole.WriteWarning("Extensions are off: /set extensions.enabled on, then /refresh"); return; }
        if (args.Length > 1 && args[0] is "open" or "close" or "update") args = [args[0], Named(args[1..])];
        if (args is ["open", var open])
        {
            var r = await OpenAsync(open, ct);
            if (!r.Ok) { MuxConsole.WriteWarning($"{open}: {r.Message}"); return; }
            if (ExtensionGallery.List().Any(i => i.Name == open && i.Update)) MuxConsole.WriteInfo($"An update of {open} is available: /apps update {open}");
            // Its first command opens its terminal view.
            var ext = ExtensionRegistry.Loaded.Extensions.FirstOrDefault(e => e.Name == open);
            if (ExtensionCommands.FirstOf(open) is { } command && ext?.Process is not null) await ExtensionCommands.RunAsync(command.Cmd, ct);
            else MuxConsole.WriteInfo($"{open} is open. It has no terminal view; use it in the web UI.");
            return;
        }
        if (args is ["close", var close]) { var r = ExtensionHub.Close(close); MuxConsole.WriteInfo($"{close}: {r.Message}"); return; }
        if (args is ["update", var update])
        {
            var r = await ExtensionGallery.UpdateAsync(update, ct);
            if (r.Ok) MuxConsole.WriteInfo(r.Message); else MuxConsole.WriteWarning(r.Message);
            return;
        }
        if (args.Length > 0) { MuxConsole.WriteInfo("Usage: /apps, /apps open <name>, /apps close <name>, /apps update <name>"); return; }
        var shipped = ExtensionGallery.List();
        foreach (var i in shipped)
        {
            MuxConsole.WriteInfo($"{i.Name,-14} {(i.State == "on" ? "open" : "ready"),-6} {i.Description}{(i.Needs is null ? "" : $" Needs {i.Needs}.")}");
            if (i.Update) MuxConsole.WriteInfo($"{"",-14} Update available: /apps update {i.Name}");
        }
        foreach (var a in ExtensionHub.List().Where(e => (e.Kind == "app" || ExtensionHub.IsKeptApp(e)) && shipped.All(i => i.Name != e.Name)))
            MuxConsole.WriteInfo($"{a.Name,-14} {(a.State != "on" ? a.State : a.Kind == "app" ? "open" : "kept"),-6} {a.Description}");
        MuxConsole.WriteMuted("Open one with /apps open <name>, or as a tile next to the conversation with /tiles.");
    }
}
