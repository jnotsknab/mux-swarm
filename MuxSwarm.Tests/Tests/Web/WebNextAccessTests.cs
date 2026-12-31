using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using MuxSwarm.Engine;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>Turning file and config editing on from the page: who may, what is written, and where the button is.</summary>
[Collection("ConsoleState")]
public class WebNextAccessTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private const string Token = "access-test-token";

    private static async Task Endpoint(string? token, string bound, Func<HttpClient, string, Task> body)
    {
        var path = PlatformContext.ConfigPath;
        var before = File.Exists(path) ? File.ReadAllBytes(path) : null;
        var config = App.Config;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{\"serveAddress\":\"127.0.0.1\",\"serve\":{\"fileEvents\":false},\"mine\":1}");
        App.Config = new AppConfig();
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        var app = b.Build();
        try
        {
            ServeMode.SetAuthForTests(token);
            ServeMode.RecordBoundAddresses([bound]);
            ServeMode.UseAuthGate(app);
            ServeMode.MapServeAccess(app);
            await app.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()) };
            await body(http, path);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            ServeMode.SetAuthForTests(null);
            ServeMode.RecordBoundAddresses([]);
            App.Config = config;
            if (before is null) File.Delete(path); else File.WriteAllBytes(path, before);
        }
    }

    private static Task<HttpResponseMessage> Post(HttpClient http, string json, string? token = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/serve-access") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (token is not null) request.Headers.Add("Authorization", "Bearer " + token);
        return http.SendAsync(request);
    }

    [Theory]
    [InlineData(Token, "http://0.0.0.0:6723")]   // signed in, open to the network
    [InlineData(null, "http://127.0.0.1:6723")]  // no sign-in, this computer only
    public Task ASignedInUser_OrALoopbackServer_MayTurnItOn(string? token, string bound) => Endpoint(token, bound, async (http, path) =>
    {
        var answer = await Post(http, "{\"editable\":true}", token);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.True(App.Config.Serve.Editable);
        Assert.False(App.Config.Serve.ConfigExposed);
        using var saved = JsonDocument.Parse(File.ReadAllText(path));
        Assert.True(saved.RootElement.GetProperty("serve").GetProperty("editable").GetBoolean());
        Assert.False(saved.RootElement.GetProperty("serve").GetProperty("fileEvents").GetBoolean());
        Assert.False(saved.RootElement.GetProperty("serve").TryGetProperty("configExposed", out _));
        Assert.Equal(1, saved.RootElement.GetProperty("mine").GetInt32());
    });

    // Config.json is read without regard to case, so a second block in another spelling would replace the user's.
    [Fact]
    public Task ASwitch_KeepsTheSignInOfABlockSpelledDifferently() => Endpoint(Token, "http://127.0.0.1:6723", async (http, path) =>
    {
        File.WriteAllText(path, "{\"Serve\":{\"Editable\":false,\"auth\":{\"enabled\":true,\"token\":\"kept\"}}}");

        Assert.Equal(HttpStatusCode.OK, (await Post(http, "{\"editable\":true}", Token)).StatusCode);

        var next = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), MuxSwarm.Setup.Setup.CfgSerialOpts)!;
        Assert.True(next.Serve.Editable);
        Assert.True(next.Serve.Auth?.Enabled);
        Assert.Equal("kept", next.Serve.Auth?.Token);
    });

    [Theory]
    [InlineData(Token, null, "http://127.0.0.1:6723", HttpStatusCode.Unauthorized)]
    [InlineData(Token, "wrong", "http://127.0.0.1:6723", HttpStatusCode.Unauthorized)]
    [InlineData(null, null, "http://0.0.0.0:6723", HttpStatusCode.Forbidden)]
    [InlineData(null, null, "http://192.0.2.7:6723", HttpStatusCode.Forbidden)]
    public Task AnyoneElse_IsRefused_AndNothingChanges(string? token, string? sent, string bound, HttpStatusCode expected) => Endpoint(token, bound, async (http, path) =>
    {
        var before = File.ReadAllText(path);

        var answer = await Post(http, "{\"editable\":true,\"configExposed\":true}", sent);

        Assert.Equal(expected, answer.StatusCode);
        Assert.False(App.Config.Serve.Editable);
        Assert.False(App.Config.Serve.ConfigExposed);
        Assert.Equal(before, File.ReadAllText(path));
    });

    [Theory]
    [InlineData("{\"configExposed\":true}")]
    [InlineData("{\"editable\":true,\"configExposed\":true}")]
    public Task ConfigEditing_NeedsSignIn_AlsoOnThisComputerOnly_AndNothingChanges(string json) => Endpoint(null, "http://127.0.0.1:6723", async (http, path) =>
    {
        var before = File.ReadAllText(path);

        var answer = await Post(http, json);

        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        Assert.Contains("serve.auth.enabled", await answer.Content.ReadAsStringAsync());
        Assert.False(App.Config.Serve.Editable);
        Assert.False(App.Config.Serve.ConfigExposed);
        Assert.Equal(before, File.ReadAllText(path));
    });

    [Fact]
    public Task ConfigEditing_CanBeTurnedOnSignedIn_AndOffWithoutSignIn() => Endpoint(Token, "http://127.0.0.1:6723", async (http, _) =>
    {
        Assert.Equal(HttpStatusCode.OK, (await Post(http, "{\"configExposed\":true}", Token)).StatusCode);
        Assert.True(App.Config.Serve.ConfigExposed);
        ServeMode.SetAuthForTests(null);
        Assert.Equal(HttpStatusCode.OK, (await Post(http, "{\"configExposed\":false}")).StatusCode);
        Assert.False(App.Config.Serve.ConfigExposed);
    });

    [Theory]
    [InlineData(null, HttpStatusCode.Forbidden)]   // set by hand in Config.json, but nobody signs in
    [InlineData(Token, HttpStatusCode.OK)]
    public async Task TheConfigFiles_AreOnlyOpen_WithTheFlagAndSignIn(string? token, HttpStatusCode expected)
    {
        var config = App.Config;
        var folder = Directory.CreateTempSubdirectory("mux-cfg-").FullName;
        App.Config = new AppConfig { Serve = new ServeConfig { ConfigExposed = true } };
        App.Config.Filesystem = new FilesystemConfig { ConfigDir = folder };
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = b.Build();
        try
        {
            ServeMode.UseWebInputForTests(true);   // serving, not the terminal
            ServeMode.SetAuthForTests(token);
            ServeMode.UseAuthGate(app);
            ServeMode.MapConfigFiles(app);
            await app.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()) };
            if (token is not null) http.DefaultRequestHeaders.Add("Authorization", "Bearer " + token);

            Assert.Equal(expected, (await http.GetAsync("/api/config-files/config")).StatusCode);
            if (token is null) Assert.Equal(expected, (await http.PutAsync("/api/config-files/config", new StringContent("{\"content\":\"{}\"}", Encoding.UTF8, "application/json"))).StatusCode);
            Assert.Equal(token is null ? [folder] : [], ServeMode.FileExcludes());
        }
        finally
        {
            await app.StopAsync();
            ServeMode.SetAuthForTests(null);
            ServeMode.UseWebInputForTests(false);
            App.Config = config;
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public Task ARequestWithoutAFlag_IsRejected() => Endpoint(Token, "http://127.0.0.1:6723", async (http, _) =>
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(http, "{\"editable\":\"yes\"}", Token)).StatusCode));

    [BrowserFact]
    public async Task SettingsSearch_FindsTheButton_AndPressingItAsksServe()
    {
        await using var serve = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync();
        context.SetDefaultTimeout(10_000);
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        var exposed = false;
        var sent = new List<string>();
        await page.RouteAsync("**/api/config", route => route.FulfillAsync(new() { ContentType = "application/json",
            Body = JsonSerializer.Serialize(new { serve = new { editable = false, configExposed = exposed, accessFromPage = true, configFromPage = true } }) }));
        await page.RouteAsync("**/api/config-files/*", route => route.FulfillAsync(new() { ContentType = "application/json", Body = """{"content":"{}","exists":true}""" }));
        await page.RouteAsync("**/api/serve-access", route =>
        {
            sent.Add(route.Request.PostData ?? "");
            exposed = true;
            return route.FulfillAsync(new() { ContentType = "application/json", Body = "{}" });
        });
        await page.GotoAsync(serve.Url + "/?ui=next");
        await Assertions.Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        await page.EvaluateAsync("dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'settings' }))");
        await page.GetByRole(AriaRole.Searchbox, new() { Name = "Search settings" }).FillAsync("config editing");

        var button = page.GetByRole(AriaRole.Button, new() { Name = "Turn on config editing" }).First;
        await Assertions.Expect(page.Locator("[data-access=configExposed]").First).ToContainTextAsync("read and change Config.json");
        await button.ClickAsync();

        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Turn off config editing" })).ToBeVisibleAsync();
        Assert.Equal(["""{"configExposed":true}"""], sent);
        Assert.Empty(errors);
    }

    [BrowserFact]
    public async Task WithoutSignIn_ThePageSaysWhatToDo_InsteadOfAButton()
    {
        await using var serve = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync();
        context.SetDefaultTimeout(10_000);
        var page = await context.NewPageAsync();
        await page.RouteAsync("**/api/config", route => route.FulfillAsync(new() { ContentType = "application/json",
            Body = JsonSerializer.Serialize(new { serve = new { editable = false, configExposed = false, accessFromPage = true, configFromPage = false } }) }));
        await page.GotoAsync(serve.Url + "/");
        await Assertions.Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        await page.EvaluateAsync("dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'settings' }))");
        await page.GetByRole(AriaRole.Searchbox, new() { Name = "Search settings" }).FillAsync("editing");

        await Assertions.Expect(page.Locator("[data-access=configExposed]").First).ToContainTextAsync("serve.auth.enabled");
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Turn on config editing" })).ToHaveCountAsync(0);
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Turn on editing" }).First).ToBeVisibleAsync();   // the sandbox keeps its rule
    }

    [BrowserFact]
    public async Task ALinkedRuntimeWithSignIn_SaysSo_TakesItsOwnToken_AndGetsASessionStarted()
    {
        const string peer = "peer.invalid:6723", own = "own-server-token", secret = "peer-secret";
        await using var serve = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync();
        context.SetDefaultTimeout(10_000);
        await context.AddInitScriptAsync($"sessionStorage.setItem('mux.auth.token', '{own}'); localStorage.setItem('mux.nodeGraph.v1', JSON.stringify({{ nodes: [{{ id: 'p', label: 'Peer', url: '{peer}' }}], edges: [] }}))");
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        var sockets = new List<string>();
        var lines = new List<string>();
        await page.RouteAsync($"http://{peer}/**", route => route.FulfillAsync(new() { Status = 401 }));
        await page.RouteWebSocketAsync(url => url.Contains(peer), socket =>
        {
            sockets.Add(socket.Url);
            if (!socket.Url.Contains("token=" + secret)) { _ = socket.CloseAsync(); return; }
            socket.OnMessage(frame => lines.Add(frame.Text ?? ""));
            socket.Send("{\"type\":\"replay_start\"}");
            socket.Send("{\"type\":\"replay_end\"}");
        });
        await page.GotoAsync(serve.Url + "/?ui=next");
        await Assertions.Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        await page.EvaluateAsync("dispatchEvent(new CustomEvent('mux:open-panel', { detail: 'graph' }))");

        var node = page.Locator("[data-node=p]");
        await Assertions.Expect(node).ToHaveAttributeAsync("aria-label", "Peer, needs sign-in");
        await node.FocusAsync();
        await node.PressAsync("Enter");
        await page.GetByLabel("Access token of Peer").FillAsync(secret);
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign in", Exact = true }).ClickAsync();
        await Assertions.Expect(node).ToHaveAttributeAsync("aria-label", "Peer, online");
        await page.GetByRole(AriaRole.Button, new() { Name = "Chat with it here" }).ClickAsync();
        var box = page.Locator("[data-mux=composer-input]");
        await Assertions.Expect(box).ToBeVisibleAsync();
        await box.FillAsync("hello there");
        await Assertions.Expect(page.Locator(".composer .send")).ToBeEnabledAsync();
        await box.PressAsync("Enter");
        for (var i = 0; i < 100 && lines.Count < 2; i++) await page.WaitForTimeoutAsync(50);

        Assert.Equal(["/agent", "hello there"], lines);
        Assert.DoesNotContain(sockets, url => url.Contains(own));
        Assert.Equal(secret, await page.EvaluateAsync<string>($"sessionStorage.getItem('muxui.peer.{peer}')"));
        Assert.Null(await page.EvaluateAsync<string?>($"localStorage.getItem('muxui.peer.{peer}')"));
        Assert.Empty(errors);
    }
}
