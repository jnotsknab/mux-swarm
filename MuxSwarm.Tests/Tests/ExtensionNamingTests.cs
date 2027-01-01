using System.Text.RegularExpressions;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Extensions;
using MuxSwarm.Engine.NativeTools;
using MuxSwarm.Engine.Tui;

namespace MuxSwarm.Tests.Tests;

/// <summary>Everything that is added to Mux is called an extension. What setups have saved under the older names keeps working.</summary>
[Collection("ConsoleState")]
public sealed partial class ExtensionNamingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mux-naming-").FullName;
    private readonly AppConfig _config = new();
    private readonly Func<AppConfig> _before = ExtensionHub.Config;
    private readonly Func<int> _pages = ExtensionHub.Pages;

    public ExtensionNamingTests()
    {
        _config.Extensions.Enabled = true;
        ExtensionHub.ResetForTests();
        ExtensionHub.Config = () => _config;
        ExtensionHub.Pages = () => 0;
        ExtensionHub.AppsOverride = Path.Combine(_root, "apps");
        ExtensionHub.StateOverride = Path.Combine(_root, "apps.state.json");
        ExtensionGallery.DirectoryOverride = Path.Combine(_root, "gallery");
    }

    public void Dispose()
    {
        ExtensionHost.StopAll();
        (ExtensionHub.Config, ExtensionHub.Pages) = (_before, _pages);
        ExtensionHub.AppsOverride = ExtensionHub.StateOverride = ExtensionGallery.DirectoryOverride = null;
        ExtensionRegistry.Load(null);
        ExtensionHub.ResetForTests();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static string SourceRoot([System.Runtime.CompilerServices.CallerFilePath] string path = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    // ---- the words -------------------------------------------------------------------------------

    // The dead names, and "app" as the name of a kind of thing. Other programs (a desktop app, a web app), identifiers and
    // addresses are fine.
    [GeneratedRegex(@"\bmini[- ]?apps?\b|\bready-made\b|(?<![\w/])/apps\b|(?<![\w/.<`""#-])\b[Aa]pps?\b(?![\w/(.:-]|\s*=)")]
    private static partial Regex OldWords();
    [GeneratedRegex(@"(?i)\b(web|desktop|default|chat|messaging|real|other|os default|agent|phone|mac|canvas)[- ]apps?\b|App Paths|app-level|In-app|in-app|app config dir|<sandbox>/apps|apps folder|`Apps`|""Apps""")]
    private static partial Regex Fine();
    [GeneratedRegex(@"\$?""(?:[^""\\]|\\.)*""|`(?:[^`\\]|\\.)*`|'(?:[^'\\\n]|\\.)*'")]
    private static partial Regex Quoted();

    private static string[] Old(string text) => [.. OldWords().Matches(Fine().Replace(text, " ")).Select(m => m.Value)];

    [Theory]
    [InlineData("Ready-made apps", true)] [InlineData("New mini app", true)] [InlineData("type /apps on", true)] [InlineData("It has no apps", true)]
    [InlineData("the app stays", true)] [InlineData("Open with default app", false)] [InlineData("/api/apps/", false)] [InlineData("apps/.trash", false)] [InlineData("app_open", false)]
    public void TheRuleFindsTheOldWords(string text, bool found) => Assert.Equal(found, Old(text).Length > 0);

    /// <summary>The tools keep their names, which setups and extensions call; a row in the conversation reads like the rest of Mux.</summary>
    [Theory]
    [InlineData("app_open", "Open extension")] [InlineData("app_tool", "Use extension")] [InlineData("ui_layout", "Arrange panels")] [InlineData("ui_look", "Change the look")]
    public void TheToolsForExtensions_HaveAPlainLabelInTheTerminal(string tool, string label) => Assert.Equal(label, ToolActionLabel.Describe(tool));

    /// <summary>Text in quotes in the files that talk about extensions: messages, tool descriptions, help, buttons.</summary>
    [Fact]
    public void VisibleText_SaysExtension()
    {
        var root = SourceRoot();
        var files = Directory.GetFiles(Path.Combine(root, "Engine", "Extensions"), "*.cs")
            .Concat(Directory.GetFiles(Path.Combine(root, "Engine", "Tui"), "*Til*.cs"))
            .Concat(new[] { "Engine/Help.cs", "Engine/Tui/TuiCommands.cs", "Engine/Tui/ExtensionsPanelView.cs", "Engine/CliCmdUtils.cs", "Engine/ServeMode.Extensions.cs" }.Select(f => Path.Combine(root, f)))
            .Concat(Directory.GetFiles(Path.Combine(root, "WebUi", "src", "ui"), "*.ts", SearchOption.AllDirectories))
            .Concat(new[] { "gallery", "app-templates" }.SelectMany(d => Directory.GetFiles(Path.Combine(root, "Runtime", d), "*.*", SearchOption.AllDirectories)).Where(f => Path.GetExtension(f) is ".json" or ".py" or ".js"));
        // Saved or called by others: the kind, the name from before, the folder, the old command, protocol words.
        string[] identifiers = ["\"app\"", "'app'", "\"Apps\"", "\"apps\"", "'apps'", "\"/apps\""];
        var bad = new List<string>();
        foreach (var file in files)
            foreach (var (line, n) in File.ReadAllLines(file).Select((l, i) => (l, i + 1)))
            {
                if (line.TrimStart().StartsWith("//", StringComparison.Ordinal) || line.TrimStart().StartsWith('#') || line.TrimStart().StartsWith('*') || line.TrimStart().StartsWith("\"\"\"", StringComparison.Ordinal) || line.TrimStart().StartsWith("import ", StringComparison.Ordinal)) continue;
                // Markup stands between the quotes of a template, so a page's line is read whole, without its comment and code.
                bool page = file.EndsWith(".ts", StringComparison.Ordinal);
                var text = page ? Regex.Replace(Regex.Replace(line, @"\s//\s.*$|/\*.*?\*/", ""), @"\b(const|let) app\b|\bapp (&&|\?)|\(app \?|[!(]app\b|'app'|'apps'", " ") : string.Join("\n", Quoted().Matches(line).Select(m => m.Value).Where(q => !identifiers.Contains(q)));
                // {app.Name} in a string is code.
                text = Regex.Replace(text, @"\{[^{}]*\}", page ? "$0" : "{}");
                if (Old(text) is { Length: > 0 } words) bad.Add($"{Path.GetFileName(file)}:{n}: {string.Join(", ", words)}: {line.Trim()[..Math.Min(140, line.Trim().Length)]}");
            }
        Assert.True(bad.Count == 0, string.Join("\n", bad));
    }

    /// <summary>Skills and reference. The old names may stand where they are explained as old.</summary>
    [Fact]
    public void Guides_SayExtension_AndBothSkillSetsAreTheSame()
    {
        var root = SourceRoot();
        var bad = new List<string>();
        foreach (var file in new[] { "extensions", "mux-guide" }.SelectMany(d => Directory.GetFiles(Path.Combine(root, "Skills", "bundled", d), "*.md", SearchOption.AllDirectories)).Append(Path.Combine(root, "Context", "DOCS.md")))
        {
            bool docs = file.EndsWith("DOCS.md", StringComparison.Ordinal);
            if (!docs) Assert.Equal(File.ReadAllText(file), File.ReadAllText(file.Replace(Path.Combine("Skills", "bundled"), Path.Combine("Skills", "bundled-docker"))));
            foreach (var (line, n) in File.ReadAllLines(file).Select((l, i) => (l, i + 1)))
                if (!Regex.IsMatch(line, @"[Oo]lder name|[Oo]ld name|name used before|older install") && !line.StartsWith('`')
                    && Old(line).Where(w => !docs || !w.Equals("app", StringComparison.OrdinalIgnoreCase) && w != "apps").ToArray() is { Length: > 0 } words)
                    bad.Add($"{Path.GetFileName(file)}:{n}: {string.Join(", ", words)}: {line[..Math.Min(140, line.Length)]}");
        }
        Assert.True(bad.Count == 0, string.Join("\n", bad));
        Assert.Equal<byte>([0xEF, 0xBB, 0xBF], File.ReadAllBytes(Path.Combine(root, "Context", "DOCS.md"))[..3]);
    }

    [Fact]
    public void TheOldCommand_IsInNoList()
    {
        Assert.DoesNotContain(TuiCommands.All, e => e.Cmd.StartsWith("/apps", StringComparison.Ordinal));
        Assert.True(ExtensionRegistry.IsBuiltInCommand("/apps"));                      // no extension takes it over
        Assert.True(AppsCommand.Matches("/apps open x") && AppsCommand.Matches("/EXTENSIONS") && !AppsCommand.Matches("/appstore"));
    }

    // ---- what was saved under the old names -------------------------------------------------------

    [Theory] [InlineData("Apps")] [InlineData("apps")] [InlineData("Extensions")]
    public void BothNamesInMcpServers_GiveTheSameTools(string name)
    {
        var config = App.Config.Extensions;
        App.Config.Extensions = _config.Extensions;
        try { Assert.Equal(4, Common.ApplyToolFilter([.. AppTools.Build()], [name], []).Count); }
        finally { App.Config.Extensions = config; }
        Assert.False(NativeToolRegistry.ServerMatches("Filesystem_read_text_file", name));
        // Turned off for everybody under the old name stays off.
        var off = new AppConfig { McpServers = new() { ["Apps"] = new McpServerConfig { Enabled = false } } };
        Assert.False(NativeToolRegistry.ServerEnabled(off, AppTools.Server));
    }

    [Theory] [InlineData("/apps")] [InlineData("/extensions")]
    public async Task BothCommands_OpenAndClose_AndTheListHasItsGroups(string command)
    {
        foreach (var name in new[] { "mine", "board" })
            Write(Path.Combine(_root, name == "mine" ? "apps" : "gallery", name, "extension.json"), $$"""{ "name": "{{name}}", "description": "About {{name}}.", "quips": ["hm"] }""");
        Write(Path.Combine(_root, "gallery", "gallery.json"), """[ { "name": "board", "title": "Board", "description": "Cards." } ]""");
        // What the published nightly had saved: one that the user had opened.
        Write(Path.Combine(_root, "apps.state.json"), """{ "Opened": ["mine"], "Approved": [], "Kept": [] }""");
        ExtensionHub.Load(_config);
        List<(string, string)> Rows() => [.. ExtensionCatalog.WithOpenable(ExtensionCatalog.Build(ExtensionRegistry.Loaded, _config.Extensions, [], [], out _)).Where(i => i.Name is "mine" or "board").Select(i => (i.Name, i.Group))];
        Assert.Equal([("mine", ExtensionCatalog.OpenNow), ("board", ExtensionCatalog.Included)], Rows());
        Assert.True(await AppsCommand.TryRunAsync(command + " close mine"));
        Assert.Equal([("mine", ExtensionCatalog.Installed), ("board", ExtensionCatalog.Included)], Rows());
        Assert.True(await AppsCommand.TryRunAsync(command + " OPEN Board"));             // by its title, in any case
        Assert.Equal([("board", ExtensionCatalog.OpenNow), ("mine", ExtensionCatalog.Installed)], Rows());
        Assert.False(await AppsCommand.TryRunAsync(command + " trust mine"));            // the rest belongs to the panel's command
        Assert.False(await AppsCommand.TryRunAsync(command));
    }

    /// <summary>An update removes no files, so the skill's folder from before is still there; it must not speak beside the new one.</summary>
    [Fact]
    public void AnInstallWithTheOldSkillFolder_HasOneSkill_AndTheOldNameReadsIt()
    {
        var old = Path.Combine(PlatformContext.SkillsDirectory, "mini-apps");
        Assert.False(Directory.Exists(old));
        try
        {
            Write(Path.Combine(old, "SKILL.md"), "---\nname: mini-apps\ndescription: Old.\n---\nold text");
            Write(Path.Combine(old, "references", "themes.md"), "old theme text");
            SkillLoader.LoadSkills();
            Assert.DoesNotContain(SkillLoader.GetSkillMetadata(), s => s.Name == "mini-apps");
            Assert.Single(SkillLoader.GetSkillMetadata(), s => s.Name == "extensions");
            Assert.Equal(SkillLoader.ReadSkill("extensions"), SkillLoader.ReadSkill("mini-apps"));
            Assert.Equal(SkillLoader.ReadSkill("extensions/references/themes.md"), SkillLoader.ReadSkill("mini-apps/references/themes.md"));
        }
        finally { Directory.Delete(old, recursive: true); SkillLoader.LoadSkills(); }
    }

    // ---- the panel ---------------------------------------------------------------------------------

    [Fact]
    public void ThePanel_ShowsTheGroups_OpensWhatIsClosed_AndNeverTrustsIt()
    {
        static ExtensionCatalog.Item Row(string name, string group, bool closed, bool apps) =>
            new(name, null, "About " + name, apps ? "" : "x", !closed, true, false, "", [], [], [], []) { Group = group, Closed = closed, FromApps = apps };
        var view = new ExtensionsPanelView([Row("live", ExtensionCatalog.OpenNow, false, true), Row("tool", ExtensionCatalog.Installed, false, false), Row("board", ExtensionCatalog.Included, true, true)]);
        var hits = new MouseHitMap();
        var rows = view.Render(110, 24, hits).Select(TuiMarkup.Plain).ToList();
        foreach (var heading in new[] { "Open now", "Installed", "Included with Mux" }) Assert.Contains(rows, r => r.Contains(heading));
        Assert.Contains(rows, r => r.Contains("Space close"));
        // A click on a row takes that row, also below a heading.
        Assert.True(hits.TryHit(rows.FindIndex(r => r.Contains(" board")) + 1, 5, out var hit, out _, out _));
        view.ClickItem(hit.Payload);
        Assert.Equal("board", view.Selected!.Name);
        rows = [.. view.Render(110, 24).Select(TuiMarkup.Plain)];
        Assert.Contains(rows, r => r.Contains("Space open"));
        Assert.Contains(rows, r => r.Contains("runs code on this computer"));
        Assert.Equal(ExtensionsPanelView.Action.Open, view.Handle(new('\r', ConsoleKey.Enter, false, false, false), 5));
        Assert.Equal(ExtensionsPanelView.Action.None, view.Handle(new('e', ConsoleKey.E, false, false, false), 5));     // no folder yet
        for (int i = 0; i < 2; i++) Assert.Equal(ExtensionsPanelView.Action.None, view.Handle(new('t', ConsoleKey.T, false, false, false), 5));
    }
}
