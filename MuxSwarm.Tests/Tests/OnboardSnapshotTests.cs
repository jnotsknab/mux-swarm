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

    [Fact]
    public void TakeThenRestore_PutsEditedFilesBack()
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

        var restored = OnboardSnapshot.Restore(OnboardSnapshot.Latest(BackupRoot)!);
        Assert.Equal(3, restored.Count);
        Assert.Equal("{\"a\":1}", File.ReadAllText(Cfg));
        Assert.Equal("{\"s\":1}", File.ReadAllText(Swarm));
        Assert.Equal("brain v1", File.ReadAllText(Path.Combine(Ctx, "BRAIN.md")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(Ctx, "MEMORY.md")));   // not in the backup: left alone
    }

    [Fact]
    public void Latest_PicksTheNewestBackup()
    {
        File.WriteAllText(Cfg, "old");
        OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, new DateTime(2026, 10, 27, 0, 0, 0, DateTimeKind.Utc));
        File.WriteAllText(Cfg, "newer");
        var second = OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, new DateTime(2026, 10, 28, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(second, OnboardSnapshot.Latest(BackupRoot));
        File.WriteAllText(Cfg, "edited");
        OnboardSnapshot.Restore(second!);
        Assert.Equal("newer", File.ReadAllText(Cfg));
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
        Write(Cfg, "before");
        Write(Path.Combine(skills, "mine", "SKILL.md"), "my skill");
        Write(Path.Combine(apps, "board", "web", "view.js"), "v1");
        var backup = OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, DateTime.UtcNow, [skills, apps])!;

        Write(Cfg, "after");
        Write(Path.Combine(Ctx, "MEMORY.md"), "new memory");
        Write(Path.Combine(skills, "mine", "SKILL.md"), "changed");
        Write(Path.Combine(skills, "weekly", "SKILL.md"), "made");
        Write(Path.Combine(apps, "clock", "extension.json"), "{}");
        Write(Path.Combine(apps, "board", "state.json"), "{}");                 // a running program saves: no work of the session
        Write(Path.Combine(apps, "board", "web", "view.js"), "v2");
        OnboardSnapshot.Close(backup);
        Write(Path.Combine(skills, "later", "SKILL.md"), "made by the user afterwards");

        Assert.Equal(new[] { "MEMORY.md", "clock", "weekly" }, OnboardSnapshot.WorkOf(backup).Made.Select(Path.GetFileName).Order(StringComparer.Ordinal));
        var (restored, left) = OnboardSnapshot.Undo(backup, MoveAway);

        Assert.Empty(left);
        Assert.Equal(3, restored);
        Assert.Equal(("before", "my skill", "v1"), (File.ReadAllText(Cfg), File.ReadAllText(Path.Combine(skills, "mine", "SKILL.md")), File.ReadAllText(Path.Combine(apps, "board", "web", "view.js"))));
        Assert.False(Path.Exists(Path.Combine(skills, "weekly")) || Path.Exists(Path.Combine(apps, "clock")) || File.Exists(Path.Combine(Ctx, "MEMORY.md")));
        Assert.True(File.Exists(Path.Combine(skills, "later", "SKILL.md")) && File.Exists(Path.Combine(apps, "board", "state.json")));
        // Nothing is lost, and the next undo goes one session further back.
        var aside = Assert.Single(Directory.GetDirectories(BackupRoot, ".onboard-undone-*"));
        Assert.Equal("after", File.ReadAllText(Path.Combine(aside, "taken", "0-Config.json")));
        Assert.Contains(Directory.GetFiles(Path.Combine(aside, "taken"), "*", SearchOption.AllDirectories), f => File.ReadAllText(f) == "made");
        Assert.Null(OnboardSnapshot.Latest(BackupRoot));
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
        Write(Cfg, "old");
        var backup = OnboardSnapshot.Take(OnboardSnapshot.Files(Cfg, Swarm, Ctx), BackupRoot, DateTime.UtcNow)!;
        File.Delete(Path.Combine(backup, "folders.json"));
        Write(Cfg, "new");
        Write(Path.Combine(Ctx, "MEMORY.md"), "x");
        Assert.Equal(1, OnboardSnapshot.Undo(backup, (_, _) => throw new InvalidOperationException()).Restored);
        Assert.Equal("old", File.ReadAllText(Cfg));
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
