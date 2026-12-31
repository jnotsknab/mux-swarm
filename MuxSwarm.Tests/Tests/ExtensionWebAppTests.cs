using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Extensions;

namespace MuxSwarm.Tests;

[Collection("ConsoleState")]
public sealed class ExtensionWebAppTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mux-webapp").FullName;
    private readonly AppConfig _config = new();
    private readonly List<string> _events = [];
    private readonly Func<AppConfig> _oldConfig = ExtensionHub.Config;
    private readonly Action<object> _oldEmit = ExtensionHub.Emit;
    private readonly Func<int> _oldPages = ExtensionHub.Pages;
    private readonly Action<Action<System.Text.Json.Nodes.JsonObject>> _oldSave = ExtensionHub.SaveConfig;
    private int _saves;

    private string Installed => Path.Combine(_root, "installed");
    private string Apps => Path.Combine(_root, "apps");

    public ExtensionWebAppTests()
    {
        _config.Extensions = new ExtensionsConfig { Enabled = true, Dirs = [Installed] };
        ExtensionHub.ResetForTests();
        ExtensionHub.Config = () => _config;
        ExtensionHub.Emit = e => { lock (_events) _events.Add(JsonSerializer.Serialize(e)); };
        ExtensionHub.Pages = () => 0;
        ExtensionHub.SaveConfig = _ => _saves++;
        ExtensionHub.AppsOverride = Apps;
        ExtensionHub.StateOverride = Path.Combine(_root, "apps.state.json");
        ExtensionHub.KeepOverride = Installed;
        Directory.CreateDirectory(Installed);
        Directory.CreateDirectory(Apps);
    }

    public void Dispose()
    {
        ExtensionHost.StopAll();
        ExtensionRegistry.Load(null);
        ExtensionHub.AppsOverride = ExtensionHub.StateOverride = ExtensionHub.KeepOverride = null;
        (ExtensionHub.Config, ExtensionHub.Emit, ExtensionHub.Pages, ExtensionHub.SaveConfig) = (_oldConfig, _oldEmit, _oldPages, _oldSave);
        ExtensionHub.ResetForTests();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private const string Component = """{ "id": "view", "module": "view.js", "slot": "panel" }""";

    private static string Manifest(string name, string components = Component) =>
        $$"""{ "name": "{{name}}", "web": { "api": 1, "components": [ {{components}} ] } }""";

    private string MakeExtension(string root, string name, string? manifest = null)
    {
        var dir = Path.Combine(root, name);
        Write(Path.Combine(dir, "extension.json"), manifest ?? Manifest(name));
        Write(Path.Combine(dir, "web", "view.js"), "export default { component: () => null };");
        return dir;
    }

    [Fact]
    public void BadComponentsAreReportedAndGoodOnesKept()
    {
        MakeExtension(Installed, "a", Manifest("a", Component + """
            , { "id": "gone", "module": "nope.js", "slot": "panel" }, { "id": "out", "module": "../x.js", "slot": "panel" },
            { "id": "card", "module": "view.js", "slot": "tool.card" }, { "id": "slot", "module": "view.js", "slot": "moon" },
            { "id": "wrap", "module": "view.js", "replaces": "composer" }
            """));
        var result = ExtensionHub.Load(_config);
        Assert.Equal(["view", "wrap"], result.Extensions[0].Components.Select(c => c.Id));
        Assert.Equal(4, result.Problems.Count);
    }

    [Fact]
    public void ComponentsNeedApiOne()
    {
        MakeExtension(Installed, "a", """{ "web": { "components": [ { "id": "v", "module": "view.js", "slot": "panel" } ] } }""");
        var result = ExtensionHub.Load(_config);
        Assert.Empty(result.Extensions[0].Components);
        Assert.Contains("web.api", Assert.Single(result.Problems));
    }

    [Fact]
    public async Task AssetsNeedTheCurrentRevisionTrustAndStayInTheWebFolder()
    {
        var dir = MakeExtension(Installed, "a");
        Write(Path.Combine(dir, "secret.json"), "{}");
        Write(Path.Combine(dir, "web", "look.css"), ":root{}");
        ExtensionHub.Load(_config);
        var rev = ExtensionHub.Rev("a");
        Assert.Equal(404, (await Get("a", rev, "view.js")).Status);                 // not trusted
        Assert.Equal(200, (await Get("a", rev, "look.css")).Status);                // styles need no trust
        _config.Extensions.Trusted.Add("a");
        var old = App.Config.Extensions;
        App.Config.Extensions = _config.Extensions;
        try
        {
            var ok = await Get("a", rev, "view.js");
            Assert.Equal((200, "text/javascript; charset=utf-8"), (ok.Status, ok.Type));
            var part = await Get("a", rev, "view.js", "bytes=0-5");
            Assert.Equal((206, "export"), (part.Status, part.Body));
            Assert.Equal(404, (await Get("a", "0000", "view.js")).Status);
            Assert.Equal(404, (await Get("a", rev, "../secret.json")).Status);
        }
        finally { App.Config.Extensions = old; }
    }

    private static async Task<(int Status, string? Type, string Body)> Get(string name, string rev, string path, string? range = null)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<ILoggerFactory, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory>().BuildServiceProvider(),
        };
        context.Request.Method = "GET";
        context.Request.RouteValues["name"] = name;
        context.Request.RouteValues["rev"] = rev;
        context.Request.RouteValues["path"] = path;
        if (range is not null) context.Request.Headers.Range = range;
        var body = new MemoryStream();
        context.Response.Body = body;
        await ServeMode.HandleVersionedAsset(context);
        return (context.Response.StatusCode, context.Response.ContentType, System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }

    [Fact]
    public void AChangeGivesANewRevisionAndABrokenManifestKeepsTheLastGoodOne()
    {
        var dir = MakeExtension(Installed, "a");
        ExtensionHub.Load(_config);
        ExtensionHub.Tick();
        var first = ExtensionHub.Rev("a");
        Write(Path.Combine(dir, "web", "view.js"), "export default { component: () => 1 };");
        ExtensionHub.Tick();
        Assert.Equal(first, ExtensionHub.Rev("a"));                                  // waits for one quiet poll
        ExtensionHub.Tick();
        var second = ExtensionHub.Rev("a");
        Assert.NotEqual(first, second);
        Assert.Contains(_events, e => e.Contains("ui_apps_changed") && e.Contains(second));

        Write(Path.Combine(dir, "extension.json"), "{ broken");
        ExtensionHub.Tick();
        ExtensionHub.Tick();
        Assert.Single(ExtensionHub.Find("a")!.Components);
        Assert.Equal("untrusted", ExtensionHub.Find("a")!.State);
        Assert.NotEmpty(ExtensionHub.Find("a")!.Errors);
        Assert.Contains("extension.json", File.ReadAllText(Path.Combine(dir, "errors.log")));
    }

    [Fact]
    public async Task AnAppDoesNothingUntilOpenedThenKeepAndDeleteMoveIt()
    {
        MakeExtension(Apps, "board");
        MakeExtension(Apps, "other");
        ExtensionHub.Load(_config);
        Assert.Empty(ExtensionRegistry.Loaded.Extensions);
        Assert.Equal("closed", ExtensionHub.Find("board")!.State);

        var opened = await ExtensionHub.OpenAsync("board", byUser: false);
        Assert.True(opened.Ok, opened.Message);
        Assert.False(opened.Rendered);
        Assert.Contains("not confirmed", opened.Message);
        Assert.Equal(("app", "on"), (ExtensionHub.Find("board")!.Kind, ExtensionHub.Find("board")!.State));

        var kept = ExtensionHub.Keep("board");
        Assert.True(kept.Ok, kept.Message);
        Assert.True(File.Exists(Path.Combine(Installed, "board", "extension.json")));
        Assert.Contains("board", _config.Extensions.Trusted);
        Assert.Equal(1, _saves);
        Assert.Equal("extension", ExtensionHub.Find("board")!.Kind);

        Assert.False(ExtensionHub.Delete("board").Ok);                               // installed, not an app
        Assert.True(ExtensionHub.Delete("other").Ok);
        Assert.Single(Directory.GetDirectories(Path.Combine(Apps, ".trash")));
        Assert.Null(ExtensionHub.Find("other"));
    }

    [Fact]
    public async Task OpenReportsWhatThePageSaw()
    {
        var dir = MakeExtension(Apps, "board");
        ExtensionHub.Load(_config);
        ExtensionHub.Pages = () => 1;
        var open = ExtensionHub.OpenAsync("board", byUser: false);
        Assert.True(SpinWait.SpinUntil(() => { lock (_events) return _events.Any(e => e.Contains("app_open")); }, 5000));
        Assert.False(ExtensionHub.AddReport("board", "view", "stale", true, null));
        Assert.True(ExtensionHub.AddReport("board", "view", ExtensionHub.Rev("board"), false, "boom (view.js:3)"));
        var result = await open;
        Assert.Equal((false, "boom (view.js:3)"), (result.Ok, result.Message));
        Assert.Contains("boom", File.ReadAllText(Path.Combine(dir, "errors.log")));
    }

    [Fact]
    public async Task AGatedSetupWaitsForTheUser()
    {
        MakeExtension(Apps, "board");
        _config.Sandbox = new SandboxConfig { Backend = "bwrap" };
        ExtensionHub.Load(_config);
        Assert.Equal("waiting", (await ExtensionHub.OpenAsync("board", byUser: false)).State);
        Assert.Empty(ExtensionRegistry.Loaded.Extensions);
        Assert.Equal("on", (await ExtensionHub.OpenAsync("board", byUser: true)).State);
    }

    [Theory]
    [InlineData("""{ "event": "x", "data": [1] }""", null)]
    [InlineData("""{ "event": "x", "base64": "AAEC" }""", null)]
    [InlineData("""{ "data": 1 }""", "event")]
    [InlineData("""{ "event": "x", "base64": "%%" }""", "base64")]
    public void EmitIsValidated(string json, string? error)
    {
        using var doc = JsonDocument.Parse(json);
        var why = ExtensionBus.Emit("a", doc.RootElement);
        if (error is null) Assert.Null(why);
        else Assert.Contains(error, why);
    }

    [Fact]
    public void LayoutOpsArePassedOnAndUnknownOnesRefused()
    {
        using var good = JsonDocument.Parse("""{ "ops": [ { "op": "open", "panel": "log" } ] }""");
        using var bad = JsonDocument.Parse("""{ "ops": [ { "op": "explode" } ] }""");
        Assert.Null(ExtensionLayout.Apply("agent", good.RootElement));
        Assert.Contains("explode", ExtensionLayout.Apply("agent", bad.RootElement));
        foreach (var op in new[] { """{ "op": "open" }""", """{ "op": "dock", "side": "left" }""", """{ "op": "dock", "panel": 5, "side": "right" }""", """{ "op": "send", "panel": "", "n": 1 }""" })
        {
            using var unnamed = JsonDocument.Parse($$"""{ "ops": [ {{op}} ] }""");
            Assert.Contains("'panel'", ExtensionLayout.Apply("agent", unnamed.RootElement));   // it left the page blank
        }
        Assert.Contains("ext_layout", Assert.Single(_events));
    }

    [Fact]
    public void CreateCopiesATemplate()
    {
        Assert.Contains("blank", ExtensionHub.Templates);
        Assert.True(ExtensionHub.Create("my-app", "checklist").Ok);
        Assert.Contains("\"my-app\"", File.ReadAllText(Path.Combine(Apps, "my-app", "extension.json")));
        Assert.False(ExtensionHub.Create("my-app").Ok);
        Assert.False(ExtensionHub.Create("../x").Ok);
    }
}
