using System.Globalization;
using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>Borders follow the pointer, lists are solid, and signs say what really happened. The engine side is scripted.</summary>
[Collection("ConsoleState")]
public sealed class WebNextTweakTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private const string Serve = """{"port":1,"accessFromPage":true,"authRequired":true}""";

    private async Task Run(Func<IPage, Action<object>, Task> body, Dictionary<string, string>? storage = null, object[]? events = null, string serve = Serve,
        object? status = null, int width = 1440, bool phone = false)
    {
        await using var server = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = phone ? 844 : 900 }, IsMobile = phone, HasTouch = phone });
        context.SetDefaultTimeout(10_000);
        await context.AddInitScriptAsync($"if (!localStorage.getItem('__seeded')) {{ localStorage.setItem('__seeded', '1'); for (const [k, v] of Object.entries({JsonSerializer.Serialize(storage ?? [])})) localStorage.setItem(k, v); }}");
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        IWebSocketRoute? socket = null;
        await page.RouteWebSocketAsync(url => url.Contains("replay=all"), s =>
        {
            s.OnMessage(_ => { });
            s.Send("""{"type":"replay_start"}""");
            foreach (var e in events ?? []) s.Send(JsonSerializer.Serialize(e));
            s.Send("""{"type":"replay_end"}""");
            socket = s;
        });
        Task Json(string url, string text) => page.RouteAsync(url, r => r.FulfillAsync(new() { ContentType = "application/json", Body = text }));
        await Json("**/api/status*", JsonSerializer.Serialize(status ?? new { mode = "agent", agent = "MuxAgent", model = "m" }));
        await Json("**/api/config", $$"""{"serve":{{serve}}}""");
        await Json("**/api/commands", """{"items":[{"cmd":"/help","desc":"Help"},{"cmd":"/compact","desc":"Compact"}]}""");
        await page.GotoAsync(server.Url + "/?ui=next");
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        for (var i = 0; i < 100 && socket is null; i++) await page.WaitForTimeoutAsync(50);
        await page.WaitForTimeoutAsync(300);
        await body(page, e => socket!.Send(JsonSerializer.Serialize(e)));
        Assert.Empty(errors);
    }

    private static Task Panel(IPage page, string id) => page.EvaluateAsync("id => dispatchEvent(new CustomEvent('mux:open-panel', { detail: id }))", id);

    private static string Layout(double left = .22, string right = "null", double rightSize = .28, string bottom = "null") => string.Create(CultureInfo.InvariantCulture, $$"""
        {"v":1,"next":5,"cur":0,"ws":[{"root":{"id":"n1","tabs":["chat"],"active":"chat"},"floats":[],"max":null,"focus":"chat"},{"root":null,"floats":[],"max":null,"focus":null},
        {"root":null,"floats":[],"max":null,"focus":null},{"root":null,"floats":[],"max":null,"focus":null}],"docks":{"left":{"tabs":["sessions"],"active":"sessions","size":{{left}},"open":true},
        "right":{"tabs":[{{(right == "null" ? "" : right)}}],"active":{{right}},"size":{{rightSize}},"open":{{(right == "null" ? "false" : "true")}}},
        "bottom":{"tabs":[{{(bottom == "null" ? "" : bottom)}}],"active":{{bottom}},"size":0.3,"open":{{(bottom == "null" ? "false" : "true")}} } } }
        """);

    private static async Task<double> Border(IPage page, string side)
    {
        var b = (await page.Locator($".sash[aria-label='Resize the {side} dock']").BoundingBoxAsync())!;
        return side == "bottom" ? b.Y + b.Height / 2 : b.X + b.Width / 2;
    }

    private static async Task<double> Width(IPage page, string panel) => (await page.Locator($".pane[data-panel={panel}]").BoundingBoxAsync())!.Width;

    [BrowserTheory]
    [InlineData("right", -150)]
    [InlineData("bottom", -100)]
    public Task DraggingAnotherDock_LeavesTheFoldedSidebarFolded(string side, int by) => Run(async (page, _) =>
    {
        double at = await Border(page, side), sidebar = await Width(page, "sessions");
        float x = side == "bottom" ? 700 : (float)at, y = side == "bottom" ? (float)at : 400;
        await page.Mouse.MoveAsync(x, y);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(side == "bottom" ? x : x + by, side == "bottom" ? y + by : y, new() { Steps = 6 });
        Assert.InRange(await Border(page, side), at + by - 2, at + by + 2);
        await page.Mouse.UpAsync();
        Assert.Equal(sidebar, await Width(page, "sessions"));
        Assert.True(sidebar < 60);
    }, new() { ["muxui.collapsed"] = "true", ["muxui.layout"] = side == "bottom" ? Layout(bottom: "\"log\"") : Layout(right: "\"log\"") });

    [BrowserTheory]
    [InlineData("right", 1440)]
    [InlineData("left", 1440)]
    [InlineData("right", 900)]
    public Task ABorderAtItsLimit_AnswersAtOnceWhenTheDragTurnsBack(string side, int width) => Run(async (page, _) =>
    {
        int grow = side == "left" ? 1 : -1;
        var x = (float)await Border(page, side);
        await page.Mouse.MoveAsync(x, 400);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(x += 900 * grow, 400, new() { Steps = 12 });
        var limit = await Border(page, side);
        Assert.True(await Width(page, "chat") >= 340, "the conversation is too narrow to read");
        if (width == 1440) Assert.True(await Width(page, side == "left" ? "sessions" : "log") > 560, "the dock stops too early");
        await page.Mouse.MoveAsync(x - 60 * grow, 400, new() { Steps = 4 });
        Assert.InRange(await Border(page, side), limit - 60 * grow - 3, limit - 60 * grow + 3);
        await page.Mouse.UpAsync();
        var drawn = await Width(page, side == "left" ? "sessions" : "log");
        var stored = await page.EvaluateAsync<double>("side => JSON.parse(localStorage.getItem('muxui.layout')).docks[side].size * innerWidth", side);
        Assert.InRange(stored, drawn - 2, drawn + 14);   // a dock with a frame keeps a gutter beside its panel
    }, new() { ["muxui.layout"] = side == "left" ? Layout() : Layout(right: "\"log\"") }, width: width);

    private static string Beside() => Layout(right: "\"log\"").Replace("{\"id\":\"n1\",\"tabs\":[\"chat\"],\"active\":\"chat\"},\"floats\":[]",
        "{\"id\":\"n1\",\"tabs\":[\"chat\"],\"active\":\"chat\"},\"floats\":[{\"panel\":\"files\",\"x\":0.1,\"y\":0.1,\"w\":0.5,\"h\":0.5}]", StringComparison.Ordinal);

    [BrowserTheory]
    [InlineData(".sash[aria-label='Resize the right dock']")]
    [InlineData(".sash[aria-label='Resize the left dock']")]
    [InlineData(".corner")]
    [InlineData(".tab[data-tab=files]")]
    public Task ADrag_DrawsOncePerFrame_LeavesThePanelsAlone_AndIsWrittenOnce(string handle) => Run(async (page, _) =>
    {
        await page.WaitForTimeoutAsync(900);
        var sent = 0;
        page.Request += (_, r) => { if (r.Url.Contains("/api/layout/state")) Interlocked.Increment(ref sent); };
        await page.EvaluateAsync("""
            () => {
              const n = window.__n = { stored: 0, drawn: 0, inside: 0 }, set = Storage.prototype.setItem;
              Storage.prototype.setItem = function (k, v) { if (k === 'muxui.layout') n.stored++; return set.call(this, k, v); };
              new MutationObserver(l => { n.drawn += l.some(m => m.attributeName === 'style' && m.target.matches('.pane')); n.inside += l.filter(m => m.target.closest?.('.pane') && !m.target.matches('.pane')).length; })
                .observe(document.querySelector('.ws'), { subtree: true, childList: true, attributes: true, characterData: true });
            }
            """);
        var b = (await page.Locator(handle).BoundingBoxAsync())!;
        float x = b.X + b.Width / 2, y = b.Y + Math.Min(b.Height / 2, 300);
        await page.Mouse.MoveAsync(x, y);
        await page.Mouse.DownAsync();
        await page.WaitForTimeoutAsync(200);
        // Forty moves before the next frame, which is what a fast mouse does to a busy page.
        var during = await page.EvaluateAsync<int[]>("""
            async ([x, y]) => {
              const n = window.__n; n.drawn = n.inside = n.stored = 0;
              const at = document.elementFromPoint(x, y);
              for (let i = 1; i <= 40; i++) { at.dispatchEvent(new PointerEvent('pointermove', { bubbles: true, pointerId: 1, clientX: x - i, clientY: y + i })); await 0; }
              await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
              return [n.drawn, n.inside, n.stored];
            }
            """, new[] { x, y });
        Assert.Equal([1, 0, 0], during);
        await page.Mouse.MoveAsync(x - 50, y + 40);
        await page.Mouse.UpAsync();
        await page.WaitForTimeoutAsync(900);
        Assert.Equal(1, await page.EvaluateAsync<int>("() => window.__n.stored"));
        Assert.Equal(1, sent);
    }, new() { ["muxui.layout"] = Beside() });

    [BrowserTheory]
    [InlineData(".sash[aria-label='Resize the right dock']")]
    [InlineData(".corner")]
    [InlineData(".tab[data-tab=files]")]
    public Task ADrag_EndsWithEscapeOrOutsideTheWindow(string handle) => Run(async (page, _) =>
    {
        const string kept = "() => localStorage.getItem('muxui.layout')";
        var panel = page.Locator(handle.Contains("dock") ? ".pane[data-panel=log]" : ".pane[data-panel=files]");
        async Task Drag(Func<Task> end)
        {
            var b = (await page.Locator(handle).BoundingBoxAsync())!;
            float x = b.X + b.Width / 2, y = b.Y + Math.Min(b.Height / 2, 300);
            await page.Mouse.MoveAsync(x, y);
            await page.Mouse.DownAsync();
            await page.Mouse.MoveAsync(x - 60, y + 30, new() { Steps = 4 });
            await page.WaitForTimeoutAsync(60);
            await end();
            await page.WaitForTimeoutAsync(300);
            await Expect(page.Locator(".ws.held")).ToHaveCountAsync(0);
        }
        var before = (await panel.BoundingBoxAsync())!;
        var saved = await page.EvaluateAsync<string>(kept);
        await Drag(async () => { await page.Keyboard.PressAsync("Escape"); await page.Mouse.UpAsync(); });
        Assert.Equal((before.X, before.Y, before.Width, before.Height), ((await panel.BoundingBoxAsync())! is var a ? (a.X, a.Y, a.Width, a.Height) : default));
        Assert.Equal(saved, await page.EvaluateAsync<string>(kept));
        await Drag(async () => { await page.Mouse.MoveAsync(600, -40); await page.Mouse.UpAsync(); });
        Assert.NotEqual(saved, await page.EvaluateAsync<string>(kept));
    }, new() { ["muxui.layout"] = Beside() });

    [BrowserFact]
    public Task ALongList_IsLaidOutInGroups_AndEveryRowIsThere() => Run(async (page, _) =>
    {
        var items = Enumerable.Range(0, 500).Select(i => new { name = $"file-{i:000}.ts", path = $"file-{i:000}.ts", isDir = false, size = 10 });
        await page.RouteAsync("**/api/list/sandbox*", r => r.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(new { items }) }));
        await Panel(page, "files");
        await Expect(page.Locator(".f-row")).ToHaveCountAsync(500);
        Assert.Equal("auto", await page.Locator(".f-list > .rows").First.EvaluateAsync<string>("e => getComputedStyle(e).contentVisibility"));
        Assert.InRange(await page.Locator(".f-list > .rows").CountAsync(), 5, 20);
        await page.Locator(".f-row").Last.ScrollIntoViewIfNeededAsync();
        await Expect(page.Locator(".f-row").Last).ToBeInViewportAsync();
    });

    /// <summary>A size is written to the style attribute with every frame of a drag. A rule that looks at that attribute, or that searches
    /// the content of a panel, makes the browser go through the whole page each time.</summary>
    [Fact]
    public void Stylesheets_DoNotSearchThePage_WhenASizeChanges()
    {
        var folder = Path.Combine(FakeServe.RepoRoot(), "WebUi", "public");
        foreach (var file in Directory.GetFiles(folder, "*.css"))
        {
            var css = File.ReadAllText(file);
            Assert.DoesNotContain("[style", css);
            Assert.DoesNotMatch(@"\.(pane|frame|chat|ws)(\[[^\]]*\])?:has\(", css);
        }
    }

    [BrowserFact]
    public Task ADragOverAFrame_KeepsThePointer() => Run(async (page, _) =>
    {
        await page.EvaluateAsync("() => { const f = document.createElement('iframe'); f.srcdoc = 'x'; document.querySelector('.pane[data-panel=log]').append(f); }");
        var x = (float)await Border(page, "right");
        await page.Mouse.MoveAsync(x, 400);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(x + 40, 400, new() { Steps = 3 });
        Assert.Equal("none", await page.Locator("iframe").EvaluateAsync<string>("f => getComputedStyle(f).pointerEvents"));
        await page.Mouse.UpAsync();
        await Expect(page.Locator("iframe")).ToHaveCSSAsync("pointer-events", "auto");
    }, new() { ["muxui.layout"] = Layout(right: "\"log\"") });

    [BrowserFact]
    public Task AnEmptyPanel_KeepsItsButtonUnderItsText() => Run(async (page, _) =>
    {
        await Panel(page, "workspace");
        var blank = page.Locator("[data-mux=files-workspace] .blank");
        await Expect(blank).ToBeVisibleAsync();
        await page.WaitForTimeoutAsync(400);
        Assert.InRange(await blank.EvaluateAsync<double>("b => b.querySelector('.row').getBoundingClientRect().top - b.querySelector('p').getBoundingClientRect().bottom"), 4, 24);
    });

    [BrowserTheory]
    [InlineData(false, 14, 15)]
    [InlineData(false, 18, 19.29)]
    [InlineData(true, 14, 16)]
    public Task TheMessageBox_HasTheSizeOfTheInterface(bool phone, int setting, double expected) => Run(async (page, _) =>
    {
        var size = await page.Locator("[data-mux=composer-input]").EvaluateAsync<double>("e => parseFloat(getComputedStyle(e).fontSize)");
        Assert.InRange(size, expected - .1, expected + .1);
    }, new() { ["muxSettings.v1"] = $$"""{"uiFontSize":{{setting}}}""" }, width: phone ? 390 : 1440, phone: phone);

    [BrowserTheory]
    [InlineData(150_000, "Cached 150,000 Free 800,000")]
    [InlineData(0, "Free 800,000")]
    public Task TheContextView_ShowsWhatIsCachedAndWhatIsFree(int cached, string rows) => Run(async (page, _) =>
    {
        await page.Locator(".gauge").First.ClickAsync();
        var body = page.Locator(".ctx-body");
        await Expect(body).ToBeVisibleAsync();
        Assert.Equal(rows, await body.Locator("dl").EvaluateAsync<string>("e => [...e.querySelectorAll('dt, dd')].map(x => x.textContent.trim()).join(' ')"));
        await Expect(body.GetByRole(AriaRole.Button)).ToHaveTextAsync(["Compact now", "Details"]);
        await Expect(body.Locator("p")).ToHaveCountAsync(1);
        var words = await body.Locator("[role=meter]").GetAttributeAsync("aria-valuetext");
        Assert.Equal($"200k of 1M tokens.{(cached > 0 ? " Cached 150,000." : "")} Free 800,000.", words);
    }, events: [new { type = "agent_turn_start", agent = "MuxAgent" }, new { type = "agent_turn_end", agent = "MuxAgent" },
        new { type = "debug", message = $"Total Tokens: 200,000 - Cached Tokens: {cached.ToString("N0", CultureInfo.InvariantCulture)}" }, new { type = "prompt" }],
        status: new { mode = "agent", agent = "MuxAgent", model = "m", tokens = 200_000, tokenThreshold = 1_000_000, tokenPct = 20 });

    [BrowserFact]
    public Task TheWorkingMark_BeatsAndSendsARing_UnlessMotionIsOff() => Run(async (page, emit) =>
    {
        emit(new { type = "thinking_start", agent = "MuxAgent" });
        var mark = page.Locator(".status .mark.run");
        await Expect(mark).ToBeVisibleAsync();
        await page.WaitForTimeoutAsync(300);
        const string look = "e => ['::before', '::after'].map(p => { const c = getComputedStyle(e, p); return c.animationName + ' ' + c.transform + ' ' + c.opacity; })";
        var box = await mark.BoundingBoxAsync();
        var one = await mark.EvaluateAsync<string[]>(look);
        await page.WaitForTimeoutAsync(300);
        var two = await mark.EvaluateAsync<string[]>(look);
        Assert.StartsWith("ring ", one[0]);
        Assert.StartsWith("beat ", one[1]);
        Assert.NotEqual(one[0], two[0]);
        Assert.NotEqual(one[1], two[1]);
        var after = await mark.BoundingBoxAsync();
        Assert.Equal((box!.X, box.Width, box.Height), (after!.X, after.Width, after.Height));
        await page.EvaluateAsync("() => { document.documentElement.dataset.motion = 'less'; }");
        Assert.All(await mark.EvaluateAsync<string[]>(look), s => Assert.StartsWith("none ", s));
    });

    [BrowserTheory]
    [InlineData("""{"cmdPaletteOpacity":0.75,"menuOpacity":0.7,"composerOpacity":0.62,"showCharCounter":true}""", true)]
    [InlineData("""{"cmdPaletteOpacity":0.75}""", false)]
    public Task TheSuggestionList_IsSolid_UnlessThisPageWasToldOtherwise(string saved, bool solid) => Run(async (page, _) =>
    {
        await page.Locator("[data-mux=composer-input]").FillAsync("/");
        var list = page.Locator(".suggest");
        // The words are never faded, only the ground behind them.
        await Expect(list).ToHaveCSSAsync("opacity", "1");
        Assert.Equal(!solid, await list.EvaluateAsync<bool>("e => getComputedStyle(e).backgroundColor.includes('0.75')"));
        // Once: what is chosen afterwards stays, also over a reload.
        await page.EvaluateAsync("() => { const s = JSON.parse(localStorage.getItem('muxSettings.v1')); localStorage.setItem('muxSettings.v1', JSON.stringify({ ...s, showCharCounter: true, menuOpacity: .8 })); }");
        await page.ReloadAsync();
        await Expect(page.Locator("[data-mux=composer-input]")).ToBeVisibleAsync();
        Assert.Equal(.8, await page.EvaluateAsync<double>("() => JSON.parse(localStorage.getItem('muxSettings.v1')).menuOpacity"));
    }, new() { ["muxSettings.v1"] = saved });

    [BrowserTheory]
    [InlineData("""{"auth":"no-token","authRequired":true,"accessFromPage":false}""", "sign-in not active", true)]
    [InlineData("""{"auth":"no-token","authRequired":true,"accessFromPage":true}""", "sign-in not active", false)]
    [InlineData("""{"auth":"off","authRequired":true,"accessFromPage":true}""", "sign-in off", false)]
    [InlineData("""{"auth":"on","authRequired":true,"accessFromPage":true}""", "sign-in on", false)]
    [InlineData("""{"authRequired":true,"accessFromPage":true}""", "sign-in on", false)]
    public Task Settings_SayWhetherSignInReallyProtects(string serve, string words, bool warns) => Run(async (page, _) =>
    {
        await Panel(page, "settings");
        await page.GetByRole(AriaRole.Searchbox, new() { Name = "Search settings" }).FillAsync("server");
        await Expect(page.Locator(".server").First).ToContainTextAsync(words + " ·");
        await Expect(page.Locator("[data-access=no-token]")).ToHaveCountAsync(words.EndsWith("active") ? 1 : 0);
        await Expect(page.GetByText("Anyone who can reach this server can use it.")).ToHaveCountAsync(warns ? 1 : 0);
    }, serve: serve);

    [BrowserTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AStoppedThread_SaysStopped(bool replayed)
    {
        object[] stop = [new { type = "user_input", text = "Do it" }, new { type = "info", message = "Cancelled by client." }, new { type = "prompt" }];
        return Run(async (page, emit) =>
        {
            if (!replayed) foreach (var e in stop) emit(e);
            await Expect(page.Locator(".thr .l2")).ToHaveTextAsync("Stopped");
        }, events: replayed ? stop : null);
    }

    [BrowserTheory]
    [InlineData("Job ID: job_1\nStatus: failed (exit 1)\nCommand: build", true)]
    [InlineData("Status: error\n\n--- STDERR ---\nTraceback", true)]
    [InlineData("""{"content":[{"type":"text","text":"no such file"}],"isError":true}""", true)]
    [InlineData("Status: completed\n\n--- STDOUT ---\nStatus: failed", false)]
    [InlineData("# Notes\n\nError: how to read it\nStatus: failed", false)]
    public Task AFailedCall_HasTheFailedMark_AlsoFoldedInItsGroup(string result, bool failed) => Run(async (page, _) =>
    {
        var group = page.Locator("[data-mux=tool-group] > .tool-row");
        await Expect(group.Locator(".mark")).ToHaveAttributeAsync("aria-label", failed ? "failed" : "done");
        await group.ClickAsync();
        var row = page.Locator("[data-mux=tool] .tool-row").First;
        await Expect(row.Locator(".mark")).ToHaveClassAsync(failed ? "mark bad" : "mark ok");
        await Expect(page.Locator("[data-mux=tool] .tool-row").Nth(1).Locator(".mark")).ToHaveClassAsync("mark ok");
    }, events: [new { type = "agent_turn_start", agent = "MuxAgent" }, new { type = "tool_call", agent = "MuxAgent", tool = "shell", callId = "a", args = new { command = "build" } },
        new { type = "tool_result", agent = "MuxAgent", callId = "a", result }, new { type = "tool_call", agent = "MuxAgent", tool = "read", callId = "b", args = new { path = "x" } },
        new { type = "tool_result", agent = "MuxAgent", callId = "b", result = "fine" }, new { type = "prompt" }]);

    /// <summary>The message box is drawn on top, not only somewhere on the page behind another panel.</summary>
    private static object[] Talk(string question, string reply) => [new { type = "user_input", text = question }, new { type = "agent_turn_start", agent = "MuxAgent" },
        new { type = "stream", agent = "MuxAgent", text = reply }, new { type = "stream_end", agent = "MuxAgent" }, new { type = "agent_turn_end", agent = "MuxAgent" }];

    [BrowserTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EveryReply_CanBeCopied(bool phone) => Run(async (page, _) =>
    {
        // What was copied is read from the page: a browser without a window has no clipboard to ask.
        await page.EvaluateAsync("() => Object.defineProperty(navigator, 'clipboard', { value: { writeText: async t => { window.__copied = t; } } })");
        var replies = page.Locator("[data-mux=msg-agent]");
        await Expect(replies).ToHaveCountAsync(3);
        const string seen = "e => { let o = 1; for (let a = e; a && !a.matches('.item'); a = a.parentElement) o *= +getComputedStyle(a).opacity; return o; }";
        const string height = "() => document.querySelector('.column').scrollHeight";
        string[] said = ["First reply.", "Second reply."];
        for (var i = 0; i < said.Length; i++)
        {
            var copy = replies.Nth(i).GetByRole(AriaRole.Button, new() { Name = "Copy reply" });
            var before = await page.EvaluateAsync<int>(height);
            if (!phone)
            {
                await page.Mouse.MoveAsync(5, 5);
                await page.WaitForTimeoutAsync(300);
                Assert.Equal(0, await copy.EvaluateAsync<double>(seen));
                await copy.FocusAsync();
                await page.WaitForTimeoutAsync(300);
                Assert.Equal(1, await copy.EvaluateAsync<double>(seen));
                await copy.EvaluateAsync("e => e.blur()");
                await replies.Nth(i).HoverAsync();
                await page.WaitForTimeoutAsync(300);
            }
            Assert.Equal(1, await copy.EvaluateAsync<double>(seen));
            Assert.Equal(before, await page.EvaluateAsync<int>(height));
            if (phone) await copy.TapAsync(); else await copy.ClickAsync();
            await page.WaitForFunctionAsync("t => window.__copied === t", said[i]);
        }
    }, events: [.. Talk("one", "First reply."), .. Talk("two", "Second reply."), .. Talk("three", "Third reply.")], width: phone ? 390 : 1440, phone: phone);

    private static async Task OnTop(IPage page, bool expected)
    {
        await page.WaitForTimeoutAsync(500);   // panels glide to their place
        Assert.Equal(expected, await page.EvaluateAsync<bool>("() => { const e = document.querySelector('[data-mux=composer-input]'), b = e?.getBoundingClientRect(); return !!b?.width && e.contains(document.elementFromPoint(b.x + 5, b.y + 5)); }"));
    }

    [BrowserTheory]
    [InlineData(1440, false)]
    [InlineData(700, false)]
    [InlineData(390, true)]
    public Task Settings_NeverHideTheConversationWithoutAWayBack(int width, bool phone) => Run(async (page, _) =>
    {
        await Panel(page, "settings");
        await Expect(page.Locator("[data-mux=settings]")).ToBeVisibleAsync();
        if (width == 1440) await OnTop(page, true);
        else
        {
            await page.Locator(".tab[data-tab=chat], .phone-tabs button").Filter(new() { HasText = "Chat" }).First.ClickAsync();
            await OnTop(page, true);
        }
    }, width: width, phone: phone);

    [BrowserTheory]
    [InlineData("full")]
    [InlineData("closed")]
    public Task AClickOnAThread_BringsTheConversationBack(string how) => Run(async (page, _) =>
    {
        await Panel(page, "log");
        await page.WaitForTimeoutAsync(300);
        if (how == "full") await page.Keyboard.PressAsync("Alt+KeyF");
        else await page.EvaluateAsync("() => dispatchEvent(new CustomEvent('mux:close-panel', { detail: 'chat' }))");
        await OnTop(page, false);
        await page.Locator(".thr").First.ClickAsync();
        await OnTop(page, true);
    });
}
