using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>The new web UI in a browser. Any page error, console error or policy violation fails the test.</summary>
[Collection("ConsoleState")]
public sealed class WebNextPageTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private const string Violations =
        "window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI));";

    private async Task Open(Func<IPage, ILocator, Task> body, WebNextServe serve, List<string> problems,
        ColorScheme scheme = ColorScheme.Light)
    {
        await using var context = await browser.Browser.NewContextAsync(new() { ColorScheme = scheme });
        context.SetDefaultTimeout(10_000);
        var page = await context.NewPageAsync();
        await page.AddInitScriptAsync(Violations);
        page.PageError += (_, e) => problems.Add(e);
        page.Console += (_, m) => { if (m.Type == "error") problems.Add(m.Text); };
        await page.GotoAsync(serve.Url + "/?ui=next");
        await body(page, page.Locator("[data-mux=connection]"));
    }

    // The bridge a desktop shell defines before the page's own scripts run (docs/desktop.md), noting every call.
    private const string Shell = """
        window.calls = []; const call = (n) => (...a) => { window.calls.push([n, ...a]); return Promise.resolve(); };
        let max = false; const heard = [];
        window.muxHost = { platform: 'windows', version: 't', capabilities: ['window', 'theme', 'openExternal'],
          window: { controls: '%KIND%', minimize: call('min'), close: call('close'), startDrag: call('drag'), isMaximized: async () => max,
            toggleMaximize: async () => { max = !max; window.calls.push(['max']); heard.forEach((f) => f(max)); }, onMaximizedChange: (f) => heard.push(f) },
          theme: { set: call('theme') }, openExternal: call('open') };
        """;

    [BrowserFact]
    public Task InTheDesktopShell_TheHeaderIsTheTitleBar() => InTheDesktopShell_TheHeaderIsTheTitleBar_AndColoursAndLinksGoToTheShell(null);

    [BrowserFact]
    public Task InTheDesktopShell_TheSignInFormHasWindowButtonsToo() => InTheDesktopShell_TheHeaderIsTheTitleBar_AndColoursAndLinksGoToTheShell("s3cret");

    private async Task InTheDesktopShell_TheHeaderIsTheTitleBar_AndColoursAndLinksGoToTheShell(string? token)
    {
        await using var serve = await WebNextServe.StartAsync(token);
        await using var context = await browser.Browser.NewContextAsync();
        context.SetDefaultTimeout(10_000);
        var page = await context.NewPageAsync();
        await page.AddInitScriptAsync(Shell.Replace("%KIND%", "web"));
        await page.GotoAsync(serve.Url + "/?host=tauri-win");
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync(token is null ? "connected" : "sign in");
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-mux-host", "windows");
        var controls = page.Locator(".host-controls");

        await controls.GetByRole(AriaRole.Button, new() { Name = "Minimize" }).ClickAsync();
        await controls.GetByRole(AriaRole.Button, new() { Name = "Maximize" }).ClickAsync();
        await controls.GetByRole(AriaRole.Button, new() { Name = "Restore" }).ClickAsync();
        await page.Locator("header .logo").ClickAsync();
        await page.EvaluateAsync("() => { const a = document.createElement('a'); a.href = 'https://example.com/x'; a.textContent = 'out'; document.getElementById('app').append(a); a.click(); }");
        await controls.GetByRole(AriaRole.Button, new() { Name = "Close" }).ClickAsync();

        var calls = await page.EvaluateAsync<string[]>("window.calls.map((c) => c[0])");
        Assert.Equal(["min", "max", "max", "drag", "open", "close"], calls.Where(c => c != "theme"));
        Assert.Matches("^#[0-9a-f]{6}$", await page.EvaluateAsync<string>("window.calls.find((c) => c[0] === 'theme')[2]"));
        // No control of the page lies under the window buttons.
        Assert.True(await page.EvaluateAsync<bool>("[...document.querySelectorAll('header button')].every((b) => b.getBoundingClientRect().right <= document.querySelector('.host-controls').getBoundingClientRect().left)"));
    }

    [BrowserFact]
    public async Task WithoutAShell_OrWithItsOwnButtons_ThePageDrawsNone()
    {
        await using var serve = await WebNextServe.StartAsync();
        foreach (var kind in new[] { null, "native-left" })
        {
            await using var context = await browser.Browser.NewContextAsync();
            var page = await context.NewPageAsync();
            if (kind is not null) await page.AddInitScriptAsync(Shell.Replace("%KIND%", kind));
            await page.GotoAsync(serve.Url + "/");
            await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
            await Expect(page.Locator(".host-controls")).ToHaveCountAsync(0);
            Assert.Equal(kind is null ? "12px" : "80px", await page.EvaluateAsync<string>("getComputedStyle(document.querySelector('#app > header')).paddingLeft"));
        }
    }

    private static Task<string[]> Csp(IPage page) => page.EvaluateAsync<string[]>("window.__csp");

    [BrowserFact]
    public async Task TheShell_Connects_InLightAndDark_WithoutErrors()
    {
        await using var serve = await WebNextServe.StartAsync();
        var backgrounds = new List<string>();
        foreach (var scheme in new[] { ColorScheme.Light, ColorScheme.Dark })
        {
            var problems = new List<string>();
            await Open(async (page, status) =>
            {
                await Expect(status).ToHaveTextAsync("connected");
                await Expect(page.Locator("header h1")).ToHaveTextAsync("MUX");
                await Expect(page.Locator("[data-mux=composer-input]")).ToHaveCountAsync(1);
                backgrounds.Add(await page.EvaluateAsync<string>("getComputedStyle(document.body).backgroundColor"));
                Assert.Empty(await Csp(page));
            }, serve, problems, scheme);
            Assert.Empty(problems);
        }
        Assert.NotEqual(backgrounds[0], backgrounds[1]);
    }

    [BrowserFact]
    public async Task ADroppedServer_ShowsDisconnected_AndAnUpdatedOneReloadsThePage()
    {
        var problems = new List<string>();
        var serve = await WebNextServe.StartAsync();
        var port = new Uri(serve.Url).Port;
        var updated = Directory.CreateTempSubdirectory("mux-web-ui-").FullName;
        try
        {
            await Open(async (page, status) =>
            {
                await Expect(status).ToHaveTextAsync("connected");
                await page.EvaluateAsync("window.__before = true");
                await serve.DisposeAsync();
                await Expect(status).ToHaveTextAsync("disconnected");

                foreach (var file in Directory.EnumerateFiles(WebNextServe.BuiltRoot, "*", SearchOption.AllDirectories))
                {
                    var target = Path.Combine(updated, Path.GetRelativePath(WebNextServe.BuiltRoot, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target);
                }
                File.AppendAllText(Path.Combine(updated, "app.css"), "\n/* updated */\n");
                serve = await WebNextServe.StartAsync(root: updated, port: port);

                await page.WaitForFunctionAsync("() => window.__before === undefined");
                await Expect(status).ToHaveTextAsync("connected");
            }, serve, problems);
            // The attempts while the server was away are logged by the browser; nothing else may be.
            Assert.All(problems, p => Assert.Matches("ERR_CONNECTION|WebSocket|NS_ERROR|404", p));
        }
        finally
        {
            await serve.DisposeAsync();
            Directory.Delete(updated, recursive: true);
        }
    }

    [BrowserFact]
    public async Task WithAuthOn_ItAsksForTheToken_RejectsAWrongOne_AndRemembersTheRightOne()
    {
        await using var serve = await WebNextServe.StartAsync(token: "s3cret");
        var problems = new List<string>();
        await Open(async (page, status) =>
        {
            await Expect(status).ToHaveTextAsync("sign in");
            var box = page.GetByLabel("Access token");
            await box.FillAsync("wrong");
            await box.PressAsync("Enter");
            await Expect(page.GetByRole(AriaRole.Alert)).ToHaveTextAsync("That token was not accepted.");

            await box.FillAsync("s3cret");
            await box.PressAsync("Enter");
            await Expect(status).ToHaveTextAsync("connected");
            Assert.DoesNotContain("s3cret", page.Url);

            await page.ReloadAsync();
            await Expect(status).ToHaveTextAsync("connected");
            Assert.Equal("s3cret", await page.EvaluateAsync<string>("sessionStorage.getItem('mux.auth.token')"));
            Assert.Empty(await Csp(page));
        }, serve, problems);
        Assert.All(problems, p => Assert.Contains("401", p));
    }

    /// <summary>The page and the terminal share one saved layout, so both engines must agree after every recorded step
    /// (TileLayoutTests replays the same file).</summary>
    [BrowserFact]
    public async Task TheLayoutEngine_ReachesTheSameStates_AsTheTerminalOne()
    {
        await using var serve = await WebNextServe.StartAsync();
        var vectors = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "layout-vectors.json"));
        await Open(async (page, status) =>
        {
            await Expect(status).ToHaveTextAsync("connected");
            var result = await page.EvaluateAsync<string>("""
                async (text) => {
                  const L = await import(document.querySelector('script[type=module]').src.replace('main.js', 'core/layout.js'));
                  // A missing field and null mean the same, and field order does not matter.
                  const plain = (v) => Array.isArray(v) ? v.map(plain) : v && typeof v === 'object'
                    ? Object.fromEntries(Object.entries(v).filter(([, x]) => x != null).sort().map(([k, x]) => [k, plain(x)])) : v;
                  const same = (a, b) => JSON.stringify(plain(a)) === JSON.stringify(plain(b));
                  let steps = 0;
                  for (const run of JSON.parse(text)) {
                    let s = L.empty();
                    for (const { op, args, state } of run) {
                      s = op === 'go' ? L.go(s, L.rects(s.ws[s.cur].root, { x: 0, y: 0, w: 160, h: 48 }).frames, ...args) : L.ops[op](s, ...args);
                      if (!same(s, state)) return `step ${steps}: ${op} ${JSON.stringify(args)}`;
                      steps++;
                    }
                  }
                  return steps >= 900 ? 'same' : 'only ' + steps;
                }
                """, vectors);
            Assert.Equal("same", result);
        }, serve, []);
    }

    [BrowserFact]
    public async Task ThePolicy_StopsForeignAndInjectedScript_ButAllowsWhatLaterFeaturesLoad()
    {
        await using var serve = await WebNextServe.StartAsync();
        var problems = new List<string>();
        await Open(async (page, status) =>
        {
            await Expect(status).ToHaveTextAsync("connected");
            var result = await page.EvaluateAsync<string>("""
                async () => {
                  const load = (el) => new Promise(done => { el.onload = () => done('ran'); el.onerror = () => done('blocked');
                    document.body.appendChild(el); });
                  const script = (src) => load(Object.assign(document.createElement('script'), { src }));
                  const image = (src) => load(Object.assign(document.createElement('img'), { src }));
                  const injected = document.createElement('div');
                  injected.innerHTML = '<img src="/missing" onerror="window.__pwned = 1">';
                  document.body.appendChild(injected);
                  const inline = document.createElement('script'); inline.textContent = 'window.__pwned = 2';
                  document.body.appendChild(inline);
                  const png = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==';
                  const blob = URL.createObjectURL(await (await new Promise(done => {
                    const c = document.createElement('canvas'); c.width = c.height = 1; c.toBlob(b => done({ blob: () => b })); })).blob());
                  const out = { foreign: await script('https://scripts.invalid/x.js'), data: await image(png), blob: await image(blob) };
                  await new Promise(done => setTimeout(done, 300));
                  out.injected = window.__pwned === undefined ? 'blocked' : 'ran';
                  return JSON.stringify(out);
                }
                """);
            Assert.Equal("""{"foreign":"blocked","data":"ran","blob":"ran","injected":"blocked"}""", result);
        }, serve, problems);
    }
}
