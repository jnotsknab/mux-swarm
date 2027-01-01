using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>
/// The look of the web UI: no coloured bar marks a selection, the mark that does moves nothing, every thread keeps its
/// own face, and the lines that say nothing ("Ready", "Session saved") stay away until they are asked for.
/// </summary>
[Collection("ConsoleState")]
public class WebNextLookTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private static ILocatorAssertions Expect(ILocator l) => Assertions.Expect(l);

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    private const RegexOptions Any = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Rule = new(@"([^{};]*)\{([^{}]*)\}", Any);
    private static readonly Regex Side = new(@"border-(?:left|right|inline-start|inline-end|inline)(?:-color|-width)?\s*:\s*([^;}""'`]+)", Any);
    private static readonly Regex Edge = new(@"border-(?:top|bottom)(?:-color|-width)?\s*:\s*([^;}]+)", Any);
    private static readonly Regex InsetSide = new(@"inset\s+-?(?:\d*\.)?\d*[1-9]\d*px\s+0(?:px)?\b|\s-?[1-9]\d*px\s+0(?:px)?(?:\s+0(?:px)?)*\s+[^,;]*\binset\b", Any);
    private static readonly Regex InsetEdge = new(@"inset\s+0(?:px)?\s+-?\d*[1-9]\d*px\s+0", Any);
    private static readonly Regex Selected = new(@"\.on\b|\.active\b|\.selected\b|aria-(?:current|selected|pressed|checked)|data-active", Any);

    /// <summary>A side line may be a hairline in the two neutral line colours; anything thicker or coloured is a bar.</summary>
    private static bool IsBar(string value)
    {
        value = value.Trim();
        if (Regex.IsMatch(value, @"^(0(px)?|none|transparent|inherit|unset)\b", Any)) return false;
        var width = Regex.Match(value, @"(\d*\.?\d+)px", Any);
        if (width.Success && double.Parse(width.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) > 1) return true;
        return Regex.IsMatch(value, @"--(accent|amber|red|green|blue|text|mark|ink)\b|\b(thick|medium)\b", Any);
    }

    internal static List<string> Bars(string text)
    {
        var found = new List<string>();
        text = Regex.Replace(text, @"/\*.*?\*/", "", RegexOptions.Singleline);
        foreach (Match m in Side.Matches(text)) if (IsBar(m.Groups[1].Value)) found.Add(m.Value.Trim());
        foreach (Match m in InsetSide.Matches(text)) found.Add(m.Value.Trim());
        foreach (Match m in Regex.Matches(text, @"border(?:Left|Right|InlineStart)(?:Color|Width)?\s*[:=]\s*[^,;}]+", RegexOptions.CultureInvariant)) if (IsBar(m.Value.Split(':', '=')[^1].Trim(' ', '\'', '"', '`'))) found.Add(m.Value);
        foreach (Match m in Rule.Matches(text))
        {
            string on = m.Groups[1].Value.Trim(), body = m.Groups[2].Value;
            // A thin coloured strip laid along the side of a box.
            if (Regex.IsMatch(body, @"(?<![-\w])width\s*:\s*[1-6](\.\d+)?px", Any) && Regex.IsMatch(body, @"(?<![-\w])(left|right|inset)\s*:", Any)
                && Regex.IsMatch(body, @"(?<![-\w])(bottom\s*:|inset\s*:|height\s*:\s*100%)", Any) && Regex.IsMatch(body, @"background[^;]*--(accent|amber|red|green|blue|text|mark)\b", Any)) found.Add(on + " { side strip }");
            if (Selected.IsMatch(on) && (InsetEdge.IsMatch(body) || Edge.Matches(body).Any(e => IsBar(e.Groups[1].Value)))) found.Add(on + " { bar at the top or bottom edge }");
        }
        return found;
    }

    [Fact]
    public void NoColouredBarMarksAnything()
    {
        var root = RepoRoot();
        var files = new[] { Path.Combine("WebUi", "public"), Path.Combine("WebUi", "src"), Path.Combine("Runtime", "gallery") }
            .SelectMany(d => Directory.EnumerateFiles(Path.Combine(root, d), "*", SearchOption.AllDirectories))
            .Where(f => Path.GetExtension(f) is ".css" or ".ts" or ".tsx" or ".js" or ".html" && !f.Contains(Path.DirectorySeparatorChar + "vendor" + Path.DirectorySeparatorChar)).ToList();
        Assert.True(files.Count > 50, "the sources were not found");

        var found = files.SelectMany(f => Bars(File.ReadAllText(f)).Select(b => Path.GetRelativePath(root, f) + ": " + b)).ToList();

        Assert.True(found.Count == 0, "A coloured bar at the edge of an item is not used here. Put class \"marked\" on the words instead (WebUi/README.md, Design rules).\n" + string.Join("\n", found));
    }

    [Theory]
    [InlineData(".thr.on { box-shadow: inset 3px 0 0 var(--accent); }", true)]
    [InlineData(".a.flash { box-shadow: inset 2px 0 var(--accent); }", true)]
    [InlineData(".a { box-shadow: 3px 0 0 var(--accent) inset; }", true)]
    [InlineData(".note { border-left: 3px solid var(--amber); }", true)]
    [InlineData(".note { border-left: 1px solid var(--accent); }", true)]
    [InlineData(".note { border-inline-start: 4px solid #c00; }", true)]
    [InlineData(".a.on::before { content: ''; position: absolute; left: 0; top: 0; bottom: 0; width: 3px; background: var(--accent); }", true)]
    [InlineData(".tab[aria-selected=\"true\"] { border-bottom: 2px solid var(--accent); }", true)]
    [InlineData(".tab[aria-selected=\"true\"] { box-shadow: inset 0 2px 0 var(--accent); }", true)]
    [InlineData("el.style.borderLeft = '3px solid red'", true)]
    [InlineData(".side { border-right: 1px solid var(--border); }", false)]
    [InlineData(".quote { border-left: 1px solid var(--edge); }", false)]
    [InlineData(".a { box-shadow: inset 0 0 0 1px var(--accent); border-left: 0; }", false)]
    [InlineData("header { border-bottom: 3px double var(--border); }", false)]
    public void TheGuardKnowsABarFromALine(string css, bool bar) => Assert.Equal(bar, Bars(css).Count > 0);

    [Fact]
    public void EveryIconThatIsNamed_Exists()
    {
        var src = Path.Combine(RepoRoot(), "WebUi", "src");
        var known = Regex.Matches(File.ReadAllText(Path.Combine(src, "ui", "icons.ts")), @"(?<=[\s,{])'?([a-z]+)'?: 'M").Select(m => m.Groups[1].Value).ToHashSet();
        var used = Directory.EnumerateFiles(src, "*.ts*", SearchOption.AllDirectories).Where(f => !f.Contains("vendor"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"\$\{Icon\} name=""([a-z]+)""|\bicon=""([a-z]+)""|\bown\('[^']+', '[^']+', '([a-z]+)'").Select(m => m.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value)).ToHashSet();
        Assert.True(used.Count > 25);
        Assert.Empty(used.Except(known));
    }

    private static readonly (string Id, string Name)[] Threads = [("a1f39c02", "Notes"), ("5be2d718", "Fix"), ("c07e44a9", "Pick"), ("91d6b3f0", "Build"), ("3e8a5c67", "Read")];

    private async Task Run(Func<IPage, Func<string, object[], Task>, Task> body, string? settings = null)
    {
        await using var serve = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 1440, Height = 900 } });
        context.SetDefaultTimeout(10_000);
        // Panels appear at once, so that positions can be compared.
        await context.AddInitScriptAsync("localStorage.setItem('muxui.motion', '\"less\"')");
        if (settings is not null) await context.AddInitScriptAsync($"if (!localStorage.getItem('muxSettings.v1')) localStorage.setItem('muxSettings.v1', {JsonSerializer.Serialize(settings)});");
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        var live = new System.Collections.Concurrent.ConcurrentDictionary<string, IWebSocketRoute>();
        await page.RouteWebSocketAsync(url => url.Contains("replay=all"), socket =>
        {
            live[Regex.Match(socket.Url, "thread=([0-9a-f]+)").Groups[1].Value] = socket;
            socket.Send("""{"type":"replay_start"}""");
            socket.Send("""{"type":"replay_end"}""");
        });
        Task Json(string url, object json) => page.RouteAsync(url, route => route.FulfillAsync(new() { ContentType = "application/json", Body = JsonSerializer.Serialize(json) }));
        await Json("**/api/threads", new { max = 5, items = Threads.Select(t => new { id = t.Id, agent = "CodeAgent", name = t.Name }) });
        await Json("**/api/sessions", new { items = new[] { new { name = "2026-01-02_10-00-00", mtime = "2026-01-02T10:00:00Z", turnCount = 2, sizeBytes = 9999999, tag = "Old talk" } } });
        await Json("**/api/download/sessions/**", new { stateBag = new { InMemoryChatHistoryProvider = new { messages = Array.Empty<object>() } } });
        await page.GotoAsync(serve.Url + "/?ui=next");
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        await Expect(page.Locator(".thr")).ToHaveCountAsync(Threads.Length + 1);
        for (var i = 0; i < 100 && live.Count < Threads.Length + 1; i++) await page.WaitForTimeoutAsync(50);
        await body(page, (id, events) => { foreach (var e in events) live[id].Send(JsonSerializer.Serialize(e)); return Task.CompletedTask; });
        Assert.Empty(errors);
    }

    private static readonly object Start = new { type = "agent_turn_start", agent = "MuxAgent" };
    private static readonly object Said = new { type = "stream", agent = "MuxAgent", text = "Here it is." };
    private static readonly object[] End = [new { type = "stream_end", agent = "MuxAgent" }, new { type = "agent_turn_end", tokens = 1200 }, new { type = "debug", message = "[AGENT SESSION] Saved to /box/Sessions/2026-01-02_10-00-00" }, new { type = "prompt" }];

    private static Task<string[]> Faces(IPage page) => page.EvaluateAsync<string[]>("() => [...document.querySelectorAll('.thr')].map((e) => e.dataset.row + ' ' + e.querySelector('.face').dataset.face)");

    [BrowserFact]
    public Task EveryThreadHasItsOwnFace_AndKeepsIt() => Run(async (page, _) =>
    {
        // A thread that has said nothing yet has one line; its face still fits in the row.
        Assert.True(await page.EvaluateAsync<bool>("() => [...document.querySelectorAll('.thr')].every((e) => e.querySelector('.face').getBoundingClientRect().bottom < e.getBoundingClientRect().bottom)"));
        var first = await Faces(page);
        Assert.Equal(first.Length, first.Select(f => f.Split(' ')[1]).Distinct().Count());

        await page.ReloadAsync();
        await Expect(page.Locator(".thr")).ToHaveCountAsync(first.Length);
        Assert.Equal(first, await Faces(page));

        // Many threads: all different; one that leaves or joins changes nobody else's; the order does not matter.
        var problems = await page.EvaluateAsync<string>("""
            async () => {
              const { assign } = await import(document.querySelector('script[src*="main.js"]').src.replace('main.js', 'ui/faces.js'));
              const ids = Array.from({ length: 30 }, (_, i) => (i * 7919 * 65537 >>> 0).toString(16)), a = assign(ids, {});
              if (new Set(Object.values(a)).size !== 30) return 'two threads look alike';
              const b = assign([...ids.slice(5).reverse(), 'new'], a);
              if (ids.slice(5).some((id) => a[id] !== b[id])) return 'a face changed';
              if (JSON.stringify(assign(ids, { [ids[0]]: 'x', [ids[1]]: -4 })) === undefined || Object.values(assign(ids, { [ids[0]]: 1e9 })).some((n) => n > 1e3)) return 'a broken saved value was used';
              return '';
            }
            """);
        Assert.Equal("", problems);
    });

    [BrowserFact]
    public Task AFaceSaysItsState_InWordsAndInShape() => Run(async (page, send) =>
    {
        await send("5be2d718", [Start]);
        await send("c07e44a9", [Start, new { type = "confirm_request", prompt = "Go on?" }]);
        await send("91d6b3f0", [Start, new { type = "error", message = "It broke." }, new { type = "prompt" }]);
        await send("3e8a5c67", [Start, Said, .. End]);
        await send("", [Start, Said, .. End]);
        ILocator Face(string id) => page.Locator($".thr[data-row='{id}'] .face");

        foreach (var (id, word) in new[] { ("a1f39c02", "Quiet"), ("5be2d718", "Working"), ("c07e44a9", "Needs you"), ("91d6b3f0", "Failed"), ("3e8a5c67", "New reply"), ("", "Done") })
        {
            await Expect(Face(id)).ToHaveAttributeAsync("aria-label", word);
            await Expect(Face(id)).ToHaveAttributeAsync("role", "img");
        }
        var shapes = await page.EvaluateAsync<string[]>("() => [...document.querySelectorAll('.thr .face')].map((f) => f.querySelector('.tell')?.innerHTML || 'none')");
        Assert.Equal(shapes.Length, shapes.Distinct().Count());
        // Told apart by the expression alone as well: which shapes the eyes and the mouth are made of.
        var looks = await page.EvaluateAsync<string[]>("() => [...document.querySelectorAll('.thr .face')].map((f) => [...f.querySelectorAll('.eyes *')].map((e) => e.tagName + (e.getAttribute('d') || '').replace(/[-\\d. ]+/g, '') + (e.getAttribute('ry') || '')).join())");
        Assert.NotEqual(looks[2], looks[5]);

        // Read: the reply is no longer new. A new message: no longer done.
        await page.Locator(".thr[data-row='3e8a5c67']").ClickAsync();
        await Expect(Face("3e8a5c67")).ToHaveAttributeAsync("aria-label", "Done");
        await send("3e8a5c67", [new { type = "user_input", text = "more" }]);
        await Expect(Face("3e8a5c67")).ToHaveAttributeAsync("aria-label", "Working");
        // Stopped by hand is not done.
        await send("3e8a5c67", [new { type = "info", message = "Turn cancelled by user" }, new { type = "prompt" }]);
        await Expect(Face("3e8a5c67")).ToHaveAttributeAsync("aria-label", "Quiet");
    });

    [BrowserFact]
    public Task TheMarkMovesNothing() => Run(async (page, _) =>
    {
        const string boxes = "(s) => [...document.querySelectorAll(s)].map((e) => { const r = e.getBoundingClientRect(); return [r.x, r.y, r.width, r.height].join(); })";
        const string marked = "(s) => [...document.querySelectorAll(s)].filter((e) => getComputedStyle(e).clipPath !== 'none').map((e) => e.textContent)";
        var before = await page.EvaluateAsync<string[]>(boxes, ".thr, .thr .name, .ses, .ses .name");
        // In the sidebar the whole card or row is filled; its words stay as they are.
        const string filled = "() => { const all = [...document.querySelectorAll('.thr, .ses')], fill = (e) => getComputedStyle(e).backgroundColor, usual = (e) => all.filter((x) => x.className.split(' ')[0] === e.className.split(' ')[0] && x.getAttribute('aria-current') !== 'true').map(fill); return all.filter((e) => e.getAttribute('aria-current') === 'true' && !usual(e).includes(fill(e))).map((e) => e.querySelector('.name').textContent); }";
        await page.Mouse.MoveAsync(900, 300);
        Assert.Equal(["Main"], await page.EvaluateAsync<string[]>(filled));
        await page.Locator(".ses").ClickAsync();
        await Expect(page.Locator(".ses[aria-current=true]")).ToHaveCountAsync(1);
        await page.Mouse.MoveAsync(900, 300);
        Assert.Equal(["Old talk"], await page.EvaluateAsync<string[]>(filled));
        Assert.Empty(await page.EvaluateAsync<string[]>(marked, ".thr .marked, .ses .marked"));
        Assert.Equal(before, await page.EvaluateAsync<string[]>(boxes, ".thr, .thr .name, .ses, .ses .name"));

        await page.EvaluateAsync("dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'settings' }))");
        var nav = page.Locator(".set-body nav button");
        await Expect(nav.First).ToHaveAttributeAsync("aria-current", "true");
        before = await page.EvaluateAsync<string[]>(boxes, ".set-body nav button, .set-body nav span");
        await nav.Nth(3).ClickAsync();
        await Expect(nav.Nth(3)).ToHaveAttributeAsync("aria-current", "true");
        Assert.Equal(before, await page.EvaluateAsync<string[]>(boxes, ".set-body nav button, .set-body nav span"));
        Assert.Single(await page.EvaluateAsync<string[]>(marked, ".set-body nav .marked"));
    });

    /// <summary>Contrast of the words of every selected thing against the plate behind them, also under the pointer.</summary>
    [BrowserFact]
    public async Task WhatIsSelected_IsReadableOnItsPlate()
    {
        foreach (var (theme, scheme) in new[] { ("", "light"), ("", "dark"), ("bench", "dark"), ("latte", "light"), ("gruvbox", "dark") }) await Readable(theme, scheme);
    }

    private Task Readable(string theme, string scheme) => Run(async (page, _) =>
    {
        await page.EvaluateAsync("([t, s]) => { if (t) localStorage.setItem('mux-theme-state', JSON.stringify({ id: t, overrides: {} })); localStorage.setItem('muxui.scheme', JSON.stringify(s)); }", new[] { theme, scheme });
        await page.EmulateMediaAsync(new() { ColorScheme = scheme == "dark" ? ColorScheme.Dark : ColorScheme.Light });
        await page.ReloadAsync();
        await Expect(page.Locator(".thr")).ToHaveCountAsync(Threads.Length + 1);
        await page.EvaluateAsync("dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'settings' }))");
        await Expect(page.Locator(".set-body nav button").First).ToBeVisibleAsync();

        // The quiet words of the sidebar and the message box, on the fill behind them, once the fills have stopped changing.
        await page.WaitForFunctionAsync("() => !document.getAnimations().some((a) => a instanceof CSSTransition)");
        Assert.Equal("", await page.EvaluateAsync<string>("""
            () => {
              const c = document.createElement('canvas').getContext('2d', { willReadFrequently: true }), bad = [];
              const at = (v) => { c.clearRect(0, 0, 1, 1); c.fillStyle = v; c.fillRect(0, 0, 1, 1); return c.getImageData(0, 0, 1, 1).data; };
              const lum = (d) => { const f = (n) => { n /= 255; return n <= .04045 ? n / 12.92 : ((n + .055) / 1.055) ** 2.4; }; return .2126 * f(d[0]) + .7152 * f(d[1]) + .0722 * f(d[2]); };
              for (const s of ['.thr.on .name', '.thr.on time', '.thr:not(.on) .name', '.thr:not(.on) time', '.ses .name', '.ses time', '.newt .btn', '.dock-foot button', '.composer .pick', '.composer .send', '.composer textarea']) {
                const e = [...document.querySelectorAll(s)].find((x) => x.getClientRects().length); if (!e) { bad.push(s + ' is missing'); continue; }
                let b = e; while (at(getComputedStyle(b).backgroundColor)[3] < 255) b = b.parentElement;
                const x = lum(at(getComputedStyle(e).color)), y = lum(at(getComputedStyle(b).backgroundColor)), n = (Math.max(x, y) + .05) / (Math.min(x, y) + .05);
                if (n < 4.5) bad.push(s + ' ' + n.toFixed(1));
              }
              // The chosen thread stands out by its lightness too, not only by its colour.
              const fill = (s) => lum(at(getComputedStyle(document.querySelector(s)).backgroundColor)), a = fill('.thr.on'), o = fill('.thr:not(.on)'), far = (Math.max(a, o) + .05) / (Math.min(a, o) + .05);
              if (far < 1.8) bad.push('the chosen thread is only ' + far.toFixed(1) + ' away from the others');
              return bad.join(', ');
            }
            """));

        foreach (var selector in new[] { ".set-body nav [aria-current=true] .marked", ".set-page .seg > [aria-pressed=true]", ".spaces > [aria-current=true]" })
        {
            var it = page.Locator(selector).First;
            await it.HoverAsync();
            var contrast = await it.EvaluateAsync<double>("""
                (e) => {
                  const c = document.createElement('canvas').getContext('2d', { willReadFrequently: true });
                  const lum = (v) => { c.clearRect(0, 0, 1, 1); c.fillStyle = v; c.fillRect(0, 0, 1, 1); const f = (n) => { n /= 255; return n <= .04045 ? n / 12.92 : ((n + .055) / 1.055) ** 2.4; }; const [r, g, b] = c.getImageData(0, 0, 1, 1).data; return .2126 * f(r) + .7152 * f(g) + .0722 * f(b); };
                  const own = getComputedStyle(e), plate = own.clipPath !== 'none' ? own : getComputedStyle(e, '::before');
                  if (plate.clipPath === 'none') return 0;
                  const a = lum(own.color), b = lum(plate.backgroundColor);
                  return (Math.max(a, b) + .05) / (Math.min(a, b) + .05);
                }
                """);
            Assert.True(contrast >= 4.5, $"{theme} {scheme} {selector}: {contrast:0.0}");
        }
    });

    [BrowserFact]
    public Task TheSidebarLine_ShowsNoMarkup() => Run(async (page, send) =>
    {
        await send("5be2d718", [Start, new { type = "stream", agent = "MuxAgent", text = "The *second* one is **much** better, _really_: see [the notes](https://example.com/a_b), keep `my_file_name` and 2 * 3 * 4." }, .. End]);
        await Expect(page.Locator(".thr[data-row='5be2d718'] .l2")).ToHaveTextAsync("New: The second one is much better, really: see the notes, keep my_file_name and 2 * 3 * 4.");
    });

    [BrowserFact]
    public Task ReadyAndSessionSaved_AreQuietByDefault() => Run(async (page, send) =>
    {
        var footer = page.Locator("[data-mux=footer]");
        var height = (await footer.BoundingBoxAsync())!.Height;
        await Expect(footer).Not.ToContainTextAsync("Ready");
        await Expect(footer.Locator(".mark")).ToHaveCountAsync(0);

        await send("", [Start, Said]);
        await Expect(footer).ToContainTextAsync("Working");
        Assert.Equal(height, (await footer.BoundingBoxAsync())!.Height);
        await send("", End);
        await Expect(footer).Not.ToContainTextAsync("Working");
        await Expect(page.Locator(".turn-end")).ToBeVisibleAsync();
        await Expect(page.Locator(".turn-end .saved")).ToHaveCountAsync(0);
        await send("", [Start, new { type = "confirm_request", prompt = "Go on?" }]);
        await Expect(footer).ToContainTextAsync("Needs your answer");
    });

    /// <summary>From half a pixel on, the content of a panel was drawn over the right or lower edge of its frame, and the outline of the focused panel had a gap.</summary>
    [BrowserFact]
    public Task FramesStandOnWholePixels_SoTheOutlineOfTheFocusedPanelIsComplete() => Run(async (page, _) =>
    {
        await page.EvaluateAsync("() => dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'files' }))");
        await Expect(page.Locator(".pane[data-panel=files]")).ToBeVisibleAsync();
        foreach (var (w, h) in new[] { (1440, 900), (1441, 867), (1366, 900), (1283, 900), (1283, 867) })
        {
            await page.SetViewportSizeAsync(w, h);
            await page.WaitForTimeoutAsync(700);
            var off = await page.EvaluateAsync<string[]>("""
                () => [...document.querySelectorAll('.frame')].flatMap(f => { const r = f.getBoundingClientRect();
                  return [r.left, r.top, r.right, r.bottom].filter(v => Math.abs(v - Math.round(v)) > .02).map(String); })
                """);
            Assert.True(off.Length == 0, $"{w}x{h}: {string.Join(", ", off)}");
        }
    });

    [BrowserFact]
    public Task ReadyAndSessionSaved_ComeBackWhenSwitchedOn() => Run(async (page, send) =>
    {
        await Expect(page.Locator("[data-mux=footer]")).ToContainTextAsync("Ready");
        await send("", [Start, Said, .. End]);
        await Expect(page.Locator(".turn-end .saved")).ToBeVisibleAsync();
    }, """{"showReady":true,"showSavedBanner":true}""");

    [BrowserFact]
    public Task TheOldPagesStandardForSessionSaved_IsNotTakenForAChoice() => Run(async (page, send) =>
    {
        await send("", [Start, Said, .. End]);
        await Expect(page.Locator(".turn-end")).ToBeVisibleAsync();
        await Expect(page.Locator(".turn-end .saved")).ToHaveCountAsync(0);

        await page.EvaluateAsync("localStorage.setItem('muxSettings.v1', JSON.stringify({ ...JSON.parse(localStorage.getItem('muxSettings.v1')), showSavedBanner: true }))");
        await page.ReloadAsync();
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        Assert.True(await page.EvaluateAsync<bool>("JSON.parse(localStorage.getItem('muxSettings.v1')).showSavedBanner"));
    }, """{"showCharCounter":true,"showSavedBanner":true}""");
}
