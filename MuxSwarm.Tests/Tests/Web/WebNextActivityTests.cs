using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>The activity line, the user's message and the Extensions panel of a setup whose agent lacks the tools. The engine side is scripted.</summary>
[Collection("ConsoleState")]
public sealed class WebNextActivityTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private sealed class Ui(IPage page)
    {
        public IPage Page { get; } = page;
        public IWebSocketRoute? Socket;
        public object Ext = new { enabled = true, templates = new[] { "blank" }, extensions = Array.Empty<object>(), withoutTools = Array.Empty<string>(), thinking = Words("...", 600, "Plotting", "Brewing") };
        public List<string> Posted { get; } = [];
        public void Emit(params object[] events) { foreach (var e in events) Socket!.Send(JsonSerializer.Serialize(e)); }
        public ILocator Status => Page.Locator(".transcript .status");
        public static object Words(string suffix, int ms, params string[] words) => new { words, intervalMs = ms, suffix };
    }

    private async Task Run(Func<Ui, Task> body, Action<Ui>? before = null, string serve = """{"accessFromPage":true,"authRequired":true}""", Dictionary<string, string>? storage = null, bool phone = false)
    {
        await using var server = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = phone ? new() { Width = 390, Height = 844 } : new() { Width = 1440, Height = 900 }, IsMobile = phone, HasTouch = phone });
        context.SetDefaultTimeout(10_000);
        await context.AddInitScriptAsync($"for (const [k, v] of Object.entries({JsonSerializer.Serialize(storage ?? [])})) localStorage.setItem(k, v)");
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        var ui = new Ui(page);
        before?.Invoke(ui);
        await page.RouteWebSocketAsync(url => url.Contains("replay=all"), s => { s.OnMessage(_ => { }); s.Send("""{"type":"replay_start"}"""); s.Send("""{"type":"replay_end"}"""); ui.Socket = s; });
        Task Json(string url, Func<IRequest, string> text) => page.RouteAsync(url, r => r.FulfillAsync(new() { ContentType = "application/json", Body = text(r.Request) }));
        await Json("**/api/status*", _ => """{"mode":"agent","agent":"MuxAgent","model":"m"}""");
        await Json("**/api/config", _ => $$"""{"serve":{{serve}}}""");
        await Json("**/api/ext", _ => JsonSerializer.Serialize(ui.Ext));
        await Json("**/api/extensions-on", r =>
        {
            ui.Posted.Add(r.PostData ?? "");
            ui.Ext = new { enabled = true, templates = new[] { "blank" }, extensions = Array.Empty<object>(), withoutTools = Array.Empty<string>() };
            return """{"message":"Extensions are on: MuxAgent can build and open them."}""";
        });
        await page.GotoAsync(server.Url + "/?ui=next");
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        for (var i = 0; i < 100 && ui.Socket is null; i++) await page.WaitForTimeoutAsync(50);
        await body(ui);
        Assert.Empty(errors);
    }

    [BrowserFact]
    public Task TheActivityLine_CyclesTheWordsOfTheTerminal_AndStillSaysWhatReallyRuns() => Run(async ui =>
    {
        ui.Emit(new { type = "user_input", text = "Go." }, new { type = "agent_turn_start", agent = "MuxAgent" }, new { type = "stream", text = "A reply " });
        var word = ui.Status.Locator(".word");
        await Expect(word).ToHaveTextAsync("Plotting...");
        double height = (await ui.Status.BoundingBoxAsync())!.Height;
        await Expect(word).ToHaveTextAsync("Brewing...");
        Assert.Equal(height, (await ui.Status.BoundingBoxAsync())!.Height);
        await Expect(word).ToHaveTextAsync("Plotting...");
        // One steady word for a screen reader; the changing one is hidden from it.
        Assert.Equal("true", await word.GetAttributeAsync("aria-hidden"));
        await Expect(ui.Status.Locator(".sr")).ToHaveTextAsync("Working");

        // An extension brings its own words: no reload, no restart.
        ui.Ext = new { enabled = true, templates = Array.Empty<string>(), extensions = Array.Empty<object>(), withoutTools = Array.Empty<string>(), thinking = Ui.Words("~", 600, "Warp drive charging") };
        ui.Emit(new { type = "ui_apps_changed" });
        await Expect(word).ToHaveTextAsync("Warp drive charging~");

        ui.Emit(new { type = "tool_call", agent = "MuxAgent", tool = "read_file", callId = "c1", args = "{}" });
        await Expect(ui.Status).ToHaveTextAsync("Running read_file");
        ui.Emit(new { type = "tool_result", agent = "MuxAgent", tool = "read_file", callId = "c1", result = "x" });
        await Expect(word).ToHaveTextAsync("Warp drive charging~");
        ui.Emit(new { type = "compaction_start" });
        await Expect(ui.Status).ToHaveCountAsync(0);
        await Expect(ui.Page.Locator(".compaction")).ToContainTextAsync("Compacting");
    });

    [BrowserFact]
    public Task WithReducedMotion_TheWordsChangeWithoutAnimation() => Run(async ui =>
    {
        ui.Emit(new { type = "user_input", text = "Go." }, new { type = "agent_turn_start", agent = "MuxAgent" });
        await Expect(ui.Status.Locator(".word")).ToHaveTextAsync("Brewing...");
        Assert.Equal("none", await ui.Status.Locator(".word").EvaluateAsync<string>("e => getComputedStyle(e).animationName"));
    }, storage: new() { ["muxui.motion"] = "\"less\"" });

    [BrowserTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheUsersMessage_HasTheSizeOfTheMessageBox_AndSmallGaps(bool phone) => Run(async ui =>
    {
        ui.Emit(new { type = "user_input", text = "First part.\nIts second line.\n\n\nSecond part." });
        var p = ui.Page.Locator("[data-mux=msg-user] .bubble p");
        await Expect(p).ToHaveCountAsync(2);
        await Expect(p.First).ToHaveTextAsync("First part.\nIts second line.", new() { UseInnerText = true });
        var s = await p.First.EvaluateAsync<double[]>("e => { const c = getComputedStyle(e); return [parseFloat(c.fontSize), parseFloat(c.lineHeight)]; }");
        Assert.Equal(15, s[0], 1);
        Assert.InRange(s[1] / s[0], 1.45, 1.55);
        var a = (await p.First.BoundingBoxAsync())!; var b = (await p.Last.BoundingBoxAsync())!;
        Assert.InRange(b.Y - a.Y - a.Height, 4, s[1] - 4);          // less than an empty line
        if (!phone)
        {
            await ui.Page.EvaluateAsync("() => document.documentElement.style.setProperty('--ui-size', '18px')");
            Assert.Equal(await ui.Page.Locator(".composer textarea").EvaluateAsync<string>("e => getComputedStyle(e).fontSize"), await p.First.EvaluateAsync<string>("e => getComputedStyle(e).fontSize"));
        }
    }, phone: phone);

    [BrowserTheory]
    [InlineData(false, "Extensions are off", "Turn them on")]
    [InlineData(true, "MuxAgent has no tools for extensions", "Give it the tools")]
    public Task TheExtensionsPanel_SaysWhatTheAgentLacks_AndAClickTurnsItOn(bool enabled, string says, string button) => Run(async ui =>
    {
        await ui.Page.EvaluateAsync("() => dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'extensions' }))");
        var line = ui.Page.Locator(".ext-tell");
        await Expect(line).ToContainTextAsync(says);
        Assert.Empty(ui.Posted);                                   // nothing is added unasked
        await line.GetByRole(AriaRole.Button, new() { Name = button }).ClickAsync();
        await Expect(line).ToContainTextAsync("Extensions are on: MuxAgent");
        Assert.Equal("MuxAgent", JsonDocument.Parse(Assert.Single(ui.Posted)).RootElement.GetProperty("agent").GetString());
    }, ui => ui.Ext = new { enabled, templates = Array.Empty<string>(), extensions = Array.Empty<object>(), withoutTools = new[] { "MuxAgent" } });

    [BrowserFact]
    public Task TheExtensionsPanel_OffersNoSwitchOnAnOpenServer() => Run(async ui =>
    {
        await ui.Page.EvaluateAsync("() => dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'extensions' }))");
        await Expect(ui.Page.Locator(".ext-tell")).ToContainTextAsync("type /extensions on on the computer that runs Mux");
        await Expect(ui.Page.Locator(".ext-tell button")).ToHaveCountAsync(0);
    }, ui => ui.Ext = new { enabled = false, templates = Array.Empty<string>(), extensions = Array.Empty<object>(), withoutTools = new[] { "MuxAgent" } }, """{"accessFromPage":false,"authRequired":false}""");

    /// <summary>The recipe as the skill prints it: the sound goes on without its panel and through a new version, and ends with the extension.</summary>
    [BrowserFact]
    public Task TheSoundRecipe_PlaysOnWithoutItsPanel_AndEndsWithTheExtension()
    {
        var recipe = File.ReadAllText(Path.Combine(FakeServe.RepoRoot(), "Skills", "bundled", "extensions", "references", "recipes.md")).Replace("\r\n", "\n");
        var code = Regex.Match(recipe, "`apps/radio/web/view\\.js`\n```js\n(.*?)\n```", RegexOptions.Singleline).Groups[1].Value;
        Assert.NotEmpty(code);
        object Ext(string rev, string state) => new { enabled = true, templates = Array.Empty<string>(), withoutTools = Array.Empty<string>(), extensions = new[] { new { name = "radio", kind = "app", state, rev, version = "1", description = "", api = 1,
            errors = Array.Empty<string>(), css = Array.Empty<string>(), themes = Array.Empty<string>(), commands = Array.Empty<string>(), tools = Array.Empty<string>(), log = Array.Empty<string>(), reports = new { }, process = false,
            components = new[] { new { id = "view", module = "view.js", slot = "panel", title = "Radio" } } } } };
        return Run(async ui =>
        {
            await ui.Page.EvaluateAsync("() => { const A = window.Audio; window.made = []; window.Audio = function () { const a = new A(); window.made.push(a); return a; }; }");
            await ui.Page.RouteAsync("**/ext/radio/**", r => r.FulfillAsync(new() { ContentType = "text/javascript", Body = code }));
            await ui.Page.RouteAsync("https://radio.test/**", r => r.FulfillAsync(new() { ContentType = "audio/wav", BodyBytes = Silence() }));
            Task Open() => ui.Page.EvaluateAsync("() => dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'radio/view' }))");
            Task Playing(bool on) => ui.Page.WaitForFunctionAsync("on => window.made.length === 1 && window.made[0].paused !== on && (!on || window.made[0].currentTime > 0)", on);
            ui.Ext = Ext("r1", "on");
            ui.Emit(new { type = "ui_apps_changed" });
            await Open();
            var panel = ui.Page.Locator(".pane[data-panel='radio/view']");
            await panel.GetByLabel("Address of the sound").FillAsync("https://radio.test/a.wav");
            await panel.GetByRole(AriaRole.Button, new() { Name = "Play" }).ClickAsync();
            await Playing(true);
            ui.Ext = Ext("r2", "on");                                                             // a saved change: a new version of the module
            ui.Emit(new { type = "ui_apps_changed" });
            await Expect(panel.GetByRole(AriaRole.Button, new() { Name = "Pause" })).ToBeVisibleAsync();
            ui.Emit(new { type = "ext_layout", source = "api", ops = new[] { new { op = "close", panel = "radio/view" } } });
            await Expect(panel).ToHaveCountAsync(0);
            await Playing(true);
            await Open();
            await Expect(panel.GetByRole(AriaRole.Button, new() { Name = "Pause" })).ToBeVisibleAsync();
            ui.Ext = Ext("r2", "closed");
            ui.Emit(new { type = "ui_apps_changed" });
            await Playing(false);
        });
    }

    /// <summary>Twenty seconds of silence.</summary>
    private static byte[] Silence()
    {
        const int rate = 8000, n = rate * 20;
        using var s = new MemoryStream();
        using var w = new BinaryWriter(s);
        w.Write("RIFF"u8); w.Write(36 + n); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate); w.Write((short)1); w.Write((short)8); w.Write("data"u8); w.Write(n);
        w.Write(Enumerable.Repeat((byte)128, n).ToArray());
        return s.ToArray();
    }

    [BrowserFact]
    public Task SoundAndVideoMayComeFromOtherSites_ScriptsStylesAndFontsMayNot() => Run(async ui =>
    {
        var blocked = await ui.Page.EvaluateAsync<string[]>("""
            async () => {
              const out = [];
              addEventListener('securitypolicyviolation', (e) => out.push(e.effectiveDirective + ' ' + new URL(e.blockedURI).protocol));
              const add = (tag, set) => { const e = document.createElement(tag); Object.assign(e, set); document.head.append(e); };
              new Audio('https://media.invalid/a.mp3').load(); add('video', { src: 'https://media.invalid/a.mp4' });
              new Audio('http://media.invalid/a.mp3').load();
              add('script', { src: 'https://media.invalid/a.js' }); add('link', { rel: 'stylesheet', href: 'https://media.invalid/a.css' });
              await new FontFace('x', 'url(https://media.invalid/a.woff2)').load().catch(() => {});
              await new Promise((r) => setTimeout(r, 600));
              return [...new Set(out)].sort();
            }
            """);
        Assert.Equal(["font-src https:", "media-src http:", "script-src-elem https:", "style-src-elem https:"], blocked);
    });
}
