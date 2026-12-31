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

    /// <summary>A file's path below the sandbox (forward slashes), or null when it is not inside it.</summary>
    internal static string? SandboxRelative(string? full, string sandbox)
    {
        if (full is null || string.IsNullOrEmpty(sandbox)) return null;
        var rel = Path.GetRelativePath(Path.GetFullPath(sandbox), full);
        return Path.IsPathRooted(rel) || rel == ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? null : rel.Replace('\\', '/');
    }

    /// <summary>
    /// The new web UI's two small additions. <c>GET /api/sandbox-path?path=</c> answers <c>{ rel }</c> for a file the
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
            if (context.Request.Path != "/preview-frame" || !HttpMethods.IsGet(context.Request.Method)) { await next(); return; }
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = PreviewFramePolicy;
            headers.XContentTypeOptions = "nosniff";
            headers.CacheControl = "no-store";
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.Body.WriteAsync(PreviewFramePage);
        });
}
