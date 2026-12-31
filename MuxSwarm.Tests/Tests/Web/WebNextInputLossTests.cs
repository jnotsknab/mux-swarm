using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>What the user typed, answered, edited or arranged is neither lost nor used for something else.</summary>
[Collection("ConsoleState")]
public sealed class WebNextInputLossTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private sealed record Ctx(IPage Page, List<string> Sent, Func<IWebSocketRoute> Socket)
    {
        public ILocator Box => Page.Locator("[data-mux=composer-input]");
        public void Emit(object e) => Socket().Send(JsonSerializer.Serialize(e));
        public Task Open(string panel) => Page.EvaluateAsync($"dispatchEvent(new CustomEvent('mux:open-panel', {{ detail: '{panel}' }}))");
    }

    private static Task Json(IRoute route, object body) => route.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(body) });

    private async Task Run(Func<Ctx, Task> body, string? init = null, Func<IPage, Task>? routes = null, int statusDelay = 0)
    {
        await using var serve = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync();
        context.SetDefaultTimeout(10_000);
        if (init is not null) await context.AddInitScriptAsync(init);
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        IWebSocketRoute? socket = null;
        List<string> sent = [];
        await page.RouteWebSocketAsync(url => url.Contains("replay=all"), s =>
        {
            socket = s;
            s.OnMessage(frame => sent.Add(frame.Text ?? ""));
            s.Send("""{"type":"replay_start"}""");
            s.Send("""{"type":"replay_end"}""");
        });
        await page.RouteAsync("**/api/status*", async route =>
        {
            await Task.Delay(statusDelay);
            await Json(route, new { mode = "agent", agent = "MuxAgent", model = "m" });
        });
        if (routes is not null) await routes(page);
        await page.GotoAsync(serve.Url + "/?ui=next");
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        for (var i = 0; i < 100 && socket is null; i++) await page.WaitForTimeoutAsync(50);
        await body(new Ctx(page, sent, () => socket!));
        Assert.Empty(errors);
    }

    private static async Task Until(IPage page, Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++) await page.WaitForTimeoutAsync(50);
        Assert.True(done());
    }

    private static readonly string[] BadOperations =
    [
        """{"op":"open"}""",
        """{"op":"dock","side":"left"}""",
        """{"op":"dock","panel":5,"side":"right"}""",
        """{"op":"apply","layout":{"v":1,"cur":0,"next":1,"ws":[{"root":null},{},{},{}]}}""",
    ];

    [BrowserFact]
    public async Task ABadLayoutOperation_ChangesNothing_AndAReloadStillShowsThePage()
    {
        foreach (var op in BadOperations) await Run(async c =>
    {
        c.Socket().Send($$"""{"type":"ext_layout","source":"test","ops":[{{op}}]}""");
        c.Emit(new { type = "error", message = "after it" });
        await Expect(c.Page.Locator("[data-mux=transcript]")).ToContainTextAsync("after it");
        await Expect(c.Box).ToBeVisibleAsync();
        await c.Page.ReloadAsync();
        await Expect(c.Page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        await Expect(c.Box).ToBeVisibleAsync();
    });
    }

    private static readonly string[] DamagedLayouts =
    [
        """{"v":1,"next":2,"cur":0,"ws":[{"root":{"id":"n1","tabs":["chat"],"active":"chat"}},{},{},{}]}""",                                             // no floats, no docks
        """{"v":1,"next":2,"cur":9,"ws":[{"root":{"id":"n1","tabs":["chat",null],"active":"chat"},"floats":[]},{},{},{}]}""",
        """{"v":1,"cur":0,"ws":[{"root":{"split":"row","kids":[{"id":"n1","tabs":["chat"]},{"id":"n1","tabs":["log"]}]},"floats":[{"panel":"files","x":null}]},{},{},{}],"docks":{"left":{"tabs":null,"open":true}}}""",
        """{"v":1,"next":1,"cur":0,"ws":[{"root":{"id":"n1","tabs":null},"floats":[]},{},{},{}]}""",
    ];

    [BrowserFact]
    public async Task ADamagedSavedLayout_StillShowsThePage()
    {
        foreach (var layout in DamagedLayouts) await Run(async c =>
    {
        await Expect(c.Box).ToBeVisibleAsync();
        var box = (await c.Page.Locator(".pane[data-panel=chat]").BoundingBoxAsync())!;
        Assert.True(box.Width > 200 && box.Height > 200, $"{box.Width} x {box.Height}");
    }, $"if (!sessionStorage.seeded) {{ sessionStorage.seeded = 1; localStorage.setItem('muxui.layout', {JsonSerializer.Serialize(layout)}); }}");
    }

    [BrowserFact]
    public Task ADoubleClickOnAnAnswer_AnswersOnlyThatQuestion() => Run(async c =>
    {
        c.Emit(new { type = "confirm_request", prompt = "Harmless?" });
        var ask = c.Page.Locator("[data-mux=ask]");
        await ask.GetByRole(AriaRole.Button, new() { Name = "Yes" }).EvaluateAsync("b => { b.click(); b.click(); }");
        await ask.EvaluateAsync("a => { for (let i = 0; i < 3; i++) a.dispatchEvent(new KeyboardEvent('keydown', { key: '1', bubbles: true })); }");
        await Until(c.Page, () => c.Sent.Count > 0);
        c.Emit(new { type = "user_input", text = "y" });
        c.Emit(new { type = "confirm_request", prompt = "Delete all?" });
        await Expect(ask).ToContainTextAsync("Delete all?");
        Assert.Equal(["y"], c.Sent);
        await ask.GetByRole(AriaRole.Button, new() { Name = "No" }).ClickAsync();   // the next question can be answered
        await Until(c.Page, () => c.Sent.Count == 2);
        Assert.Equal(["y", "n"], c.Sent);
    });

    [BrowserFact]
    public Task OnAMac_OptionTypesInTheMessageBox() => Run(async c =>
    {
        await c.Box.FocusAsync();
        const string press = """
            (el, [key, code]) => { const e = new KeyboardEvent('keydown', { key, code, altKey: true, bubbles: true, cancelable: true }); el.dispatchEvent(e); return e.defaultPrevented; }
            """;
        foreach (var (key, code) in new[] { ("@", "KeyL"), ("ArrowLeft", "ArrowLeft"), ("\u0153", "KeyQ") })
            Assert.False(await c.Box.EvaluateAsync<bool>(press, new[] { key, code }), key);
        await Expect(c.Box).ToBeVisibleAsync();
        Assert.True(await c.Page.Locator("body").EvaluateAsync<bool>(press, new[] { "2", "Digit2" }));   // outside a field they work
    }, "Object.defineProperty(navigator, 'platform', { get: () => 'MacIntel' });");

    [BrowserFact]
    public Task TextTypedWhileAMessageIsOnItsWay_StaysInTheBox() => Run(async c =>
    {
        await c.Box.FillAsync("first");
        await c.Box.PressAsync("Enter");
        await c.Box.PressSequentiallyAsync(" and the next one");
        await Until(c.Page, () => c.Sent.Contains("first"));
        await Expect(c.Box).ToHaveValueAsync(" and the next one");
    }, statusDelay: 700);

    [BrowserFact]
    public async Task TheSourcePanel_WaitsForTheFile_KeepsEdits_AndAsksBeforeOverwriting()
    {
        var disk = new Dictionary<string, string> { ["one/view.js"] = "from disk", ["two/view.js"] = "second" };
        List<string> puts = [];
        var gate = new TaskCompletionSource();
        object Ext(string name) => new { name, kind = "app", state = "on", version = "1", rev = "1", errors = Array.Empty<string>(), log = Array.Empty<string>(), css = Array.Empty<string>(),
            themes = Array.Empty<object>(), tools = Array.Empty<string>(), components = Array.Empty<object>(), commands = Array.Empty<object>(), reports = new { }, process = false };
        await Run(async c =>
        {
            async Task Source(string name)
            {
                await c.Open("extensions");
                await c.Page.Locator(".ext-list button", new() { HasText = name }).ClickAsync();
                await c.Page.Locator(".ext-main").GetByRole(AriaRole.Button, new() { Name = "Source" }).ClickAsync();
            }
            var text = c.Page.Locator(".source textarea");
            await Source("one");
            await Expect(text).ToHaveAttributeAsync("aria-label", "Source of view.js");
            await text.PressAsync("Control+s");
            await c.Page.WaitForTimeoutAsync(300);
            Assert.Empty(puts);                                  // nothing was loaded yet: an empty file must not be saved
            gate.SetResult();
            await Expect(text).ToHaveValueAsync("from disk");

            await text.FillAsync("my edit");
            await Source("two");
            await Expect(text).ToHaveValueAsync("second");
            await Source("one");
            await Expect(text).ToHaveValueAsync("my edit");

            disk["one/view.js"] = "the agent's edit";
            await text.PressAsync("Control+s");
            var dialog = c.Page.Locator("dialog[open]");
            await Expect(dialog).ToContainTextAsync("changed since it was opened");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();
            Assert.Equal("the agent's edit", disk["one/view.js"]);
            await Expect(text).ToHaveValueAsync("my edit");
            await text.PressAsync("Control+s");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Overwrite" }).ClickAsync();
            await Until(c.Page, () => puts.Count == 1);
            Assert.Equal("my edit", disk["one/view.js"]);
        }, routes: async page =>
        {
            await page.RouteAsync("**/api/ext", r => Json(r, new { enabled = true, appsDir = "", templates = Array.Empty<string>(), extensions = new[] { Ext("one"), Ext("two") } }));
            await page.RouteAsync("**/api/ext/*/files", r => Json(r, new[] { "view.js" }));
            await page.RouteAsync("**/api/ext/*/file?*", async r =>
            {
                var key = r.Request.Url.Split("/api/ext/")[1].Split('/')[0] + "/view.js";
                if (r.Request.Method == "PUT") { puts.Add(key); disk[key] = r.Request.PostData ?? ""; await Json(r, new { ok = true }); return; }
                await gate.Task;
                await r.FulfillAsync(new() { ContentType = "text/plain", Body = disk[key] });
            });
        });
    }

    [BrowserFact]
    public async Task TheConfigEditor_AsksBeforeItOverwritesANewerFile()
    {
        var disk = """{"model":"old"}""";
        await Run(async c =>
        {
            await c.Open("settings");
            await c.Page.GetByRole(AriaRole.Button, new() { Name = "Server and updates" }).ClickAsync();
            var text = c.Page.Locator(".cfg-text");
            await Expect(text).ToHaveValueAsync(disk);
            disk = """{"model":"changed-later"}""";
            await text.FillAsync("""{"model":"old","mine":1}""");
            await text.PressAsync("Control+s");
            var dialog = c.Page.Locator("dialog[open]");
            await Expect(dialog).ToContainTextAsync("changed since it was opened");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();
            await Expect(c.Page.Locator(".cfg [role=status]")).ToContainTextAsync("Not saved");
            Assert.Contains("changed-later", disk);
            await text.PressAsync("Control+s");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Overwrite" }).ClickAsync();
            await Until(c.Page, () => disk.Contains("mine"));
        }, routes: async page =>
        {
            await page.RouteAsync("**/api/config", r => Json(r, new { serve = new { configExposed = true, editable = true } }));
            await page.RouteAsync("**/api/config-files/*", async r =>
            {
                if (r.Request.Method == "PUT") disk = JsonDocument.Parse(r.Request.PostData!).RootElement.GetProperty("content").GetString()!;
                await Json(r, new { which = "config", exists = true, content = disk, saved = true, note = "Saved." });
            });
        });
    }
}
