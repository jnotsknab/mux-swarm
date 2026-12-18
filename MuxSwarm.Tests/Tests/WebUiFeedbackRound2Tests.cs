using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Web UI feedback round 2: warnings follow the debug-lines setting, the thinking indicator is the working ring,
/// working indicators keep moving under reduced motion, tool rows share one left edge, one centred reading column,
/// '@' attaches a sandbox file, the sessions rail slides and wears the theme, and the switch-session confirm and the
/// file breadcrumb use the theme's controls.
/// </summary>
public class WebUiFeedbackRound2Tests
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
    public void Warnings_AreHiddenByDefault_LikeDebugLines_ErrorsAlwaysShow()
    {
        var route = Fn("routePill");
        Assert.Contains("const _keep = _cmdReplyWindow || (node.classList && node.classList.contains('event-error'));", route);
        Assert.DoesNotContain("contains('event-error') || node.classList.contains('event-warning')", route);
        Assert.Contains("node.classList.contains('event-warning') ? 'mux-warn-keep'", route);
        Assert.Contains("else if (!document.body.classList.contains('show-debug-lines')) return;", route);
        Assert.Contains("body:not(.show-debug-lines) .event-warning:not(.mux-warn-keep) { display: none !important; }", Html);
        // A session start is not a reply to the command: its boot lines (the tool-count warning) stay quiet.
        Assert.Contains("case 'banner':\n        // A session just started: its boot lines (the /qc hint, tool-count warnings) are chatter, not a reply.\n        _cmdReplyWindow = false;", Html);
        // Direct answers to what the user just did keep their warning.
        Assert.Contains("appendText('Nothing to copy yet.', 'event-warning mux-warn-keep');", Html);
    }

    [Fact]
    public void Thinking_IsTheWorkingRing_TheGlyphIsGone()
    {
        Assert.DoesNotContain("MUX_GLYPH", Html);
        Assert.DoesNotContain("mux-glyph", Html);
        Assert.DoesNotContain("@keyframes muxGlyph", Html);
        Assert.Contains("const WORK_RING = '<span class=\"mux-think-ring\" aria-hidden=\"true\"></span>';", Html);
        Assert.Contains("bar.innerHTML = WORK_RING + `<span>${esc(agentName)}", Fn("appendThinkingBar"));
        Assert.Contains("bar.innerHTML = WORK_RING + `<span>${esc(agentName)}${status ? ' — ' + esc(status) : ''}</span>`;", Fn("updateThinkingBar"));
        Assert.Contains("border-top-color: var(--amber, #f59e0b); animation: muxThinkSpin 1s linear infinite; }", Html);
    }

    [Fact]
    public void WorkingIndicators_KeepMovingUnderReducedMotion_DecorationStillStops()
    {
        Assert.Contains("@media (prefers-reduced-motion: reduce) { .mux-think-ring::after { animation-duration: 2.4s; } }", Html);
        Assert.Contains("@media (prefers-reduced-motion: reduce) { .session-btn.is-live .session-btn-dot { animation-duration: 2.4s; } }", Html);
        Assert.Contains("@media (prefers-reduced-motion: reduce) { .wf-dot.run { animation-duration: 2.4s; } }", Html);
        Assert.Contains(".mng-wfg-node.is-running .wf-dot.run { animation-duration: 2.4s; }", Html);
        Assert.Contains(".mux-compacting-status.is-active .mux-compact-spinner svg { animation-duration: 2.4s; }", Html);
        Assert.DoesNotContain(".session-btn.is-live .session-btn-dot { animation: none; }", Html);
        Assert.DoesNotContain(".wf-dot.run { animation: none; }", Html);
        // Decorative motion keeps honouring the setting.
        Assert.Contains("@media (prefers-reduced-motion: no-preference) { .mux-scrim { animation: muxScrimIn 0.18s ease-out; } }", Html);
        Assert.Contains("@media (prefers-reduced-motion: reduce) { .mux-rail, body.mux-rail-open .mux-rail, .app, .mux-thr-frame { transition: none; } }", Html);
    }

    [Fact]
    public void ToolRows_ShareOneLeftEdge()
    {
        // A row without a detail gets the chevron's slot, so its verb lines up with expandable rows.
        Assert.Contains(".tool-call:not(.expandable)::before { content: ''; flex: 0 0 10px; }", Html);
        Assert.Contains(".tool-call .tc-chev { flex: 0 0 10px; justify-content: center; }", Html);
    }

    [Fact]
    public void ReadingColumn_IsCentred_AndStableBetweenStartAndResume()
    {
        Assert.Contains("html[data-mux-style=\"gazette\"] #output > :not(.mux-splash) { width: auto; max-width: min(calc(var(--mux-measure) + 4px), 100%); margin-inline: auto; }", Html);
        Assert.Contains("html[data-mux-style=\"gazette\"] #output { scrollbar-gutter: stable both-edges; }", Html);
        Assert.Contains("html[data-mux-style=\"gazette\"] #output > :is(.event-success, .event-warning, .event-error, .event-info, .event-debug) { display: block; width: auto; }", Html);
    }

    [Fact]
    public void AtFiles_ListSandboxFiles_AndAttachTheChoice()
    {
        Assert.Contains("placeholder=\"Message, / for commands, @ for files\"", Html);
        Assert.Contains("if (query[0] !== '/') return buildFilePalette(atQuery() || '');", Fn("buildPalette"));
        Assert.Contains("return v.length > 0 && ((v[0] === '/' && !v.includes('\\n')) || atQuery() !== null);", Fn("shouldShowPalette"));
        Assert.Contains("if (item.file) { closePalette(); attachSandboxFile(item.file); input.focus(); return; }", Fn("applyPaletteSelection"));
        var attach = Fn("attachSandboxFile");
        Assert.Contains("fetch('/api/file/meta?path=' + encodeURIComponent(e.path))", attach);
        Assert.Contains("addPendingFile(abs, e.name, e.size || 0, null);", attach);   // sent as a [file: <path>] ref
    }

    [Fact]
    public void AtFiles_EnterStillSends_UnlessTheUserPickedARow()
    {
        // "cc @alice" or "npm i @types/node" must send as typed: a file row is a suggestion, picked by Tab, a click,
        // or Enter after moving through the list with the arrow keys.
        Assert.Contains("} else if (e.key === 'Enter' && input.value[0] !== '/' && !(paletteNav && paletteItems.length)) {", Html);
        Assert.Contains("paletteNav = false;\n    paletteOpen = true;", Fn("openPalette"));
        Assert.Contains("paletteNav = true;\n      paletteActive = (paletteActive + 1)", Html);
        Assert.Contains("paletteNav = true;\n      paletteActive = (paletteActive - 1", Html);
    }

    [Fact]
    public void SessionsRail_Slides_AndWearsTheTheme()
    {
        Assert.Contains(".mux-rail { display: flex; transform: translateX(-100%); visibility: hidden; box-shadow: none;", Html);
        Assert.Contains("body.mux-rail-open .mux-rail { transform: none; visibility: visible; transition: transform 0.3s cubic-bezier(0.16, 1, 0.3, 1), visibility 0s; }", Html);
        Assert.Contains("html[data-mux-style=\"gazette\"] .mux-rail { background: var(--bg); color: var(--text); font-family: var(--mux-font-ui); }", Html);
        Assert.Contains("html[data-mux-style=\"gazette\"] :is(.mux-rail-btn, .mux-rail-btn.primary, .mux-thr-new) { background: transparent; color: var(--text);", Html);
        Assert.Contains("html[data-mux-style=\"gazette\"] .mux-settings details { border-radius: 0; border-width: 1px 0 0; background: transparent; margin-top: 0; }", Html);
    }

    [Fact]
    public void SwitchSessionConfirm_AndBreadcrumb_UseTheThemeControls()
    {
        Assert.Contains(".mux-confirm-btn.primary { background: var(--accent); border-color: var(--accent); color: var(--mux-on-accent, var(--accent-fg, #fff)); font-weight: 600; }", Html);
        Assert.Contains(".mux-confirm-dontask input[type=\"checkbox\"] { appearance: none;", Html);
        Assert.Contains(".mux-confirm-card { background: var(--mux-surface, var(--bg-card)); border: 1px solid var(--border); border-radius: var(--radius);", Html);
        Assert.Contains("class=\"back-btn\" data-path=\"${esc(parent)}\" title=\"Up one folder\" aria-label=\"Up one folder\"><svg viewBox=\"0 0 24 24\"", Html);
        Assert.DoesNotContain("aria-label=\"Up one folder\">\\u2190</button>", Html);
        Assert.Contains(".file-path .back-btn { display: inline-flex; align-items: center; justify-content: center; width: 28px; height: 28px; padding: 0;", Html);
    }
}
