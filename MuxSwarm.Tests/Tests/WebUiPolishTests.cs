using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Web UI polish: sidebar list rows share one rhythm, small marks are optically centered beside their text,
/// the masthead status sizes to its word, a fresh profile opens the sessions rail and offers a New session action,
/// and replies to a /command always show even with "Hide status updates" on.
/// </summary>
public class WebUiPolishTests
{
    private static readonly string Html = File.ReadAllText(Path.Combine(RepoRoot(), "Runtime", "mux-web-app", "index.html"));

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    private static string Rule(string selector)
    {
        int i = Html.IndexOf(selector + " {", StringComparison.Ordinal);
        Assert.True(i >= 0, selector);
        return Html[i..Html.IndexOf('}', i)];
    }

    [Fact]
    public void FileRows_AndSessionRows_ShareTheSidebarRowTokens()
    {
        Assert.Contains("--mux-row-min-h: 40px;", Html);
        var file = Rule(".file-item");
        Assert.Contains("min-height: var(--mux-row-min-h);", file);
        Assert.Contains("padding: var(--mux-row-py) var(--mux-row-px);", file);
        Assert.Contains("padding: var(--mux-row-py) var(--mux-row-px);", Rule(".file-path"));
        Assert.Contains(".file-list { font-size: var(--mux-row-text); }", Html);
        Assert.Contains("padding: var(--mux-row-py) var(--mux-row-px); border-radius: inherit; }", Html); // .mux-rail-item
    }

    [Fact]
    public void SmallMarks_ShareOneOpticalCenteringRule()
    {
        Assert.Contains(":is(.session-btn-dot, .session-btn > svg, .model-btn > svg, .header-status .status-dot, .mux-cchip > svg, .mux-gauge-ring) {", Html);
        Assert.Contains("transform: translateY(var(--mux-mark-dy));", Html);
        Assert.Contains("--mux-mark-dy: -0.5px;", Html);                       // measured, Classic layout
        Assert.Contains("--mux-cmd-radius: 4px; --mux-mark-dy: -1px; }", Html); // measured, Gazette serif
    }

    [Fact]
    public void MastheadStatus_SizesToItsWord_AndActionsTakeTheSpareRoom()
    {
        Assert.Contains("flex: 0 1 auto; margin-left: 2px; padding: 2px 16px; border-left: 1px solid var(--border);", Html);
        Assert.Contains("html[data-mux-style=\"gazette\"] .header-actions { margin-left: auto;", Html);
    }

    [Fact]
    public void SessionsRail_OpensByDefaultAboveThePhoneBreakpoint_SavedChoiceWins()
    {
        Assert.Contains("if (!st) st = { open: !window.matchMedia('(max-width: 640px)').matches };", Html);
        Assert.DoesNotContain("window.innerWidth >= 1200", Html);
        Assert.Contains("<button class=\"mux-rail-btn primary\" id=\"muxRailNew\"", Html);
        Assert.Contains(".mux-rail-btn.primary { background: var(--accent);", Html);
    }

    [Fact]
    public void Splash_OffersANewSessionAction()
    {
        Assert.Contains("id=\"muxSplashNew\"", Html);
        Assert.Contains("el.querySelector('#muxSplashNew').addEventListener('click', () => send('/agent'));", Html);
        Assert.Contains("data-mux=\"splash-cta\"", Html);
        Assert.Contains(".mux-splash-new {", Html);
    }

    [Fact]
    public void HideStatusUpdates_NeverDropsErrorsOrCommandReplies()
    {
        var route = Html[Html.IndexOf("function routePill(node) {", StringComparison.Ordinal)..][..1100];
        Assert.Contains("_cmdReplyWindow ||", route);
        Assert.Contains("contains('event-error')", route);
        Assert.Contains("contains('event-warning') ? 'mux-warn-keep'", route);   // a command's own warning stays
        Assert.Contains("_cmdReplyWindow = text.trim().startsWith('/');", Html);   // opened by the composer send
        Assert.Contains("case 'prompt':\n        _cmdReplyWindow = false;", Html.Replace("\r\n", "\n")); // closed at the next prompt
        Assert.Contains("Errors always show", Html);
    }
}
