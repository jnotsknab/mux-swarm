using System.Collections.Concurrent;
using System.Text.Json;

namespace MuxSwarm.Engine.Extensions;

/// <summary>
/// The look of the web UI (theme, light or dark, colours, fonts, sizes) lives in the user's browser. A request goes to
/// the open pages as a <c>ui_look</c> event; the page checks and applies it and answers with what is on now.
/// </summary>
internal static class ExtensionLook
{
    private static readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> Waiting = new(StringComparer.Ordinal);

    /// <summary>The agent changed the look since this was set to false.</summary>
    internal static bool Changed;

    /// <summary>Ask the page. <paramref name="changes"/> null only reads. The answer is text for the agent.</summary>
    internal static async Task<string> AskAsync(JsonElement? changes, int waitMs = 9000, CancellationToken ct = default)
    {
        if (ExtensionHub.Pages() == 0) return "FAILED: no web page is open, so there is no look to read or change.";
        var id = Guid.NewGuid().ToString("N");
        var answer = Waiting[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            ExtensionHub.Emit(new { type = "ui_look", id, changes });
            var reply = await answer.Task.WaitAsync(TimeSpan.FromMilliseconds(waitMs), ct);
            bool ok = reply.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
            Changed |= ok && changes is not null;
            var message = reply.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : "";
            return (ok ? "OK" : "FAILED") + (string.IsNullOrEmpty(message) ? "" : ": " + message)
                + (reply.TryGetProperty("look", out var look) ? "\n" + look.GetRawText() : "");
        }
        catch (TimeoutException) { return "FAILED: the open page did not answer. The classic page has no look tool; the current page is the one at / without ?ui=classic."; }
        finally { Waiting.TryRemove(id, out _); }
    }

    /// <summary>A page's answer; the first one counts. False when nobody waits for it.</summary>
    internal static bool Answer(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
        && Waiting.TryGetValue(id.GetString()!, out var waiter) && waiter.TrySetResult(body.Clone());
}
