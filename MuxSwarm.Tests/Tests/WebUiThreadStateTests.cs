using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Threads at a glance: the ring plus a small-caps state word (so a state never relies on colour) on thread rows and
/// the live session row, and a header strip inside a thread view (name, agent, state; double-click renames).
/// </summary>
public class WebUiThreadStateTests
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
    public void ThreadRows_CarryAStateWord_NotOnlyAColour()
    {
        Assert.Contains("var WORD = { ask: 'needs you', err: 'error', off: 'stopped' };", Html);
        Assert.Contains("function wordHtml(st){ return WORD[st] ? '<span class=\"mux-state-word\" data-state=\"' + window.escHtml(st) + '\">' + WORD[st] + '</span>' : ''; }", Html);
        Assert.Contains("b.innerHTML = ring + '<span class=\"nm\"></span>' + wordHtml(st) + '<span class=\"ag\"></span>';", Html);
        Assert.Contains(".mux-state-word { flex: 0 0 auto; text-transform: lowercase; font-variant-caps: all-small-caps;", Html);
        Assert.Contains("window.MuxRing = { html: ringHtml, word: wordHtml };", Html);
    }

    [Fact]
    public void LiveSessionRow_ReusesTheRing_AndFollowsMainsState()
    {
        Assert.Contains("if (s.n === current && window.MuxRing) {", Html);
        Assert.Contains("t.insertAdjacentHTML('afterbegin', window.MuxRing.html(ms));", Html);
        Assert.Contains("if (!id) { document.body.dataset.muxMainState = s || 'idle'; window.dispatchEvent(new CustomEvent('mux:main-state', { detail: s || 'idle' })); }", Html);
        Assert.Contains("window.addEventListener('mux:main-state', function(){ if (current) render(); });", Html);
        Assert.Contains(".sub-row .sub-status { text-transform: lowercase; font-variant-caps: all-small-caps;", Html);
    }

    [Fact]
    public void ThreadView_HasAHeaderStrip_OnlyWithAThread()
    {
        var head = Fn("threadHead");
        Assert.Contains("bar.className = 'mux-thr-head-strip';", head);
        Assert.Contains("out.parentNode.insertBefore(bar, out);", head);
        Assert.Contains("threadHead(window.MuxThread.id);", Html);
        Assert.Contains(".mux-thr-head-strip { display: flex; align-items: center; gap: 8px; height: 28px;", Html);
        Assert.Contains("html:not([data-mux-thread]) .mux-thr-head-strip { display: none; }", Html);
        // The parent's list pushes the name (and the agent) to each frame's strip.
        Assert.Contains("f.contentWindow.MuxThreadHead.set(title(t), t.agent || '');", Html);
    }

    [Fact]
    public void ThreadHeader_DoubleClickRenames_ThroughThePatchRoute()
    {
        var head = Fn("threadHead");
        Assert.Contains("if (e.detail !== 2 || bar.querySelector('input')) return;", head);
        Assert.Contains("fetch(api('/api/threads/' + encodeURIComponent(tid)), { method: 'PATCH',", head);
        Assert.Contains("window.parent.MuxThreads.reload();", head);
        Assert.Contains("else if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); finish(false); }", head);
        // A script focusing the composer (a turn ending) must not end the rename: only a user focus move does.
        Assert.Contains("if (Date.now() - userAt > 800) { inp.focus(); return; }", head);
        Assert.DoesNotContain("inp.addEventListener('blur', function(){ finish(true); });", head);
    }
}
