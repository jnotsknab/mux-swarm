using System.Text.Json;
using System.Text.Json.Nodes;

namespace MuxSwarm.Engine.Extensions;

/// <summary>
/// Extensions in the apps folder: extensions in <see cref="AppsDirectory"/>, loaded only once opened. Keep moves the folder to the
/// extensions folder; delete moves it to <c>apps/.trash</c>.
/// </summary>
internal static partial class ExtensionHub
{
    /// <summary>Test seams: the apps folder, the opened-apps file, the keep target and config saving.</summary>
    internal static string? AppsOverride, StateOverride, KeepOverride;
    internal static Action<Action<JsonObject>> SaveConfig = ConfigFile.Update;

    /// <summary><c>&lt;sandbox&gt;/apps</c> (agents write there with their normal file tools), else <c>&lt;install&gt;/Apps</c>.</summary>
    internal static string AppsDirectory => AppsOverride ?? Path.GetFullPath(
        string.IsNullOrWhiteSpace(Config()?.Filesystem?.SandboxPath)
            ? Path.Combine(PlatformContext.BaseDirectory, "Apps")
            : Path.Combine(Config().Filesystem.SandboxPath, "apps"));

    // Kept outside the sandbox, so writing files alone never turns an app on.
    internal static string StateDirectory => Path.GetDirectoryName(StatePath)!;
    private static string StatePath => StateOverride ?? Path.Combine(ExtensionRegistry.DefaultDirectory, "apps.state.json");

    /// <summary>Where an app or an extension with a web view keeps its files. Outside its own folder: saving never reloads
    /// it, and the files are still there after Keep, Delete or an update.</summary>
    internal static string DataDirectory(string name) => Path.Combine(KeepOverride ?? ExtensionRegistry.DefaultDirectory, ".data", name);

    /// <summary>Ask the pages to load the app and show its first panel.</summary>
    internal static void ShowPanel(string name)
    {
        var ext = ExtensionRegistry.Loaded.Extensions.FirstOrDefault(e => e.Name == name);
        Emit(new { type = "app_open", name, rev = Rev(name), component = ext?.Components.FirstOrDefault(c => c.Slot == "panel")?.Id });
    }

    private static readonly string TemplatesDirectory = Path.Combine(PlatformContext.BaseDirectory, "Runtime", "app-templates");

    private static StringComparison PathComparison => PlatformContext.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static bool IsAppDirectory(string dir) =>
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(dir)), Path.TrimEndingDirectorySeparator(AppsDirectory), PathComparison);

    private static IEnumerable<string> AppDirectories()
    {
        var root = AppsDirectory;
        if (!Directory.Exists(root)) return [];
        try
        {
            return Directory.GetDirectories(root)
                .Where(d => ExtensionRegistry.IsValidName(Path.GetFileName(d)) && File.Exists(Path.Combine(d, "extension.json"))).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private sealed class AppState
    {
        public HashSet<string> Opened { get; set; } = [];
        public HashSet<string> Approved { get; set; } = [];
        public HashSet<string> Kept { get; set; } = [];       // moved to the extensions by the user, still used as apps
    }

    private static AppState ReadState()
    {
        for (int attempt = 0; ; attempt++)
            try { return File.Exists(StatePath) ? JsonSerializer.Deserialize<AppState>(File.ReadAllText(StatePath)) ?? new() : new(); }
            catch (JsonException) { return new(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 20) return new();
                Thread.Sleep(25);                                      // another process is putting a new one in place
            }
    }

    private static void UpdateState(Action<AppState> change)
    {
        lock (Gate)
        {
            // Several Mux processes share this file: read, change and write it as one step, and never leave half of it behind.
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            using var alone = Patiently(() => new FileStream(StatePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            var state = ReadState();
            change(state);
            var next = StatePath + ".tmp";
            File.WriteAllText(next, JsonSerializer.Serialize(state));
            Patiently(() => { File.Move(next, StatePath, overwrite: true); return true; });
        }
    }

    private static T Patiently<T>(Func<T> act)
    {
        for (int attempt = 0; ; attempt++)
            try { return act(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 200) { Thread.Sleep(25); }
    }

    /// <summary>The user opened this app at some time.</summary>
    internal static bool WasOpened(string name) => ReadState() is var s && (s.Opened.Contains(name) || s.Approved.Contains(name));

    /// <summary>The user kept this app: it was moved to the extensions.</summary>
    internal static bool WasKept(string name) => ReadState().Kept.Contains(name);

    internal static bool IsOpened(string name) => ReadState().Opened.Contains(name);

    /// <summary>True when a sandbox or a gating extension is configured: each new app then needs the user's yes.</summary>
    internal static bool Gated(AppConfig config)
    {
        if (!string.Equals(config.Sandbox?.Backend ?? "host", "host", StringComparison.OrdinalIgnoreCase)) return true;
        var trusted = config.Extensions.Trusted ?? [];
        return ExtensionRegistry.Scan(ExtensionRegistry.SearchDirectories(config.Extensions), config.Extensions.Disabled)
            .Extensions.Any(e => e.Intercepts.Count > 0 && trusted.Contains(e.Name));
    }

    private static bool IsAllowed(AppConfig config, string name) => !Gated(config) || ReadState().Approved.Contains(name);

    private static IReadOnlyCollection<string> ClosedAppDirectories(AppConfig config)
    {
        var dirs = AppDirectories().ToList();
        if (dirs.Count == 0) return [];
        var state = ReadState();
        bool gated = Gated(config);
        // An app's name is its folder: a manifest claiming another name never loads.
        return dirs.Where(d => !state.Opened.Contains(Path.GetFileName(d)) || (gated && !state.Approved.Contains(Path.GetFileName(d)))
                || (ReadManifest(d, out _)?.Name is { } declared && declared != Path.GetFileName(d)))
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The names of the built-in templates.</summary>
    internal static IReadOnlyList<string> Templates => Directory.Exists(TemplatesDirectory)
        ? [.. Directory.GetDirectories(TemplatesDirectory).Select(d => Path.GetFileName(d)).Order(StringComparer.Ordinal)] : [];

    /// <summary>Result of an app action; <c>Rendered</c> is true only when a page said it drew the app.</summary>
    internal sealed record AppResult(bool Ok, string Message, string? State = null, bool Rendered = false);

    private static AppResult Fail(string message) => new(false, message);

    /// <summary>Copy a template into the apps folder.</summary>
    internal static AppResult Create(string name, string template = "blank")
    {
        if (!ExtensionRegistry.IsValidName(name)) return Fail("use lower-case letters, digits and dashes (max 32)");
        if (!Templates.Contains(template)) return Fail($"unknown template '{template}' (use {string.Join(", ", Templates)})");
        lock (Gate)
        {
            var target = Path.Combine(AppsDirectory, name);
            if (Directory.Exists(target) || ExtensionRegistry.Loaded.Extensions.Any(e => e.Name == name)) return Fail($"{name} already exists");
            var source = Path.Combine(TemplatesDirectory, template);
            var title = char.ToUpperInvariant(name[0]) + name[1..].Replace('-', ' ');
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(target, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.WriteAllText(to, File.ReadAllText(file).Replace("__NAME__", name).Replace("__TITLE__", title));
            }
        }
        return new(true, $"created {Path.Combine(AppsDirectory, name)}");
    }

    /// <summary>
    /// Turn an app on (or reload it) and wait for a page to say it drew it. <paramref name="byUser"/> is true when the
    /// user asked from the page, which is the approval a gated setup needs.
    /// </summary>
    internal static async Task<AppResult> OpenAsync(string name, bool byUser, int waitMs = 6000, CancellationToken ct = default)
    {
        var config = Config();
        if (!config.Extensions.Enabled) return Fail("extensions are off: /extensions on turns them on");
        if (!ExtensionRegistry.IsValidName(name)) return Fail("invalid name");
        var dir = Path.Combine(AppsDirectory, name);
        ExtensionGallery.Refresh(name);
        if (!Directory.Exists(dir))
            return Find(name) is { Kind: "extension" } kept ? await OpenInstalledAsync(kept, ct)
                : Fail($"{dir} does not exist.{Known()}");
        if (ReadManifest(dir, out var error) is not { } manifest)
        {
            LogError(dir, error ?? "extension.json is empty");
            return Fail(error ?? "extension.json is empty or missing");
        }
        if (manifest.Name is { } declared && declared != name) return Fail($"extension.json: name must be '{name}' (the folder name)");
        if (config.Extensions.Disabled.Contains(name)) return Fail($"{name} is turned off in /extensions");
        if (ExtensionRegistry.Loaded.Extensions.Any(e => e.Name == name && !IsAppDirectory(e.Dir)))
            return Fail($"an installed extension is already named {name}");
        UpdateState(s => { s.Opened.Add(name); if (byUser) s.Approved.Add(name); });
        StartWatching();
        if (!IsAllowed(config, name))
        {
            Changed(name);
            return new(true, "waiting for the user to turn this extension on in the web UI (a sandbox or approval gate is configured)", "waiting");
        }

        var waiter = new TaskCompletionSource<Report>(TaskCreationOptions.RunContinuationsAsynchronously);
        Waiters[name] = waiter;
        try
        {
            Reload(name);
            var row = Find(name)!;
            if (row.Errors.Count > 0)
            {
                foreach (var e in row.Errors) LogError(dir, e);
                return new(false, string.Join("; ", row.Errors), row.State);
            }
            ShowPanel(name);
            // A program that ends while we wait ends the wait: its last output is the answer then.
            var died = ExtensionHost.Running.FirstOrDefault(p => p.Name == name)?.Exited ?? new TaskCompletionSource().Task;
            Report? report = null;
            if (manifest.Web?.Components is { Count: > 0 } && Pages() > 0)
            {
                await Task.WhenAny(waiter.Task, died, Task.Delay(waitMs, ct));
                if (waiter.Task.IsCompleted) report = waiter.Task.Result;
            }
            else if (manifest.Process is not null) await Task.WhenAny(died, Task.Delay(1200, ct));   // time for a broken program to exit
            ct.ThrowIfCancellationRequested();
            if (report is { Ok: false }) return new(false, report.Message, "on");
            row = Find(name)!;
            if (row.Errors.Count > 0) return new(false, string.Join("; ", row.Errors), row.State);
            if (report is { Ok: true }) return new(true, "rendered" + Place(manifest, name) + Themes(manifest) + Tools(manifest), "on", Rendered: true);
            return new(true, manifest.Web?.Components is not { Count: > 0 } ? "opened" + Themes(manifest) + Tools(manifest)
                : Pages() == 0 ? "opened, not confirmed: no web page is connected"
                : "opened, not confirmed: no page reported drawing it", "on");
        }
        finally { Waiters.TryRemove(new KeyValuePair<string, TaskCompletionSource<Report>>(name, waiter)); }
    }

    private static string Themes(ExtensionManifest manifest) => manifest.Web?.Themes is { Count: > 0 } themes
        ? $". It brings a theme, which is not on yet: {AppTools.LookName} {{\"theme\":\"{themes[0].Id}\"}}" : manifest.Web?.Components is { Count: > 0 } ? "" : " (no web view)";

    // Where it is, so that the agent moves this panel instead of opening a second one.
    private static string Place(ExtensionManifest manifest, string name) =>
        manifest.Web?.Components?.FirstOrDefault(c => c.Slot == "panel") is { } panel ? $"; it is on the page as panel {name}/{panel.Id}" : "";

    // An app that starts with samples or empty says in its tools how to change that; the agent sees them at once.
    internal static string Tools(string name) => ExtensionRegistry.Loaded.Extensions.FirstOrDefault(e => e.Name == name)?.Manifest is { } manifest ? Tools(manifest) : "";

    private static string Tools(ExtensionManifest manifest) => manifest.Tools is { Count: > 0 } tools
        ? $". Its tools, for {AppTools.UseName}: " + string.Join(" ", tools.Select(t => $"{t.Name}: {t.Description}")) : "";

    /// <summary>An extension from the apps folder, or one the user kept: agents reach those through <c>Apps</c> alone.</summary>
    internal static bool IsApp(string name, string dir) => IsAppDirectory(dir) || ReadState().Kept.Contains(name);

    /// <summary>An installed extension with a panel of its own: what a kept extension is.</summary>
    internal static bool IsKeptApp(Info row) => row is { Kind: "extension", Api: not null } && (row.Components.Count > 0 || row.Commands.Count > 0);

    /// <summary>The apps there are, for a name that was not found.</summary>
    internal static string Known()
    {
        var names = List().Where(r => r.Kind == "app" || IsKeptApp(r)).Select(r => r.Name).ToList();
        var ready = ExtensionGallery.List().Select(i => i.Name).Except(names).ToList();
        return (names.Count == 0 ? "" : " Extensions here: " + string.Join(", ", names) + ".") + (ready.Count == 0 ? "" : " Included with Mux: " + string.Join(", ", ready) + ".");
    }

    // A kept extension (or another installed extension) is already loaded: show it, and start its program again if it ended.
    private static async Task<AppResult> OpenInstalledAsync(Info row, CancellationToken ct)
    {
        if (row.State == "disabled") return Fail($"{row.Name} is turned off in /extensions");
        if (row.State == "untrusted") return Fail($"{row.Name} is installed but not trusted; turn it on in /extensions");
        if (row.Process && row.Pid is null)
        {
            Reload(row.Name);
            var died = ExtensionHost.Running.FirstOrDefault(p => p.Name == row.Name)?.Exited ?? Task.CompletedTask;
            await Task.WhenAny(died, Task.Delay(1200, ct));
            ct.ThrowIfCancellationRequested();
            if (Find(row.Name) is not { Pid: not null } now) return new(false, string.Join("; ", Find(row.Name)?.Errors ?? ["it is gone"]), "error");
        }
        ShowPanel(row.Name);
        return new(true, "open (installed)", "on");
    }

    /// <summary>Turn an app off; its folder stays.</summary>
    internal static AppResult Close(string name)
    {
        if (Find(name) is not { Kind: "app" } row)
            return Fail(Find(name) is null ? "no such extension" : $"it is installed: /extensions disable {name} turns it off");
        if (row.State == "closed") return new(true, "already closed", "closed");
        UpdateState(s => s.Opened.Remove(name));
        Reload(name);
        return new(true, "closed", "closed");
    }

    /// <summary>Move an app to the extensions folder and trust it. Nothing inside changes.</summary>
    internal static AppResult Keep(string name)
    {
        var config = Config();
        if (Find(name) is not { Kind: "app" } row) return Fail("no such extension in the apps folder");
        var target = Path.Combine(KeepOverride ?? ExtensionRegistry.DefaultDirectory, name);
        if (Directory.Exists(target)) return Fail($"extensions/{name} already exists");
        lock (Gate)
        {
            // A folder with a running process cannot be moved on every system: stop it first.
            ExtensionHost.RestartOne(name, null, []);
            if (Move(row.Dir, target) is { } why) { Reload(name); return Fail(why); }
            try { SaveConfig(root => root.Section("extensions").SetListed("trusted", name, true)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Move(target, row.Dir);
                Reload(name);
                return Fail($"not kept, Config.json was not changed: {ex.Message}");
            }
            ExtensionGallery.Forget(name);
            if (!config.Extensions.Trusted.Contains(name)) config.Extensions.Trusted.Add(name);
            UpdateState(s => { s.Opened.Remove(name); s.Approved.Remove(name); s.Kept.Add(name); });
        }
        Reload(name);
        return new(true, $"moved to {target}", "on");
    }

    /// <summary>Move an app to <c>apps/.trash</c>, where it can be recovered from.</summary>
    internal static AppResult Delete(string name)
    {
        if (Find(name) is not { Kind: "app" } row) return Fail("only extensions in the apps folder can be deleted here");
        var target = Path.Combine(AppsDirectory, ".trash", $"{name}-{DateTime.Now:yyyyMMdd-HHmmss-fff}");
        lock (Gate)
        {
            ExtensionHost.RestartOne(name, null, []);
            if (Move(row.Dir, target) is { } why) { Reload(name); return Fail(why); }
            ExtensionGallery.Forget(name);
            UpdateState(s => { s.Opened.Remove(name); s.Approved.Remove(name); });
        }
        Reload(name);
        return new(true, $"moved to {target}");
    }

    // Retries while a just-stopped process releases its files; copies when the target is on another volume.
    internal static string? Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        bool otherDrive = PlatformContext.IsWindows && !string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), PathComparison);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (otherDrive) CopyThenDelete(from, to);
                else
                {
                    // Elsewhere a second mount shows up only as a failed rename.
                    try { Directory.Move(from, to); }
                    catch (IOException) when (!PlatformContext.IsWindows && Directory.Exists(from) && !Directory.Exists(to)) { CopyThenDelete(from, to); }
                }
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 10) return "a file in its folder is in use: " + ex.Message;
                Thread.Sleep(200);
            }
        }
    }

    private static void CopyThenDelete(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
        Directory.Delete(from, recursive: true);
    }
}
