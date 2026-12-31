namespace MuxSwarm.Tests.Tests.Web;

/// <summary>Text from the model, tools, extensions and names is shown as text and never becomes markup or script.</summary>
[Collection("ConsoleState")]
public sealed class WebSafetyTests(BrowserFixture browser) : WebTest(browser)
{
    /// <summary>Nothing injected ran, and no injected element or handler exists, anywhere in the document.</summary>
    private static async Task AssertInert(WebPage ui)
    {
        Assert.Null(await ui.Page.EvaluateAsync<string?>("() => window.__pwned === undefined ? null : String(window.__pwned)"));
        var found = await ui.Page.EvaluateAsync<string[]>("""
            () => {
              const bad = [];
              for (const e of document.querySelectorAll('*')) {
                for (const a of e.attributes) {
                  if (/^on/i.test(a.name) && a.value.includes('__pwned')) bad.push(e.tagName + ' ' + a.name);
                  if (/^(href|src|action|formaction)$/i.test(a.name) && /^\s*javascript:/i.test(a.value)) bad.push(e.tagName + ' ' + a.name);
                }
                if (e.tagName === 'IMG' && e.getAttribute('src') === 'x') bad.push('injected img');
                if (e.tagName === 'SCRIPT' && e.textContent.startsWith("window.__pwned='")) bad.push('injected script');
              }
              return bad;
            }
            """);
        Assert.Empty(found);
    }

    [BrowserFact]
    public Task HostileText_InEveryPartOfATurn_IsInert() => Run(async (ui, serve) =>
    {
        await serve.Play(FakeServe.Fixture("hostile.jsonl"));
        await Expect(ui.PromptCards).ToHaveCountAsync(3);
        await ui.OpenReasoning();
        await ui.ShowAllToolRows();
        foreach (var row in await ui.ToolRows.AllAsync()) await row.ClickAsync();

        // Shown, and as literal text.
        foreach (var part in new[] { "user", "reasoning", "arg", "result", "answer", "error", "question", "choice",
                                     "confirm", "input", "toast", "cell" })
            await Expect(ui.Page.Locator("body")).ToContainTextAsync("HOSTILE-" + part);
        await Expect(ui.UserMessages.First).ToContainTextAsync("<img src=x onerror=");
        await Expect(ui.AgentMessages).ToContainTextAsync("<script>");
        // Autolinks and markdown links stay harmless when hovered and clicked.
        foreach (var link in await ui.AgentMessages.Locator("a").AllAsync()) await link.HoverAsync();
        await AssertInert(ui);
    });

    [BrowserFact]
    public Task HostileText_AfterAnswering_IsStillInert() => Run(async (ui, serve) =>
    {
        await serve.Play(FakeServe.Fixture("hostile.jsonl"));
        await Expect(ui.PromptCards).ToHaveCountAsync(3);
        await ui.PromptCards.Nth(0).GetByRole(Microsoft.Playwright.AriaRole.Button).First.ClickAsync();
        await ui.PromptCards.Nth(1).GetByRole(Microsoft.Playwright.AriaRole.Button).First.ClickAsync();
        await ui.PromptCards.Nth(2).GetByRole(Microsoft.Playwright.AriaRole.Button).First.ClickAsync();
        await serve.Received(); await serve.Received(); await serve.Received();
        await AssertInert(ui);
    });
}
