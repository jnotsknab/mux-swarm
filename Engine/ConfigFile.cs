using System.Text.Json;
using System.Text.Json.Nodes;

namespace MuxSwarm.Engine;

/// <summary>Writes to Config.json that keep what is on disk: edits made there since this process read the file stay.</summary>
internal static class ConfigFile
{
    private static readonly Lock Gate = new();

    /// <summary>
    /// Change some keys of Config.json as it is on disk. Keys are found without regard to case, as when the file is
    /// loaded. A file that cannot be read is left alone (<see cref="JsonException"/>).
    /// </summary>
    internal static void Update(Action<JsonObject> change)
    {
        lock (Gate)
        {
            var path = PlatformContext.ConfigPath;
            var root = File.Exists(path)
                ? JsonNode.Parse(File.ReadAllText(path), new JsonNodeOptions { PropertyNameCaseInsensitive = true },
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                : JsonSerializer.SerializeToNode(App.Config, Setup.Setup.CfgSerialOpts);
            if (root is not JsonObject config) throw new JsonException("Config.json is not a JSON object");
            try { change(config); }
            catch (ArgumentException ex) { throw new JsonException("a key is in Config.json twice: " + ex.Message, ex); }
            Write(path, config.ToJsonString(Setup.Setup.CfgSerialOpts));
        }
    }

    /// <summary>The object at <paramref name="key"/>, created when missing.</summary>
    internal static JsonObject Section(this JsonObject parent, string key)
    {
        if (parent[key] is JsonObject section) return section;
        section = new JsonObject(new JsonNodeOptions { PropertyNameCaseInsensitive = true });
        parent[key] = section;
        return section;
    }

    /// <summary>Put <paramref name="value"/> into the list at <paramref name="key"/>, or take it out.</summary>
    internal static void SetListed(this JsonObject parent, string key, string value, bool listed)
    {
        if (parent[key] is not JsonArray list) { if (!listed) return; parent[key] = list = []; }
        bool Same(JsonNode? n) => n?.GetValueKind() == JsonValueKind.String && n.GetValue<string>() == value;
        if (!listed) list.RemoveAll(Same);
        else if (!list.Any(Same)) list.Add((JsonNode)value);
    }

    /// <summary>
    /// Replace a config file: a failed write (full disk) leaves the old one. The new file is never open to
    /// more users than the old one, and a link stays a link. Where the file itself cannot be replaced (mounted on its own), it is written in place.
    /// </summary>
    internal static void Write(string path, string text) => Write(path, System.Text.Encoding.UTF8.GetBytes(text));

    /// <inheritdoc cref="Write(string, string)"/>
    internal static void Write(string path, byte[] data)
    {
        lock (Gate)
        {
            var target = (File.Exists(path) ? File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName : null) ?? path;
            var tmp = target + ".tmp";
            bool complete = false;
            try
            {
                File.Delete(tmp);
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows() && File.Exists(target)) options.UnixCreateMode = File.GetUnixFileMode(target);
                using (var file = new FileStream(tmp, options)) file.Write(data);
                complete = true;
                File.Move(tmp, target, overwrite: true);
            }
            catch (Exception ex) when (complete ? ex is IOException or UnauthorizedAccessException : ex is UnauthorizedAccessException)
            {
                File.WriteAllBytes(target, data);
            }
            finally
            {
                try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a leftover is replaced next time */ }
            }
        }
    }
}
