using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Web UI reading polish: a prose measure, one row grammar for tool calls (verb, target, result stat, duration),
/// a turn summary line instead of token tags, the transcript rhythm tokens, a tap-to-close scrim under the
/// phone overlays, and an AA-contrast amber for the light Gazette scheme.
/// </summary>
public class WebUiReadingPolishTests
{
    private static readonly string Html = File.ReadAllText(Path.Combine(RepoRoot(), "Runtime", "mux-web-app", "index.html")).Replace("\r\n", "\n");

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    private static string Fn(string name)
    {
        int i = Html.IndexOf("function " + name + "(", StringComparison.Ordinal);
        Assert.True(i >= 0, name);
        int j = Html.IndexOf("\n  }\n", i, StringComparison.Ordinal);
        return Html[i..j];
    }

    [Fact]
    public void Prose_StopsAtTheMeasure_CodeAndTablesKeepTheColumn()
    {
        Assert.Contains("--mux-measure: none;", Html);                     // Classic: unchanged
        Assert.Contains("--mux-measure: calc(30 * var(--mux-prose-size));", Html);   // Gazette (~65-70 characters)
        Assert.Contains("--mux-prose-size: calc(17px * var(--ui-font-scale, 1));\n    --mux-prose-leading: 1.6;", Html);
        Assert.Contains(".stream-block > :not(.stream-body, .code-block, .md-table, .msg-copy-btn, .thinking-bar, pre, table),", Html);
        Assert.Contains(".stream-block > .stream-body > :not(.code-block, .md-table, pre, table) { max-width: var(--mux-measure, none); }", Html);
        Assert.Contains("'<div class=\"md-table\" style=\"overflow-x:auto;", Html);
    }

    [Fact]
    public void ToolRows_ShowVerbAndTarget_NeverARawToolId()
    {
        var f = Fn("friendlyToolName");
        Assert.Contains("'<span class=\"tr-verb\">'", f);
        Assert.Contains("' <span class=\"tr-target\" title=\"' + escAttr(target)", f);
        Assert.DoesNotContain("File System:", Html);
        Assert.DoesNotContain("Shell:</span>", Html);
        Assert.DoesNotContain("color:var(--blue)\">Reading", Html);
        // Server prefixes (Filesystem_, mcp__srv__) are split off; the engine sends call arguments as "args".
        Assert.Contains("const dbl = n.lastIndexOf('__');", Fn("splitToolName"));
        Assert.Contains("ev.arguments || ev.input || ev.args)}</span>`);", Html);
        Assert.Contains("[/^edit_file$/, 'edit', ['path']],", Html);
        Assert.Contains("[/^(execute_command_async|execute_command|run_command|run_shell|shell|bash)$/, 'ran', ['command', 'cmd']],", Html);
    }

    [Fact]
    public void ToolRows_GetAResultStatAndDuration_GroupHeaderCountsStepsWithoutAnIcon()
    {
        var stat = Fn("toolResultStat");
        Assert.Contains("'<span class=\"add\">+' + a + '</span>'", stat);
        Assert.Contains("'<span class=\"del\">\\u2212' + d + '</span>'", stat);
        Assert.Contains("/Failed:\\s*(\\d+),\\s*Passed:\\s*(\\d+)/i", stat);
        Assert.Contains("row.innerHTML = html + '<span class=\"tr-stat\"></span><span class=\"tr-dur\"></span>';", Html);
        Assert.Contains("g.label.textContent = g.count + (g.count === 1 ? ' step' : ' steps') + (dur ? ' \\u00b7 ' + dur : '');", Fn("labelToolGroup"));
        Assert.DoesNotContain("'<span class=\"tg-zap\">' + icons.zap", Html);
        Assert.DoesNotContain("g.label.textContent = g.count === 1 ? '1 tool call' : (g.count + ' tool calls');\n    g.latest", Html);
        Assert.Contains("font-variant-numeric: tabular-nums; color: var(--muted); white-space: nowrap; }", Html);
        Assert.Contains(".tr-stat .add { color: var(--green); }", Html);
        Assert.Contains(":is(.tool-group, #output > .tool-call) { max-width: calc(var(--mux-measure) + 4px); }", Html);
    }

    [Fact]
    public void ToolTarget_InTheTitleAttribute_EscapesQuotes()
    {
        // A command line with a quote must not break out of title="..." (esc() leaves quotes unescaped).
        Assert.Contains("' <span class=\"tr-target\" title=\"' + escAttr(target) + '\">' + esc(target) + '</span>'", Fn("friendlyToolName"));
        Assert.Contains("const escAttr = esc;", Html);
        Assert.Contains(".replace(/\"/g, '&quot;').replace(/'/g, '&#39;'); }", Fn("esc"));
    }

    [Fact]
    public void FmtDur_AndResultStat_Behave()
    {
        var dur = Fn("fmtDur");
        Assert.Contains("if (!(ms >= 100)) return '';", dur);
        Assert.Contains("(ms / 1000).toFixed(1) + 's'", dur);
        Assert.Contains("if (isError) return '<span class=\"bad\">error</span>';", Fn("toolResultStat"));
    }

    [Fact]
    public void TurnSummary_ReplacesTheTokenTags_ZeroFieldsOmitted()
    {
        var badge = Fn("decorateTokenBadge");
        Assert.DoesNotContain("<span class=\"pill-tag\">Tokens</span>", Html);
        Assert.Contains("el.classList.add('mux-turn-sum');", badge);
        Assert.Contains("'<span class=\"ts-rule\"></span><span class=\"ts-cap\">'", badge);
        var sum = Fn("turnSummaryText");
        Assert.Contains("bits.push('worked ' +", sum);
        Assert.Contains("if (total > 0) bits.push(compactNum(total) + ' tokens');", sum);
        Assert.Contains("if (cached > 0) bits.push(compactNum(cached) + ' cached');", sum);
        Assert.Contains("_turnT0 = performance.now();", Html);
        Assert.Contains("document.body.dataset.muxTurnMs = String(Math.round(performance.now() - _turnT0));", Html);
        Assert.Contains(".mux-turn-sum .ts-rule { flex: 1 1 0; min-width: 16px; border-top: 1px solid var(--border); }", Html);
    }

    [Fact]
    public void Rhythm_UsesTurnAndBlockGapTokens_UserTimeMovesToTheHoverRow()
    {
        Assert.Contains("--turn-gap: 24px;", Html);
        Assert.Contains("--block-gap: 8px;", Html);
        Assert.Contains("html[data-mux-style=\"gazette\"] .user-msg { padding: 0; margin: var(--turn-gap) 0 var(--block-gap); }", Html);
        Assert.Contains("html[data-mux-style=\"gazette\"] .agent-turn { margin: var(--turn-gap) 0 var(--block-gap); }", Html);
        Assert.Contains("el.insertAdjacentHTML('afterbegin', `<span class=\"msg-time\">${time}</span>`);", Html);
        Assert.DoesNotContain("el.innerHTML += `<span class=\"msg-time\">${time}</span>`;", Html);
        Assert.Contains(".user-msg > .msg-time { position: absolute;", Html);
    }

    [Fact]
    public void PhoneOverlays_HaveATapToCloseScrim_And44pxClosers()
    {
        Assert.Contains(".mux-scrim { display: none; position: fixed; inset: 0; z-index: 69;", Html);
        Assert.Contains("body.mux-rail-open .mux-scrim { display: block; }", Html);
        Assert.Contains("body:has(.sidebar.open) .mux-scrim { display: block; }", Html);
        Assert.Contains("#muxRailHide, .sidebar-close { min-width: 44px; min-height: 44px;", Html);
        Assert.Contains(":root { --sidebar-width: calc(100vw - 44px); }", Html);
        Assert.Contains("if (document.body.classList.contains('mux-rail-open') && window.MuxRail) window.MuxRail.close();", Html);
    }

    [Fact]
    public void QuietTranscriptText_IsNotFadedWithOpacity()
    {
        // .event (status lines, turn summary) inherited opacity .65 from a legacy rule: WARN measured 2.8:1.
        Assert.Contains("#output :is(.event, .tg-latest), .mux-splash-tip .lbl { opacity: 1; }", Html);
        Assert.Contains("html[data-mux-style=\"gazette\"] .agent-turn .msg-time { opacity: 1; }", Html);
    }

    [Fact]
    public void GazetteLightAmber_MeetsAA()
    {
        Assert.Contains("'--amber': '#86570d'", Html);
        Assert.Contains("'--amber-rgb': '134, 87, 13'", Html);
        Assert.DoesNotContain("'--amber': '#9a6510'", Html);
    }
}
