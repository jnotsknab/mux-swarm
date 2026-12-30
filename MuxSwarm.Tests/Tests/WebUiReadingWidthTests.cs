using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Reading width setting: the Gazette reading column follows a Narrow / Comfortable / Wide choice instead of a fixed
/// ~514 px measure, so the transcript no longer looks like the phone layout on large screens.
/// </summary>
public class WebUiReadingWidthTests
{
    private static readonly string Html = File.ReadAllText(Path.Combine(RepoRoot(), "Runtime", "mux-web-app", "index.html")).Replace("\r\n", "\n");

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    [Fact]
    public void Setting_DefaultsToComfortable_AndIsOfferedInAppearance()
    {
        Assert.Contains("    readingWidth: 'comfortable',\n", Html);
        Assert.Contains("segRow('readingWidth', 'Reading width',\n        [{label:'Narrow', value:'narrow'}, {label:'Comfortable', value:'comfortable'}, {label:'Wide', value:'wide'}],", Html);
    }

    [Fact]
    public void Apply_SetsTheReadingWidthAttribute_WithAComfortableFallback()
    {
        Assert.Contains("document.documentElement.dataset.muxReadingWidth = ['narrow', 'comfortable', 'wide'].includes(state.readingWidth) ? state.readingWidth : 'comfortable';", Html);
    }

    [Fact]
    public void Modes_MapToTheMeasure_InTheThemeLayer()
    {
        const string comfortable = "html[data-mux-style=\"gazette\"][data-mux-reading-width=\"comfortable\"] { --mux-measure: clamp(calc(30 * var(--mux-prose-size)), 45vw, calc(900px * var(--ui-font-scale, 1))); }";
        const string wide = "html[data-mux-style=\"gazette\"][data-mux-reading-width=\"wide\"] { --mux-measure: var(--mux-content-max); }";
        Assert.Contains(comfortable, Html);
        Assert.Contains(wide, Html);

        // The overrides must sit in the same cascade layer as the base Gazette measure (mux.theme), after it.
        // In an earlier layer (e.g. mux.strong) they would lose to the theme's own --mux-measure and do nothing.
        int baseDef = Html.IndexOf("--mux-measure: calc(30 * var(--mux-prose-size));", StringComparison.Ordinal);
        int over = Html.IndexOf(comfortable, StringComparison.Ordinal);
        Assert.True(baseDef >= 0 && over > baseDef, "overrides follow the base measure");
        int layer = Html.LastIndexOf("@layer ", baseDef, StringComparison.Ordinal);
        Assert.StartsWith("@layer mux.theme {", Html[layer..]);
        Assert.Equal(layer, Html.LastIndexOf("@layer ", over, StringComparison.Ordinal));

        // Narrow keeps the original measure: no override for it.
        Assert.DoesNotContain("data-mux-reading-width=\"narrow\"]", Html);
    }
}
