using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Http;

namespace MuxSwarm.Engine;

public static partial class ServeMode
{
    /// <summary>
    /// Whether the web UI may turn file editing and config editing on or off: only for a signed-in user (the auth
    /// gate has checked the token) or when the server accepts connections from this computer only. A thread process
    /// never does: it signs in with a token of its own, whatever the server the user talks to requires.
    /// </summary>
    internal static bool AccessChangeAllowed => !_isThreadChild && (_authEnabled || _loopbackOnly);

    /// <summary>
    /// Whether the page may turn config editing on: only with sign-in, also on a loopback-only server. The files hold
    /// keys and name the programs that are started, so "can reach the page" is not enough.
    /// </summary>
    internal static bool ConfigAccessAllowed => !_isThreadChild && _authEnabled;

    /// <summary>
    /// <c>POST /api/serve-access</c> <c>{"editable": bool, "configExposed": bool}</c> (either or both): set
    /// <c>serve.editable</c> / <c>serve.configExposed</c> now and in Config.json. 403 unless
    /// <see cref="AccessChangeAllowed"/>; turning <c>configExposed</c> on also needs <see cref="ConfigAccessAllowed"/>.
    /// Turning it off is always allowed.
    /// </summary>
    internal static void MapServeAccess(IEndpointRouteBuilder app) => app.MapPost("/api/serve-access", HandleServeAccess);

    private static readonly object _accessLock = new();

    private static async Task HandleServeAccess(HttpContext context)
    {
        if (!AccessChangeAllowed)
        {
            await WriteJson(context, 403, new { error = "This server is reachable from other devices without sign-in, so this cannot be changed from the page. Turn on serve.auth or bind to 127.0.0.1 in Config.json, then restart." });
            return;
        }
        bool? editable = null, exposed = null;
        try
        {
            using var doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            bool? Flag(string name) => doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
            if (doc.RootElement.ValueKind == JsonValueKind.Object) (editable, exposed) = (Flag("editable"), Flag("configExposed"));
        }
        catch (JsonException) { /* reported below */ }
        if (editable is null && exposed is null)
        {
            await WriteJson(context, 400, new { error = "Expected { editable: true|false } and/or { configExposed: true|false }" });
            return;
        }
        if (exposed == true && !ConfigAccessAllowed)
        {
            await WriteJson(context, 403, new { error = "Config editing can only be turned on from the page when sign-in is on. Set serve.auth.enabled to true and serve.auth.token to a secret of your own in Config.json, restart, then sign in." });
            return;
        }

        try
        {
            lock (_accessLock) SaveAccess(PlatformContext.ConfigPath, editable, exposed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            await WriteJson(context, 500, new { error = $"Config.json was not changed: {ex.Message}" });
            return;
        }
        var serve = App.Config.Serve ??= new ServeConfig();
        if (editable is { } e) serve.Editable = e;
        if (exposed is { } x) serve.ConfigExposed = x;
        MuxConsole.WriteWarning($"Changed from the web UI: serve.editable={serve.Editable}, serve.configExposed={serve.ConfigExposed}.");
        await WriteJson(context, 200, new { editable = serve.Editable, configExposed = serve.ConfigExposed });
    }

    /// <summary>Set the two flags in the file as it is on disk, so nothing else in it changes.</summary>
    private static void SaveAccess(string path, bool? editable, bool? exposed)
    {
        var read = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        var root = (File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path), documentOptions: read) : null) as JsonObject ?? new JsonObject();
        if (root["serve"] is not JsonObject serve) root["serve"] = serve = new JsonObject();
        if (editable is { } e) serve["editable"] = e;
        if (exposed is { } x) serve["configExposed"] = x;
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }
}
