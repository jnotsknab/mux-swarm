using Microsoft.Playwright;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>
/// Base for browser tests: one scripted server and one fresh browser context per test. Any uncaught page error fails
/// the test. The classes share the console-state collection because serve's auth and input state are process-wide.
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
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        WebPage ui = new ClassicWebPage(page);
        await page.GotoAsync(serve.Url + "/" + ui.Query);
        if (connect) await Connected(ui);
        await body(ui, serve);
        Assert.True(errors.Count == 0, "Uncaught page errors:\n" + string.Join("\n", errors));
    }

    private protected static Task Connected(WebPage ui) => Assertions.Expect(ui.ConnectionStatus).ToHaveTextAsync("connected");

    private protected static ILocatorAssertions Expect(ILocator l) => Assertions.Expect(l);

    private protected static async Task Say(WebPage ui, string text)
    {
        await ui.Composer.FillAsync(text);
        await ui.Composer.PressAsync("Enter");
    }

    /// <summary>
    /// A contract the current page breaks. The check still runs: while it fails the test passes and records why; once
    /// it holds the test fails, so the marker is removed and the contract is enforced from then on.
    /// </summary>
    private protected static async Task KnownFailure(string reason, Func<Task> contract)
    {
        try { await contract(); }
        catch (Exception e) when (e is PlaywrightException or Xunit.Sdk.XunitException)
        {
            Console.WriteLine($"KNOWN FAILURE: {reason}");
            return;
        }
        Assert.Fail($"This known failure now passes; replace KnownFailure with a plain assertion. Was: {reason}");
    }
}
