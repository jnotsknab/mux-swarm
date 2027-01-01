using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MuxSwarm.Engine;

public static partial class ServeMode
{
    /// <summary>One read of the built web UI. <c>Rev</c> is a hash of the content and part of every asset address.</summary>
    private sealed record WebUiBuild(string Rev, string Page, IReadOnlyDictionary<string, byte[]> Assets);

    /// <summary>
    /// Serve the web UI: <c>/</c> is the page (with its Content-Security-Policy) and <c>/ui/&lt;rev&gt;/*</c> its files.
    /// <c>/?ui=classic</c> passes through to the classic page, and so does <c>/</c> when the built files are missing.
    /// The classic page opens its threads as <c>/?thread=&lt;id&gt;</c> in frames of its own, so that stays the classic
    /// page too. <c>/?ui=next</c> always means this page and says so when it is not built. Like the classic page's files
    /// these are static and need no token; /api and /ws stay behind the auth gate.
    /// </summary>
    internal static void UseWebUi(WebApplication app, string? root = null)
    {
        root ??= Path.Combine(PlatformContext.BaseDirectory, "Runtime", "web-ui");
        WebUiBuild? build = null;
        UsePreviewFrame(app);

        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (request.Path.StartsWithSegments("/ui", StringComparison.Ordinal, out var rest))
            {
                // Served from memory under the revision it was hashed with, so one page never mixes two builds.
                var parts = (rest.Value ?? "").Split('/', 3);
                var current = build ??= LoadWebUi(root);   // one read: a page load may replace it meanwhile
                if (parts.Length == 3 && current is not null && parts[1] == current.Rev && current.Assets.TryGetValue(parts[2], out var bytes))
                    await SendWebUi(context, 200, WebUiContentType(parts[2]), bytes, "public, max-age=31536000, immutable");
                else
                    await SendWebUi(context, 404, "text/plain; charset=utf-8", "Not found"u8.ToArray(), "no-store");
            }
            // Read again on each page load, so a rebuild shows without restarting serve.
            else if ((request.Path == "/" || request.Path == "/index.html") && WantsWebUi(request.Query) is var wanted and not WebUiChoice.Classic
                     && ((build = LoadWebUi(root)) is not null || wanted == WebUiChoice.Next))
            {
                var page = build?.Page ??
                    "<!doctype html><meta charset=\"utf-8\"><title>Mux-Swarm</title><h1>The new web UI is not built</h1>" +
                    "<p>Its files are missing from Runtime/web-ui next to the program. Build or reinstall Mux-Swarm, " +
                    "or <a href=\"/?ui=classic\">use the classic web UI</a>.</p>";
                context.Response.Headers.ContentSecurityPolicy = WebUiPolicy(page);
                await SendWebUi(context, build is null ? 503 : 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(page), "no-store");
            }
            else
            {
                await next();
            }
        });
    }

    private enum WebUiChoice { Default, Next, Classic }

    /// <summary>Which page the address asks for.</summary>
    private static WebUiChoice WantsWebUi(IQueryCollection query) =>
        query["ui"] == "next" ? WebUiChoice.Next
        : query["ui"] == "classic" || !string.IsNullOrEmpty(query["thread"]) ? WebUiChoice.Classic
        : WebUiChoice.Default;

    /// <summary>
    /// Scripts come only from this server; the one inline script (the import map) is allowed by its hash. Styles may be
    /// inline (components and the code editor set them). Images may also be data:, blob: and https:, sound and video blob: and https: (a player in an extension). The ipc entries are
    /// the desktop shell's bridge. The two font hosts serve a font the user picked in Settings that the computer does not
    /// have. Extensions in the apps folder need WebAssembly, blob: workers and data, and may show other websites in a frame, where those
    /// run in their own origin. The node graph tests and messages other runtimes over their own sockets, so ws: and wss:
    /// connections may go anywhere. Anything a later feature needs is added here, with the reason.
    /// </summary>
    private static string WebUiPolicy(string page)
    {
        var scripts = "'self'";
        foreach (Match m in Regex.Matches(page, "<script type=\"importmap\">(.*?)</script>"))
            scripts += $" 'sha256-{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(m.Groups[1].Value)))}'";
        return $"default-src 'self'; script-src {scripts} 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; img-src 'self' data: blob: https:; " +
               "font-src 'self' https://fonts.gstatic.com; " +
               "media-src 'self' blob: https:; worker-src 'self' blob:; connect-src 'self' blob: data: http: https: ws: wss: ipc: http://ipc.localhost; " +
               "frame-src 'self' blob: http: https:; object-src 'none'; base-uri 'none'";
    }

    /// <summary>The built files, or null when the UI was not built (or is being rebuilt right now).</summary>
    private static WebUiBuild? LoadWebUi(string root)
    {
        try
        {
            if (!File.Exists(Path.Combine(root, "index.html")) || !File.Exists(Path.Combine(root, "main.js")))
                return null;
            var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                files[Path.GetRelativePath(root, path).Replace('\\', '/')] = File.ReadAllBytes(path);

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var (name, bytes) in files)
            {
                hash.AppendData(Encoding.UTF8.GetBytes($"{name}\0{bytes.Length}\0"));
                hash.AppendData(bytes);
            }
            var rev = Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
            var page = Encoding.UTF8.GetString(files["index.html"]).Replace("{rev}", rev);
            files.Remove("index.html");
            return new WebUiBuild(rev, page, files);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string WebUiContentType(string name) => Path.GetExtension(name) switch
    {
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        _ => "text/plain; charset=utf-8",
    };

    private static async Task SendWebUi(HttpContext context, int status, string type, byte[] body, string cache)
    {
        var response = context.Response;
        response.StatusCode = status;
        response.ContentType = type;
        response.ContentLength = body.Length;
        response.Headers.CacheControl = cache;
        response.Headers.XContentTypeOptions = "nosniff";
        if (!HttpMethods.IsHead(context.Request.Method))
            await response.Body.WriteAsync(body);
    }
}
