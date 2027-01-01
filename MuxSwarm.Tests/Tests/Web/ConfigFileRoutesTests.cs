using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Extensions;
using MuxSwarm.Engine.Speech;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>Small saves from the page change their own keys of Config.json and keep what the config editor wrote.</summary>
[Collection("ConsoleState")]
public sealed class ConfigFileRoutesTests : IAsyncLifetime
{
    // What the editor just saved: this process still holds the older config in memory.
    private const string Edited = """
        { // my note
          "name": "edited", "unknownKey": 7,
          "LlmProviders": [ { "name": "second", "enabled": true } ],
          "Speech": { "backend": "realtime", "instructions": "mine" },
          "extensions": { "enabled": true, "disabled": ["other"], },
          "daemon": { "enabled": true, "triggers": [ { "id": "byhand", "type": "cron", "schedule": "0 1 * * *", "goal": "mine" } ] },
        }
        """;

    private readonly string _path = PlatformContext.ConfigPath, _root = Path.Combine(Path.GetTempPath(), "mux-cfgroutes-" + Guid.NewGuid().ToString("N"));
    private readonly byte[]? _before = File.Exists(PlatformContext.ConfigPath) ? File.ReadAllBytes(PlatformContext.ConfigPath) : null;
    private readonly bool _swarm = File.Exists(PlatformContext.SwarmPath);
    private readonly AppConfig _config = App.Config;
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, Edited);
        App.Config = new AppConfig { Speech = new SpeechConfig(), Extensions = new ExtensionsConfig { Enabled = true, Dirs = [Path.Combine(_root, "installed")] } };
        ExtensionHub.ResetForTests();
        ExtensionHub.AppsOverride = Path.Combine(_root, "apps");
        ExtensionHub.KeepOverride = Path.Combine(_root, "installed");
        ExtensionHub.StateOverride = Path.Combine(_root, "apps.state.json");
        foreach (var dir in new[] { Path.Combine(_root, "installed", "tool"), Path.Combine(_root, "apps", "board") })
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "extension.json"), $$"""{ "name": "{{Path.GetFileName(dir)}}", "version": "1.0.0" }""");
        }
        ExtensionHub.Load(App.Config);
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        _app = b.Build();
        ServeMode.SetAuthForTests(null);
        ServeMode.MapApiRoutes(_app);
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        ExtensionHost.StopAll();
        ExtensionRegistry.Load(null);
        ExtensionHub.AppsOverride = ExtensionHub.KeepOverride = ExtensionHub.StateOverride = null;
        ExtensionHub.ResetForTests();
        App.Config = _config;
        if (_before is null) File.Delete(_path); else File.WriteAllBytes(_path, _before);
        if (!_swarm) File.Delete(PlatformContext.SwarmPath);      // loading the config writes a default one, which other tests would then read
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private Task<HttpResponseMessage> Post(string url, string json) => _http.PostAsync(url, new StringContent(json, Encoding.UTF8, "application/json"));

    private AppConfig Saved()
    {
        var text = File.ReadAllText(_path);
        using var raw = JsonDocument.Parse(text);
        Assert.Equal("edited", raw.RootElement.GetProperty("name").GetString());
        Assert.Equal(7, raw.RootElement.GetProperty("unknownKey").GetInt32());
        var config = JsonSerializer.Deserialize<AppConfig>(text, MuxSwarm.Setup.Setup.CfgSerialOpts)!;
        Assert.Equal("second", Assert.Single(config.LlmProviders).Name);
        return config;
    }

    private const string Setup = "{\"singleAgent\":{\"name\":\"Lead\",\"model\":\"m\",\"mcpServers\":[\"Shell\"]},\"agents\":[{\"name\":\"Coder\",\"model\":\"m\",\"mcpServers\":[\"Apps\"]}]}";

    /// <summary>The button of the Extensions panel: what it needs, what it changes, and that an open server refuses it.</summary>
    [Fact]
    public async Task ExtensionsOn_FromThePage_NeedsSignIn_AndGivesTheNamedAgentTheTools()
    {
        var (swarmBefore, swarm, lead) = (_swarm ? File.ReadAllText(PlatformContext.SwarmPath) : null, App.SwarmConfig, SingleAgentOrchestrator.AgentDef);
        try
        {
            File.WriteAllText(PlatformContext.SwarmPath, Setup);
            App.SwarmConfig = MuxSwarm.Setup.Setup.LoadSwarm();
            SingleAgentOrchestrator.AgentDef = null;
            async Task<JsonElement> Listed() => JsonDocument.Parse(await _http.GetStringAsync("/api/ext")).RootElement.Clone();
            Assert.Equal(["Lead"], (await Listed()).GetProperty("withoutTools").EnumerateArray().Select(x => x.GetString()));

            // Reachable without sign-in, as far as this server knows: refused, and nothing is written.
            Assert.Equal(HttpStatusCode.Forbidden, (await Post("/api/extensions-on", "{\"agent\":\"Lead\"}")).StatusCode);
            Assert.Equal(Setup, File.ReadAllText(PlatformContext.SwarmPath));

            ServeMode.SetAuthForTests("secret");
            Assert.Equal(HttpStatusCode.Conflict, (await Post("/api/extensions-on", "{\"agent\":\"Nobody\"}")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Post("/api/extensions-on", "{\"agent\":\"Lead\"}")).StatusCode);
            Assert.Empty((await Listed()).GetProperty("withoutTools").EnumerateArray());
            Assert.Contains("Extensions", JsonDocument.Parse(File.ReadAllText(PlatformContext.SwarmPath)).RootElement.GetProperty("singleAgent").GetProperty("mcpServers").EnumerateArray().Select(x => x.GetString()));
        }
        finally
        {
            ServeMode.SetAuthForTests(null);
            (App.SwarmConfig, SingleAgentOrchestrator.AgentDef) = (swarm, lead);
            if (swarmBefore is null) File.Delete(PlatformContext.SwarmPath); else File.WriteAllText(PlatformContext.SwarmPath, swarmBefore);
        }
    }

    [Fact]
    public async Task TheWordsOfTheActivityLine_ComeWithTheList_AndFollowAnExtension()
    {
        async Task<JsonElement> Words() => JsonDocument.Parse(await _http.GetStringAsync("/api/ext")).RootElement.GetProperty("thinking").Clone();
        var own = await Words();
        Assert.Equal(ThinkingIndicator.Rotation(), own.GetProperty("words").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal((2000, "..."), (own.GetProperty("intervalMs").GetInt32(), own.GetProperty("suffix").GetString()));
        File.WriteAllText(Path.Combine(_root, "installed", "tool", "extension.json"),
            "{\"name\":\"tool\",\"thinking\":{\"quips\":[\"Breathing\",\"Waiting\"],\"quipIntervalMs\":4000,\"shuffle\":false,\"suffix\":\"~\"}}");
        ExtensionHub.Load(App.Config);
        var theirs = await Words();
        Assert.Equal(["Breathing", "Waiting"], theirs.GetProperty("words").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal((4000, "~"), (theirs.GetProperty("intervalMs").GetInt32(), theirs.GetProperty("suffix").GetString()));
    }

    [Fact]
    public async Task PickingAVoice_KeepsTheEditedFile()
    {
        Assert.Equal(HttpStatusCode.OK, (await Post("/api/speech/voice", """{"voice":"alloy"}""")).StatusCode);
        Assert.Equal("alloy", Saved().Speech!.Voice);
        Assert.Contains("mine", File.ReadAllText(_path));
        Assert.Equal("alloy", App.Config.Speech!.Voice);
    }

    [Fact]
    public async Task TurningAnExtensionOffAndOn_KeepsTheEditedFile()
    {
        Assert.Equal(HttpStatusCode.OK, (await Post("/api/ext/tool/enable", """{"on":false}""")).StatusCode);
        Assert.Equal(["other", "tool"], Saved().Extensions.Disabled);
        Assert.Equal(HttpStatusCode.OK, (await Post("/api/ext/tool/enable", """{"on":true}""")).StatusCode);
        Assert.Equal(["other"], Saved().Extensions.Disabled);
    }

    [Fact]
    public async Task KeepingAnApp_KeepsTheEditedFile()
    {
        var answer = await Post("/api/apps/board/keep", "{}");
        Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync());
        Assert.Equal(["board"], Saved().Extensions.Trusted);
    }

    [Fact]
    public async Task Config_SaysWhetherSignInIsEnforced()
    {
        App.Config.Serve.Auth = new ServeAuthConfig { Enabled = true };
        using var json = JsonDocument.Parse(await _http.GetStringAsync("/api/config"));
        Assert.Equal("no-token", json.RootElement.GetProperty("serve").GetProperty("auth").GetString());
    }

    [Fact]
    public async Task ATrigger_IsAddedAndRemoved_BesideTheEditedOnes()
    {
        Assert.Equal(HttpStatusCode.Created, (await Post("/api/daemon/trigger", """{"id":"mine2","type":"cron","schedule":"0 2 * * *","goal":"go"}""")).StatusCode);
        Assert.Equal(["byhand", "mine2"], Saved().Daemon!.Triggers.Select(t => t.Id));
        Assert.Equal(HttpStatusCode.OK, (await _http.DeleteAsync("/api/daemon/mine2")).StatusCode);
        Assert.Equal(["byhand"], Saved().Daemon!.Triggers.Select(t => t.Id));
    }

    [Fact]
    public async Task MutingATrigger_IsSaved_AndItHasNoNextRun()
    {
        App.Config.Daemon = new DaemonConfig();
        var answer = await Post("/api/daemon/byhand/toggle", """{"enabled":false}""");
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.True(Assert.Single(Saved().Daemon!.Triggers).Muted);
        using var list = JsonDocument.Parse(await _http.GetStringAsync("/api/daemon"));
        var item = list.RootElement.GetProperty("items")[0];
        Assert.Equal((false, "muted", false), (item.GetProperty("enabled").GetBoolean(), item.GetProperty("state").GetString(), item.TryGetProperty("nextFire", out _)));
        Assert.Equal(HttpStatusCode.OK, (await Post("/api/daemon/byhand/toggle", """{"enabled":true}""")).StatusCode);
        Assert.False(Assert.Single(Saved().Daemon!.Triggers).Muted);
    }

    [Theory]
    [InlineData("/api/speech/voice", """{"voice":"alloy"}""")]
    [InlineData("/api/ext/tool/enable", """{"on":false}""")]
    [InlineData("/api/apps/board/keep", "{}")]
    [InlineData("/api/daemon/trigger", """{"id":"mine2","type":"cron","schedule":"0 2 * * *","goal":"go"}""")]
    public async Task ABrokenFile_IsLeftAlone_AndNothingChanges(string url, string body)
    {
        File.WriteAllText(_path, "{ broken");
        var answer = await Post(url, body);
        Assert.False(answer.IsSuccessStatusCode);
        Assert.Contains("Config.json", await answer.Content.ReadAsStringAsync());
        Assert.Equal("{ broken", File.ReadAllText(_path));
        Assert.Equal("", App.Config.Speech!.Voice);
        Assert.Empty(App.Config.Extensions.Disabled);
        Assert.Empty(App.Config.Extensions.Trusted);
        Assert.True(Directory.Exists(Path.Combine(_root, "apps", "board")));
    }

    [Fact]
    public async Task ACallWithATextTimeout_IsRefused_NotAnError()
        => Assert.Equal(HttpStatusCode.BadRequest, (await Post("/api/ext/tool/call", """{"method":"x","timeoutMs":"5"}""")).StatusCode);

    [Fact]
    public void AMissingSectionWrittenAsNull_MeansTheDefaults()
    {
        File.WriteAllText(_path, """{ "serve": null, "extensions": null, "console": null }""");
        var config = MuxSwarm.Setup.Setup.LoadConfig(_path);
        Assert.False(config.Serve.Editable);
        Assert.False(config.Extensions.Enabled);
        Assert.NotNull(config.Console);
    }

    [Fact]
    public async Task ReadingThroughALink_StaysInsideTheSandbox()
    {
        if (OperatingSystem.IsWindows()) return;   // a link needs special rights there
        var sandbox = Path.Combine(_root, "sandbox");
        var field = typeof(ServeMode).GetField("_sandboxRoot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var before = field.GetValue(null);
        Directory.CreateDirectory(sandbox);
        File.WriteAllText(Path.Combine(sandbox, "note.txt"), "inside");
        File.CreateSymbolicLink(Path.Combine(sandbox, "in.txt"), Path.Combine(sandbox, "note.txt"));
        File.CreateSymbolicLink(Path.Combine(sandbox, "out.txt"), _path);
        try
        {
            field.SetValue(null, sandbox);
            Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/api/read/sandbox/note.txt")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/api/read/sandbox/in.txt")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/api/read/sandbox/out.txt")).StatusCode);
        }
        finally { field.SetValue(null, before); }
    }

    // Writing over the file itself loses it when the disk is full. Someone reading it sees which of the two happened.
    [Fact]
    public void SavingTheWholeConfig_ReplacesTheFile_AndKeepsItsModeAndLink()
    {
        if (OperatingSystem.IsWindows()) return;   // an open file cannot be replaced there
        var real = Path.Combine(_root, "real.json");
        File.Move(_path, real);
        File.CreateSymbolicLink(_path, real);
        try
        {
            File.SetUnixFileMode(real, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using var reader = new StreamReader(new FileStream(real, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            Common.SaveConfig(App.Config);
            Assert.Equal(Edited, reader.ReadToEnd());
            Assert.NotEqual(Edited, File.ReadAllText(real));
            Assert.NotNull(new FileInfo(_path).LinkTarget);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(real));
            Assert.False(File.Exists(real + ".tmp"));
        }
        finally { File.Delete(_path); }
    }
}
