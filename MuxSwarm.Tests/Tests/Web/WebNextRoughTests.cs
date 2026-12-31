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
    public Task APastSession_EscLeaves_ItsIdCanBeCopied_AndADoubleClickResumes() => Run(async (page, _, _) =>
    {
        await page.RouteAsync("**/api/download/sessions/**", route => route.FulfillAsync(new() { ContentType = "application/json", Body = "{}" }));
        var row = page.Locator(".ses[data-row='2026-01-02_10-00-00']");
        await row.ClickAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Copy session ID" })).ToBeVisibleAsync();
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
}
