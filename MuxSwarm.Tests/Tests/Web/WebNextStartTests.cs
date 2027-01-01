using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>"Get started": offered once, opened beside the conversation, and every step acts on the real page. The engine is scripted.</summary>
[Collection("ConsoleState")]
public sealed class WebNextStartTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private sealed class Ui(IPage page)
    {
        public IPage Page { get; } = page;
        public IWebSocketRoute? Socket, Thread;
        public List<string> Sent { get; } = [];
        public List<string> ToThread { get; } = [];
        public bool Open, Threads, Enabled = true;
        public string Mode = "interactive", Effort = "med", Sessions = "[]";
        public string[] Without = [];
        public List<string> Posted { get; } = [];
        public ILocator Panel => Page.Locator(".ob");
        public ILocator Box => Page.Locator("[data-mux=composer-input]");
        public ILocator Button(string name) => Page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
        public void Emit(params object[] events) { foreach (var e in events) Socket!.Send(JsonSerializer.Serialize(e)); }
    }

    private static string Gallery => Path.Combine(AppContext.BaseDirectory, "Runtime", "gallery", "onboarding");

    private async Task Run(Func<Ui, Task> body, Action<Ui>? before = null, bool phone = false)
    {
        await using var server = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = phone ? new() { Width = 390, Height = 844 } : new() { Width = 1440, Height = 900 }, IsMobile = phone, HasTouch = phone });
        context.SetDefaultTimeout(10_000);
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        var ui = new Ui(page);
        before?.Invoke(ui);
        await page.RouteWebSocketAsync(url => url.Contains("replay=all"), s =>
        {
            bool thread = s.Url.Contains("thread=");
            s.OnMessage(m => (thread ? ui.ToThread : ui.Sent).Add(m.Text ?? ""));
            s.Send("""{"type":"replay_start"}"""); s.Send("""{"type":"replay_end"}""");
            if (thread) ui.Thread = s; else ui.Socket = s;
        });
        Task Json(string url, Func<IRequest, string> text) => page.RouteAsync(url, r => r.FulfillAsync(new() { ContentType = "application/json", Body = text(r.Request) }));
        await Json("**/api/status*", _ => JsonSerializer.Serialize(new { mode = ui.Mode, agent = "MuxAgent", model = "m", effort = ui.Effort }));
        await Json("**/api/config", _ => """{"serve":{"accessFromPage":true,"authRequired":true}}""");
        await Json("**/api/sessions", _ => $$"""{"items":{{ui.Sessions}}}""");
        await Json("**/api/commands", _ => """{"items":[{"cmd":"/onboard","desc":"Guided setup","scope":"repl","inSessionSafe":false}]}""");
        await Json("**/api/threads", _ => ui.Threads ? """{"max":4,"items":[{"id":"t1","agent":"MuxAgent","name":"Second"}]}""" : """{"max":4,"items":[]}""");
        await Json("**/api/daemon", _ => """{"enabled":false,"count":0,"items":[]}""");
        await Json("**/api/gallery", _ => $$"""[{"name":"onboarding","title":"Get started","description":"d","state":"{{(ui.Open ? "on" : "new")}}","update":false}]""");
        await Json("**/api/ext", _ => JsonSerializer.Serialize(new { enabled = ui.Enabled, templates = Array.Empty<string>(), withoutTools = ui.Without, extensions = !ui.Open ? [] : new[] { new {
            name = "onboarding", kind = "app", state = "on", rev = "r1", api = 1, errors = Array.Empty<string>(), css = new[] { "view.css" }, themes = Array.Empty<object>(), commands = Array.Empty<object>(),
            tools = Array.Empty<string>(), process = false, reports = new { }, log = Array.Empty<string>(), components = new[] { new { id = "view", module = "view.js", slot = "panel", title = "Get started", icon = "bookmark" } } } } }));
        await Json("**/api/ext/*/report", _ => "{}");
        await Json("**/api/extensions-on", r => { ui.Posted.Add(r.PostData ?? ""); ui.Without = []; ui.Enabled = true; return """{"message":"Extensions are on."}"""; });
        await page.RouteAsync("**/api/gallery/onboarding/open", async r =>
        {
            ui.Open = true;
            await r.FulfillAsync(new() { ContentType = "application/json", Body = """{"ok":true,"message":"rendered","state":"on"}""" });
            ui.Emit(new { type = "app_open", name = "onboarding", rev = "r1", component = "view" });
        });
        await page.RouteAsync("**/ext/onboarding/@r1/**", r => r.FulfillAsync(new() { Path = Path.Combine(Gallery, "web", new Uri(r.Request.Url).Segments[^1]), ContentType = r.Request.Url.EndsWith(".css") ? "text/css" : "text/javascript" }));
        await page.GotoAsync(server.Url + "/?ui=next");
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        for (var i = 0; i < 100 && ui.Socket is null; i++) await page.WaitForTimeoutAsync(50);
        await body(ui);
        Assert.Empty(errors);
    }

    private static async Task Until(Ui ui, Func<bool> ok, string what)
    {
        for (var i = 0; i < 150 && !ok(); i++) await ui.Page.WaitForTimeoutAsync(50);
        Assert.True(ok(), what + ": " + string.Join(" | ", ui.Sent));
    }

    [BrowserFact]
    public Task TheWish_StartsTheSetupInTheConversation_AndNothingIsSentBefore() => Run(async ui =>
    {
        await ui.Button("Get started").ClickAsync();
        await Expect(ui.Panel).ToBeVisibleAsync();
        await Expect(ui.Page.Locator(".start-offer")).ToHaveCountAsync(0);
        // Beside the chat, not over it (once it has slid in).
        await ui.Page.WaitForFunctionAsync("() => document.querySelector('[data-mux=composer-input]').getBoundingClientRect().right <= document.querySelector('.ob').getBoundingClientRect().left");
        // It stays in view when the tour opens another panel.
        await ui.Page.EvaluateAsync("dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'files' }))");
        await Expect(ui.Page.Locator(".pane[data-panel=files]")).ToBeVisibleAsync();
        await Expect(ui.Panel).ToBeVisibleAsync();
        await ui.Button("Tell me when something fails").ClickAsync();
        Assert.Empty(ui.Sent);
        await ui.Button("Set it up with me").ClickAsync();
        await Until(ui, () => ui.Sent.Count > 0, "the wish was not sent");
        Assert.Equal(["/onboard Tell me when something fails"], ui.Sent);
    });

    [BrowserFact]
    public Task TheOffer_CanBeClosedForGood_AndOnboardBringsThePanelBack() => Run(async ui =>
    {
        await ui.Button("No thanks").ClickAsync();
        await ui.Page.ReloadAsync();
        await Expect(ui.Page.Locator(".welcome")).ToBeVisibleAsync();
        await ui.Page.WaitForTimeoutAsync(500);
        await Expect(ui.Page.Locator(".start-offer")).ToHaveCountAsync(0);
        await ui.Box.FillAsync("/onboard");
        await ui.Box.PressAsync("Escape");
        await ui.Box.PressAsync("Enter");
        await Expect(ui.Panel).ToBeVisibleAsync();
        Assert.Empty(ui.Sent);
    });

    [BrowserFact]
    public Task SomeoneWhoUpdated_SeesWhatIsNewFirst() => Run(async ui =>
    {
        await ui.Button("See what is new").ClickAsync();
        await Expect(ui.Panel.Locator(".ob-news li").First).ToBeVisibleAsync();
        await Expect(ui.Button("What is new")).ToHaveAttributeAsync("aria-pressed", "true");
    }, ui => ui.Sessions = """[{"name":"2026-12-01_10-00-00"}]""");

    /// <summary>Hooks and tools made in a thread would never reach the process the page belongs to.</summary>
    [BrowserFact]
    public Task FromAThread_TheWishGoesToTheMainConversation() => Run(async ui =>
    {
        await ui.Page.Locator(".threads").GetByText("Second").First.ClickAsync();
        await Expect(ui.Page.Locator(".threads [aria-current=true]")).ToContainTextAsync("Second");
        await ui.Box.FillAsync("/onboard a bell when you are done");
        await ui.Box.PressAsync("Escape");
        await ui.Box.PressAsync("Enter");
        await Until(ui, () => ui.Sent.Count > 0, "the wish did not reach the main conversation");
        Assert.Equal(("/onboard a bell when you are done", 0), (ui.Sent[0], ui.ToThread.Count));
    }, ui => ui.Threads = true);

    [BrowserFact]
    public Task WithoutTheTools_TurningThemOnComesFirst() => Run(async ui =>
    {
        await ui.Button("Get started").ClickAsync();
        await ui.Button("Give it the tools").ClickAsync();
        await Expect(ui.Panel.GetByText("Extensions are on.")).ToBeVisibleAsync();
        await Expect(ui.Button("Give it the tools")).ToHaveCountAsync(0);
        Assert.Equal("""{"agent":"MuxAgent"}""", Assert.Single(ui.Posted));
    }, ui => ui.Without = ["MuxAgent"]);

    [BrowserFact]
    public Task AStep_IsDoneWhenTheRealThingHappened_AndStaysDone() => Run(async ui =>
    {
        await ui.Button("Get started").ClickAsync();
        await ui.Button("Show me around").ClickAsync();
        await ui.Button("Prepare one").ClickAsync();
        await Expect(ui.Box).Not.ToHaveValueAsync("");
        Assert.Empty(ui.Sent);
        await Expect(ui.Button("Skip")).ToBeVisibleAsync();
        ui.Emit(new { type = "agent_turn_start", agent = "MuxAgent" }, new { type = "stream", text = "Hello." }, new { type = "agent_turn_end" });
        await Expect(ui.Panel.Locator(".ob-parts .done")).ToHaveCountAsync(1);
        await ui.Button("Next").ClickAsync();

        // Going on never ticks anything; another effort does.
        await Expect(ui.Panel.Locator("h2")).ToHaveTextAsync("Model and effort");
        await ui.Page.WaitForTimeoutAsync(2500);
        await Expect(ui.Panel.Locator(".ob-parts .done")).ToHaveCountAsync(0);
        ui.Effort = "high";
        await Expect(ui.Panel.Locator(".ob-parts .done")).ToHaveCountAsync(1);
        await ui.Button("Next").ClickAsync();
        await ui.Button("Skip").ClickAsync();

        await ui.Page.ReloadAsync();
        await Expect(ui.Panel.Locator("h2")).ToHaveTextAsync("Sub-agents");
        await Expect(ui.Panel.Locator(".ob-track .done")).ToHaveCountAsync(2);
    });

    [BrowserFact]
    public Task TheWayBack_BringsTheLookBack_ButNotOneTheUserChoseSince() => Run(async ui =>
    {
        Task<string> Theme() => ui.Page.EvaluateAsync<string>("document.documentElement.dataset.theme");
        async Task Agent(string theme) { ui.Emit(new { type = "agent_turn_start", agent = "MuxAgent" }, new { type = "ui_look", id = theme, changes = new { theme } }); await Expect(ui.Page.Locator("html")).ToHaveAttributeAsync("data-theme", theme); await ui.Page.WaitForTimeoutAsync(500); ui.Emit(new { type = "agent_turn_end" }); }
        ui.Emit(new { type = "onboard", state = "start", id = "b1" });
        await Agent("matrix");
        ui.Emit(new { type = "onboard", state = "end", id = "b1" }, new { type = "onboard", state = "undone", id = "b1" });
        await Expect(ui.Page.Locator("html")).ToHaveAttributeAsync("data-theme", "gazette");

        ui.Emit(new { type = "onboard", state = "start", id = "b2" });
        await Agent("matrix");
        ui.Emit(new { type = "onboard", state = "end", id = "b2" });
        await ui.Page.WaitForTimeoutAsync(200);
        await ui.Button("Look and motion").ClickAsync();
        await ui.Page.Locator(".look-theme select").SelectOptionAsync("nord");
        ui.Emit(new { type = "onboard", state = "undone", id = "b2" });
        await ui.Page.WaitForTimeoutAsync(300);
        Assert.Equal("nord", await Theme());
    }, ui => ui.Mode = "agent");

    [BrowserTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AQuestionThatAllowsAProgram_ShowsItLetterByLetter(bool phone) => Run(async ui =>
    {
        const string sly = "x, on turn_end:\n/bin/sh -c : \"[log the answer](https:$(touch${IFS}/tmp/x))\"; cat **a** _b_ `c` <b>d</b> >/dev/null";
        ui.Emit(new { type = "confirm_request", prompt = "Run this hook?\n```\n" + sly + "\n```", question = "Run this hook?", exact = new[] { sly, string.Join("\n", Enumerable.Range(1, 60)) + "\nlast line" } });
        var ask = ui.Page.Locator("[data-mux=ask]");
        await Expect(ask.Locator("pre")).ToHaveCountAsync(2);
        Assert.Equal(sly, await ask.Locator("pre").First.EvaluateAsync<string>("e => e.textContent"));
        await Expect(ask.Locator("a, strong, em, b, code")).ToHaveCountAsync(0);
        // A long one is folded, says so and opens; Yes and No stay in reach.
        await ask.GetByRole(AriaRole.Button, new() { NameRegex = new("^Show all of it") }).ClickAsync();
        await Expect(ask.Locator("pre").Last).ToContainTextAsync("last line");
        await Expect(ask.GetByRole(AriaRole.Button, new() { Name = "No" })).ToBeVisibleAsync();
        Assert.True(await ui.Page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth && [...document.querySelectorAll('[data-mux=ask] pre')].every((p) => p.scrollWidth <= p.clientWidth + 1)"));
    }, ui => ui.Mode = "agent", phone: phone);

    [BrowserFact]
    public Task OnAPhone_NothingIsCutOff() => Run(async ui =>
    {
        await ui.Button("Get started").ClickAsync();
        foreach (var tab in new[] { "Make it yours", "Show me around", "What is new" })
        {
            await ui.Panel.Locator(".seg button", new() { HasText = tab }).ClickAsync();
            Assert.True(await ui.Panel.EvaluateAsync<bool>("el => [el, ...el.querySelectorAll('*')].every((x) => x.classList.contains('sr') || x.closest('.sr') || x.scrollWidth <= x.clientWidth + 1 || getComputedStyle(x).display === 'inline')"), tab);
        }
    }, phone: true);
}
