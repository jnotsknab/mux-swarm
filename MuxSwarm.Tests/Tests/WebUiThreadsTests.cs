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
    public void ThreadsList_HasNoPillShapes_AndKeyboardFocus()
    {
        var css = Block("<!-- ===== Threads:", "<script>");
        Assert.DoesNotContain("999px", css);
        Assert.DoesNotContain("border-radius: 50%", css);
        Assert.Contains(":focus-visible", css);
        Assert.DoesNotContain("transition: all", css);
    }
}
