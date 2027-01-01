using System.Text.Json;
using Microsoft.Playwright;
using MuxSwarm.Engine;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>Small things that sent the user elsewhere: old sessions, files, Settings, Activity, the command list.</summary>
[Collection("ConsoleState")]
public class WebNextRoughTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private static ILocatorAssertions Expect(ILocator l) => Assertions.Expect(l);

    private static void Save(string root, string name, params (string Role, string Type, string Text)[] said)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var messages = said.Select(m => new { role = m.Role, contents = new[] { new Dictionary<string, object> { ["$type"] = m.Type, ["text"] = m.Text } } });
        File.WriteAllText(Path.Combine(dir, "agent_session.json"),
            JsonSerializer.Serialize(new { stateBag = new { InMemoryChatHistoryProvider = new { messages } } }));
    }

    [Fact]
    public void SessionSearch_FindsWhatWasSaid_NotReasoningOrToolOutput()
    {
        var root = Directory.CreateTempSubdirectory("mux-search-").FullName;
        try
        {
            Save(root, "one", ("user", "text", "Tell me about the Lighthouse keeper"), ("assistant", "text", "He kept a lamp."));
            Save(root, "two", ("assistant", "reasoning", "lighthouse lamp"), ("tool", "text", "lighthouse lamp"));
            Save(root, "three", ("user", "text", "lighthouse only"));
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(root, "broken")).FullName, "agent_session.json"), "{not json");
            foreach (var (name, odd) in new[] { ("odd1", "[]"), ("odd2", """{"stateBag":null}""") })   // each made every search fail
                File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(root, name)).FullName, "agent_session.json"), odd);

            var (items, complete) = ServeMode.SearchSessions(root, ["lighthouse", "LAMP"], CancellationToken.None);

            var hit = Assert.Single(items);
            Assert.Equal("one", hit.Name);
            Assert.Contains("Lighthouse keeper", hit.Snippet);
            Assert.True(complete);
            Assert.False(ServeMode.SearchSessions(root, ["lighthouse"], CancellationToken.None, limit: 1).Complete);
        }
        finally { Directory.Delete(root, true); }
    }

    private async Task Run(Func<IPage, Func<object[], Task>, List<string>, Task> body, string serveJson = """{"serve":{"editable":true}}""")
    {
        await using var serve = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 1440, Height = 900 } });
        context.SetDefaultTimeout(10_000);
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        var sent = new List<string>();
        IWebSocketRoute? live = null;
        await page.RouteWebSocketAsync(url => url.Contains("replay=all"), socket =>
        {
            live = socket;
            socket.Send("""{"type":"replay_start"}""");
            socket.Send("""{"type":"replay_end"}""");
        });
        Task Json(string url, string json) => page.RouteAsync(url, route => route.FulfillAsync(new() { ContentType = "application/json", Body = json }));
        await Json("**/api/config", serveJson);
        await Json("**/api/sessions", """{"items":[{"name":"2026-01-02_10-00-00","mtime":"2026-01-02T10:00:00Z","turnCount":2,"sizeBytes":9999999,"tag":"Old talk"}]}""");
        await Json("**/api/session-search*", """{"items":[{"name":"2026-01-02_10-00-00","snippet":"the lighthouse keeper"}],"complete":true}""");
        await Json("**/api/list/sandbox", """{"items":[{"name":"notes.md","path":"notes.md","isDir":false,"size":3}]}""");
        await Json("**/api/file/meta*", """{"path":"/box/notes.md","name":"notes.md","size":3,"mtime":"2026-01-02T10:00:00Z","mime":"text/markdown","kind":"markdown"}""");
        await page.RouteAsync("**/api/fs", route => { sent.Add(route.Request.PostData ?? ""); return route.FulfillAsync(new() { ContentType = "application/json", Body = "{}" }); });
        await page.GotoAsync(serve.Url + "/?ui=next");
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        for (var i = 0; i < 100 && live is null; i++) await page.WaitForTimeoutAsync(50);
        await body(page, events => { foreach (var e in events) live!.Send(JsonSerializer.Serialize(e)); return Task.CompletedTask; }, sent);
        Assert.Empty(errors);
    }

    private static Task Open(IPage page, string panel) => page.EvaluateAsync($"dispatchEvent(new CustomEvent('mux:open-panel', {{ detail: '{panel}' }}))");

    [BrowserFact]
    public Task ASearchForWordsInASession_ShowsItWithTheWords() => Run(async (page, _, _) =>
    {
        await page.GetByRole(AriaRole.Searchbox, new() { Name = "Search threads and sessions" }).FillAsync("lighthouse");
        await Expect(page.Locator(".ses .snip")).ToHaveTextAsync("the lighthouse keeper");
    });

    [BrowserFact]
    public Task Files_AClickOpens_AndRenameAndDeleteAsk() => Run(async (page, _, sent) =>
    {
        await Open(page, "files");
        var row = page.Locator(".f-row[data-path='notes.md']");
        var downloads = 0;
        page.Download += (_, _) => downloads++;
        await row.Locator(".f-main").ClickAsync();
        await Expect(page.Locator("[data-mux=files-workspace]")).ToContainTextAsync("notes.md");

        await Open(page, "files");   // the file opened as a tab over the list
        await row.HoverAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "More for notes.md" }).ClickAsync();
        await page.Locator(".f-menu").GetByRole(AriaRole.Button, new() { Name = "Delete" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Dialog)).ToContainTextAsync("cannot be undone");
        Assert.Empty(sent);
        await page.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Button, new() { Name = "Delete" }).ClickAsync();

        await row.HoverAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "More for notes.md" }).ClickAsync();
        await page.Locator(".f-menu").GetByRole(AriaRole.Button, new() { Name = "Rename" }).ClickAsync();
        await page.GetByRole(AriaRole.Textbox, new() { Name = "New name" }).FillAsync("kept.md");
        await page.GetByRole(AriaRole.Textbox, new() { Name = "New name" }).PressAsync("Enter");
        for (var i = 0; i < 60 && sent.Count < 2; i++) await page.WaitForTimeoutAsync(50);

        Assert.Equal(["""{"type":"sandbox","op":"delete","path":"notes.md"}""", """{"type":"sandbox","op":"rename","path":"notes.md","to":"kept.md"}"""], sent);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "New file" })).ToBeVisibleAsync();
        Assert.Equal(0, downloads);
    });

    [BrowserFact]
    public Task ABareFileNameInTheFirstAnswer_IsAChip() => Run(async (page, emit, _) =>
    {
        await emit([new { type = "agent_turn_start", agent = "MuxAgent" }, new { type = "stream", agent = "MuxAgent", text = "I wrote `notes.md` for you." }, new { type = "stream_end", agent = "MuxAgent" }]);
        await Expect(page.Locator("[data-mux=transcript] .filechip")).ToContainTextAsync("notes.md");
    });

    [BrowserFact]
    public Task Esc_ClosesSettings_ButNotWhileSomethingIsTyped() => Run(async (page, _, _) =>
    {
        await Open(page, "settings");
        var search = page.GetByRole(AriaRole.Searchbox, new() { Name = "Search settings" });
        await search.FillAsync("font");
        await search.PressAsync("Escape");
        await Expect(search).ToHaveValueAsync("");
        await search.PressAsync("Escape");
        await Expect(page.Locator("[data-mux=settings]")).ToBeHiddenAsync();
    });

    [BrowserFact]
    public Task ASchedule_SaysWhereItRuns_AndNotThatItIsDueWhenTheDaemonIsOff() => Run(async (page, _, _) =>
    {
        var on = true;
        await page.RouteAsync("**/api/daemon", r => r.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(new
        {
            enabled = on,
            items = new object[]
            {
                new { id = "mine", type = "cron", goal = "x", enabled = true, saved = true, state = "on", nextFire = "2030-01-01T09:00:00" },
                new { id = "other", type = "cron", goal = "x", enabled = true, saved = true, state = "runs in another Mux process" },
                new { id = "hook", type = "webhook", goal = "x", enabled = true, saved = true, state = "needs --serve" },
                new { id = "quiet", type = "cron", goal = "x", enabled = false, saved = true, state = "muted" },
                new { id = "rt1", type = "cron", goal = "x", enabled = true, saved = false, state = "on" },
            },
        }) }));
        await Open(page, "workflows");
        await page.GetByRole(AriaRole.Tab, new() { Name = "Schedules" }).ClickAsync();
        ILocator Row(string id) => page.Locator($"[data-trigger={id}] .row").First;
        await Expect(Row("mine")).ToContainTextAsync("next ");
        await Expect(Row("mine")).Not.ToContainTextAsync("session");
        await Expect(Row("other")).ToContainTextAsync("runs in another Mux process");
        await Expect(Row("hook")).ToContainTextAsync("needs --serve");
        await Expect(Row("hook").Locator("[title=idle]")).ToHaveCountAsync(1);
        await Expect(Row("quiet")).ToContainTextAsync("cron · mutednot fired yet");      // once, and no second word for it
        await Expect(Row("rt1")).ToContainTextAsync("this session only");
        on = false;
        await page.GetByRole(AriaRole.Button, new() { Name = "Refresh" }).Last.ClickAsync();
        await Expect(page.Locator(".g-line")).ToContainTextAsync("Daemon stopped");
        await Expect(Row("mine")).Not.ToContainTextAsync("next ");
    });

    [BrowserFact]
    public Task Activity_OpensOnTheDaemonJob_AndShowsItsAnswer() => Run(async (page, emit, _) =>
    {
        object Job(string type, params (string, object)[] more)
        {
            var d = new Dictionary<string, object> { ["type"] = type, ["origin"] = "daemon", ["lane"] = "daemon:nightly", ["agent"] = "MuxAgent" };
            foreach (var (k, v) in more) d[k] = v;
            return d;
        }
        await emit([Job("agent_turn_start"), Job("stream", ("text", "All 12 checks passed.")), Job("stream_end"), Job("success", ("message", "[Daemon:nightly] Goal completed."))]);
        await Open(page, "workflows");
        await page.GetByRole(AriaRole.Tab, new() { Name = "Activity" }).ClickAsync();
        await Expect(page.Locator("[data-job=nightly]")).ToContainTextAsync("All 12 checks passed.");
    });

    [BrowserFact]
    public Task APastSession_EscLeaves_ItsIdCanBeCopied_AndADoubleClickResumes() => Run(async (page, emit, _) =>
    {
        await page.RouteAsync("**/api/download/sessions/**", route => route.FulfillAsync(new() { ContentType = "application/json", Body = "{}" }));
        var row = page.Locator(".ses[data-row='2026-01-02_10-00-00']");
        // The first click of a double click opens the view: the row must stay under the pointer for the second. The open
        // thread above it shows its agent, as in a running session.
        await emit([new { type = "agent_turn_start", agent = "MuxAgent" }, new { type = "agent_turn_end" }]);
        await Expect(page.Locator(".thr .l3")).ToContainTextAsync("MuxAgent");
        var before = (await row.BoundingBoxAsync())!.Y;
        await row.ClickAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Copy session ID" })).ToBeVisibleAsync();
        Assert.Equal(before, (await row.BoundingBoxAsync())!.Y, 0.5);
        await page.Keyboard.PressAsync("Escape");
        await Expect(page.Locator(".thead.saved")).ToHaveCountAsync(0);
        await row.DblClickAsync();
        await Expect(page.Locator(".thead.saved")).ToHaveCountAsync(0);
    });

    [BrowserFact]
    public Task ThePalette_IsGrouped_AndEndsOnAWholeRow() => Run(async (page, _, _) =>
    {
        await page.GetByRole(AriaRole.Button, new() { Name = "Search everything" }).ClickAsync();
        await Expect(page.Locator(".p-group").First).ToHaveTextAsync("Recent sessions");
        var groups = await page.Locator(".p-group").AllTextContentsAsync();
        Assert.Equal(groups.Distinct().Count(), groups.Count);
        var cut = await page.Locator(".p-list").EvaluateAsync<double>(
            "box => { const limit = box.getBoundingClientRect().bottom; return Math.max(0, ...[...box.children].map(c => c.getBoundingClientRect()).filter(r => r.top < limit - 1).map(r => r.bottom - limit)); }");
        Assert.True(cut <= 1.5, $"a row is cut by {cut}px");
    });

    [BrowserFact]
    public async Task APickedReadingFont_HoldsForReplies_AlsoWhenTheThemeUsesTheInterfaceFontThere()
    {
        await using var serve = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync();
        await context.AddInitScriptAsync("localStorage.setItem('muxSettings.v1', JSON.stringify({ fontSans: 'Segoe UI', fontSerif: 'Georgia' }))");
        var page = await context.NewPageAsync();
        await page.RouteAsync(u => u.Contains("fonts.googleapis"), r => r.AbortAsync());
        await page.GotoAsync(serve.Url + "/?ui=next");
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");

        var family = await page.EvaluateAsync<string>("() => { document.documentElement.dataset.theme = 'bench'; const p = document.body.appendChild(document.createElement('div')); p.className = 'prose'; p.textContent = 'x'; return getComputedStyle(p).fontFamily; }");

        Assert.StartsWith("Georgia", family.Trim('"'));
    }

    [BrowserFact]
    public async Task OnAPhone_ControlsAreLargeEnough_TheTextHasFewSizes_AndTheBoxNoLongerNamesTheBang()
    {
        await using var serve = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 390, Height = 844 }, HasTouch = true, IsMobile = true });
        await context.AddInitScriptAsync("localStorage.setItem('muxSettings.v1', '{\"showSavedBanner\":true}')");
        var page = await context.NewPageAsync();
        IWebSocketRoute? live = null;
        await page.RouteWebSocketAsync(url => url.Contains("replay=all"), socket =>
        {
            live = socket;
            socket.Send("""{"type":"replay_start"}""");
            socket.Send("""{"type":"replay_end"}""");
        });
        await page.GotoAsync(serve.Url + "/?ui=next");
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        await Expect(page.Locator("[data-mux=composer-input]")).ToHaveAttributeAsync("placeholder", "Ask anything. / commands, @ files");
        for (var i = 0; i < 100 && live is null; i++) await page.WaitForTimeoutAsync(50);
        foreach (var e in new object[] { new { type = "user_input", text = "hi" }, new { type = "agent_turn_start", agent = "MuxAgent" },
            new { type = "stream", agent = "MuxAgent", text = "## Head\n\nText with `code` in it.\n\n```js\nrun();\n```" }, new { type = "stream_end", agent = "MuxAgent" },
            new { type = "agent_turn_end", tokens = 1200 }, new { type = "debug", message = "[AGENT SESSION] Saved to /box/Sessions/2026-01-02_10-00-00" }, new { type = "prompt" } })
            live!.Send(JsonSerializer.Serialize(e));
        await Expect(page.Locator(".turn-end .saved")).ToBeVisibleAsync();

        var small = await page.EvaluateAsync<string[]>("""() => [...document.querySelectorAll('button, a[href], input, select, textarea')].filter((e) => { const r = e.getBoundingClientRect(), s = getComputedStyle(e); return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && +s.opacity > 0 && !e.closest('[inert]') && (r.width < 23.5 || r.height < 23.5)   /* the last moment of an entrance measures 23.9997 */; }).map((e) => { const r = e.getBoundingClientRect(); return `${e.className} ${e.getAttribute('aria-label') || e.textContent} ${r.width}x${r.height} at ${r.top}`; })""");
        var sizes = await page.EvaluateAsync<string[]>("""() => [...new Set([...document.querySelectorAll('body *')].filter((e) => [...e.childNodes].some((n) => n.nodeType === 3 && n.textContent.trim()) && e.getBoundingClientRect().width > 0 && getComputedStyle(e).visibility !== 'hidden').map((e) => getComputedStyle(e).fontSize))]""");

        Assert.Empty(small);
        Assert.True(sizes.Length <= 6, string.Join(" ", sizes));
    }

    [BrowserFact]
    public Task Files_ANewFileIsCreated_AndAHandEditCanBeCompared() => Run(async (page, _, _) =>
    {
        var saved = new List<string>();
        await page.RouteAsync("**/api/file/meta?path=new.md", route => route.FulfillAsync(new() { Status = 404 }));
        await page.RouteAsync("**/api/save/sandbox/new.md", route => { saved.Add(route.Request.PostData ?? ""); return route.FulfillAsync(new() { ContentType = "application/json", Body = """{"sizeBytes":0}""" }); });
        await page.RouteAsync("**/api/read/sandbox/notes.md", route => route.FulfillAsync(new() { ContentType = "application/json", Body = """{"content":"abc"}""" }));
        await page.RouteAsync("**/api/file?*", route => route.FulfillAsync(new() { ContentType = "text/markdown", Body = "abc" }));
        await page.RouteAsync("**/api/sandbox-path*", route => route.FulfillAsync(new() { ContentType = "application/json", Body = """{"rel":"notes.md"}""" }));
        await Open(page, "files");
        await page.GetByRole(AriaRole.Button, new() { Name = "New file" }).ClickAsync();
        await page.GetByRole(AriaRole.Textbox, new() { Name = "File name" }).FillAsync("new.md");
        await page.GetByRole(AriaRole.Textbox, new() { Name = "File name" }).PressAsync("Enter");
        for (var i = 0; i < 60 && saved.Count == 0; i++) await page.WaitForTimeoutAsync(50);
        Assert.Equal(["""{"content":""}"""], saved);

        // A change made by hand and not saved (kept by the browser) offers Compare.
        await page.EvaluateAsync("localStorage.setItem('muxui.draft:/box/notes.md', JSON.stringify({ text: 'abcx', base: 'abc', rel: 'notes.md' }))");
        await page.ReloadAsync();
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        await Open(page, "files");
        await page.Locator(".f-row[data-path='notes.md']").HoverAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Open notes.md in the editor" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Compare" })).ToBeVisibleAsync();
    });

    [BrowserFact]
    public Task AMessageWithoutASession_IsSaidToBeUndelivered() => Run(async (page, emit, _) =>
    {
        await emit([new { type = "body", message = "This is the main menu - text here isn't sent to an agent. /agent starts a session." }]);
        await Expect(page.Locator("[data-mux=transcript]")).ToContainTextAsync("Not delivered to an agent");
    });
}
