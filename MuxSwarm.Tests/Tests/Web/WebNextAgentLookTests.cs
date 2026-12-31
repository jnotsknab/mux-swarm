using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>The page's side of the agent's look tool, and themes that an extension or app brings.</summary>
[Collection("ConsoleState")]
public sealed class WebNextAgentLookTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private sealed class Look(IPage page)
    {
        public IPage Page { get; } = page;
        public IWebSocketRoute? Socket { get; set; }
        public List<JsonElement> Answers { get; } = [];
        /// <summary>Style sheet of the app "neon"; null = the app is gone.</summary>
        public string? Css { get; set; } = ":root { --radius: 11px; }";
        public string Vars { get; set; } = """{ "--bg": "#101020", "--text": "#f0f0ff", "--card": "#181830", "--accent": "#ff66cc", "--muted": "#c0c0e0", "--green": "#70e090", "--amber": "#f0c060", "--red": "#ff8080" }""";
        public int Rev { get; set; } = 1;
        private int _asks;

        public void Emit(object e) => Socket!.Send(JsonSerializer.Serialize(e));

        public async Task<JsonElement> Ask(object? changes)
        {
            var id = "q" + ++_asks;
            Emit(new { type = "ui_look", id, changes });
            for (var i = 0; i < 200; i++)
            {
                if (Answers.FirstOrDefault(a => a.GetProperty("id").GetString() == id) is { ValueKind: JsonValueKind.Object } a) return a;
                await Page.WaitForTimeoutAsync(50);
            }
            throw new Xunit.Sdk.XunitException("the page did not answer");
        }

        public Task<string> Root(string expression) => Page.EvaluateAsync<string>($"String((() => {{ const root = document.documentElement, css = getComputedStyle(root); return {expression}; }})())");
    }

    private static string Text(JsonElement answer) => answer.GetProperty("message").GetString()!;
    private static bool Ok(JsonElement answer) => answer.GetProperty("ok").GetBoolean();

    private async Task Run(Func<Look, Task> body, string query = "")
    {
        await using var serve = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync();
        context.SetDefaultTimeout(10_000);
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        var look = new Look(page);
        await page.RouteWebSocketAsync(url => url.Contains("replay=all"), socket =>
        {
            look.Socket = socket;
            socket.Send("""{"type":"replay_start"}""");
            socket.Send("""{"type":"replay_end"}""");
        });
        Task Json(IRoute r, string text) => r.FulfillAsync(new() { ContentType = "application/json", Body = text });
        await page.RouteAsync("**/api/look*", async r => { look.Answers.Add(JsonDocument.Parse(r.Request.PostData!).RootElement.Clone()); await Json(r, "{}"); });
        await page.RouteAsync("**/api/ext", r => Json(r, look.Css is null ? """{"enabled":true,"extensions":[]}""" : $$$"""
            {"enabled":true,"extensions":[{"name":"neon","kind":"app","state":"on","rev":"r{{{look.Rev}}}","api":1,"errors":[],"components":[],"css":[],"themes":[{"id":"neon","name":"Neon"}],"commands":[],"tools":[],"process":false,"reports":{},"log":[]}]}
            """));
        await page.RouteAsync("**/api/themes*", r => Json(r, look.Css is null ? """{"items":[]}""" : $$$"""
            {"items":[{"id":"ext-neon","name":"Neon","vars":{{{look.Vars}}},"css":["/ext/neon/@r{{{look.Rev}}}/neon.css"],"fonts":[],"source":"extension:neon"}]}
            """));
        await page.RouteAsync("**/ext/neon/**", r => r.FulfillAsync(new() { ContentType = "text/css", Body = look.Css ?? "" }));
        await page.GotoAsync(serve.Url + "/?ui=next" + query);
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        for (var i = 0; i < 100 && look.Socket is null; i++) await page.WaitForTimeoutAsync(50);
        await page.WaitForTimeoutAsync(300);
        await body(look);
        Assert.Empty(errors);
    }

    [BrowserFact]
    public Task TheAgentReadsTheLook_ChangesIt_AndTheUserTakesItBack() => Run(async l =>
    {
        var now = (await l.Ask(null)).GetProperty("look");
        Assert.Equal("gazette", now.GetProperty("theme").GetString());
        Assert.Contains("nord: Nord (dark)", now.GetProperty("themes").EnumerateArray().Select(t => t.GetString()));
        Assert.Contains("neon: Neon", now.GetProperty("themes").EnumerateArray().Select(t => t.GetString()));

        var done = await l.Ask(new { theme = "nord", accent = "#ffcc00", fontSize = 17, topBar = false });
        Assert.True(Ok(done), Text(done));
        Assert.Equal(("nord", "#ffcc00"), (await l.Root("root.dataset.theme"), await l.Root("css.getPropertyValue('--accent').trim()")));
        await Expect(l.Page.Locator("[data-mux=header]")).ToHaveCountAsync(0);

        await l.Page.GetByRole(AriaRole.Button, new() { Name = "Undo", Exact = true }).ClickAsync();
        Assert.Equal("gazette", await l.Root("root.dataset.theme"));
        await Expect(l.Page.Locator("[data-mux=header]")).ToHaveCountAsync(1);
        Assert.Equal("null", await l.Page.EvaluateAsync<string>("String(JSON.parse(localStorage.getItem('muxSettings.v1')).uiFontSize ?? null)"));
        Assert.False(Ok(await l.Ask(new { undo = true })));                          // nothing left to take back
    });

    [BrowserFact]
    public Task WhatIsNotPartOfTheLook_OrNotValid_IsRefused_AndNothingChanges() => Run(async l =>
    {
        foreach (var (key, value) in new (string, object)[] { ("sendOnEnter", "ctrl"), ("editable", true), ("customFonts", new[] { "x" }), ("theme", "no-such"), ("fontSize", 90), ("fontSize", "16"),
                     ("accent", "red; } body { display: none"), ("readingFont", "a\"; }"), ("scheme", "blue"), ("readingWidth", "huge") })
        {
            var no = await l.Ask(new Dictionary<string, object> { [key] = value, ["spacing"] = 1.5 });
            Assert.False(Ok(no), key);
        }
        Assert.Contains("almost the same colour", Text(await l.Ask(new { background = "#202020", text = "#252525" })));
        Assert.Equal("gazette", await l.Root("root.dataset.theme"));
        Assert.Equal("0", await l.Page.EvaluateAsync<string>("String(Object.keys(JSON.parse(localStorage.getItem('muxSettings.v1') || '{}')).length)"));
        await Expect(l.Page.Locator(".did, .toast .link")).ToHaveCountAsync(0);
    });

    [BrowserFact]
    public Task AnAppsTheme_IsOnlyOnWhileChosen_FollowsEdits_AndLeavesWithItsApp() => Run(async l =>
    {
        Assert.Equal("3px", await l.Root("css.getPropertyValue('--radius').trim()"));  // listed, not worn
        await l.Ask(new { theme = "ocean" });
        var done = await l.Ask(new { theme = "Neon" });
        Assert.True(Ok(done), Text(done));
        Assert.DoesNotContain("hard to read", Text(done));
        Assert.Equal(("11px", "#101020"), (await l.Root("css.getPropertyValue('--radius').trim()"), await l.Root("css.getPropertyValue('--bg').trim()")));

        l.Css = ":root { --radius: 22px; }"; l.Rev++;                                  // the agent saves the file again
        l.Emit(new { type = "ui_themes_changed" }); l.Emit(new { type = "ui_apps_changed", name = "neon", rev = "r2", state = "on" });
        await l.Page.WaitForFunctionAsync("() => getComputedStyle(document.documentElement).getPropertyValue('--radius').trim() === '22px'");

        l.Css = null;                                                                  // the user deletes the app
        l.Emit(new { type = "ui_apps_changed", name = "neon", rev = "r3", state = "closed" });
        await l.Page.WaitForFunctionAsync("() => document.documentElement.dataset.theme === 'ocean'");
        Assert.Equal("3px", await l.Root("css.getPropertyValue('--radius').trim()"));
    });

    [BrowserFact]
    public Task AThemeThatTakesThePageAway_IsTakenOff_AndOneThatIsHardToReadIsReported() => Run(async l =>
    {
        foreach (var css in new[] { ".composer { display: none; }", "#app { opacity: 0; }", "body::after { content: ''; position: fixed; inset: 0; z-index: 9999; }" })
        {
            l.Css = css; l.Rev++;
            l.Emit(new { type = "ui_apps_changed", name = "neon", rev = "r" + l.Rev, state = "on" });
            await l.Page.WaitForTimeoutAsync(500);
            var no = await l.Ask(new { theme = "neon" });
            Assert.False(Ok(no), css);
            Assert.Contains("hides or covers", Text(no));
            Assert.Equal("gazette", await l.Root("root.dataset.theme"));
        }
        (l.Css, l.Vars, l.Rev) = (":root { }", """{ "--bg": "#101020", "--text": "#66668a", "--card": "#181830" }""", l.Rev + 1);
        l.Emit(new { type = "ui_apps_changed", name = "neon", rev = "r" + l.Rev, state = "on" });
        await l.Page.WaitForTimeoutAsync(500);
        var pale = await l.Ask(new { theme = "neon" });
        Assert.True(Ok(pale), Text(pale));
        Assert.Contains("hard to read", Text(pale));
        Assert.Contains("--text on --card", Text(pale));                               // also what is not on screen now
    });

    [BrowserFact]
    public Task OneUndo_TakesBackLookAndPanelsOfOneTurn() => Run(async l =>
    {
        l.Emit(new { type = "agent_turn_start", agent = "A" });
        l.Emit(new { type = "ext_layout", source = "agent", ops = new object[] { new { op = "open", panel = "files", side = "right" } } });
        await Expect(l.Page.Locator(".pane[data-panel=files]")).ToBeVisibleAsync();
        await l.Ask(new { theme = "nord" });
        await l.Ask(new { fontSize = 18 });
        l.Emit(new { type = "agent_turn_end", agent = "A" });
        Assert.True(Ok(await l.Ask(new { undo = true })));
        await Expect(l.Page.Locator(".pane[data-panel=files]")).ToHaveCountAsync(0);
        Assert.Equal("gazette", await l.Root("root.dataset.theme"));
    });

    [BrowserFact]
    public Task APanelTheAgentOpened_IsTakenBackFromTheBottomLine() => Run(async l =>
    {
        l.Emit(new { type = "agent_turn_start", agent = "A" });
        l.Emit(new { type = "ext_layout", source = "agent", ops = new object[] { new { op = "dock", panel = "files", side = "right" } } });
        await Expect(l.Page.Locator(".pane[data-panel=files]")).ToBeVisibleAsync();
        await Expect(l.Page.Locator(".did")).ToHaveCountAsync(0);                       // not while it still works
        l.Emit(new { type = "agent_turn_end", agent = "A" });
        await l.Page.Locator(".did .link").ClickAsync();
        await Expect(l.Page.Locator(".pane[data-panel=files]")).ToHaveCountAsync(0);
        l.Emit(new { type = "agent_turn_start", agent = "A" });
        l.Emit(new { type = "agent_turn_end", agent = "A" });
        await Expect(l.Page.Locator(".did")).ToHaveCountAsync(0);                       // nothing changed, nothing said
    });

    [BrowserFact]
    public Task SafeMode_ShowsTheStandardLook_AndForgetsNothing() => Run(async l =>
    {
        await l.Ask(new { theme = "neon" });
        await l.Page.GotoAsync(l.Page.Url + "&safe=1");
        await Expect(l.Page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        Assert.Equal("gazette", await l.Root("root.dataset.theme"));
        await l.Page.GotoAsync(l.Page.Url.Replace("&safe=1", ""));
        await l.Page.WaitForFunctionAsync("() => getComputedStyle(document.documentElement).getPropertyValue('--radius').trim() === '11px'");
    });
}
