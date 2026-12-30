using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Static guards for the web Threads list (serve threads). Browser behavior (two threads, prompts, switch, stop,
/// desktop shell) is covered by the PR's headful Playwright run.
/// </summary>
public class WebUiThreadsTests
{
    private static readonly string Html = File.ReadAllText(Path.Combine(RepoRoot(), "Runtime", "mux-web-app", "index.html"));

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    private static string Block(string start, string end)
    {
        int a = Html.IndexOf(start, StringComparison.Ordinal), b = Html.IndexOf(end, a + 1, StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a, $"block {start} not found");
        return Html[a..b];
    }

    [Fact]
    public void ThreadView_TagsEverySameOriginApiAndWsUrl_BeforeAuthAndTheApp()
    {
        // The thread shim must load before MuxAuth wraps fetch and before the app opens its socket.
        int shim = Html.IndexOf("window.MuxThread = { id: id, url: add };", StringComparison.Ordinal);
        Assert.True(shim > 0 && shim < Html.IndexOf("/* ===== MuxAuth", StringComparison.Ordinal));
        var js = Block("/* ===== Thread view", "/* ===== MuxAuth");
        Assert.Contains("x.host !== location.host", js);                      // other origins are never tagged
        Assert.Contains("p.indexOf('/api/threads') === 0", js);              // the threads API stays on the main serve
        Assert.Contains("window.fetch = function", js);
        Assert.Contains("window.WebSocket = function", js);
        Assert.Contains("/^[0-9a-f]{1,32}$/i.test(id)", js);                 // only a plain id is accepted from the URL
        // Direct-resource loads (downloads, images) go through MuxAuth.url, which adds the thread too.
        Assert.Contains("decorate = function(u){ return _decorate(window.MuxThread ? window.MuxThread.url(u) : u); };", Html);
    }

    [Fact]
    public void ThreadsList_UsesTheThreadsApi_AndSameOriginFrames()
    {
        var js = Block("<!-- ===== Threads:", "<!-- ===== /Threads ===== -->");
        Assert.Contains("fetch(apiUrl('/api/threads'), { method: 'POST'", js);
        Assert.Contains("fetch(apiUrl('/api/threads/' + encodeURIComponent(id)), { method: 'DELETE' })", js);
        Assert.Contains("f.src = '/?thread=' + encodeURIComponent(id);", js);
        Assert.Contains("window.confirm('Stop \"' + name + '\"?", js);       // stopping asks first
        Assert.Contains("if (window.MuxThread && window.MuxThread.id) {", js); // a thread frame never lists threads
        Assert.Contains("box.hidden = !(max > 0);", js);                     // serve.threads.max = 0 hides the section
    }

    [Fact]
    public void ThreadsList_ReviewFixes_DefaultAgent_ResizeOverFrames_NewSessionLeavesTheThread()
    {
        var block = Block("<!-- ===== Threads:", "<!-- ===== /Threads ===== -->");
        // The default lead is not in /api/agents: the picker offers it and posts no agent.
        Assert.Contains("def.textContent = 'Default agent';", block);
        Assert.Contains("body: JSON.stringify(agent ? { agent: agent } : {})", block);
        // A rail resize drag keeps its pointer events when it crosses into a thread frame.
        Assert.Contains(".mux-rail.resizing ~ .mux-thr-frame { pointer-events: none; }", block);
        // "+ New" in the rail acts on Main: switch back to it first.
        Assert.Contains("e.target.closest('.mux-rail-item, #muxRailNew')", block);
    }

    [Fact]
    public void Rename_PatchesTheServer_EnterOrBlurSaves_EscapeCancels_AndTheServerNameWins()
    {
        var js = Block("<!-- ===== Threads:", "<!-- ===== /Threads ===== -->");
        Assert.Contains("fetch(apiUrl('/api/threads/' + encodeURIComponent(id)), { method: 'PATCH'", js);
        Assert.Contains("body: JSON.stringify({ name: v })", js);
        Assert.Contains("if (e.key === 'Enter') { e.preventDefault(); finish(true, true); }", js);
        Assert.Contains("else if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); finish(false, true); }", js);
        Assert.Contains("inp.addEventListener('blur'", js);
        // A thread frame focusing its composer (on load, at a turn end) must not end the rename: only user focus moves do.
        Assert.Contains("if (Date.now() - userAt > 800) { inp.focus(); return; }", js);
        Assert.Contains("f.contentWindow.addEventListener('pointerdown', markUser, true);", js);
        // The saved name (from GET /api/threads, so it survives a reload) beats the first-prompt default.
        Assert.Contains("function title(t){ return t.name || labels.get(t.id) || 'New thread'; }", js);
        // Double-click the name: the first click re-renders the list, so no dblclick fires; the second click (detail 2) is it.
        Assert.Contains("if (e.detail !== 2) return;", js);
        Assert.DoesNotContain("addEventListener('dblclick'", js);
        Assert.Contains("p.className = 'mux-thr-ren';", js);                  // pencil on hover
        Assert.Contains("inp.maxLength = 80;", js);
        Assert.DoesNotContain("innerHTML = name", js);                        // the name is only ever text
    }

    [Fact]
    public void WorkingRing_IdleWorkingAskError_AndReducedMotion()
    {
        var js = Block("<!-- ===== Threads:", "<!-- ===== /Threads ===== -->");
        Assert.Contains("var RING = { busy: 'work', ask: 'ask', err: 'err', off: 'err' };", js);
        Assert.Contains("'<span class=\"mux-ring\" data-ring=\"' + window.escHtml(RING[st] || 'idle') + '\" aria-hidden=\"true\"></span>'", js);
        Assert.Contains("else if (t === 'error') s = 'err';", js);
        Assert.Contains("watch('', window);", js);                            // Main gets a ring too
        Assert.DoesNotContain("mux-thr-dot", Html);                           // the old square mark is gone

        var css = Block("/* Working ring (thread rows + sub-agent rows)", "@media (prefers-reduced-motion: reduce) { :is(.mux-ring");
        Assert.Contains("width: 10px; height: 10px; border-radius: 50%;", css);
        Assert.Contains("border: 1.5px solid color-mix(in srgb, var(--muted) 55%, transparent);", css);   // idle: thin muted ring
        Assert.Contains("border-top-color: var(--amber, #f59e0b); animation: muxRingSpin 1s linear infinite;", css);
        Assert.Contains(".mux-ring[data-ring=\"ask\"] { border-color: var(--amber, #f59e0b); }", css);
        Assert.Contains(".mux-ring[data-ring=\"err\"] { border-color: var(--red, #ef4444); }", css);
        Assert.Contains(".sub-row .sub-dot.running::after", css);              // sub-agent rows share the ring
        // Working is state, not decoration: with reduced motion the arc turns slower, it never freezes.
        Assert.Contains("@media (prefers-reduced-motion: reduce) { :is(.mux-ring[data-ring=\"work\"], .sub-row .sub-dot.running)::after { animation-duration: 2.4s; } }", Html);
        Assert.DoesNotContain(".sub-row .sub-dot)::after { animation: none; }", Html);
        Assert.DoesNotContain("subPulse", Html);
    }

    [Fact]
    public void ThreadsList_HasNoPillShapes_AndKeyboardFocus()
    {
        var css = Block("<!-- ===== Threads:", "<script>");
        Assert.DoesNotContain("999px", css);
        Assert.DoesNotContain("border-radius: 50%", css);
        Assert.Contains(":focus-visible", css);
        Assert.Contains(".mux-thr-ren:focus-visible", css);
        Assert.DoesNotContain("transition: all", css);
    }
}
