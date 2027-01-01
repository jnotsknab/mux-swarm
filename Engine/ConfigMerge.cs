using System.Text.Json;
using System.Text.Json.Nodes;

namespace MuxSwarm.Engine;

/// <summary>
/// Takes a change of a config file back without touching what was changed afterwards: the file before the change, after it, and now.
/// Lists whose entries have an id or a name, or are words, are compared entry by entry.
/// </summary>
internal static class ConfigMerge
{
    /// <summary>The file afterwards, the keys that go back, those that stay because they were changed since, and those that stay because they protect.</summary>
    internal sealed record Result(JsonNode Node, List<string> Back, List<string> Changed, List<string> Safer);

    /// <summary>The object in this text, or null when it is none.</summary>
    internal static JsonObject? Parse(byte[] text)
    {
        try
        {
            using var stream = new MemoryStream(text);
            return JsonNode.Parse(new StreamReader(stream).ReadToEnd(), new JsonNodeOptions { PropertyNameCaseInsensitive = true },
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Null when a key is in one of them twice.</summary>
    internal static Result? TakeBack(JsonObject start, JsonObject end, JsonObject now)
    {
        try
        {
            List<string> back = [], changed = [], safer = [];
            var node = (JsonObject)Back(start, end, now, "", back, changed)!;
            Protect(now, node, safer);
            back.RemoveAll(b => safer.Any(s => b == s || b.StartsWith(s + ".", StringComparison.Ordinal)) || JsonNode.DeepEquals(now, node));
            return new Result(node, back, changed, safer);
        }
        catch (ArgumentException) { return null; }
    }

    private static JsonNode? Back(JsonNode? start, JsonNode? end, JsonNode? now, string path, List<string> back, List<string> changed)
    {
        if (JsonNode.DeepEquals(start, end) || JsonNode.DeepEquals(now, start)) return now?.DeepClone();
        // A section the setup left as it is now needs no look inside, except the whole file, whose keys are named one by one.
        if (path.Length > 0 && JsonNode.DeepEquals(now, end) && (start is null || now is null || start is not (JsonObject or JsonArray))) { back.Add(path); return start?.DeepClone(); }
        if (start is JsonObject so && end is JsonObject eo && now is JsonObject no && !(One(so) || One(eo) || One(no)))
        {
            var all = new JsonObject(new JsonNodeOptions { PropertyNameCaseInsensitive = true });
            foreach (var key in no.Select(p => p.Key).Concat(so.Select(p => p.Key)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var value = Back(so[key], eo[key], no[key], path.Length == 0 ? key : path + "." + key, back, changed);
                if (value is not null || (no.ContainsKey(key) && no[key] is null)) all[key] = value;
            }
            return all;
        }
        if (start is JsonArray sa && end is JsonArray ea && now is JsonArray na && Named(sa) is { } s && Named(ea) is { } e && Named(na) is { } n)
        {
            var all = new JsonArray();
            foreach (var (key, item) in n)
                if (Back(s.GetValueOrDefault(key), e.GetValueOrDefault(key), item, $"{path}.{key}", back, changed) is { } value) all.Add(value);
            int at = 0;
            foreach (var (key, item) in s)
            {
                if (!n.ContainsKey(key) && Back(item, e.GetValueOrDefault(key), null, $"{path}.{key}", back, changed) is { } value) all.Insert(Math.Min(at, all.Count), value);
                at++;
            }
            return all;
        }
        if (JsonNode.DeepEquals(now, end)) { back.Add(path); return start?.DeepClone(); }
        changed.Add(path);
        return now?.DeepClone();
    }

    // A program, a provider or a sign-in is one thing: half of an old one and half of a new one is neither.
    private static bool One(JsonObject o) => o.ContainsKey("command") || o.ContainsKey("endpoint") || o.ContainsKey("url") || o.ContainsKey("token");

    private static Dictionary<string, JsonNode?>? Named(JsonArray list)
    {
        var all = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var item in list)
        {
            var key = item is JsonObject o ? Word(o["id"]) ?? Word(o["name"]) : Word(item);
            if (key is null || !all.TryAdd(key, item)) return null;
        }
        return all;
    }

    private static string? Word(JsonNode? n) => n?.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : null;
    private static bool On(JsonNode? n) => n?.GetValueKind() == JsonValueKind.True;
    private static JsonNode? Of(JsonObject root, string section, string key) => (root[section] as JsonObject)?[key];

    // ---- Undo never makes an install less safe: where the present value protects more, it stays.

    private static void Protect(JsonObject now, JsonObject to, List<string> safer)
    {
        void Keep(string section, string? key = null)
        {
            var was = key is null ? now[section] : Of(now, section, key);
            var at = key is null ? to : to.Section(section);
            if (was is null) at.Remove(key ?? section); else at[key ?? section] = was.DeepClone();
            safer.Add(key is null ? section : section + "." + key);
        }

        if (On((Of(now, "serve", "auth") as JsonObject)?["enabled"]) && !JsonNode.DeepEquals(Of(now, "serve", "auth"), Of(to, "serve", "auth"))) Keep("serve", "auth");
        foreach (var (section, key) in new[] { ("serve", "editable"), ("serve", "configExposed"), ("daemon", "enabled") })
            if (!On(Of(now, section, key)) && On(Of(to, section, key))) Keep(section, key);
        static bool Local(JsonNode? n) => n is null || Word(n) is { } a && (a is "localhost" or "::1" or "[::1]" || a.StartsWith("127.", StringComparison.Ordinal));
        if (!JsonNode.DeepEquals(now["serveAddress"], to["serveAddress"]) && !Local(to["serveAddress"])) Keep("serveAddress");
        if ((Word(Of(now, "sandbox", "backend")) ?? "host") != "host" && !JsonNode.DeepEquals(now["sandbox"], to["sandbox"])) Keep("sandbox");

        static int Files(JsonNode? n) => (Word(n) ?? "standard").Trim().ToLowerInvariant() switch { "none" => 0, "lax" or "yolo" => 1, "secure" => 3, _ => 2 };
        static int Shell(JsonNode? n) => (Word(n) ?? "off").Trim().ToLowerInvariant() switch { "prompt" => 2, "allowlist" => 1, _ => 0 };
        if (Files(Of(now, "filesystem", "securityMode")) > Files(Of(to, "filesystem", "securityMode"))) Keep("filesystem", "securityMode");
        if (Shell(Of(now, "shell", "securityMode")) > Shell(Of(to, "shell", "securityMode"))) Keep("shell", "securityMode");

        // Lists that allow something may get shorter, not longer.
        foreach (var (section, key) in new[] { ("extensions", "trusted"), ("extensions", "unsandboxed"), ("filesystem", "allowedPaths"), ("shell", "allowedCommands") })
        {
            if (Of(to, section, key) is not JsonArray list) continue;
            var had = (Of(now, section, key) as JsonArray ?? []).Select(Word).ToHashSet();
            if (list.RemoveAll(n => !had.Contains(Word(n))) > 0) safer.Add(section + "." + key);
        }
    }
}
