using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MuxSwarm.Engine;

namespace MuxSwarm.State;

/// <summary>
/// The daemon as it is saved: the <c>daemon</c> section of Config.json, and beside that file a small folder with one lock
/// and one "last fired" file per trigger. Every Mux process on the same Config.json shares them, so a trigger has one
/// owner at a time; the lock ends with the process that holds it.
/// </summary>
internal static class DaemonStore
{
    /// <summary>Changes when Config.json was written; null when there is none.</summary>
    internal static (DateTime, long)? Stamp()
    {
        try { var f = new FileInfo(PlatformContext.ConfigPath); return f.Exists ? (f.LastWriteTimeUtc, f.Length) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The saved daemon section with a distinct id for every trigger, or null when the file cannot be read right now.</summary>
    internal static DaemonConfig? Read()
    {
        try
        {
            // Shared for writing and deleting, so that reading never makes another process fail to save.
            using var file = new FileStream(PlatformContext.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var text = new StreamReader(file);
            var root = JsonNode.Parse(text.ReadToEnd(), new JsonNodeOptions { PropertyNameCaseInsensitive = true },
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
            if (root is null) return null;
            var daemon = root["daemon"].Deserialize<DaemonConfig>(Setup.Setup.CfgSerialOpts) ?? new DaemonConfig();
            NameTriggers(daemon);
            return daemon;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    /// <summary>Give every trigger of a loaded section an id of its own.</summary>
    internal static void NameTriggers(DaemonConfig daemon)
    {
        daemon.Triggers = [.. (daemon.Triggers ?? []).Where(t => t is not null)];
        var ids = DistinctIds([.. daemon.Triggers.Select(t => (t.Id, t.Type))]);
        for (int i = 0; i < ids.Count; i++) (daemon.Triggers[i].Id, daemon.Triggers[i].Type) = (ids[i], daemon.Triggers[i].Type ?? "");
    }

    /// <summary>
    /// Ids as Mux uses them: a repeated id gets a number (<c>rt1</c>, <c>rt1-2</c>), a missing one is made from the type.
    /// The same list always gives the same ids, so reading needs no write. A webhook without an id stays without (it has no address).
    /// </summary>
    internal static List<string> DistinctIds(IReadOnlyList<(string? Id, string? Type)> triggers)
    {
        var given = triggers.Select(t => t.Id ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new List<string>();
        foreach (var (id, type) in triggers)
        {
            var name = id ?? "";
            if (string.IsNullOrWhiteSpace(name) && !string.Equals(type, "webhook", StringComparison.OrdinalIgnoreCase))
                for (int n = 1; given.Contains(name = $"{(string.IsNullOrWhiteSpace(type) ? "trigger" : type)}{n}") || used.Contains(name); n++) { }
            else if (!string.IsNullOrWhiteSpace(name) && used.Contains(name))
                for (int n = 2; given.Contains(name = $"{id}-{n}") || used.Contains(name); n++) { }
            used.Add(name);
            ids.Add(name);
        }
        return ids;
    }

    /// <summary>Change the saved section. Returns why it could not be written, or null.</summary>
    private static string? Change(Action<JsonObject, JsonArray> change)
    {
        try
        {
            using var alone = Alone();
            ConfigFile.Update(root =>
            {
                var daemon = root.Section("daemon");
                if (daemon["triggers"] is not JsonArray triggers) daemon["triggers"] = triggers = [];
                var saved = triggers.OfType<JsonObject>().ToList();
                var ids = DistinctIds([.. saved.Select(t => (Text(t, "id"), Text(t, "type")))]);
                for (int i = 0; i < ids.Count; i++)
                    if (ids[i] != (Text(saved[i], "id") ?? "")) saved[i]["id"] = ids[i];
                change(daemon, triggers);
            });
            return null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return ex.Message; }
    }

    private static string? Text(JsonObject o, string key) => o[key]?.GetValueKind() == JsonValueKind.String ? o[key]!.GetValue<string>() : null;
    private static bool Is(JsonNode? t, string id) => t is JsonObject o && string.Equals(Text(o, "id"), id, StringComparison.OrdinalIgnoreCase);

    internal static string? SetEnabled(bool on) => Change((daemon, _) => daemon["enabled"] = on);

    /// <summary>Save a new trigger. When its id was saved meanwhile, it gets the next free number. <paramref name="turnOn"/> also turns the daemon on.</summary>
    internal static string? Add(DaemonTrigger trigger, bool turnOn) => Change((daemon, triggers) =>
    {
        var id = trigger.Id;
        for (int n = 2; triggers.Any(t => Is(t, trigger.Id)); n++) trigger.Id = $"{id}-{n}";
        triggers.Add(JsonSerializer.SerializeToNode(trigger, Setup.Setup.CfgSerialOpts));
        if (turnOn) daemon["enabled"] = true;
    });

    internal static string? Remove(string id)
    {
        var error = Change((_, triggers) => triggers.RemoveAll(t => Is(t, id)));
        if (error is null)
            try { Forget(id); File.Delete(FileFor(id, ".last")); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* only the time it last ran */ }
        return error;
    }

    internal static string? SetMuted(IReadOnlyCollection<string> ids, bool muted) => Change((_, triggers) =>
    {
        foreach (var t in triggers.OfType<JsonObject>().Where(t => ids.Any(id => Is(t, id))))
            if (muted) t["muted"] = true; else t.Remove("muted");
    });

    // ---- shared by all processes on this Config.json ----

    /// <summary>Two processes that change the section at the same time do it one after the other.</summary>
    private static IDisposable? Alone()
    {
        for (int i = 0; i < 40; i++, Thread.Sleep(50))
            if (Hold(Path.Combine(Folder, "config.lock")) is { } held) return held;
        return null;
    }

    /// <summary>
    /// Lock a file until it is disposed or the process ends; null while another one holds it. A file that another user left
    /// here (Mux ran once with sudo) cannot be written but still be locked, so both users exclude each other. When it cannot
    /// even be read or made, a file in the temp folder keeps the processes of this user apart.
    /// </summary>
    private static IDisposable? Hold(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { }
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or FileNotFoundException) { }      // not there: the folder is the other user's
        catch (IOException) { return null; }
        var own = Path.Combine(Path.GetTempPath(), $"mux-daemon-{Key(Environment.UserName + "|" + path)}.lock");
        try { return new FileStream(own, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    private static (string Config, string Folder)? _folder;

    private static string Folder
    {
        get
        {
            var config = Path.GetFullPath(PlatformContext.ConfigPath);
            if (_folder is { } known && known.Config == config) return known.Folder;
            try { config = File.ResolveLinkTarget(config, returnFinalTarget: true)?.FullName ?? config; } catch (IOException) { }
            var folder = Path.Combine(Path.GetDirectoryName(config)!, "daemon.state");
            try
            {
                Directory.CreateDirectory(folder);
                var probe = Path.Combine(folder, Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "");
                File.Delete(probe);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Configuration mounted read-only: the temp folder, with a name every process derives from the same path.
                folder = Path.Combine(Path.GetTempPath(), "mux-daemon-" + Key(config));
                Directory.CreateDirectory(folder);
            }
            _folder = (Path.GetFullPath(PlatformContext.ConfigPath), folder);
            return folder;
        }
    }

    private static string Key(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    private static string FileFor(string id, string ending) => Path.Combine(Folder, Key(id.ToLowerInvariant()) + ending);

    /// <summary>Become the owner of a trigger, or null while another process (or another runner in this one) is. The file
    /// stays when the owner ends: deleting it would let two processes hold two different files of one name.</summary>
    internal static IDisposable? TryOwn(string id) => Hold(FileFor(id, ".lock"));

    /// <summary>
    /// Take one scheduled time; false when it was already taken. The lock keeps a trigger to one process at a time, this
    /// keeps the process that takes over from running what the one before it just ran.
    /// </summary>
    internal static bool Claim(string id, DateTime due)
    {
        var path = FileFor(id, $".{due:yyyyMMddHHmm}.due");
        try { new FileStream(path, FileMode.CreateNew, FileAccess.Write).Dispose(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return !File.Exists(path); }
        Forget(id, except: path);
        return true;
    }

    private static void Forget(string id, string? except = null)
    {
        try { foreach (var old in Directory.GetFiles(Folder, Key(id.ToLowerInvariant()) + ".*.due")) if (Path.GetFileName(old) != Path.GetFileName(except)) File.Delete(old); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* small leftovers */ }
    }

    internal static void SaveFired(string id, DateTime utc)
    {
        try { File.WriteAllText(FileFor(id, ".last"), utc.ToString("o")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the lock still keeps it to one process */ }
    }

    /// <summary>When any process last ran this trigger (UTC).</summary>
    internal static DateTime? LastFired(string id)
    {
        try
        {
            return DateTime.TryParse(File.ReadAllText(FileFor(id, ".last")), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var utc) ? utc : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
