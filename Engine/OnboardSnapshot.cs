using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MuxSwarm.Engine;

/// <summary>
/// Backup taken when <c>/onboard</c> starts, before the onboarding agent may edit anything: the config files
/// (Config.json, Swarm.json) and the memory files (BRAIN.md, MEMORY.md) are copied into a timestamped folder under
/// <c>Configs/.onboard-backup-*</c>, with the small files of the folders it may add to (<see cref="Folders"/>).
/// <c>/onboard undo</c> takes the newest session back: only what it can prove the session made or changed. What was changed
/// since stays. Nothing is deleted: what it replaces or takes away is kept in the backup folder.
/// </summary>
internal static class OnboardSnapshot
{
    internal const string Prefix = ".onboard-backup-";
    private const string Manifest = "manifest.tsv", Before = "folders.json", After = "session.json", End = "end", UndonePrefix = ".onboard-undone-";
    private const long MaxCopiedBytes = 1024 * 1024, MaxCopiedInAll = 64 * MaxCopiedBytes;

    /// <summary>A folder as it was: its direct entries, and every file below it (relative, with '/').</summary>
    private sealed record Tree(string Root, List<string> Entries, List<string> Files);

    /// <summary>The folders, the files of the manifest that did not exist, and the version of Mux that looked.</summary>
    private sealed record Scene(string Version, List<Tree> Folders, List<string> Missing);

    /// <summary>What is in the folders now and was not before: entries (full paths), and files with another content (index of the folder, relative path).</summary>
    private sealed record Work(List<string> Made, List<string> Changed);

    /// <summary>What a session had done when it ended, each thing with its <see cref="Stamp"/>. Written last: with it the end is known.</summary>
    private sealed record Ended(Dictionary<string, string?> Made, Dictionary<string, string?> Changed);

    /// <summary>What an undo does: <c>Take</c> away and <c>Back</c> (files of the folders) with their stamps, the config and profile
    /// <c>Files</c> with their text now and then, and what <c>Stays</c>, each with the reason.</summary>
    internal sealed record Plan(string Dir, bool Recorded, List<(string Path, string Stamp)> Take, List<(string Copy, string Target, string? Stamp)> Back,
        List<(string Target, byte[]? Now, byte[] Then, string What)> Files, List<string> Stays)
    {
        /// <summary>Where the present files are kept after the undo.</summary>
        internal string Aside => Path.Combine(Path.GetDirectoryName(Dir)!, UndonePrefix + Path.GetFileName(Dir)[Prefix.Length..]);

        /// <summary>Everything by name, for the question.</summary>
        internal List<string> Describe()
        {
            List<string> all = [];
            void Part(string title, IEnumerable<string> lines) { var l = lines.ToList(); if (l.Count > 0) all.Add(title + "\n" + string.Join("\n", l.Select(ExactText.Visible))); }
            Part("Goes back to how it was:", Files.Select(f => f.What).Concat(Back.Select(b => b.Target)));
            Part("Goes away:", Take.Select(t => t.Path));
            Part("Stays:", Stays);
            if (Files.Count + Back.Count + Take.Count == 0) all.Insert(0, "No file changes. Only a look in the web page that came from the setup goes back.");
            return all;
        }
    }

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
    private static bool Counts(string leaf) => !leaf.StartsWith('.') && !Saved(leaf);

    private static bool Saved(string leaf) => leaf is "node_modules" or "__pycache__" or "data" or "state.json"
        || new[] { ".state.json", ".log", ".lock", ".tmp" }.Any(e => leaf.EndsWith(e, StringComparison.OrdinalIgnoreCase));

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

    /// <summary>The session is over: note what it did and how the files are now, so that an undo days later can tell its work from
    /// what came afterwards. A session that changed nothing needs no way back, and its backup would hide the one before it.</summary>
    internal static void Close(string backupDir, bool keep = false)
    {
        try
        {
            var work = Differences(backupDir);
            var files = Entries(backupDir);
            if (!keep && work.Made.Count + work.Changed.Count == 0 && files.All(e => Stamp(e.Copy) == Stamp(e.Target))) { Directory.Delete(backupDir, recursive: true); return; }
            Directory.CreateDirectory(Path.Combine(backupDir, End));
            foreach (var (copy, target) in files.Where(f => File.Exists(f.Target))) File.WriteAllBytes(EndOf(copy), File.ReadAllBytes(target));
            var trees = Parse<Scene>(Path.Combine(backupDir, Before))?.Folders ?? [];
            ConfigFile.Write(Path.Combine(backupDir, After), JsonSerializer.Serialize(new Ended(work.Made.ToDictionary(m => m, Stamp), work.Changed.ToDictionary(c => c, c => Stamp(TargetOf(trees, c))))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { OtelLogger.Warn("The onboarding backup was not completed: " + ex.Message); }
    }

    private static string EndOf(string copy) => Path.Combine(Path.GetDirectoryName(copy)!, End, Path.GetFileName(copy));
    private static (int Folder, string File) Split(string id) { var cut = id.IndexOf('/'); return (int.Parse(id[..cut]), id[(cut + 1)..]); }
    private static string TargetOf(List<Tree> trees, string id) { var (folder, file) = Split(id); return Path.GetFullPath(Path.Combine(trees[folder].Root, file)); }

    /// <summary>
    /// The content of a file, a link or a folder as one hash; null when there is nothing, "?" when it cannot be read. What programs
    /// save while they run does not count, every other file does.
    /// </summary>
    internal static string? Stamp(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            if (info.LinkTarget is { } to) return "link " + to;
            if (info is FileInfo file) return file.Exists ? Hash(path) : null;
            var all = new List<string>();
            var open = new Stack<string>([path]);
            while (open.TryPop(out var folder))
                foreach (var e in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                {
                    if (Saved(e.Name)) continue;
                    var rel = Path.GetRelativePath(path, e.FullName).Replace('\\', '/');
                    if (e.LinkTarget is { } link) all.Add(rel + "\tlink " + link);
                    else if (e is DirectoryInfo) { all.Add(rel + "/"); open.Push(e.FullName); }
                    else all.Add(rel + "\t" + Hash(e.FullName));
                }
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', all.Order(StringComparer.Ordinal)))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "?"; }

        static string Hash(string file) { using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return Convert.ToHexString(SHA256.HashData(s)); }
    }

    // What is different now: at the end of a session its work; later also the work of others.
    private static Work Differences(string backupDir)
    {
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

    private static List<(string Copy, string Target)> Entries(string backupDir) =>
        [.. File.ReadAllLines(Path.Combine(backupDir, Manifest)).Select(l => l.Split('\t', 2)).Where(p => p.Length == 2 && p[0].Length > 0)
            .Select(p => (Path.Combine(backupDir, p[0]), p[1])).Where(p => File.Exists(p.Item1))];

    private const string Since = "changed since then, or another one of that name";

    /// <summary>What can be taken back now. Without a recorded end only the config and profile files, and nothing is taken away.</summary>
    internal static Plan Look(string backupDir)
    {
        var trees = Parse<Scene>(Path.Combine(backupDir, Before))?.Folders ?? [];
        var ended = Parse<Ended>(Path.Combine(backupDir, After));
        var plan = new Plan(backupDir, ended is not null, [], [], [], []);
        foreach (var (made, stamp) in ended?.Made ?? [])
            if (Present(made) is { } path)
            {
                if (stamp is not (null or "?") && Stamp(path) == stamp) plan.Take.Add((path, stamp));
                else plan.Stays.Add($"{path}: {Since}");
            }
        foreach (var (id, stamp) in ended?.Changed ?? [])
        {
            var (folder, file) = Split(id);
            string copy = CopyOf(backupDir, folder, file), target = TargetOf(trees, id);
            var now = Stamp(target);
            if (now == Stamp(copy)) continue;                   // it is back already
            if (now == stamp && now != "?") plan.Back.Add((copy, target, stamp)); else plan.Stays.Add($"{target}: {Since}");
        }
        foreach (var (copy, target) in Entries(backupDir)) LookAt(plan, copy, target);
        if (ended is null)
        {
            var other = Differences(backupDir);
            plan.Stays.AddRange(other.Made.Concat(other.Changed.Select(c => TargetOf(trees, c))).Select(p => $"{p}: new or changed since then, but the end of the setup was not recorded, so Mux cannot tell whose it is"));
        }
        return plan;
    }

    private static void LookAt(Plan plan, string copy, string target)
    {
        string name = Path.GetFileName(target);
        byte[] before = File.ReadAllBytes(copy);
        byte[]? now = File.Exists(target) ? File.ReadAllBytes(target) : null, end = plan.Recorded ? (File.Exists(EndOf(copy)) ? File.ReadAllBytes(EndOf(copy)) : null) : now;
        static bool Eq(byte[]? a, byte[]? b) => a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);
        if (Eq(now, before) || (plan.Recorded && Eq(end, before))) return;
        if (now is null) { if (end is null) plan.Files.Add((target, null, before, name)); else plan.Stays.Add($"{name}: removed since then"); return; }
        if (end is null) { plan.Stays.Add($"{name}: {Since}"); return; }
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            plan.Files.Add((target, now, before, name + (Eq(now, end) ? "" : " (what was written into it since then is only in the copy)")));
            return;
        }
        // Left unreadable by the setup, it was replaced with a default or is still broken: the whole file goes back.
        var n = ConfigMerge.Parse(now);
        var e = ConfigMerge.Parse(end);
        bool whole = e is null;
        if (ConfigMerge.Parse(before) is not { } b || (n is null && !whole) || (n is not null && ConfigMerge.TakeBack(b, e ?? n, n) is null))
        {
            plan.Stays.Add($"{name}: it cannot be compared with the one from before");
            return;
        }
        if (n is null) { plan.Files.Add((target, now, before, name + ": the whole file, the setup left it unreadable")); return; }
        var merged = ConfigMerge.TakeBack(b, e ?? n, n)!;
        plan.Stays.AddRange(merged.Changed.Select(k => $"{name}, {k}: changed since then"));
        plan.Stays.AddRange(merged.Safer.Select(k => $"{name}, {k}: the present value is the safer one"));
        if (JsonNode.DeepEquals(merged.Node, n)) return;
        plan.Files.Add((target, now, JsonNode.DeepEquals(merged.Node, b) ? before : Encoding.UTF8.GetBytes(merged.Node.ToJsonString(Setup.Setup.CfgSerialOpts)), whole ? name + ": the whole file, the setup left it unreadable" : $"{name}: {string.Join(", ", merged.Back)}"));
    }

    /// <summary>
    /// Carry out <paramref name="plan"/>. First every present file is copied to a folder of this try; if that fails nothing has
    /// changed (the exception says why). <paramref name="takeAway"/> moves a thing (from, to; returns why not). Each thing is
    /// looked at again right before. Returns what could not be done; then the backup stays for another try, else it is
    /// set aside, so the next undo goes one session further back.
    /// </summary>
    internal static List<string> Undo(Plan plan, Func<string, string, string?> takeAway, Action<string, byte[]>? write = null)
    {
        write ??= ConfigFile.Write;
        int n = 1;
        string aside;
        while (Path.Exists(aside = Path.Combine(plan.Dir, $"before-undo-{n}"))) n++;
        var targets = plan.Files.Select(f => f.Target).Concat(plan.Back.Select(b => b.Target)).ToList();
        var kept = new Dictionary<string, byte[]>();
        Directory.CreateDirectory(aside);
        for (int i = 0; i < targets.Count; i++)
            if (File.Exists(targets[i])) File.WriteAllBytes(Path.Combine(aside, $"{i}-{Path.GetFileName(targets[i])}"), kept[targets[i]] = File.ReadAllBytes(targets[i]));

        var failed = new List<string>();
        void Try(string path, Func<string?> act)
        {
            try { if (act() is { } why) failed.Add($"{path}: {why}"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed.Add($"{path}: {ex.Message}"); }
        }
        const string moved = "it changed just now";
        for (int i = 0; i < plan.Take.Count; i++)
        {
            var (path, stamp) = plan.Take[i];
            var to = Path.Combine(aside, "made", $"{i}-{Path.GetFileName(path)}");
            Try(path, () => Stamp(path) == stamp ? takeAway(path, to) : moved);
        }
        foreach (var (copy, target, stamp) in plan.Back)
            Try(target, () => { if (Stamp(target) != stamp) return moved; Directory.CreateDirectory(Path.GetDirectoryName(target)!); write(target, File.ReadAllBytes(copy)); return null; });
        foreach (var (target, now, then, _) in plan.Files)
            Try(target, () =>
            {
                var copied = kept.GetValueOrDefault(target);
                if (now is null ? copied is not null : copied is null || !now.AsSpan().SequenceEqual(copied)) return moved;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                write(target, then);
                return null;
            });
        if (failed.Count == 0) Try(plan.Dir, () => { Directory.Move(plan.Dir, plan.Aside); return null; });
        return failed;
    }

    // An extension the user kept since then moved from the apps folder to the extensions.
    private static string? Present(string made)
    {
        if (Path.Exists(made)) return made;
        var name = Path.GetFileName(made);
        var kept = Path.Combine(Extensions.ExtensionRegistry.DefaultDirectory, name);
        return Extensions.ExtensionHub.IsAppDirectory(made) && Extensions.ExtensionHub.WasKept(name) && Directory.Exists(kept) ? kept : null;
    }
}
