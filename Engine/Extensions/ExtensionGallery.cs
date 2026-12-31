using System.Text.Json;

namespace MuxSwarm.Engine.Extensions;

/// <summary>
/// The apps that ship with Mux (<c>Runtime/gallery</c>). They are only files until the user opens one: then its folder
/// is copied into the mini apps folder and it is an ordinary mini app, with the same Keep, Close, Delete and Source.
/// </summary>
internal static class ExtensionGallery
{
    /// <summary>One entry of <c>gallery.json</c>, plus where the app is now.</summary>
    internal sealed record Item(string Name, string Title, string Description, string? Needs = null, string? State = null);

    /// <summary>Test seam.</summary>
    internal static string? DirectoryOverride;

    private static string Root => DirectoryOverride ?? Path.Combine(PlatformContext.BaseDirectory, "Runtime", "gallery");

    internal static IReadOnlyList<Item> List()
    {
        try
        {
            var items = JsonSerializer.Deserialize<List<Item>>(File.ReadAllText(Path.Combine(Root, "gallery.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
            var known = ExtensionHub.List();
            return [.. items.Where(i => File.Exists(Path.Combine(Root, i.Name, "extension.json"))).Select(i => i with { State = known.FirstOrDefault(k => k.Name == i.Name)?.State ?? "new" })];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    /// <summary>Copy the app if it is not there yet, and open it. An app the user kept or changed is never overwritten.</summary>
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
        var target = Path.Combine(ExtensionHub.AppsDirectory, name);
        if (!File.Exists(Path.Combine(target, "extension.json")))
        {
            // Copied beside its place and then moved: a copy that stops halfway never looks like a finished app.
            if (Directory.Exists(target)) return new(false, $"{target} exists but is not an app; move it away first");
            var part = Path.Combine(ExtensionHub.AppsDirectory, "." + name + ".part");
            try
            {
                if (Directory.Exists(part)) Directory.Delete(part, recursive: true);
                Copy(Path.Combine(Root, name), part);
                // The shared Python helper is one file in the repo; each copy is complete without it, so Keep can move it anywhere.
                if (File.Exists(Path.Combine(part, "main.py"))) File.Copy(Path.Combine(Root, "_lib", "muxapp.py"), Path.Combine(part, "muxapp.py"), overwrite: true);
                Directory.Move(part, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(false, $"could not copy {name}: {ex.Message}"); }
        }
        return await ExtensionHub.OpenAsync(name, byUser: true, ct: ct);
    }

    private static void Copy(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, file);
            if (rel.Contains("__pycache__")) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(to, rel))!);
            File.Copy(file, Path.Combine(to, rel), overwrite: true);
        }
    }
}

/// <summary><c>/apps</c>: list, open and close mini apps and the ready-made ones, in the terminal and anywhere else.</summary>
internal static class AppsCommand
{
    internal static bool Matches(string line) =>
        line.Equals("/apps", StringComparison.OrdinalIgnoreCase) || line.StartsWith("/apps ", StringComparison.OrdinalIgnoreCase);

    internal static async Task RunAsync(string line, CancellationToken ct = default)
    {
        var args = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Skip(1).ToArray();
        if (!ExtensionHub.Config().Extensions.Enabled) { MuxConsole.WriteWarning("Extensions are off: /set extensions.enabled on, then /refresh"); return; }
        if (args is ["open", var open])
        {
            var gallery = ExtensionGallery.List().Any(i => i.Name == open) && ExtensionHub.Find(open) is null or { Kind: "app" };
            var r = gallery ? await ExtensionGallery.OpenAsync(open, ct) : await ExtensionHub.OpenAsync(open, byUser: true, ct: ct);
            if (!r.Ok) { MuxConsole.WriteWarning($"{open}: {r.Message}"); return; }
            // Its first command opens its terminal view.
            var ext = ExtensionRegistry.Loaded.Extensions.FirstOrDefault(e => e.Name == open);
            if (ExtensionCommands.Entries.FirstOrDefault(c => ExtensionCommands.Match(c.Cmd)?.Extension == open) is { Cmd: not null } command && ext?.Process is not null) await ExtensionCommands.RunAsync(command.Cmd, ct);
            else MuxConsole.WriteInfo($"{open} is open. It has no terminal view; use it in the web UI.");
            return;
        }
        if (args is ["close", var close]) { var r = ExtensionHub.Close(close); MuxConsole.WriteInfo($"{close}: {r.Message}"); return; }
        if (args.Length > 0) { MuxConsole.WriteInfo("Usage: /apps, /apps open <name>, /apps close <name>"); return; }
        foreach (var i in ExtensionGallery.List()) MuxConsole.WriteInfo($"{i.Name,-14} {(i.State == "on" ? "open" : "ready"),-6} {i.Description}{(i.Needs is null ? "" : $" Needs {i.Needs}.")}");
        foreach (var a in ExtensionHub.List().Where(e => (e.Kind == "app" || ExtensionHub.IsKeptApp(e)) && ExtensionGallery.List().All(i => i.Name != e.Name)))
            MuxConsole.WriteInfo($"{a.Name,-14} {(a.State != "on" ? a.State : a.Kind == "app" ? "open" : "kept"),-6} {a.Description}");
        MuxConsole.WriteMuted("Open one with /apps open <name>.");
    }
}
