using Microsoft.Playwright;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>
/// Base for browser tests: one scripted server and one fresh browser context per test. A page error, a console error
/// or a frame the page could not draw fails the test. The classes share the console-state collection because serve's
/// auth and input state are process-wide.
/// </summary>
public abstract class WebTest(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private protected async Task Run(Func<WebPage, FakeServe, Task> body, string? token = null, bool connect = true)
    {
        await using var serve = await FakeServe.StartAsync(token);
        await using var context = await browser.Browser.NewContextAsync(new()
        {
            ViewportSize = new() { Width = 1440, Height = 900 },
            ReducedMotion = ReducedMotion.Reduce,
        });
        context.SetDefaultTimeout(10_000);
        Assertions.SetDefaultExpectTimeout(10_000);
        // Hermetic: the page may only talk to the test server.
        await context.RouteAsync(u => !u.StartsWith(serve.Url) && u.StartsWith("http"), r => r.AbortAsync());

        var page = await context.NewPageAsync();
        var errors = WatchErrors(page);
        var ui = WebPage.For(page);
        serve.SetServerVersion(ui.BuildVersion);
        await page.GotoAsync(serve.Url + "/" + ui.Query);
        if (connect) await Connected(ui);
        await body(ui, serve);
        // A test may end before the page has handled the last frames; wait for them before judging.
        await Settle(ui, serve);
        await AssertClean(ui, errors);
    }

    /// <summary>Uncaught errors and console errors. Refused loads and sockets (401, blocked outside hosts) are not
    /// page faults.</summary>
    internal static List<string> WatchErrors(IPage page)
    {
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        page.Console += (_, m) =>
        {
            if (m.Type == "error" && !m.Text.StartsWith("Failed to load resource")
                && !m.Text.Contains("HTTP Authentication failed")) errors.Add(m.Text);
        };
        return errors;
    }

    internal static async Task AssertClean(WebPage ui, List<string> errors)
    {
        var failures = await ui.RenderFailures();
        Assert.True(failures.Count == 0, "Frames the page failed to draw:\n" + string.Join("\n", failures));
        Assert.True(errors.Count == 0, "Page errors:\n" + string.Join("\n", errors));
    }

    private protected static Task Connected(WebPage ui) =>
        Assertions.Expect(ui.ConnectionStatus).ToHaveTextAsync(ui.ConnectedText);

    private protected static ILocatorAssertions Expect(ILocator l) => Assertions.Expect(l);

    private protected static async Task Say(WebPage ui, string text)
    {
        await ui.Composer.FillAsync(text);
        await ui.Composer.PressAsync("Enter");
    }

    /// <summary>Wait until the page has handled everything sent so far, in every view with an open socket.</summary>
    private protected static async Task Settle(WebPage ui, FakeServe serve)
    {
        foreach (var channel in serve.OpenChannels)
        {
            var mark = "sync-" + Guid.NewGuid().ToString("N");
            await serve.Emit(new { type = "error", message = mark }, channel);
            await Expect(channel == "" ? ui.Transcript : ui.Thread(channel).Transcript).ToContainTextAsync(mark);
        }
    }

    private protected static async Task Reconnected(FakeServe serve, int connections = 2)
    {
        for (var i = 0; i < 100 && serve.Connections() < connections; i++) await Task.Delay(100);
        Assert.Equal(connections, serve.Connections());
    }

    /// <summary>
    /// A contract a page may be known to break. Listed by the adapter, the page must show exactly the broken state
    /// described, so any other breakage (and the fix) turns the test red; otherwise the contract itself is enforced.
    /// </summary>
    private protected static async Task Contract(WebPage ui, KnownBug bug, Func<Task> holds, Func<Task> broken)
    {
        if (!ui.KnownBugs.Contains(bug)) { await holds(); return; }
        try { await broken(); }
        catch (Exception e) when (e is PlaywrightException or Xunit.Sdk.XunitException)
        {
            Assert.Fail($"Known bug {bug} no longer shows as described. If it is fixed, remove it from the adapter's " +
                "KnownBugs; anything else is a new break.\n" + e.Message);
        }
        Console.WriteLine($"KNOWN FAILURE: {bug}");
    }
}
