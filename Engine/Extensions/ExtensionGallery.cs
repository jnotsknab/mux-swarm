using System.Text.Json;

namespace MuxSwarm.Engine.Extensions;

/// <summary>
/// The apps that ship with Mux (<c>Runtime/gallery</c>). They are only files until the user opens one: then its folder
/// is copied into the apps folder and it is an extension like any other, with the same Keep, Close, Delete and Source.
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
    internal static async Task<ExtensionHub.AppResult> OpenAsync(string name, CancellationToken ct = default, bool byUser = true)
    {
        // Each opening starts the app anew: two at once would end each other's process. The second one finds it open.
        if (!Ships(name)) return new(false, $"no extension named {name} comes with Mux");
        var turn = Turns.GetOrAdd(name, _ => new SemaphoreSlim(1));
        await turn.WaitAsync(ct);
        try { return await OpenNowAsync(name, byUser, ct); }
        finally { turn.Release(); }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Turns = new(StringComparer.Ordinal);

    private static async Task<ExtensionHub.AppResult> OpenNowAsync(string name, bool byUser, CancellationToken ct)
    {
        if (List().FirstOrDefault(i => i.Name == name) is not { } item) return new(false, $"no extension named {name} comes with Mux");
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
        if (ExtensionHub.Find(name) is { Kind: "extension" }) return new(false, $"{name} is installed but not running; turn it on in /extensions");
        if (PutInPlace(name) is { } why) return new(false, why);
        return await ExtensionHub.OpenAsync(name, byUser, ct: ct);
    }

    // Make sure the app's folder is there. One at a time, also between Mux processes: a second opener waits and finds it.
    private static string? PutInPlace(string name)
    {
        lock (ExtensionHub.Gate)
        {
            Refresh(name);                                             // also puts back a copy whose update was interrupted
            var target = Target(name);
            bool There() => File.Exists(Path.Combine(target, "extension.json"));
            FileStream? alone = null;
            for (int i = 0; i < 200 && !There() && (alone = Alone(name)) is null; i++) Thread.Sleep(50);
            using var held = alone;
            if (There())
                // A folder with this name that Mux did not make and the user never opened is somebody else's program.
                return ReadRecord(name) is null && !ExtensionHub.WasOpened(name) && Compare(name) is { Clean: false }
                    ? $"{target} is not the {name} that comes with Mux. Move it away first, or open it from the list of extensions if you trust it" : null;
            // Copied beside its place and then moved: a copy that stops halfway never looks like a finished app.
            if (Directory.Exists(target)) return $"{target} exists but is not an extension; move it away first";
            try
            {
                Build(name, Beside(name, "part"));
                // A virus scanner may still read what was just written: Move waits for it.
                if (ExtensionHub.Move(Beside(name, "part"), target) is { } busy) return $"could not copy {name}: {busy}";
                WriteRecord(name, Sources(name).ToDictionary(f => f.Key, f => Hash(f.Value)!));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"could not copy {name}: {ex.Message}"; }
            return null;
        }
    }

    /// <summary>For the agent's <c>app_open</c>: an app in the apps folder, a kept one, or a shipped one by its name.</summary>
    internal static Task<ExtensionHub.AppResult> OpenForAgentAsync(string name, CancellationToken ct) =>
        ExtensionHub.Config().Extensions.Enabled && ExtensionHub.Find(name) is null && List().Any(i => i.Name == name)
            ? OpenAsync(name, ct, byUser: false) : ExtensionHub.OpenAsync(name, byUser: false, ct: ct);
}

/// <summary>The parts of <c>/extensions</c> that open, close, update and turn on, in the terminal and anywhere else. <c>/apps</c> is
/// its old name: it still works, and nothing shows it any more.</summary>
internal static class AppsCommand
{
    internal static bool Matches(string line) =>
        line.Split(' ', 2)[0] is var word && (word.Equals("/extensions", StringComparison.OrdinalIgnoreCase) || word.Equals("/apps", StringComparison.OrdinalIgnoreCase));

    internal const string Off = "Extensions are off. /extensions on turns them on, also for the default agent.";

    /// <summary>Open a shipped, own or installed extension because the user asked for it.</summary>
    internal static async Task<ExtensionHub.AppResult> OpenAsync(string name, CancellationToken ct = default)
    {
        if (!ExtensionHub.Config().Extensions.Enabled) return new(false, Off);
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

    /// <summary>Runs <paramref name="line"/> when it is one of these parts; false leaves it to <see cref="CliCmdUtils.HandleExtensions"/>.</summary>
    internal static async Task<bool> TryRunAsync(string line, CancellationToken ct = default)
    {
        if (line.Split(' ', StringSplitOptions.RemoveEmptyEntries) is not [_, var verb, ..] || verb.ToLowerInvariant() is not ("open" or "close" or "update" or "on")) return false;
        await RunAsync(line, ct);
        return true;
    }

    private static async Task RunAsync(string line, CancellationToken ct)
    {
        var args = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Skip(1).ToArray();
        args[0] = args[0].ToLowerInvariant();
        if (args is ["on"] or ["on", _]) { AppsSetup.Run(args.ElementAtOrDefault(1)); return; }
        if (!ExtensionHub.Config().Extensions.Enabled) { MuxConsole.WriteWarning(Off); return; }
        if (args.Length > 1 && args[0] is "open" or "close" or "update") args = [args[0], Named(args[1..])];
        if (args is ["open", var open])
        {
            var r = await OpenAsync(open, ct);
            if (!r.Ok) { MuxConsole.WriteWarning($"{open}: {r.Message}"); return; }
            if (ExtensionGallery.List().Any(i => i.Name == open && i.Update)) MuxConsole.WriteInfo($"An update of {open} is available: /extensions update {open}");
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
        MuxConsole.WriteInfo($"Usage: /extensions {(args[0] == "on" ? "on [agent]" : args[0] + " <name>")}");
    }
}
