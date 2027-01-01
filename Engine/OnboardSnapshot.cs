using System.Text.Json;

namespace MuxSwarm.Engine;

/// <summary>
/// Backup taken when <c>/onboard</c> starts, before the onboarding agent may edit anything: the config files
/// (Config.json, Swarm.json) and the memory files (BRAIN.md, MEMORY.md) are copied into a timestamped folder under
/// <c>Configs/.onboard-backup-*</c>, with the small files of the folders it may add to (<see cref="Folders"/>).
/// <c>/onboard undo</c> puts the newest backup back and takes away what the session made. Nothing is deleted: what it
/// replaces or takes away is kept in the backup folder.
/// </summary>
internal static class OnboardSnapshot
{
    internal const string Prefix = ".onboard-backup-";
    private const string Manifest = "manifest.tsv", Before = "folders.json", After = "session.json", UndonePrefix = ".onboard-undone-";
    private const long MaxCopiedBytes = 1024 * 1024, MaxCopiedInAll = 64 * MaxCopiedBytes;

    /// <summary>A folder as it was: its direct entries, and every file below it (relative, with '/').</summary>
    private sealed record Tree(string Root, List<string> Entries, List<string> Files);

    /// <summary>The folders, the files of the manifest that did not exist, and the version of Mux that looked.</summary>
    private sealed record Scene(string Version, List<Tree> Folders, List<string> Missing);

    /// <summary>What a session did in the folders: entries it made (full paths), files it changed or removed (index of the folder, relative path).</summary>
    internal sealed record Work(List<string> Made, List<string> Changed);

    /// <summary>Files covered: the two config files and the two memory files. Missing ones are skipped.</summary>
    internal static IReadOnlyList<string> Files(string configPath, string swarmPath, string contextDir) =>
        [configPath, swarmPath, Path.Combine(contextDir, "BRAIN.md"), Path.Combine(contextDir, "MEMORY.md")];

    /// <summary>Where skills, agent prompts, hook scripts and extensions are made. The folder of each agent's own skills counts by itself.</summary>
    internal static IReadOnlyList<string> Folders()
    {
        var skills = Path.GetDirectoryName(PlatformContext.SkillsDirectory)!;
        var agents = Path.Combine(skills, "agents");
        var apps = Extensions.ExtensionHub.AppsDirectory;
        string[] all = [PlatformContext.SkillsDirectory, Path.Combine(skills, "bundled-docker"), Path.Combine(skills, "shared"), agents,
            .. Directory.Exists(agents) ? Directory.GetDirectories(agents) : [],
            PlatformContext.PromptsDirectory, Path.Combine(PlatformContext.BaseDirectory, "Hooks"), Path.Combine(Path.GetDirectoryName(apps)!, "hooks"),
            Extensions.ExtensionRegistry.DefaultDirectory, apps];
        return [.. all.Select(Path.GetFullPath).Distinct(Names)];
    }

    private static readonly StringComparer Names = PlatformContext.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Copy the files that exist into <c>&lt;backupRoot&gt;/.onboard-backup-&lt;utc timestamp&gt;</c> and return that folder,
    /// or null when none exist. A manifest maps each copy back to its original path. Of <paramref name="folders"/> it
    /// notes every entry and copies the small files.
    /// </summary>
    internal static string? Take(IEnumerable<string> files, string backupRoot, DateTime utcNow, IEnumerable<string>? folders = null)
    {
        var all = files.ToList();
        var present = all.Where(File.Exists).ToList();
        if (present.Count == 0) return null;
        var dir = Path.Combine(backupRoot, Prefix + utcNow.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(dir);
        try
        {
            var manifest = new List<string>();
            for (int i = 0; i < present.Count; i++)
            {
                var copyName = $"{i}-{Path.GetFileName(present[i])}";
                File.Copy(present[i], Path.Combine(dir, copyName), overwrite: false);
                manifest.Add(copyName + "\t" + Path.GetFullPath(present[i]));
            }
            var trees = (folders ?? []).Select(f => Read(Path.GetFullPath(f))).ToList();
            // The files of a folder inside another one of the list belong to the inner one.
            foreach (var outer in trees.Where(t => trees.Any(o => o.Root.StartsWith(t.Root + Path.DirectorySeparatorChar, StringComparison.Ordinal)))) outer.Files.Clear();
            long room = MaxCopiedInAll;
            for (int i = 0; i < trees.Count; i++)
                foreach (var file in trees[i].Files) room -= CopySmall(Path.Combine(trees[i].Root, file), CopyOf(dir, i, file), room);
            File.WriteAllText(Path.Combine(dir, Before), JsonSerializer.Serialize(new Scene(App.Version, trees, [.. all.Except(present).Select(Path.GetFullPath)])));
            File.WriteAllLines(Path.Combine(dir, Manifest), manifest);   // written last: a folder with it is complete
        }
        catch
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort; Latest skips it anyway */ }
            throw;
        }
        return dir;
    }

    private static string CopyOf(string backupDir, int folder, string file) => Path.Combine(backupDir, "folders", folder.ToString(), file);

    // A file another program holds, or a large one, is only noted: it is never taken for a new one.
    private static long CopySmall(string from, string to, long room)
    {
        try
        {
            long size = new FileInfo(from).Length;
            if (size > Math.Min(room, MaxCopiedBytes)) return 0;
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to);
            return size;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { OtelLogger.Warn($"Not in the onboarding backup: {from}: {ex.Message}"); return 0; }
    }

    // What programs write while they run (state, logs, data, installed packages) is no work of the session.
    private static bool Counts(string leaf) => !leaf.StartsWith('.') && leaf is not ("node_modules" or "__pycache__" or "data" or "state.json")
        && !new[] { ".state.json", ".log", ".lock", ".tmp" }.Any(e => leaf.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    private static Tree Read(string root)
    {
        var tree = new Tree(root, [], []);
        if (!Directory.Exists(root)) return tree;
        tree.Entries.AddRange(Directory.EnumerateFileSystemEntries(root).Select(e => Path.GetFileName(e)).Where(Counts));
        var open = new Stack<string>([root]);
        while (open.Count > 0)
            try
            {
                var folder = open.Pop();
                tree.Files.AddRange(Directory.EnumerateFiles(folder).Where(f => Counts(Path.GetFileName(f))).Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')));
                foreach (var sub in Directory.EnumerateDirectories(folder))
                    if (Counts(Path.GetFileName(sub)) && (File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) open.Push(sub);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* not readable: not part of it */ }
        return tree;
    }

    /// <summary>The session is over: note what it did, so that an undo days later leaves alone what came afterwards. A session
    /// that changed nothing needs no way back, and its backup would hide the one before it.</summary>
    internal static void Close(string backupDir, bool keep = false)
    {
        try
        {
            var work = WorkOf(backupDir);
            if (!keep && work.Made.Count + work.Changed.Count == 0 && Entries(backupDir).All(e => Same(e.Copy, e.Target))) Directory.Delete(backupDir, recursive: true);
            else File.WriteAllText(Path.Combine(backupDir, After), JsonSerializer.Serialize(work));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { OtelLogger.Warn("The onboarding backup was not completed: " + ex.Message); }
    }

    /// <summary>What the session of this backup did in the folders; for one that never ended, what is different now.</summary>
    internal static Work WorkOf(string backupDir)
    {
        if (Parse<Work>(Path.Combine(backupDir, After)) is { } noted) return noted;
        var work = new Work([], []);
        if (Parse<Scene>(Path.Combine(backupDir, Before)) is not { } scene) return work;      // a backup of an older version
        work.Made.AddRange(scene.Missing.Where(File.Exists));
        // The session never ended and Mux was updated since: what differs in the folders that come with Mux is the update.
        string[] shipped = scene.Version == App.Version ? [] : [PlatformContext.SkillsDirectory, PlatformContext.PromptsDirectory, Path.Combine(Path.GetDirectoryName(PlatformContext.SkillsDirectory)!, "bundled-docker")];
        for (int i = 0; i < scene.Folders.Count; i++)
        {
            var (root, entries, files) = scene.Folders[i];
            if (shipped.Contains(root, Names)) continue;
            work.Made.AddRange(Read(root).Entries.Except(entries, Names).Select(e => Path.Combine(root, e)));
            work.Changed.AddRange(files.Where(f => File.Exists(CopyOf(backupDir, i, f)) && !Same(CopyOf(backupDir, i, f), Path.Combine(root, f))).Select(f => i + "/" + f));
        }
        return work;
    }

    private static T? Parse<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static bool Same(string a, string b)
    {
        try { return File.Exists(b) && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }       // held by a program: leave it alone
    }

    /// <summary>The newest complete backup folder (one with a manifest) under <paramref name="backupRoot"/>, or null.</summary>
    internal static string? Latest(string backupRoot) =>
        Directory.Exists(backupRoot)
            ? Directory.GetDirectories(backupRoot, Prefix + "*").Where(d => File.Exists(Path.Combine(d, Manifest)))
                .OrderByDescending(Path.GetFileName, StringComparer.Ordinal).FirstOrDefault()
            : null;

    /// <summary>
    /// Restore every file listed in <paramref name="backupDir"/>'s manifest to its original path and return the
    /// restored paths. Other files are left alone. With <paramref name="keepIn"/> the present ones are copied there first.
    /// </summary>
    internal static IReadOnlyList<string> Restore(string backupDir, string? keepIn = null)
    {
        var restored = new List<string>();
        foreach (var (copy, target) in Entries(backupDir))
        {
            Replace(copy, target, keepIn is null ? null : Path.Combine(keepIn, Path.GetFileName(copy)));
            restored.Add(target);
        }
        return restored;
    }

    private static List<(string Copy, string Target)> Entries(string backupDir) =>
        [.. File.ReadAllLines(Path.Combine(backupDir, Manifest)).Select(l => l.Split('\t', 2)).Where(p => p.Length == 2 && p[0].Length > 0)
            .Select(p => (Path.Combine(backupDir, p[0]), p[1])).Where(p => File.Exists(p.Item1))];

    private static void Replace(string source, string target, string? keepAs)
    {
        if (keepAs is not null && File.Exists(target))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(keepAs)!);
            File.Copy(target, keepAs, overwrite: true);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target, overwrite: true);
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow);   // a copy keeps the old mtime; mark it changed
    }

    /// <summary>
    /// The whole way back: <paramref name="takeAway"/> moves each thing the session made (from, to; returns why not),
    /// then changed files and the files of the manifest are restored. The backup is set aside, so the next undo
    /// goes one session further back. Returns what was restored and what could not be taken away.
    /// </summary>
    internal static (int Restored, List<string> Left) Undo(string backupDir, Func<string, string, string?> takeAway)
    {
        string taken = Path.Combine(backupDir, "taken");
        var work = WorkOf(backupDir);
        var trees = Parse<Scene>(Path.Combine(backupDir, Before))?.Folders ?? [];
        var left = new List<string>();
        for (int i = 0; i < work.Made.Count; i++)
        {
            var path = Present(work.Made[i], trees);
            if (path is not null && takeAway(path, Path.Combine(taken, "made", $"{i}-{Path.GetFileName(path)}")) is { } why) left.Add($"{path}: {why}");
        }
        foreach (var id in work.Changed)
        {
            var cut = id.IndexOf('/');
            int folder = int.Parse(id[..cut]);
            var file = id[(cut + 1)..];
            Replace(CopyOf(backupDir, folder, file), Path.Combine(trees[folder].Root, file), CopyOf(taken, folder, file));
        }
        int restored = Restore(backupDir, taken).Count + work.Changed.Count;
        try { Directory.Move(backupDir, Path.Combine(Path.GetDirectoryName(backupDir)!, UndonePrefix + Path.GetFileName(backupDir)[Prefix.Length..])); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { left.Add($"{backupDir}: {ex.Message}"); }
        return (restored, left);
    }

    // An extension the user kept since then moved from the apps folder to the extensions.
    private static string? Present(string made, List<Tree> trees)
    {
        if (Path.Exists(made)) return made;
        var kept = Path.Combine(Extensions.ExtensionRegistry.DefaultDirectory, Path.GetFileName(made));
        return Extensions.ExtensionHub.IsAppDirectory(made) && Directory.Exists(kept)
            && !trees.Any(t => t.Root == Path.GetDirectoryName(kept) && t.Entries.Contains(Path.GetFileName(kept))) ? kept : null;
    }
}
