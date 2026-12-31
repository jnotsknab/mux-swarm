using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Speech;
using static Microsoft.Playwright.Assertions;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>
/// The new web UI's browser panel and voice, in a browser with a fake microphone (a tone burst every two seconds).
/// The viewer socket and the transcriber are scripted; live voice runs through the engine's relay against the fake
/// realtime provider. Any page error or content-policy violation fails the test.
/// </summary>
[Collection("ConsoleState")]
public sealed class WebNextMediaTests : IAsyncLifetime
{
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private string _wav = "";
    private readonly List<string> _problems = [];

    public async Task InitializeAsync()
    {
        if (TestBrowser.Path is null) return;
        _wav = Path.Combine(Path.GetTempPath(), "mux-mic-" + Guid.NewGuid().ToString("N") + ".wav");
        File.WriteAllBytes(_wav, ToneBursts());
        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new()
        {
            ExecutablePath = TestBrowser.Path,
            Args = ["--use-fake-device-for-media-stream", "--use-fake-ui-for-media-stream",
                    $"--use-file-for-fake-audio-capture={_wav}", "--autoplay-policy=no-user-gesture-required"],
        });
    }

    public async Task DisposeAsync()
    {
        if (_browser is not null) await _browser.DisposeAsync();
        _playwright?.Dispose();
        if (_wav.Length > 0) File.Delete(_wav);
    }

    /// <summary>16 kHz mono PCM: one second of tone, one second of silence, three times.</summary>
    private static byte[] ToneBursts()
    {
        const int rate = 16000, n = rate * 6;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(36 + n * 2); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(n * 2);
        for (int i = 0; i < n; i++)
            w.Write((short)(i / rate % 2 == 1 ? Math.Sin(i * 2 * Math.PI * (300 + i % 500) / rate) * 12000 : 0));
        w.Flush();
        return ms.ToArray();
    }

    /// <summary>Serve's web UI and /ws, with the endpoints of this area scripted.</summary>
    private sealed class MediaServe : IAsyncDisposable
    {
        private WebApplication _app = null!;
        public string Url { get; private set; } = "";
        public object Status { get; set; } = new { enabled = true, status = "ready" };
        public ConcurrentQueue<JsonElement> Ops { get; } = new();
        public ConcurrentQueue<(string Type, byte[] Body)> Clips { get; } = new();
        public int TranscribeStatus { get; set; } = 200;
        public byte[] Frame { get; set; } = [];
        public WebSocket? Viewer { get; private set; }
        /// <summary>The browser is not ready yet: the viewer socket stays silent.</summary>
        public bool Hold { get; set; }
        public int Viewers;

        public static async Task<MediaServe> StartAsync()
        {
            var serve = new MediaServe();
            var b = WebApplication.CreateSlimBuilder();
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            b.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1));
            var app = serve._app = b.Build();
            app.UseWebSockets();
            ServeMode.SetAuthForTests(null);
            ServeMode.UseWebUi(app);
            app.Map("/ws", serve.Events);   // its own socket: the real one replays what other tests left behind
            app.MapGet("/api/health", () => Results.Json(new { version = "test" }));
            app.MapGet("/api/browser", () => Results.Json(serve.Status));
            app.Map("/api/browser/ws", serve.View);
            app.MapPost("/api/voice/transcribe", async (HttpContext ctx) =>
            {
                using var ms = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(ms);
                serve.Clips.Enqueue((ctx.Request.ContentType ?? "", ms.ToArray()));
                return serve.TranscribeStatus == 200 ? Results.Json(new { text = "[BLANK_AUDIO]\nwords from the fake" })
                    : Results.Json(new { error = "whisper is not installed yet" }, statusCode: serve.TranscribeStatus);
            });
            app.Map("/api/speech/live", SpeechLiveRelay.Handle);
            ServeMode.MapSpeechVoice(app);
            await app.StartAsync();
            serve.Url = app.Urls.First().TrimEnd('/');
            return serve;
        }

        /// <summary>Lines the page sent to serve.</summary>
        public ConcurrentQueue<string> Lines { get; } = new();

        private async Task Events(HttpContext ctx)
        {
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var buf = new byte[1 << 16];
            try
            {
                while (ws.State == WebSocketState.Open)
                {
                    var r = await ws.ReceiveAsync(buf, ctx.RequestAborted);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    Lines.Enqueue(Encoding.UTF8.GetString(buf, 0, r.Count));
                }
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
        }

        private async Task View(HttpContext ctx)
        {
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            Viewer = ws;
            Interlocked.Increment(ref Viewers);
            if (!Hold) await Send(new { type = "tabs", active = "a", tabs = new[] { new { id = "a", title = "<b>First</b>", url = "https://example.com/" }, new { id = "b", title = "Second", url = "about:blank" } } });
            if (!Hold) await Send(new { type = "status", status = "ready" });
            if (!Hold) await Send(new { type = "frame", data = Convert.ToBase64String(Frame) });
            var buf = new byte[1 << 16];
            try
            {
                while (ws.State == WebSocketState.Open)
                {
                    var r = await ws.ReceiveAsync(buf, ctx.RequestAborted);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    Ops.Enqueue(JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, r.Count)).RootElement.Clone());
                }
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
        }

        public Task Send(object o) => Viewer!.SendAsync(JsonSerializer.SerializeToUtf8Bytes(o), WebSocketMessageType.Text, true, CancellationToken.None);

        public async Task<JsonElement> Op(Func<JsonElement, bool> match)
        {
            for (int i = 0; i < 250; i++)
            {
                foreach (var op in Ops) if (match(op)) return op;
                await Task.Delay(20);
            }
            throw new TimeoutException("op not seen; last: " + string.Join(" ", Ops.TakeLast(3).Select(o => o.GetRawText())));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private static string S(JsonElement op, string name) => op.TryGetProperty(name, out var v) ? v.ToString() : "";
    private static bool Is(JsonElement op, string kind, string? type = null) => S(op, "op") == kind && (type is null || S(op, "type") == type);

    private const string Watch = """
        window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI));
        window.__tracks = []; const gum = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
        navigator.mediaDevices.getUserMedia = async (c) => { const s = await gum(c); window.__tracks.push(...s.getTracks()); return s; };
        """;
    private const string NoBrowserSpeech = "delete window.SpeechRecognition; delete window.webkitSpeechRecognition;";

    private async Task<IPage> Open(MediaServe serve, string init = "")
    {
        var context = await _browser!.NewContextAsync();
        context.SetDefaultTimeout(15_000);
        await context.GrantPermissionsAsync(["microphone", "clipboard-read", "clipboard-write"]);
        var page = await context.NewPageAsync();
        await page.AddInitScriptAsync(Watch + init);
        page.PageError += (_, e) => _problems.Add(e);
        await page.GotoAsync(serve.Url + "/?ui=next");
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        return page;
    }

    private async Task Clean(IPage page)
    {
        Assert.Empty(await page.EvaluateAsync<string[]>("window.__csp"));
        Assert.Empty(_problems);
    }

    private static Task Panel(IPage page, string id) => page.EvaluateAsync("id => dispatchEvent(new CustomEvent('mux:open-panel', { detail: id }))", id);

    [BrowserFact]
    public async Task BrowserPanel_Tabs_Address_Mouse_Wheel_Keys_AndPaste()
    {
        await using var serve = await MediaServe.StartAsync();
        var page = await Open(serve);
        var shot = await page.Context.NewPageAsync();
        await shot.SetViewportSizeAsync(640, 400);
        serve.Frame = await shot.ScreenshotAsync(new() { Type = ScreenshotType.Jpeg });
        await shot.CloseAsync();
        await Panel(page, "browser");
        var panel = page.Locator("[data-mux=browser]");
        var address = panel.GetByLabel("Address");
        await Expect(address).ToHaveValueAsync("https://example.com/");
        await Expect(panel.Locator(".bv-msg")).ToHaveCountAsync(0);
        await Expect(panel.GetByRole(AriaRole.Tab, new() { Name = "<b>First</b>" })).ToBeVisibleAsync();   // shown as text

        // tabs
        await panel.GetByRole(AriaRole.Tab, new() { Name = "Second" }).ClickAsync();
        Assert.Equal("b", S(await serve.Op(o => Is(o, "activate")), "id"));
        await panel.GetByLabel("Close Second").ClickAsync();
        Assert.Equal("b", S(await serve.Op(o => Is(o, "close")), "id"));
        await panel.GetByLabel("New tab").ClickAsync();
        Assert.Equal("", S(await serve.Op(o => Is(o, "open")), "url"));

        // address: what is being typed survives a tab update
        await address.FillAsync("mux");
        await serve.Send(new { type = "tabs", active = "a", tabs = new[] { new { id = "a", title = "Moved", url = "https://moved.example/" } } });
        await Expect(panel.GetByRole(AriaRole.Tab, new() { Name = "Moved" })).ToBeVisibleAsync();
        await Expect(address).ToHaveValueAsync("mux");
        await address.PressAsync("Enter");
        Assert.Equal("mux", S(await serve.Op(o => Is(o, "navigate")), "url"));
        foreach (var (label, op) in new[] { ("Back", "back"), ("Forward", "forward"), ("Reload", "reload"), ("Home page", "home") })
        {
            await panel.GetByLabel(label, new() { Exact = true }).ClickAsync();
            await serve.Op(o => Is(o, op));
        }
        await serve.Send(new { type = "notice", message = "That address was refused" });
        await Expect(panel.Locator(".bv-note")).ToHaveTextAsync("That address was refused");

        // the page behind gets the view's size
        var canvas = panel.Locator("canvas");
        var box = (await canvas.BoundingBoxAsync())!;
        var view = (await panel.Locator(".bv-view").BoundingBoxAsync())!;
        var resize = await serve.Op(o => Is(o, "resize"));
        Assert.InRange(resize.GetProperty("w").GetInt32(), view.Width - 8, view.Width + 8);

        // a drag keeps the button on every move and releases outside the view
        serve.Ops.Clear();
        await page.Mouse.MoveAsync(box.X + box.Width / 2, box.Y + box.Height / 2);
        await page.Mouse.DownAsync();
        for (int i = 1; i <= 5; i++) await page.Mouse.MoveAsync(box.X + box.Width / 2 + i * 6, box.Y + box.Height / 2);
        await page.Mouse.MoveAsync(box.X + box.Width / 2, box.Y - 60);
        await page.Mouse.UpAsync();
        var down = await serve.Op(o => Is(o, "mouse", "mousePressed"));
        Assert.Equal(("left", "1", "1"), (S(down, "button"), S(down, "buttons"), S(down, "clicks")));
        var up = await serve.Op(o => Is(o, "mouse", "mouseReleased"));
        Assert.True(up.GetProperty("y").GetDouble() < 0, "the release outside the view reaches the page");
        Assert.True(serve.Ops.Count(o => Is(o, "mouse", "mouseMoved") && S(o, "button") == "left" && S(o, "buttons") == "1") >= 6);

        serve.Ops.Clear();
        await Task.Delay(50);   // past the hover throttle
        await page.Mouse.MoveAsync(box.X + 60, box.Y + 60);
        await serve.Op(o => Is(o, "mouse", "mouseMoved") && S(o, "buttons") == "0");
        // dispatched on the canvas: the browser may drop an injected wheel right after a drag, which is not what is tested
        await canvas.EvaluateAsync("(c, [x, y]) => c.dispatchEvent(new WheelEvent('wheel', { deltaY: 120, clientX: x, clientY: y, bubbles: true, cancelable: true }))", new[] { box.X + 60, box.Y + 60 });
        Assert.Equal("120", S(await serve.Op(o => Is(o, "wheel")), "dy"));

        // keys go to the page, also the ones the UI itself uses; paste arrives as text
        await panel.Locator(".bv-view").FocusAsync();
        await page.Keyboard.PressAsync("a");
        Assert.Equal("a", S(await serve.Op(o => Is(o, "key", "keyDown")), "text"));
        await serve.Op(o => Is(o, "key", "keyUp"));
        await page.Keyboard.PressAsync("Enter");
        await serve.Op(o => Is(o, "key", "rawKeyDown") && S(o, "key") == "Enter" && S(o, "text") == "\r");
        await page.Keyboard.PressAsync("Control+k");
        Assert.Equal("2", S(await serve.Op(o => Is(o, "key", "rawKeyDown") && S(o, "key") == "k"), "mods"));
        await Expect(page.Locator("[data-mux=palette]")).ToBeHiddenAsync();
        await page.EvaluateAsync("navigator.clipboard.writeText('pasted words')");
        await page.Keyboard.PressAsync("Control+v");
        Assert.Equal("pasted words", S(await serve.Op(o => Is(o, "text")), "text"));

        // a new connection is told the size again
        serve.Ops.Clear();
        await serve.Viewer!.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        await Expect(panel.Locator(".bv-msg")).ToContainTextAsync("Browser disconnected.");
        await panel.GetByRole(AriaRole.Button, new() { Name = "Reconnect" }).ClickAsync();
        await serve.Op(o => Is(o, "resize"));
        Assert.Equal(2, serve.Viewers);

        // the public name other parts use
        await page.EvaluateAsync("window.MuxBrowser.open('https://blocked.example/')");
        await serve.Op(o => Is(o, "open") && S(o, "url") == "https://blocked.example/");
        await Clean(page);
    }

    [BrowserFact]
    public async Task BrowserPanel_SaysWhyThereIsNoPicture()
    {
        foreach (var (status, text) in new (object, string)[]
        {
            (new { enabled = false }, "turned off"),
            (new { enabled = true, status = "unsupported" }, "No managed browser build"),
        })
        {
            await using var serve = await MediaServe.StartAsync();
            serve.Status = status;
            var page = await Open(serve);
            await Panel(page, "browser");
            await Expect(page.Locator("[data-mux=browser] .bv-msg")).ToContainTextAsync(text);
            Assert.Equal(0, serve.Viewers);
            await Clean(page);
            await page.Context.CloseAsync();
        }
    }

    [BrowserFact]
    public async Task BrowserPanel_ShowsTheDownload_ThenWhyTheStartFailed()
    {
        await using var serve = await MediaServe.StartAsync();
        serve.Hold = true;
        serve.Status = new { enabled = true, status = "downloading", version = "1.2.3", downloaded = 30, total = 120 };
        var page = await Open(serve);
        await Panel(page, "browser");
        var over = page.Locator("[data-mux=browser] .bv-msg");
        await Expect(over).ToContainTextAsync("Chrome for Testing 1.2.3");
        await Expect(over.Locator("progress")).ToHaveAttributeAsync("value", "25");
        serve.Status = new { enabled = true, status = "error", error = "<img src=x> no display" };
        await Expect(over).ToContainTextAsync("The browser could not start: <img src=x> no display");   // shown as text
        await Expect(over.Locator("img")).ToHaveCountAsync(0);
        await Expect(over.GetByRole(AriaRole.Button, new() { Name = "Reconnect" })).ToBeVisibleAsync();
        await Clean(page);
    }

    [BrowserFact]
    public async Task Dictation_FromTheMicrophone_AddsEachPhrase_AndNeverSends()
    {
        await using var serve = await MediaServe.StartAsync();
        var page = await Open(serve, NoBrowserSpeech);
        var box = page.Locator("[data-mux=composer-input]");
        var mic = page.Locator("[data-mux=mic]");
        await Expect(mic).ToHaveAttributeAsync("data-voice", "server");
        await box.FillAsync("so");
        await mic.ClickAsync();
        await Expect(mic).ToHaveAttributeAsync("data-state", "recording");
        await Expect(box).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("^so words from the fake"));
        await mic.ClickAsync();
        await Expect(mic).ToHaveAttributeAsync("data-state", "");
        var (type, body) = serve.Clips.First();
        Assert.Equal("audio/wav", type);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(body, 0, 4));
        Assert.Equal(16000, BitConverter.ToInt32(body, 24));
        Assert.True(await page.EvaluateAsync<bool>("window.__tracks.length > 0 && window.__tracks.every(t => t.readyState === 'ended')"));

        serve.TranscribeStatus = 503;
        await mic.ClickAsync();
        await Expect(page.Locator(".toasts")).ToContainTextAsync("Voice: whisper is not installed yet");
        await mic.ClickAsync();
        await Expect(mic).ToHaveAttributeAsync("data-state", "");
        await Clean(page);
    }

    [BrowserFact]
    public async Task Dictation_PrefersTheDesktopShell_ThenBrowserSpeech()
    {
        await using var serve = await MediaServe.StartAsync();
        const string speech = """
            window.SpeechRecognition = class {
              start() { window.__rec = this; setTimeout(() => this.onstart(), 0); }
              stop() { setTimeout(() => this.onend && this.onend(), 0); }
              say(text) { this.onresult({ resultIndex: 0, results: [Object.assign([{ transcript: text }], { isFinal: true })] }); }
            };
            """;
        var page = await Open(serve, speech);
        var box = page.Locator("[data-mux=composer-input]");
        var mic = page.Locator("[data-mux=mic]");
        await Expect(mic).ToHaveAttributeAsync("data-voice", "speech");

        // the shell's bridge wins once it announces itself; an older shell (no take) whose webview refuses the
        // in-page mic records natively until the second click
        await page.EvaluateAsync("""
            navigator.mediaDevices.getUserMedia = async () => { throw new DOMException('refused', 'NotAllowedError'); };
            window.muxHost = { capabilities: ['voice'], voice: { start: async () => {}, stop: async () => '(noise)\nfrom the shell' } };
            dispatchEvent(new CustomEvent('mux:host-ready'));
            """);
        await Expect(mic).ToHaveAttributeAsync("data-voice", "host");
        await mic.ClickAsync();
        await Expect(mic).ToHaveAttributeAsync("data-state", "recording");
        await mic.ClickAsync();
        await Expect(box).ToHaveValueAsync("from the shell");

        await page.EvaluateAsync("delete window.muxHost; dispatchEvent(new CustomEvent('mux:host-ready'))");
        await Expect(mic).ToHaveAttributeAsync("data-voice", "speech");
        await box.FillAsync("");
        await mic.ClickAsync();
        await Expect(mic).ToHaveAttributeAsync("data-state", "recording");
        await page.EvaluateAsync("window.__rec.say('send this by voice')");
        await Expect(box).ToHaveValueAsync("send this by voice");
        await Expect(box).ToHaveValueAsync("", new() { Timeout = 8000 });   // sent after three silent seconds
        Assert.Contains(serve.Lines, l => l.Contains("send this by voice"));
        await Expect(mic).ToHaveAttributeAsync("data-state", "recording");   // and dictation goes on
        await mic.ClickAsync();
        await Expect(mic).ToHaveAttributeAsync("data-state", "");
        Assert.Empty(serve.Clips);
        await Clean(page);
    }

    private sealed class FakeAgent : ILiveAgent
    {
        public bool Busy => false;
        public string? Submit(string request) => null;
        public void Steer(string request) { }
        public string? RunCommand(string line) => null;
        public event Action<string, string, string>? Answered { add { } remove { } }
    }

    [BrowserFact]
    public async Task LiveVoice_StreamsTheMicrophone_ShowsTheState_AndStopReleasesIt()
    {
        var connect = SpeechLiveRelay.Connect;
        var agent = SpeechLiveRelay.Agent;
        await using var provider = await FakeRealtimeServer.StartAsync();
        SpeechLiveRelay.Connect = async (cfg, ct) => new RealtimeBackend(await RealtimeSession.ConnectAsync(
            new RealtimeTarget("Fake", RealtimeProtocol.BuildSocketUri(provider.Endpoint, cfg.Model), "k", new Dictionary<string, string>()), ct));
        SpeechLiveRelay.Agent = () => new FakeAgent();
        try
        {
            await using var serve = await MediaServe.StartAsync();
            var page = await Open(serve);
            var live = page.Locator("[data-mux=live]");
            var line = page.Locator(".live-line");
            await live.ClickAsync();
            provider.Expect("session.update");
            provider.Expect("input_audio_buffer.append");   // the worklet runs under the page's policy
            await Expect(line).ToContainTextAsync("Listening");

            await provider.SendAsync($$"""{"type":"response.output_audio.delta","item_id":"it","delta":"{{Convert.ToBase64String(new byte[96000])}}"}""");
            await provider.SendAsync("""{"type":"input_audio_buffer.speech_started"}""");   // the user talks over it
            await Expect(live).ToHaveAttributeAsync("data-state", "hearing");
            provider.Expect("conversation.item.truncate");

            await line.GetByRole(AriaRole.Button, new() { Name = "Stop" }).ClickAsync();
            await Expect(line).ToHaveCountAsync(0);
            await Expect(live).ToHaveAttributeAsync("aria-pressed", "false");
            Assert.True(await page.EvaluateAsync<bool>("window.__tracks.length > 0 && window.__tracks.every(t => t.readyState === 'ended')"));
            await Clean(page);
        }
        finally
        {
            SpeechLiveRelay.Connect = connect;
            SpeechLiveRelay.Agent = agent;
        }
    }

    [Fact]
    public async Task EngineVoice_IsReadAndSaved_AndOnlyFromJson()
    {
        var speech = App.Config.Speech;
        var path = PlatformContext.ConfigPath;
        var before = File.Exists(path) ? File.ReadAllBytes(path) : null;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}");
        App.Config.Speech = new SpeechConfig();
        try
        {
            await using var serve = await MediaServe.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri(serve.Url) };
            async Task<(int, string)> Post(string body, string type = "application/json")
            {
                var r = await http.PostAsync("/api/speech/voice", new StringContent(body, Encoding.UTF8, type));
                return ((int)r.StatusCode, await r.Content.ReadAsStringAsync());
            }
            Assert.Equal("""{"voice":"","backend":"realtime"}""", await http.GetStringAsync("/api/speech/voice"));
            Assert.Equal(415, (await Post("voice=x", "application/x-www-form-urlencoded")).Item1);
            Assert.Equal(400, (await Post("""{"voice":5}""")).Item1);
            Assert.Equal(400, (await Post("{}")).Item1);
            Assert.Equal(400, (await Post($$"""{"voice":"{{new string('a', 101)}}"}""")).Item1);
            Assert.Equal("{}", File.ReadAllText(path));
            Assert.Equal((200, """{"voice":"marin","backend":"realtime"}"""), await Post("""{"voice":" marin "}"""));
            App.Config.Speech!.Backend = "local";
            Assert.Equal((200, """{"voice":"af_sky","backend":"local"}"""), await Post("""{"voice":"af_sky"}"""));
            var saved = JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("speech");
            Assert.Equal(("marin", "af_sky"), (saved.GetProperty("voice").GetString(), saved.GetProperty("local").GetProperty("ttsVoice").GetString()));
        }
        finally
        {
            App.Config.Speech = speech;
            if (before is null) File.Delete(path); else File.WriteAllBytes(path, before);
        }
    }
}
