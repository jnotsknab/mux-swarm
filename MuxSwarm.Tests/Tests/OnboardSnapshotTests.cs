using MuxSwarm.Engine;
using Xunit;

namespace MuxSwarm.Tests.Tests;

// /onboard may now edit Config.json / Swarm.json / BRAIN.md / MEMORY.md, so it backs them up first and
// /onboard undo restores the newest backup.
[Collection("ConsoleState")]
public sealed class OnboardSnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mux-onboard-snap-" + Guid.NewGuid().ToString("N")[..8]);
    private string Cfg => Path.Combine(_root, "Configs", "Config.json");
    private string Swarm => Path.Combine(_root, "Configs", "Swarm.json");
    private string Ctx => Path.Combine(_root, "Context");
    private string BackupRoot => Path.Combine(_root, "Configs");

    public OnboardSnapshotTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Configs"));
        Directory.CreateDirectory(Ctx);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private static List<string> Undo(string backup) => OnboardSnapshot.Undo(OnboardSnapshot.Look(backup), MoveAway);

    [Fact]
    public void TakeThenUndo_PutsEditedFilesBack()
    {
        File.WriteAllText(Cfg, "{\"a\":1}");
        File.WriteAllText(Swarm, "{\"s\":1}");
        File.WriteAllText(Path.Combine(Ctx, "BRAIN.md"), "brain v1");

        var dir = OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, new DateTime(2026, 10, 28, 1, 2, 3, DateTimeKind.Utc));
        Assert.NotNull(dir);
        Assert.StartsWith(OnboardSnapshot.Prefix, Path.GetFileName(dir));

        // Onboarding edits everything, and creates MEMORY.md, which did not exist at backup time.
        File.WriteAllText(Cfg, "{\"a\":2}");
        File.WriteAllText(Swarm, "{\"s\":2}");
        File.WriteAllText(Path.Combine(Ctx, "BRAIN.md"), "brain v2");
        File.WriteAllText(Path.Combine(Ctx, "MEMORY.md"), "new");

        Assert.Empty(Undo(OnboardSnapshot.Latest(BackupRoot)!));
        Assert.Equal("{\"a\":1}", File.ReadAllText(Cfg));
        Assert.Equal("{\"s\":1}", File.ReadAllText(Swarm));
        Assert.Equal("brain v1", File.ReadAllText(Path.Combine(Ctx, "BRAIN.md")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(Ctx, "MEMORY.md")));   // not in the backup: left alone
    }

    [Fact]
    public void Latest_PicksTheNewestBackup()
    {
        File.WriteAllText(Cfg, "{\"n\":0}");
        OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, new DateTime(2026, 10, 27, 0, 0, 0, DateTimeKind.Utc));
        File.WriteAllText(Cfg, "{\"n\":1}");
        var second = OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, new DateTime(2026, 10, 28, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(second, OnboardSnapshot.Latest(BackupRoot));
        File.WriteAllText(Cfg, "{\"n\":2}");
        Assert.Empty(Undo(second!));
        Assert.Equal("{\"n\":1}", File.ReadAllText(Cfg));
    }

    [Fact]
    public void NothingToBackUp_ReturnsNull_AndNoLatest()
    {
        Assert.Null(OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, DateTime.UtcNow));
        Assert.Null(OnboardSnapshot.Latest(BackupRoot));
        Assert.Null(OnboardSnapshot.Latest(Path.Combine(_root, "missing")));
    }

    [Theory]
    [InlineData(null, 200_000)]
    [InlineData(0, 200_000)]
    [InlineData(1_000_000, 1_000_000)]
    [InlineData(64_000, 64_000)]
    public void OnboardSession_CompactsAt200k_UnlessTheUserSetAThreshold(int? configured, int expected) =>
        Assert.Equal(expected, CliCmdUtils.OnboardCompactThreshold(configured));   // the general fallback is 80k

    [Theory]
    [InlineData(null, 128_000, 102_400)]      // a smaller model: compact at 80% of its window, before it is full
    [InlineData(null, 64_000, 51_200)]
    [InlineData(null, 1_000_000, 200_000)]    // a bigger model: still 200k
    [InlineData(null, 250_000, 200_000)]      // 80% of 250k is above 200k: 200k
    [InlineData(null, null, 200_000)]         // window unknown: 200k
    [InlineData(80_000, 64_000, 80_000)]      // the user's own threshold always wins
    public void OnboardFallback_IsCappedAtTheModelsContextWindow(int? configured, int? modelContext, int expected) =>
        Assert.Equal(expected, CliCmdUtils.OnboardCompactThreshold(configured, modelContext));

    [Fact]
    public void OnboardSession_HasTheNormalTurnBudget() =>
        Assert.True(CliCmdUtils.OnboardMaxIterations >= 15);   // 3 ended onboarding mid-setup

    [Fact]
    public void Playbook_PutsTheUsersQuestionsBeforeTheFlow()
    {
        // A question typed as a custom ask_user answer was treated as a side note and the flow moved on.
        string root = AppContext.BaseDirectory;
        for (var d = new DirectoryInfo(root); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) { root = d.FullName; break; }
        var playbook = File.ReadAllText(Path.Combine(root, "Context", "ONBOARD.md"));
        Assert.Contains("The user's own words come first, always.", playbook);
        Assert.Contains("park the flow and handle that first", playbook);
        Assert.Contains("is never a\n  choice", playbook.Replace("\r\n", "\n"));
        Assert.Contains("never your thinking", playbook);   // answers go where the user can read them
    }

    [Fact]
    public void DocsToken_PointsAtLocalDocs()
    {
        var resolved = TokenInjector.InjectTokens("read {{paths.docs}}");
        Assert.Equal("read " + Path.Combine(PlatformContext.ContextDirectory, "DOCS.md"), resolved);
    }

    // ---- the way back covers what a session made, not only what it changed -----------------------------------

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string? MoveAway(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
        return null;
    }

    [Fact]
    public void Undo_TakesAwayWhatTheSessionMade_AndOnlyThat()
    {
        string skills = Path.Combine(_root, "Skills"), apps = Path.Combine(_root, "apps");
        Write(Cfg, "{\"v\":\"before\"}");
        Write(Path.Combine(skills, "mine", "SKILL.md"), "my skill");
        Write(Path.Combine(apps, "board", "web", "view.js"), "v1");
        var backup = OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, DateTime.UtcNow, [skills, apps])!;

        Write(Cfg, "{\"v\":\"after\"}");
        Write(Path.Combine(Ctx, "MEMORY.md"), "new memory");
        Write(Path.Combine(skills, "mine", "SKILL.md"), "changed");
        Write(Path.Combine(skills, "weekly", "SKILL.md"), "made");
        Write(Path.Combine(apps, "clock", "extension.json"), "{}");
        Write(Path.Combine(apps, "board", "state.json"), "{}");                 // a running program saves: no work of the session
        Write(Path.Combine(apps, "board", "web", "view.js"), "v2");
        OnboardSnapshot.Close(backup);
        Write(Path.Combine(skills, "later", "SKILL.md"), "made by the user afterwards");

        var plan = OnboardSnapshot.Look(backup);
        Assert.Equal(new[] { "MEMORY.md", "clock", "weekly" }, plan.Take.Select(t => Path.GetFileName(t.Path)).Order(StringComparer.Ordinal));
        // The question names everything, and where the copies are.
        var said = string.Join("\n", plan.Describe());
        foreach (var name in new[] { "Config.json: v", "MEMORY.md", "clock", "weekly", "view.js", Path.Combine("mine", "SKILL.md") }) Assert.Contains(name, said);
        Assert.DoesNotContain("later", said);

        Assert.Empty(OnboardSnapshot.Undo(plan, MoveAway));
        Assert.Equal(("{\"v\":\"before\"}", "my skill", "v1"), (File.ReadAllText(Cfg), File.ReadAllText(Path.Combine(skills, "mine", "SKILL.md")), File.ReadAllText(Path.Combine(apps, "board", "web", "view.js"))));
        Assert.False(Path.Exists(Path.Combine(skills, "weekly")) || Path.Exists(Path.Combine(apps, "clock")) || File.Exists(Path.Combine(Ctx, "MEMORY.md")));
        Assert.True(File.Exists(Path.Combine(skills, "later", "SKILL.md")) && File.Exists(Path.Combine(apps, "board", "state.json")));
        // Nothing is lost, and the next undo goes one session further back.
        Assert.Equal(plan.Aside, Assert.Single(Directory.GetDirectories(BackupRoot, ".onboard-undone-*")));
        var kept = Directory.GetFiles(plan.Aside, "*", SearchOption.AllDirectories).Select(File.ReadAllText).ToList();
        foreach (var text in new[] { "{\"v\":\"after\"}", "made", "v2", "changed" }) Assert.Contains(text, kept);
        Assert.Null(OnboardSnapshot.Latest(BackupRoot));
    }

    /// <summary>A session that made and changed things, closed or not.</summary>
    private (string Backup, string Skills, string Apps) Session(bool close = true)
    {
        string skills = Path.Combine(_root, "Skills"), apps = Path.Combine(_root, "apps");
        Write(Cfg, "{\"v\":1}");
        Write(Swarm, "{\"s\":1}");
        Write(Path.Combine(skills, "mine", "SKILL.md"), "my skill");
        var backup = OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, DateTime.UtcNow, [skills, apps])!;
        Write(Cfg, "{\"v\":2}");
        Write(Swarm, "{\"s\":2}");
        Write(Path.Combine(skills, "mine", "SKILL.md"), "by the setup");
        Write(Path.Combine(apps, "clock", "extension.json"), "{}");
        Write(Path.Combine(apps, "clock", "web", "view.js"), "clock");
        if (close) OnboardSnapshot.Close(backup);
        return (backup, skills, apps);
    }

    [Fact]
    public void Undo_LeavesWhatTheUserChangedOrReplacedSince()
    {
        var (backup, skills, apps) = Session();
        Directory.Delete(Path.Combine(apps, "clock"), true);
        Write(Path.Combine(apps, "clock", "extension.json"), "{\"mine\":true}");        // his own, of the same name
        Write(Path.Combine(skills, "mine", "SKILL.md"), "edited by the user afterwards");

        var plan = OnboardSnapshot.Look(backup);
        Assert.Empty(plan.Take);
        Assert.Empty(plan.Back);
        Assert.Equal(2, plan.Stays.Count(s => s.Contains("changed since then")));
        Assert.Empty(OnboardSnapshot.Undo(plan, MoveAway));
        Assert.Equal("{\"mine\":true}", File.ReadAllText(Path.Combine(apps, "clock", "extension.json")));
        Assert.Equal("edited by the user afterwards", File.ReadAllText(Path.Combine(skills, "mine", "SKILL.md")));
        Assert.Equal("{\"v\":1}", File.ReadAllText(Cfg));
    }

    [Fact]
    public void ASessionThatNeverEnded_GivesTheSavedFilesBack_AndTakesNothingAway()
    {
        var (backup, skills, apps) = Session(close: false);
        Write(Path.Combine(apps, "own", "extension.json"), "by the user");

        var plan = OnboardSnapshot.Look(backup);
        Assert.False(plan.Recorded);
        Assert.Empty(plan.Take);
        Assert.Empty(plan.Back);
        Assert.Contains(plan.Stays, s => s.Contains("own") && s.Contains("not recorded"));
        Assert.Empty(OnboardSnapshot.Undo(plan, MoveAway));
        Assert.Equal(("{\"v\":1}", "{\"s\":1}"), (File.ReadAllText(Cfg), File.ReadAllText(Swarm)));
        Assert.True(File.Exists(Path.Combine(apps, "own", "extension.json")) && File.Exists(Path.Combine(apps, "clock", "extension.json")));
        Assert.Equal("by the setup", File.ReadAllText(Path.Combine(skills, "mine", "SKILL.md")));
    }

    [Fact]
    public void AnUndoThatFailsHalfWay_CanBeTriedAgain_AndKeepsTheLaterText()
    {
        var (backup, _, _) = Session();
        string brain = Path.Combine(Ctx, "BRAIN.md");
        Write(Cfg, "{\"v\":2,\"later\":\"LATER CHANGE\"}");

        static void Locked(string path, byte[] data)
        {
            if (Path.GetFileName(path) == "Swarm.json") throw new UnauthorizedAccessException("in use");
            File.WriteAllBytes(path, data);
        }
        for (int i = 0; i < 2; i++) Assert.Contains("Swarm.json", Assert.Single(OnboardSnapshot.Undo(OnboardSnapshot.Look(backup), MoveAway, Locked)));
        Assert.Equal(backup, OnboardSnapshot.Latest(BackupRoot));
        Assert.Contains("LATER CHANGE", File.ReadAllText(Cfg));                                    // his key stays in place too
        Assert.Empty(Undo(backup));
        Assert.Equal("{\"s\":1}", File.ReadAllText(Swarm));
        var aside = Assert.Single(Directory.GetDirectories(BackupRoot, ".onboard-undone-*"));
        Assert.Equal("{\"v\":2,\"later\":\"LATER CHANGE\"}", File.ReadAllText(Path.Combine(aside, "before-undo-1", "0-Config.json")));
        Assert.Equal(3, Directory.GetDirectories(aside, "before-undo-*").Length);                 // each try its own folder
        Assert.False(File.Exists(brain));
    }

    [Fact]
    public void WhenTheCopyCannotBeMade_NothingIsReplaced()
    {
        var (backup, _, apps) = Session();
        var plan = OnboardSnapshot.Look(backup);
        // The place of the copies is taken by a file.
        using (new FileStream(Swarm, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            if (PlatformContext.IsWindows) Assert.ThrowsAny<IOException>(() => OnboardSnapshot.Undo(plan, MoveAway)); else return;   // only there a lock keeps others out
        Assert.Equal("{\"v\":2}", File.ReadAllText(Cfg));
        Assert.True(Directory.Exists(Path.Combine(apps, "clock")));
    }

    [Theory]
    [InlineData("{ broken")]                                   // still as the setup left it
    [InlineData("{\"agents\":[]}")]                            // Mux put a default in its place
    public void ASwarmFileTheSetupBroke_GoesBackAsAWhole(string now)
    {
        Write(Cfg, "{}");
        Write(Swarm, "{\"agents\":[{\"name\":\"Mine\"}]}");
        var backup = OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, DateTime.UtcNow)!;
        Write(Swarm, "{ broken");
        OnboardSnapshot.Close(backup);
        Write(Swarm, now);
        var plan = OnboardSnapshot.Look(backup);
        Assert.Contains("the whole file", Assert.Single(plan.Files).What);
        Assert.Empty(OnboardSnapshot.Undo(plan, MoveAway));
        Assert.Equal("{\"agents\":[{\"name\":\"Mine\"}]}", File.ReadAllText(Swarm));
    }

    private static string TakeBack(string start, string end, string now, out ConfigMerge.Result result)
    {
        static System.Text.Json.Nodes.JsonObject Of(string s) => ConfigMerge.Parse(System.Text.Encoding.UTF8.GetBytes(s))!;
        result = ConfigMerge.TakeBack(Of(start), Of(end), Of(now))!;
        return result.Node.ToJsonString();
    }

    [Fact]
    public void Settings_GoBackOneByOne_AndAKeyChangedSinceKeepsItsValue()
    {
        var back = TakeBack("""{"model":"a","mcpServers":{"Files":{"command":"f"}},"hooks":[{"id":"old","command":"o"}]}""",
            """{"model":"b","theme":"x","mcpServers":{"Files":{"command":"f"},"Cal":{"command":"c"}},"hooks":[{"id":"old","command":"o"},{"id":"bell","command":"b"}]}""",
            """{"model":"mine","theme":"x","mcpServers":{"Files":{"command":"f"},"Cal":{"command":"c"},"Own":{"command":"u"}},"hooks":[{"id":"old","command":"o"},{"id":"bell","command":"b"},{"id":"own","command":"w"}]}""", out var r);
        Assert.Equal("""{"model":"mine","mcpServers":{"Files":{"command":"f"},"Own":{"command":"u"}},"hooks":[{"id":"old","command":"o"},{"id":"own","command":"w"}]}""", back);
        Assert.Equal(["theme", "mcpServers.Cal", "hooks.bell"], r.Back);
        Assert.Equal(["model"], r.Changed);
    }

    [Theory]
    // before the setup, after it, now: what is safer now stays, whoever changed it
    [InlineData("""{"serve":{"auth":{"enabled":false}}}""", """{"serve":{"auth":{"enabled":true,"token":"t"}}}""", "serve.auth")]
    [InlineData("""{"serve":{"editable":true}}""", """{"serve":{"editable":false}}""", "serve.editable")]
    [InlineData("""{"serve":{"configExposed":true}}""", """{"serve":{}}""", "serve.configExposed")]
    [InlineData("""{"serveAddress":"0.0.0.0"}""", """{"serveAddress":"127.0.0.1"}""", "serveAddress")]
    [InlineData("""{"daemon":{"enabled":true}}""", """{"daemon":{"enabled":false}}""", "daemon.enabled")]
    [InlineData("""{"sandbox":{"backend":"host"}}""", """{"sandbox":{"backend":"docker"}}""", "sandbox")]
    [InlineData("""{"filesystem":{"securityMode":"none"}}""", """{"filesystem":{"securityMode":"secure"}}""", "filesystem.securityMode")]
    [InlineData("""{"shell":{"securityMode":"off"}}""", """{"shell":{"securityMode":"prompt"}}""", "shell.securityMode")]
    [InlineData("""{"extensions":{"trusted":["a","b"]}}""", """{"extensions":{"trusted":["a"]}}""", "extensions.trusted")]
    public void Undo_NeverLowersProtection(string before, string now, string key)
    {
        Assert.Equal(now, TakeBack(before, now, now, out var r));
        Assert.Equal([key], r.Safer);
        Assert.Empty(r.Back);
        // The other way round the setup made it less safe, so it goes back.
        Assert.Equal(before is """{"serve":{"configExposed":true}}""" ? """{"serve":{}}""" : now, TakeBack(now, before, before, out r));
        Assert.Empty(r.Safer);
    }

    [Fact]
    public void SignInTurnedOnAfterTheSetup_Stays()
    {
        Write(Cfg, """{"serve":{"auth":{"enabled":false,"token":""}},"theme":"a"}""");
        var backup = OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, DateTime.UtcNow)!;
        Write(Cfg, """{"serve":{"auth":{"enabled":false,"token":""}},"theme":"b"}""");
        OnboardSnapshot.Close(backup);
        Write(Cfg, """{"serve":{"auth":{"enabled":true,"token":"secret"}},"theme":"b"}""");
        Assert.Empty(Undo(backup));
        Assert.Equal("""{"serve":{"auth":{"enabled":true,"token":"secret"}},"theme":"a"}""", System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Cfg))!.ToJsonString());
    }

    [Fact]
    public void ASessionThatChangedNothing_DoesNotHideTheBackupBeforeIt()
    {
        Write(Cfg, "one");
        var first = OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), [Path.Combine(_root, "apps")])!;
        Write(Cfg, "two");
        OnboardSnapshot.Close(first);
        var second = OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc), [Path.Combine(_root, "apps")])!;
        OnboardSnapshot.Close(second);
        Assert.Equal(first, OnboardSnapshot.Latest(BackupRoot));

        var third = OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc))!;
        OnboardSnapshot.Close(third, keep: true);                               // the look changed, which no file shows
        Assert.Equal(third, OnboardSnapshot.Latest(BackupRoot));
    }

    [Fact]
    public void ABackupOfAnOlderVersion_IsStillRestored_AndTakesNothingAway()
    {
        Write(Cfg, "{\"a\":\"old\"}");
        var backup = OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, DateTime.UtcNow)!;
        File.Delete(Path.Combine(backup, "folders.json"));
        Write(Cfg, "{\"a\":\"new\"}");
        Write(Path.Combine(Ctx, "MEMORY.md"), "x");
        Assert.Empty(OnboardSnapshot.Undo(OnboardSnapshot.Look(backup), (_, _) => throw new InvalidOperationException()));
        Assert.Equal("{\"a\":\"old\"}", File.ReadAllText(Cfg));
        Assert.True(File.Exists(Path.Combine(Ctx, "MEMORY.md")));
    }

    [Fact]
    public void TheFoldersCoverEverythingTheTextMayMake()
    {
        var folders = OnboardSnapshot.Folders();
        foreach (var f in new[] { PlatformContext.SkillsDirectory, PlatformContext.PromptsDirectory, MuxSwarm.Engine.Extensions.ExtensionHub.AppsDirectory, MuxSwarm.Engine.Extensions.ExtensionRegistry.DefaultDirectory })
            Assert.Contains(Path.GetFullPath(f), folders);
        Assert.Equal(folders.Count, folders.Distinct(PlatformContext.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData(null, "Begin onboarding.")]
    [InlineData("tell me when it fails", "My wish: tell me when it fails")]
    public void TheFirstMessage_ChoosesTheWay(string? wish, string first) => Assert.Equal(first, CliCmdUtils.OnboardOpening(wish));

    /// <summary>The page and the terminal use one text: the panel only hands over the wish.</summary>
    [Fact]
    public void Playbook_HasTheWayForAWish_AndNoSecondCopy()
    {
        var root = AppContext.BaseDirectory;
        for (var d = new DirectoryInfo(root); d != null; d = d.Parent) if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) { root = d.FullName; break; }
        var playbook = File.ReadAllText(Path.Combine(root, "Context", "ONBOARD.md"));
        Assert.Contains("**\"My wish:\"**", playbook);
        Assert.Contains("## Make it yours", playbook);
        Assert.Contains("Nothing is written or started before it.", playbook);
        foreach (var f in Directory.GetFiles(Path.Combine(root, "Runtime", "gallery", "onboarding"), "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("ask_user", File.ReadAllText(f));
    }

    [Fact]
    public void AFailedBackup_LeavesNothing_AndUndoUsesTheLastCompleteOne()
    {
        File.WriteAllText(Cfg, "good");
        var good = OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, new DateTime(2026, 10, 27, 0, 0, 0, DateTimeKind.Utc));

        // A later backup fails mid-copy (here: its first copy target already exists).
        var when = new DateTime(2026, 10, 28, 0, 0, 0, DateTimeKind.Utc);
        var failing = Path.Combine(BackupRoot, OnboardSnapshot.Prefix + when.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(failing);
        File.WriteAllText(Path.Combine(failing, "0-Config.json"), "in the way");
        Assert.ThrowsAny<IOException>(() => OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, when));
        Assert.False(Directory.Exists(failing));                       // the partial folder is removed

        // Even a manifest-less folder left by a crash is never picked.
        var crashed = Path.Combine(BackupRoot, OnboardSnapshot.Prefix + "20261029-000000-000");
        Directory.CreateDirectory(crashed);
        File.WriteAllText(Path.Combine(crashed, "0-Config.json"), "partial");
        Assert.Equal(good, OnboardSnapshot.Latest(BackupRoot));
    }
}
