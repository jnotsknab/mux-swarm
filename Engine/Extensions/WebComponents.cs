using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MuxSwarm.Engine.Extensions;

/// <summary>One <c>web.components</c> entry: an ES module the web UI loads into a slot.</summary>
internal sealed class WebComponentManifest
{
    /// <summary>Unique within the extension: a-z, 0-9, '-', max 32.</summary>
    [JsonPropertyName("id")] public string Id { get; set; } = "";

    /// <summary>A <c>.js</c> / <c>.mjs</c> file under the assets folder, exporting <c>default { component }</c>.</summary>
    [JsonPropertyName("module")] public string Module { get; set; } = "";

    /// <summary><c>panel</c>, <c>header.actions</c>, <c>composer.actions</c>, <c>composer.above</c> or <c>tool.card</c>.
    /// Optional when <see cref="Replaces"/> is set.</summary>
    [JsonPropertyName("slot")] public string? Slot { get; set; }

    /// <summary>Title of a panel or control.</summary>
    [JsonPropertyName("title")] public string? Title { get; set; }

    /// <summary>Icon name from the web UI's set.</summary>
    [JsonPropertyName("icon")] public string? Icon { get; set; }

    /// <summary>Tool names a <c>tool.card</c> draws; a trailing <c>*</c> matches a prefix.</summary>
    [JsonPropertyName("match")] public List<string>? Match { get; set; }

    /// <summary>Name of a built-in part to replace or wrap (<c>composer</c>, <c>tool.card:run_*</c>, ...).</summary>
    [JsonPropertyName("replaces")] public string? Replaces { get; set; }
}

/// <summary>Validation of <c>web.components</c> and the file types served from a versioned asset address.</summary>
internal static partial class WebComponents
{
    /// <summary>The component contract version this build serves.</summary>
    internal const int Api = 1;

    private const int MaxComponents = 32;

    internal static readonly string[] Slots = ["panel", "header.actions", "composer.actions", "composer.above", "tool.card"];

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[a-z][a-zA-Z0-9._:*-]{0,95}$")]
    private static partial Regex PartPattern();

    /// <summary>Valid components; every rejected entry adds one problem and the rest still load.</summary>
    internal static IReadOnlyList<WebComponentManifest> Build(string name, string dir, WebManifest? web, List<string> problems)
    {
        if (web?.Components is not { Count: > 0 } list) return [];
        if (web.Api != Api)
        {
            problems.Add($"{name}: web.api must be {Api} when web.components is set; components skipped.");
            return [];
        }
        if (AssetsDirectory(dir, web) is not { } assets)
        {
            problems.Add($"{name}: the web assets folder is missing or outside the extension; components skipped.");
            return [];
        }
        var ok = new List<WebComponentManifest>();
        foreach (var c in list)
        {
            string id = c?.Id ?? "";
            string? why =
                c is null || !IdPattern().IsMatch(id) ? "needs an id (a-z, 0-9, '-', max 32)"
                : ok.Any(x => x.Id == id) ? "is declared twice"
                : string.IsNullOrEmpty(c.Module) || Path.GetExtension(c.Module).ToLowerInvariant() is not (".js" or ".mjs") ? "needs a .js module"
                : ExtensionWeb.ResolveInside(assets, c.Module) is null ? $"module '{c.Module}' was not found in the assets folder"
                : c.Slot is null && c.Replaces is null ? "needs a slot or replaces"
                : c.Slot is not null && !Slots.Contains(c.Slot) ? $"has unknown slot '{c.Slot}' (use {string.Join(", ", Slots)})"
                : c.Slot == "tool.card" && c.Match is not { Count: > 0 } ? "is a tool.card and needs match: [tool names]"
                : c.Replaces is not null && !PartPattern().IsMatch(c.Replaces) ? $"has an invalid replaces '{c.Replaces}'"
                : ok.Count >= MaxComponents ? $"is over the limit of {MaxComponents} components"
                : null;
            if (why is null) ok.Add(c!);
            else problems.Add($"{name}: web component '{id}' {why}; skipped.");
        }
        return ok;
    }

    /// <summary>The extension's assets folder (<c>web.assets</c>, default <c>web</c>), or null when missing or outside.</summary>
    internal static string? AssetsDirectory(string dir, WebManifest? web)
    {
        var rel = string.IsNullOrWhiteSpace(web?.Assets) ? "web" : web!.Assets!.Trim().TrimEnd('/', '\\');
        var full = Path.GetFullPath(Path.Combine(dir, rel.Replace('\\', '/')));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)) + Path.DirectorySeparatorChar;
        var cmp = PlatformContext.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.StartsWith(root, cmp) && Directory.Exists(full) ? full : null;
    }

    private const string Utf8 = "; charset=utf-8";

    /// <summary>Content types of <c>/ext/{name}/@{rev}/</c>; anything else is a 404.</summary>
    internal static readonly IReadOnlyDictionary<string, string> ContentTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".js"] = "text/javascript" + Utf8, [".mjs"] = "text/javascript" + Utf8, [".css"] = "text/css" + Utf8,
        [".json"] = "application/json" + Utf8, [".map"] = "application/json" + Utf8, [".html"] = "text/html" + Utf8,
        [".htm"] = "text/html" + Utf8, [".txt"] = "text/plain" + Utf8, [".md"] = "text/plain" + Utf8,
        [".csv"] = "text/csv" + Utf8, [".tsv"] = "text/tab-separated-values" + Utf8, [".xml"] = "text/xml" + Utf8,
        [".glsl"] = "text/plain" + Utf8, [".wgsl"] = "text/plain" + Utf8, [".wasm"] = "application/wasm",
        [".woff2"] = "font/woff2", [".woff"] = "font/woff", [".ttf"] = "font/ttf", [".otf"] = "font/otf",
        [".svg"] = "image/svg+xml", [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif", [".webp"] = "image/webp", [".avif"] = "image/avif", [".ico"] = "image/x-icon",
        [".mp3"] = "audio/mpeg", [".wav"] = "audio/wav", [".ogg"] = "audio/ogg", [".flac"] = "audio/flac",
        [".m4a"] = "audio/mp4", [".mp4"] = "video/mp4", [".webm"] = "video/webm", [".mov"] = "video/quicktime",
        [".vtt"] = "text/vtt" + Utf8, [".gltf"] = "model/gltf+json", [".glb"] = "model/gltf-binary",
        [".obj"] = "model/obj", [".stl"] = "model/stl", [".hdr"] = "application/octet-stream",
        [".ktx2"] = "image/ktx2", [".bin"] = "application/octet-stream", [".dat"] = "application/octet-stream",
        [".parquet"] = "application/octet-stream", [".sqlite"] = "application/octet-stream",
        [".db"] = "application/octet-stream", [".pdf"] = "application/pdf", [".zip"] = "application/zip",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
    };
}
