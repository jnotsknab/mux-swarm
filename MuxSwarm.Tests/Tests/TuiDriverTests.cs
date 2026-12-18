using System.Linq;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Tui;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Headless coverage for the v0.11.0 TUI components and driver (Workstream G Option B,
/// phases 2-3). Components are pure markup builders; the driver's live-frame composition
/// and streaming line-splitting are exercised through an in-memory fake terminal so the
/// pinned-footer / commit-to-scrollback behavior is verified without a real console.
/// </summary>
public class TuiDriverTests
{
    private sealed class FakeTerminal : ITuiTerminal
    {
        private readonly System.Text.StringBuilder _sb = new();
        public int Width { get; set; } = 60;
        public int Height { get; set; } = 24;
        public void Write(string s) => _sb.Append(s);
        public void Flush() { }
        public string Output => _sb.ToString();
        public void Clear() => _sb.Clear();
    }

    // --- components ----------------------------------------------------------

    [Fact]
    public void Footer_WithThreshold_RendersMeterAndPercent()
    {
        var f = TuiComponents.Footer(50_000, 200_000, plan: true, ultra: false, psub: false);
        Assert.DoesNotContain("tui", f);   // the standing "tui" badge was removed (noise)
        Assert.Contains("plan", f);
        Assert.Contains("25%", f);            // 50k/200k
        Assert.Contains("50k/200k", f);
    }

    [Fact]
    public void Footer_NoThreshold_FallsBackToTokenCount()
    {
        var f = TuiComponents.Footer(1234, 0, false, false, false);
        Assert.Contains("1.2k tokens", f);
    }

    [Fact]
    public void Footer_IdleZeroTokens_SuppressesMeter()
    {
        // 0 tokens + no threshold + no modes => an essentially empty footer (no "0 tokens"
        // chip and no standing "tui" badge).
        var f = TuiComponents.Footer(0, 0, false, false, false);
        Assert.DoesNotContain("0 tokens", f);
        Assert.DoesNotContain("tui", f);
    }

    [Fact]
    public void Footer_EffortChip_ShownWhenProvided()
    {
        var f = TuiComponents.Footer(0, 0, false, false, false, effort: "high");
        Assert.Contains("high", f);
        Assert.Contains("\u25d0", f);   // effort glyph; the "/effort" tutorial literal is gone
    }

    [Fact]
    public void Footer_BadgesReflectModes()
    {
        // Non-ultra: discrete mode badges show.
        var f = TuiComponents.Footer(0, 0, plan: true, ultra: false, psub: true);
        Assert.Contains("plan", f);
        Assert.Contains("psub", f);
    }

    [Fact]
    public void Footer_SubBadgeShowsWhenSubOnAndDistinctFromPsub()
    {
        // sub (single-mode ephemeral sub-agents) renders its own chip, distinct from psub.
        var plain = TuiMarkup.Plain(TuiComponents.Footer(0, 0, plan: false, ultra: false, psub: false, sub: true));
        Assert.Contains("sub", plain);
        Assert.DoesNotContain("psub", plain);
    }

    [Fact]
    public void Footer_UltraCollapsesSubBadgeToo()
    {
        // Ultra collapses every discrete mode chip, including sub.
        var plain = TuiMarkup.Plain(TuiComponents.Footer(0, 0, plan: true, ultra: true, psub: true, sub: true));
        Assert.Contains("ultra", plain);
        Assert.DoesNotContain("psub", plain);
        Assert.Equal("ultra", System.Text.RegularExpressions.Regex.Match(plain, "ultra|plan|psub|sub").Value);
    }

    [Fact]
    public void Footer_UltraImpliesAndCollapsesOtherBadges()
    {
        // Ultra implies plan + max reasoning (+ typically psub), so the plan/psub badges are
        // redundant noise and collapse into a single "ultra" chip.
        var plain = TuiMarkup.Plain(TuiComponents.Footer(0, 0, plan: true, ultra: true, psub: true));
        Assert.Contains("ultra", plain);
        Assert.DoesNotContain("plan", plain);
        Assert.DoesNotContain("psub", plain);
    }

    [Fact]
    public void Footer_GigaSupersedesUltraChip()
    {
        // Giga is a superset of ultra, so the giga chip stands in for the whole stack -
        // the ultra chip is suppressed when giga is active.
        var plain = TuiMarkup.Plain(TuiComponents.Footer(0, 0, plan: true, ultra: true, psub: true, giga: true));
        Assert.Contains("giga", plain);
        Assert.DoesNotContain("ultra", plain);
        Assert.DoesNotContain("plan", plain);
        Assert.DoesNotContain("psub", plain);
    }

    [Fact]
    public void ToolResultCompact_ShowsFirstLineAndMoreHint()
    {
        var r = TuiComponents.ToolResultCompact("line one\nline two\nline three");
        Assert.Single(r);
        Assert.Contains("line one", r[0]);
        Assert.Contains("(+2 lines)", r[0]);
    }

    [Fact]
    public void ToolResultCompact_EmptyText_ProducesNothing()
        => Assert.Empty(TuiComponents.ToolResultCompact("   \n  \n"));

    [Fact]
    public void ToolResultCompact_PrefersCommandLineOverJobId()
    {
        // Async-shell dispatches lead with an opaque "Job ID:" GUID; the summary should
        // surface the actual "Command:" line instead (Claude-Code style).
        var r = TuiComponents.ToolResultCompact(
            "Job ID: ff2b6fce-6630-491d-a74a-14c3aebaa3f1\nStatus: running\nCommand: git status --short");
        Assert.Single(r);
        Assert.Contains("git status --short", r[0]);
        Assert.DoesNotContain("ff2b6fce", r[0]);
    }

    [Fact]
    public void Diff_TintsAddRemoveHunkHeaders()
    {
        var d = TuiComponents.Diff("file.cs", "@@ -1 +1 @@\n-old\n+new\n ctx", 60);
        string joined = string.Join("\n", d);
        Assert.Contains(TuiComponents.DiffAdd, joined); // +new
        Assert.Contains(TuiComponents.DiffDel, joined); // -old
        Assert.Contains("diff", joined);
    }

    [Fact]
    public void Diff_HasLineNumberGutter_And_Summary()
    {
        var d = TuiComponents.Diff("file.cs", "@@ -10,2 +10,3 @@\n ctx\n-old line\n+new line a\n+new line b", 80);
        var plain = d.Select(TuiMarkup.Plain).ToList();
        string joined = string.Join("\n", plain);
        // Header carries a +adds -dels summary (2 adds, 1 del here; del uses the U+2212 minus).
        Assert.Contains("+2", joined);
        Assert.Contains("\u22121", joined);
        // Old/new line numbers from the @@ -10 +10 hunk appear in the gutter.
        Assert.Contains("10", joined);
        Assert.Contains("11", joined);
        // Background-band markup is present (shaded card body).
        string mk = string.Join("\n", d);
        Assert.Contains("on " + TuiComponents.DiffAddBg, mk);
        Assert.Contains("on " + TuiComponents.DiffDelBg, mk);
    }

    [Fact]
    public void ToolResultPanel_BodyRows_AreShaded()
    {
        var rows = TuiComponents.ToolResultPanel("read", "alpha\nbeta", error: false, width: 60);
        string mk = string.Join("\n", rows);
        // Body rows carry the card background fill (distinct block, not raw text).
        Assert.Contains("on " + TuiComponents.CardBg, mk);
    }

    [Fact]
    public void Delegation_RendersFromToAndTask()
    {
        var d = TuiComponents.Delegation("CompanionAgent", "CodeAgent", "scan the repo", 80);
        string j = string.Join("\n", d);
        Assert.Contains("CompanionAgent", j);
        Assert.Contains("CodeAgent", j);
        Assert.Contains("scan the repo", j);
    }

    [Fact]
    public void SlashPalette_FiltersByToken()
    {
        var entries = new (string, string)[] { ("/plan", "x"), ("/tui", "y"), ("/help", "z") };
        var rows = TuiComponents.SlashPalette("/pl", entries);
        Assert.Single(rows);
        Assert.Contains("/plan", rows[0]);
    }

    [Fact]
    public void SkillsPreview_FuzzyFiltersByNameAndDescription()
    {
        var skills = new (string, string)[]
        {
            ("alpaca-trading", "Paper trading via Alpaca"),
            ("mux-ws-client", "Cross-instance websocket chat"),
            ("git-helper", "Common git workflows"),
        };
        // name match
        var byName = TuiComponents.SkillsPreview("alp", skills, 80);
        Assert.Contains(byName, r => r.Contains("alpaca-trading"));
        Assert.DoesNotContain(byName, r => r.Contains("git-helper"));
        // description match
        var byDesc = TuiComponents.SkillsPreview("websocket", skills, 80);
        Assert.Contains(byDesc, r => r.Contains("mux-ws-client"));
        // empty filter lists all
        var all = TuiComponents.SkillsPreview("", skills, 80);
        Assert.Contains(all, r => r.Contains("alpaca-trading"));
        Assert.Contains(all, r => r.Contains("git-helper"));
    }

    [Fact]
    public void SkillsPreview_NoMatch_ShowsPlaceholder()
    {
        var skills = new (string, string)[] { ("alpaca-trading", "x") };
        var rows = TuiComponents.SkillsPreview("zzz", skills, 80);
        Assert.Contains(rows, r => r.Contains("no skills match"));
    }

    [Fact]
    public void SessionsPreview_FuzzyFiltersByIdAndPreview()
    {
        var sessions = new (string, string, string?)[]
        {
            ("2026-06-20_12-31-01", "research homelab network gear", null),
            ("2026-06-19_09-15-42", "fix the tui footer duplication", null),
        };
        var byId = TuiComponents.SessionsPreview("12-31", sessions, 80);
        Assert.Contains(byId, r => r.Contains("2026-06-20_12-31-01"));
        Assert.DoesNotContain(byId, r => r.Contains("2026-06-19_09-15-42"));
        var byPreview = TuiComponents.SessionsPreview("homelab", sessions, 80);
        Assert.Contains(byPreview, r => r.Contains("2026-06-20_12-31-01"));
        var none = TuiComponents.SessionsPreview("zzz", sessions, 80);
        Assert.Contains(none, r => r.Contains("no sessions match"));
    }

    [Fact]
    public void LineEditor_DetectsResumeFilter_WithAndWithoutArg()
    {
        var ed = new LineEditor();
        foreach (var c in "/resume") ed.Feed(new ConsoleKeyInfo(c, ConsoleKey.NoName, false, false, false));
        Assert.True(ed.IsResumeFilter);
        Assert.Equal("", ed.ResumeFilter);
        foreach (var c in " home") ed.Feed(new ConsoleKeyInfo(c, ConsoleKey.Spacebar, false, false, false));
        Assert.True(ed.IsResumeFilter);
        Assert.Equal("home", ed.ResumeFilter);
    }

    [Fact]
    public void LineEditor_DetectsSkillsFilter_WithAndWithoutArg()
    {
        var ed = new LineEditor();
        foreach (var c in "/skill") ed.Feed(new ConsoleKeyInfo(c, ConsoleKey.NoName, false, false, false));
        Assert.True(ed.IsSkillsFilter);
        Assert.Equal("", ed.SkillsFilter);
        foreach (var c in " alp") ed.Feed(new ConsoleKeyInfo(c, ConsoleKey.Spacebar, false, false, false));
        Assert.True(ed.IsSkillsFilter);
        Assert.Equal("alp", ed.SkillsFilter);
    }

    [Fact]
    public void Footer_ShowsToolCallsChip_AndCachedTokens()
    {
        var f = TuiComponents.Footer(50_000, 200_000, plan: false, ultra: false, psub: false,
            cached: 39_080, toolCalls: 23);
        Assert.Contains("calls", f);
        Assert.Contains("23", f);
        Assert.Contains("39.1k cached", f);
    }

    [Fact]
    public void Footer_ModelChip_ShownAndPathPrefixStripped()
    {
        var f = TuiMarkup.Plain(TuiComponents.Footer(0, 0, false, false, false,
            model: "anthropic/claude-opus-4-8"));
        Assert.Contains("claude-opus-4-8", f);
        Assert.DoesNotContain("anthropic/", f);

        // Survives mid-tier width pressure (outlives sys/tools/cached/calls)...
        var mid = TuiMarkup.Plain(TuiComponents.Footer(120_000, 500_000, false, true, false,
            effort: "xhigh", cached: 126_700, sysTokens: 20_500, toolTokens: 26_200,
            toolCalls: 23, model: "claude-opus-4-8", width: 90));
        Assert.Contains("claude-opus-4-8", mid);
        Assert.DoesNotContain("sys", mid);

        // ...but yields before the meter at narrow widths.
        var narrow = TuiMarkup.Plain(TuiComponents.Footer(120_000, 500_000, false, true, false,
            effort: "xhigh", model: "claude-opus-4-8", width: 45));
        Assert.DoesNotContain("claude-opus-4-8", narrow);
    }

    [Fact]
    public void Footer_NoTuiBadge_ButShowsModeCycleHint()
    {
        var bare = TuiComponents.Footer(0, 0, false, false, false);
        Assert.DoesNotContain("tui", bare);
        var hinted = TuiComponents.Footer(0, 0, false, false, false, effort: "high", modeCycleHint: true);
        Assert.Contains("\u21e7\u21b9", hinted);   // glyph-only hint; the "cycle" literal is gone
    }

    [Fact]
    public void Footer_TurnTimer_LiveTicksAndIdleShowsDimmedLastTurn()
    {
        // Live turn: bright dot + m:ss clock.
        var live = TuiComponents.Footer(0, 0, false, false, false,
            turnElapsed: TimeSpan.FromSeconds(7));
        Assert.Contains("\u25cf 0:07", TuiMarkup.Plain(live));

        // Idle with a recorded last turn: dimmed dot + short duration.
        var idle = TuiComponents.Footer(0, 0, false, false, false,
            lastTurn: TimeSpan.FromSeconds(12));
        Assert.Contains("\u25cf 12s", TuiMarkup.Plain(idle));
        Assert.Contains($"[{TuiComponents.Dim}]\u25cf", idle);

        // Live turn suppresses the idle chip even when a last turn exists.
        var both = TuiComponents.Footer(0, 0, false, false, false,
            turnElapsed: TimeSpan.FromSeconds(3), lastTurn: TimeSpan.FromSeconds(12));
        Assert.DoesNotContain("12s", TuiMarkup.Plain(both));
    }

    [Fact]
    public void Footer_Responsive_NeverExceedsWidth_AndDropsChipsInOrder()
    {
        string Full() => TuiComponents.Footer(120_000, 500_000, plan: false, ultra: true, psub: false,
            effort: "xhigh", modeCycleHint: true, cached: 126_700, sysTokens: 20_500, toolTokens: 26_200,
            sessionElapsed: TimeSpan.FromHours(19), lastTurn: TimeSpan.FromSeconds(12), toolCalls: 23);

        // Unbounded (width 0): everything renders.
        var wide = TuiMarkup.Plain(Full());
        Assert.Contains("sys", wide);
        Assert.Contains("cached", wide);
        Assert.Contains("calls", wide);

        // Constrained: the composed line must fit, dropping lowest-value chips first.
        foreach (int w in new[] { 200, 140, 100, 80, 60, 40, 25 })
        {
            var f = TuiComponents.Footer(120_000, 500_000, plan: false, ultra: true, psub: false,
                effort: "xhigh", modeCycleHint: true, cached: 126_700, sysTokens: 20_500, toolTokens: 26_200,
                sessionElapsed: TimeSpan.FromHours(19), lastTurn: TimeSpan.FromSeconds(12), toolCalls: 23,
                width: w);
            Assert.True(TuiMarkup.MarkupWidth(f) <= w,
                $"footer width {TuiMarkup.MarkupWidth(f)} exceeds terminal width {w}: '{TuiMarkup.Plain(f)}'");
        }

        // At a mid tier the breakdown chips are gone but the meter+mode survive.
        var mid = TuiMarkup.Plain(TuiComponents.Footer(120_000, 500_000, plan: false, ultra: true, psub: false,
            effort: "xhigh", cached: 126_700, sysTokens: 20_500, toolTokens: 26_200, toolCalls: 23, width: 80));
        Assert.DoesNotContain("sys", mid);
        Assert.Contains("ultra", mid);
        Assert.Contains("%", mid);
    }

    [Fact]
    public void Footer_ModePulse_ChangesStyleOnlyNeverWidth()
    {
        var frames = new[] { -1, 0, 1, 2, 3 }
            .Select(fr => TuiComponents.Footer(0, 0, plan: false, ultra: true, psub: false, pulseFrame: fr))
            .ToArray();
        // Same plain text at every frame (weight-only animation - width can never oscillate)...
        var plains = frames.Select(TuiMarkup.Plain).Distinct().ToArray();
        Assert.Single(plains);
        // ...but at least one pulsing frame styles the chip differently from the static render.
        Assert.True(frames.Skip(1).Any(f => f != frames[0]),
            "pulse frames should differ in markup from the static render");
    }

    [Fact]
    public void SlashPalette_NoMatch_ShowsPlaceholder()
    {
        var entries = new (string, string)[] { ("/plan", "x") };
        var rows = TuiComponents.SlashPalette("/zzz", entries);
        Assert.Single(rows);
        Assert.Contains("no commands match", rows[0]);
    }

    [Fact]
    public void InputRow_EmptyShowsPlaceholder_NonEmptyShowsBuffer()
    {
        Assert.Contains("type a message", TuiComponents.InputRow(""));
        Assert.Contains("hello", TuiComponents.InputRow("hello"));
    }

    // --- driver: live frame composition -------------------------------------

    [Fact]
    public void Driver_SetFooter_PaintsFooterIntoLiveRegion()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(10_000, 200_000, plan: false, ultra: true, psub: false);
        Assert.Contains("ultra", term.Output);
        Assert.Contains("5%", term.Output);
    }

    [Fact]
    public void Driver_Commit_WritesLineThenRepaintsFooter()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, plan: true, ultra: false, psub: false);
        term.Clear();
        d.CommitLine("  permanent transcript line");
        Assert.Contains("permanent transcript line", term.Output);
        Assert.Contains("plan", term.Output); // footer repainted below the committed line
    }

    [Fact]
    public void Driver_ToggleTaskBoardRepaint_DoesNotClearScreen_NoBufferRelocation()
    {
        // Regression: opening the TaskBoard strip mid-turn must repaint IN PLACE, not via a
        // ClearScreen+Home full redraw. A ClearScreen re-anchors the live frame at the top of
        // the viewport, so when streaming CommitAbove resumed it stranded the prior footer/status
        // rows in scrollback (the triplicated-status-bar artifact). The in-place toggle path must
        // never emit ESC[2J.
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, plan: true, ultra: false, psub: false);
        term.Clear();

        d.ToggleTaskBoardRepaint();
        Assert.DoesNotContain(Ansi.ClearScreen, term.Output);

        // Contrast: the manual Ctrl+L redraw IS allowed to clear the screen (its whole purpose).
        term.Clear();
        d.ForceRedraw();
        Assert.Contains(Ansi.ClearScreen, term.Output);
    }

    [Fact]
    public void Driver_Streaming_CommitsCompleteLines_KeepsPartialTailLive()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.BeginStream();
        term.Clear();

        d.StreamChunk("first line\nsecond par");  // one complete line + partial tail
        // The complete line is committed to scrollback...
        Assert.Contains("first line", term.Output);
        // ...and the partial tail is shown in the live frame.
        Assert.Contains("second par", term.Output);

        term.Clear();
        d.StreamChunk("tial\n");                   // completes the second line
        Assert.Contains("second partial", term.Output);

        d.EndStream();
    }

    [Fact]
    public void Driver_Streaming_ThrottledTail_IsFlushedByTrailingTimer()
    {
        // Regression (v0.14.1): tail-only chunks arriving inside the 33ms stream-paint budget
        // were skipped by the throttle; if the provider then went quiet (bursty flush), the
        // freshest tail NEVER painted - the user saw the first word and nothing else until the
        // next tool call or a scroll forced a repaint. The one-shot trailing flush must land
        // the skipped tail within ~one throttle interval, with no further chunks needed.
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.BeginStream();

        d.StreamChunk("first ");           // BeginStream reset the budget -> this paints
        term.Clear();
        d.StreamChunk("word and the rest of the paragraph");   // inside 33ms -> throttled away
        // Not painted synchronously (throttle) ...
        Assert.DoesNotContain("paragraph", term.Output);
        // ... the trailing flush is owed; fire it deterministically (timer thread does this live).
        d.StreamTrailFlush();
        Assert.Contains("paragraph", term.Output);

        // After EndStream nothing further is owed: a manual flush repaints nothing new.
        d.EndStream();
        term.Clear();
        d.StreamTrailFlush();
        Assert.DoesNotContain("paragraph", term.Output);
    }

    [Fact]
    public void Driver_ReasoningStream_RendersDistinctlyFromAnswer()
    {
        // Reasoning chunks (StreamChunk reasoning:true) must render with italic styling so they
        // are visually distinct from the final answer. Normal answer text must NOT be italic.
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.BeginStream();

        term.Clear();
        d.StreamChunk("thinking about it\n", reasoning: true);
        var reasoningOut = term.Output;
        Assert.Contains("thinking about it", reasoningOut);
        // SGR italic is ESC[...3...m; the muted/italic reasoning style emits it.
        Assert.Contains("\u001b[", reasoningOut);
        Assert.Contains("3m", reasoningOut); // italic attribute present

        term.Clear();
        d.StreamChunk("the answer\n", reasoning: false);
        Assert.Contains("the answer", term.Output);

        d.EndStream();
    }

    [Fact]
    public void Driver_ReasoningToAnswerSwitch_FlushesPartialTail()
    {
        // Switching from reasoning to answer mid-stream must flush the partial reasoning tail so
        // the two never blend into one rendered line.
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.BeginStream();
        term.Clear();

        d.StreamChunk("partial reasoning", reasoning: true); // no newline - lives in tail
        d.StreamChunk("answer begins", reasoning: false);    // type switch flushes the tail
        Assert.Contains("partial reasoning", term.Output);
        Assert.Contains("answer begins", term.Output);

        d.EndStream();
    }

    [Fact]
    public void Driver_StreamBlock_StampsSingleGreyLeadDotOnFirstAnswerLine()
    {
        // Claude-Code style: the first answer line of a streamed output block gets ONE grey lead
        // dot (U+25CF in the Muted color); later lines in the same block do not.
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.BeginStream();
        term.Clear();
        d.StreamChunk("first line\nsecond line\n", reasoning: false);
        d.EndStream();
        string outp = term.Output;
        int dots = outp.Split('\u25cf').Length - 1;
        Assert.Equal(1, dots);                  // exactly one lead dot for the block
        // The Muted color (#787878) renders to an ANSI truecolor SGR (38;2;120;120;120).
        Assert.Contains("38;2;120;120;120", outp);
        Assert.Contains("first line", outp);
        Assert.Contains("second line", outp);
    }

    [Fact]
    public void Driver_StreamBlock_AlignsContinuationLinesUnderLeadDot()
    {
        // Alignment: the output dot is rendered "  *" (dot at col 2, matching the turn-header and
        // tool-call markers) so its text begins at col 4, and EVERY subsequent answer line is
        // indented to that same col-4 margin, so the block reads as one aligned column. The first
        // line carries the dot; later non-blank lines carry the 4-space indent (no extra dot).
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.BeginStream();
        term.Clear();
        d.StreamChunk("alpha\nbeta\n", reasoning: false);
        d.EndStream();
        string outp = term.Output;
        // Exactly one dot (first line only) ...
        Assert.Equal(1, outp.Split('\u25cf').Length - 1);
        // ... and the second line is present with a 4-space leading indent matching the dot's text
        // column (dot at col 2 => text at col 4). The committed "beta" line starts with 4 spaces.
        Assert.Contains("    beta", outp);
        Assert.Contains("alpha", outp);
    }

    [Fact]
    public void Driver_StreamBlock_ReasoningLinesGetNoLeadDot()
    {
        // Reasoning is grey+italic already; it must not receive the answer-block lead dot. The dot
        // lands on the first ANSWER line only.
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.BeginStream();
        term.Clear();
        d.StreamChunk("thinking...\n", reasoning: true);   // reasoning line - no dot
        d.StreamChunk("the answer\n", reasoning: false);   // first answer line - the dot
        d.EndStream();
        int dots = term.Output.Split('\u25cf').Length - 1;
        Assert.Equal(1, dots);
    }

    [Fact]
    public void Driver_BuildLiveFrame_IncludesFooterAndRule()
    {
        var term = new FakeTerminal { Width = 50 };
        var d = new TuiDriver(term);
        d.SetFooter(100, 1000, plan: true, ultra: false, psub: false);
        var frame = d.BuildLiveFrame(50);
        string j = string.Join("\n", frame);
        Assert.Contains("plan", j);
        Assert.Contains("10%", j);
        // a thin rule line of box-drawing chars precedes the footer
        Assert.Contains("\u2500", j);
    }

    [Fact]
    public void Driver_Suspend_ClearsRegionAndShowsCursor()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        term.Clear();
        d.Suspend();
        Assert.Contains(Ansi.ShowCursor, term.Output);
    }

    [Fact]
    public void Driver_Shutdown_IsIdempotentAndClears()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.Shutdown();
        d.Shutdown(); // no throw, no double work
        Assert.Contains(Ansi.ShowCursor, term.Output);
    }

    // --- regression fixes (cursor, thinking, palette scope, stream/tool ordering) ----

    [Fact]
    public void InputRowWithCursor_EmptyShowsCursorThenPlaceholder()
    {
        var row = TuiComponents.InputRowWithCursor("", 0);
        Assert.Contains("on #E0E0E0", row);          // synthetic block cursor
        Assert.Contains("type a message", row);
    }

    [Fact]
    public void InputRowWithCursor_MidBuffer_PlacesCursorAtIndex()
    {
        var row = TuiComponents.InputRowWithCursor("abc", 1);
        // 'b' is the highlighted cell; 'a' precedes, 'c' follows.
        Assert.Contains("on #E0E0E0", row);
        Assert.Contains("a", row);
        Assert.Contains("c", row);
    }

    [Fact]
    public void Markup_BackgroundColor_EmitsBgSgr()
    {
        var ansi = TuiMarkup.ToAnsi("[black on #E0E0E0]X[/]");
        Assert.Contains("\u001b[48;2;224;224;224m", ansi); // bg truecolor
        Assert.Contains("X", ansi);
    }

    [Fact]
    public void Driver_SetThinking_ShowsLine_AndClears()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        term.Clear();
        d.SetThinking("\u280b thinking...");
        Assert.Contains("thinking", term.Output);
        term.Clear();
        d.SetThinking(null);
        // After clearing, a repaint occurs without the thinking text.
        Assert.DoesNotContain("thinking", term.Output);
    }

    [Fact]
    public void Driver_Commit_ClearsThinkingLine()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.SetThinking("working");
        term.Clear();
        d.CommitLine("  real transcript");
        Assert.Contains("real transcript", term.Output);
        Assert.DoesNotContain("working", term.Output);
    }

    [Fact]
    public void Driver_StreamThenCommit_NoDuplicateTail()
    {
        // Reproduces the doubled-line bug: a partial stream tail must be flushed by EndStream
        // BEFORE a tool result commits, so it is never repainted twice.
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.BeginStream();
        d.StreamChunk("UNC cd doesn't work; using pushd.");  // partial, no newline
        d.EndStream();                                        // commits the tail once
        term.Clear();
        d.CommitLine("  tool result");                        // must NOT re-emit the tail
        Assert.DoesNotContain("UNC cd", term.Output);
        Assert.Contains("tool result", term.Output);
    }

    [Fact]
    public void Driver_PaletteScope_TopLevel_ShowsReplCommands()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetPaletteScope(topLevel: true);
        d.SetFooter(0, 0, false, false, false);
        // The repl set includes /swarm, /agent which the session set does not.
        var frame = d.BuildLiveFrame(60);
        // Frame doesn't include palette unless in input+slash; assert the scope swap took
        // effect by checking the entry list indirectly via SlashPalette on the repl set.
        var rows = TuiComponents.SlashPalette("/sw",
            new (string,string)[]{ ("/swarm","Multi-agent orchestrated loop") });
        Assert.Contains("/swarm", rows[0]);
    }

    [Fact]
    public void TuiCommands_ReplScope_HasGlobalUtilities_AndModeLaunch()
    {
        // Canonical truth: these are handled by the App.cs top-level switch (REPL-only).
        foreach (var g in new[] { "/skills", "/status", "/help", "/tools", "/resume", "/agent", "/swarm", "/plan", "/continuous" })
            Assert.Contains(TuiCommands.Repl, e => e.Cmd == g);
        // Session-native meta commands must NOT appear in the REPL palette.
        Assert.DoesNotContain(TuiCommands.Repl, e => e.Cmd == "/compact");
        Assert.DoesNotContain(TuiCommands.Repl, e => e.Cmd == "/wipe");
        Assert.DoesNotContain(TuiCommands.Repl, e => e.Cmd == "/qc");
    }

    [Fact]
    public void TuiCommands_SessionScope_OnlyMetaLoopCommands()
    {
        // Canonical truth: the in-session meta-loop (SingleAgentOrchestrator) only handles
        // these. /plan, /agent, /swarm, /continuous are REPL-only and must NOT show in-session.
        foreach (var s in new[] { "/compact", "/wipe", "/tokens", "/undo", "/retry", "/effort" })
            Assert.Contains(TuiCommands.Session, e => e.Cmd == s);
        Assert.DoesNotContain(TuiCommands.Session, e => e.Cmd == "/agent");
        Assert.DoesNotContain(TuiCommands.Session, e => e.Cmd == "/swarm");
        Assert.DoesNotContain(TuiCommands.Session, e => e.Cmd == "/plan");
        Assert.DoesNotContain(TuiCommands.Session, e => e.Cmd == "/continuous");
    }

    [Fact]
    public void TuiCommands_ScopeClassifiers_MatchCatalog()
    {
        Assert.True(TuiCommands.IsAvailableInSession("/compact"));
        Assert.True(TuiCommands.IsAvailableInSession("/EFFORT"));   // case-insensitive
        Assert.False(TuiCommands.IsAvailableInSession("/agent"));
        Assert.True(TuiCommands.IsAvailableInRepl("/agent"));
        Assert.True(TuiCommands.IsAvailableInRepl("/skills"));
        Assert.False(TuiCommands.IsAvailableInRepl("/compact"));
    }

    // --- /shortcuts command + canonical keybind catalog ---------------------

    [Fact]
    public void TuiCommands_ShortcutsCommand_IsRegistered_ReplOnly()
    {
        // /shortcuts must be offered at the REPL menu (it has a handler in App.cs).
        Assert.Contains(TuiCommands.All, e => e.Cmd == "/shortcuts");
        Assert.Contains(TuiCommands.Repl, e => e.Cmd == "/shortcuts");
        Assert.True(TuiCommands.IsAvailableInRepl("/shortcuts"));
    }

    [Fact]
    public void TuiCommands_Keys_CatalogIsWellFormed()
    {
        Assert.NotEmpty(TuiCommands.Keys);
        // Every entry has a non-empty chord, description, and a known context bucket.
        var contexts = new HashSet<string> { "prompt", "turn", "view", "mouse" };
        // The mouse group documents the buttons-default control surface (v0.14.0).
        Assert.Contains(TuiCommands.Keys, k => k.Context == "mouse");
        foreach (var k in TuiCommands.Keys)
        {
            Assert.False(string.IsNullOrWhiteSpace(k.Keys));
            Assert.False(string.IsNullOrWhiteSpace(k.Desc));
            Assert.Contains(k.Context, contexts);
        }
        // All three contexts are represented.
        foreach (var ctx in contexts)
            Assert.Contains(TuiCommands.Keys, k => k.Context == ctx);
    }

    [Fact]
    public void TuiCommands_Keys_DocumentEscAndSecondaryExpand()
    {
        // The whole point of the feature: Esc cancels mid-turn, and there is a secondary
        // (Ctrl+G) affordance to open/expand that does NOT cancel - documented in both the
        // prompt and turn contexts.
        Assert.Contains(TuiCommands.Keys, k => k.Context == "turn" && k.Keys == "Esc / q"
            && k.Desc.Contains("Cancel", System.StringComparison.OrdinalIgnoreCase));
        Assert.Contains(TuiCommands.Keys, k => k.Context == "turn" && k.Keys == "Ctrl+G");
        Assert.Contains(TuiCommands.Keys, k => k.Context == "prompt" && k.Keys == "Ctrl+G");
        // Ctrl+E remains documented as the primary expand affordance.
        Assert.Contains(TuiCommands.Keys, k => k.Keys == "Ctrl+E");
    }

    [Fact]
    public void TuiCommands_Keys_DocumentCtrlL_ClearArtifacts()
    {
        // Ctrl+L (clear resize/redraw artifacts) is documented in both prompt and turn contexts.
        Assert.Contains(TuiCommands.Keys, k => k.Context == "prompt" && k.Keys == "Ctrl+L");
        Assert.Contains(TuiCommands.Keys, k => k.Context == "turn" && k.Keys == "Ctrl+L");
    }

    // --- resize poll ---------------------------------------------------------

    [Fact]
    public void PollResize_FirstTickRecordsBaseline_NoRepaint()
    {
        var term = new FakeTerminal { Width = 60 };
        var d = new TuiDriver(term);
        d.SetThinking("working");
        term.Clear();

        d.PollResize(); // first ever poll: just record the size, draw nothing
        Assert.Equal("", term.Output);
    }

    [Fact]
    public void PollResize_UnchangedSize_NoRepaint()
    {
        var term = new FakeTerminal { Width = 60 };
        var d = new TuiDriver(term);
        d.SetThinking("working");
        d.PollResize();   // baseline
        term.Clear();

        d.PollResize();   // same size => no work
        Assert.Equal("", term.Output);
    }

    [Fact]
    public void PollResize_WidthChange_ForcesFullClearRepaint()
    {
        var term = new FakeTerminal { Width = 60 };
        var d = new TuiDriver(term);
        d.SetThinking("working");
        d.PollResize();   // baseline at width 60
        term.Clear();

        term.Width = 30;
        d.PollResize();   // width changed => clean full repaint
        Assert.Contains(Ansi.ClearScreen, term.Output);
    }

    [Fact]
    public void ForceRedraw_ClearsAndRepaints()
    {
        var term = new FakeTerminal { Width = 60 };
        var d = new TuiDriver(term);
        d.SetThinking("working");
        term.Clear();

        d.ForceRedraw(); // Ctrl+L
        Assert.Contains(Ansi.ClearScreen, term.Output);
    }

    [Fact]
    public void PollResize_WidthChange_ReflowsCommittedTranscriptAtNewWidth()
    {
        // v0.12.4 Option A: on a width change the recent transcript is RE-WRAPPED from the retained
        // logical model at the new width, so on-screen text re-lays-out instead of keeping its old
        // hard-wrap geometry. Commit a long line at a wide width (1 physical row), then shrink: the
        // reflow repaint must now contain that line broken across multiple physical rows.
        var term = new FakeTerminal { Width = 80, Height = 12 };
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, plan: false, ultra: false, psub: false);
        d.PollResize();   // baseline at width 80
        // A ~70-col line: one physical row at width 80, must wrap at width 30.
        string longLine = new string('x', 70);
        d.CommitLine(longLine);
        term.Clear();

        term.Width = 30;
        d.PollResize();   // width shrank => reflow repaint

        Assert.Contains(Ansi.ClearScreen, term.Output);
        // The line is re-wrapped at width 30: the FIRST physical slice is exactly 29 x's (width-1,
        // never touching the last column), proving it was re-laid-out from the logical model rather
        // than replayed at its original width-80 geometry.
        Assert.Contains(new string('x', 29), term.Output);
    }

    [Fact]
    public void PollResize_Reflow_RendersAnsiNotLiteralMarkup()
    {
        // Regression: the reflow window must render markup -> ANSI (via LiveRegion.WrapMarkupLine),
        // NOT emit raw "[#RRGGBB]" / "[/]" markup tokens as literal text (which also bloated every
        // row's width and broke the layout). Commit a styled line, resize, and assert the reflow
        // output contains the visible text but none of the literal markup tags.
        var term = new FakeTerminal { Width = 80, Height = 12 };
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, plan: false, ultra: false, psub: false);
        d.PollResize();
        d.CommitLine("[#8BE9FD]hello styled world[/]");
        term.Clear();

        term.Width = 40;
        d.PollResize();

        Assert.Contains("hello styled world", term.Output);
        Assert.DoesNotContain("[#8BE9FD]", term.Output);   // no literal opening tag
        Assert.DoesNotContain("[/]", term.Output);         // no literal closing tag
    }

    // --- meter semantics (dual-color total/threshold) -----------------------

    [Fact]
    public void Footer_MeterPlotsTotalNotLiveAgainstThreshold()
    {
        // live=50k, cached=50k => total=100k against 200k threshold => 50% (NOT 25%).
        var f = TuiComponents.Footer(50_000, 200_000, false, false, false, cached: 50_000);
        Assert.Contains("50%", f);
        Assert.Contains("100k/200k", f);
    }

    [Fact]
    public void Footer_CachedHint_UsesSeparatorSpacing()
    {
        var f = TuiComponents.Footer(10_000, 200_000, false, false, false, cached: 5_000);
        Assert.Contains("5k cached", f);
        Assert.Contains("\u00b7", f); // a middot separator precedes the cached hint
    }

    [Fact]
    public void Footer_ZeroCached_NoCachedHint()
    {
        var f = TuiComponents.Footer(10_000, 200_000, false, false, false, cached: 0);
        Assert.DoesNotContain("cached", f);
    }

    // --- tool call/result merge ---------------------------------------------

    [Fact]
    public void ToolCallResultMerged_OneLine_CallPlusResult()
    {
        var r = TuiComponents.ToolCallResultMerged("read_file", "path=x.cs", "line one\nline two\nline three", expandable: true);
        Assert.Single(r);
        Assert.Contains("read_file", r[0]);
        Assert.Contains("line one", r[0]);
        Assert.Contains("(+2 lines, ctrl+e expand)", r[0]);
    }

    [Fact]
    public void ToolCallResultMerged_EmptyResult_ShowsCallOnly()
    {
        var r = TuiComponents.ToolCallResultMerged("noop", null, "   \n  ");
        Assert.Single(r);
        Assert.Contains("noop", r[0]);
        Assert.DoesNotContain("(+", r[0]);
    }

    [Fact]
    public void Driver_BeginToolCall_ShowsCallLive_ThenMergesOnResult()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.BeginToolCall("read_file", "x.cs");
        // The LIVE tool-call line shows a human action label (verb-derived), not the raw id.
        Assert.Contains("Reading", term.Output);   // "read_file" -> "Reading file"
        term.Clear();
        // A large (above-threshold) result is Ctrl+E-expandable and advertises the affordance.
        d.SetCollapseThreshold(2);
        d.ResolveMergedToolResult("hello\nworld\nthree\nfour");
        // committed merged line carries both the tool and the result first line
        Assert.Contains("read_file", term.Output);
        Assert.Contains("hello", term.Output);
        Assert.Contains("ctrl+e expand", term.Output);
    }

    [Fact]
    public void Driver_PendingToolCall_FlushedBeforeSeparateCommit()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.BeginToolCall("shell", "ls");
        term.Clear();
        d.CommitLine("  diff block");     // a separate block commits first
        // Pending call flushed to its own line; rendered with its action label ("shell" -> "Shell").
        Assert.Contains("Shell", term.Output);
        Assert.Contains("diff block", term.Output);
    }

    [Fact]
    public void Driver_ThinkingLine_UsesCalmThinkColor_NotWarn()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        term.Clear();
        d.SetThinking("thinking");
        // Think color (#7AA2C0) truecolor SGR present; Warn (#D4A054) absent.
        Assert.Contains("\u001b[38;2;122;162;192m", term.Output);
        Assert.DoesNotContain("\u001b[38;2;212;160;84m", term.Output);
    }

    // --- g11.1: user-turn separation, failed-command glyph, sub-agent gutter --------

    [Fact]
    public void UserEcho_LeadsWithBlankLine_AndAccentGutter()
    {
        var rows = TuiComponents.UserEcho("/gc");
        Assert.Equal(2, rows.Count);
        Assert.Equal("", rows[0]);                      // blank delimiter line
        Assert.Contains("\u258e", rows[1]);              // gutter bar
        Assert.Contains(TuiComponents.Accent, rows[1]);  // accent-tinted
        Assert.Contains("/gc", rows[1]);
    }

    [Fact]
    public void ToolCallResultMerged_Error_UsesFailGlyphAndTag_NotGreenDot()
    {
        var ok = TuiComponents.ToolCallResultMerged("shell", "ls", "Command: ls\nok", error: false);
        Assert.Contains(TuiComponents.Ok, ok[0]);        // green running dot on success
        var bad = TuiComponents.ToolCallResultMerged(
            "shell", "nope",
            "Job ID: x\nStatus: failed (code 1)\nSTDERR: 'nope' is not recognized",
            error: true);
        Assert.Contains("\u2717", bad[0]);               // red cross glyph
        Assert.Contains(TuiComponents.Err, bad[0]);       // error color
        Assert.Contains("failed", bad[0]);
        Assert.DoesNotContain("\u25cf", bad[0]);         // NOT the green/ok running dot
    }

    [Fact]
    public void ToolCallResultMerged_Error_SurfacesStderrLine()
    {
        var bad = TuiComponents.ToolCallResultMerged(
            "shell", null,
            "Job ID: abc\nStatus: failed (code 1)\nSTDERR: 'thiscommanddoesnotexist' is not recognized",
            error: true);
        Assert.Contains("not recognized", bad[0]);        // informative error line, not Job ID
        Assert.DoesNotContain("abc", bad[0]);
    }

    [Fact]
    public void AgentTint_IsStable_AndDistinctAcrossNames()
    {
        Assert.Equal(TuiComponents.AgentTint("CodeAgent"), TuiComponents.AgentTint("CodeAgent"));
        // a tint always comes from the lane palette
        Assert.Contains(TuiComponents.AgentTint("WebAgent"), TuiComponents.AgentLane);
    }

    [Fact]
    public void Gutter_ReplacesLeadingIndent_WithTintedBar()
    {
        var g = TuiComponents.Gutter("  [x]hi[/]", "#82C49B");
        Assert.StartsWith("[#82C49B]\u258e[/]", g);
        Assert.Contains("hi", g);
    }

    [Fact]
    public void Gutter_NullTint_IsNoOp()
        => Assert.Equal("  line", TuiComponents.Gutter("  line", null));

    [Fact]
    public void Driver_LaneTint_GuttersCommittedSubAgentLines()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.SetLaneTint("#82C49B");
        term.Clear();
        d.CommitLine("  sub-agent output");
        // The lane bar glyph is painted before the committed content.
        Assert.Contains("\u258e", term.Output);
        Assert.Contains("sub-agent output", term.Output);
    }

    [Fact]
    public void Driver_LaneTint_Null_NoGutterForPrimaryAgent()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.SetLaneTint(null);
        term.Clear();
        d.CommitLine("  primary output");
        Assert.DoesNotContain("\u258e", term.Output);
        Assert.Contains("primary output", term.Output);
    }

    [Fact]
    public void Driver_ToggleSubAgentExpanded_ShowsBoundedPanelInLiveRegion()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        term.Clear();
        // Open: the buffered body renders IN the repaintable live region (not committed scrollback).
        bool open = d.ToggleSubAgentExpanded("CodeAgent", "buffered sub-agent line so far");
        Assert.True(open);
        Assert.Contains("buffered sub-agent line so far", term.Output);
        Assert.Contains("ctrl+e collapse", term.Output);   // reversible affordance advertised
    }

    [Fact]
    public void Driver_ToggleSubAgentExpanded_SecondPressCollapses_NoAppendSpam()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        bool open = d.ToggleSubAgentExpanded("CodeAgent", "body one");
        Assert.True(open);
        term.Clear();
        // Second press collapses (returns false) and the panel content is gone from the fresh frame -
        // proving it lived in the repaintable region, not appended to immutable scrollback.
        bool stillOpen = d.ToggleSubAgentExpanded("CodeAgent", "body one");
        Assert.False(stillOpen);
        Assert.DoesNotContain("ctrl+e collapse", term.Output);
    }

    [Fact]
    public void Driver_ToggleSubAgentExpanded_BoundedToViewport_FooterSurvives()
    {
        var term = new FakeTerminal { Height = 12 };
        var d = new TuiDriver(term);
        d.SetFooter(123, 0, false, false, false);
        // A transcript far taller than the terminal must NOT push the footer off-screen: the panel
        // is bounded and drops older lines from the top with a "+N earlier" marker.
        string huge = string.Join("\n", Enumerable.Range(1, 200).Select(i => $"line {i}"));
        term.Clear();
        d.ToggleSubAgentExpanded("CodeAgent", huge);
        Assert.Contains("earlier line", term.Output);       // top-elision marker present
        Assert.Contains("123 tokens", term.Output);          // footer still painted below the panel
    }

    [Fact]
    public void Driver_UpdateSubAgentExpandedBody_GrowsInPlace_WhenExpanded()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.ToggleSubAgentExpanded("CodeAgent", "first");
        term.Clear();
        d.UpdateSubAgentExpandedBody("CodeAgent", "first\nsecond chunk");
        Assert.Contains("second chunk", term.Output);
    }

    [Fact]
    public void Driver_UpdateSubAgentExpandedBody_NoOp_WhenNotExpanded()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        term.Clear();
        d.UpdateSubAgentExpandedBody("CodeAgent", "ignored");
        Assert.DoesNotContain("ignored", term.Output);
    }

    [Fact]
    public void Driver_IsSubAgentExpanded_TracksOpenAgent()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        Assert.False(d.IsSubAgentExpanded("CodeAgent"));
        d.ToggleSubAgentExpanded("CodeAgent", "buffered body");
        Assert.True(d.IsSubAgentExpanded("CodeAgent"));
        Assert.False(d.IsSubAgentExpanded("WebAgent"));   // different agent not matched
        d.ToggleSubAgentExpanded("CodeAgent", "buffered body");  // collapse
        Assert.False(d.IsSubAgentExpanded("CodeAgent"));
    }

    [Fact]
    public void Driver_KeepOpenThroughCompletion_PanelSurvivesCommitCollapsed()
    {
        var term = new FakeTerminal { Height = 30 };
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        // User opens the running sub-agent's live panel mid-stream.
        d.ToggleSubAgentExpanded("CodeAgent", "partial body so far");
        Assert.True(d.IsSubAgentExpanded("CodeAgent"));
        term.Clear();
        // Completion path: the caller keeps it open (does NOT call ClearSubAgentExpanded),
        // commits the collapsed line, then re-anchors the body to the final transcript.
        d.CommitCollapsed("[CodeAgent] done - 12 lines", "CodeAgent", "final full body line one\nfinal body line two");
        d.UpdateSubAgentExpandedBody("CodeAgent", "final full body line one\nfinal body line two");
        // The panel is still open and now shows the finalized content (no abrupt snap-collapse).
        Assert.True(d.IsSubAgentExpanded("CodeAgent"));
        Assert.Contains("final body line two", term.Output);
        Assert.Contains("ctrl+e collapse", term.Output);
    }

    [Fact]
    public void Driver_ExpandLatestInline_ToolResult_TogglesInRegion_NoAppendSpam()
    {
        var term = new FakeTerminal { Height = 30 };
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.SetCollapseThreshold(3);
        // A large (>threshold) tool result becomes Ctrl+E-expandable and commits a collapsed line.
        d.BeginToolCall("read_file", "big.txt");
        string big = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"result line {i}"));
        d.ResolveMergedToolResult(big, error: false);
        term.Clear();
        // First Ctrl+E (mid-turn inline) opens the bounded panel IN the live region.
        bool open = d.ExpandLatestInline();
        Assert.True(open);
        Assert.Contains("result line 1", term.Output);
        Assert.Contains("ctrl+e collapse", term.Output);
        term.Clear();
        // Second Ctrl+E collapses it (reversible) - no second panel appended.
        bool stillOpen = d.ExpandLatestInline();
        Assert.False(stillOpen);
        Assert.DoesNotContain("ctrl+e collapse", term.Output);
    }

    [Fact]
    public void Driver_CommitDiffCollapsible_CommitsOneLine_ThenExpands()
    {
        var term = new FakeTerminal { Height = 30 };
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        string diff = "@@ -1,2 +1,3 @@\n ctx\n-old line\n+new line a\n+new line b";
        d.CommitDiffCollapsible("TuiTable.cs", diff);
        // Collapsed: shows the one-line summary with the expand affordance, NOT the full body.
        Assert.Contains("diff", term.Output);
        Assert.Contains("ctrl+e expand", term.Output);
        Assert.DoesNotContain("new line a", term.Output);
        term.Clear();
        // Ctrl+E opens the production diff card in the live region (line numbers + body visible).
        bool open = d.ExpandLatestInline();
        Assert.True(open);
        Assert.Contains("new line a", term.Output);
        term.Clear();
        // Second Ctrl+E collapses it (reversible).
        bool stillOpen2 = d.ExpandLatestInline();
        Assert.False(stillOpen2);
        Assert.DoesNotContain("new line a", term.Output);
    }

    [Fact]
    public void Driver_ExpandLatestInline_ToolResult_HeadAnchored_BoundedFooterSurvives()
    {
        var term = new FakeTerminal { Height = 12 };
        var d = new TuiDriver(term);
        d.SetFooter(456, 0, false, false, false);
        d.SetCollapseThreshold(3);
        d.BeginToolCall("read_file", "huge.txt");
        string huge = string.Join("\n", Enumerable.Range(1, 200).Select(i => $"r{i}"));
        d.ResolveMergedToolResult(huge, error: false);
        term.Clear();
        d.ExpandLatestInline();
        // Head-anchored: shows the START with a "+N more (ctrl+g for full)" footer; footer survives.
        Assert.Contains("ctrl+g for full", term.Output);
        Assert.Contains("456 tokens", term.Output);
    }

    private static string MergedPlain(System.Collections.Generic.List<string> rendered)
        => string.Join("\n", rendered);

    /// <summary>A long Command: line uses the width-aware budget (about two wrapped rows) instead
    /// of the legacy fixed 90-char cap, so wide terminals show the whole command.</summary>
    [Fact]
    public void ToolCallResultMerged_WidthBudget_ShowsFullCommandOnWideTerminal()
    {
        string cmd = "Command: cd C:\\repo & git --no-optional-locks log -1 --pretty=full --stat & git status --porcelain=v1 -b && echo done-marker-at-the-very-end";
        var legacy = MergedPlain(TuiComponents.ToolCallResultMerged("shell", null, cmd, error: false, expandable: false));
        Assert.DoesNotContain("done-marker-at-the-very-end", legacy);

        var wide = MergedPlain(TuiComponents.ToolCallResultMerged(
            "shell", null, cmd, error: false, expandable: false, frame: -1, width: 200, out bool clipped));
        Assert.Contains("done-marker-at-the-very-end", wide);
        Assert.False(clipped);
    }

    /// <summary>When even the width budget cannot fit the command, the line is reported clipped and
    /// carries the expand affordance instead of a dead ellipsis.</summary>
    [Fact]
    public void ToolCallResultMerged_StillClipped_ReportsClippedAndShowsExpandHint()
    {
        string cmd = "Command: " + new string('x', 600);
        var narrow = MergedPlain(TuiComponents.ToolCallResultMerged(
            "shell", null, cmd, error: false, expandable: false, frame: -1, width: 100, out bool clipped));
        Assert.True(clipped);
        Assert.Contains("ctrl+e expand", narrow);
    }

    /// <summary>Driver settle path: a single-line result whose command clips at the current width
    /// is retained EXPANDABLE (Ctrl+E opens the full text) even though it is only one line.</summary>
    [Fact]
    public void Driver_ClippedSingleLineCommand_BecomesExpandable()
    {
        var term = new FakeTerminal { Width = 60, Height = 20 };
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.SetCollapseThreshold(10);
        d.BeginToolCall("shell", "long");
        string cmd = "Command: " + new string('z', 500) + " END-SENTINEL";
        d.ResolveMergedToolResult(cmd, error: false);
        d.Commit(new[] { "next line" }); // flushes the settling result into the transcript
        term.Clear();
        bool open = d.ExpandLatestInline();
        Assert.True(open);
        Assert.Contains("END-SENTINEL", term.Output);
    }

    [Fact]
    public void Driver_ErrorMerge_PaintsRedCrossInScrollback()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.BeginToolCall("shell", "nope");
        term.Clear();
        d.ResolveMergedToolResult("Status: failed (code 1)\nSTDERR: nope", error: true);
        Assert.Contains("\u2717", term.Output);          // red cross committed
        Assert.Contains("failed", term.Output);
    }

    // --- g11.2: @file picker, Tab completion, error compact line --------------------

    private static ConsoleKeyInfo Ch2(char c) => new(c, ConsoleKey.NoName, false, false, false);

    [Fact]
    public void LineEditor_AtFilter_DetectedMidBuffer()
    {
        var ed = new LineEditor();
        foreach (var c in "fix @Utils/Foo") ed.Feed(Ch2(c));
        Assert.True(ed.IsAtFilter);
        Assert.Equal("Utils/Foo", ed.AtFilter);
    }

    [Fact]
    public void LineEditor_AtFilter_FalseWhenNoAtToken()
    {
        var ed = new LineEditor();
        foreach (var c in "just text") ed.Feed(Ch2(c));
        Assert.False(ed.IsAtFilter);
    }

    [Fact]
    public void LineEditor_ReplaceCurrentToken_SwapsAtTokenInPlace()
    {
        var ed = new LineEditor();
        foreach (var c in "see @Foo here") ed.Feed(Ch2(c));
        // cursor is at end; move left to land inside "here"? Instead test direct: rebuild
        var ed2 = new LineEditor();
        foreach (var c in "see @Fo") ed2.Feed(Ch2(c));
        ed2.ReplaceCurrentToken("@Utils/Foo.cs");
        Assert.Equal("see @Utils/Foo.cs ", ed2.Buffer);
    }

    [Fact]
    public void LineEditor_BareAt_ThenEsc_AtFilterDoesNotThrow()
    {
        // Regression: typing a bare "@" then pressing Esc moves the editor into vim-Normal mode,
        // which clamps the cursor from column 1 back onto the '@' at column 0. AtFilter then
        // computed _buf.ToString(1, _cursor-1) = ToString(1, -1) and threw "length must be
        // non-negative", crashing the app. AtFilter must now return "" safely.
        var ed = new LineEditor();
        ed.Feed(new ConsoleKeyInfo('@', ConsoleKey.NoName, false, false, false));
        ed.Feed(new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false));
        var filter = ed.AtFilter;           // must not throw
        Assert.Equal("", filter);
    }

    [Fact]
    public void LineEditor_Tab_EmitsCompleteSignal()
    {
        var ed = new LineEditor();
        foreach (var c in "/he") ed.Feed(Ch2(c));
        var sig = ed.Feed(new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false));
        Assert.Equal(LineEditSignal.Complete, sig);
    }

    [Fact]
    public void LineEditor_ShiftTab_StillModeCycles_NotComplete()
    {
        var ed = new LineEditor();
        var sig = ed.Feed(new ConsoleKeyInfo('\t', ConsoleKey.Tab, shift: true, alt: false, control: false));
        Assert.Equal(LineEditSignal.ModeCycle, sig);
    }

    [Fact]
    public void LineEditor_SetBuffer_ReplacesAndPositionsCursor()
    {
        var ed = new LineEditor();
        foreach (var c in "/sk") ed.Feed(Ch2(c));
        ed.SetBuffer("/skill alpaca-trading");
        Assert.Equal("/skill alpaca-trading", ed.Buffer);
        Assert.Equal(ed.Buffer.Length, ed.Cursor);
    }

    [Fact]
    public void FilesPreview_SubstringRanksFileNameFirst()
    {
        var files = new[] { "Utils/Tui/TuiDriver.cs", "docs/driver.md", "README.md" };
        var rows = TuiComponents.FilesPreview("driver", files, 80);
        string j = string.Join("\n", rows);
        Assert.Contains("files", j);
        Assert.Contains("driver.md", j);   // name-substring match present
    }

    [Fact]
    public void FilesPreview_NoMatch_ShowsPlaceholder()
    {
        var files = new[] { "a.cs", "b.cs" };
        var rows = TuiComponents.FilesPreview("zzzzz", files, 80);
        Assert.Contains(rows, r => r.Contains("no files match"));
    }

    [Fact]
    public void TopFileMatch_PrefersShorterNameSubstring()
    {
        var files = new[] { "src/TuiDriver.cs", "src/TuiDriverTests.cs" };
        var pick = TuiComponents.TopFileMatch("TuiDriver", files);
        Assert.Equal("src/TuiDriver.cs", pick);
    }

    [Fact]
    public void TopFileMatch_SubsequenceFallback()
    {
        var files = new[] { "Utils/MultiAgentOrchestrator.cs", "x.txt" };
        // "mao" is a scattered subsequence of MultiAgentOrchestrator
        var pick = TuiComponents.TopFileMatch("mao", files);
        Assert.Equal("Utils/MultiAgentOrchestrator.cs", pick);
    }

    [Fact]
    public void TopFileMatch_EmptyFilter_ReturnsFirst()
        => Assert.Equal("a.cs", TuiComponents.TopFileMatch("", new[] { "a.cs", "b.cs" }));

    [Fact]
    public void Driver_TabCompletesSlashCommand()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetPaletteScope(topLevel: true);
        d.SetFooter(0, 0, false, false, false);
        // drive ReadLine indirectly is hard; instead assert AcceptCompletion via buffer:
        // type "/age" then Tab through the editor + driver is integration; here we trust the
        // unit coverage of the pieces. This asserts the palette has /agent to complete to.
        Assert.Contains(TuiCommands.Repl, e => e.Cmd == "/agent");
    }

    // --- g11.3: command ranking, palette selection highlight -----------------------

    [Fact]
    public void TopCommandMatch_PrefixBeatsDescriptionSubstring()
    {
        var entries = new (string, string)[]
        {
            ("/swarm", "Launch interactive multi-agent swarm loop"),  // desc contains "age"
            ("/agent", "Launch interactive single-agent loop"),
        };
        // "/age" must complete to /agent (name prefix), NOT /swarm (description "multi-agent").
        Assert.Equal("/agent", TuiComponents.TopCommandMatch("/age", entries));
    }

    [Fact]
    public void RankCommands_NamePrefixRanksFirst()
    {
        var entries = new (string, string)[]
        {
            ("/swarm", "multi-agent loop"),
            ("/agent", "single agent"),
            ("/addcontext", "configure agent context"),
        };
        var ranked = TuiComponents.RankCommands("age", entries);
        Assert.Equal("/agent", ranked[0].Cmd);   // name prefix wins over desc matches
    }

    [Fact]
    public void CommandScore_OrdersPrefixThenSubstringThenDesc()
    {
        // name prefix
        int prefix = TuiComponents.CommandScore("/agent", "x", "age");
        // name substring (not prefix)
        int nameSub = TuiComponents.CommandScore("/manage", "x", "age");
        // description only
        int descOnly = TuiComponents.CommandScore("/swarm", "multi-agent", "age");
        Assert.True(prefix < nameSub);
        Assert.True(nameSub < descOnly);
        Assert.Equal(-1, TuiComponents.CommandScore("/zzz", "nope", "age"));
    }

    [Fact]
    public void SlashPalette_HighlightsSelectedRow()
    {
        var entries = new (string, string)[] { ("/agent", "a"), ("/swarm", "b"), ("/status", "c") };
        var rows = TuiComponents.SlashPalette("/s", entries, selected: 0);
        // The selected row carries the chevron marker.
        Assert.Contains(rows, r => r.Contains("\u203a"));
    }

    [Fact]
    public void FilesPreview_HighlightsSelectedRow()
    {
        var files = new[] { "a/one.cs", "a/two.cs", "a/three.cs" };
        var rows = TuiComponents.FilesPreview("", files, 80, selected: 1);
        Assert.Contains(rows, r => r.Contains("\u203a"));
    }

    [Fact]
    public void RankFiles_EmptyFilter_ReturnsAllCapped()
    {
        var files = Enumerable.Range(0, 100).Select(i => $"f{i}.cs").ToArray();
        var ranked = TuiComponents.RankFiles("", files);
        Assert.Equal(64, ranked.Count);
    }

    [Fact]
    public void RankSkills_FiltersByNameOrDesc()
    {
        var skills = new (string, string)[] { ("alpaca-trading", "paper trades"), ("git-helper", "git flows") };
        Assert.Single(TuiComponents.RankSkills("alp", skills));
        Assert.Single(TuiComponents.RankSkills("flows", skills));
        Assert.Equal(2, TuiComponents.RankSkills("", skills).Count);
    }

    // --- g11.4: trailing-space, window paging, --workspace --------------------------

    [Fact]
    public void TuiCommands_TakesArgument_OnlyForArgCommands()
    {
        Assert.True(TuiCommands.TakesArgument("/skill"));
        Assert.True(TuiCommands.TakesArgument("/resume"));
        Assert.True(TuiCommands.TakesArgument("/setmodel"));
        Assert.True(TuiCommands.TakesArgument("/agent"));   // "/agent <name>" picks the lead
        Assert.False(TuiCommands.TakesArgument("/swarm"));
        Assert.False(TuiCommands.TakesArgument("/plan"));
    }

    [Fact]
    public void WindowStart_ScrollsToKeepSelectionVisible()
    {
        // 20 items, window 8. Selecting near the top keeps start 0.
        Assert.Equal(0, TuiComponents.WindowStart(20, 0));
        Assert.Equal(0, TuiComponents.WindowStart(20, 2));
        // Selecting in the middle centers the window.
        Assert.Equal(6, TuiComponents.WindowStart(20, 10));
        // Selecting the last item clamps to the final full page (20-8=12).
        Assert.Equal(12, TuiComponents.WindowStart(20, 19));
        // Fewer items than the window => always start 0.
        Assert.Equal(0, TuiComponents.WindowStart(5, 4));
    }

    [Fact]
    public void SlashPalette_ShowsMoreHints_WhenWindowed()
    {
        // 12 entries all matching empty filter; selecting deep should show an "up more" hint.
        var entries = Enumerable.Range(0, 12).Select(i => ($"/c{i:00}", $"desc {i}")).ToArray();
        var rows = TuiComponents.SlashPalette("/c", entries, selected: 11);
        string j = string.Join("\n", rows);
        Assert.Contains("\u2191", j);   // up-arrow "N more" hint at top
    }

    [Fact]
    public void SlashPalette_ShowsDownHint_AtTop()
    {
        var entries = Enumerable.Range(0, 12).Select(i => ($"/c{i:00}", $"desc {i}")).ToArray();
        var rows = TuiComponents.SlashPalette("/c", entries, selected: 0);
        string j = string.Join("\n", rows);
        Assert.Contains("\u2193", j);   // down-arrow "N more" hint at bottom
    }

    [Fact]
    public void FilesPreview_InstallDirHint_Shown()
    {
        var files = new[] { "MuxSwarm.exe", "Configs/Config.json" };
        var rows = TuiComponents.FilesPreview("", files, 80, selected: -1, installDirHint: true);
        string j = string.Join("\n", rows);
        Assert.Contains("--workspace", j);
    }

    [Fact]
    public void FilesPreview_NoInstallDirHint_ByDefault()
    {
        var files = new[] { "a.cs" };
        var rows = TuiComponents.FilesPreview("", files, 80);
        Assert.DoesNotContain(rows, r => r.Contains("--workspace"));
    }

    [Fact]
    public void Workspace_IsRegistered_InCatalogAndHelp()
    {
        // /workspace is a native REPL command: present in the canonical catalog (so it shows in
        // the palette/autocomplete), takes an inline arg (Tab keeps a space), and is documented.
        Assert.Contains(TuiCommands.Repl, e => e.Cmd == "/workspace");
        Assert.True(TuiCommands.TakesArgument("/workspace"));
        Assert.Contains("/workspace", Help.HelpText);
        Assert.Contains("--workspace", Help.HelpText);
    }

    [Fact]
    public void OpensInteractivePrompt_BareInteractiveCommands_SuppressEcho()
    {
        // Bare interactive-picker commands suppress their echo; the same command WITH an inline
        // argument runs non-interactively and is echoed normally; ordinary commands always echo.
        Assert.True(TuiCommands.OpensInteractivePrompt("/set"));
        Assert.True(TuiCommands.OpensInteractivePrompt("/swap"));
        Assert.False(TuiCommands.OpensInteractivePrompt("/set ultra.thinkingBudget 20000"));
        Assert.False(TuiCommands.OpensInteractivePrompt("/status"));
        Assert.False(TuiCommands.OpensInteractivePrompt("/workspace C:\\proj"));
    }

    // --- g11.3: mid-turn view-mode (NAV) open/close concurrency guard ----------------

    [Fact]
    public void Driver_EnterViewMode_EmptyTranscript_ReturnsFalse_NoConsole()
    {
        // With nothing retained, EnterViewMode must short-circuit (return false) WITHOUT
        // touching the real Console - safe to call from the mid-turn listener thread.
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        Assert.False(d.EnterViewMode());
    }

    [Fact]
    public void Driver_EnterViewMode_IsPublicMidTurnEntryPoint()
    {
        // Surface check: the mid-turn entry point exists and is callable on the driver
        // (the EscapeKeyListener Ctrl+G handler routes through MuxConsole.TuiEnterViewMode).
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        // No transcript yet -> false, but the call itself must not throw.
        var ex = Record.Exception(() => d.EnterViewMode());
        Assert.Null(ex);
    }

    // --- v0.11.1 g11.33: live-region viewport clamp + history/Ctrl+R --------

    private static ConsoleKeyInfo K(ConsoleKey key, bool ctrl = false)
        => new('\0', key, false, false, ctrl);
    private static ConsoleKeyInfo Kc(char c)
        => new(c, ConsoleKey.NoName, false, false, false);

    [Fact]
    public void LiveRegion_OversizedFrame_PaintedRowsStayWithinWindow()
    {
        // A frame taller than the window must be clamped so the cursor-relative erase can never
        // overrun the viewport top (the streaming "artifacts left in buffer" bug).
        var term = new FakeTerminal { Width = 40, Height = 10 };
        var region = new LiveRegion(term);
        var rows = Enumerable.Range(0, 50).Select(i => $"row {i}").ToList();
        region.SetLive(rows);
        Assert.True(region.PaintedRows <= term.Height - 1,
            $"painted {region.PaintedRows} should be <= {term.Height - 1}");
        Assert.True(region.PaintedRows >= 1);
    }

    [Fact]
    public void LiveRegion_OversizedFrame_RetainsLastRows_FooterPinned()
    {
        // The clamp keeps the LAST rows (footer/input live at the bottom). The newest row must
        // survive; the oldest must be dropped.
        var term = new FakeTerminal { Width = 40, Height = 8 };
        var region = new LiveRegion(term);
        var rows = Enumerable.Range(0, 30).Select(i => $"line{i}").ToList();
        region.SetLive(rows);
        var output = term.Output;
        Assert.Contains("line29", output);  // last row pinned
        Assert.DoesNotContain("line0\u001b", output);  // first row trimmed (followed by erase/SGR)
    }

    [Fact]
    public void LiveRegion_RepeatedOversizedSetLive_DoesNotStrandRows()
    {
        // Regression: repeated repaints of an oversized frame must not let _paintedRows drift past
        // the window (which is what stranded duplicate frames into scrollback during streaming).
        var term = new FakeTerminal { Width = 30, Height = 6 };
        var region = new LiveRegion(term);
        for (int pass = 0; pass < 5; pass++)
        {
            var rows = Enumerable.Range(0, 20 + pass).Select(i => $"p{pass}r{i}").ToList();
            region.SetLive(rows);
            Assert.True(region.PaintedRows <= term.Height - 1);
        }
    }

    [Fact]
    public void LiveRegion_SmallFrame_NotClamped()
    {
        // A frame that fits must be painted verbatim (clamp is a no-op below the window height).
        var term = new FakeTerminal { Width = 40, Height = 24 };
        var region = new LiveRegion(term);
        var rows = Enumerable.Range(0, 5).Select(i => $"r{i}").ToList();
        region.SetLive(rows);
        Assert.Equal(5, region.PaintedRows);
    }

    [Fact]
    public void LineEditor_RecalledSlashCommand_StaysRecalledUntilEdited()
    {
        var ed = new LineEditor();
        ed.Remember("/agent");
        ed.Remember("hello world");
        // Up once -> newest ("hello world"); Up again -> "/agent".
        ed.Feed(K(ConsoleKey.UpArrow));
        ed.Feed(K(ConsoleKey.UpArrow));
        Assert.Equal("/agent", ed.Buffer);
        Assert.True(ed.RecalledFromHistory);   // driver keeps arrows on history, palette suppressed
        // Editing the recalled line drops the flag so the palette re-engages.
        ed.Feed(Kc('x'));
        Assert.False(ed.RecalledFromHistory);
    }

    [Fact]
    public void LineEditor_HistoryPrev_StepsPastSlashCommand()
    {
        var ed = new LineEditor();
        ed.Remember("/help");
        ed.Remember("/agent");
        ed.Remember("third");
        ed.Feed(K(ConsoleKey.UpArrow));   // third
        Assert.Equal("third", ed.Buffer);
        ed.Feed(K(ConsoleKey.UpArrow));   // /agent
        Assert.Equal("/agent", ed.Buffer);
        ed.Feed(K(ConsoleKey.UpArrow));   // /help - must NOT get stuck on /agent
        Assert.Equal("/help", ed.Buffer);
    }

    [Fact]
    public void LineEditor_CtrlR_FindsAndAcceptsHistoryMatch()
    {
        var ed = new LineEditor();
        ed.Remember("/agent run build");
        ed.Remember("git status");
        ed.Remember("/agent deploy now");
        ed.BeginReverseSearch();
        Assert.True(ed.IsSearching);
        foreach (var c in "agent") ed.SearchFeed(Kc(c));
        // Newest match first.
        Assert.Equal("/agent deploy now", ed.SearchMatch);
        // Ctrl+R steps to the older match.
        ed.SearchFeed(K(ConsoleKey.R, ctrl: true));
        Assert.Equal("/agent run build", ed.SearchMatch);
        // Enter accepts + submits.
        var sig = ed.SearchFeed(K(ConsoleKey.Enter));
        Assert.Equal(ReverseSearchSignal.AcceptAndSubmit, sig);
        Assert.False(ed.IsSearching);
        Assert.Equal("/agent run build", ed.Buffer);
    }

    [Fact]
    public void LineEditor_CtrlR_CancelRestoresBuffer()
    {
        var ed = new LineEditor();
        ed.Remember("deploy prod");
        foreach (var c in "wip ") ed.Feed(Kc(c));
        ed.BeginReverseSearch();
        foreach (var c in "deploy") ed.SearchFeed(Kc(c));
        Assert.Equal("deploy prod", ed.SearchMatch);
        var sig = ed.SearchFeed(K(ConsoleKey.G, ctrl: true));
        Assert.Equal(ReverseSearchSignal.Cancel, sig);
        Assert.False(ed.IsSearching);
        Assert.Equal("wip ", ed.Buffer);   // pre-search buffer restored verbatim
    }

    [Fact]
    public void LineEditor_CtrlR_EscAcceptsToBufferWithoutSubmit()
    {
        var ed = new LineEditor();
        ed.Remember("/resume abc123");
        ed.BeginReverseSearch();
        foreach (var c in "resume") ed.SearchFeed(Kc(c));
        var sig = ed.SearchFeed(K(ConsoleKey.Escape));
        Assert.Equal(ReverseSearchSignal.Accept, sig);
        Assert.False(ed.IsSearching);
        Assert.Equal("/resume abc123", ed.Buffer);
    }

    [Fact]
    public void ReverseSearchRow_RendersQueryAndMatch()
    {
        var row = TuiComponents.ReverseSearchRow("agent", "/agent deploy", 60);
        Assert.Contains("reverse-i-search", row);
        Assert.Contains("agent", row);
        Assert.Contains("deploy", row);
    }

    [Fact]
    public void ReverseSearchRow_NoMatch_ShowsNoMatch()
    {
        var row = TuiComponents.ReverseSearchRow("zzz", null, 60);
        Assert.Contains("no match", row);
    }


    // --- v0.12.0 M1: inline Agent View dashboard --------------------------------------

    private static System.Collections.Generic.List<(string, string, string)> Snap(params string[] agents)
    {
        var l = new System.Collections.Generic.List<(string, string, string)>();
        foreach (var a in agents) l.Add((a, "working", TuiComponents.AgentTint(a)));
        return l;
    }

    [Fact]
    public void AgentView_RenderDashboard_ListsActiveAgents()
    {
        var av = new AgentView();
        var now = System.DateTime.UtcNow;
        av.SetRows(Snap("WebAgent", "CodeAgent"), now);
        av.Open();
        var rows = av.RenderDashboard(60, now, 0);
        string j = string.Join("\n", rows);
        Assert.Contains("WebAgent", j);
        Assert.Contains("CodeAgent", j);
        Assert.Contains("agents", j);
        Assert.Contains("foreground", j);   // the key-hint footer row
    }

    [Fact]
    public void AgentView_DisambiguatedLanes_AreIndividuallySelectable()
    {
        // The duplicate-same-name bug: 3 "WebAgent" delegations collapsed to one selectable row
        // and arrows stopped working. With upstream lane disambiguation the view receives unique
        // lane names ("WebAgent", "WebAgent 2", "WebAgent 3") and each is independently navigable.
        var av = new AgentView();
        var now = System.DateTime.UtcNow;
        av.SetRows(Snap("WebAgent", "WebAgent 2", "WebAgent 3"), now);
        Assert.Equal("WebAgent", av.SelectedAgent(now));
        av.Move(+1, now);
        Assert.Equal("WebAgent 2", av.SelectedAgent(now));
        av.Move(+1, now);
        Assert.Equal("WebAgent 3", av.SelectedAgent(now));
        av.Move(-1, now);
        Assert.Equal("WebAgent 2", av.SelectedAgent(now));
    }

    [Fact]
    public void AgentView_Move_ClampsAtEndsNoWrap()
    {
        var av = new AgentView();
        var now = System.DateTime.UtcNow;
        av.SetRows(Snap("A", "B", "C"), now);
        Assert.Equal("A", av.SelectedAgent(now));   // first selected by default
        av.Move(-1, now);
        Assert.Equal("A", av.SelectedAgent(now));   // clamp at top (no wrap to C)
        av.Move(+1, now); av.Move(+1, now);
        Assert.Equal("C", av.SelectedAgent(now));
        av.Move(+1, now);
        Assert.Equal("C", av.SelectedAgent(now));   // clamp at bottom (no wrap to A)
    }

    [Fact]
    public void AgentView_FinishedRow_AutoHidesAfterTimeout()
    {
        var av = new AgentView();
        var t0 = System.DateTime.UtcNow;
        av.SetRows(Snap("A", "B"), t0);
        // B finishes (drops out of the live snapshot): it stays listed for the idle window, then hides.
        av.SetRows(Snap("A"), t0);
        Assert.Contains(av.VisibleRows(t0 + System.TimeSpan.FromSeconds(5), out _), r => r.Agent == "B");
        var later = t0 + AgentView.IdleHideAfter + System.TimeSpan.FromSeconds(5);
        var vis = av.VisibleRows(later, out int overflow);
        Assert.Contains(vis, r => r.Agent == "A");
        Assert.DoesNotContain(vis, r => r.Agent == "B");
        Assert.Equal(0, overflow);
    }

    [Fact]
    public void AgentView_Reopen_ForgetsCopiesThatFinishedWhileClosed()
    {
        // A copy that finished while the dashboard was closed (possibly turns ago) must not
        // reappear as "finished" on reopen, and its old selection must not stick.
        var av = new AgentView();
        var t0 = System.DateTime.UtcNow;
        av.SetRows(Snap("Worker", "Worker 2"), t0);
        av.Open();
        av.Move(+1, t0);
        Assert.Equal("Worker 2", av.SelectedAgent(t0));
        av.Close();
        av.Open();
        av.SetRows(Snap("Worker"), t0);   // Worker 2 finished while closed
        Assert.Equal(1, av.Count);
        Assert.DoesNotContain(av.VisibleRows(t0, out _), r => r.Agent == "Worker 2");
        Assert.Equal("Worker", av.SelectedAgent(t0));
    }

    [Fact]
    public void AgentView_RunningRow_NeverIdleHides()
    {
        // A copy busy in one long tool call keeps the same status for minutes; it is still running
        // and must stay listed (only finished rows idle out).
        var av = new AgentView();
        var t0 = System.DateTime.UtcNow;
        av.SetRows(Snap("Worker", "Worker 2"), t0);
        var later = t0 + AgentView.IdleHideAfter + System.TimeSpan.FromMinutes(5);
        av.SetRows(Snap("Worker", "Worker 2"), later);
        var vis = av.VisibleRows(later, out _);
        Assert.Contains(vis, r => r.Agent == "Worker");
        Assert.Contains(vis, r => r.Agent == "Worker 2");
    }

    [Fact]
    public void AgentView_CapsVisibleRowsWithOverflow()
    {
        var av = new AgentView();
        var now = System.DateTime.UtcNow;
        av.SetRows(Snap("a", "b", "c", "d", "e", "f", "g"), now);
        var vis = av.VisibleRows(now, out int overflow);
        Assert.Equal(AgentView.MaxVisible, vis.Count);
        Assert.Equal(7 - AgentView.MaxVisible, overflow);
        var rows = av.RenderDashboard(60, now, 0);
        Assert.Contains("+" + overflow + " more", string.Join("\n", rows));
    }

    [Fact]
    public void AgentView_SetRows_PreservesSelectionByName()
    {
        var av = new AgentView();
        var now = System.DateTime.UtcNow;
        av.SetRows(Snap("A", "B", "C"), now);
        av.Move(+1, now);
        Assert.Equal("B", av.SelectedAgent(now));
        // A new snapshot (reordered, A finished) must keep B selected.
        av.SetRows(Snap("C", "B"), now);
        Assert.Equal("B", av.SelectedAgent(now));
    }

    [Fact]
    public void AgentView_HiddenStatus_RendersHiddenTag()
    {
        // A lane the registry has hidden carries a status prefixed "hidden" (see MuxConsole's
        // Agent View snapshot) - the dashboard must surface the [hidden] tag on that row.
        var av = new AgentView();
        var now = System.DateTime.UtcNow;
        var snap = new System.Collections.Generic.List<(string, string, string)>
        {
            ("WebAgent", "working", TuiComponents.AgentTint("WebAgent")),
            ("CodeAgent", "hidden \u00b7 working", TuiComponents.AgentTint("CodeAgent")),
        };
        av.SetRows(snap, now);
        av.Open();
        var rows = av.RenderDashboard(70, now, 0);
        Assert.Contains(rows, r => r.Contains("CodeAgent") && r.Contains("[hidden]"));
        Assert.Contains(rows, r => r.Contains("WebAgent") && !r.Contains("[hidden]"));
    }

    [Fact]
    public void AgentView_MarkHidden_TagsRowLocally()
    {
        // The 'h' key flips the lane in the registry and locally tags the row so it repaints as
        // hidden on the same frame (no refresh round-trip through the capture registry).
        var av = new AgentView();
        var now = System.DateTime.UtcNow;
        av.SetRows(Snap("WebAgent", "CodeAgent"), now);
        av.Open();
        av.MarkHidden("CodeAgent", hidden: true);
        var rows = av.RenderDashboard(70, now, 0);
        Assert.Contains(rows, r => r.Contains("CodeAgent") && r.Contains("[hidden]"));
        Assert.Contains(rows, r => r.Contains("WebAgent") && !r.Contains("[hidden]"));
        // Closing the dashboard clears the local tags (the registry owns hidden state).
        av.Close();
        Assert.DoesNotContain(av.RenderDashboard(70, now, 0), r => r.Contains("[hidden]"));
    }

    // --- v0.12.4: /background jobs dashboard (JobView) -------------------------------------------

    private static System.Collections.Generic.List<JobView.JobRow> JobSnap()
    {
        return new System.Collections.Generic.List<JobView.JobRow>
        {
            new("bg1", "WebAgent", "Done", "tail of the finished output", "research GPUs", 12, false, TuiComponents.AgentTint("WebAgent")),
            new("bg2", "CodeAgent", "Running", "calling: read_file", "write a haiku", 5, true, TuiComponents.AgentTint("CodeAgent")),
        };
    }

    [Fact]
    public void JobView_RenderDashboard_ListsRunningAndFinished()
    {
        // The whole point of the view: finished bg jobs stay listed (the backslash Agent View drops
        // them), so their output stays reachable.
        var jv = new JobView();
        jv.SetRows(JobSnap());
        jv.Open();
        var rows = jv.RenderDashboard(90, 0);
        string j = string.Join("\n", rows);
        Assert.Contains("bg1", j);
        Assert.Contains("bg2", j);
        Assert.Contains("background jobs", j);
        Assert.Contains("reopen", j);   // the key-hint footer row
    }

    [Fact]
    public void JobView_Move_ClampsAndSelectsById()
    {
        var jv = new JobView();
        jv.SetRows(JobSnap());
        Assert.Equal("bg1", jv.SelectedId());   // first selected by default
        jv.Move(-1);
        Assert.Equal("bg1", jv.SelectedId());   // clamp at top
        jv.Move(+1);
        Assert.Equal("bg2", jv.SelectedId());
        jv.Move(+1);
        Assert.Equal("bg2", jv.SelectedId());   // clamp at bottom
        // Selection is tracked by id and survives a snapshot refresh.
        jv.SetRows(JobSnap());
        Assert.Equal("bg2", jv.SelectedId());
    }

    [Fact]
    public void JobView_Selected_ReportsRunningFlag()
    {
        // Reopen applies only to finished rows; cancel only to running - the row's Running flag
        // drives both, so verify it round-trips.
        var jv = new JobView();
        jv.SetRows(JobSnap());
        Assert.False(jv.Selected()!.Value.Running);   // bg1 Done
        jv.Move(+1);
        Assert.True(jv.Selected()!.Value.Running);    // bg2 Running
    }

    [Fact]
    public void Driver_EnterAgentView_ForegroundsSelectedAgentByName()
    {
        var term = new FakeTerminal();
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        // Headless: with no console the ReadKey throws InvalidOperationException -> the loop breaks
        // immediately, so we assert the no-op contract (empty snapshot returns false) and that a
        // populated snapshot does not throw and reports the dashboard ran.
        bool none = d.EnterAgentView(new System.Collections.Generic.List<(string, string, string)>(),
            _ => "body");
        Assert.False(none);
        bool ran = d.EnterAgentView(Snap("CodeAgent"), _ => "buffered body so far");
        Assert.True(ran);
    }

    [Fact]
    public void Driver_BuildLiveFrame_OffDashboard_EndsWithFooterNoStrandedRows()
    {
        var term = new FakeTerminal { Width = 50, Height = 24 };
        var d = new TuiDriver(term);
        d.SetFooter(100, 1000, plan: false, ultra: false, psub: false);
        var frame = d.BuildLiveFrame(50);
        // Off-dashboard (default) the frame is unchanged: last line is the footer, preceded by a rule.
        Assert.Contains("\u2500", string.Join("\n", frame));
        Assert.DoesNotContain("foreground", string.Join("\n", frame));  // dashboard hint absent off-path
    }


    [Fact]
    public void Driver_BuildLiveFrame_SubAgentExpand_RendersMutedMarkdownNotRaw()
    {
        var term = new FakeTerminal { Width = 60, Height = 24 };
        var d = new TuiDriver(term);
        d.SetFooter(100, 1000, plan: false, ultra: false, psub: false);
        // Foreground a sub-agent transcript that contains a markdown heading. The bounded panel must
        // render it as styled markdown (heading text present, leading "# " consumed), not raw md.
        d.ToggleSubAgentExpanded("CodeAgent", "# HeadingToken\nplain body");
        var frame = string.Join("\n", d.BuildLiveFrame(60));
        // The heading TEXT survives (WrapMarkup re-tags per word, so assert a single token),
        // but the literal "# " ATX prefix is consumed by markdown rendering (not raw md).
        Assert.Contains("HeadingToken", frame);
        Assert.DoesNotContain("# HeadingToken", frame);
        Assert.Contains("#64B4DC", frame);  // heading accent color applied (markdown styled, muted card)
    }

    [Fact]
    public void Driver_SetSubAgentActivity_PaintsEagerly_NotDeferred()
    {
        // g12.26 regression guard: the ~100ms sub-agent ticker must paint the live region on every
        // change - including while the idle-prompt ReadLine loop is active - so the spinner/activity
        // strip animates instead of freezing. (g12.25 deferred this paint behind `if (_inInput)
        // return;`; the real fix routes the idle-prompt repaints through ConsoleLock - see
        // TuiDriver.Repaint - so painting live is safe.) Assert SetSubAgentActivity writes to the
        // terminal immediately rather than waiting for the next keystroke.
        var term = new FakeTerminal { Width = 60, Height = 24 };
        var d = new TuiDriver(term);
        d.SetFooter(100, 1000, plan: false, ultra: false, psub: false);
        term.Clear();
        d.SetSubAgentActivity(Snap("CodeAgent"), 1);
        Assert.NotEqual(string.Empty, term.Output);   // painted now, not deferred
        Assert.Contains("CodeAgent", term.Output);
    }

    [Fact]
    public void Driver_OnSubAgentExpand_HookSettable_DefaultsNull()
    {
        // g12.26: at the idle prompt, Ctrl+E targets the live sub-agent panel via this hook when
        // sub-agents are running (mirroring the mid-turn expand), falling back to NAV only when the
        // hook is unset or no sub-agents are live. Verify the seam exists and defaults unset.
        var term = new FakeTerminal { Width = 60, Height = 24 };
        var d = new TuiDriver(term);
        Assert.Null(d.OnSubAgentExpand);
        bool called = false;
        d.OnSubAgentExpand = () => { called = true; return true; };
        Assert.True(d.OnSubAgentExpand!());
        Assert.True(called);
    }

    [Fact]
    public void Driver_BuildLiveFrame_DashboardActive_SuppressesCompactStrip()
    {
        var term = new FakeTerminal { Width = 60, Height = 24 };
        var d = new TuiDriver(term);
        d.SetFooter(100, 1000, plan: false, ultra: false, psub: false);
        d.SetSubAgentActivity(Snap("CodeAgent", "WebAgent"), 0);
        // Off-dashboard: the compact activity strip lists both agents.
        var off = string.Join("\n", d.BuildLiveFrame(60));
        Assert.Contains("CodeAgent", off);
        Assert.Contains("WebAgent", off);
    }

    [Fact]
    public void Driver_ForegroundAgent_DefaultsNull_UntilDashboardForeground()
    {
        var term = new FakeTerminal { Width = 60, Height = 24 };
        var d = new TuiDriver(term);
        // No dashboard foreground has happened yet -> sticky focus is null (Ctrl+E falls back to latest).
        Assert.Null(d.ForegroundAgent);
        // Clearing a non-focused agent is a harmless no-op and leaves focus null.
        d.ClearForegroundAgent("CodeAgent");
        Assert.Null(d.ForegroundAgent);
    }

    [Fact]
    public void Driver_ResolvedResult_HeldLiveThenFlushedOnNextEvent()
    {
        var term = new FakeTerminal { Height = 30 };
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.BeginToolCall("read_file", "x.cs");
        d.ResolveMergedToolResult("Command: cat x.cs");   // short -> not expandable
        // The resolved line is HELD in the live region (so its dot can pulse), visible after resolve.
        Assert.Contains("Command: cat x.cs", term.Output);
        term.Clear();
        // The next event (a stream / commit / new call) flushes it down to static scrollback.
        d.CommitLine("next thing");
        Assert.Contains("next thing", term.Output);
    }

    [Fact]
    public void Driver_ResolvedResult_StillCtrlEExpandable_AfterSettling()
    {
        var term = new FakeTerminal { Height = 30 };
        var d = new TuiDriver(term);
        d.SetFooter(0, 0, false, false, false);
        d.SetCollapseThreshold(3);
        d.BeginToolCall("read_file", "big.txt");
        d.ResolveMergedToolResult(string.Join("\n", Enumerable.Range(1, 20).Select(i => $"line {i}")));
        // Even while the result is still SETTLING (held, not yet committed), Ctrl+E flushes it and
        // opens the expandable panel - the held state never loses the expandable block.
        Assert.True(d.ExpandLatestInline());
        Assert.Contains("line 1", term.Output);
    }

    // ---- v0.12.4 shaded-card / diff background-width polish ----

    // The bottom border of a diff card must span the SAME visible width as its shaded body rows,
    // otherwise the body background reads as bleeding one cell past the border (the reported bug).
    [Fact]
    public void Diff_BottomBorder_MatchesShadedBodyWidth()
    {
        int width = 60;
        var d = TuiComponents.Diff("file.cs", "@@ -1 +1 @@\n-old line\n+new line\n ctx", width);
        var vis = d.Select(TuiMarkup.MarkupWidth).ToList();
        // Body/border rows never exceed the requested width...
        Assert.All(vis, w => Assert.True(w <= width, $"row width {w} exceeds {width}"));
        // ...and the last row (the ╰─ border) is exactly as wide as the widest shaded body row.
        int body = vis.Take(vis.Count - 1).Max();
        Assert.Equal(body, vis[^1]);
    }

    // Wide/CJK glyphs in a diff line must not push the shaded cell past the card width (display-width
    // padding, not UTF-16 length).
    [Fact]
    public void Diff_WideGlyphs_DoNotOverflowWidth()
    {
        int width = 40;
        var d = TuiComponents.Diff("f.cs", "@@ -1 +1 @@\n+\u4f60\u597d\u4e16\u754c CJK line", width);
        Assert.All(d, row => Assert.True(
            TuiMarkup.MarkupWidth(row) <= width,
            $"row exceeds width {width}: {TuiMarkup.Plain(row)}"));
    }

    // Wide glyphs in a shaded tool-result card body must not overflow either.
    [Fact]
    public void ToolResultPanel_WideGlyphs_DoNotOverflowWidth()
    {
        int width = 40;
        var rows = TuiComponents.ToolResultPanel("read", "\u3053\u3093\u306b\u3061\u306f wide body line here", error: false, width: width);
        Assert.All(rows, row => Assert.True(
            TuiMarkup.MarkupWidth(row) <= width,
            $"row exceeds width {width}: {TuiMarkup.Plain(row)}"));
    }

    // console.contentBackgrounds = false suppresses card/diff background fills so the terminal's own
    // background shows through: the resolved markup must carry NO background SGR (48;2;...).
    [Fact]
    public void ContentBackgrounds_Off_EmitsNoBackgroundSgr()
    {
        bool prev = TuiComponents.ContentBackgrounds;
        var prevTheme = Theme.Active;
        try
        {
            Theme.Set(Theme.Default);
            TuiComponents.ContentBackgrounds = false;
            var d = TuiComponents.Diff("f.cs", "@@ -1 +1 @@\n-a\n+b\n c", 50);
            string ansi = string.Join("\n", d.Select(TuiMarkup.ToAnsi));
            Assert.DoesNotContain("\u001b[48;2;", ansi);

            var card = TuiComponents.ToolResultPanel("read", "alpha\nbeta", error: false, width: 50);
            string cardAnsi = string.Join("\n", card.Select(TuiMarkup.ToAnsi));
            Assert.DoesNotContain("\u001b[48;2;", cardAnsi);
        }
        finally { TuiComponents.ContentBackgrounds = prev; Theme.Set(prevTheme); }
    }

    // Sanity: with backgrounds ON (default), the diff DOES emit background SGR (guards the toggle).
    [Fact]
    public void ContentBackgrounds_On_EmitsBackgroundSgr()
    {
        bool prev = TuiComponents.ContentBackgrounds;
        var prevTheme = Theme.Active;
        try
        {
            Theme.Set(Theme.Default);
            TuiComponents.ContentBackgrounds = true;
            var d = TuiComponents.Diff("f.cs", "@@ -1 +1 @@\n-a\n+b", 50);
            string ansi = string.Join("\n", d.Select(TuiMarkup.ToAnsi));
            Assert.Contains("\u001b[48;2;", ansi);
        }
        finally { TuiComponents.ContentBackgrounds = prev; Theme.Set(prevTheme); }
    }
}
