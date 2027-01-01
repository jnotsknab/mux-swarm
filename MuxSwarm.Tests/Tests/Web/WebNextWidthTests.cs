using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>Words keep a readable width beside notes, times, buttons and long names, however wide the conversation is.</summary>
[Collection("ConsoleState")]
public sealed class WebNextWidthTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private const string Line = "Please also look at the settings page, and tell me which of the values there are really used by the server.";
    private static object User(string text, bool steer = false) => new { type = "user_input", text, steer, timestamp = "2026-01-02T10:10:10Z" };
    private static object Sub(string type, string? text = null) => new { type, origin = "subagent", lane = "sub:DocumentationAgent 2", agent = "DocumentationAgent 2", run = "bg1", text };
    private static object Part(string type) => new { type, agent = "MuxAgent", tokens = 1500, message = "> " };

    private static readonly object[] Talk =
    [
        User(Line), Part("agent_turn_start"), new { type = "stream", text = Line }, Part("stream_end"), Part("agent_turn_end"), Part("prompt"), new { type = "info", message = "Undid last exchange." },
        User(Line), Part("agent_turn_start"), new { type = "stream", text = Line }, Part("stream_end"),
        new { type = "tool_call", agent = "MuxAgent", tool = "Notes_search_in_every_file_of_the_folder", callId = "a", args = """{"path":"/srv/work/thing/src/settings/values.ts","only_files_changed_after":"2026-01-02 and not before"}""" },
        new { type = "tool_result", callId = "a", tool = "Notes_search_in_every_file_of_the_folder", result = "ok" },
        User(Line, steer: true), User("Yes", steer: true), User(new string('x', 300), steer: true), User("[file: /srv/work/picture-of-the-page.pdf]\n" + Line, steer: true), User("[file: /srv/work/notes.txt]", steer: true),
        new { type = "delegation", from = "MuxAgent", to = "DocumentationAgent 2", task = Line, run = "bg1" }, Sub("agent_turn_start"), Sub("stream", "Looking at the files and writing down what I find. "),
        Part("stream_end"), Part("agent_turn_end"), Part("prompt"),
        User(string.Join(' ', Enumerable.Repeat("word", 2000))), Part("agent_turn_start"),
        new { type = "error", message = Line }, new { type = "select_request", prompt = Line, choices = new[] { Line, "No", "custom", "cancel" }, bailout = true },
    ];

    private async Task Run(bool phone, string scheme, object[] events, Func<IPage, Task> body, string? layout = null)
    {
        await using var server = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = phone ? new() { Width = 390, Height = 844 } : new() { Width = 1440, Height = 900 }, IsMobile = phone, HasTouch = phone });
        context.SetDefaultTimeout(10_000);
        await context.AddInitScriptAsync($"localStorage.setItem('muxui.motion', '\"less\"'); localStorage.setItem('muxui.scheme', '\"{scheme}\"');"
            + (layout is null ? "" : $"if (!localStorage.getItem('muxui.layout')) localStorage.setItem('muxui.layout', {JsonSerializer.Serialize(layout)});"));
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        await page.RouteWebSocketAsync(url => url.Contains("replay=all"), s =>
        {
            s.OnMessage(_ => { });
            s.Send("""{"type":"replay_start"}""");
            foreach (var e in events) s.Send(JsonSerializer.Serialize(e));
            s.Send("""{"type":"replay_end"}""");
        });
        await page.RouteAsync("**/api/status*", r => r.FulfillAsync(new() { ContentType = "application/json", Body = """{"mode":"agent","agent":"MuxAgent","model":"m"}""" }));
        // One of the two files is there and becomes a chip with buttons, the other one stays a name.
        await page.RouteAsync("**/api/file/meta*", r => r.Request.Url.Contains("picture") ? r.FulfillAsync(new() { ContentType = "application/json", Body = """{"path":"/srv/work/picture-of-the-page.pdf","name":"picture-of-the-page.pdf","size":3,"mtime":"2026-01-02T10:00:00Z","mime":"application/pdf","kind":"pdf"}""" })
            : r.FulfillAsync(new() { Status = 404 }));
        var schedule = new { id = "every-morning-before-work", type = "cron", schedule = "0 7 * * 1-5", mode = "agent", agent = "DocumentationAgent", goal = Line, enabled = true, state = "runs in another Mux process", lastFired = "2026-01-02T10:00:00Z", nextFire = "2026-01-03T07:00:00Z" };
        await page.RouteAsync("**/api/daemon*", r => r.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(new { enabled = true, items = new[] { schedule } }) }));
        await page.GotoAsync(server.Url + "/?ui=next");
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        await body(page);
        Assert.Empty(errors);
    }

    /// <summary>What is wrong at one width: a message narrower than its words need, a note or button over it, a line of a row that is gone.</summary>
    private const string Measure = """
        width => {
          const pane = document.querySelector('.pane[data-panel=chat]');
          pane.style.setProperty('width', width + 'px', 'important');
          const column = document.querySelector('.column'), room = column.clientWidth - 28, bad = [];
          const need = (e) => { const c = document.createElement('span'); c.textContent = e.textContent; c.style.cssText = 'position:absolute;visibility:hidden;white-space:nowrap;font:' + getComputedStyle(e).font; document.body.append(c); const w = c.getBoundingClientRect().width; c.remove(); return w; };
          const over = (a, b) => a && b && a.left < b.right - .5 && b.left < a.right - .5 && a.top < b.bottom - .5 && b.top < a.bottom - .5;
          document.querySelectorAll('.user').forEach((u, i) => {
            const b = u.querySelector('.bubble'), at = b?.getBoundingClientRect(), all = [...u.querySelectorAll('.said > *')].map(x => x.getBoundingClientRect());
            if (b) {
              const wants = Math.min(Math.max(...[...b.querySelectorAll('p')].map(need)) + 26, room * .8);
              if (at.width < wants - 2) bad.push(`message ${i}: ${Math.round(at.width)} px wide, could be ${Math.round(wants)}`);
            }
            if (all.some((x, n) => all.some((y, m) => m > n && over(x, y)))) bad.push(`message ${i}: something lies over it`);
            if (all.some(x => x.right > column.getBoundingClientRect().right || x.left < column.getBoundingClientRect().left)) bad.push(`message ${i}: outside of the conversation`);
          });
          for (const [what, css, share] of [['row', '.tool-row > .target:not(:empty)', .24], ['argument', '.kv > div:not(.block) dd', .4], ['reply', '.agent .prose p', .9], ['error', '.note.error > span', .6], ['choice', '.opt > span', .6], ['question', '.ask .prose', .7]])
            for (const e of document.querySelectorAll(css)) { const w = e.getBoundingClientRect().width; if (w && w < Math.min(need(e), room * share) - 2) bad.push(`${what}: ${Math.round(w)} px wide: ${e.textContent.slice(0, 20)}`); }
          for (const e of document.querySelectorAll('.subs li > span:last-child')) { const w = e.getBoundingClientRect().width; if (w && w < Math.min(need(e), e.parentElement.clientWidth * .25) - 2) bad.push(`sidebar: ${Math.round(w)} px wide: ${e.textContent.slice(0, 20)}`); }
          const t = document.querySelector('.transcript');
          if (t.scrollWidth > t.clientWidth) bad.push('the conversation scrolls sideways');
          return bad.map(x => width + ': ' + x);
        }
        """;

    [BrowserTheory]
    [InlineData(false, "light")]
    [InlineData(true, "dark")]
    public Task NoWordsAreSqueezed_AtAnyWidth(bool phone, string scheme) => Run(phone, scheme, Talk, async page =>
    {
        await Expect(page.Locator(".user")).ToHaveCountAsync(8);
        await page.AddStyleTagAsync(new() { Content = ".item { content-visibility: visible !important; }" });
        await page.Locator("[data-mux=tool] > .tool-row").First.ClickAsync();
        var bad = new List<string>();
        foreach (var width in new[] { 300, 360, 430, 560, 730, 1000 })
        {
            bad.AddRange(await page.EvaluateAsync<string[]>(Measure, width));
            if (phone) continue;
            var message = page.Locator(".user").Nth(2);
            var before = (await message.Locator(".bubble").BoundingBoxAsync())!.Width;
            await message.HoverAsync();
            await Expect(message.Locator(".said > .meta")).ToHaveCSSAsync("opacity", "1");
            Assert.Equal(before, (await message.Locator(".bubble").BoundingBoxAsync())!.Width);
        }
        Assert.Empty(bad);
        await Expect(page.Locator(".user").Nth(2)).ToContainTextAsync("sent while the agent worked");
        await Expect(page.Locator(".user").First).ToContainTextAsync("undone");
        await Expect(page.Locator(".user").Last.GetByRole(AriaRole.Button, new() { Name = "Show all", Exact = true })).ToBeVisibleAsync();
        await page.ReloadAsync();
        await Expect(page.Locator(".user")).ToHaveCountAsync(8);
        await page.AddStyleTagAsync(new() { Content = ".item { content-visibility: visible !important; }" });
        Assert.Empty(await page.EvaluateAsync<string[]>(Measure, 360));
    });

    [BrowserFact]
    public Task ASchedule_StaysReadableInANarrowPanel() => Run(false, "light", [], async page =>
    {
        await page.EvaluateAsync("() => dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'workflows' }))");
        await page.GetByRole(AriaRole.Tab, new() { Name = "Schedules" }).ClickAsync();
        await Expect(page.Locator(".g-trigger")).ToBeVisibleAsync();
        foreach (var width in new[] { 300, 430 })
            Assert.Empty(await page.EvaluateAsync<string[]>("""
                width => {
                  const card = document.querySelector('.g-trigger');
                  card.closest('.pane').style.setProperty('width', width + 'px', 'important');
                  return [...card.querySelectorAll('.g-mono, .g-goal, small')].filter(e => { const b = e.getBoundingClientRect(); return b.width < card.clientWidth * .45 && b.height > 40 || b.right > card.getBoundingClientRect().right; }).map(e => width + ': ' + e.textContent);
                }
                """, width));
    });

    [BrowserFact]
    public Task TheStartPage_OffersOnlyWhatRunsHere() => Run(false, "light", [], async page =>
    {
        await Expect(page.Locator(".welcome .keys")).ToContainTextAsync("commands");
        Assert.DoesNotContain("!", await page.Locator(".welcome .keys").InnerTextAsync());
    });

    private const string Afloat = """{"v":1,"next":5,"cur":0,"ws":[{"root":{"id":"n1","tabs":["chat"],"active":"chat"},"floats":[{"panel":"log","x":0.2,"y":0.2,"w":0.4,"h":0.4}],"max":null,"focus":"chat"},{"root":null,"floats":[],"max":null,"focus":null},{"root":null,"floats":[],"max":null,"focus":null},{"root":null,"floats":[],"max":null,"focus":null}],"docks":{"left":{"tabs":["sessions"],"active":"sessions","size":0.22,"open":true},"right":{"tabs":[],"active":null,"size":0.28,"open":false},"bottom":{"tabs":[],"active":null,"size":0.3,"open":false}}}""";

    [BrowserTheory]
    [InlineData("right", false)]
    [InlineData("bottom", false)]
    [InlineData("right", true)]
    public Task AFloatDraggedByItsTitle_ShowsWhereItDocks_AndDocks(string side, bool escape) => Run(false, "light", [], async page =>
    {
        var panel = page.Locator(".pane[data-panel=log]");
        var first = (await panel.BoundingBoxAsync())!;
        var bar = (await page.Locator(".frame.afloat .bar").BoundingBoxAsync())!;
        var ws = (await page.Locator(".ws").BoundingBoxAsync())!;
        await page.Mouse.MoveAsync(bar.X + bar.Width / 2, bar.Y + 10);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(bar.X + bar.Width / 2 + 60, bar.Y + 60, new() { Steps = 4 });
        await Expect(page.Locator(".drop, .ghost")).ToHaveCountAsync(0);             // over a tile it only floats
        if (side == "right") await page.Mouse.MoveAsync(ws.X + ws.Width - 8, 400, new() { Steps = 6 });
        else await page.Mouse.MoveAsync(700, ws.Y + ws.Height - 8, new() { Steps = 6 });
        await Expect(page.Locator(".drop")).ToBeVisibleAsync();
        await Expect(page.Locator(".ghost")).ToContainTextAsync("dock " + side);
        if (escape) await page.Keyboard.PressAsync("Escape");
        await page.Mouse.UpAsync();
        await Expect(page.Locator(".drop, .ghost")).ToHaveCountAsync(0);
        await Expect(page.Locator($".sash[aria-label='Resize the {side} dock']")).ToHaveCountAsync(escape ? 0 : 1);
        await Expect(page.Locator(".frame.afloat")).ToHaveCountAsync(escape ? 1 : 0);
        if (escape) Assert.Equal((first.X, first.Y), ((await panel.BoundingBoxAsync())! is var b ? (b.X, b.Y) : default));
    }, Afloat);
}
