using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>The order of the message box and the open sidebar, and what they must keep: every control in reach at every width, every row on the same lines.</summary>
[Collection("ConsoleState")]
public class WebNextBoxTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private async Task Run(Func<IPage, Task> body, bool phone = false, string model = "maker/model-five")
    {
        await using var serve = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = phone ? new() { Width = 390, Height = 844 } : new() { Width = 1440, Height = 900 }, IsMobile = phone, HasTouch = phone });
        context.SetDefaultTimeout(10_000);
        await context.AddInitScriptAsync("localStorage.setItem('muxui.motion', '\"less\"')");
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        await page.RouteWebSocketAsync(url => url.Contains("replay=all"), s => { s.OnMessage(_ => { }); s.Send("""{"type":"replay_start"}"""); s.Send("""{"type":"replay_end"}"""); });
        Task Json(string url, object json) => page.RouteAsync(url, r => r.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(json) }));
        await Json("**/api/status*", new { mode = "agent", agent = "CodeAgent", model, effort = "high", tokens = 52000, tokenThreshold = 80000, tokenPct = 65.0 });
        await Json("**/api/threads", new { max = 5, items = new[] { new { id = "a1f39c02", agent = "CodeAgent", name = "A thread with a name that is much too long for the width of the sidebar" } } });
        await Json("**/api/sessions", new { items = Enumerable.Range(0, 60).Select(i => new { name = $"2026-01-02_10-00-{i:00}", mtime = "2026-01-02T10:00:00Z", turnCount = 2, sizeBytes = 9999999, tag = i % 2 == 0 ? "Old talk" : "A saved session with a name that is much too long for the sidebar" }) });
        await page.GotoAsync(serve.Url + "/?ui=next");
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        await Expect(page.Locator(".composer .gauge")).ToBeVisibleAsync();
        await body(page);
        Assert.Empty(errors);
    }

    [BrowserFact]
    public Task TheMessageBox_HasThreeTiers_AndEverythingStaysInReach() => Run(async page =>
    {
        foreach (var width in new[] { 320, 400, 470, 520, 620, 1000 })
        {
            var bad = await page.EvaluateAsync<string>("""
                async (width) => {
                  document.querySelector('.pane[data-panel=chat]').style.setProperty('width', width + 'px', 'important');
                  await new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)));
                  const box = document.querySelector('.composer'), at = (e) => e.getBoundingClientRect(), b = at(box), text = at(box.querySelector('textarea')), bad = [];
                  const seen = (s) => [...box.querySelectorAll(s)].filter((e) => at(e).width);
                  const top = seen('.pickers > *'), foot = seen('.mbar > :not(.grow)');
                  if (!top.length || top.some((e) => at(e).bottom > text.top + 1)) bad.push('the choices are not above the text');
                  if (foot.length < 4 || foot.some((e) => at(e).top < text.bottom - 1)) bad.push('the buttons are not below the text');
                  for (const row of [top, foot]) row.forEach((e, i) => { if (at(e).left < b.left || at(e).right > b.right + .5) bad.push(e.className + ' sticks out'); if (i && at(e).left < at(row[i - 1]).right - 7) bad.push(e.className + ' overlaps'); });
                  const words = top.map((e) => e.innerText).join(' ');
                  if (!/model-five/.test(words) || !/High/.test(words)) bad.push('model or effort is not shown: ' + words);
                  return bad.join('; ');
                }
                """, width);
            Assert.True(bad.Length == 0, $"{width}: {bad}");
        }
        // Tab goes the way the eye does: the choices, the text, the buttons.
        Assert.True(await page.EvaluateAsync<bool>("() => { const t = document.querySelector('.composer textarea'); return !!(document.querySelector('.pickers').compareDocumentPosition(t) & 4) && !!(t.compareDocumentPosition(document.querySelector('.mbar')) & 4); }"));
        // The gauge shows only a number, so its tooltip and its spoken name say what it is.
        Assert.StartsWith("Context 65%", await page.Locator(".composer .gauge").GetAttributeAsync("title"));
        Assert.StartsWith("Context 65%", await page.Locator(".composer .gauge").GetAttributeAsync("aria-label"));
        // One even edge all around, and "Send" that is stronger as soon as there is something to send.
        Assert.Equal("1px 1px 1px 1px", await page.EvaluateAsync<string>("() => { const s = getComputedStyle(document.querySelector('.composer')); return [s.borderTopWidth, s.borderRightWidth, s.borderBottomWidth, s.borderLeftWidth].join(' '); }"));
        const string send = "() => { const s = getComputedStyle(document.querySelector('.composer .send')); return [s.fontWeight, s.color, document.querySelector('.composer .send').getBoundingClientRect().width].join('|'); }";
        var quiet = (await page.EvaluateAsync<string>(send)).Split('|');
        await page.Locator(".composer textarea").FillAsync("hello");
        await Expect(page.Locator(".composer .send")).ToBeEnabledAsync();
        var ready = (await page.EvaluateAsync<string>(send)).Split('|');
        Assert.True(int.Parse(ready[0]) > int.Parse(quiet[0]) && ready[1] != quiet[1] && ready[2] == quiet[2], string.Join(' ', quiet) + " / " + string.Join(' ', ready));
        await Expect(page.Locator(".composer .send")).ToHaveTextAsync("Send");
    });

    [BrowserTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheSidebar_KeepsItsLinesAndHasNoRules(bool phone) => Run(async page =>
    {
        if (phone) await page.Locator("header .hb").First.ClickAsync();
        await Expect(page.Locator(".ses").First).ToBeVisibleAsync();
        await page.Mouse.MoveAsync(380, 5);
        Assert.Equal("", await page.EvaluateAsync<string>("""
            (phone) => {
              const at = (e) => e.getBoundingClientRect(), all = (s) => [...document.querySelectorAll(s)].filter((e) => at(e).width), bad = [];
              const one = (what, list) => { const n = [...new Set(list.map(Math.round))]; if (!n.length || Math.max(...n) - Math.min(...n) > 1) bad.push(what + ': ' + n.join(' ')); };
              const rows = all('.thr, .ses');
              one('left edges', [...rows, ...all('.dock-search, .newt')].map((e) => at(e).left));
              one('right edges', [...rows, ...all('.dock-search')].map((e) => at(e).right));
              if (!phone) one('times and counts', all('.thr time, .ses time, .dock-in h2 small').map((e) => at(e).right));
              for (const e of [...rows, ...all('.dock-in h2, .dock-in h3, .dock-in section, .dock-foot')]) { const s = getComputedStyle(e); if (parseFloat(s.borderTopWidth) || parseFloat(s.borderBottomWidth)) bad.push('a rule at ' + e.className + ' ' + e.tagName); }
              for (const e of all('.ses')) { if (at(e).height < (phone ? 44 : 38)) bad.push('a row of ' + at(e).height); const t = e.querySelector('time'); if (at(t).left - at(e.querySelector('.name')).right < 8) bad.push('no room before the time'); }
              if (getComputedStyle(all('.thr')[0]).backgroundColor === getComputedStyle(all('.thr')[1]).backgroundColor) bad.push('the chosen thread is not filled');
              if (all('.thr .l3').length !== 1) bad.push('the line with agent and model: ' + all('.thr .l3').length);
              return bad.join('; ');
            }
            """, phone));
    }, phone);
}
