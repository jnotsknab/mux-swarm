using System.Text.RegularExpressions;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Gazette shapes: status rows are centred lines (no capsule, no side rule; DEBUG hidden by default), chips and labels are squared,
/// and the only fully rounded shapes left are intentional ones (switch and slider tracks, circles).
/// </summary>
public class WebUiShapeTests
{
    private static readonly string Html = File.ReadAllText(Path.Combine(RepoRoot(), "Runtime", "mux-web-app", "index.html"));

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    /// <summary>The status line rule block (layer mux.strong): the centred, rule-less look every level shares.</summary>
    private static string StatusLineRule()
    {
        const string sel = ":is(.event-success, .event-warning, .event-error, .event-info, .event-debug) {";
        var i = Html.IndexOf("\n" + sel, StringComparison.Ordinal);
        Assert.True(i >= 0, "status line rule not found");
        return Html[i..Html.IndexOf('}', i)];
    }

    [Fact]
    public void StatusLines_AreCentred_WithoutACapsuleOrSideRule()
    {
        var rule = StatusLineRule();
        Assert.Contains("margin-inline: auto;", rule);
        Assert.Contains("text-align: center;", rule);
        Assert.Contains("max-width: min(72ch, 100%);", rule);
        Assert.Contains("border: 0;", rule);
        Assert.Contains("border-radius: 0;", rule);
        Assert.Contains("background: transparent;", rule);
        Assert.Contains(".event-error   { --mux-status-ink: var(--red); }", Html);
        Assert.Contains("else if (el.classList.contains('event-error'))   tagLabel = 'ERROR';", Html); // the word stays (not color alone)
    }

    [Fact]
    public void StatusLines_HaveNoLeftRule_AndNoStyleVariant()
    {
        Assert.DoesNotContain("border-left: 1px solid var(--mux-status-ink", Html);
        Assert.DoesNotContain("status-style-compact", Html);
        Assert.DoesNotContain("segRow('statusStyle'", Html);
        // DONE rows are no longer forced into a left-aligned flex row.
        Assert.DoesNotContain(".event-success:has(> .pill-tag) {", Html);
        // An older saved style value is dropped on load and on settings import.
        Assert.Contains("delete s.statusStyle;", Html);
        Assert.Contains("section('Status lines & Cards', [", Html);
        Assert.DoesNotContain("section('Pills & Cards'", Html);
    }

    [Fact]
    public void DebugLines_AreHiddenByDefault_UntilTheSettingIsOn()
    {
        Assert.Contains("showDebugLines: false,", Html);
        Assert.Contains("toggleRow('showDebugLines', 'Show debug and warning lines',", Html);
        Assert.Contains("b.classList.toggle('show-debug-lines',       !!state.showDebugLines);", Html);
        // Dropped at the source when off, and hidden by CSS for rows already rendered.
        Assert.Contains("else if (!document.body.classList.contains('show-debug-lines')) return;", Html);
        Assert.Contains("body:not(.show-debug-lines) .event-debug:not(.mux-debug-keep) { display: none !important; }", Html);
    }

    [Fact]
    public void WarningsAndErrors_SurviveEveryHideSetting()
    {
        // (Warnings are hidden by default since feedback round 2; once 'Show debug and warning lines' is on, no other
        // hide setting drops them.)
        Assert.Contains("body.hide-all-pills .event.no-default-icon:not(.event-warning):not(.event-error),", Html);
        Assert.Contains("body.hide-task-status-pills .event.no-default-icon:not(.event-warning):not(.event-error) { display: none !important; }", Html);
        Assert.DoesNotContain("body.hide-all-pills .event.no-default-icon,", Html);
    }

    [Fact]
    public void Landing_HasTheNewSessionButton_WithoutTheHintLine()
    {
        Assert.Contains("id=\"muxSplashNew\"", Html);
        Assert.DoesNotContain("mux-splash-hint", Html);
        Assert.DoesNotContain("or just type", Html);
    }

    [Fact]
    public void NodeGraphRuntimeChip_IsASquaredHairlineLabel()
    {
        var i = Html.IndexOf(".mng-header .mng-active-pill {", StringComparison.Ordinal);
        var rule = Html[i..Html.IndexOf('}', i)];
        Assert.Contains("border: 1px solid var(--border);", rule);
        Assert.Contains("border-radius: 2px;", rule);
        Assert.DoesNotContain("border-radius: 10px", rule);
    }

    [Fact]
    public void NoCapsuleRadiiLeft_OutsideIntentionalTracks()
    {
        // Fully rounded ends are kept only for the toggle switch track and the range slider tracks;
        // circles use 50%.
        var allowed = new[] { ".session-mod .sm-sw {", "::-webkit-slider-runnable-track {", "::-moz-range-track {", "::-moz-range-progress {" };
        foreach (Match m in Regex.Matches(Html, @"border-radius:\s*(999|9999)px|border-radius:\s*50vh"))
        {
            int open = Html.LastIndexOf('{', m.Index);
            int lineStart = Html.LastIndexOf('\n', open) + 1;
            string selector = Html[lineStart..(open + 1)].Trim();
            Assert.True(allowed.Any(a => selector.EndsWith(a, StringComparison.Ordinal)), $"capsule radius on '{selector}'");
        }
    }
}
