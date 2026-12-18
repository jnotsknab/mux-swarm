using System.Text.RegularExpressions;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Gazette shapes: status rows are hairline-ruled lines (not filled capsules), chips and labels are squared,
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

    [Fact]
    public void StatusRows_AreHairlineLines_NotCapsules()
    {
        Assert.DoesNotContain(".event-debug { border-radius: 999px;", Html);
        Assert.Contains("border-left: 1px solid var(--mux-status-ink, var(--border)); border-radius: 0;", Html);
        Assert.Contains(".event-error   { --mux-status-ink: var(--red); }", Html);
        Assert.Contains("else if (el.classList.contains('event-error'))   tagLabel = 'ERROR';", Html); // the word stays (not color alone)
    }

    [Fact]
    public void StatusStyleSetting_NoLongerSaysPill_AndAnOldPillValueStillLoads()
    {
        Assert.Contains("statusStyle: 'line',", Html);
        Assert.Contains("segRow('statusStyle', 'Status line style',", Html);
        Assert.Contains("[{label:'Line', value:'line'}, {label:'Compact', value:'compact'}]", Html);
        Assert.Contains("if (s.statusStyle === 'pill' || !['line', 'compact'].includes(s.statusStyle)) s.statusStyle = 'line';", Html);
        Assert.Contains("section('Status lines & Cards', [", Html);
        Assert.DoesNotContain("section('Pills & Cards'", Html);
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
