using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Source guard for transcript cost: an added node must only repaint the icons it brought, never
/// every icon on the page. It reads the page text; it does not run the script.
/// </summary>
public class WebUiIconRepaintTests
{
    private static readonly string Html = File.ReadAllText(Path.Combine(RepoRoot(), "Runtime", "mux-web-app", "index.html")).Replace("\r\n", "\n");

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    [Fact]
    public void AddedNodes_RepaintOnlyTheirOwnIcons()
    {
        var start = Html.IndexOf("const dom = new MutationObserver", StringComparison.Ordinal);
        var end = Html.IndexOf("dom.observe(document.body", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "icon observer not found");
        var observer = Html[start..end];

        Assert.Contains("syncToTheme(added)", observer);
        Assert.DoesNotContain("syncToTheme()", observer);
        Assert.Contains("(icons || document.querySelectorAll('svg[data-icon]')).forEach", Html);
    }
}
