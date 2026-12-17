using System.Text.RegularExpressions;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Web UI line icons and the Gazette masthead: one hairline icon set that keeps every data-icon name,
/// a masthead scoped to the Gazette layout, and the preview button kept clear of the open file sidebar.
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
    public void Masthead_IsScopedToTheGazetteLayout()
    {
        Assert.Contains("html[data-mux-style=\"gazette\"] [data-mux=\"header\"] { border-bottom: 3px double", Html);
        Assert.Contains("font-variant-caps: all-small-caps;", Html);
        Assert.DoesNotContain("html[data-mux-style=\"classic\"] [data-mux=\"header\"]", Html);   // Classic keeps its bar
    }

    [Fact]
    public void PreviewButton_StepsAsideWhenTheFileSidebarIsOpen()
    {
        Assert.Contains("body:has(.sidebar.open) .mux-preview-fab:not(.placed) { right: calc(var(--sidebar-width) + 10px); }", Html);
        Assert.Contains("body:has(.sidebar.open) .mux-preview-fab { opacity: 0; pointer-events: none; }", Html);   // phones: full-width sidebar
    }

    [Fact]
    public void SidebarLists_ShareOneInk_AndOneRhythm()
    {
        Assert.Contains("display: flex; align-items: center; gap: var(--mux-row-gap); min-height: var(--mux-row-min-h);", Html); // file rows (shared row tokens)
        Assert.Contains(".file-item:hover .icon { color: var(--accent); }", Html);                                  // accent on hover only
        Assert.DoesNotContain(".tag-json  {", Html);                                                                // no tinted kind pills
        Assert.Contains("min-height: 32px;\n  box-sizing: border-box;\n  padding: 0 12px;", Html.Replace("\r\n", "\n")); // Tool Output rows
        Assert.Contains(".mux-rail-row.current { background: rgba(var(--accent-rgb), .07); box-shadow: inset 2px 0 0 var(--accent); }", Html);
        Assert.Contains("'<span class=\"diff-chevron\" aria-hidden=\"true\">' + icons.chevronRight + '</span>'", Html);  // hairline glyph, not a text caret
    }

    [Fact]
    public void FileNames_TruncateInTheMiddle_SizesAndCountsAreTabular()
    {
        Assert.Contains("<span class=\"name\">${midName(item.name)}</span>", Html);
        Assert.Contains("<span class=\"name\">${midName(e.name)}", Html);
        Assert.Contains(".file-item .nm-b { flex: 0 0 auto; white-space: nowrap; }", Html);
        Assert.Contains("min-width: 8ch; text-align: right; font-variant-numeric: tabular-nums;", Html);
        Assert.Contains("flex: 0 0 auto; min-width: 4ch; text-align: right; white-space: nowrap;", Html);              // count never clips
        Assert.Contains("border: 0; border-bottom: 1px solid var(--border); border-radius: 0; background: transparent;", Html); // rail search: underline only
    }

    [Fact]
    public void FileTip_IsThemed_AndSitsBesideTheList()
    {
        Assert.Contains("pill.style.left = Math.max(6, list.left - 8 - w) + 'px';", Html);              // beside the list: covers no row
        Assert.Contains("pill.style.top  = Math.max(6, Math.min(r.top, window.innerHeight - h - 6)) + 'px';", Html);
        Assert.Contains("${item.isDir ? 'title' : 'data-full'}=\"${esc(item.name)}\"", Html);   // no native tooltip on file rows
        Assert.Contains("background: var(--mux-surface-solid, var(--bg-card, #1a1a1f));", Html);
    }
}
