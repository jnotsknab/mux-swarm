using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace MuxSwarm.Engine;

public static partial class ServeMode
{
    /// <summary>
    /// <c>GET /api/session-search?q=words</c>: the saved sessions whose conversation holds every word, newest first,
    /// each with the text around the first one. Only what the user and the agent said is searched.
    /// </summary>
    internal static void MapSessionSearch(IEndpointRouteBuilder app, Func<string?> sessionsRoot) =>
        app.MapGet("/api/session-search", async context =>
        {
            var words = context.Request.Query["q"].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(8).ToArray();
            var root = sessionsRoot();
            if (words.Length == 0 || words.Sum(w => w.Length) < 2 || string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                await WriteJson(context, 200, new { items = Array.Empty<object>(), complete = true });
                return;
            }
            var (items, complete) = await Task.Run(() => SearchSessions(root, words, context.RequestAborted), context.RequestAborted);
            await WriteJson(context, 200, new { items = items.Select(h => new { name = h.Name, snippet = h.Snippet }), complete });
        });

    /// <summary>Stops after <paramref name="limit"/> hits, 2 000 sessions or 3 seconds; then <c>Complete</c> is false.</summary>
    internal static (List<(string Name, string Snippet)> Items, bool Complete) SearchSessions(string root, string[] words, CancellationToken ct, int limit = 50)
    {
        var items = new List<(string, string)>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var seen = 0;
        foreach (var dir in new DirectoryInfo(root).EnumerateDirectories().OrderByDescending(d => d.LastWriteTimeUtc))
        {
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(Path.Combine(dir.FullName, "agent_session.json"));
            if (!file.Exists || file.Length > 40_000_000) continue;
            if (items.Count >= limit || ++seen > 2000 || clock.ElapsedMilliseconds > 3000) return (items, false);
            try
            {
                if (Snippet(File.ReadAllBytes(file.FullName), words) is { } snippet) items.Add((dir.Name, snippet));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { /* unreadable or damaged: not a hit */ }
        }
        return (items, true);
    }

    /// <summary>The text around the first word, when the said text of the saved session holds all of them.</summary>
    private static string? Snippet(byte[] json, string[] words)
    {
        var data = json.AsMemory(json is [0xEF, 0xBB, 0xBF, ..] ? 3 : 0);
        using var doc = JsonDocument.Parse(data);
        if (!doc.RootElement.TryGetProperty("stateBag", out var bag) || !bag.TryGetProperty("InMemoryChatHistoryProvider", out var provider)
            || !provider.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array) return null;
        var found = new bool[words.Length];
        string? snippet = null;
        foreach (var message in messages.EnumerateArray())
        {
            var role = message.TryGetProperty("role", out var r) ? r.GetString() : null;
            if (role is not ("user" or "assistant") || !message.TryGetProperty("contents", out var contents) || contents.ValueKind != JsonValueKind.Array) continue;
            foreach (var content in contents.EnumerateArray())
            {
                var type = content.TryGetProperty("$type", out var t) || content.TryGetProperty("type", out t) ? t.GetString() : null;
                if (type != "text" || !content.TryGetProperty("text", out var value) || value.GetString() is not { } text) continue;
                for (var i = 0; i < words.Length; i++)
                {
                    var at = text.IndexOf(words[i], StringComparison.OrdinalIgnoreCase);
                    if (at < 0) continue;
                    found[i] = true;
                    if (i == 0 && snippet is null)
                    {
                        var from = Math.Max(0, at - 40);
                        var cut = text.Substring(from, Math.Min(text.Length - from, 120));
                        snippet = (from > 0 ? "…" : "") + string.Join(' ', cut.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                    }
                }
            }
        }
        return found.All(f => f) ? snippet : null;
    }
}
