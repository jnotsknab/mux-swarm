using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Default web theme (Gazette) and its bundled reading font. Saved themes must keep winning; the font
/// must ship offline with its license.
/// </summary>
public class WebUiGazetteTests
{
    private static readonly string Root = RepoRoot();
    private static readonly string Html = File.ReadAllText(Path.Combine(Root, "Runtime", "mux-web-app", "index.html"));

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    [Fact]
    public void Gazette_IsTheDefault_AndClassicStaysAvailable()
    {
        Assert.Contains("let currentThemeId = 'gazette';", Html);
        Assert.Contains("{ id: 'gazette', name: 'Gazette'", Html);
        Assert.Contains("{ id: 'zinc', name: 'Classic'", Html); // id unchanged: saved 'zinc' prefs still resolve
        Assert.Contains("const saved = JSON.parse(localStorage.getItem('mux-theme-state'));", Html);
    }

    [Fact]
    public void BuiltIns_ShareTheGazetteLayout_ExceptClassicAndExtensions()
    {
        Assert.Contains("_root.dataset.muxStyle = (baseTheme.ext || baseTheme.id === 'zinc') ? 'classic' : 'gazette';", Html);
        Assert.DoesNotContain("html[data-mux-theme=\"gazette\"]", Html); // layout keys on the style, not one theme id
        var block = Html[Html.IndexOf("html[data-mux-style=\"gazette\"] {", StringComparison.Ordinal)..][..200];
        Assert.Contains("--font-sans: var(--font-serif);", block);                  // whole UI in the reading serif
    }

    [Fact]
    public void OldBroadsheetThemeId_LoadsAsGazette()
    {
        Assert.Contains("currentThemeId = saved.id === 'broadsheet' ? 'gazette' : saved.id;", Html);   // saved localStorage choice
        Assert.Contains("if (currentThemeId === 'broadsheet') currentThemeId = 'gazette';", Html);     // any other caller of the old id
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(Html, "broadsheet", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count);
    }

    [Fact]
    public void MonospacePick_OnlySetsProseInTheClassicLayout() =>
        Assert.Contains(":root[data-mux-style=\"classic\"] { ' + _d(classicOnly)", Html); // Gazette prose stays the reading font

    [Fact]
    public void GazetteComposer_StacksTheTextareaAboveTheControls() =>
        Assert.Contains("flex-direction: column; align-items: stretch; gap: 6px;", Html);

    [Fact]
    public void ComposerFocus_IsAnOutlineOnly() =>
        Assert.Contains(".input-area:focus-within { border-color: color-mix(in srgb, var(--accent) 70%, var(--border)); }", Html);

    [Fact]
    public void RenderedCode_HasFixedLeading_AndThemedScrollbars()
    {
        Assert.Contains(".mux-md-view pre, .mux-md-view pre code { line-height: 1.55; }", Html);      // preview panel, not double spaced
        Assert.Contains(":is(.stream-block, .bubble, .code-block, .mux-md-view) pre { scrollbar-width: thin;", Html);
    }

    [Fact]
    public void CommandPaletteHeader_FollowsThePaletteCorner() =>
        Assert.Contains("border-radius: inherit; border-bottom-left-radius: 0; border-bottom-right-radius: 0;", Html);

    [Fact]
    public void Newsreader_IsBundled_WithItsLicense()
    {
        var fonts = Path.Combine(Root, "Runtime", "mux-web-app", "fonts");
        foreach (var f in new[] { "newsreader-latin.woff2", "newsreader-latin-ext.woff2", "newsreader-italic-latin.woff2", "newsreader-italic-latin-ext.woff2" })
            Assert.True(new FileInfo(Path.Combine(fonts, f)).Length > 10_000, f);
        Assert.Contains("SIL Open Font License", File.ReadAllText(Path.Combine(fonts, "Newsreader-OFL.md")));
        Assert.Contains("font-family: 'Newsreader'", File.ReadAllText(Path.Combine(fonts, "fonts.css")));
        Assert.Contains("'Newsreader'", Html[Html.IndexOf("BUNDLED_FONTS", StringComparison.Ordinal)..][..120]);
    }
}
