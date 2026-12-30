using System.Collections.Concurrent;
using System.Diagnostics;
using MuxSwarm.Engine.Speech;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// <c>/speech local</c> without hand-editing the config: first-run setup (optional read-only scan -> recommended tier ->
/// narrator -> save), <c>/speech local|realtime|setup</c>, and the speech server Mux runs: one copy per machine, reused by
/// every Mux process (early exit when it already answers; a lock serializes starting it).
/// </summary>
[Collection("ConsoleState")]
public sealed class SpeechSetupTests : IDisposable
{
    private readonly Func<CancellationToken, Task<SpeechHardware>> _scan = SpeechSetup.Scan;
    private readonly Action<SpeechConfig> _save = SpeechCommand.SaveSpeech;
    private readonly Func<IReadOnlyList<string>, TimeSpan, CancellationToken, Task<(int, string)>> _docker = SpeechServer.Docker;
    private readonly Func<Uri, CancellationToken, Task<bool>> _up = SpeechServer.IsUp;
    private readonly Func<Uri, CancellationToken, Task<IReadOnlyList<string>>> _models = SpeechServer.Models;
    private readonly Func<Uri, string, CancellationToken, Task> _download = SpeechServer.Download;
    private readonly Func<int, string> _lock = SpeechServer.LockPath;
    private readonly TimeSpan _timeout = SpeechServer.StartTimeout;
    private readonly string _dir = Directory.CreateTempSubdirectory("mux-speech-setup").FullName;

    public SpeechSetupTests() => SpeechServer.LockPath = port => Path.Combine(_dir, $"speaches-{port}.lock");

    public void Dispose()
    {
        SpeechSetup.Scan = _scan; SpeechCommand.SaveSpeech = _save; SpeechServer.Docker = _docker; SpeechServer.IsUp = _up;
        SpeechServer.Models = _models; SpeechServer.Download = _download; SpeechServer.LockPath = _lock; SpeechServer.StartTimeout = _timeout;
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class Script(params object[] answers) : ISpeechSetupPrompts
    {
        private readonly Queue<object> _a = new(answers);
        public List<string> Asked { get; } = [];
        public List<IReadOnlyList<string>> Options { get; } = [];
        public bool Confirm(string q, bool d) { Asked.Add(q); return (bool)_a.Dequeue(); }
        public string Select(string q, IReadOnlyList<string> o)
        {
            Asked.Add(q); Options.Add(o);
            var a = _a.Dequeue();
            return a is int i ? o[i] : o.First(x => x.StartsWith((string)a, StringComparison.Ordinal));
        }
        public string Ask(string q, string? d) { Asked.Add(q); var a = (string)_a.Dequeue(); return a.Length == 0 ? d ?? "" : a; }
    }

    private static SpeechHardware Gpu(int total, int free, bool docker = true) => new()
    { Gpu = "RTX Test", VramTotalMb = total, VramFreeMb = free, RamMb = 32768, Cores = 16, DockerInstalled = docker, DockerRunning = docker };

    // ───────────── recommendation ─────────────

    [Fact]
    public void Recommend_PicksTierFromHardware()
    {
        Assert.Equal("gpu", SpeechSetup.Recommend(Gpu(16384, 8000)).Tier);
        Assert.Equal("speaches-cuda", SpeechSetup.Recommend(Gpu(16384, 8000)).Server);
        // A big GPU that is already full (e.g. a local LLM loaded) runs speech on the CPU.
        var full = SpeechSetup.Recommend(Gpu(16384, 500));
        Assert.Equal("cpu", full.Tier);
        Assert.Contains("only 0.5 GB free", full.Reason);
        Assert.Equal("cpu", SpeechSetup.Recommend(new SpeechHardware { RamMb = 16384, Cores = 8, DockerInstalled = true }).Tier);
        Assert.Equal("realtime", SpeechSetup.Recommend(Gpu(16384, 8000, docker: false)).Tier);
        Assert.Equal("realtime", SpeechSetup.Recommend(new SpeechHardware { RamMb = 4096, Cores = 2, DockerInstalled = true }).Tier);
    }

    [Fact]
    public void Recommend_PrefersASpeechServerAlreadyRunning()
    {
        var hw = Gpu(16384, 8000) with
        {
            Servers = [("http://127.0.0.1:9100/v1", ["chat-local"]), ("http://127.0.0.1:8000/v1", ["Systran/faster-whisper-small", "speaches-ai/Kokoro-82M-v1.0-ONNX"])],
        };
        var r = SpeechSetup.Recommend(hw);
        Assert.Equal("existing", r.Tier);
        Assert.Equal("http://127.0.0.1:8000/v1", r.SttEndpoint);
        Assert.Equal("Systran/faster-whisper-small", r.SttModel);
        Assert.Equal("speaches-ai/Kokoro-82M-v1.0-ONNX", r.TtsModel);
        Assert.False(SpeechServer.IsManaged(r.Server));   // someone else's server: Mux does not manage it
    }

    [Theory]
    [InlineData("NVIDIA Test GPU, 12288, 410", "NVIDIA Test GPU", 12288, 410)]
    [InlineData("", null, 0, 0)]
    [InlineData(null, null, 0, 0)]
    public void ParseNvidiaSmi_ReadsNameAndMemory(string? line, string? name, int total, int free) =>
        Assert.Equal((name, total, free), SpeechSetup.ParseNvidiaSmi(line));

    // ───────────── setup flow ─────────────

    [Fact]
    public async Task Setup_ScanAccept_WritesAManagedCpuStack_AndKeepsOtherKeys()
    {
        SpeechSetup.Scan = _ => Task.FromResult(Gpu(16384, 500) with { Servers = [("http://127.0.0.1:9100/v1", ["chat-local"])] });
        var ui = new Script(true, "Recommended: ", 0, true);   // scan yes, accept, current model, save yes
        var current = new SpeechConfig { Duplex = false, BlockedCommands = ["/clear"], Model = "gpt-realtime-2.1" };
        var saved = await SpeechSetup.RunAsync(current, "claude-test", ui, _ => { }, CancellationToken.None);

        Assert.NotNull(saved);
        Assert.Equal("local", saved!.Backend);
        Assert.Equal("speaches-cpu", saved.Local.Server);
        Assert.Equal($"http://127.0.0.1:{SpeechServer.DefaultPort}/v1", saved.Local.SttEndpoint);
        Assert.Equal(SpeechSetup.CpuSttModel, saved.Local.SttModel);
        Assert.Equal(SpeechSetup.TtsModel, saved.Local.TtsModel);
        Assert.Equal("en", saved.Local.Language);
        Assert.Equal("", saved.Local.NarratorModel);                   // current model
        Assert.Equal(false, saved.Duplex);                                    // the user's other speech keys survive
        Assert.Equal(["/clear"], saved.BlockedCommands);
        Assert.Equal("", current.Local.SttEndpoint);                   // the live config is not touched until saved
        Assert.Contains("Your current model (claude-test)", ui.Options[1][0]);
        Assert.Contains(ui.Options[1], o => o.Contains("chat-local"));  // a local chat server is offered as narrator
        Assert.DoesNotContain(ui.Options[0], o => o.StartsWith("Run a CPU", StringComparison.Ordinal)); // no duplicate of the recommendation
    }

    [Fact]
    public async Task Setup_NoScan_OwnServers_AndALocalNarrator()
    {
        SpeechSetup.Scan = _ => throw new InvalidOperationException("must not scan without consent");
        var ui = new Script(false, "Use my own", "http://box:9000/v1", "whisper-x", "", "piper-y", "amy",
            "Another", "http://127.0.0.1:9100/v1", "chat-local", true);
        var saved = await SpeechSetup.RunAsync(new SpeechConfig(), null, ui, _ => { }, CancellationToken.None);

        Assert.Equal("local", saved!.Backend);
        Assert.Equal("", saved.Local.Server);                          // the user's servers: Mux never starts anything
        Assert.Equal("http://box:9000/v1", saved.Local.SttEndpoint);
        Assert.Equal("http://box:9000/v1", saved.Local.TtsEndpoint);   // defaults to the STT server
        Assert.Equal(("whisper-x", "piper-y", "amy"), (saved.Local.SttModel, saved.Local.TtsModel, saved.Local.TtsVoice));
        Assert.Equal(("http://127.0.0.1:9100/v1", "chat-local"), (saved.Local.NarratorEndpoint, saved.Local.NarratorModel));
    }

    [Fact]
    public async Task Setup_CancelOrDeclineSave_ReturnsNull_AndRealtimeChoiceSwitchesBackend()
    {
        Assert.Null(await SpeechSetup.RunAsync(new SpeechConfig(), null, new Script(false, SpeechSetup.Cancel), _ => { }, CancellationToken.None));
        Assert.Null(await SpeechSetup.RunAsync(new SpeechConfig(), null, new Script(false, "Run a CPU", 0, false), _ => { }, CancellationToken.None));
        var rt = await SpeechSetup.RunAsync(new SpeechConfig { Backend = "local" }, null, new Script(false, "Use realtime"), _ => { }, CancellationToken.None);
        Assert.Equal("realtime", rt!.Backend);
    }

    // ───────────── /speech local | realtime | setup ─────────────

    [Fact]
    public void LocalWithoutConfig_RunsSetup_SavesIt_AndStartsLocal()
    {
        SpeechSetup.Scan = _ => Task.FromResult(Gpu(16384, 8000));
        SpeechConfig? saved = null;
        SpeechCommand.SaveSpeech = s => saved = s;
        var start = SpeechCommand.ResolveStart(SpeechCommand.Action.Local, new SpeechConfig(), new Script(true, "Recommended: ", 0, true), _ => { });

        Assert.NotNull(saved);
        Assert.Equal("speaches-cuda", saved!.Local.Server);
        Assert.Equal("local", start!.Backend);
        Assert.Equal(SpeechSetup.GpuSttModel, start.Local.SttModel);
    }

    [Fact]
    public void SetupSwitchingTheManagedServer_RemovesTheRunningContainer()
    {
        // GPU -> CPU while the CUDA container still runs (and answers health): it must go, or the switch does nothing.
        var docker = new List<string>();
        SpeechServer.Docker = (a, _, _) => { docker.Add(string.Join(' ', a)); return Task.FromResult((0, "")); };
        SpeechSetup.Scan = _ => Task.FromResult(new SpeechHardware { RamMb = 16384, Cores = 8, DockerInstalled = true });
        SpeechCommand.SaveSpeech = _ => { };
        var gpuCfg = new SpeechConfig { Backend = "local", Local = Managed(SpeechServer.DefaultPort) };
        gpuCfg.Local.Server = "speaches-cuda";
        SpeechCommand.ResolveStart(SpeechCommand.Action.Setup, gpuCfg, new Script(true, "Recommended: ", 0, true, false), _ => { });
        Assert.Contains($"rm --force {SpeechServer.ContainerName}", docker);

        docker.Clear();   // same server again (e.g. only the narrator changed): the container stays
        var cpuCfg = new SpeechConfig { Backend = "local", Local = Managed(SpeechServer.DefaultPort) };
        SpeechCommand.ResolveStart(SpeechCommand.Action.Setup, cpuCfg, new Script(true, "Recommended: ", 0, true, false), _ => { });
        Assert.DoesNotContain(docker, d => d.StartsWith("rm", StringComparison.Ordinal));
    }

    [Fact]
    public void LocalWithConfig_SkipsSetup_RealtimeOverridesForThisSessionOnly()
    {
        SpeechCommand.SaveSpeech = _ => throw new InvalidOperationException("no setup, nothing to save");
        var cfg = new SpeechConfig { Backend = "realtime", Local = new LocalSpeechConfig { SttEndpoint = "http://a/v1", TtsEndpoint = "http://a/v1" } };
        var ui = new Script();   // any question throws: no setup may run
        Assert.Equal("local", SpeechCommand.ResolveStart(SpeechCommand.Action.Local, cfg, ui, _ => { })!.Backend);
        Assert.Equal("realtime", cfg.Backend);   // the saved backend is unchanged
        cfg.Backend = "local";
        Assert.Equal("realtime", SpeechCommand.ResolveStart(SpeechCommand.Action.Realtime, cfg, ui, _ => { })!.Backend);
        Assert.Equal("local", SpeechCommand.ResolveStart(SpeechCommand.Action.Live, cfg, ui, _ => { })!.Backend);
    }

    [Fact]
    public void Setup_SavesThenAsksToStart()
    {
        int saves = 0;
        SpeechCommand.SaveSpeech = _ => saves++;
        Assert.Null(SpeechCommand.ResolveStart(SpeechCommand.Action.Setup, new SpeechConfig(), new Script(false, "Run a CPU", 0, true, false), _ => { }));
        Assert.Equal(1, saves);
        Assert.Null(SpeechCommand.ResolveStart(SpeechCommand.Action.Local, new SpeechConfig(), new Script(false, SpeechSetup.Cancel), _ => { }));
        Assert.Equal(1, saves);   // cancelled setup saves nothing and starts nothing
    }

    // ───────────── the managed server: one copy per machine ─────────────

    private static LocalSpeechConfig Managed(int port) => new()
    {
        Server = "speaches-cpu", SttEndpoint = $"http://127.0.0.1:{port}/v1", TtsEndpoint = $"http://127.0.0.1:{port}/v1",
        SttModel = SpeechSetup.CpuSttModel, TtsModel = SpeechSetup.TtsModel,
    };

    [Fact]
    public async Task Ensure_AlreadyRunning_EarlyExit_NoDocker()
    {
        var docker = new ConcurrentQueue<string>();
        SpeechServer.Docker = (a, _, _) => { docker.Enqueue(string.Join(' ', a)); return Task.FromResult((0, "")); };
        SpeechServer.IsUp = (_, _) => Task.FromResult(true);
        SpeechServer.Models = (_, _) => Task.FromResult<IReadOnlyList<string>>([SpeechSetup.CpuSttModel, SpeechSetup.TtsModel]);
        SpeechServer.Download = (_, _, _) => throw new InvalidOperationException("nothing to download");

        await SpeechServer.EnsureAsync(Managed(18010), _ => { }, CancellationToken.None);
        Assert.Empty(docker);
        Assert.False(File.Exists(SpeechServer.LockPath(18010)));   // the fast path never even takes the lock
    }

    [Fact]
    public async Task Ensure_ConcurrentCallers_StartTheContainerOnce()
    {
        int runs = 0; bool up = false;
        SpeechServer.Docker = (a, _, _) =>
        {
            if (a[0] == "inspect") return Task.FromResult((1, "No such object"));
            if (a[0] == "run") { Interlocked.Increment(ref runs); Thread.Sleep(200); up = true; }
            return Task.FromResult((0, ""));
        };
        SpeechServer.IsUp = (_, _) => Task.FromResult(Volatile.Read(ref up));
        SpeechServer.Models = (_, _) => Task.FromResult<IReadOnlyList<string>>([SpeechSetup.CpuSttModel, SpeechSetup.TtsModel]);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => SpeechServer.EnsureAsync(Managed(18011), _ => { }, CancellationToken.None))));
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task Ensure_StoppedContainer_IsStarted_NotRecreated_AndMissingModelsDownloaded()
    {
        var docker = new List<string>(); bool up = false; var downloaded = new List<string>();
        SpeechServer.Docker = (a, _, _) =>
        {
            docker.Add(a[0]);
            if (a[0] == "start") up = true;
            return Task.FromResult((0, a[0] == "inspect" ? SpeechServer.Image("speaches-cpu")! : ""));
        };
        SpeechServer.IsUp = (_, _) => Task.FromResult(up);
        SpeechServer.Models = (_, _) => Task.FromResult<IReadOnlyList<string>>([SpeechSetup.TtsModel]);
        SpeechServer.Download = (_, m, _) => { downloaded.Add(m); return Task.CompletedTask; };

        await SpeechServer.EnsureAsync(Managed(18012), _ => { }, CancellationToken.None);
        Assert.Equal(["info", "inspect", "start"], docker);
        Assert.Equal([SpeechSetup.CpuSttModel], downloaded);
    }

    [Fact]
    public async Task Ensure_ContainerWithAnotherImage_IsReplaced()
    {
        // The setup switched GPU -> CPU: the old CUDA container must not be started again.
        var docker = new List<string>(); bool up = false;
        SpeechServer.Docker = (a, _, _) =>
        {
            docker.Add(a[0]);
            if (a[0] == "run") up = true;
            return Task.FromResult((0, a[0] == "inspect" ? SpeechServer.Image("speaches-cuda")! : ""));
        };
        SpeechServer.IsUp = (_, _) => Task.FromResult(up);
        SpeechServer.Models = (_, _) => Task.FromResult<IReadOnlyList<string>>([SpeechSetup.CpuSttModel, SpeechSetup.TtsModel]);

        await SpeechServer.EnsureAsync(Managed(18014), _ => { }, CancellationToken.None);
        Assert.Equal(["info", "inspect", "rm", "run"], docker);
    }

    [Fact]
    public async Task Ensure_FailedRun_LeavesNoContainerBehind()
    {
        var docker = new List<string>();
        SpeechServer.Docker = (a, _, _) =>
        {
            docker.Add(a[0]);
            return Task.FromResult(a[0] switch { "inspect" => (1, "No such object"), "run" => (125, "could not select device driver \"\" with capabilities: [[gpu]]"), _ => (0, "") });
        };
        SpeechServer.IsUp = (_, _) => Task.FromResult(false);
        var gpuCfg = Managed(18015); gpuCfg.Server = "speaches-cuda";
        var ex = await Assert.ThrowsAsync<RealtimeConnectException>(() => SpeechServer.EnsureAsync(gpuCfg, _ => { }, CancellationToken.None));
        Assert.Contains("pick the CPU server", ex.Message);
        Assert.Equal(["info", "inspect", "run", "rm"], docker);
    }

    [Fact]
    public void Recommend_SkipsMuxsOwnManagedServer_SoARerunStaysManaged()
    {
        var own = $"http://127.0.0.1:{SpeechServer.DefaultPort}/v1";
        var r = SpeechSetup.Recommend(new SpeechHardware { RamMb = 16384, Cores = 8, DockerInstalled = true,
            Servers = [(own, [SpeechSetup.CpuSttModel, SpeechSetup.TtsModel])] });
        Assert.Equal("cpu", r.Tier);
        Assert.True(SpeechServer.IsManaged(r.Server));
    }

    [Theory]
    [InlineData(127, "docker: not recognized", "Docker is not installed")]
    [InlineData(1, "Cannot connect to the Docker daemon", "Docker is not running")]
    public async Task Ensure_NoDocker_SaysWhatToDo(int code, string output, string expected)
    {
        SpeechServer.Docker = (a, _, _) => Task.FromResult(a[0] == "info" ? (code, output) : (0, ""));
        SpeechServer.IsUp = (_, _) => Task.FromResult(false);
        var ex = await Assert.ThrowsAsync<RealtimeConnectException>(() => SpeechServer.EnsureAsync(Managed(18013), _ => { }, CancellationToken.None));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public async Task Ensure_RegistryDenied_PointsAtStaleLogin()
    {
        SpeechServer.Docker = (a, _, _) => Task.FromResult(a[0] switch
        {
            "inspect" => (1, "No such object"),
            "run" => (125, "docker: Error response from daemon: error from registry: denied"),
            _ => (0, ""),
        });
        SpeechServer.IsUp = (_, _) => Task.FromResult(false);
        var ex = await Assert.ThrowsAsync<RealtimeConnectException>(() => SpeechServer.EnsureAsync(Managed(18014), _ => { }, CancellationToken.None));
        Assert.Contains("docker logout ghcr.io", ex.Message);
    }

    [Fact]
    public async Task Lock_IsExclusiveAcrossProcesses()
    {
        // A second PROCESS holding the lock file (as another Mux would) must block this one until it lets go.
        var path = SpeechServer.LockPath(18015);
        File.WriteAllText(path, "");
        var holder = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "powershell" : "python3")
        {
            ArgumentList =
            {
                OperatingSystem.IsWindows() ? "-NoProfile" : "-c",
                OperatingSystem.IsWindows()
                    ? $"$f=[IO.File]::Open('{path}','Open','ReadWrite','None'); 'held'; Start-Sleep -Milliseconds 1500; $f.Close()"
                    : $"import fcntl,time,sys\nf=open('{path}','r+')\nfcntl.flock(f,fcntl.LOCK_EX)\nprint('held',flush=True)\ntime.sleep(1.5)",
            },
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, CreateNoWindow = true,
        })!;
        holder.StandardInput.Close();
        Assert.Equal("held", (await holder.StandardOutput.ReadLineAsync())?.Trim());
        var sw = Stopwatch.StartNew();
        using (await SpeechServer.AcquireLockAsync(path, TimeSpan.FromSeconds(10), CancellationToken.None))
            Assert.True(sw.ElapsedMilliseconds > 500, $"took the lock after {sw.ElapsedMilliseconds} ms while another process held it");
        await holder.WaitForExitAsync();
    }

    [Fact]
    public void Image_OnlyForServersMuxRuns()
    {
        Assert.EndsWith("-cpu", SpeechServer.Image("speaches-cpu"));
        Assert.EndsWith("-cuda", SpeechServer.Image("SPEACHES-CUDA"));
        Assert.Null(SpeechServer.Image(""));
        Assert.Null(SpeechServer.Image("my-own"));
        Assert.Equal(new Uri("http://127.0.0.1:8010"), SpeechServer.Root("http://127.0.0.1:8010/v1"));
    }
}
