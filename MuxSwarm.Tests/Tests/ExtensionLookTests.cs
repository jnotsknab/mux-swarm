using System.Text.Json;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Extensions;

namespace MuxSwarm.Tests.Tests;

/// <summary>The agent's look tool, themes from the apps folder, and the same tools at the terminal.</summary>
[Collection("ConsoleState")]
public sealed class ExtensionLookTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mux-look").FullName;
    private readonly AppConfig _config = new();
    private readonly List<JsonElement> _events = [];
    private readonly Func<AppConfig> _oldConfig = ExtensionHub.Config;
    private readonly Action<object> _oldEmit = ExtensionHub.Emit;
    private readonly Func<int> _oldPages = ExtensionHub.Pages;
    private readonly Func<string[], string?> _oldTiles = AppsInTerminal.Tiles;

    public ExtensionLookTests()
    {
        _config.Extensions = new ExtensionsConfig { Enabled = true };
        ExtensionHub.ResetForTests();
        ExtensionHub.Config = () => _config;
        ExtensionHub.Emit = e => { lock (_events) _events.Add(JsonSerializer.SerializeToElement(e)); };
        ExtensionHub.Pages = () => 1;
        ExtensionHub.AppsOverride = Path.Combine(_root, "apps");
        ExtensionHub.StateOverride = Path.Combine(_root, "apps.state.json");
        ExtensionHub.KeepOverride = Path.Combine(_root, "installed");
    }

    public void Dispose()
    {
        ExtensionHost.StopAll();
        ExtensionRegistry.Load(null);
        ExtensionHub.AppsOverride = ExtensionHub.StateOverride = ExtensionHub.KeepOverride = ExtensionGallery.DirectoryOverride = null;
        (ExtensionHub.Config, ExtensionHub.Emit, ExtensionHub.Pages, AppsInTerminal.Tiles) = (_oldConfig, _oldEmit, _oldPages, _oldTiles);
        ExtensionHub.ResetForTests();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private void ThemeApp()
    {
        var dir = Path.Combine(_root, "apps", "crt");
        Write(Path.Combine(dir, "extension.json"), """
            { "name": "crt", "web": { "api": 1, "css": ["all.css"], "themes": [ { "id": "crt", "name": "CRT", "vars": { "--bg": "#001100" }, "css": ["crt.css"],
              "fonts": [ { "family": "Own", "src": "own.woff2" } ] } ] } }
            """);
        foreach (var f in new[] { "all.css", "crt.css", "own.woff2" }) Write(Path.Combine(dir, "web", f), "x");
    }

    [Fact]
    public async Task TheAgentGetsWhatThePageAnswered_AndThePageGotTheChanges()
    {
        var ask = ExtensionLook.AskAsync(Json("""{ "theme": "nord" }"""));
        Assert.True(SpinWait.SpinUntil(() => { lock (_events) return _events.Count == 1; }, 5000));
        var sent = _events[0];
        Assert.Equal(("ui_look", "nord"), (sent.GetProperty("type").GetString(), sent.GetProperty("changes").GetProperty("theme").GetString()));
        Assert.False(ExtensionLook.Answer(Json("""{ "id": "other", "ok": true }""")));
        var id = sent.GetProperty("id").GetString();
        Assert.True(ExtensionLook.Answer(Json($$$"""{ "id": "{{{id}}}", "ok": true, "message": "changed theme", "look": { "theme": "nord" } }""")));
        Assert.Equal("OK: changed theme\n{ \"theme\": \"nord\" }", await ask);
        Assert.False(ExtensionLook.Answer(Json($$"""{ "id": "{{id}}", "ok": true }""")));   // nobody waits any more
    }

    [Fact]
    public async Task WithoutAPage_OrWithoutAnAnswer_TheAgentIsToldSo()
    {
        Assert.StartsWith("FAILED: the open page did not answer", await ExtensionLook.AskAsync(null, waitMs: 50));
        ExtensionHub.Pages = () => 0;
        Assert.StartsWith("FAILED: no web page is open", await ExtensionLook.AskAsync(null));
    }

    [Fact]
    public async Task ThemesOfAnOpenedApp_AreListed_WithFilesUnderItsRevision()
    {
        ThemeApp();
        ExtensionHub.Load(_config);
        Assert.Empty(ExtensionWeb.Collect().Themes);                                  // a closed app brings nothing
        ExtensionHub.Pages = () => 0;
        var opened = await ExtensionHub.OpenAsync("crt", byUser: false);
        Assert.True(opened.Ok, opened.Message);
        Assert.Contains("ui_look {\"theme\":\"crt\"}", opened.Message);
        var (themes, global) = ExtensionWeb.Collect();
        var theme = Assert.Single(themes);
        var at = $"/ext/crt/@{ExtensionHub.Rev("crt")}/";
        Assert.Equal(("ext-crt", at + "crt.css", at + "own.woff2"), (theme.Id, theme.Css.Single(), theme.Fonts.Single().Url));
        Assert.Empty(global);                                                         // the classic page never loads app styles
        ExtensionHub.Close("crt");
        Assert.Empty(ExtensionWeb.Collect().Themes);
    }

    [Fact]
    public async Task AReadyMadeApp_OpensByItsName_ButNotPastAnApprovalGate()
    {
        var gallery = ExtensionGallery.DirectoryOverride = Path.Combine(_root, "gallery");
        Write(Path.Combine(gallery, "gallery.json"), """[ { "name": "board", "title": "Board", "description": "Cards." } ]""");
        Write(Path.Combine(gallery, "board", "extension.json"), """{ "name": "board", "web": { "api": 1, "components": [ { "id": "view", "module": "view.js", "slot": "panel" } ] } }""");
        Write(Path.Combine(gallery, "board", "web", "view.js"), "export default { component: () => null };");
        ExtensionHub.Pages = () => 0;
        ExtensionHub.Load(_config);
        Assert.Contains("Included with Mux: board", (await ExtensionHub.OpenAsync("bord", byUser: false)).Message);
        _config.Sandbox.Backend = "docker";
        Assert.Equal("waiting", (await ExtensionGallery.OpenForAgentAsync("board", default)).State);
        _config.Sandbox.Backend = "host";
        Assert.Equal("on", (await ExtensionGallery.OpenForAgentAsync("board", default)).State);
    }

    [Fact]
    public async Task AtTheTerminal_LayoutOperationsBecomeTiles()
    {
        var ran = new List<string>();
        AppsInTerminal.Tiles = a => { ran.Add(string.Join(' ', a)); return a[0] == "arrange" ? "Usage" : null; };
        Assert.Null(await AppsInTerminal.ApplyAsync(Json("""
            [ {"op":"open","panel":"log","side":"bottom","target":"chat"}, {"op":"dock","panel":"sessions","side":"left"}, {"op":"workspace","n":1}, {"op":"close","panel":"log"} ]
            """), default));
        Assert.Equal(["focus chat", "open log bottom", "dock sessions left", "workspace 2", "close log"], ran);
        Assert.Equal("Usage", await AppsInTerminal.ApplyAsync(Json("""[ {"op":"arrange","preset":"x"}, {"op":"close","panel":"chat"} ]"""), default));
        Assert.Equal("open needs a panel", await AppsInTerminal.ApplyAsync(Json("""[ {"op":"open"} ]"""), default));
        ran.Clear();
        Assert.Contains("does not exist", await AppsInTerminal.ApplyAsync(Json("""[ {"op":"open","panel":"no-such-app"} ]"""), default));
        Assert.Contains("does not exist", await AppsInTerminal.ApplyAsync(Json("""[ {"op":"dock","panel":"no-such-app/view","side":"left"} ]"""), default));
        Assert.Empty(ran);                                                            // /tiles would start it as if the user had asked
        Assert.Contains("only in the web UI", await AppsInTerminal.ApplyAsync(Json("""[ {"op":"apply"} ]"""), default));
    }

    [Fact]
    public void TurningAppsOn_AddsOnlyTheTools_AndOnlyOnce()
    {
        const string old = """{ "mine": 1, "singleAgent": { "name": "Lead", "mcpServers": [ "Shell" ] }, "agents": [ { "name": "Coder" } ] }""";
        var (text, name) = AppsSetup.Grant(old);
        Assert.Equal("Lead", name);
        var after = Json(text!);
        Assert.Equal(1, after.GetProperty("mine").GetInt32());
        Assert.Equal(["Shell", "Extensions"], after.GetProperty("singleAgent").GetProperty("mcpServers").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal((null, "Lead"), AppsSetup.Grant(text!));
        Assert.Equal("Extensions", Json(AppsSetup.Grant(old, "coder").Text!).GetProperty("agents")[0].GetProperty("mcpServers")[0].GetString());
        Assert.Equal((null, null), AppsSetup.Grant(old, "nobody"));
        Assert.Equal((null, "Lead"), AppsSetup.Grant(old.Replace("\"Shell\"", "\"apps\"")));   // the name from before counts
    }

    /// <summary>The lead's definition is kept for the life of the process: without a fresh one the next session had no new tools.</summary>
    [Fact]
    public void AfterAppsOn_TheAgentTheUserTalksTo_HasTheToolsInItsNextSession()
    {
        string swarm = PlatformContext.SwarmPath, config = PlatformContext.ConfigPath;
        var before = new[] { swarm, config }.ToDictionary(p => p, p => File.Exists(p) ? File.ReadAllBytes(p) : null);
        var (lead, setup, all) = (SingleAgentOrchestrator.AgentDef, App.Config, App.SwarmConfig);
        try
        {
            Write(swarm, """{ "singleAgent": { "name": "Lead", "mcpServers": [] }, "agents": [ { "name": "Coder", "description": "d", "mcpServers": [ "Shell" ] } ] }""");
            Write(config, """{ "mine": 1 }""");
            App.Config = _config;
            _config.Extensions.Enabled = false;
            SingleAgentOrchestrator.AgentDef = CliCmdUtils.LeadAgentChoices().Single(d => d.Name == "Coder");
            AppsSetup.Run(null);
            var tools = SingleAgentOrchestrator.AgentDef.ToolFilter([.. AppTools.Build()]).Select(t => t.Name);
            Assert.Contains(AppTools.LookName, tools);
            Assert.True(Json(File.ReadAllText(config)).GetProperty("extensions").GetProperty("enabled").GetBoolean());
            Assert.Equal(1, Json(File.ReadAllText(config)).GetProperty("mine").GetInt32());
            Assert.Empty(Json(File.ReadAllText(swarm)).GetProperty("singleAgent").GetProperty("mcpServers").EnumerateArray());
        }
        finally
        {
            (SingleAgentOrchestrator.AgentDef, App.Config, App.SwarmConfig) = (lead, setup, all);
            foreach (var (path, bytes) in before) if (bytes is null) File.Delete(path); else File.WriteAllBytes(path, bytes);
        }
    }

    [Fact]
    public void TheToolIsPartOfTheAppsGroup_AndNamesTheGuide()
    {
        var config = App.Config.Extensions;
        App.Config.Extensions = _config.Extensions;
        try
        {
            var tools = AppTools.Build().OfType<AIFunction>().ToDictionary(t => t.Name);
            Assert.Contains("mux-guide", tools[AppTools.LookName].Description);
            Assert.All(tools.Keys, n => Assert.Equal(AppTools.Server, Engine.NativeTools.NativeToolRegistry.VirtualServer(n)));
        }
        finally { App.Config.Extensions = config; }
    }

    [Fact]
    public void APartOfASkill_IsReadByItsPath_AndNothingOutsideIt()
    {
        SkillLoader.LoadSkills();
        Assert.NotNull(SkillLoader.ReadSkill("extensions"));
        Assert.Contains("extension.json", SkillLoader.ReadSkill("extensions/references/themes.md"));
        Assert.Null(SkillLoader.ReadSkill("extensions/../mux-guide/SKILL.md"));
        Assert.Null(SkillLoader.ReadSkill("extensions/references/none.md"));
        Assert.Null(SkillLoader.ReadSkill("extensions/docs/serve"));
    }

    [Fact]
    public void OneSectionOfTheReference_EndsAtTheNextHeadingOfItsLevel()
    {
        const string text = "# T\r\n## One `a`\r\nx\r\n```\r\n# not a heading\r\n```\r\n### Sub\r\ny\r\n## Two\r\nz";
        Assert.Equal("## One `a`\nx\n```\n# not a heading\n```\n### Sub\ny", SkillLoader.DocsSection(text, "one a"));
        Assert.Equal("### Sub\ny", SkillLoader.DocsSection(text, "## sub"));
        Assert.Equal("## Two\nz", SkillLoader.DocsSection(text, "wo"));
        Assert.Equal("## Web\nb", SkillLoader.DocsSection("### Web parts\na\n## Web\nb", "web"));   // the exact name before a longer one
        Assert.Null(SkillLoader.DocsSection(text, "not a heading"));
        Assert.Null(SkillLoader.DocsSection(text, " # "));
    }
}
