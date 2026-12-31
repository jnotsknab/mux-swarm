using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MuxSwarm.Engine;

public static partial class ServeMode
{
    /// <summary>Policy of <c>/preview-frame</c>: scripts may run, but never with this server's origin.</summary>
    internal const string PreviewFramePolicy =
        "sandbox allow-scripts allow-forms allow-popups allow-modals allow-downloads";

    private static readonly byte[] PreviewFramePage =
        ("<!doctype html><meta charset=\"utf-8\"><title>Preview</title><script>" +
         "addEventListener('message',function on(e){if(e.source!==parent||!e.data||typeof e.data.muxPreview!=='string')return;" +
         "removeEventListener('message',on);document.open();document.write(e.data.muxPreview);document.close();});</script>")
        .Select(c => (byte)c).ToArray();

    // ---- the pictures, styles and scripts beside a previewed page ----
    // The page runs without an origin and must never hold the serve token, so it cannot load them from /api. Instead the UI
    // asks for a ticket, and the page's base address carries it: web assets only, one folder tree, for a limited time.
    private sealed record PreviewTicket(string Folder, DateTime Until);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, PreviewTicket> PreviewTickets = new(StringComparer.Ordinal);
    internal static TimeSpan PreviewTicketLife = TimeSpan.FromHours(1);

    private static readonly Dictionary<string, string> PreviewAssets = new(StringComparer.OrdinalIgnoreCase)
    {
        [".css"] = "text/css", [".js"] = "text/javascript", [".mjs"] = "text/javascript", [".wasm"] = "application/wasm",
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp",
        [".avif"] = "image/avif", [".svg"] = "image/svg+xml", [".ico"] = "image/x-icon", [".bmp"] = "image/bmp",
        [".woff"] = "font/woff", [".woff2"] = "font/woff2", [".ttf"] = "font/ttf", [".otf"] = "font/otf",
        [".mp3"] = "audio/mpeg", [".ogg"] = "audio/ogg", [".wav"] = "audio/wav", [".mp4"] = "video/mp4", [".webm"] = "video/webm",
    };

    /// <summary>A ticket for the assets of the page <paramref name="rel"/> (a path below the sandbox): those in the top folder it is in.</summary>
    internal static string NewPreviewTicket(string rel)
    {
        var now = DateTime.UtcNow;
        foreach (var (key, old) in PreviewTickets) if (old.Until < now) PreviewTickets.TryRemove(key, out _);
        var cut = rel.IndexOf('/');
        var ticket = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        PreviewTickets[ticket] = new PreviewTicket(cut < 0 ? "" : rel[..(cut + 1)], now + PreviewTicketLife);
        return ticket;
    }

    // GET /preview-files/{ticket}/{path below the sandbox}
    private static async Task HandlePreviewAsset(HttpContext context, string rest)
    {
        var cut = rest.IndexOf('/');
        var rel = cut < 0 ? "" : rest[(cut + 1)..];
        string? full = null, type = null;
        if (cut > 0 && PreviewTickets.TryGetValue(rest[..cut], out var ticket) && ticket.Until > DateTime.UtcNow
            && PreviewAssets.TryGetValue(Path.GetExtension(rel), out type) && SafeJoin(_sandboxRoot, rel) is { } joined)
            full = ResolveServableFile(joined, FileRoots(), FileExcludes());
        else ticket = null;
        // Judged on the resolved path, so ".." does not lead out of the folder. Links follow the rules of the file API.
        if (full is null || SandboxRelative(full, _sandboxRoot) is not { } inside || !inside.StartsWith(ticket!.Folder, StringComparison.Ordinal))
        {
            context.Response.StatusCode = 404;
            return;
        }
        var headers = context.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "no-store";
        headers.ContentSecurityPolicy = "sandbox";
        // Fonts and module scripts load only with this header, because the page has no origin of its own.
        if (type!.StartsWith("font/", StringComparison.Ordinal) || type is "text/javascript" or "text/css") headers.AccessControlAllowOrigin = "*";
        await TypedResults.PhysicalFile(full, type, enableRangeProcessing: true).ExecuteAsync(context);
    }

    /// <summary>A file's path below the sandbox (forward slashes), or null when it is not inside it.</summary>
    internal static string? SandboxRelative(string? full, string sandbox)
    {
        if (full is null || string.IsNullOrEmpty(sandbox)) return null;
        var rel = Path.GetRelativePath(Path.GetFullPath(sandbox), full);
        return Path.IsPathRooted(rel) || rel == ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? null : rel.Replace('\\', '/');
    }

    /// <summary>
    /// The new web UI's small additions. <c>GET /api/sandbox-path?path=</c> answers <c>{ rel }</c> for a file the
    /// file API may serve, so the editor knows what it can save through <c>/api/save/sandbox</c>.
    /// <c>GET /preview-frame</c>: an empty page the web UI writes a previewed HTML file into. A srcdoc frame would
    /// inherit the UI's script policy; this page has its own, and its sandbox header gives it an opaque origin even
    /// when it is opened directly, so the file's scripts cannot read the UI's storage or token. It holds no data.
    /// </summary>
    internal static void UsePreviewFrame(WebApplication app) =>
        app.Use(async (context, next) =>
        {
            // Runs after the auth gate, like every /api request.
            if (context.Request.Path == "/api/sandbox-path" && HttpMethods.IsGet(context.Request.Method))
            {
                var full = ResolveServableFile(context.Request.Query["path"].FirstOrDefault(), FileRoots(), FileExcludes());
                await WriteJson(context, 200, new { rel = SandboxRelative(full, _sandboxRoot) });
                return;
            }
            if (context.Request.Path == "/api/preview-ticket" && HttpMethods.IsPost(context.Request.Method))
            {
                var page = ResolveServableFile(context.Request.Query["path"].FirstOrDefault(), FileRoots(), FileExcludes());
                var rel = SandboxRelative(page, _sandboxRoot);
                await WriteJson(context, rel is null ? 404 : 200, rel is null ? new { error = "not a page in the sandbox" } : (object)new { ticket = NewPreviewTicket(rel) });
                return;
            }
            if (context.Request.Path.StartsWithSegments("/preview-files", out var asset) && HttpMethods.IsGet(context.Request.Method))
            {
                await HandlePreviewAsset(context, asset.Value?.TrimStart('/') ?? "");
                return;
            }
            if (context.Request.Path != "/preview-frame" || !HttpMethods.IsGet(context.Request.Method)) { await next(); return; }
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = PreviewFramePolicy;
            headers.XContentTypeOptions = "nosniff";
            headers.CacheControl = "no-store";
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.Body.WriteAsync(PreviewFramePage);
        });
}
