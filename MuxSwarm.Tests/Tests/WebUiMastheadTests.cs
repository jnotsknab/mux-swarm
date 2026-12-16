using System.Text.RegularExpressions;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Web UI line icons and the Broadsheet masthead: one hairline icon set that keeps every data-icon name,
/// a masthead scoped to the Broadsheet layout, and the preview button kept clear of the open file sidebar.
/// </summary>
public class WebUiMastheadTests
{
    private static readonly string Html = File.ReadAllText(Path.Combine(RepoRoot(), "Runtime", "mux-web-app", "index.html"));

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    private static string IconMap()
    {
        int s = Html.IndexOf("const icons = {", StringComparison.Ordinal);
        return Html[s..Html.IndexOf("};", s, StringComparison.Ordinal)];
    }

    [Fact]
    public void IconMap_IsOneHairlineSet_AndKeepsEveryName()
    {
        var map = IconMap();
        foreach (var name in new[] { "refresh", "palette", "folder", "file", "download", "paperclip", "pin", "zap", "arrow-up-right",
                                     "check", "x", "alert", "circle", "settings", "hourglass", "square", "copy", "chevron-down", "chevron-right" })
            Assert.Contains($"data-icon=\"{name}\"", map);
        Assert.DoesNotContain("rx=\"2\"", map);                  // square-cornered, not rounded SaaS boxes
        Assert.DoesNotContain("a2 2 0 0", map);                   // no rounded-corner arcs from the old set
        Assert.Contains(":root { --icon-stroke: 1.5;", Html);
        Assert.Matches(new Regex(@"\.icon-btn > svg,\s*#muxSettingsBtn > svg \{[^}]*stroke-width: 1\.5 !important;"), Html);
    }

    [Fact]
    public void Masthead_IsScopedToTheBroadsheetLayout()
    {
        Assert.Contains("html[data-mux-style=\"broadsheet\"] [data-mux=\"header\"] { border-bottom: 3px double", Html);
        Assert.Contains("font-variant-caps: all-small-caps;", Html);
        Assert.DoesNotContain("html[data-mux-style=\"classic\"] [data-mux=\"header\"]", Html);   // Classic keeps its bar
    }

    [Fact]
    public void PreviewButton_StepsAsideWhenTheFileSidebarIsOpen()
    {
        Assert.Contains("body:has(.sidebar.open) .mux-preview-fab:not(.placed) { right: calc(var(--sidebar-width) + 10px); }", Html);
        Assert.Contains("body:has(.sidebar.open) .mux-preview-fab { opacity: 0; pointer-events: none; }", Html);   // phones: full-width sidebar
    }
}
