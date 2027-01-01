using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace MuxSwarm.Engine.Extensions;

/// <summary>
/// What the web UI needs on top of the registry: a revision per extension, live reload from a file watcher,
/// render reports from the page, the error log the agent reads, and the listing. Extensions in the apps folder (folders in
/// <see cref="AppsDirectory"/>) are ordinary extensions that are loaded only once opened.
/// </summary>
internal static partial class ExtensionHub
{
    private const int PollMs = 400, MaxWatchedFiles = 4000, MaxErrorLogBytes = 64 * 1024;

    /// <summary>Guards every load, restart and folder move.</summary>
    internal static readonly object Gate = new();

    /// <summary>Sends an event to every connected page (not replayed to later ones).</summary>
    internal static Action<object> Emit = e => ServeMode.EmitTransient(e);

    /// <summary>Connected pages; 0 means nothing can confirm a render.</summary>
    internal static Func<int> Pages = () => ServeMode.PageCount;

    /// <summary>The live config; tests replace it.</summary>
    internal static Func<AppConfig> Config = () => App.Config;

    private static readonly ConcurrentDictionary<string, string> Revs = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, Report>> Reports = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, TaskCompletionSource<Report>> Waiters = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string[]> StartProblems = new(StringComparer.Ordinal);
    private static int _watching;

    /// <summary>What a page saw when it drew a component.</summary>
    internal sealed record Report(bool Ok, string Message);

    /// <summary>The unguessable revision of an extension's files; part of every asset address.</summary>
    internal static string Rev(string name) => Revs.GetOrAdd(name, _ => NewRev());

    private static string NewRev() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private static void Bump(string name)
    {
        Revs[name] = NewRev();
        Reports.TryRemove(name, out _);
    }

    /// <summary>Trusted by config, plus every opened extension from the apps folder.</summary>
    internal static HashSet<string> Trusted(AppConfig config)
    {
        var set = new HashSet<string>(config.Extensions.Trusted ?? [], StringComparer.Ordinal);
        foreach (var e in ExtensionRegistry.Loaded.Extensions)
            if (IsAppDirectory(e.Dir)) set.Add(e.Name);
        return set;
    }

    /// <summary>Load the registry including opened extensions from the apps folder.</summary>
    internal static ExtensionRegistry.Result Load(AppConfig config)
    {
        lock (Gate)
        {
            var result = ExtensionRegistry.Load(config.Extensions, config.Console.Tui, AppsDirectory, ClosedAppDirectories(config));
            ExtensionGallery.Hold(result.Extensions.Where(e => IsAppDirectory(e.Dir)).Select(e => e.Name));
            return result;
        }
    }

    // Reload the registry and restart (or stop) one extension's process.
    private static void Apply(string name, bool restart)
    {
        var config = Config();
        lock (Gate)
        {
            var result = Load(config);
            if (!restart) return;
            var ext = result.Extensions.FirstOrDefault(e => e.Name == name);
            var problems = ExtensionHost.RestartOne(name, ext?.Process is null ? null : ext, Trusted(config),
                config.Extensions.Unsandboxed, config.Sandbox, config.Extensions.Agents);
            StartProblems[name] = [.. problems.Where(p => p.StartsWith(name + ": process ", StringComparison.Ordinal)).Select(p => p[(name.Length + 2)..])];
            // A program that could not be started is logged where that happens.
            foreach (var p in problems.Where(p => !p.StartsWith(name + ": process failed", StringComparison.Ordinal))) LogError(ext?.Dir, p);
        }
    }

    internal static void Changed(string name) =>
        Emit(new { type = "ui_apps_changed", name, rev = Rev(name), state = Find(name)?.State });

    /// <summary>Restart one extension after a user action and tell the pages.</summary>
    internal static void Reload(string name)
    {
        lock (Gate)
        {
            Bump(name);
            Apply(name, restart: true);
            // The files just loaded are the current ones: the watcher must not reload them again.
            foreach (var (dir, w) in Watch)
                if (w.Name == name) (w.Files, w.Signature, w.Pending) = Snapshot(dir);
        }
        Changed(name);
    }

    private static (Dictionary<string, string>, string, string?) Snapshot(string dir)
    {
        var files = Signature(dir);
        return (files, string.Join('\n', files.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key + " " + f.Value)), null);
    }

    // ---- Listing ----------------------------------------------------------------------------------

    /// <summary>One row of <c>GET /api/ext</c>.</summary>
    internal sealed record Info(string Name, string Kind, string State, string Rev, string? Version, string? Description,
        IReadOnlyList<string> Errors, IReadOnlyList<object> Components, IReadOnlyList<string> Css, IReadOnlyList<object> Themes,
        IReadOnlyList<object> Commands, IReadOnlyList<string> Tools, bool Process, int? Pid,
        IReadOnlyDictionary<string, Report> Reports, IReadOnlyList<string> Log)
    {
        [System.Text.Json.Serialization.JsonIgnore] public string Dir { get; init; } = "";

        /// <summary>The program it starts, exactly as it runs.</summary>
        public string? Program { get; init; }

        /// <summary>The manifest's <c>web.api</c>; stylesheets without it were written for the classic page.</summary>
        public int? Api { get; init; }
    }

    /// <summary>Every installed extension and every folder in the apps folder.</summary>
    internal static List<Info> List()
    {
        var config = Config();
        var trusted = Trusted(config);
        var loaded = ExtensionRegistry.Loaded;
        var rows = new List<Info>();
        foreach (var e in loaded.Extensions)
        {
            // CSS and themes need no trust; only code (components, a process) does.
            bool runsCode = e.Process is not null || e.Components.Count > 0;
            rows.Add(Row(e.Name, e.Dir, e.Manifest, e, loaded, !runsCode || trusted.Contains(e.Name) ? null : "untrusted"));
        }
        foreach (var e in loaded.Disabled) rows.Add(Row(e.Name, e.Dir, ReadManifest(e.Dir, out _), null, loaded, "disabled"));
        if (config.Extensions.Enabled)
            foreach (var dir in AppDirectories())
            {
                var name = Path.GetFileName(dir);
                if (rows.Any(r => r.Name == name)) continue;
                var manifest = ReadManifest(dir, out var error);
                var row = Row(name, dir, manifest, null, loaded, IsOpened(name) && !IsAllowed(config, name) ? "waiting" : "closed");
                rows.Add(error is null ? row : row with { State = "error", Errors = [error] });
            }
        // Installed folders whose manifest never parsed have no registry entry; show why.
        foreach (var dir in InstalledDirectories(config))
        {
            var name = Path.GetFileName(dir);
            if (rows.Any(r => r.Name == name || r.Dir == dir)) continue;
            if (ReadManifest(dir, out var error) is null)
                rows.Add(Row(name, dir, null, null, loaded, "error") with { Errors = [error!] });
        }
        return [.. rows.OrderBy(r => r.Name, StringComparer.Ordinal)];
    }

    internal static Info? Find(string name) => List().FirstOrDefault(r => r.Name == name);

    private static Info Row(string name, string dir, ExtensionManifest? manifest, ExtensionRegistry.Extension? ext,
        ExtensionRegistry.Result loaded, string? state)
    {
        var errors = loaded.Problems
            .Where(p => p.StartsWith(name + ": ", StringComparison.Ordinal) && !p.Contains("add \"" + name + "\" to extensions.trusted"))
            .Select(p => p[(name.Length + 2)..]).Distinct().ToList();
        // Start failures (sandbox, missing program) are not part of the manifest load.
        errors.AddRange(App.ExtensionProblems.Where(p => p.StartsWith(name + ": process failed", StringComparison.Ordinal)
            || p.StartsWith(name + ": process not started: ", StringComparison.Ordinal)).Select(p => p[(name.Length + 2)..]));
        if (StartProblems.TryGetValue(name, out var start)) errors.AddRange(start.Except(errors));
        // A later broken edit: the last good version keeps running, and the listing says why.
        if (manifest is not null && ReadManifest(dir, out var broken) is null && broken is not null) errors.Add(broken);
        var process = ExtensionHost.Running.FirstOrDefault(p => p.Name == name);
        if (state is null && ext?.Process is not null && process is not { IsRunning: true })
        {
            errors.Add("the process is not running" + (process?.StderrTail is { Count: > 0 } t ? ": " + string.Join(" | ", t.TakeLast(3)) : ""));
            if (ext.Components.Count == 0) state = "error";
        }
        var web = manifest?.Web;
        var assets = WebComponents.AssetsDirectory(dir, web);
        var components = ext?.Components ?? WebComponents.Build(name, dir, web, []);
        return new Info(name, IsAppDirectory(dir) ? "app" : "extension", state ?? "on", Rev(name), manifest?.Version, manifest?.Description,
            errors,
            [.. components.Select(c => (object)new { id = c.Id, module = c.Module.Replace('\\', '/'), slot = c.Slot, title = c.Title ?? c.Id, icon = c.Icon, match = c.Match, replaces = c.Replaces })],
            [.. (web?.Css ?? []).Where(f => assets is not null && ExtensionWeb.ResolveInside(assets, f) is not null).Select(f => f.Replace('\\', '/'))],
            [.. (web?.Themes ?? []).Select(t => (object)new { id = t.Id, name = t.Name ?? t.Id })],
            [.. (manifest?.Commands ?? []).Select(c => (object)new { name = c.Name, description = c.Description })],
            [.. (manifest?.Tools ?? []).Select(t => t.Name)],
            manifest?.Process is not null, process is { IsRunning: true } ? process.ProcessId : null,
            Reports.TryGetValue(name, out var r) ? r : new ConcurrentDictionary<string, Report>(),
            process?.StderrTail.TakeLast(8).ToList() ?? (IReadOnlyList<string>)[]) { Dir = dir, Api = web?.Api, Program = manifest?.Process is { } p ? ExactText.Program(p.Command, p.Args) : null };
    }

    internal static ExtensionManifest? ReadManifest(string dir, out string? error)
    {
        error = null;
        try
        {
            var path = Path.Combine(dir, "extension.json");
            if (new FileInfo(path).Length > 64 * 1024) { error = "extension.json is larger than 64 KB"; return null; }
            return JsonSerializer.Deserialize<ExtensionManifest>(File.ReadAllText(path), Setup.Setup.CfgSerialOpts);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            error = "extension.json: " + ex.Message;
            return null;
        }
    }

    private static IEnumerable<string> InstalledDirectories(AppConfig config)
    {
        if (!config.Extensions.Enabled) yield break;
        foreach (var root in ExtensionRegistry.SearchDirectories(config.Extensions))
        {
            if (!Directory.Exists(root)) continue;
            foreach (var dir in Directory.GetDirectories(root))
                if (File.Exists(Path.Combine(dir, "extension.json"))) yield return dir;
        }
    }

    // ---- Reports and the error log ----------------------------------------------------------------

    /// <summary>Record a page's render report. False when <paramref name="rev"/> is stale.</summary>
    internal static bool AddReport(string name, string component, string rev, bool ok, string? message)
    {
        if (rev != Rev(name) || Find(name) is not { } row) return false;
        component = Trim(component, 64);
        var report = new Report(ok, Trim(message ?? "", 600));
        var mine = Reports.GetOrAdd(name, _ => new(StringComparer.Ordinal));
        if (mine.Count < 64 || mine.ContainsKey(component)) mine[component] = report;
        if (!ok) LogError(row.Dir, $"{component}: {report.Message}");
        if (Waiters.TryGetValue(name, out var waiter)) waiter.TrySetResult(report);
        if (!ok) Changed(name);
        return true;
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>Append to <c>errors.log</c> in the extension folder (where the agent can read it).</summary>
    internal static void LogError(string? dir, string message)
    {
        if (dir is null || !Directory.Exists(dir)) return;
        try
        {
            var path = Path.Combine(dir, "errors.log");
            if (File.Exists(path) && new FileInfo(path).Length > MaxErrorLogBytes) File.Delete(path);
            File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss} {message.ReplaceLineEndings(" ")}\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ---- File watching ------------------------------------------------------------------------------

    private sealed class Watched
    {
        internal required string Name;
        internal string Signature = "";
        internal Dictionary<string, string> Files = [];
        internal string? Pending;
    }

    private static readonly Dictionary<string, Watched> Watch = new(StringComparer.Ordinal);

    /// <summary>Start polling (idempotent). Polling behaves the same on every platform and file system.</summary>
    internal static void StartWatching()
    {
        if (Interlocked.Exchange(ref _watching, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try { Tick(); }
                catch (Exception ex) { MuxConsole.WriteMuted($"Extension watcher: {ex.Message}"); }
                await Task.Delay(PollMs);
            }
        });
    }

    /// <summary>
    /// One poll of the watched folders: extensions from the apps folder and extensions with <c>web.api</c>. A change is applied after one
    /// quiet poll, so half-written files are not loaded.
    /// </summary>
    internal static void Tick()
    {
        lock (Gate) TickLocked();
    }

    private static void TickLocked()
    {
        var config = Config();
        if (!config.Extensions.Enabled) return;
        var folders = new Dictionary<string, string>(StringComparer.Ordinal);   // dir -> name
        foreach (var e in ExtensionRegistry.Loaded.Extensions)
            if (e.Manifest?.Web?.Api is not null) folders[e.Dir] = e.Name;
        foreach (var dir in AppDirectories()) folders[dir] = Path.GetFileName(dir);

        foreach (var (dir, gone) in Watch.Where(w => !folders.ContainsKey(w.Key)).ToList())
        {
            Watch.Remove(dir);
            if (!Directory.Exists(dir) && ExtensionRegistry.Loaded.Extensions.Any(e => e.Dir == dir)) Apply(gone.Name, restart: true);
            Changed(gone.Name);
        }
        foreach (var (dir, name) in folders)
        {
            var (files, signature, _) = Snapshot(dir);
            if (!Watch.TryGetValue(dir, out var w))
            {
                Watch[dir] = new Watched { Name = name, Signature = signature, Files = files };
                if (IsAppDirectory(dir) && !IsOpened(name)) Changed(name);
                continue;
            }
            if (signature == w.Signature) { w.Pending = null; continue; }
            if (signature != w.Pending) { w.Pending = signature; continue; }
            var touched = files.Keys.Union(w.Files.Keys).Where(k => files.GetValueOrDefault(k) != w.Files.GetValueOrDefault(k)).ToList();
            (w.Signature, w.Files, w.Pending) = (signature, files, null);
            OnFilesChanged(dir, name, touched);
        }
    }

    private static void OnFilesChanged(string dir, string name, List<string> touched)
    {
        if (ReadManifest(dir, out var error) is not { } manifest)
        {
            // Keep the last good version running; say why in the log.
            LogError(dir, error!);
            Changed(name);
            return;
        }
        var assets = (string.IsNullOrWhiteSpace(manifest.Web?.Assets) ? "web" : manifest.Web!.Assets!.Trim().TrimEnd('/', '\\')).Replace('\\', '/') + "/";
        Bump(name);
        if (ExtensionRegistry.Loaded.Extensions.Any(e => e.Dir == dir))
        {
            Apply(name, restart: touched.Any(t => !t.StartsWith(assets, StringComparison.OrdinalIgnoreCase)));
            foreach (var p in ExtensionRegistry.Loaded.Problems.Where(p => p.StartsWith(name + ": ", StringComparison.Ordinal))) LogError(dir, p);
            if (manifest.Web is { Themes.Count: > 0 } or { Css.Count: > 0 }) Emit(new { type = "ui_themes_changed" });
        }
        Changed(name);
    }

    // Relative path -> "time size" of every source file. State, logs and dependency folders never reload.
    private static Dictionary<string, string> Signature(string dir)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var queue = new Stack<string>([dir]);
        try
        {
            while (queue.Count > 0 && files.Count < MaxWatchedFiles)
            {
                var folder = queue.Pop();
                foreach (var sub in Directory.EnumerateDirectories(folder))
                {
                    var leaf = Path.GetFileName(sub);
                    if (leaf is "__pycache__" or "node_modules" || leaf.StartsWith('.') || (folder == dir && leaf == "data")) continue;
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) queue.Push(sub);
                }
                foreach (var file in Directory.EnumerateFiles(folder))
                {
                    var leaf = Path.GetFileName(file);
                    if (leaf == "state.json" || leaf.EndsWith(".log", StringComparison.Ordinal) || leaf.EndsWith(".tmp", StringComparison.Ordinal)) continue;
                    var info = new FileInfo(file);
                    files[Path.GetRelativePath(dir, file).Replace('\\', '/')] = $"{info.LastWriteTimeUtc.Ticks} {info.Length}";
                    if (files.Count >= MaxWatchedFiles) break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return files;
    }

    /// <summary>Test seam: forget revisions, reports and watch state.</summary>
    internal static void ResetForTests()
    {
        Revs.Clear(); Reports.Clear(); Waiters.Clear(); Watch.Clear(); StartProblems.Clear(); ExtensionGallery.Release();
    }
}
