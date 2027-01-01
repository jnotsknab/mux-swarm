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

    [BrowserTheory]
    [InlineData("""[{"op":"open"}]""")]
    [InlineData("""[{"op":"dock","side":"left"}]""")]
    [InlineData("""[{"op":"dock","panel":5,"side":"right"}]""")]
    [InlineData("""[{"op":"apply","layout":{"v":1,"cur":0,"next":1,"ws":[{"root":null},{},{},{}]}}]""")]
    [InlineData("""[{"op":"apply","space":{"root":{"split":"row","kids":[{"tabs":["chat"]},{"tabs":[null]}]}}}]""")]
    [InlineData("""[{"op":"max","panel":"nowhere"}]""")]
    public Task ADamagedLayoutOperation_LeavesThePageUsable_AlsoAfterAReload(string ops) => Run(async ui =>
    {
        ui.Emit(new { type = "ext_layout", ops = JsonSerializer.Deserialize<JsonElement>(ops) });
        ui.Emit(new { type = "ext_layout", ops = new[] { new { op = "open", panel = "log" } } });
        await Expect(ui.Page.Locator(".pane[data-panel=log]")).ToBeVisibleAsync();
        await Expect(ui.Box).ToBeVisibleAsync();
        await ui.Open();
        await Expect(ui.Box).ToBeVisibleAsync();
        await Expect(ui.Page.Locator(".pane[data-panel=log]")).ToBeVisibleAsync();
    });

    [BrowserTheory]
    [InlineData("s => { delete s.ws[0].floats; }")]
    [InlineData("s => { s.cur = 9; }")]
    [InlineData("s => { s.ws[0].root = { split: 'row', kids: [s.ws[0].root, { id: 'n9', tabs: null }] }; }")]
    [InlineData("s => { s.docks.left.tabs.push(null); s.docks.right = { tabs: null, open: true }; }")]
    [InlineData("s => { s.ws[0].floats = [{ panel: null }, { panel: 'log', x: 'a' }]; s.ws[0].max = 'gone'; }")]
    [InlineData("s => { s.ws[0].root = { split: 'row', kids: [s.ws[0].root, { id: 'n9', tabs: ['log'], active: 'log' }] }; }")]
    public Task ADamagedSavedLayout_StillShowsTheMessageBox(string damage) => Run(async ui =>
    {
        await ui.Page.EvaluateAsync($"() => {{ const s = JSON.parse(localStorage.getItem('muxui.layout')); ({damage})(s); window.__damaged = JSON.stringify(s); addEventListener('pagehide', () => localStorage.setItem('muxui.layout', window.__damaged)); }}");
        await ui.Open();
        await Expect(ui.Box).ToBeVisibleAsync();
        Assert.True((await ui.Box.BoundingBoxAsync())!.Width > 100);
    });

    [BrowserFact]
    public Task ReadingASoundLayout_ChangesNothing() => Run(async ui =>
    {
        var vectors = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "layout-vectors.json"));
        var result = await ui.Page.EvaluateAsync<string>("""
            async (text) => {
              const L = await import(document.querySelector('script[type=module]').src.replace('main.js', 'core/layout.js'));
              const plain = (v) => Array.isArray(v) ? v.map(plain) : v && typeof v === 'object'
                ? Object.fromEntries(Object.entries(v).filter(([, x]) => x != null).sort().map(([k, x]) => [k, plain(x)])) : v;
              let steps = 0;
              for (const run of JSON.parse(text)) for (const { op, state } of run) {
                const a = JSON.stringify(plain(L.read(state))), b = JSON.stringify(plain(state));
                if (a !== b) return `step ${steps} ${op}: ${b} became ${a}`;
                steps++;
              }
              return steps >= 900 ? 'same' : 'only ' + steps;
            }
            """, vectors);
        Assert.Equal("same", result);
    });

    [BrowserFact]
    public Task WhatIsTypedWhileAMessageIsOnItsWay_StaysInTheBox() => Run(async ui =>
    {
        ui.StatusDelay = 500;
        await ui.Box.FillAsync("first");
        await ui.Box.PressAsync("Enter");
        await ui.Box.PressSequentiallyAsync("and the next one");
        await ui.WaitForSent(1);
        await ui.Page.WaitForTimeoutAsync(200);
        Assert.Equal(["first"], ui.Sent);
        await Expect(ui.Box).ToHaveValueAsync("and the next one");
    });

    [BrowserFact]
    public Task AMessageThatCouldNotBeSent_ComesBackInFrontOfWhatWasTyped() => Run(async ui =>
    {
        ui.StatusDelay = 700;
        await ui.Box.FillAsync("first");
        await ui.Box.PressAsync("Enter");
        await ui.Box.PressSequentiallyAsync("second");
        await ui.Socket!.CloseAsync();
        await Expect(ui.Box).ToHaveValueAsync("first\nsecond");
        Assert.Empty(ui.Sent);
    });

    private static async Task Sources(Ui ui, Dictionary<string, string> files, List<string> puts, Func<int> delay)
    {
        object App(string name) => new { name, kind = "app", state = "on", rev = "1", errors = Array.Empty<string>(), components = Array.Empty<object>(), css = Array.Empty<string>(),
            themes = Array.Empty<object>(), commands = Array.Empty<object>(), tools = Array.Empty<string>(), process = false, reports = new { }, log = Array.Empty<string>() };
        await ui.Json("**/api/ext", () => JsonSerializer.Serialize(new { enabled = true, templates = Array.Empty<string>(), extensions = new[] { App("one"), App("two") } }));
        await ui.Json("**/api/gallery", () => "[]");
        await ui.Json("**/api/ext/*/files", () => """["view.js"]""");
        await ui.Page.RouteAsync("**/api/ext/*/file?*", async route =>
        {
            var name = new Uri(route.Request.Url).AbsolutePath.Split('/')[3];
            if (route.Request.Method == "PUT")
            {
                files[name] = route.Request.PostData ?? "";
                puts.Add(name + ":" + files[name]);
                await route.FulfillAsync(new() { ContentType = "application/json", Body = """{"ok":true}""" });
                return;
            }
            var text = files[name];
            if (delay() > 0) await Task.Delay(delay());
            await route.FulfillAsync(new() { ContentType = "text/plain", Body = text });
        });
    }

    /// <summary>One list with four headings; a closed copy of an extension that comes with Mux stays under "Included with Mux".</summary>
    [BrowserFact]
    public Task Extensions_AreOneListWithGroups() => Run(async ui =>
    {
        await ui.Panel("extensions");
        var side = ui.Page.Locator(".ext-side");
        await Expect(side.Locator("h3")).ToHaveTextAsync(["Open now", "Installed", "Included with Mux", "New extension"]);
        await Expect(side.Locator(".ext-list").Nth(0).Locator("b")).ToHaveTextAsync(["live"]);
        await Expect(side.Locator(".ext-list").Nth(1).Locator("b")).ToHaveTextAsync(["mine", "tool"]);
        await Expect(side.Locator(".gallery b")).ToHaveTextAsync(["Board", "Notes"]);
        await Expect(side.Locator("[aria-current=true]")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex("live"));
        await side.GetByRole(AriaRole.Button, new() { Name = "Details" }).ClickAsync();
        await Expect(ui.Page.Locator(".ext-main h2")).ToHaveTextAsync("board");
        await side.GetByRole(AriaRole.Button, new() { Name = "Ask the agent to build one" }).ClickAsync();
        await Expect(ui.Box).ToHaveValueAsync("Build an extension that ");
        Assert.DoesNotMatch(@"(?i)mini[- ]?app|ready-made|\bapps?\b(?!/)", await ui.Page.Locator(".ext").InnerTextAsync());
    }, async ui =>
    {
        object Row(string name, string kind, string state) => new { name, kind, state, rev = "1", errors = Array.Empty<string>(), components = Array.Empty<object>(), css = Array.Empty<string>(),
            themes = Array.Empty<object>(), commands = Array.Empty<object>(), tools = Array.Empty<string>(), process = false, reports = new { }, log = Array.Empty<string>() };
        await ui.Json("**/api/ext", () => JsonSerializer.Serialize(new { enabled = true, templates = new[] { "blank" }, extensions = new[] { Row("board", "app", "closed"), Row("live", "app", "on"), Row("mine", "app", "closed"), Row("tool", "extension", "on") } }));
        await ui.Json("**/api/gallery", () => """[{"name":"board","title":"Board","description":"Cards.","state":"closed","update":false},{"name":"notes","title":"Notes","description":"Text.","state":"new","update":false}]""");
    });

    private static async Task EditSource(Ui ui, string app)
    {
        await ui.Panel("extensions");
        await ui.Page.Locator(".ext-list button", new() { HasText = app }).ClickAsync();
        await ui.Page.Locator(".ext-main").GetByRole(AriaRole.Button, new() { Name = "Source" }).ClickAsync();
        await Expect(ui.Page.Locator(".source b")).ToHaveTextAsync("apps/" + app);
    }

    [BrowserFact]
    public async Task Source_IsNotSavedBeforeItIsLoaded()
    {
        var files = new Dictionary<string, string> { ["one"] = "original", ["two"] = "other" };
        var puts = new List<string>();
        await Run(async ui =>
        {
            await EditSource(ui, "one");
            var text = ui.Page.Locator(".source textarea");
            await text.PressAsync("Control+s");
            await Expect(text).ToHaveValueAsync("original");
            Assert.Empty(puts);
        }, ui => Sources(ui, files, puts, () => 1200));
    }

    [BrowserFact]
    public async Task Source_KeepsUnsavedText_AndDoesNotOverwriteANewerFile()
    {
        var files = new Dictionary<string, string> { ["one"] = "original", ["two"] = "other" };
        var puts = new List<string>();
        await Run(async ui =>
        {
            var text = ui.Page.Locator(".source textarea");
            await EditSource(ui, "one");
            await Expect(text).ToHaveValueAsync("original");
            await text.FillAsync("mine");
            await EditSource(ui, "two");
            await Expect(text).ToHaveValueAsync("other");
            await EditSource(ui, "one");
            await Expect(text).ToHaveValueAsync("mine");

            files["one"] = "from the agent";
            await text.PressAsync("Control+s");
            var conflict = ui.Page.Locator(".source [role=alert]");
            await Expect(conflict).ToContainTextAsync("changed on disk");
            Assert.Empty(puts);
            await conflict.GetByRole(AriaRole.Button, new() { Name = "Overwrite" }).ClickAsync();
            await Expect(conflict).ToHaveCountAsync(0);
            Assert.Equal(["one:mine"], puts);

            await text.FillAsync("mine two");
            await text.PressAsync("Control+s");
            await Expect(ui.Page.Locator(".source")).ToContainTextAsync("Saved.");
            await ui.Page.GetByRole(AriaRole.Button, new() { Name = "Undo last save" }).ClickAsync();
            await Expect(text).ToHaveValueAsync("mine");
            Assert.Equal(["one:mine", "one:mine two", "one:mine"], puts);
        }, ui => Sources(ui, files, puts, () => 0));
    }

    [BrowserFact]
    public async Task TheConfigEditor_DoesNotUndoAChangeMadeSinceItWasOpened()
    {
        var disk = """{"model":"a"}""";
        var puts = new List<string>();
        await Run(async ui =>
        {
            await ui.Panel("settings");
            await ui.Page.GetByRole(AriaRole.Searchbox, new() { Name = "Search settings" }).FillAsync("config.json");
            var text = ui.Page.Locator("textarea.cfg-text").First;
            await Expect(text).ToHaveValueAsync(disk);
            disk = """{"model":"b"}""";
            await text.FillAsync("""{"model":"a","mine":1}""");
            await text.PressAsync("Control+s");
            var conflict = ui.Page.Locator(".cfg [role=alert]").First;
            await Expect(conflict).ToContainTextAsync("changed on disk");
            Assert.Empty(puts);
            await conflict.GetByRole(AriaRole.Button, new() { Name = "Load from disk" }).ClickAsync();
            await ui.Page.Locator("dialog").GetByRole(AriaRole.Button, new() { Name = "Load from disk" }).ClickAsync();
            await Expect(text).ToHaveValueAsync("""{"model":"b"}""");
            await text.FillAsync("""{"model":"b","mine":1}""");
            await text.PressAsync("Control+s");
            await Expect(ui.Page.Locator(".toasts")).ToContainTextAsync("saved");
            Assert.Equal(["""{"model":"b","mine":1}"""], puts);
        }, async ui =>
        {
            await ui.Json("**/api/config", () => """{"serve":{"configExposed":true,"editable":true}}""");
            await ui.Page.RouteAsync("**/api/config-files/*", route =>
            {
                if (route.Request.Method == "PUT")
                {
                    disk = JsonDocument.Parse(route.Request.PostData!).RootElement.GetProperty("content").GetString()!;
                    puts.Add(disk);
                }
                return route.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(new { exists = true, content = disk }) });
            });
        });
    }

    [BrowserTheory]
    [InlineData("MacIntel", false)]
    [InlineData("Win32", true)]
    public Task OptionKeys_BelongToThePersonTyping_OnAMac(string platform, bool taken) => Run(async ui =>
    {
        await ui.Box.FocusAsync();
        var prevented = await ui.Page.EvaluateAsync<bool[]>("""
            () => [['@', 'KeyL'], ['ArrowLeft', 'ArrowLeft'], ['x', 'Digit1'], ['«', 'KeyQ']].map(([key, code]) =>
              !document.querySelector('[data-mux=composer-input]').dispatchEvent(new KeyboardEvent('keydown', { key, code, altKey: true, bubbles: true, cancelable: true, composed: true })))
            """);
        Assert.All(prevented, p => Assert.Equal(taken, p));
        await ui.Page.WaitForTimeoutAsync(300);
        if (!taken) await Expect(ui.Box).ToBeVisibleAsync();
        // Outside a field the shortcuts work everywhere.
        Assert.True(await ui.Page.EvaluateAsync<bool>("() => !document.body.dispatchEvent(new KeyboardEvent('keydown', { key: '2', code: 'Digit2', altKey: true, bubbles: true, cancelable: true }))"));
    }, script: $"Object.defineProperty(navigator, 'platform', {{ get: () => '{platform}' }})");

    [BrowserTheory]
    [InlineData("muxSettings.v1", """{"customFonts":[{"name":"Broken"},null]}""")]
    [InlineData("muxSettings.v1", """{"customFonts":"none"}""")]
    [InlineData("muxui.files.tabs", "[null]")]
    [InlineData("muxui.files.tabs", "{}")]
    [InlineData("muxui.pins", "null")]
    [InlineData("muxCmdHistory.v1", """{"a":1}""")]
    public Task ADamagedStoredValue_DoesNotStopThePage(string key, string value) => Run(async ui =>
    {
        await ui.Box.FillAsync("hello");
        await ui.Box.PressAsync("Enter");
        await ui.WaitForSent(1);
        Assert.Equal(["hello"], ui.Sent);
        await Expect(ui.Box).ToHaveValueAsync("");
    }, script: $"localStorage.setItem({JsonSerializer.Serialize(key)}, {JsonSerializer.Serialize(value)})");

    [BrowserFact]
    public Task EscOfAnInputMethod_DoesNotStopTheTurn() => Run(async ui =>
    {
        ui.Emit(new { type = "agent_turn_start", agent = "MuxAgent" });
        await Expect(ui.Page.Locator(".composer .stop")).ToBeVisibleAsync();
        const string Esc = "(e, composing) => e.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', isComposing: composing, bubbles: true, cancelable: true }))";
        await ui.Box.EvaluateAsync(Esc, true);
        await ui.Page.WaitForTimeoutAsync(200);
        Assert.Empty(ui.Sent);
        await ui.Box.EvaluateAsync(Esc, false);
        await ui.WaitForSent(1);
        Assert.Equal(["__CANCEL__"], ui.Sent);
    });

    [BrowserFact]
    public async Task ACommand_IsNotTheAnswerToAQuestion()
    {
        await Run(async ui =>
        {
            ui.Emit(new { type = "input_request", prompt = "Which folder?" });
            await Expect(ui.Page.Locator("[data-mux=ask]")).ToBeVisibleAsync();
            await ui.Page.Locator(".ses").First.ClickAsync();
            await ui.Page.Locator(".thead.saved").GetByRole(AriaRole.Button, new() { Name = "Resume" }).First.ClickAsync();
            await Expect(ui.Page.Locator(".toasts")).ToContainTextAsync("Answer or cancel it first");
            await ui.Box.FillAsync("/compact ");
            await ui.Box.PressAsync("Enter");
            await ui.Page.WaitForTimeoutAsync(300);
            Assert.Empty(ui.Sent);
            await Expect(ui.Box).ToHaveValueAsync("/compact ");
            await ui.Box.FillAsync("/srv/data");          // a path is an answer
            await ui.Box.PressAsync("Enter");
            await ui.WaitForSent(1);
            Assert.Equal(["/srv/data"], ui.Sent);
        }, async ui =>
        {
            await ui.Json("**/api/sessions", () => """{"items":[{"name":"2026-01-02_10-00-00","mtime":"2026-01-02T10:00:00Z","turnCount":2,"sizeBytes":9999999,"tag":"Old talk"}]}""");
            await ui.Json("**/api/download/sessions/**", () => "{}");
            await ui.Json("**/api/commands*", () => """{"items":[{"cmd":"/compact","desc":"Compact","scope":"session","inSessionSafe":true}]}""");
        });
    }
}
