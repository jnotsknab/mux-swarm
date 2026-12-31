using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>What a person typed, answered or arranged is not lost, sent twice or overwritten. The engine side is scripted.</summary>
[Collection("ConsoleState")]
public sealed class WebNextGuardTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private sealed class Ui(IPage page, string url)
    {
        public IPage Page { get; } = page;
        public string Url { get; } = url;
        public List<string> Sent { get; } = [];
        public IWebSocketRoute? Socket { get; set; }
        public int StatusDelay { get; set; }
        public ILocator Box => Page.Locator("[data-mux=composer-input]");
        public void Emit(object e) => Socket!.Send(JsonSerializer.Serialize(e));
        public Task Panel(string id) => Page.EvaluateAsync("id => dispatchEvent(new CustomEvent('mux:open-panel', { detail: id }))", id);
        public Task Json(string url, Func<string> body) => Page.RouteAsync(url, r => r.FulfillAsync(new() { ContentType = "application/json", Body = body() }));

        public async Task Open()
        {
            Socket = null;
            await Page.GotoAsync(Url + "/?ui=next");
            await Expect(Page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
            for (var i = 0; i < 100 && Socket is null; i++) await Page.WaitForTimeoutAsync(50);
        }

        public async Task WaitForSent(int count)
        {
            for (var i = 0; i < 100 && Sent.Count < count; i++) await Page.WaitForTimeoutAsync(50);
        }
    }

    private async Task Run(Func<Ui, Task> body, Func<Ui, Task>? before = null, string? script = null)
    {
        await using var serve = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 1440, Height = 900 } });
        context.SetDefaultTimeout(10_000);
        if (script is not null) await context.AddInitScriptAsync(script);
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        var ui = new Ui(page, serve.Url);
        await page.RouteWebSocketAsync(url => url.Contains("replay=all"), socket =>
        {
            ui.Socket = socket;
            socket.OnMessage(frame => ui.Sent.Add(frame.Text ?? ""));
            socket.Send("""{"type":"replay_start"}""");
            socket.Send("""{"type":"replay_end"}""");
        });
        await page.RouteAsync("**/api/status*", async route =>
        {
            if (ui.StatusDelay > 0) await Task.Delay(ui.StatusDelay);
            await route.FulfillAsync(new() { ContentType = "application/json", Body = """{"mode":"agent","agent":"MuxAgent","model":"m"}""" });
        });
        if (before is not null) await before(ui);
        await ui.Open();
        await body(ui);
        Assert.Empty(errors);
    }

    [BrowserFact]
    public Task ADoubleClickOnAnAnswer_AnswersOneQuestion() => Run(async ui =>
    {
        var cards = ui.Page.Locator("[data-mux=ask]");
        ui.Emit(new { type = "confirm_request", prompt = "Read the file?" });
        await cards.GetByRole(AriaRole.Button, new() { Name = "Yes" }).DblClickAsync();
        await ui.WaitForSent(1);
        await cards.PressAsync("1");
        await ui.Page.WaitForTimeoutAsync(200);
        Assert.Equal(["y"], ui.Sent);

        // The echo closes the card; what is left of a fast series of keys must not reach the next one.
        ui.Emit(new { type = "user_input", text = "y" });
        ui.Emit(new { type = "confirm_request", prompt = "Delete all files?" });
        await Expect(cards).ToContainTextAsync("Delete all files?");
        await ui.Page.WaitForTimeoutAsync(600);
        Assert.Equal(["y"], ui.Sent);
        await cards.GetByRole(AriaRole.Button, new() { Name = "No" }).ClickAsync();
        await ui.WaitForSent(2);
        Assert.Equal(["y", "n"], ui.Sent);
    });

    [BrowserFact]
    public Task WithAnImmediateEcho_TheSecondClickDoesNotReachTheNextQuestion() => Run(async ui =>
    {
        ui.Emit(new { type = "confirm_request", prompt = "First?" });
        await Expect(ui.Page.Locator("[data-mux=ask]")).ToBeVisibleAsync();
        await ui.Page.Locator("[data-mux=ask]").PressAsync("1");
        ui.Emit(new { type = "user_input", text = "y" });
        ui.Emit(new { type = "confirm_request", prompt = "Second?" });
        await ui.Page.EvaluateAsync("""
            () => new Promise(done => { const t = setInterval(() => { const c = document.querySelector('[data-mux=ask]');
              if (c?.textContent.includes('Second?')) { clearInterval(t); c.querySelector('.opt').click(); done(); } }, 5); })
            """);
        await ui.Page.WaitForTimeoutAsync(200);
        Assert.Equal(["y"], ui.Sent);
    });
}
