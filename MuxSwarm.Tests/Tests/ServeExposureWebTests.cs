using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using MuxSwarm.Engine;

namespace MuxSwarm.Tests;

/// <summary>The web side of the exposure warning: the /api/health field and the page's permanent strip.</summary>
public sealed class ServeExposureWebTests
{
    [Fact]
    public async Task Health_reports_exposed_as_a_boolean()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        var handler = typeof(ServeMode).GetMethod("HandleHealth", BindingFlags.NonPublic | BindingFlags.Static)!;
        await (Task)handler.Invoke(null, [context])!;

        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.True(doc.RootElement.TryGetProperty("exposed", out var exposed));
        Assert.Contains(exposed.ValueKind, new[] { JsonValueKind.True, JsonValueKind.False });
    }

    [Fact]
    public void Page_shows_a_strip_that_cannot_be_dismissed()
    {
        var block = Block();
        Assert.Contains("fetch('/api/health?thread=')", block);   // the main server, not a thread child
        Assert.Contains("show(h.exposed === true)", block);
        Assert.Contains("anyone who can reach this page can run commands on this computer", block);
        Assert.Contains("turn on serve.auth or bind to 127.0.0.1", block);
        foreach (var forbidden in new[] { ".focus(", "Storage", "<button", "'click', function", "confirm(", "alert(" })
            Assert.DoesNotContain(forbidden, block);
    }

    [Fact]
    public void Page_moves_a_window_opened_without_a_click_below_the_strip()
    {
        var block = Block();
        Assert.Contains("new MutationObserver(clear)", block);
        Assert.Contains(".mux-preview-panel, .mng-panel, .mux-preview-fab, .mng-trigger", block);
        Assert.Contains("attributeFilter: ['class', 'style']", block);
    }

    private static string Block()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MuxSwarm.csproj"))) dir = dir.Parent;
        var html = File.ReadAllText(Path.Combine(dir!.FullName, "Runtime", "mux-web-app", "index.html")).Replace("\r\n", "\n");
        int start = html.IndexOf("<!-- ===== Exposure warning", StringComparison.Ordinal);
        Assert.True(start >= 0, "exposure warning block is missing");
        int end = html.IndexOf("</script>", start, StringComparison.Ordinal);
        return html[start..end];
    }
}
