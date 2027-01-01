using System.Security.Cryptography;
using System.Text.Json;

namespace MuxSwarm.Engine.Extensions;

/// <summary>
/// Updates of shipped extensions. Opening one makes a copy the user and the agent may change, so what was copied is recorded.
/// An untouched copy follows the shipped app when it is not running; any other copy is only offered the update, and its
/// old folder is kept. The app's data folder is never part of this.
/// </summary>
internal static partial class ExtensionGallery
{
    private sealed record Record(string? Version, Dictionary<string, string> Files);

    // What a copy is, compared with the shipped app and with what was copied back then.
    private sealed record Look(bool Outdated, bool Clean, Dictionary<string, string> Shipped, Dictionary<string, string>? Copied);

    /// <summary>Test seam: runs between the steps of a swap; throwing there is what a killed process looks like.</summary>
    internal static Action<string>? StepForTests;

    private static readonly StringComparer Paths = PlatformContext.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static string Target(string name) => Path.Combine(ExtensionHub.AppsDirectory, name);
    private static string Beside(string name, string what) => Path.Combine(ExtensionHub.AppsDirectory, $".{name}.{what}");
    private static string BackupPath(string name) => Path.Combine(ExtensionHub.AppsDirectory, ".backup", $"{name}-{DateTime.Now:yyyyMMdd-HHmmss-fff}");
    private static bool Ships(string name) => ExtensionRegistry.IsValidName(name) && File.Exists(Path.Combine(Root, name, "extension.json"));

    // ---- the record: outside the sandbox, so it says what Mux copied and nothing else ----------------

    private static string RecordPath(string name) => Path.Combine(ExtensionHub.StateDirectory, ".gallery", name + ".json");

    private static Record? ReadRecord(string name)
    {
        try { return File.Exists(RecordPath(name)) ? JsonSerializer.Deserialize<Record>(File.ReadAllText(RecordPath(name))) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    // Without a record the next update is only offered, so failing to write one loses nothing.
    private static void WriteRecord(string name, Dictionary<string, string> files)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RecordPath(name))!);
            var tmp = RecordPath(name) + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new Record(ExtensionHub.ReadManifest(Path.Combine(Root, name), out _)?.Version, files)));
            File.Move(tmp, RecordPath(name), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Forget(name); }
    }

    /// <summary>The copy is the user's own now (kept or deleted).</summary>
    internal static void Forget(string name)
    {
        try { File.Delete(RecordPath(name)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ---- comparing -----------------------------------------------------------------------------------

    /// <summary>The files a copy gets: relative path (with '/') to source file. The shared helper belongs to every app with a program.</summary>
    private static Dictionary<string, string> Sources(string name)
    {
        var from = Path.Combine(Root, name);
        var files = Walk(from).Files.ToDictionary(f => f, f => Path.Combine(from, f), Paths);
        if (files.ContainsKey("main.py")) files["muxapp.py"] = Path.Combine(Root, "_lib", "muxapp.py");
        return files;
    }

    private static string? Hash(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static Look Compare(string name)
    {
        var target = Target(name);
        var shipped = Sources(name).ToDictionary(f => f.Key, f => Hash(f.Value)!, Paths);
        var record = ReadRecord(name);
        var copied = record is null ? null : new Dictionary<string, string>(record.Files, Paths);
        var here = shipped.Keys.Union(copied?.Keys ?? Enumerable.Empty<string>(), Paths).ToDictionary(f => f, f => Hash(Path.Combine(target, f)), Paths);
        bool Same(Dictionary<string, string> files) => files.All(f => here[f.Key] == f.Value);

        if (Same(shipped))
        {
            // Up to date. An older copy that has no record gets one now: its content is known.
            if (copied is null || copied.Count != shipped.Count || !Same(copied)) WriteRecord(name, shipped);
            return new(false, true, shipped, shipped);
        }
        // Not every release changes an app's version number, so the content decides; only a lower number means "older".
        var mine = record is null ? ExtensionHub.ReadManifest(target, out _)?.Version : record.Version;
        bool older = Version.TryParse(ExtensionHub.ReadManifest(Path.Combine(Root, name), out _)?.Version, out var theirs)
            && Version.TryParse(mine, out var had) && theirs < had;
        bool moved = copied is null || copied.Count != shipped.Count || shipped.Any(f => copied.GetValueOrDefault(f.Key) != f.Value);
        // A file the user added where the new version brings one of its own counts as a change.
        bool clean = copied is not null && Same(copied) && shipped.All(f => copied.ContainsKey(f.Key) || here[f.Key] is null || here[f.Key] == f.Value);
        return new(moved && !older, clean, shipped, copied);
    }

    /// <summary>Whether to offer the user an update: not for a copy that updates itself the next time it is opened.</summary>
    private static bool Offers(string name, string state)
    {
        try { return Compare(name) is { Outdated: true } look && (state == "on" || !look.Clean); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // ---- one user of a copy at a time ------------------------------------------------------------------
    // Several Mux processes can use one apps folder. Each holds a shared lock on the copies it has loaded; a swap needs
    // the lock alone. The system releases the locks of a process that dies.

    private static readonly Dictionary<string, FileStream> Held = new(StringComparer.Ordinal);

    /// <summary>Called after every load: hold the loaded shipped extensions, let go of the others. A thread uses those of the main process.</summary>
    internal static void Hold(IEnumerable<string> loaded)
    {
        if (ServeThreads.IsChild) return;
        lock (Held)
        {
            var names = loaded.Where(Ships).ToHashSet(StringComparer.Ordinal);
            foreach (var name in Held.Keys.Where(n => !names.Contains(n)).ToList()) Release(name);
            foreach (var name in names.Where(n => !Held.ContainsKey(n)))
                for (int attempt = 0; attempt < 40; attempt++)              // another process may be in the middle of a swap
                    try { Held[name] = new FileStream(Beside(name, "lock"), FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read); break; }
                    catch (IOException) { Thread.Sleep(50); }
                    catch (UnauthorizedAccessException) { break; }
        }
    }

    internal static void Release(string? name = null)
    {
        lock (Held)
            foreach (var key in Held.Keys.Where(k => name is null || k == name).ToList()) { Held[key].Dispose(); Held.Remove(key); }
    }

    private static FileStream? Alone(string name)
    {
        try
        {
            // The very first app: without its folder the lock could never be taken, and the caller would wait for nothing.
            Directory.CreateDirectory(Path.GetDirectoryName(Beside(name, "lock"))!);
            return new FileStream(Beside(name, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // ---- updating ------------------------------------------------------------------------------------

    /// <summary>When Mux starts, before anything is loaded: finish or undo what was interrupted, update untouched copies.</summary>
    internal static void RefreshAll()
    {
        if (ServeThreads.IsChild || !Directory.Exists(Root) || !Directory.Exists(ExtensionHub.AppsDirectory)) return;
        foreach (var name in Directory.GetDirectories(Root).Select(d => Path.GetFileName(d)).Where(Ships))
            if (ExtensionHub.IsOpened(name) || Directory.Exists(Beside(name, "old"))) Refresh(name);
    }

    /// <summary>Update an untouched copy that nothing is using. Silent: if it cannot be done now, the copy stays as it is.</summary>
    internal static void Refresh(string name)
    {
        if (!Ships(name) || (!Directory.Exists(Target(name)) && !Directory.Exists(Beside(name, "old")))) return;
        lock (ExtensionHub.Gate)
        {
            using var alone = Alone(name);
            if (alone is null) return;
            try
            {
                Recover(name);
                if (Directory.Exists(Target(name)) && Compare(name) is { Outdated: true, Clean: true } look) Swap(name, look, backup: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ExtensionHub.LogError(Target(name), "update: " + ex.Message); }
        }
    }

    /// <summary>Update a copy because the user asked: stop it, keep the old folder, start it again if it was on.</summary>
    internal static async Task<ExtensionHub.AppResult> UpdateAsync(string name, CancellationToken ct = default)
    {
        if (ServeThreads.IsChild) return await ExtensionLink.UpdateAsync(name, ct);
        if (!Ships(name)) return new(false, $"no extension named {name} comes with Mux");
        string? kept;
        bool on;
        lock (ExtensionHub.Gate)
        {
            if (ExtensionHub.Find(name) is not { Kind: "app" } row)
                return new(false, ExtensionHub.Find(name) is null ? $"{name} was not opened yet" : $"{name} was kept: it is your own now and is not updated");
            on = ExtensionRegistry.Loaded.Extensions.Any(e => e.Name == name);
            try
            {
                if (!Compare(name).Outdated) return new(true, $"{name} is up to date", row.State);
                if (on) { ExtensionHost.RestartOne(name, null, []); Release(name); }
                using var alone = Alone(name);
                if (alone is null) return Failed("it is open in another Mux window; close it there first");
                Recover(name);
                (var error, kept) = Swap(name, Compare(name), backup: true);
                if (error is not null) return Failed(error);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Failed(ex.Message); }
            finally { ExtensionHub.Reload(name); }                     // starts it again if it was on, with whichever copy is there
        }
        var said = $"Updated {name}. The old copy is in {kept}";
        if (!on) return new(true, said, "closed");
        var opened = await ExtensionHub.OpenAsync(name, byUser: true, ct: ct);
        return opened.Ok ? new(true, said, "on", opened.Rendered) : new(false, $"{said}, but the new one does not start: {opened.Message}", opened.State);

        ExtensionHub.AppResult Failed(string why) => new(false, $"{name} was not updated, the old copy stays: {why}", ExtensionHub.Find(name)?.State);
    }

    // A swap that was cut short left the old folder beside its place: put it back, or file it when the new one is there.
    private static void Recover(string name)
    {
        var old = Beside(name, "old");
        if (!Directory.Exists(old)) return;
        if (ExtensionHub.Move(old, Directory.Exists(Target(name)) ? BackupPath(name) : Target(name)) is { } why) throw new IOException(why);
    }

    /// <summary>
    /// Put the shipped files in place of the copied ones. The new folder is completed beside the old one first, with every
    /// file the app or the user added; then two renames swap them. At every moment one complete folder exists.
    /// </summary>
    private static (string? Error, string? Backup) Swap(string name, Look look, bool backup)
    {
        string target = Target(name), part = Beside(name, "part"), old = Beside(name, "old");
        var before = Walk(target);
        Build(name, part);
        foreach (var dir in before.Folders) Directory.CreateDirectory(Path.Combine(part, dir));
        foreach (var file in before.Files.Where(f => !look.Shipped.ContainsKey(f) && look.Copied?.ContainsKey(f) != true))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(part, file))!);
            File.Copy(Path.Combine(target, file), Path.Combine(part, file), overwrite: true);
        }
        StepForTests?.Invoke("built");
        if (ExtensionHub.Move(target, old) is { } busy) return (busy, null);
        StepForTests?.Invoke("moved");
        // Somebody wrote into the folder while it was being copied: that file would be lost.
        var why = Walk(old).Stamp == before.Stamp ? ExtensionHub.Move(part, target) : "a file in it changed just now; try again";
        if (why is not null) return (ExtensionHub.Move(old, target) is { } stuck ? $"{why} (its folder is {old}: {stuck})" : why, null);
        StepForTests?.Invoke("swapped");
        WriteRecord(name, look.Shipped);
        if (backup)
        {
            var kept = BackupPath(name);
            return (null, ExtensionHub.Move(old, kept) is null ? kept : old);
        }
        try { Directory.Delete(old, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }     // filed as a backup the next time
        return (null, null);
    }

    /// <summary>The shipped app as a complete folder: it can be kept and moved anywhere.</summary>
    private static void Build(string name, string folder)
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        foreach (var (file, source) in Sources(name))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
            File.Copy(source, Path.Combine(folder, file), overwrite: true);
        }
    }

    // Every file and folder below, without compiled Python. Stamp changes when any of them does.
    private static (List<string> Files, List<string> Folders, string Stamp) Walk(string root)
    {
        List<string> files = [], folders = [], stamps = [];
        var queue = new Stack<string>([""]);
        while (queue.TryPop(out var at))
            foreach (var info in new DirectoryInfo(Path.Combine(root, at)).EnumerateFileSystemInfos().OrderBy(i => i.Name, StringComparer.Ordinal))
            {
                if (info.Name == "__pycache__") continue;
                var rel = at.Length == 0 ? info.Name : at + "/" + info.Name;
                if (info.LinkTarget is not null) throw new IOException($"{rel} is a link; its folder has to be updated by hand");
                if (info is FileInfo file) { files.Add(rel); stamps.Add($"{rel} {file.LastWriteTimeUtc.Ticks} {file.Length}"); }
                else { folders.Add(rel); queue.Push(rel); }
            }
        return (files, folders, string.Join('\n', stamps));
    }
}
