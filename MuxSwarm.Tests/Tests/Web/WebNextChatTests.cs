using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>Conversation and message box rules of the new page that broke before: what Enter sends, what Esc
/// cancels, who has the focus and when the view follows. The engine side of the socket is scripted.</summary>
[Collection("ConsoleState")]
public sealed class WebNextChatTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private sealed class Chat(IPage page, List<string> sent)
    {
        public IPage Page { get; } = page;
        public List<string> Sent { get; } = sent;
        public IWebSocketRoute? Socket { get; set; }
        public ILocator Box => Page.Locator("[data-mux=composer-input]");
        public ILocator Transcript => Page.Locator("[data-mux=transcript]");

        public void Emit(params object[] events)
        {
            foreach (var e in events) Socket!.Send(JsonSerializer.Serialize(e));
        }

        /// <summary>The lines the page has sent since <paramref name="from"/>, once there is at least one.</summary>
        public async Task<string[]> SentSince(int from)
        {
            for (var i = 0; i < 100 && Sent.Count <= from; i++) await Page.WaitForTimeoutAsync(50);
            return Sent.Skip(from).ToArray();
        }
    }

    private async Task Run(Func<Chat, Task> body, string? settings = null)
    {
        await using var serve = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync();
        context.SetDefaultTimeout(10_000);
        if (settings is not null) await context.AddInitScriptAsync($"localStorage.setItem('muxSettings.v1', {JsonSerializer.Serialize(settings)})");
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        var chat = new Chat(page, []);
        // The conversation's socket only: the page also opens one to see whether serve is there.
        await page.RouteWebSocketAsync(url => url.Contains("replay=all"), socket =>
        {
            chat.Socket = socket;
            socket.OnMessage(frame => chat.Sent.Add(frame.Text ?? ""));
            socket.Send("""{"type":"replay_start"}""");
            socket.Send("""{"type":"replay_end"}""");
        });
        await page.RouteAsync("**/api/status*", route => route.FulfillAsync(new() { ContentType = "application/json",
            Body = """{"mode":"agent","agent":"MuxAgent","model":"m","tokens":100,"tokenThreshold":1000,"tokenPct":10}""" }));
        await page.RouteAsync("**/api/commands*", route => route.FulfillAsync(new() { ContentType = "application/json",
            Body = """{"items":[{"cmd":"/compact","desc":"Compact","scope":"session","inSessionSafe":true}]}""" }));
        await page.GotoAsync(serve.Url + "/?ui=next");
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        for (var i = 0; i < 100 && chat.Socket is null; i++) await page.WaitForTimeoutAsync(50);
        await chat.Box.FillAsync("x");
        await Expect(page.Locator(".composer .send")).ToBeEnabledAsync();
        await chat.Box.FillAsync("");
        await body(chat);
        Assert.Empty(errors);
    }

    [BrowserFact]
    public Task AReplyWithWindowsLineEndsAndAList_IsDrawn_AndSoIsWhatFollows() => Run(async c =>
    {
        c.Emit(new { type = "agent_turn_start", agent = "MuxAgent" },
            new { type = "stream", agent = "MuxAgent", text = "# Title\r\n\r\n- first item\r\n- second item\r\n\r\ntail text" },
            new { type = "stream_end", agent = "MuxAgent" },
            new { type = "error", message = "after the list" });
        await Expect(c.Transcript.Locator(".prose h2")).ToHaveTextAsync("Title");
        await Expect(c.Transcript.Locator(".prose li")).ToHaveTextAsync(["first item", "second item"]);
        await Expect(c.Transcript).ToContainTextAsync("tail text");
        await Expect(c.Transcript).ToContainTextAsync("after the list");
    });

    [BrowserFact]
    public Task TheToolsForExtensions_HaveAPlainLabel() => Run(async c =>
    {
        c.Emit(new { type = "agent_turn_start", agent = "MuxAgent" });
        foreach (var tool in new[] { "app_open", "app_tool", "ui_layout", "ui_look", "Notes_read_file" })
            c.Emit(new { type = "tool_call", agent = "MuxAgent", tool, callId = tool, args = """{"name":"clock"}""" }, new { type = "tool_result", tool, callId = tool, result = "ok" },
                new { type = "stream", agent = "MuxAgent", text = "Next." }, new { type = "stream_end", agent = "MuxAgent" });
        await Expect(c.Transcript.Locator("[data-mux=tool] > .tool-row > b")).ToHaveTextAsync(["open extension", "use extension", "arrange panels", "change the look", "read file"]);
        await Expect(c.Transcript.Locator("[data-mux=tool] > .tool-row").First).ToHaveAttributeAsync("title", "app_open");
        c.Emit(new { type = "tool_call", agent = "MuxAgent", tool = "app_open", callId = "last", args = """{"name":"clock"}""" });
        await Expect(c.Page.Locator(".transcript .status")).ToContainTextAsync("Running open extension");
        await Expect(c.Page.Locator(".thr.on .l2")).ToContainTextAsync("open extension clock");
    });

    [BrowserFact]
    public Task ACodeBlockInsideAListItem_IsACodeBlock() => Run(async c =>
    {
        c.Emit(new { type = "agent_turn_start", agent = "MuxAgent" },
            new { type = "stream", agent = "MuxAgent", text = "1. run this:\n\n   ```js\n   const a = 1;\n\n     indented();\n   ```\n2. then stop" },
            new { type = "stream_end", agent = "MuxAgent" });
        var items = c.Transcript.Locator(".prose ol > li");
        await Expect(items).ToHaveCountAsync(2);
        Assert.Equal("const a = 1;\n\n  indented();", (await items.First.Locator("pre").TextContentAsync())!.TrimEnd());
        await Expect(c.Transcript.Locator(".prose")).Not.ToContainTextAsync("```");
    });

    [BrowserFact]
    public Task ARowThatCannotBeDrawn_ShowsAsText_AndTheRestStays() => Run(async c =>
    {
        c.Emit(new { type = "error", message = "before" },
            new { type = "table", columns = new[] { "a" }, rows = new object?[] { null } },
            new { type = "error", message = "after" });
        await Expect(c.Transcript.Locator("[data-mux=undrawn]")).ToHaveCountAsync(1);
        await Expect(c.Transcript).ToContainTextAsync("before");
        await Expect(c.Transcript).ToContainTextAsync("after");
    });

    [BrowserFact]
    public Task Share_SaysWhereLiveSharingIs_AndSavesAReadableCopy() => Run(async c =>
    {
        c.Emit(new { type = "user_input", text = "what is <script>alert(1)</script>?" },
            new { type = "agent_turn_start", agent = "MuxAgent" },
            new { type = "tool_call", tool = "read_file", callId = "1", args = new { path = "notes.md" } },
            new { type = "tool_result", callId = "1", result = "the secret output" },
            new { type = "stream", agent = "MuxAgent", text = "It is a **tag**.\n\n```js\nrun();\n```" },
            new { type = "stream_end", agent = "MuxAgent" }, new { type = "prompt" });
        foreach (var (name, end) in new[] { ("Save as HTML", ".html"), ("Save as Markdown", ".md") })
        {
            await c.Box.FillAsync("/share");
            await c.Box.PressAsync("Escape");
            await c.Box.PressAsync("Enter");
            await Expect(c.Page.Locator(".share-body")).ToContainTextAsync("terminal");
            var download = await c.Page.RunAndWaitForDownloadAsync(() => c.Page.GetByRole(AriaRole.Button, new() { Name = name }).ClickAsync());
            Assert.EndsWith(end, download.SuggestedFilename);
            var text = await File.ReadAllTextAsync(await download.PathAsync());
            Assert.Contains("read_file notes.md", text);
            Assert.DoesNotContain("the secret output", text);
            Assert.Contains("run();", text);
            if (end == ".md") Assert.Contains("It is a **tag**.", text);
            else
            {
                Assert.Contains("<strong>tag</strong>", text);
                Assert.Contains("&lt;script&gt;", text);
                Assert.DoesNotContain("<script", text);
                Assert.DoesNotContain("<button", text);
            }
        }
        Assert.DoesNotContain("/share", c.Sent);
    });

    [BrowserFact]
    public Task PanelsOpenedInARow_StayLargeEnoughToUse() => Run(async c =>
    {
        foreach (var id in new[] { "files", "workspace", "log", "extensions", "graph", "workflows" })
        {
            await c.Page.EvaluateAsync($"dispatchEvent(new CustomEvent('mux:open-panel', {{ detail: '{id}' }}))");
            var pane = c.Page.Locator($".pane[data-panel={id}]");
            await Expect(pane).ToBeVisibleAsync();
            await c.Page.WaitForTimeoutAsync(400);
            var at = (await pane.BoundingBoxAsync())!;
            Assert.True(at.Width >= 340 && at.Height >= 220, $"{id} opened at {at.Width:0}x{at.Height:0}");
        }
    });

    [BrowserFact]
    public Task Enter_Sends_ShiftEnterBreaksTheLine_AndAnAtWordStillSends() => Run(async c =>
    {
        await c.Box.FillAsync("one");
        await c.Box.PressAsync("Shift+Enter");
        await Expect(c.Box).ToHaveValueAsync("one\n");
        await c.Box.FillAsync("cc @alice");
        await c.Box.PressAsync("Enter");
        Assert.Equal(["cc @alice"], await c.SentSince(0));
        await Expect(c.Box).ToHaveValueAsync("");
        await c.Box.PressAsync("ArrowUp");
        await Expect(c.Box).ToHaveValueAsync("cc @alice");
        await c.Box.PressAsync("ArrowDown");
        await Expect(c.Box).ToHaveValueAsync("");
    });

    [BrowserFact]
    public Task WithCtrlEnterChosen_EnterOnlyBreaksTheLine() => Run(async c =>
    {
        await c.Box.FillAsync("hello");
        await c.Box.PressAsync("Enter");
        await Expect(c.Box).ToHaveValueAsync("hello\n");
        Assert.Empty(c.Sent);
        await c.Box.PressAsync("Control+Enter");
        Assert.Equal(["hello"], await c.SentSince(0));
    }, """{"sendOnEnter":"ctrl"}""");

    [BrowserFact]
    public Task Esc_ClosesWhatIsOnTop_AndOnlyThenStopsTheTurn() => Run(async c =>
    {
        c.Emit(new { type = "agent_turn_start", agent = "MuxAgent" }, new { type = "stream", agent = "MuxAgent", text = "working" });
        await c.Page.Locator(".gauge").ClickAsync();
        await Expect(c.Page.Locator(".pop:popover-open")).ToHaveCountAsync(1);
        await c.Page.Keyboard.PressAsync("Escape");
        await Expect(c.Page.Locator(".pop:popover-open")).ToHaveCountAsync(0);
        await c.Box.FillAsync("/");
        await Expect(c.Page.Locator(".suggest [role=option]")).ToHaveCountAsync(1);
        await c.Box.PressAsync("Escape");
        await Expect(c.Page.Locator(".suggest")).ToHaveCountAsync(0);
        Assert.Empty(c.Sent);
        await c.Box.FillAsync("go left");
        await c.Box.PressAsync("Enter");
        await c.Box.PressAsync("Escape");
        var lines = await c.SentSince(1); // once the second line is there
        Assert.Equal(["__STEER__ go left", "__CANCEL__"], c.Sent);
    });

    [BrowserFact]
    public Task AQuestion_TakesNoKeysFromTheMessageBox_AndKeepsCheckedOptionsWithAnOwnAnswer() => Run(async c =>
    {
        await c.Box.FillAsync("typing");
        c.Emit(new { type = "multiselect_request", prompt = "Which?", choices = new[] { "Tests", "Docs", "CI", "custom", "cancel" }, bailout = true });
        var card = c.Page.Locator("[data-mux=ask]");
        await Expect(card).ToBeVisibleAsync();
        await c.Box.PressSequentiallyAsync("1");
        await Expect(c.Box).ToHaveValueAsync("typing1");
        await card.FocusAsync();
        await c.Page.Keyboard.PressAsync("1");
        await c.Page.Keyboard.PressAsync("3");
        await card.Locator("input").FillAsync("lint");
        await card.Locator("input").PressAsync("Enter");
        Assert.Equal(["1,3,=lint"], await c.SentSince(0));
    });

    [BrowserFact]
    public Task TheView_FollowsAReply_UntilTheReaderScrollsUp() => Run(async c =>
    {
        void Say(int from) { for (var i = from; i < from + 40; i++) c.Emit(new { type = "stream", agent = "MuxAgent", text = $"line {i}\n\n" }); }
        const string Gap = "e => e.scrollHeight - e.scrollTop - e.clientHeight";
        c.Emit(new { type = "agent_turn_start", agent = "MuxAgent" });
        Say(0);
        await Expect(c.Transcript).ToContainTextAsync("line 39");
        await c.Page.WaitForTimeoutAsync(200);
        Assert.True(await c.Transcript.EvaluateAsync<double>(Gap) < 4);
        await c.Transcript.HoverAsync();
        await c.Page.Mouse.WheelAsync(0, -500);
        await c.Page.WaitForTimeoutAsync(300);
        var top = await c.Transcript.EvaluateAsync<double>("e => e.scrollTop");
        Say(40);
        await Expect(c.Transcript).ToContainTextAsync("line 79");
        Assert.Equal(top, await c.Transcript.EvaluateAsync<double>("e => e.scrollTop"), 2.0);
        await c.Page.GetByRole(AriaRole.Button, new() { Name = "Jump to latest" }).ClickAsync();
        await c.Page.WaitForTimeoutAsync(600);
        Assert.True(await c.Transcript.EvaluateAsync<double>(Gap) < 4);
    });

    [BrowserFact]
    public Task EngineLines_GoToTheLog_NotTheConversation() => Run(async c =>
    {
        c.Emit(new { type = "user_input", text = "hi" }, new { type = "info", message = "Loaded 3 agents from swarm.json" },
            new { type = "warning", message = "disk nearly full" }, new { type = "error", message = "the provider failed" });
        await Expect(c.Transcript).ToContainTextAsync("the provider failed");
        await Expect(c.Transcript).Not.ToContainTextAsync("disk nearly full");
        await Expect(c.Transcript).Not.ToContainTextAsync("Loaded 3 agents");
        await c.Page.Locator(".logbtn").ClickAsync();
        await Expect(c.Page.Locator("[data-mux=log]")).ToContainTextAsync("disk nearly full");
        await Expect(c.Page.Locator("[data-mux=log]")).ToContainTextAsync("Loaded 3 agents");
    });

    [BrowserFact]
    public Task AFileDroppedOnTheConversation_IsAttached() => Run(async c =>
    {
        await c.Page.RouteAsync("**/api/upload*", route => route.FulfillAsync(new() { ContentType = "application/json",
            Body = """{"filename":"uploads/note.txt","name":"note.txt"}""" }));
        await c.Transcript.EvaluateAsync("""
            el => { const data = new DataTransfer(); data.items.add(new File(['hi'], 'note.txt', { type: 'text/plain' }));
              el.dispatchEvent(new DragEvent('drop', { dataTransfer: data, bubbles: true, cancelable: true })); }
            """);
        await Expect(c.Page.Locator(".files-strip > span")).ToHaveTextAsync("note.txt");
    });

    [BrowserFact]
    public Task Markdown_LinksBareAddresses_NestsLists_AndLeavesNamesWithUnderscores() => Run(async c =>
    {
        c.Emit(new { type = "stream", text = "see https://example.com/a_b. In MY_FILE_NAME, _this_ is stressed\n\n- one\n  - two" },
            new { type = "stream_end" });
        var reply = c.Page.Locator("[data-mux=msg-agent]");
        await Expect(reply.Locator("a")).ToHaveAttributeAsync("href", "https://example.com/a_b");
        await Expect(reply.Locator("em")).ToHaveTextAsync("this");
        await Expect(reply).ToContainTextAsync("MY_FILE_NAME");
        await Expect(reply.Locator("ul ul li")).ToHaveTextAsync("two");
    });
}
