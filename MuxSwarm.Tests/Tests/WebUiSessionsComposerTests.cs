using MuxSwarm.Engine;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>/api/status effort field + web UI sessions rail / composer chips (static guards).</summary>
public class WebUiSessionsComposerTests
{
    private static readonly string Html = File.ReadAllText(Path.Combine(RepoRoot(), "Runtime", "mux-web-app", "index.html"));

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    [Fact]
    public void SetTuiEffort_RecordsTheLiveLabel_WithoutATuiDriver()
    {
        try
        {
            MuxConsole.SetTuiEffort("high");
            Assert.Equal("high", MuxConsole.CurrentEffort);
            MuxConsole.SetTuiEffort(null);
            Assert.Null(MuxConsole.CurrentEffort);
        }
        finally { MuxConsole.SetTuiEffort(null); }
    }

    [Fact]
    public void Composer_UsesExistingCommands_ForEffortAndCompaction()
    {
        Assert.Contains("send('/effort ' + l[0])", Html);
        Assert.Contains("send('/compact')", Html);
        Assert.Contains("send('/resume ' + n)", Html);
    }

    [Fact]
    public void RailClick_Views_ResumeIsExplicit_AndTheLegacyTabIsGone()
    {
        Assert.Contains("b.addEventListener('click', function(){ view(s.n, s.title);", Html);
        Assert.Contains("b.addEventListener('dblclick', function(){ resume(s.n); });", Html);
        Assert.DoesNotContain("data-tab=\"sessions\"", Html);
        Assert.DoesNotContain("function loadSessionsView", Html);
    }

    [Fact]
    public void Viewer_StacksItsHeaderOnPhones()
    {
        // Side by side, four buttons left the title 80px at 390px and the header was 434px tall.
        Assert.Contains(".mux-sv-head { position: relative; flex-direction: column; align-items: stretch;", Html);
        Assert.Contains("-webkit-line-clamp: 2; line-clamp: 2;", Html);
        Assert.Contains(".mux-sv-acts [data-act=\"close\"] { position: absolute;", Html);
        Assert.Contains("sv.querySelector('.t').addEventListener('click', function(){ this.classList.toggle('full'); });", Html);
    }

    [Fact]
    public void Rail_ListsSavedSessionsOnly()
    {
        // The generic folder listing showed browser profiles / tool output as sessions.
        Assert.Contains("fetch(apiUrl('/api/sessions')).then(", Html);
        Assert.DoesNotContain("fetch('/api/list/sessions')", Html);
    }

    [Fact]
    public void Resume_RedrawsTheSavedConversation()
    {
        Assert.Contains("if (c === '/resume' && w[1]) { current = w[1]; render(); replay(w[1]); }", Html);
        Assert.Contains("'Resumed \\u00b7 earlier conversation above'", Html);
    }

    [Fact]
    public void Resume_RedrawsOncePerPage_NotOnEverySocketReconnect()
    {
        // The server re-sends its recent broadcast lines (incl. the /resume echo) to every new socket.
        int a = Html.IndexOf("function replay(n){", StringComparison.Ordinal);
        int b = Html.IndexOf("sessionJson(n)", a, StringComparison.Ordinal);
        Assert.True(a > 0 && b > a);
        Assert.Contains(".mux-replay[data-session=\"' + CSS.escape(n) + '\"]')) return;", Html[a..b]);
    }

    [Fact]
    public void Resume_OnlyForSessionsTheEngineCanResume()
    {
        // /api/sessions lists every saved session, but /resume only accepts single-agent ones (the `resumable`
        // flag uses the engine's own rule). The rail must not send /resume for others, and an echoed /resume
        // (rail or typed) must not draw saved history + the "Resumed" divider unless the session is resumable.
        Assert.Contains("fetch(apiUrl('/api/sessions/' + encodeURIComponent(n)))", Html);
        Assert.Contains("return !!(d && d.resumable);", Html);
        int r = Html.IndexOf("function resume(n){", StringComparison.Ordinal);
        Assert.True(r > 0);
        Assert.Contains("resumable(n).then(function(ok){", Html[r..Html.IndexOf("sv.addEventListener('click'", r, StringComparison.Ordinal)]);
        int a = Html.IndexOf("function replay(n){", StringComparison.Ordinal);
        var replay = Html[a..Html.IndexOf("// ── Composer: effort chip", a, StringComparison.Ordinal)];
        Assert.Contains("Promise.all([resumable(n), sessionJson(n)])", replay);
        Assert.True(replay.IndexOf("if (!ok || !msgs.length) { box.remove(); return; }", StringComparison.Ordinal) < replay.IndexOf("Resumed \\u00b7", StringComparison.Ordinal));
    }

    [Fact]
    public void Composer_Collapses_AndComesBackForQuestions()
    {
        Assert.Contains("document.body.classList.toggle('mux-composer-collapsed', cst.collapsed);", Html);
        Assert.Contains("e.detail.type === 'prompt' && cst.collapsed) setCollapsed(false, true);", Html);
        Assert.Contains("@media (prefers-reduced-motion: reduce)", Html);
    }

    [Fact]
    public void SessionActions_SendExistingCommands_AndConfirmWipe()
    {
        // The list is user-configurable (WebUiComposerActionsTests); /wipe still confirms when chosen.
        Assert.Contains("var CONFIRM = { '/wipe': 'Wipe the current session context? The conversation so far is dropped.' };", Html);
        Assert.Contains("if (CONFIRM[cmd] && !window.confirm(CONFIRM[cmd])) return;", Html);
    }

    [Fact]
    public void Rail_IsResizable_WithPinsAndCurrentSession()
    {
        Assert.Contains("Math.max(220, Math.min(520,", Html);
        Assert.Contains("function togglePin(n)", Html);
        Assert.Contains("if (c === '/resume' && w[1]) { current = w[1]; render();", Html);
    }
}
