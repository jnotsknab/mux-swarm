using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Acp;
using MuxSwarm.Engine.Memory;
using MuxSwarm.Engine.NativeTools;
using MuxSwarm.Engine.Proxy;
using MuxSwarm.Engine.Teams;
using MuxSwarm.Engine.Tui;
using MuxSwarm.State;
using OpenAI;
using static MuxSwarm.Setup.Setup;

namespace MuxSwarm;

internal class App
{
    /// <summary>Product version string surfaced by <c>--version</c>, the splash, <c>/api/health</c> and the updater.
    /// A const so it can be read before <see cref="App"/> (and its config-loading static state) is touched.</summary>
    public const string Version = "0.16.0-nightly.20261231";
    /// <summary>Local debug/build tag shown next to the version on the splash. Empty string = release (no tag rendered). Bump per local test build.</summary>
    public static readonly string DebugTag = "";
    
    private static readonly string BaseDir = PlatformContext.BaseDirectory;
    public static readonly string ConfigPath = PlatformContext.ConfigPath;
    
    private static bool _showToolCallResults;
    public static IList<McpClientTool>? McpTools;
    private static string? _cliModelOverride;
    private static bool _watchDogEnabled;
    private static bool _verboseToggle;
    /// <summary>
    /// True when verbose diagnostic output is enabled, via the <c>/verbose</c> command,
    /// the <c>--verbose</c> flag, an attached debugger, or the <c>MUXSWARM_VERBOSE=1</c>
    /// environment variable. Gates non-essential init/orchestration console chatter.
    /// </summary>
    internal static bool VerboseInit => _verboseToggle || Debugger.IsAttached || string.Equals(Environment.GetEnvironmentVariable("MUXSWARM_VERBOSE"), "1", StringComparison.OrdinalIgnoreCase);
    // Non-strict by default (v0.14.1): a single failing MCP server degrades gracefully instead of
    // killing the runtime; the process exits only when EVERY enabled server fails. Opt back into
    // strict with MUXSWARM_MCP_STRICT=1 or --mcp-strict.
    private static bool _mcpStrictMode = string.Equals(Environment.GetEnvironmentVariable("MUXSWARM_MCP_STRICT"), "1", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Bounded per-server tail of MCP child-process stderr (last 20 lines each). Stdio servers
    /// spew startup noise (package resolution, deprecation warnings, tracebacks) on stderr; it is
    /// captured here for diagnostics (/fix, telemetry logs) instead of scrolling the console.
    /// </summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentQueue<string>> McpStderrTails = new();

    /// <summary>Names of enabled MCP servers that failed to connect this run (degraded, non-strict).</summary>
    public static readonly System.Collections.Concurrent.ConcurrentBag<string> McpDegradedServers = new();

    private static void CaptureMcpStderr(string server, string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        var tail = McpStderrTails.GetOrAdd(server, _ => new System.Collections.Concurrent.ConcurrentQueue<string>());
        tail.Enqueue(line.Length > 500 ? line[..500] : line);
        while (tail.Count > 20 && tail.TryDequeue(out _)) { }
    }
    private static CancellationTokenSource _cts = new();
    private static readonly Lock CtsLock = new();
    public static int ServePort;

    /// <summary>Listen address from <c>--bind</c> for this process only (never saved to config); null = use <c>serveAddress</c>.</summary>
    internal static string? ServeBindOverride;

    /// <summary>The address <c>--serve</c> (and the telemetry dashboard) binds: <c>--bind</c> when given, else config <c>serveAddress</c>.</summary>
    internal static string ServeBindAddress =>
        string.IsNullOrWhiteSpace(ServeBindOverride) ? Config?.ServeAddress ?? "127.0.0.1" : ServeBindOverride;

    public static DaemonRunner? DaemonRunner;

    /// <summary>True from startup (when saved schedules will run in this process) until
    /// <see cref="DaemonRunner"/> is created, so <c>/api/health</c> reports <c>daemon: "starting"</c>
    /// during the boot window instead of <c>"off"</c>.</summary>
    public static volatile bool DaemonPending;

    public static readonly Dictionary<string, McpClient> McpClients = new();

    /// <summary>Why a tool server did not connect the last time it was tried (the error only, never its output).</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> McpErrors = new();
    public static AppConfig Config = new();
    public static SwarmConfig? SwarmConfig = new();
    public static ProviderConfig? ActiveProvider;
    public static int MaxDegreeParallelism = 4;
    
    protected static bool ContinuousExec;
    protected static int MinContDelay = 300;
    protected static bool ShouldPlan = false;
    // /ultra: composite deep-reasoning toggle (plan + max reasoning + ultra steering).
    // Public so orchestrators and /api/status can read it without threading a new param.
    public static bool UltraMode = false;
    private static bool _ultraPriorPlan = false;
    private static bool _ultraPriorParaSub = false;
    private static bool _ultraPriorSplit = false;
    // v0.12.0 M6 Giga mode: a superset of /ultra that also grants dynamic orchestration tools
    // (spawn_team / run_team / write_workflow / run_workflow). Public so orchestrators + /api can read it.
    public static bool GigaMode = false;
    // --mini: start in mini mode for this run (config "minimal" persists it; see MiniMode).
    private static bool _cliMini;
    private static bool _gigaPriorPlan = false;
    private static bool _gigaPriorParaSub = false;
    private static bool _gigaPriorUltra = false;
    private static bool _gigaPriorSplit = false;

    // Interactive render-mode preference from the CLI (--classic / --tui). Null = use
    // console.renderMode config (default "auto"). Never affects stdio/serve output.
    private static string? _cliRenderModeOverride = null;
    /// <summary>Read-only view of plan mode for the serve layer (/api/status).</summary>
    public static bool PlanMode => ShouldPlan;
    public static bool ParallelSubAgentsMode => AllowParallelSubAgents;
    public static bool SubAgentsMode => AllowSubagents;
    
    //Refers to single agent mode only for ephemeral sub-tasks, swarm and parallel swarm modes utilize multiple agents by default. 
    protected static bool AllowSubagents = false;
    protected static bool AllowParallelSubAgents = false;

    /// <summary>
    /// /split: arms OPTIONAL lead-context sharing on the delegation tools. When armed, the
    /// delegation tools advertise an inheritLeadContext parameter the lead (or the user, by
    /// asking) can set per delegation to seed sub-agents with the lead's current window as a
    /// delimited block. Never forced - default parameter value stays false, so an armed session
    /// with a lead that never opts in behaves identically. Session-scoped, off by default;
    /// ultra and giga arm it automatically (restored to the prior state on toggle-off).
    /// </summary>
    public static bool SplitContextShare = false;
    
    // Background MCP server initialization; awaited lazily before first tool use.
    protected static Task<bool>? McpInitTask;
    private static int _mcpReadyGate;

    private static CancellationTokenSource GetOrResetCts()
    {
        lock (CtsLock)
        {
            if (_cts.IsCancellationRequested)
            {
                _cts.Dispose();
                _cts = new CancellationTokenSource();
            }
            return _cts;
        }
    }

    /// <summary>
    /// Drive a detachable interactive session until it either PARKS (the user typed /detach inside
    /// it) or FINISHES (quit/completed/error). The session's ChatAgentAsync runs as
    /// <c>handle.ChatTask</c>; we race it against the handle's detach signal so the menu reclaims
    /// the single console reader the instant the frame parks - the frame stays alive (its whole
    /// closure preserved) awaiting a later /attach. Returns true when the session is DONE (already
    /// removed from the registry), false when it merely parked and remains attachable. Single
    /// console reader at all times: this method only returns once the parked frame has stopped
    /// reading (it is blocked on the attach gate) or the task has completed.
    /// </summary>
    private static async Task<bool> PumpSessionAsync(InteractiveSession handle)
    {
        var winner = await Task.WhenAny(handle.ChatTask!, handle.WaitForDetachAsync());
        if (winner == handle.ChatTask)
        {
            try { await handle.ChatTask!; }
            catch (OperationCanceledException) { /* quit/cancel is a normal session end */ }
            InteractiveSessionRegistry.Remove(handle);
            return true;
        }
        // Parked: the frame is blocked on its attach gate; the menu owns the console again.
        return false;
    }

    /// <summary>True once the background MCP connect phase has finished (or none was started).</summary>
    internal static bool McpReady => McpInitTask is not { IsCompleted: false };

    /// <summary>Wait for the background MCP connect phase, whatever came of it.</summary>
    internal static async Task McpSettledAsync()
    {
        if (McpInitTask is { } task) try { await task; } catch { /* reported where the tools are needed */ }
    }

    /// <summary>Strict MCP mode: every enabled server must connect, so sessions wait for MCP before they open.</summary>
    internal static bool McpStrictMode => _mcpStrictMode;

    // Awaits the background MCP init (idempotent). On total connection failure,
    // reports the error and exits — preserving the original strict/non-strict
    // semantics, just deferred from startup to first tool use.
    internal static async Task EnsureMcpReadyAsync()
    {
        var task = McpInitTask;
        if (task == null)
            return;

        bool ok = await task;

        // Only evaluate the failure/exit path once.
        if (Interlocked.Exchange(ref _mcpReadyGate, 1) != 0)
            return;

        if (!ok)
        {
            MuxConsole.WriteError(_mcpStrictMode
                ? "Failed to connect to all enabled MCP servers (strict mode). Exiting."
                : "Failed to connect to any MCP servers. Exiting.");

            OtelLogger.Error(_mcpStrictMode
                ? "Failed to connect to all enabled MCP servers (strict mode). Exiting."
                : "Failed to connect to any MCP servers. Exiting.");

            Environment.Exit(1);
        }

        OtelLogger.Info(_mcpStrictMode
            ? "Established connection to all enabled MCP servers."
            : "Established connection to at least one MCP server.");
    }

    // A registration that nothing refers to is collected, and its handler goes with it. The web server's own handler then
    // keeps the process alive, so a service manager waits for its timeout and kills it.
    private static System.Runtime.InteropServices.PosixSignalRegistration? _sigterm;

    public App()
    {
        _ = ProcessCleanup.Instance;

        //Ensure processes mux spawns are killed
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = false;
            MuxConsole.WriteInfo("Exiting...");
            HookWorker.Stop();
            ProcessCleanup.Instance.Shutdown();
            Environment.Exit(130);
        };
        
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            HookWorker.Stop();
            Engine.Extensions.ExtensionHost.StopAll();
            Engine.Lsp.LspManager.Reset();
            DaemonRunner?.DisposeAsync();
            OtelTracer.Shutdown();
            OtelMetrics.Shutdown();
            Engine.Telemetry.TraceStore.Shutdown();
        };
        
        _sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(
            System.Runtime.InteropServices.PosixSignal.SIGTERM, _ =>
            {
                Process.GetCurrentProcess().Kill();
            });
        
        var hbPath = Path.Combine(BaseDir, "watchdog.heartbeat");
        if (File.Exists(hbPath))
            File.WriteAllText(hbPath, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());

        Config = LoadConfig(ConfigPath);
        foreach (var warning in Engine.Tui.KeyBinds.Load()) MuxConsole.WriteWarning(warning);

        // Activate the configured theme BEFORE the splash renders. WriteSplashScreen resolves its
        // C.* color roles (Banner/Accent/Muted/...) against Theme.Active at emit time; the inline
        // splash is printed here synchronously, so if the theme is still Default the splash ignores
        // console.theme. (The frame splash is deferred via FrameSplashFactory and already resolved
        // post-theme.) Re-asserted later alongside the other render config (idempotent).
        LoadExtensions(announce: false);

        // Frame engine: hold the primary-screen splash; the frame paints it in place (else it shows twice, moved).
        MuxConsole.DeferSplashToFrame = !MuxConsole.StdioMode && Config.SetupCompleted && Config.Console.DockedFooter
            && string.Equals(Config.Console.RenderEngine, "frame", StringComparison.OrdinalIgnoreCase);
        MuxConsole.WriteSplashScreen(version: Version, debugTag: DebugTag);

        if (!Config.SetupCompleted)
        {
            MuxConsole.WriteWarning("Setup has not been completed yet. Let's get you configured...");

            if (!RunSetup())
            {
                MuxConsole.WriteError("Setup failed or was aborted. Exiting.");
                Environment.Exit(1);
            }

            Config = LoadConfig(ConfigPath);
        }
        
        Activity? startupSpan = null;

        // Routine startup notices (provider, skills, telemetry ...) go to the startup log (/logs) instead of
        // the screen; warnings and errors still print. MUXSWARM_VERBOSE=1 keeps the old output.
        MuxConsole.QuietStartup = !MuxConsole.StdioMode && !VerboseInit;
        
        // In-proc OTel ingestion for the telemetry dashboard (metrics/traces/logs tabs).
        // Always on, independent of the OTLP exporter gate; bounded memory.
        Engine.Telemetry.OtelIngest.Start();
        
        if (OtelTracer.TryInit())
        {
            OtelMetrics.TryInit();
            startupSpan = OtelTracer.GetSource().StartActivity("runtime_startup");
            MuxConsole.WriteSuccess($"Telemetry is enabled, endpoint: {Config.Telemetry.Endpoint}");
        }
        
        //Shouldnt be null
        SwarmConfig = LoadSwarm();

        //Load and populate exec limits from swarm cfg
        FetchSetExecLimits();
        var limits = ExecutionLimits.Current;
        
        OtelLogger.Info($"Agent Configuration Limits - Activity Timeout Seconds: {limits.ActivityTimeoutSeconds}, Compaction Char Budget: {limits.CompactionCharBudget}, " +
                        $"Max Chars Per Compacted Msg: {limits.CompactionMaxMessageChars}, Cross Agent Context Budget: {limits.CrossAgentContextBudget}, " +
                        $"Max Orchestrator Iterations: {limits.MaxOrchestratorIterations}, Max Stuck Count: {limits.MaxStuckCount}, " +
                        $"Max Sub-Agent Iterations: {limits.MaxSubAgentIterations}, Max Sub-Task Retries{limits.MaxSubTaskRetries}, " +
                        $"Progress Entry Budget: {limits.ProgressEntryBudget}, Progress Log Total Budget: {limits.ProgressLogTotalBudget}");

        // Startup prune of spilled sub-agent delegation raw older than the retention window
        // (size-tiered context passing). Best-effort; never blocks startup.
        try { DelegationStore.PruneOldRetention(limits.DelegationRetentionDays); } catch { }

        InitLlmProvider();
        SkillLoader.LoadSkills();
        
        // Hooks load here; on interactive runs the "Proceed with hooks enabled?" prompt is deferred to
        // HookWorker.ConfirmPending() once the TUI is up (it then shows in the frame). MCP init still
        // overlaps everything and is awaited lazily via EnsureMcpReadyAsync() before the first tool use.
        HookWorker.Start(SwarmConfig?.Hooks ?? []);
        OtelLogger.Info("Hook Worker Started");

        // Outbound webhook sinks (Mux -> external). Inert unless swarm.json defines webhooks[].
        WebhookSink.Start(SwarmConfig?.Webhooks);

        // Kick off MCP server connections in the background so the user is
        // dropped into the interactive prompt immediately. Connection results
        // are awaited lazily via EnsureMcpReadyAsync() before the first tool use.
        //
        // Task.Run so the SYNCHRONOUS prelude of InitMcpServersAsync (config patching +
        // setting up ~14 subprocess connections before the first real await yields) runs on a
        // background thread too. Calling it directly stalled startup ~700ms before the kickoff
        // returned; this makes time-to-prompt effectively instant.
        McpInitTask = Task.Run(() => InitMcpServersAsync(Config));
        startupSpan?.Dispose();
    }

    public static IList<McpClientTool>? GetMcpTools() => McpTools;
    
    public async Task<int> Run(string[] args)
    {
        try
        {
            return await AppLoop(args);
        }
        catch (Exception ex)
        {
            MuxConsole.WriteError(ex.Message);
            return await Task.FromResult(ex.HResult);
        }
    }

    private async Task<int> AppLoop(string[] args)
    {
        // Prepend persisted startup args (config.startupArgs) before the real argv so the
        // user can boot straight into a mode/agent every run (e.g. "--agent CodeAgent --giga").
        // Real CLI flags come AFTER and therefore win on any single-valued override. Set via
        // /startargs. Machine transports (--stdio/--serve/--acp) ignore startup mode entry.
        // Capture argv for a possible in-process restart (POST /api/restart, post-update relaunch),
        // then apply any staged update binary + honor a predecessor-wait handshake from a relaunch.
        MuxSwarm.State.Relauncher.OriginalArgs = args;
        MuxSwarm.State.SelfUpdater.ApplyStagedBinaryIfPresent();
        args = MuxSwarm.State.Relauncher.WaitForPredecessorAndStrip(args);
        MuxSwarm.State.Relauncher.OriginalArgs = args;

        bool Typed(string flag) => args.Contains(flag, StringComparer.OrdinalIgnoreCase);
        bool daemonTyped = Typed("--daemon"), stdioTyped = Typed("--stdio") && !Typed("--serve");
        args = MergeStartupArgs(Config.StartupArgs, args);
        var parsed = ParseArgs(args);
        MiniMode.Enabled = _cliMini || Config.Minimal;   // after ParseArgs: --mini is set there

        // Auto-allow the workspace: add the resolved workspace root (the launch dir / @-index root,
        // possibly set by --workspace above) to the native Filesystem tools' AllowedPaths so the
        // project you launched in is usable by the file tools without hand-editing config. Gated by
        // executionLimits.autoAllowWorkspace (default true); idempotent. Runs AFTER ParseArgs so a
        // --workspace override is the dir that gets allowed.
        MaybeAutoAllowWorkspace();

        // --update : do-and-exit self-update from the latest GitHub release.
        if (parsed.UpdateMode)
        {
            MuxConsole.EndQuietStartup();   // prints the held splash first
            var (staged, msg) = await MuxSwarm.State.SelfUpdater.RunAsync(line => MuxConsole.WriteInfo(line));
            MuxConsole.WriteInfo(msg);
            if (staged)
            {
                MuxConsole.WriteWarning("Mux-Swarm must restart to finish applying the update. Restarting...");
                MuxSwarm.State.Relauncher.RestartNow(() => MuxConsole.DisableDockedFooter());
            }
            return 0;
        }

        // --selftest [names] : run built-in end-to-end checks against this binary and exit (CI harness).
        if (parsed.SelfTestSelector is not null)
            return await SelfTest.RunAsync(parsed.SelfTestSelector);

        // Resolve the interactive render mode (G1/G10). CLI flag (--classic/--tui) wins over
        // console.renderMode config; default "auto" is capability-aware. No effect on the
        // stdio/serve path — MuxConsole.RenderMode reports Stdio whenever StdioMode is set.
        MuxConsole.ResolveRenderMode(_cliRenderModeOverride ?? Config.Console.RenderMode);
        Theme.Set(Theme.Find(Config.Console.Theme) ?? Theme.Default);
        MuxConsole.ToolOutputCompact = !string.Equals(Config.Console.ToolOutput, "full", StringComparison.OrdinalIgnoreCase);
        MuxConsole.DockedFooterEnabled = Config.Console.DockedFooter;
        MuxConsole.FrameEngineEnabled = string.Equals(Config.Console.RenderEngine, "frame", StringComparison.OrdinalIgnoreCase);
        MuxConsole.CollapseToolLines = Config.Console.CollapseToolLines;
        MuxConsole.DelegationSpacing = Config.Console.DelegationSpacing;
        MuxConsole.ScrollSpeedRows = Config.Console.ScrollSpeedRows;
        MuxConsole.CollapseSubAgents = Config.Console.CollapseSubAgents;
        MuxConsole.CollapseDaemonOutput = Config.Console.CollapseDaemon;
        MuxConsole.InputHighlight = Config.Console.InputHighlight;
        MuxConsole.ContentBackgrounds = Config.Console.ContentBackgrounds;
        MuxConsole.CardMarkdown = Config.Console.CardMarkdown;
        MuxConsole.CollapseDelegations = Config.Console.CollapseDelegations;
        MuxConsole.BracketedPaste = Config.Console.BracketedPaste;
        MuxConsole.MouseTracking = Config.Console.MouseTracking;
        MuxConsole.ShowReasoning = Config.ShowReasoning;

        // Item 5: startup char-cap check for BRAIN.md / MEMORY.md (interactive only). Startup is
        // warn-only by design - we never silently rewrite context files on boot. A configured
        // "force" mode still surfaces as a warning here; the actual force-rewrite happens on the
        // next mutation (e.g. a /tag MEMORY stub). Stdio/serve skip this entirely.
        if (!MuxConsole.StdioMode)
        {
            try
            {
                await ContextCap.CheckFileAsync(ContextCap.BrainFile);
                await ContextCap.CheckFileAsync(ContextCap.MemoryFile);
            }
            catch { /* cap check is best-effort */ }

            // Item 5: optional background prune pulse. Opt-in (contextLimits.prunePulseSeconds > 0
            // AND a file in "force" mode); first tick +30s, then every N seconds. Surfaces a status
            // line ONLY when a rewrite actually fires. Interactive only - never stdio/serve/acp.
            if (!parsed.AcpMode && parsed.ServePort <= 0 && ContextCap.ShouldPulse())
            {
                try
                {
                    var swarm = App.SwarmConfig;
                    string? pulseModel = swarm?.CompactionAgent?.Model;
                    if (string.IsNullOrWhiteSpace(pulseModel))
                    {
                        var models = Common.LoadAgentModels();
                        pulseModel = models.Values.FirstOrDefault();
                    }
                    if (!string.IsNullOrWhiteSpace(pulseModel))
                        ContextCap.StartPulse(modelId => CreateChatClient(modelId), pulseModel);
                }
                catch { /* pulse is best-effort */ }
            }
        }

        
        if (_watchDogEnabled && !ServeThreads.IsChild && !parsed.AcpMode)   // a thread or an ACP client's Mux is stopped on purpose; never restart it
            Common.StartExternalWatchdog(args: args, baseDir: BaseDir, cts: new CancellationTokenSource());
        
        // A serve thread never runs the daemon (even via startupArgs): triggers and bridges stay in the main process,
        // nor the telemetry dashboard (its fixed port belongs to the main process).
        if (ServeThreads.IsChild) parsed = parsed with { DaemonMode = false, TelemetryPort = null };
        // Saved schedules run in every terminal and server, never in a process another Mux or program started for one task.
        var childKind = DaemonHost.KindOfChild(ServeThreads.IsChild, Environment.GetEnvironmentVariable("MUX_JOB") == "1", parsed.AcpMode,
            !string.IsNullOrWhiteSpace(parsed.Goal), stdioTyped || MuxConsole.StdioMode && parsed.ServePort is not > 0, daemonTyped);
        DaemonHost.Follow(childKind);
        DaemonPending = childKind is null && Config.Daemon is { Enabled: true };
        if (parsed.ServePort > 0)
            await ServeMode.StartAsync((int)parsed.ServePort);

        EnsureFileTracker();

        if (parsed.TelemetryPort is int telemetryDashPort)
        {
            try { MuxConsole.WriteSuccess(await Engine.Telemetry.TelemetryServer.StartAsync(telemetryDashPort)); }
            catch (Exception ex) { MuxConsole.WriteError($"Telemetry dashboard failed to start: {ex.Message}"); }
        }

        if (parsed.AcpMode)
        {
            // ACP owns stdin (JSON-RPC line transport) and drives the single-agent REPL
            // headlessly. Start the cancel monitor PAUSED so session/cancel can abort a turn
            // without the monitor's background reader also consuming ACP's stdin.
            //
            // MCP init is NOT awaited here: it runs in the background (McpInitTask) and is
            // awaited lazily inside the session loop right before the first turn needs tools.
            // This lets the ACP handshake (initialize / session/new) respond in milliseconds
            // instead of blocking ~15s on MCP subprocess spawns.
            StdinCancelMonitor.Start(startPaused: true);
            DaemonPending = false;   // daemon never starts on this path; health must not stay "starting"
            return await RunAcpAsync();
        }

        if (MuxConsole.StdioMode)
            StdinCancelMonitor.Start();

        if (parsed.DockerExecOverride.HasValue)
        {
            Config.IsUsingDockerForExec = parsed.DockerExecOverride.Value;
            MuxConsole.WriteInfo($"Docker Exec set to: {Config.IsUsingDockerForExec}");
            OtelLogger.Info($"Docker Exec set to: {Config.IsUsingDockerForExec}");
            // Skills were loaded in the ctor with the pre-flag (default) value, so reload now that
            // --dockerexec has flipped it - otherwise the bundled-docker skill set (incl. the
            // docker-sandbox directive skill) is not active for this run.
            SkillLoader.LoadSkills();
        }

        if (_startupSandboxBackend is { } sbxBackend)
        {
            // --sandbox <backend> applied at startup: validate, set the config backend, sync the
            // docker-exec flag + reload skills so the directive set matches. Invalid backend warns
            // and leaves host execution intact (no silent half-apply).
            var candidate = new SandboxConfig
            {
                Backend = sbxBackend, Image = Config.Sandbox.Image, Network = Config.Sandbox.Network,
                AllowedDomains = Config.Sandbox.AllowedDomains, Command = Config.Sandbox.Command,
                Runtime = Config.Sandbox.Runtime,
            };
            var sbxErr = SandboxBackend.Validate(candidate);
            if (sbxErr is null)
            {
                Config.Sandbox = candidate;
                Config.IsUsingDockerForExec = sbxBackend.Trim().ToLowerInvariant() is not ("host" or "none" or "");
                SkillLoader.LoadSkills();
                MuxConsole.WriteInfo($"Sandbox backend set to: {sbxBackend}");
            }
            else
            {
                MuxConsole.WriteWarning($"--sandbox {sbxBackend} ignored: {sbxErr}");
            }
        }

        // Resolve the authoritative sandbox state ONCE after all startup overrides (--sandbox,
        // --dockerexec, config) have settled, so the preamble's ACTIVE block tracks the real backend.
        SandboxRuntime.Refresh();

        if (parsed.McpStrictOverride.HasValue)
        {
            _mcpStrictMode = parsed.McpStrictOverride.Value;
            MuxConsole.WriteInfo($"MCP Strict Mode set to: {_mcpStrictMode}");
            OtelLogger.Info($"MCP Strict Mode set to: {_mcpStrictMode}");
        }
        
        HookWorker.Enqueue(new HookEvent
        {
            Event = "runtime_ready",
            Text = "Mux Swarm Runtime Startup Has Completed",
            Timestamp = DateTimeOffset.UtcNow
        });
        
        OtelLogger.Info("Runtime Ready Event Fired, Startup Completed Successfully");
        
        if (!string.IsNullOrWhiteSpace(parsed.Goal))
        {
            DaemonPending = false;   // daemon never starts on this path; health must not stay "starting"
            MuxConsole.EndQuietStartup();
            HookWorker.ConfirmPending();
            await EnsureMcpReadyAsync();
            return await HandleParsedRun(parsed);
        }

        if (parsed.ReportAll || parsed.ReportSessionId != null)
        {
            MuxConsole.EndQuietStartup();
            HookWorker.ConfirmPending();
            CliCmdUtils.GenerateSessionReports(parsed.ReportSessionId);
            OtelLogger.Info("Generated Session Reports From parsed --report arg");
            DaemonPending = false;
            return Environment.ExitCode;
        }
        
        if (parsed.DaemonMode && childKind is null)
        {
            MuxConsole.EndQuietStartup();
            HookWorker.ConfirmPending();
            if (DaemonPending) await EnsureMcpReadyAsync();
            await DaemonHost.BootAsync(asked: true);
        }

        if (OnboardRequested)
        {
            OnboardRequested = false;
            MuxConsole.EndQuietStartup();
            HookWorker.ConfirmPending();
            await EnsureMcpReadyAsync();
            var onboardModel = LoadSingleAgentModel();
            var onboardCts = GetOrResetCts();
            await CliCmdUtils.HandleOnboard(
                chatClientFactory: modelId => CreateChatClient(modelId),
                singleAgentModel: onboardModel,
                mcpTools: McpTools,
                ct: onboardCts.Token
            );
        }
        
        OtelLogger.Info("Entered Main Interactive Loop");
        // The live-region TUI driver (pinned footer + as-you-type slash palette) is active
        // across the WHOLE interactive REPL - both this top-level mode-select menu and inside
        // agent/swarm sessions. At the menu it runs in "top-level" palette scope (mode-select
        // commands); sessions switch it to the in-session command set. No-op outside TUI.
        MuxConsole.EnableDockedFooter(topLevel: true);
        MuxConsole.EndQuietStartup();
        HookWorker.ConfirmPending();   // in the frame modal when the frame engine is up
        if (!parsed.DaemonMode) _ = Task.Run(() => DaemonHost.BootAsync(asked: false));
        // Interactive loop
        while (!Environment.HasShutdownStarted)
        {
            // Re-assert top-level scope each iteration: a returning session left it in the
            // in-session scope, and the meter should read "ready" at the menu. Idempotent.
            MuxConsole.EnableDockedFooter(topLevel: true);

            // Slash-anywhere hand-off: a session the user just exited may have queued a
            // REPL-only command (they typed it in-session and confirmed ending the session to
            // run it). Dispatch it now as if typed at the menu, then clear it.
            string? pendingFromSession = SingleAgentOrchestrator.PendingReplCommand;
            if (pendingFromSession is not null)
                SingleAgentOrchestrator.PendingReplCommand = null;

            // Startup mode entry: a startup flag (--swarm/--pswarm/--stateless/--teams/
            // --agent-mode/--agent <name>) requested booting straight into a mode. Run it once
            // as the first input, exactly as if the user typed it at the menu. Consumed here so
            // it only fires on the very first loop iteration.
            if (_startupCommand is not null && pendingFromSession is null)
            {
                pendingFromSession = _startupCommand;
                _startupCommand = null;
                if (_startupAgentName is not null)
                {
                    // The same list as /agent <name> and the web page: the default agent has an entry of its own.
                    var matched = CliCmdUtils.LeadAgentChoices().FirstOrDefault(d => d.Name.Equals(_startupAgentName, StringComparison.OrdinalIgnoreCase));
                    if (matched is not null) SingleAgentOrchestrator.AgentDef = matched;
                    else MuxConsole.WriteWarning($"Startup agent '{_startupAgentName}' not found; using default.");
                    _startupAgentName = null;
                }
            }

            // When the live-region driver is active it owns the input box (pinned at the
            // bottom) and its own key loop (Esc -> cancel), so skip the inline "> " prompt and
            // the non-blocking Esc pre-check, which would otherwise steal a keystroke.
            if (!MuxConsole.TuiActive)
            {
                MuxConsole.WriteInline($"[{MuxConsole.PromptColor}]> [/]", "> ");

                if (!MuxConsole.StdioMode && !Console.IsInputRedirected && Console.KeyAvailable)
                {
                    var key = Console.ReadKey(intercept: true);
                    if (key.Key == ConsoleKey.Escape)
                    {
                        lock (CtsLock)
                        {
                            if (!_cts.IsCancellationRequested)
                            {
                                _cts.Cancel();
                                MuxConsole.WriteInfo("Interrupted.");
                                OtelLogger.Warn("User Deployed Cancel Signal Received, Mux Swarm Interrupted");
                            }
                        }
                        continue;
                    }
                }
            }

            // Back at the top-level menu (no agentic loop active): stop the loop clock. It is
            // (re)started on the next /agent | /stateless | /swarm | /pswarm via the session header.
            if (pendingFromSession is null) MuxConsole.ResetTuiTurnClock();
            string? userInput = pendingFromSession ?? MuxConsole.ReadInput();

            // A wake line from the web model menu that arrived after its session ended: nothing to apply
            // (Swarm.json already has the change), never a command.
            if (userInput == ModelSwitch.WakeLine) { ModelSwitch.ClearQueued(); continue; }

            if (string.IsNullOrEmpty(userInput))
                continue;

            // Normalize a bare slash command with only trailing whitespace (e.g. "/agent " from
            // Tab-completion) to its exact token, so the exact-match command switch recognizes
            // it. A command WITH an argument (non-space content after the space) is left intact.
            if (userInput.Length > 0 && userInput[0] == '/' && userInput.TrimEnd() != userInput
                && !userInput.Trim().Contains(' '))
                userInput = userInput.Trim();

            if (userInput.Trim() == "__CANCEL__")
            {
                lock (CtsLock)
                {
                    if (!_cts.IsCancellationRequested)
                    {
                        _cts.Cancel();
                        MuxConsole.WriteInfo("Cancelled by client");
                        OtelLogger.Info("Piped Cancel Signal Received, Mux Swarm Interrupted");
                    }
                }
                continue;
            }

            // // Block only here (first real submission) on MCP readiness, so the
            // // prompt itself appears instantly while servers connect in the
            // // background. Idempotent after the first call.
            // await EnsureMcpReadyAsync();

            HookWorker.CommandExecuted(userInput, "menu");
            Engine.Extensions.AppsSetup.Follow();      // no session runs here, and every way into one passes here

            if (ContextPruner.TryParse(userInput, out _, out var menuPruneError))
            {
                MuxConsole.WriteMuted(menuPruneError ?? "/prune needs an idle lead session after its first turn. Launch /agent or a team lead; delegated sessions are unchanged.");
                continue;
            }

            // "/agent <name>": choose the best-matching lead, then start the session like bare /agent.
            if (userInput.StartsWith("/agent ", StringComparison.OrdinalIgnoreCase) && userInput.Trim().Contains(' '))
            {
                if (!CliCmdUtils.SelectLeadAgent(userInput.Trim()[6..].Trim())) continue;
                userInput = "/agent";
            }

            // Mini mode is a single-agent harness: the multi-agent interfaces need orchestration tools it strips.
            if (MiniMode.Enabled && MiniMode.BlocksCommand(userInput))
            {
                MuxConsole.WriteWarning($"'{userInput.Split(' ')[0]}' is not available in mini mode (single-agent only). Run /mini off first.");
                continue;
            }

            switch (userInput)
            {
                case "/help":
                    MuxConsole.PrintHelp(Help.HelpText);
                    break;

                case "/shortcuts":
                case "/keys":
                    MuxConsole.PrintShortcuts();
                    break;

                case "/keybinds":
                case "/keybinds init":
                case "/keybinds reload":
                    CliCmdUtils.HandleKeybinds(userInput.Length > 10 ? userInput[10..] : "");
                    break;

                case "/":
                case "/?":
                    // G6: slash-command palette / preview. At the top-level menu the relevant
                    // commands are the mode-select (repl) set, not the in-session set, so show
                    // the repl-scoped palette. Falls back to full help in classic mode.
                    if (MuxConsole.IsTui) MuxConsole.RenderReplSlashPalette();
                    else MuxConsole.PrintHelp(Help.HelpText);
                    break;

                case "/exit":
                    MuxConsole.DisableDockedFooter();
                    MuxConsole.WriteInfo("Shutting down gracefully...");
                    _cts.Cancel();
                    ProcessCleanup.Instance.Dispose();
                    Environment.Exit(0);
                    break;

                case "/setup":
                    bool setupSuccess = RunSetup();
                    if (setupSuccess) MuxConsole.WriteSuccess("Setup complete!");
                    break;

                case var tc when tc == "/teams" || tc.StartsWith("/teams ", StringComparison.Ordinal):
                {
                    await EnsureMcpReadyAsync();
                    Config = LoadConfig(ConfigPath);
                    var teamsArg = tc.Length > "/teams".Length ? tc.Substring("/teams".Length).Trim() : "";
                    var teamsModels = Common.LoadAgentModels();

                    if (teamsArg.Length == 0)
                    {
                        CliCmdUtils.HandleListTeams(SwarmConfig);
                        break;
                    }

                    var teamCfg = TeamController.Find(SwarmConfig, teamsArg);
                    if (teamCfg is null)
                    {
                        MuxConsole.WriteWarning($"No team named '{teamsArg}' in swarm.json. Run /teams to list configured teams.");
                        break;
                    }

                    var teamsCts = GetOrResetCts();
                    var teamScope = TeamController.Build(
                        teamCfg, SwarmConfig ?? new SwarmConfig(),
                        modelId => CreateChatClient(modelId), teamsModels, teamsCts.Token);
                    if (teamScope is null) break;

                    var teamLeadModel = teamsModels.GetValueOrDefault(
                        teamScope.LeadDef.Name, LoadSingleAgentModel());

                    ServeMode.ActiveMode = "teams";
                    MuxConsole.ResetTuiTurnClock();   // fresh interface - clear any stale turn-clock chips
                    try {
                    await SingleAgentOrchestrator.ChatAgentAsync(
                        client: CreateLeadChatClient(teamLeadModel),
                        teamsCts.Token,
                        maxIterations: 3,
                        mcpTools: McpTools,
                        continuous: ContinuousExec,
                        autoCompactTokenThreshold: SwarmConfig?.CompactionAgent?.AutoCompactTokenThreshold,
                        minDelaySeconds: (uint)MinContDelay!,
                        showToolResultCalls: _showToolCallResults,
                        shouldPlan: ShouldPlan,
                        chatClientFactory: modelId => CreateChatClient(modelId),
                        // A /setmodel switch rebuilds the lead with this, keeping the /insight wrapper.
                        leadClientFactory: modelId => CreateLeadChatClient(modelId),
                        teamScope: teamScope
                    );
                    } finally { ServeMode.ActiveMode = "interactive"; TeamController.Clear(); }
                    break;
                }

                case "/swarm":
                    await EnsureMcpReadyAsync();
                    Config = LoadConfig(ConfigPath);
                    var maModels = Common.LoadAgentModels();
                    var maCts = GetOrResetCts();

                    ServeMode.ActiveMode = "swarm";
                    MuxConsole.ResetTuiTurnClock();   // fresh interface - clear any stale turn-clock chips
                    try {
                    await MultiAgentOrchestrator.RunAsync(
                        chatClientFactory: modelId => CreateChatClient(modelId),
                        mcpTools: (McpTools ?? throw new InvalidOperationException()).Cast<AITool>().ToList(),
                        continuous: ContinuousExec,
                        shouldPlan: ShouldPlan, 
                        minDelaySeconds: (uint)MinContDelay!,
                        agentModels: maModels,
                        cancellationToken: maCts.Token
                    );
                    } finally { ServeMode.ActiveMode = "interactive"; }
                    break;

                case "/pswarm":
                    await EnsureMcpReadyAsync();
                    Config = LoadConfig(ConfigPath);
                    var pModels = Common.LoadAgentModels();
                    var pCts = GetOrResetCts();

                    ServeMode.ActiveMode = "pswarm";
                    MuxConsole.ResetTuiTurnClock();   // fresh interface - clear any stale turn-clock chips
                    try {
                    await ParallelSwarmOrchestrator.RunAsync(
                        chatClientFactory: modelId => CreateChatClient(modelId),
                        mcpTools: (McpTools ?? throw new InvalidOperationException()).Cast<AITool>().ToList(),
                        continuous: ContinuousExec,
                        shouldPlan: ShouldPlan, 
                        minDelaySeconds: (uint)MinContDelay!,
                        agentModels: pModels,
                        cancellationToken: pCts.Token
                    );
                    } finally { ServeMode.ActiveMode = "interactive"; }
                    break;

                case "/agent":
                    Config = LoadConfig(ConfigPath);
                    var singleAgentModel = LoadSingleAgentModel();
                    var agentCts = GetOrResetCts();

                    ServeMode.ActiveMode = "agent";
                    MuxConsole.ResetTuiTurnClock();   // fresh interface - clear any stale turn-clock chips
                    try {
                    var agentHandle = InteractiveSessionRegistry.Create(
                        "agent", SingleAgentOrchestrator.AgentDef?.Name ?? "agent");
                    agentHandle.ChatTask = SingleAgentOrchestrator.ChatAgentAsync(
                        client: CreateAgentLeadClient(singleAgentModel),
                        agentCts.Token,
                        maxIterations: 3,
                        mcpTools: McpTools,
                        continuous: ContinuousExec,
                        autoCompactTokenThreshold: SwarmConfig?.CompactionAgent?.AutoCompactTokenThreshold,
                        minDelaySeconds: (uint)MinContDelay!,
                        showToolResultCalls: _showToolCallResults,
                        shouldPlan: ShouldPlan, 
                        chatClientFactory: modelId => CreateChatClient(modelId),
                        allowSubAgents: AllowSubagents,
                        allowParallelSubAgents: AllowParallelSubAgents,
                        interactiveHandle: agentHandle,
                        // A /setmodel switch rebuilds the lead with this; keep the steer (Ctrl+N) and
                        // mid-turn reflection wrappers the launch client has.
                        leadClientFactory: modelId => CreateAgentLeadClient(modelId),
                        deferMcp: true
                    );
                    await PumpSessionAsync(agentHandle);   // returns when the session parks or finishes
                    } finally { ServeMode.ActiveMode = "interactive"; }
                    break;
                case "/sub":
                case "/subagents":
                    AllowSubagents = CliCmdUtils.HandleToggleSingleModeSubAgents(AllowSubagents);
                    // Reflect the sub badge in the docked footer immediately.
                    MuxConsole.RefreshDockedFooterModes(ShouldPlan, UltraMode, AllowParallelSubAgents, AllowSubagents, GigaMode);
                    break;
                case "/psub":
                case "/parasubagents":
                    AllowParallelSubAgents = CliCmdUtils.HandleToggleSingleModeSubAgents(AllowParallelSubAgents, parallel: true);
                    // Reflect the psub badge in the docked footer immediately.
                    MuxConsole.RefreshDockedFooterModes(ShouldPlan, UltraMode, AllowParallelSubAgents, AllowSubagents, GigaMode);
                    break;
                case "/split":
                    SplitContextShare = !SplitContextShare;
                    if (SplitContextShare)
                    {
                        MuxConsole.WriteSuccess("Context sharing ARMED: delegation tools now offer inheritLeadContext.");
                        MuxConsole.WriteMuted("The lead decides per delegation (or tell it: \"give the subagents your context\").");
                        MuxConsole.WriteMuted("Never forced - delegations that don't opt in are unchanged. /split again disarms.");
                        if (!AllowSubagents && !AllowParallelSubAgents && !UltraMode && !GigaMode)
                            MuxConsole.WriteMuted("Note: no delegation mode is active yet (/sub, /psub, /ultra, or /giga).");
                    }
                    else
                        MuxConsole.WriteInfo("Context sharing disarmed. Delegation tools revert to their default schemas.");
                    break;
                case var onb when onb == "/onboard" || onb.StartsWith("/onboard ", StringComparison.Ordinal):
                    {
                        var onbArgs = userInput.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                        await EnsureMcpReadyAsync();
                        Config = LoadConfig(ConfigPath);
                        var onboardModel = LoadSingleAgentModel();
                        var onboardCts = GetOrResetCts();
                        await CliCmdUtils.HandleOnboard(
                            chatClientFactory: modelId => CreateChatClient(modelId),
                            singleAgentModel: onboardModel,
                            mcpTools: McpTools,
                            ct: onboardCts.Token,
                            args: onbArgs.Length > 1 ? onbArgs[1] : null
                        );
                    }
                    break;
                case "/stateless":
                    Config = LoadConfig(ConfigPath);
                    var statelessAgent = LoadSingleAgentModel();
                    var statelessAgentCts = GetOrResetCts();

                    ServeMode.ActiveMode = "stateless";
                    MuxConsole.ResetTuiTurnClock();   // fresh interface - clear any stale turn-clock chips
                    try {
                    var statelessHandle = InteractiveSessionRegistry.Create(
                        "stateless", "stateless");
                    statelessHandle.ChatTask = SingleAgentOrchestrator.ChatAgentAsync(
                        client: CreateLeadChatClient(statelessAgent),
                        statelessAgentCts.Token,
                        maxIterations: 3,
                        mcpTools: McpTools,
                        continuous: ContinuousExec,
                        minDelaySeconds: (uint)MinContDelay!,
                        autoCompactTokenThreshold: SwarmConfig?.CompactionAgent?.AutoCompactTokenThreshold,
                        showToolResultCalls: _showToolCallResults,
                        shouldPlan: ShouldPlan, 
                        chatClientFactory: modelId => CreateChatClient(modelId),
                        persistSession: false,
                        allowSubAgents: AllowSubagents,
                        allowParallelSubAgents: AllowParallelSubAgents,
                        interactiveHandle: statelessHandle,
                        leadClientFactory: modelId => CreateLeadChatClient(modelId),
                        deferMcp: true
                    );
                    await PumpSessionAsync(statelessHandle);
                    } finally { ServeMode.ActiveMode = "interactive"; }
                    break;

                case var atc when atc == "/attach" || atc.StartsWith("/attach ", StringComparison.Ordinal):
                {
                    // Re-enter a session parked via /detach. "/attach" lists parked sessions; "/attach
                    // <id>" releases that frame's attach gate (handing the console back to it) and
                    // pumps it again until it re-parks or finishes. Single console reader throughout:
                    // the menu stops reading the moment it releases the gate.
                    var parked = InteractiveSessionRegistry.ListParked();
                    var attachArg = atc.Length > "/attach".Length ? atc.Substring("/attach".Length).Trim() : "";
                    if (parked.Count == 0)
                    {
                        MuxConsole.WriteMuted("No detached sessions. Launch /agent or /stateless, then /detach.");
                        break;
                    }
                    if (attachArg.Length == 0)
                    {
                        MuxConsole.WriteInfo("Detached sessions:");
                        foreach (var (pid, plabel, pmode, ptok) in parked)
                            MuxConsole.WriteMuted($"  {pid}  {plabel} ({pmode}) ~{ptok:N0} tok  - /attach {pid}");
                        break;
                    }
                    var handle = InteractiveSessionRegistry.Find(attachArg);
                    if (handle is null || handle.Status != "parked")
                    {
                        MuxConsole.WriteWarning($"No detached session '{attachArg}'. Type /attach to list them.");
                        break;
                    }
                    MuxConsole.ResetTuiTurnClock();
                    ServeMode.ActiveMode = handle.Mode;
                    try {
                        handle.ReleaseAttach();             // resume the parked frame (it takes the console)
                        await PumpSessionAsync(handle);     // returns when it re-parks or finishes
                    } finally { ServeMode.ActiveMode = "interactive"; }
                    break;
                }
                
                case "/addcontext":
                    CliCmdUtils.HandleContextInject();
                    break;
                case "/cont":
                case "/continuous":
                    ContinuousExec = !ContinuousExec;
                    MinContDelay = CliCmdUtils.HandleContToggle(ContinuousExec);
                    break;
                
                case var wfc when wfc == "/workflow" || wfc.StartsWith("/workflow ", StringComparison.Ordinal):
                    // /workflow [static [path]] | [dynamic [goal]] - bare enters a mode picker.
                    var wfArg = wfc.Length > "/workflow".Length ? wfc.Substring("/workflow".Length).Trim() : "";
                    CliCmdUtils.HandleInteractiveWorkflow(wfArg);
                    break;
                case var wfsc when wfsc == "/workflows" || wfsc.StartsWith("/workflows ", StringComparison.Ordinal):
                    // /workflows [saved | delete <name>] - bare opens the live run viewer.
                    var wfsArg = wfsc.Length > "/workflows".Length ? wfsc.Substring("/workflows".Length).Trim() : "";
                    CliCmdUtils.HandleWorkflowsCommand(wfsArg);
                    break;
                case "/history":
                    CliCmdUtils.HandleHistory();
                    break;

                case var tcmd when tcmd == "/telemetry" || tcmd.StartsWith("/telemetry ", StringComparison.Ordinal):
                {
                    var tArg = tcmd.Length > "/telemetry".Length ? tcmd["/telemetry".Length..].Trim() : "";
                    if (tArg.Equals("off", StringComparison.OrdinalIgnoreCase))
                    {
                        if (Engine.Telemetry.TelemetryServer.IsRunning)
                        {
                            await Engine.Telemetry.TelemetryServer.StopAsync();
                            MuxConsole.WriteInfo("Telemetry dashboard stopped.");
                        }
                        else MuxConsole.WriteMuted("Telemetry dashboard is not running.");
                    }
                    else
                    {
                        int tPort = int.TryParse(tArg, out var tp) && tp is > 0 and < 65536
                            ? tp : Engine.Telemetry.TelemetryServer.DefaultPort;
                        try { MuxConsole.WriteSuccess(await Engine.Telemetry.TelemetryServer.StartAsync(tPort)); }
                        catch (Exception ex) { MuxConsole.WriteError($"Telemetry dashboard failed to start: {ex.Message}"); }
                    }
                    break;
                }

                case var rc when rc == "/resume" || rc.StartsWith("/resume ", StringComparison.Ordinal):
                    // Bare "/resume" -> interactive picker. "/resume <id>" -> resume that
                    // session directly (used by the web app's Resume button over the WS).
                    var resumeArg = rc.Length > "/resume".Length
                        ? rc.Substring("/resume".Length).Trim()
                        : null;
                    var resumeData = CliCmdUtils.HandleSessionResume(
                        string.IsNullOrWhiteSpace(resumeArg) ? null : resumeArg);
                    if (resumeData.HasValue)
                    {
                        Config = LoadConfig(ConfigPath);
                        var resumeModel = LoadSingleAgentModel();
                        var resumeCts = GetOrResetCts();

                        ServeMode.ActiveMode = "agent";
                        try {
                        await SingleAgentOrchestrator.ChatAgentAsync(
                            client: CreateAgentLeadClient(resumeModel),
                            resumeCts.Token,
                            maxIterations: 3,
                            mcpTools: McpTools,
                            showToolResultCalls: _showToolCallResults,
                            shouldPlan: ShouldPlan, 
                            continuous: ContinuousExec,
                            autoCompactTokenThreshold: SwarmConfig?.CompactionAgent?.AutoCompactTokenThreshold,
                            minDelaySeconds: (uint)MinContDelay!,
                            chatClientFactory: modelId => CreateChatClient(modelId),
                            resumedSession: resumeData.Value.data,
                            resumedSessionDir: resumeData.Value.sessionDir,
                            allowSubAgents: AllowSubagents,
                            allowParallelSubAgents: AllowParallelSubAgents,
                            leadClientFactory: modelId => CreateAgentLeadClient(modelId),
                            deferMcp: true
                        );
                        } finally { ServeMode.ActiveMode = "interactive"; }
                    }
                    break;
                
                case "/maxp":
                    CliCmdUtils.HandleMaxP();
                    break;
                case "/setmodel":
                    CliCmdUtils.HandleModelSwap();
                    break;
                case var smCmd when smCmd.StartsWith("/setmodel ", StringComparison.OrdinalIgnoreCase):
                    // "/setmodel [agent] <model>" at the menu: save it; nothing is live, so it applies next run.
                    ModelSwitch.Report(await ModelSwitch.RunAsync(smCmd, null, SingleAgentOrchestrator.AgentDef?.Name), leadNote: null);
                    break;
                case "/plan":
                    ShouldPlan = !ShouldPlan;
                    if (ShouldPlan)
                    {
                        MuxConsole.WriteSuccess("Plan Mode enabled");
                        MuxConsole.WriteMuted("Agents will present a plan and ask for approval before executing.");
                        MuxConsole.WriteMuted("Applies to coordinators and agentic lead sessions.");
                    }
                    else
                    {
                        MuxConsole.WriteSuccess("Plan Mode disabled");
                        MuxConsole.WriteMuted("Agents will execute immediately without plan confirmation.");
                    }
                    // Reflect the plan badge in the docked footer immediately (not after stream).
                    MuxConsole.RefreshDockedFooterModes(ShouldPlan, UltraMode, AllowParallelSubAgents, AllowSubagents, GigaMode);
                    break;
                case "/classic":
                case "/tui":
                    if (MuxConsole.StdioMode)
                    {
                        MuxConsole.WriteMuted("Render mode is fixed to stdio/serve in this session; ignoring.");
                        break;
                    }
                    if (userInput == "/classic")
                    {
                        MuxConsole.DisableDockedFooter();
                        MuxConsole.SetClassicRenderMode();
                        MuxConsole.WriteSuccess("Classic render mode enabled");
                        MuxConsole.WriteMuted("Line-by-line renderer (pre-v0.11.0 interactive experience).");
                    }
                    else
                    {
                        MuxConsole.SetTuiRenderMode();
                        if (MuxConsole.IsTui)
                        {
                            MuxConsole.EnableDockedFooter();
                            MuxConsole.WriteSuccess("Live TUI render mode enabled");
                            MuxConsole.WriteMuted("Live-region renderer with pinned footer + input box (takes effect in-session).");
                        }
                        else
                        {
                            MuxConsole.WriteWarning("Terminal is not TUI-capable; staying on classic renderer.");
                        }
                    }
                    break;
                case "/verbose":
                    MuxConsole.ToolOutputCompact = !MuxConsole.ToolOutputCompact;
                    MuxConsole.WriteSuccess(MuxConsole.ToolOutputCompact
                        ? "Tool output: compact (collapsed one-line results)"
                        : "Tool output: full (bordered result panels)");
                    break;
                case "/subagentview":
                case "/sav":
                    MuxConsole.CollapseSubAgents = !MuxConsole.CollapseSubAgents;
                    Config.Console.CollapseSubAgents = MuxConsole.CollapseSubAgents;
                    MuxConsole.WriteSuccess(MuxConsole.CollapseSubAgents
                        ? "Sub-agent view: collapsed (delegated agents fold into one expandable line)"
                        : "Sub-agent view: expanded (delegated agents stream inline)");
                    break;
                case "/daemonview":
                case "/dv":
                    MuxConsole.CollapseDaemonOutput = !MuxConsole.CollapseDaemonOutput;
                    Config.Console.CollapseDaemon = MuxConsole.CollapseDaemonOutput;
                    MuxConsole.WriteSuccess(MuxConsole.CollapseDaemonOutput
                        ? "Daemon view: collapsed (daemon-fired goals fold into one expandable line)"
                        : "Daemon view: expanded (daemon-fired goals stream inline)");
                    break;
                case "/ultra":
                case "/ultraplan":
                    UltraMode = !UltraMode;
                    if (UltraMode)
                    {
                        // Compose plan discipline + max reasoning + heavy parallel delegation.
                        // Capture prior flags so toggling /ultra off restores them exactly.
                        _ultraPriorPlan = ShouldPlan;
                        _ultraPriorParaSub = AllowParallelSubAgents;
                        _ultraPriorSplit = SplitContextShare;
                        ShouldPlan = true;
                        if (App.Config.Ultra.AutoSubAgents)
                            AllowParallelSubAgents = true;
                        // Ultra leans on heavy delegation; arm lead-context sharing by default so
                        // sub-agents can be seeded without re-running lookups. Restored on toggle-off.
                        SplitContextShare = true;
                        MuxConsole.WriteSuccess("Ultra Mode enabled");
                        MuxConsole.WriteMuted($"Plan Mode forced on + maximum reasoning (thinking budget {App.Config.Ultra.ThinkingBudget}).");
                        if (App.Config.Ultra.AutoSubAgents)
                            MuxConsole.WriteMuted("Parallel sub-agents enabled — agents fan parallelizable work out to isolated sub-agent sessions.");
                        MuxConsole.WriteMuted("Context sharing armed (/split): delegation tools offer inheritLeadContext per delegation.");
                        MuxConsole.WriteMuted("Agents decompose deeply, list assumptions, weigh alternatives, and self-review before finalizing.");
                    }
                    else
                    {
                        ShouldPlan = _ultraPriorPlan;
                        AllowParallelSubAgents = _ultraPriorParaSub;
                        SplitContextShare = _ultraPriorSplit;
                        MuxConsole.WriteSuccess("Ultra Mode disabled");
                        MuxConsole.WriteMuted($"Reasoning, plan, and delegation flags restored (Plan Mode: {(ShouldPlan ? "on" : "off")}, Parallel sub-agents: {(AllowParallelSubAgents ? "on" : "off")}).");
                    }
                    // Reflect the new mode badges in the docked footer immediately (not after stream).
                    MuxConsole.RefreshDockedFooterModes(ShouldPlan, UltraMode, AllowParallelSubAgents, AllowSubagents, GigaMode);
                    break;
                case "/giga":
                    GigaMode = !GigaMode;
                    if (GigaMode)
                    {
                        // Giga is a superset of ultra: force plan + max reasoning (via UltraMode) AND
                        // grant dynamic-orchestration tools. Capture prior flags to restore on toggle-off.
                        _gigaPriorPlan = ShouldPlan;
                        _gigaPriorParaSub = AllowParallelSubAgents;
                        _gigaPriorUltra = UltraMode;
                        _gigaPriorSplit = SplitContextShare;
                        UltraMode = true;
                        ShouldPlan = true;
                        if (App.Config.Ultra.AutoSubAgents)
                            AllowParallelSubAgents = true;
                        // Giga inherits ultra's delegation posture: arm context sharing by default.
                        SplitContextShare = true;
                        MuxConsole.WriteSuccess("Giga Mode enabled");
                        MuxConsole.WriteMuted("Dynamic orchestration unlocked: the agent can spawn_team, run_team, and write/run workflows on its own.");
                        MuxConsole.WriteMuted($"Maximum reasoning + plan discipline on (thinking budget {App.Config.Ultra.ThinkingBudget}). Giga teams are tagged 'giga:'.");
                    }
                    else
                    {
                        ShouldPlan = _gigaPriorPlan;
                        AllowParallelSubAgents = _gigaPriorParaSub;
                        UltraMode = _gigaPriorUltra;
                        SplitContextShare = _gigaPriorSplit;
                        Engine.Teams.GigaMode.Reset();
                        MuxConsole.WriteSuccess("Giga Mode disabled");
                        MuxConsole.WriteMuted($"Orchestration tools removed; reasoning/plan flags restored (Ultra: {(UltraMode ? "on" : "off")}, Plan: {(ShouldPlan ? "on" : "off")}).");
                    }
                    MuxConsole.RefreshDockedFooterModes(ShouldPlan, UltraMode, AllowParallelSubAgents, AllowSubagents, GigaMode);
                    break;
                case var toolsCommand when ToolCatalog.TryQuery(toolsCommand, out var toolsQuery):
                    MuxConsole.WriteToolsCatalog(toolsQuery, ToolCatalog.Global());
                    break;

                case "/model":
                    var currentModel = LoadSingleAgentModel();
                    MuxConsole.WriteSummaryTable($"Models (lead: {currentModel})",
                        Common.LoadAgentModels().Select(kvp => (kvp.Key, kvp.Value)));
                    break;

                case "/dbg":
                    MuxConsole.WriteSuccess("Debug enabled — showing tool call results (applies to stdio mode only).");
                    _showToolCallResults = true;
                    break;

                case "/nodbg":
                    MuxConsole.WriteInfo("Debug disabled — hiding tool call results (applies to stdio mode only).");
                    _showToolCallResults = false;
                    break;

                case "/clear":
                    // In TUI mode a raw Console.Clear() wipes the terminal out from under the
                    // live region, desyncing its frame model and stranding ghost rows. Route
                    // through the driver's managed clear (the Ctrl+L path); fall back to a raw
                    // clear only in classic/stdio where there is no live region.
                    if (MuxConsole.IsTui) MuxConsole.TuiClearScreen();
                    else Console.Clear();
                    break;

                case "/status":
                    CliCmdUtils.HandleStatus(McpTools, Common.LoadAgentModels());
                    break;

                case "/disabletools":
                    DisableTools();
                    break;

                case "/dockerexec":
                    CliCmdUtils.HandleDockerExec(ConfigPath);
                    break;
                case var sbx when sbx == "/sandbox" || sbx.StartsWith("/sandbox ", StringComparison.Ordinal):
                    CliCmdUtils.HandleSandbox(userInput, ConfigPath);
                    break;
                case var lg when lg == "/login" || lg.StartsWith("/login ", StringComparison.Ordinal):
                    await CliCmdUtils.HandleLoginAsync(userInput, ConfigPath);
                    break;
                case var pg when pg == "/ping" || pg.StartsWith("/ping ", StringComparison.Ordinal):
                    await CliCmdUtils.HandlePingAsync(userInput);
                    break;
                case var px when px == "/proxy" || px.StartsWith("/proxy ", StringComparison.Ordinal):
                    await CliCmdUtils.HandleProxyAsync(userInput);
                    break;
                case "/delimiter":
                    CliCmdUtils.HandleMultiDelimiterToggle();
                    break;
                case var pp when Engine.Puppet.PuppetCommand.Matches(pp):
                    MuxConsole.WriteInfo(Engine.Puppet.PuppetCommand.Run(pp, Config));
                    break;
                case var sp when Engine.Speech.SpeechCommand.Matches(sp):
                    Engine.Speech.SpeechCommand.Run(sp);
                    break;
                case "/swap":
                    CliCmdUtils.HandleAgentSwap();
                    break;
                case "/provider":
                    CliCmdUtils.HandleProviderSwap();
                    break;
                case "/limits":
                    CliCmdUtils.ShowExecutionLimits();
                    break;
                case "/qc":
                case "/qm":
                    lock (CtsLock)
                    {
                        if (!_cts.IsCancellationRequested)
                        {
                            _cts.Cancel();
                            MuxConsole.WriteInfo("Stopping current session...");
                        }
                        else
                        {
                            MuxConsole.WriteMuted("No active session to stop.");
                        }
                    }
                    break;

                case var mem when mem == "/memory" || mem.StartsWith("/memory ", StringComparison.Ordinal)
                                  || mem == "/deep" || mem.StartsWith("/deep ", StringComparison.Ordinal):
                    CliCmdUtils.HandleMemory(userInput, McpClients, McpTools);
                    break;

                case var tg when tg == "/taskgraph" || tg.StartsWith("/taskgraph ", StringComparison.Ordinal):
                    {
                        var tgArg = userInput.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                        var msg = TeamController.ToggleDecompose(
                            tgArg.Length > 1 ? tgArg[1] : "status");
                        MuxConsole.WriteInfo(msg);
                    }
                    break;

                case "/skills":
                    CliCmdUtils.ShowLoadedSkills();
                    break;

                case var th when th == "/theme" || th.StartsWith("/theme ", StringComparison.Ordinal):
                    CliCmdUtils.HandleTheme(userInput);
                    break;

                case var lay when lay == "/layout" || lay.StartsWith("/layout ", StringComparison.Ordinal):
                    CliCmdUtils.HandleLayout(userInput);
                    break;

                case var tiles when Engine.Tui.TileCommand.Matches(tiles):
                    Engine.Tui.TileCommand.Run(userInput);
                    break;

                case var ins when Engine.Insight.InsightCommand.Matches(ins):
                    Engine.Insight.InsightCommand.Run(userInput);
                    break;

                case var mini when MiniCommand.Matches(mini):
                    MiniCommand.Run(userInput);
                    break;

                case "/reloadskills":
                    CliCmdUtils.ReloadSkills();
                    break;

                case var iskl when iskl == "/installskill" || iskl.StartsWith("/installskill ", StringComparison.Ordinal):
                    await CliCmdUtils.HandleInstallSkillAsync(userInput);
                    break;

                case "/refresh":
                    Config = LoadConfig(ConfigPath);
                    foreach (var warning in Engine.Tui.KeyBinds.Load()) MuxConsole.WriteWarning(warning);
                    SwarmConfig = LoadSwarm();
                    await CliCmdUtils.HandleFullReload(InitMcpServersAsync, ConfigPath);
                    LoadExtensions(announce: true);
                    if (HookWorker.Follow(SwarmConfig?.Hooks ?? [], HookWorker.Question) is { } hooksNow) MuxConsole.WriteInfo(hooksNow);
                    Engine.Lsp.LspManager.Reset();   // servers restart on next use with the new lsp config
                    Engine.Lsp.LspWriteDiagnostics.Reset();
                    EnsureFileTracker();
                    break;

                case var ext when Engine.Extensions.AppsCommand.Matches(ext):
                    if (!await Engine.Extensions.AppsCommand.TryRunAsync(userInput)) CliCmdUtils.HandleExtensions(userInput);
                    break;

                case var cmd when cmd.StartsWith("/report", StringComparison.Ordinal):
                    var parts = cmd.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    CliCmdUtils.GenerateSessionReports(parts.Length > 1 ? parts[1] : null);
                    break;

                case "/sessions":
                    CliCmdUtils.ListSessions();
                    break;

                case "/config":
                {
                    // Bare /config lists the settings (TuiConfigCommands.Handle); it used to fall into /workspace.
                    var res = TuiConfigCommands.Handle(userInput);
                    if (res.Ok) MuxConsole.WritePanel("Config", res.Message);
                    else MuxConsole.WriteWarning(res.Message);
                    break;
                }

                case var wsCmd when wsCmd == "/workspace" || wsCmd.StartsWith("/workspace ", StringComparison.Ordinal):
                {
                    // Runtime mirror of the --workspace CLI arg: with no path, report the current
                    // @-file workspace root; with a path, repoint it and re-index the live "@" file
                    // picker so the new root takes effect immediately (no restart).
                    var wparts = userInput.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    if (wparts.Length < 2)
                    {
                        var marker = PlatformContext.WorkspaceIsInstallDir ? "  (mux install dir - pass a path to repoint)" : "";
                        MuxConsole.WriteInfo($"workspace = {PlatformContext.WorkspaceRoot}{marker}");
                        break;
                    }
                    try
                    {
                        PlatformContext.WorkspaceRoot = wparts[1].Trim().Trim('"');
                        MuxConsole.SetTuiFilesCatalog(CliCmdUtils.GetWorkspaceFiles());
                        MuxConsole.WriteSuccess($"workspace = {PlatformContext.WorkspaceRoot} (@-file index refreshed).");
                    }
                    catch (Exception ex)
                    {
                        MuxConsole.WriteWarning($"Invalid --workspace path: {ex.Message}");
                    }
                    break;
                }

                case var cfgCmd when cfgCmd.StartsWith("/config ", StringComparison.Ordinal):
                {
                    var res = TuiConfigCommands.Handle(userInput);
                    if (res.Ok) MuxConsole.WriteInfo(res.Message);
                    else MuxConsole.WriteWarning(res.Message);
                    break;
                }

                case var setCmd when setCmd == "/set" || setCmd.StartsWith("/set ", StringComparison.Ordinal):
                {
                    var res = TuiConfigCommands.NeedsInteractive(userInput)
                        ? TuiConfigCommands.RunInteractive(userInput)
                        : TuiConfigCommands.Handle(userInput);
                    if (res.Cancelled) MuxConsole.WriteMuted(res.Message);
                    else if (res.Ok) { MuxConsole.WriteSuccess(res.Message); Config = LoadConfig(ConfigPath); }
                    else MuxConsole.WriteWarning(res.Message);
                    break;
                }

                case var rsn when rsn == "/showreasoning" || rsn.StartsWith("/showreasoning ", StringComparison.Ordinal):
                {
                    // Top-level control of the client-side reasoning display gate. With no arg, show
                    // the current value; otherwise route through the showReasoning /set key so
                    // validation + persistence stay in one place. "none" suppresses streamed reasoning
                    // text in interactive renderers; "full"/"summary" both show it (grey + italic).
                    // Applies immediately (MuxConsole.ShowReasoning is re-seeded from the reloaded config).
                    var rparts = userInput.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    if (rparts.Length < 2)
                    {
                        MuxConsole.WriteInfo($"showReasoning = {Config.ShowReasoning}  (set with /showreasoning <full|summary|none>).");
                        break;
                    }
                    var res = TuiConfigCommands.Handle($"/set showReasoning {rparts[1].Trim()}");
                    if (res.Ok) { MuxConsole.WriteSuccess(res.Message); Config = LoadConfig(ConfigPath); MuxConsole.ShowReasoning = Config.ShowReasoning; }
                    else MuxConsole.WriteWarning(res.Message);
                    break;
                }

                case var mc when mc == "/mouse" || mc.StartsWith("/mouse ", StringComparison.Ordinal):
                {
                    // Hermes-style mouse preset for the frame engine. Bare /mouse reports the current
                    // preset; /mouse off|wheel|buttons routes through the mouseTracking /set key so
                    // validation + persistence stay in one place. "toggle" flips off<->wheel.
                    var mparts = userInput.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    if (mparts.Length < 2)
                    {
                        MuxConsole.WriteInfo($"mouseTracking = {Config.Console.MouseTracking}  (set with /mouse off|wheel|buttons). Frame engine only; inline keeps native scrollback/selection.");
                        break;
                    }
                    var mv = mparts[1].Trim().ToLowerInvariant();
                    if (mv == "toggle") mv = Config.Console.MouseTracking == "off" ? "wheel" : "off";
                    var mres = TuiConfigCommands.Handle($"/set mouseTracking {mv}");
                    if (mres.Ok) { MuxConsole.WriteSuccess(mres.Message); Config = LoadConfig(ConfigPath); }
                    else MuxConsole.WriteWarning(mres.Message);
                    break;
                }

                case var saCmd when saCmd == "/startargs" || saCmd.StartsWith("/startargs ", StringComparison.Ordinal):
                {
                    // Persist CLI args applied automatically at every startup (config.startupArgs).
                    // No arg -> show current value. "clear" -> empty it. Otherwise set verbatim.
                    // Takes effect on the NEXT launch (args are merged before ParseArgs at boot).
                    var saParts = userInput.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    if (saParts.Length < 2)
                    {
                        var cur = string.IsNullOrWhiteSpace(Config.StartupArgs) ? "(none)" : Config.StartupArgs;
                        MuxConsole.WriteInfo($"startupArgs = {cur}");
                        MuxConsole.WriteMuted("Set with /startargs <args>  (e.g. /startargs --agent CodeAgent --giga). Clear with /startargs clear. Applies next launch.");
                        break;
                    }
                    var saVal = saParts[1].Trim();
                    Config.StartupArgs = saVal.Equals("clear", StringComparison.OrdinalIgnoreCase) ? "" : saVal;
                    Common.SaveConfig(Config);
                    Config = LoadConfig(ConfigPath);
                    MuxConsole.WriteSuccess(string.IsNullOrEmpty(Config.StartupArgs)
                        ? "Cleared startupArgs."
                        : $"startupArgs set to: {Config.StartupArgs}  (applies next launch).");
                    break;
                }

                case var naCmd when naCmd == "/newagent" || naCmd.StartsWith("/newagent ", StringComparison.Ordinal):
                {
                    // The wizard may offer to spawn a helper agent (like /onboard) to author the
                    // new agent's prompt; wire that callback so the user can opt in.
                    await EnsureMcpReadyAsync();
                    var helperModel = LoadSingleAgentModel();
                    void SpawnPromptHelper(string agentName, string desc)
                    {
                        var promptDir = PlatformContext.PromptsDirectory;
                        var promptAbs = System.IO.Path.Combine(promptDir, $"{agentName}.md");
                        var task = $"Help me write a high-quality system prompt for a new Mux-Swarm agent named '{agentName}'. " +
                                   $"Its purpose: {desc}. Ask me a few focused questions, then write the finished prompt to the file at {promptAbs} " +
                                   "(overwrite the starter template). Keep it concise and operational.";
                        // Pass the brief as incomingGoal so the helper runs ONE-SHOT (initialGoal set
                        // directly, then the `incomingGoal != null && !continuous` break fires) and
                        // control returns to the wizard in a single flow. Injecting via FallbackReader
                        // instead left the helper reading stdin, blocking the wizard's next step and
                        // swallowing the user's following input until a second invocation.
                        SingleAgentOrchestrator.ChatAgentAsync(
                            client: CreateChatClient(helperModel),
                            GetOrResetCts().Token,
                            maxIterations: 4,
                            mcpTools: McpTools,
                            incomingGoal: task,
                            continuous: false).GetAwaiter().GetResult();
                    }

                    var res = TuiConfigCommands.RunInteractive(userInput, SpawnPromptHelper);
                    if (res.Ok)
                    {
                        MuxConsole.WriteSuccess(res.Message);
                        SwarmConfig = LoadSwarm();
                    }
                    else MuxConsole.WriteWarning(res.Message);
                    break;
                }

                case var hkCmd when hkCmd == "/createhook" || hkCmd.StartsWith("/createhook ", StringComparison.Ordinal):
                {
                    // A new script is drafted by a normal /agent session (the user's model, context
                    // window and settings) that starts next, with the brief as its first message.
                    var res = TuiConfigCommands.RunInteractive(userInput, (_, brief) => CliCmdUtils.QueueAgentSession(brief));
                    if (res.Ok) { MuxConsole.WriteSuccess(res.Message); SwarmConfig = LoadSwarm(); }
                    else MuxConsole.WriteWarning(res.Message);
                    break;
                }

                case var hksCmd when hksCmd == "/hooks" || hksCmd.StartsWith("/hooks ", StringComparison.Ordinal):
                {
                    var hp = userInput.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    var sub = hp.Length > 1 ? hp[1].Trim().ToLowerInvariant() : "";
                    switch (sub)
                    {
                        case "on":
                            MuxSwarm.State.HookWorker.Enabled = true;
                            MuxConsole.WriteSuccess($"Hooks ENABLED ({MuxSwarm.State.HookWorker.Count} configured).");
                            break;
                        case "off":
                            MuxSwarm.State.HookWorker.Enabled = false;
                            MuxConsole.WriteSuccess("Hooks DISABLED for this session (events are dropped).");
                            break;
                        case "create":
                        case "new":
                        {
                            var cres = TuiConfigCommands.RunCreateHookWizard(
                                new[] { "/createhook" }, (_, brief) => CliCmdUtils.QueueAgentSession(brief));
                            if (cres.Ok) { MuxConsole.WriteSuccess(cres.Message); SwarmConfig = LoadSwarm(); }
                            else MuxConsole.WriteWarning(cres.Message);
                            break;
                        }
                        default:
                        {
                            var status = MuxSwarm.State.HookWorker.Enabled ? "ON" : "OFF";
                            var sb = new System.Text.StringBuilder();
                            foreach (var h in MuxSwarm.State.HookWorker.Loaded)
                                sb.AppendLine($"{h.Id}: on {string.Join(", ", h.When.Events)}" +
                                    (h.When.Agent is not null ? $" [agent={h.When.Agent}]" : "") +
                                    (h.When.Tool is not null ? $" [tool={h.When.Tool}]" : "") +
                                    $"  ({h.Mode})");
                            sb.AppendLine().Append("Usage: /hooks on|off|create");
                            MuxConsole.WritePanel($"Hooks: {status} ({MuxSwarm.State.HookWorker.Count} configured)", sb.ToString());
                            break;
                        }
                    }
                    break;
                }

                case var ctCmd when ctCmd == "/createteam" || ctCmd.StartsWith("/createteam ", StringComparison.Ordinal):
                {
                    var res = TuiConfigCommands.RunInteractive(userInput);
                    if (res.Ok)
                    {
                        MuxConsole.WriteSuccess(res.Message);
                        SwarmConfig = LoadSwarm();
                    }
                    else MuxConsole.WriteWarning(res.Message);
                    break;
                }

                case var eaCmd when eaCmd == "/editagent" || eaCmd.StartsWith("/editagent ", StringComparison.Ordinal)
                                 || eaCmd == "/delagent" || eaCmd.StartsWith("/delagent ", StringComparison.Ordinal)
                                 || eaCmd == "/removeagent" || eaCmd.StartsWith("/removeagent ", StringComparison.Ordinal):
                {
                    var res = TuiConfigCommands.RunInteractive(userInput);
                    if (res.Ok)
                    {
                        MuxConsole.WriteSuccess(res.Message);
                        SwarmConfig = LoadSwarm();
                    }
                    else MuxConsole.WriteWarning(res.Message);
                    break;
                }

                case "/update":
                {
                    // Session-agnostic process-level self-update (Scope.Both): runs identically at the
                    // menu and in-session. Downloads the latest release, verifies its published SHA256,
                    // replaces changed shipped files (user configs/sessions/memory preserved), and if the
                    // binary itself changed, stages it and relaunches to finish the swap.
                    var (staged, msg) = await MuxSwarm.State.SelfUpdater.RunAsync(line => MuxConsole.WriteInfo(line));
                    MuxConsole.WriteInfo(msg);
                    if (staged)
                    {
                        MuxConsole.WriteWarning("Mux-Swarm must restart to finish applying the update. Restarting...");
                        MuxSwarm.State.Relauncher.RestartNow(() => MuxConsole.DisableDockedFooter());
                    }
                    break;
                }

                case var shareCmd when Engine.Share.ShareCommand.Matches(shareCmd):
                    // Session-agnostic like /daemon: sharing mirrors whatever the TUI shows.
                    await Engine.Share.ShareCommand.RunAsync(userInput);
                    break;

                case var dmnCmd when dmnCmd == "/daemon" || dmnCmd.StartsWith("/daemon ", StringComparison.Ordinal)
                                  || dmnCmd == "/da" || dmnCmd.StartsWith("/da ", StringComparison.Ordinal):
                {
                    // /daemon is session-AGNOSTIC: it controls process-level background triggers
                    // (DaemonRunner) that do not depend on any live session, so it runs at the menu
                    // exactly as it does in-session (via MetaCommandDispatch). EnsureRunner lazily
                    // starts the daemon and needs MCP tools; the background MCP init may not have
                    // landed yet at the menu, so make sure it's ready first (idempotent + cheap).
                    await EnsureMcpReadyAsync();
                    MuxSwarm.State.DaemonCommand.Run(userInput);
                    // /daemon commits its status panel through the frame transcript but has no
                    // follow-up prompt (unlike /setmodel), so nothing re-presents the frame before
                    // the next input line. Force one present so the panel is painted, not swallowed.
                    MuxConsole.TuiForceRedraw();
                    break;
                }

                case "/logs":
                    LogsCommand.Run();
                    break;

                case var extCmd when Engine.Extensions.ExtensionCommands.Match(extCmd) is not null:
                {
                    // Extension command at the menu. There is no agent here, so a returned prompt is
                    // shown instead of sent; run the command inside a session to send it.
                    var outcome = await Engine.Extensions.ExtensionCommands.RunAsync(userInput, GetOrResetCts().Token);
                    if (outcome.Prompt is { } extPrompt)
                        MuxConsole.WriteMuted($"This command sends a prompt to the agent. Start a session (/agent) and run it there. Prompt: {extPrompt}");
                    break;
                }

                default:
                    if (userInput.StartsWith("/", StringComparison.Ordinal))
                    {
                        // Slash-anywhere symmetry: a SESSION-native command typed at the menu has
                        // no live session to act on. Warn that it needs an active session instead
                        // of the generic "unknown command", so the user knows to launch one first.
                        var menuCmd = userInput.Split(' ', 2)[0];
                        if (TuiCommands.IsAvailableInSession(menuCmd))
                            MuxConsole.WriteWarning($"'{menuCmd}' only runs inside an active session. Launch one first (e.g. /agent, /swarm, /teams).");
                        else
                        {
                            // Typo-tolerant recovery: rank the catalog by prefix/subsequence/bounded
                            // edit distance and lead with a "Did you mean" instead of a dead end.
                            var near = MuxSwarm.Engine.Tui.CommandSuggest.Suggest(menuCmd);
                            if (near.Count > 0)
                                MuxConsole.WriteWarning($"Unknown command '{menuCmd}'. Did you mean {string.Join(" or ", near)}? (/help lists all)");
                            else
                                MuxConsole.WriteWarning($"Unknown command '{menuCmd}'. Type /help.");
                        }
                    }
                    else
                    {
                        // Plain text at the TOP-LEVEL MENU is not sent to a model - most harnesses
                        // drop users straight into an agent, so say explicitly that Mux has a menu
                        // control plane and a session control plane, and how to start talking.
                        var near = MuxSwarm.Engine.Tui.CommandSuggest.Suggest(userInput, max: 1, strict: true);
                        string hint = near.Count > 0 ? $" (or did you mean {near[0]}?)" : "";
                        MuxConsole.WriteMuted($"This is the main menu - text here isn't sent to an agent. /agent starts a session; /help lists commands.{hint}");
                    }
                    break;
            }
        }
        
        if (DaemonRunner != null)
            await DaemonRunner.DisposeAsync();
        
        return Environment.ExitCode;
    }
    
    private string LoadSingleAgentModel()
    {
        if (!string.IsNullOrEmpty(_cliModelOverride))
            return _cliModelOverride;

        if (SingleAgentOrchestrator.AgentDef != null)
        {
            var agentModels = Common.LoadAgentModels();
            if (agentModels.TryGetValue(SingleAgentOrchestrator.AgentDef.Name, out var model))
                return model;
        }

        if (File.Exists(MultiAgentOrchestrator.SwarmConfPath))
        {
            var json = File.ReadAllText(MultiAgentOrchestrator.SwarmConfPath);
            var swarm = JsonSerializer.Deserialize<SwarmConfig>(json);

            if (swarm?.SingleAgent != null && !string.IsNullOrEmpty(swarm.SingleAgent.Model))
                return swarm.SingleAgent.Model;
        }

        MuxConsole.WriteWarning("No model resolved for the selected lead agent. Check swarm.json configuration.");
        return string.Empty;
    }

    /// <summary>
    /// Run the ACP (Zed Agent Client Protocol) adapter. Each ACP session maps to one
    /// interactive single-agent loop, fed by an <see cref="AcpInputReader"/>
    /// (installed as InputOverride) and observed via MuxConsole.AcpSink. Blocks until the
    /// client closes stdin.
    /// </summary>
    private async Task<int> RunAcpAsync()
    {
        var server = new AcpServer(
            version: Version,
            // Model selector for ACP clients' /models: current = the resolved single-agent
            // model, available = the distinct model ids configured across swarm.json. Setting
            // it applies a CLI-style model override for the next session/turn.
            modelsProvider: () =>
            {
                string current = LoadSingleAgentModel();
                var available = Common.LoadAgentModels().Values
                    .Where(m => !string.IsNullOrEmpty(m))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                return (current, (IReadOnlyList<string>)available);
            },
            setModel: m => { if (!string.IsNullOrWhiteSpace(m)) _cliModelOverride = m; },
            runSession: async (reader, resume) =>
            {
                var model = LoadSingleAgentModel();
                var acpCts = GetOrResetCts();
                ServeMode.ActiveMode = "agent";
                var handle = InteractiveSessionRegistry.Create(
                    "agent", SingleAgentOrchestrator.AgentDef?.Name ?? "agent");
                try
                {
                    handle.ChatTask = SingleAgentOrchestrator.ChatAgentAsync(
                        client: CreateLeadChatClient(model),
                        acpCts.Token,
                        maxIterations: 3,
                        mcpTools: McpTools,
                        continuous: ContinuousExec,
                        autoCompactTokenThreshold: SwarmConfig?.CompactionAgent?.AutoCompactTokenThreshold,
                        minDelaySeconds: (uint)MinContDelay!,
                        showToolResultCalls: _showToolCallResults,
                        shouldPlan: ShouldPlan,
                        chatClientFactory: modelId => CreateChatClient(modelId),
                        resumedSession: resume?.Data,
                        // New ACP sessions pass Dir too: it fixes the Sessions folder name to the ACP session id.
                        resumedSessionDir: resume?.Dir,
                        allowSubAgents: AllowSubagents,
                        allowParallelSubAgents: AllowParallelSubAgents,
                        interactiveHandle: handle,
                        leadClientFactory: modelId => CreateLeadChatClient(modelId),
                        deferMcp: true);
                    await handle.ChatTask;
                }
                finally
                {
                    ServeMode.ActiveMode = "interactive";
                    InteractiveSessionRegistry.Remove(handle);
                }
            });
        await server.RunAsync();
        return 0;
    }

    private record ParsedArgs(
        string? Goal,
        bool Continuous,
        bool Parallel,
        int MaxParallelism,
        string? GoalId,
        uint MinDelay,
        uint PersistInterval,
        uint SessionRetention,
        bool ProdMode,
        bool? McpStrictOverride,
        bool? DockerExecOverride,
        string? ReportSessionId,
        bool ReportAll,
        string AgentName,
        int? ServePort,
        int? TelemetryPort,
        bool DaemonMode,
        bool AcpMode,
        bool UpdateMode,
        string? SelfTestSelector
    );

    private static string? NextValue(string[] args, ref int i)
        => (i + 1 < args.Length) ? args[++i] : null;

    private static bool? NextBool(string[] args, ref int i)
    {
        var v = (i + 1 < args.Length) ? args[i + 1] : null;
        if (v != null && bool.TryParse(v, out var b)) { i++; return b; }
        return null;
    }

    /// <summary>The mode-entry command (e.g. "/agent", "/swarm") to auto-run as the first
    /// interactive input, set by startup mode flags. Null = land at the menu as usual.</summary>
    private static string? _startupCommand;
    /// <summary>Sandbox backend from --sandbox, applied to Config after load. Null = leave config as-is.</summary>
    private static string? _startupSandboxBackend;
    /// <summary>Agent name from --agent, applied when booting into a startup /agent session.</summary>
    private static string? _startupAgentName;

    /// <summary>
    /// Tokenize <paramref name="startupArgs"/> (a single config string) and prepend the tokens
    /// before the real argv. Honors simple double-quoted groups so a quoted value with spaces
    /// survives. Returns the original argv unchanged when there are no startup args.
    /// </summary>
    internal static string[] MergeStartupArgs(string? startupArgs, string[] argv)
    {
        if (string.IsNullOrWhiteSpace(startupArgs)) return argv;
        var tokens = TokenizeArgString(startupArgs);
        if (tokens.Count == 0) return argv;
        var merged = new string[tokens.Count + argv.Length];
        tokens.CopyTo(merged, 0);
        argv.CopyTo(merged, tokens.Count);
        return merged;
    }

    /// <summary>Split a shell-like argument string into tokens, respecting double quotes.</summary>
    internal static List<string> TokenizeArgString(string s)
    {
        var tokens = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool inQuotes = false;
        foreach (char c in s)
        {
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (sb.Length > 0) { tokens.Add(sb.ToString()); sb.Clear(); }
            }
            else sb.Append(c);
        }
        if (sb.Length > 0) tokens.Add(sb.ToString());
        return tokens;
    }

    /// <summary>
    /// Adds the resolved workspace root to the native Filesystem AllowedPaths when
    /// executionLimits.autoAllowWorkspace is true (default). Idempotent + best-effort: the path is
    /// canonicalized and only appended when not already present (case-insensitive on Windows). Skips
    /// silently when disabled, when the workspace resolves to the install/base dir (nothing project-
    /// specific to allow), or on any error. Keeps the interactive @-index root and the file tools'
    /// writable root in sync so "launch in a project, edit it" works with zero config.
    /// </summary>
    private static void MaybeAutoAllowWorkspace()
    {
        try
        {
            Config.Filesystem ??= new FilesystemConfig();
            Config.Filesystem.AllowedPaths ??= new List<string>();
            ApplyAutoAllowWorkspace(
                Config.Filesystem.AllowedPaths,
                ExecutionLimits.Current.AutoAllowWorkspace,
                PlatformContext.WorkspaceIsInstallDir,
                PlatformContext.WorkspaceRoot,
                Directory.Exists);
        }
        catch { /* best-effort; never block startup */ }
    }

    /// <summary>
    /// Pure logic for <see cref="MaybeAutoAllowWorkspace"/> (seams injected for testing). Appends the
    /// resolved workspace root to <paramref name="allowedPaths"/> when auto-allow is enabled, the
    /// workspace is not the install/base dir, the dir exists, and it is not already present
    /// (case-insensitive on Windows). Mutates the list in place; returns true if a path was added.
    /// </summary>
    internal static bool ApplyAutoAllowWorkspace(
        List<string> allowedPaths, bool enabled, bool workspaceIsInstallDir,
        string workspaceRoot, Func<string, bool> dirExists)
    {
        if (!enabled) return false;
        if (workspaceIsInstallDir) return false; // nothing project-specific to grant

        string ws;
        try { ws = System.IO.Path.GetFullPath(workspaceRoot); }
        catch { return false; }
        if (!dirExists(ws)) return false;

        var cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string Norm(string p)
        {
            try { return System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(p)); }
            catch { return p; }
        }
        var target = Norm(ws);
        if (allowedPaths.Any(p => string.Equals(Norm(p), target, cmp)))
            return false; // already allowed

        allowedPaths.Add(ws);
        return true;
    }

    private static ParsedArgs ParseArgs(string[] args)
    {
        string? goal = null;
        bool continuous = false;
        bool parallel = false;
        int maxParallelism = 4;
        string? goalId = null;
        uint minDelay = 300;
        uint persistInterval = 60;
        uint sessionRetention = 0;   // 0 = keep every session; pruning is opt-in via --session-retention
        bool prodMode = false;
        int? telemetryPort = null;
        bool? mcpStrictOverride = null;
        bool? dockerExecOverride = null;
        string? reportSessionId = null;
        bool reportAll = false;
        string? agentName = null;
        bool daemonMode = false;
        bool acpMode = false;
        bool updateMode = false;
        string? selfTestSelector = null;


        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];

            if (!a.StartsWith("-", StringComparison.Ordinal) && goal == null)
            {
                goal = Common.ReadGoalValue(a);
                continue;
            }

            switch (a.ToLowerInvariant())
            {
                // Command-line --help/-h exits early in Program.Main; this only handles StartupArgs.
                case "--help":
                case "-h":
                    MuxConsole.PrintHelp(Help.HelpText);
                    Environment.Exit(0);
                    break;

                case "--continuous":
                    continuous = true;
                    break;

                case "--parallel":
                    parallel = true;
                    break;

                case "--max-parallelism":
                    if (Common.TryNextUInt(args, ref i, out var mp)) maxParallelism = (int)mp;
                    break;

                case "--prod":
                    prodMode = true;
                    break;

                case "--stdio":
                    MuxConsole.StdioMode = true;
                    break;
                case "--acp":
                    // ACP (Zed Agent Client Protocol) adapter. Routes structured events to the
                    // ACP sink (JSON-RPC over stdio) instead of NDJSON; StdioMode keeps the
                    // orchestrators on their machine-output path while AcpActive diverts it.
                    acpMode = true;
                    MuxConsole.StdioMode = true;
                    MuxConsole.AcpActive = true;
                    break;
                case "--delimiter":
                    var delim = NextValue(args, ref i);
                    CliCmdUtils.HandleSetMultiLineDelimiter(delim);
                    break;
                case "--goal":
                    {
                        var v = NextValue(args, ref i);
                        if (!string.IsNullOrWhiteSpace(v))
                            goal = Common.ReadGoalValue(v);
                        break;
                    }

                case "--goal-id":
                    goalId = NextValue(args, ref i);
                    break;

                case "--model":
                    {
                        var modelOverride = NextValue(args, ref i);
                        if (!string.IsNullOrWhiteSpace(modelOverride))
                            _cliModelOverride = modelOverride;
                        break;
                    }

                case "--min-delay":
                    if (Common.TryNextUInt(args, ref i, out var md)) minDelay = md;
                    break;

                case "--persist-interval":
                    if (Common.TryNextUInt(args, ref i, out var pi)) persistInterval = pi;
                    break;

                case "--session-retention":
                    if (Common.TryNextUInt(args, ref i, out var sr)) sessionRetention = sr;
                    break;

                case "--watchdog":
                    _watchDogEnabled = true;
                    break;

                case "--mcp-strict":
                    mcpStrictOverride = NextBool(args, ref i) ?? true;
                    break;

                case "--docker-exec":
                    dockerExecOverride = NextBool(args, ref i) ?? true;
                    break;
                case "--sandbox":
                    _startupSandboxBackend = (i + 1 < args.Length) ? args[++i] : "docker";
                    break;
                case "--agent":
                    var an = NextValue(args, ref i);
                    if (!string.IsNullOrWhiteSpace(an))
                    {
                        agentName = an;
                        // Interactive: pick this agent AND boot into a single-agent session
                        // (unless another startup mode was explicitly requested). For a
                        // goal-driven (--goal) or machine run, AgentName alone is used downstream.
                        _startupCommand ??= "/agent";
                        _startupAgentName = an;
                    }
                    break;
                
                case "--plan":
                    ShouldPlan = true;
                    break;
                case "--mini":
                    _cliMini = true;
                    break;
                case "--ultra":
                case "--ultraplan":
                    UltraMode = true;
                    ShouldPlan = true;
                    if (Config.Ultra.AutoSubAgents)
                        AllowParallelSubAgents = true;
                    SplitContextShare = true;   // parity with /ultra: context sharing armed by default
                    break;
                case "--classic":
                    _cliRenderModeOverride = "classic";
                    break;
                case "--tui":
                    _cliRenderModeOverride = "tui";
                    break;
                case "--giga":
                    // Dynamic team/workflow orchestration (parity with /giga).
                    GigaMode = true;
                    if (Config.Ultra.AutoSubAgents)
                        AllowParallelSubAgents = true;
                    SplitContextShare = true;   // parity with /giga: context sharing armed by default
                    break;
                case "--sub":
                case "--subagents":
                    // Enable single-agent delegation to sub-agents (parity with /sub).
                    AllowSubagents = true;
                    break;
                case "--psub":
                case "--parasubagents":
                    // Enable parallel sub-agent delegation (parity with /psub).
                    AllowParallelSubAgents = true;
                    break;
                case "--verbose":
                    // Verbose MCP/init logging (parity with /verbose).
                    _verboseToggle = true;
                    break;
                case "--swarm":
                    _startupCommand = "/swarm";
                    break;
                case "--pswarm":
                    _startupCommand = "/pswarm";
                    break;
                case "--stateless":
                    _startupCommand = "/stateless";
                    break;
                case "--teams":
                    _startupCommand = "/teams";
                    break;
                case "--agent-mode":
                    // Boot straight into a single-agent session (parity with /agent). Combine
                    // with --agent <name> to also pick which agent drives it.
                    _startupCommand = "/agent";
                    break;
                case "--clear":
                    Console.Clear();
                    break;

                case "--report":
                    {
                        var v = NextValue(args, ref i);
                        // If next value looks like another flag or is missing, report all
                        if (v == null || v.StartsWith("-", StringComparison.Ordinal))
                        {
                            if (v != null) i--; // put it back
                            reportAll = true;
                        }
                        else
                        {
                            reportSessionId = v;
                        }
                        break;
                    }
                case "--provider":
                    {
                        var v = NextValue(args, ref i);
                        if (v != null && !v.StartsWith("-", StringComparison.Ordinal))
                        {
                            var config = LoadConfig(configPath: ConfigPath);
                            var match = config.LlmProviders.FirstOrDefault(p =>
                                p.Name.Equals(v, StringComparison.OrdinalIgnoreCase));

                            if (match != null)
                            {
                                ActiveProvider = match;
                                MuxConsole.WriteSuccess($"Provider set to: {match.Name}");
                            }
                            else
                            {
                                MuxConsole.WriteWarning($"No provider found matching: {v}");
                            }
                        }
                        else
                        {
                            if (v != null) i--;
                            MuxConsole.WriteWarning("--provider requires a name (e.g. --provider ollama)");
                        }
                        break;
                    }
                case "--cfg":
                case "--swarmcfg":
                    NextValue(args, ref i); //handled in program bootstrap
                    break;
                case "--workspace":
                case "--ws":
                    var wsPath = NextValue(args, ref i);
                    if (!string.IsNullOrWhiteSpace(wsPath))
                    {
                        try { PlatformContext.WorkspaceRoot = wsPath; }
                        catch { MuxConsole.WriteWarning($"Invalid --workspace path: {wsPath}"); }
                    }
                    break;
                case "--workflow":
                case "--wf":
                    var wfPath = NextValue(args, ref i);
                    if (!string.IsNullOrWhiteSpace(wfPath))
                    {
                        var wf = WorkflowHelper.Load(wfPath);
                        MuxConsole.WriteSuccess($"Loaded workflow: {wf.Name} ({wf.Steps.Count} steps)");
                        WorkflowHelper.RunWorkflow(wf);
                    }
                    break;
                case "--serve":
                    if (Common.TryNextUInt(args, ref i, out var sp)) ServePort = (int)sp;
                    else ServePort = 6723;
                    break;
                case "--bind":
                    // Process-only listen address (e.g. a loopback-only child serve); config is untouched.
                    var bindAddr = NextValue(args, ref i);
                    if (!string.IsNullOrWhiteSpace(bindAddr) && !bindAddr.StartsWith("-", StringComparison.Ordinal))
                        ServeBindOverride = bindAddr.Trim();
                    else
                    {
                        if (bindAddr != null) i--;
                        MuxConsole.WriteWarning("--bind requires an address (e.g. --bind 127.0.0.1)");
                    }
                    break;
                case "--telemetry":
                    // Standalone telemetry dashboard (parity with /telemetry). Optional port.
                    telemetryPort = Common.TryNextUInt(args, ref i, out var tport) && tport is > 0 and < 65536
                        ? (int)tport : Engine.Telemetry.TelemetryServer.DefaultPort;
                    break;
                case "--daemon":
                    daemonMode = true;
                    break;
                case "--update":
                    updateMode = true;
                    break;
                case "--selftest":
                    // Optional comma-separated check list; a following flag is not a selector.
                    selfTestSelector = (i + 1 < args.Length && !args[i + 1].StartsWith("-", StringComparison.Ordinal))
                        ? args[++i] : "all";
                    break;
                case "--register":
                    MuxConsole.EndQuietStartup();   // do-and-exit: show its result
                    ServiceRegistration.Register(args);
                    Environment.Exit(0);
                    break;
                case "--remove":
                    MuxConsole.EndQuietStartup();
                    ServiceRegistration.Remove();
                    Environment.Exit(0);
                    break;
                default:
                    if (a.StartsWith("-", StringComparison.Ordinal))
                        MuxConsole.WriteWarning($"Unknown flag: {a}");
                    break;
            }
        }

        return new ParsedArgs(
            goal,
            continuous,
            parallel,
            maxParallelism,
            goalId,
            minDelay,
            persistInterval,
            sessionRetention,
            prodMode,
            mcpStrictOverride,
            dockerExecOverride,
            reportSessionId,
            reportAll,
            agentName,
            ServePort,
            telemetryPort,
            daemonMode,
            acpMode,
            updateMode,
            selfTestSelector
        );
    }

    private static string ResolveConfigValue(string value, string baseDir)
    {
        if (string.IsNullOrEmpty(value)) return value;

        value = value.Replace("{BASE_DIR}", baseDir);

        var regex = new System.Text.RegularExpressions.Regex(@"\{([A-Z_][A-Z0-9_]*)\}");
        value = regex.Replace(value, m =>
        {
            var envName = m.Groups[1].Value;
            return Environment.GetEnvironmentVariable(envName) ?? m.Value;
        });

        return value;
    }

    private static Dictionary<string, string> ResolveEnvVariables(
        Dictionary<string, string?>? env,
        string baseDir,
        string serverName,
        bool verbose = true)
    {
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (env == null || env.Count == 0) return resolved;

        foreach (var (key, rawValue) in env)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;

            var value = ResolveConfigValue(rawValue ?? string.Empty, baseDir).Trim();

            if (value.Length == 0)
            {
                resolved[key] = "";
                if (verbose) MuxConsole.WriteWarning($"{serverName} env '{key}' is empty.");
                continue;
            }

            var envVarLookup = Environment.GetEnvironmentVariable(value);
            if (!string.IsNullOrEmpty(envVarLookup))
            {
                resolved[key] = envVarLookup;

                if (verbose)
                    MuxConsole.WriteMuted($"{serverName} '{key}' sourced from env var '{value}' ({MaskSecret(envVarLookup)}).");

                continue;
            }

            resolved[key] = value;

            if (verbose)
            {
                if (Common.LooksLikeEnvVarName(value))
                    MuxConsole.WriteWarning($"{serverName} env '{key}' looks like env-var name '{value}', but it is not set. Treating as literal.");

                if (LooksLikePath(value))
                    MuxConsole.WriteWarning($"{serverName} env '{key}' resolved to something that looks like a filesystem path. Check config.");

                MuxConsole.WriteMuted($"{serverName} '{key}' using literal value ({MaskSecret(value)}).");
            }
        }

        return resolved;
    }

    private static bool LooksLikePath(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;

        if (System.Text.RegularExpressions.Regex.IsMatch(s, @"^[A-Za-z]:\\"))
            return true;

        if (s.StartsWith("/", StringComparison.Ordinal))
            return true;

        if (s.StartsWith("\\\\", StringComparison.Ordinal))
            return true;

        if (s.Contains(Path.PathSeparator) && (s.Contains("\\") || s.Contains("/")))
            return true;

        return false;
    }

    private static string MaskSecret(string s)
    {
        if (string.IsNullOrEmpty(s)) return "<empty>";
        if (s.Length <= 6) return "<redacted>";
        return $"{s[..2]}***{s[^2..]} (len={s.Length})";
    }

    /// <summary>
    /// Rebuilds the enabled ChromaDB server's args from <c>filesystem.chromaDbPath</c> (creating the directory),
    /// so every start uses the current bundled args, including the pydantic pin. Without a path, only the old
    /// unpinned default args are upgraded; custom args are left alone.
    /// </summary>
    internal static void ApplyChromaDbPath(AppConfig config)
    {
        if (!config.McpServers.TryGetValue("ChromaDB", out var chromaCfg) || !chromaCfg.Enabled) return;

        if (string.IsNullOrEmpty(config.Filesystem?.ChromaDbPath))
        {
            string[] oldDefault = ["chroma-mcp", "--client-type", "persistent", "--data-dir", "chroma-db"];
            if (chromaCfg.Args is { } args && args.SequenceEqual(oldDefault))
                chromaCfg.Args = MuxSwarm.Setup.McpServerDefaults.ChromaArgs("chroma-db");
            return;
        }

        Directory.CreateDirectory(config.Filesystem.ChromaDbPath);
        chromaCfg.Args = MuxSwarm.Setup.McpServerDefaults.ChromaArgs(config.Filesystem.ChromaDbPath);
    }

    /// <summary>Problems from the last <see cref="LoadExtensions"/> (manifest and process start), for <c>/extensions</c>.</summary>
    internal static IReadOnlyList<string> ExtensionProblems { get; private set; } = [];

    /// <summary>
    /// Start the file watchers once, when something needs them: file_changed events for the web UI / stdio
    /// clients (never the model; ACP has its own edit locations) or post-edit LSP diagnostics (any mode).
    /// Called at startup and after a config refresh, so turning <c>lsp</c> on later also starts them.
    /// </summary>
    internal static void EnsureFileTracker()
    {
        if (FileChangeTracker.Shared != null) return;
        bool fileEvents = MuxConsole.StdioMode && !MuxConsole.AcpActive && Config.Serve.FileEvents;
        if (!fileEvents && Config.Lsp is not { Enabled: true, DiagnosticsOnWrite: true }) return;
        var tracker = new FileChangeTracker((path, change, tool) =>
        {
            if (fileEvents) MuxConsole.EmitFileChanged(path, change, tool);
            Engine.Lsp.LspWriteDiagnostics.OnFileChanged(path, change);
        });
        tracker.Ignore(Config.Serve.FileEventsIgnore);
        tracker.Exclude(FileChangeTracker.OwnStateDirs(PlatformContext.BaseDirectory,
            Config.Filesystem.SessionsPath, Config.Filesystem.KnowledgeGraphPath, Config.Filesystem.ChromaDbPath));
        tracker.Start(new[] { PlatformContext.WorkspaceRoot, Config.Filesystem.SandboxPath }
            .Concat(Config.Filesystem.AllowedPaths ?? []));
        FileChangeTracker.Shared = tracker;
    }

    /// <summary>Whether extensions were on when they were loaded last. The config is read again for each session, the extensions are not.</summary>
    internal static bool ExtensionsLoaded { get; private set; }

    /// <summary>
    /// (Re)load extensions from <c>extensions</c> in config.json and report problems (unless
    /// <paramref name="quiet"/>, used by the <c>/extensions</c> panel, which shows them itself). With
    /// <paramref name="announce"/> it also prints a one-line summary (used by <c>/refresh</c>).
    /// Re-applies <c>console.theme</c> so edited extension themes take effect and a theme whose
    /// extension is gone falls back to the default.
    /// </summary>
    internal static void LoadExtensions(bool announce, bool quiet = false)
    {
        Engine.Extensions.ExtensionRegistry.Result result;
        List<string> problems;
        lock (Engine.Extensions.ExtensionHub.Gate)   // the web UI's file watcher restarts single processes
        {
            if (Config.Extensions.Enabled) Engine.Extensions.ExtensionGallery.RefreshAll();
            result = Engine.Extensions.ExtensionHub.Load(Config);
            ExtensionsLoaded = Config.Extensions.Enabled;
            var trusted = Engine.Extensions.ExtensionHub.Trusted(Config);
            var unsandboxed = new HashSet<string>(Config.Extensions.Unsandboxed ?? [], StringComparer.Ordinal);
            problems = result.Problems.Concat(Engine.Extensions.ExtensionHost.Restart(result.Extensions, trusted, unsandboxed, Config.Sandbox,
                Config.Extensions.Agents)).ToList();
        }
        ExtensionProblems = problems;
        if (!quiet) foreach (var problem in problems) MuxConsole.WriteWarning($"Extension: {problem}");
        Theme.Set(Theme.Find(Config.Console.Theme) ?? Theme.Default);
        // Open web UIs re-fetch /api/themes and swap extension CSS live.
        Engine.ServeMode.EmitEvent(new { type = "ui_themes_changed" });
        Engine.ServeMode.EmitTransient(new { type = "ui_apps_changed" });
        if (announce && Config.Extensions.Enabled)
            MuxConsole.WriteMuted($"Extensions: {result.Extensions.Count} loaded, {result.Themes.Count} theme(s), " +
                                  $"{Engine.Extensions.ExtensionHost.Running.Count} process(es).");
    }

    public static async Task<bool> InitMcpServersAsync(AppConfig config)
    {
        // Dispose any previously-connected MCP clients before rebuilding. On a reload/refresh this method
        // reconnects every enabled server and reassigns McpClients[name]; without disposing the old clients
        // first, each refresh LEAKED the prior subprocess (e.g. repeated /refresh spawned a new npx server
        // per call, orphaning the old ones). Dispose is best-effort per client so one hung disposal can't
        // block the whole reconnect.
        if (McpClients.Count > 0)
        {
            foreach (var (_, oldClient) in McpClients.ToArray())
            {
                try { await oldClient.DisposeAsync(); }
                catch { /* best-effort: subprocess may already be dead */ }
            }
            McpClients.Clear();
        }

        McpTools = new List<McpClientTool>();
        ToolCatalog.PublishExternal(Array.Empty<AITool>(), loading: true);

        var baseDir = PlatformContext.BaseDirectory;

        // Patch storage paths from config before server init
        ApplyChromaDbPath(config);

        if (!string.IsNullOrEmpty(config.Filesystem?.KnowledgeGraphPath))
        {
            var kgDir = Path.GetDirectoryName(config.Filesystem.KnowledgeGraphPath);
            if (!string.IsNullOrEmpty(kgDir))
                Directory.CreateDirectory(kgDir);

            if (config.McpServers.TryGetValue("Memory", out var memCfg) && memCfg.Enabled)
            {
                memCfg.Env ??= new Dictionary<string, string?>();
                memCfg.Env["MEMORY_FILE_PATH"] = config.Filesystem.KnowledgeGraphPath;
            }
        }

        // Native markers and legacy Filesystem/REPL definitions are intentionally not MCP
        // connections. Keep startup and diagnostics on the same replacement predicate.
        var enabledServers = config.McpServers
            .Where(kvp => kvp.Value.Enabled && !NativeToolRegistry.ReplacesMcpEntry(kvp.Value))
            .ToList();
        int enabledCount = enabledServers.Count;

        // Connect to enabled servers concurrently but THROTTLED: an unbounded
        // Task.WhenAll over ~14 stdio servers spawns every subprocess at once
        // (uvx/npx/python package resolution + imports), and that spawn storm
        // saturates CPU/disk/thread pool right as the TUI paints and any startup
        // prompt reads keys - the whole app feels sluggish. A gate of 8 (with the
        // StartupThreads pool floor) keeps the pipeline full - spawns are mostly
        // I/O-bound waits - without hurting key echo; measured on 11 servers: gate 4
        // = 4.3 s, 8 = 3.1 s, 11 = 2.9 s but p90 key echo 32 -> 70 ms. Shared collections are still populated
        // sequentially after the gather to avoid races on McpClients / McpTools.
        // Success is logged only (no console output); failures are reported to
        // the console inside ConnectMcpServerAsync.
        using var connectGate = new SemaphoreSlim(McpConnectConcurrency);
        var results = await Task.WhenAll(
            enabledServers.Select(async kvp =>
            {
                await connectGate.WaitAsync();
                try { return await ConnectMcpServerAsync(kvp.Key, kvp.Value, baseDir, config); }
                finally { connectGate.Release(); }
            }));

        int successCount = 0;
        foreach (var result in results)
        {
            if (result is null)
                continue;

            McpClients[result.Name] = result.Client;
            foreach (var tool in result.Tools)
            {
                ToolCatalog.RegisterExternal(tool, result.Name);
                McpTools?.Add(tool);
            }

            successCount++;
            OtelLogger.Info($"Loaded {result.Tools.Count} tools from {result.Name}{(result.IsHttp ? " (HTTP)" : "")}");
            HookWorker.Emit("mcp_server_connected", summary: result.Name,
                data: [("server", result.Name), ("transport", result.IsHttp ? "http" : "stdio"), ("toolCount", result.Tools.Count)]);
        }

        ToolCatalog.PublishExternal(McpTools ?? new List<McpClientTool>(), loading: false);

        if (VerboseInit)
        {
            foreach (var kvp in config.McpServers)
                if (!kvp.Value.Enabled)
                    MuxConsole.WriteMuted($"Skipping {kvp.Key} (disabled)");
        }

        if (_mcpStrictMode)
            return enabledCount > 0 && successCount == enabledCount;

        // Non-strict: no enabled servers is a valid setup (native tools only), not a failed connection.
        return enabledCount == 0 || successCount > 0;
    }

    /// <summary>MCP servers connected at once during startup (see InitMcpServersAsync).</summary>
    internal const int McpConnectConcurrency = 8;

    private sealed record McpInitResult(string Name, McpClient Client, IReadOnlyList<McpClientTool> Tools, bool IsHttp);

    // Resolve the MCP connect timeout from config with a 5s floor (a sub-5s value would make even a
    // healthy stdio spawn flaky). Non-positive / unset falls back to the AppConfig default (60s).
    private static int McpConnectTimeoutSeconds(AppConfig config)
    {
        int v = config?.McpConnectTimeoutSeconds ?? 90;
        return v <= 0 ? 90 : Math.Max(5, v);
    }

    private static async Task<McpInitResult?> ConnectMcpServerAsync(string name, McpServerConfig serverConfig, string baseDir, AppConfig config)
    {
        try
        {
            if (serverConfig.Type.Equals("http", StringComparison.OrdinalIgnoreCase))
            {
                var urlTemplate = serverConfig.Url ?? "";
                var resolvedUrl = ResolveConfigValue(urlTemplate, baseDir);

                var resolvedEnv = ResolveEnvVariables(serverConfig.Env, baseDir, name, verbose: VerboseInit);

                foreach (var (envKey, envValue) in resolvedEnv)
                {
                    if (string.IsNullOrEmpty(envValue)) continue;
                    resolvedUrl = resolvedUrl.Replace($"${{{envKey}}}", envValue);
                }

                if (resolvedUrl.Contains("${") && VerboseInit)
                    MuxConsole.WriteWarning($"{name} URL still contains unsubstituted tokens: {resolvedUrl}");

                var endpoint = new Uri(resolvedUrl);

                var httpOptions = new HttpClientTransportOptions
                {
                    Name = name,
                    Endpoint = endpoint,
                    AdditionalHeaders = serverConfig.Headers
                };

                var httpTransport = new HttpClientTransport(httpOptions);
                using var httpCts = new CancellationTokenSource(TimeSpan.FromSeconds(McpConnectTimeoutSeconds(config)));
                var httpClientOptions = string.IsNullOrWhiteSpace(serverConfig.ProtocolVersion)
                    ? null
                    : new McpClientOptions { ProtocolVersion = serverConfig.ProtocolVersion };
                var httpClient = await McpClient.CreateAsync(httpTransport, httpClientOptions, cancellationToken: httpCts.Token);

                var httpTools = await httpClient.ListToolsAsync(cancellationToken: httpCts.Token);
                var namedHttpTools = httpTools.Select(t => t.WithName($"{name}_{t.Name}")).ToList();

                return new McpInitResult(name, httpClient, namedHttpTools, IsHttp: true);
            }
            else
            {
                var command = ResolveConfigValue(serverConfig.Command ?? "", baseDir);
                var args = serverConfig.Args?.Select(a => ResolveConfigValue(a, baseDir)).ToArray() ?? Array.Empty<string>();

                // The built-in Playwright server drives the panel's browser so the user can watch it.
                if (name == "Playwright" && config.Serve.Browser is { Enabled: true, Playwright: true } && Engine.Browser.BrowserHost.CanRun(config.Serve.Browser.Engine))
                {
                    // Playwright connects on its first browser tool call; the invoker starts (and on first
                    // use downloads) the browser on that reserved port just before the call runs.
                    args = Engine.Browser.BrowserHost.PlaywrightArgs(args, $"http://127.0.0.1:{Engine.Browser.BrowserHost.ReservedPort}");
                    Engine.Browser.BrowserHost.SharedWithPlaywright = true;
                }

                if (name == "Filesystem" && config.Filesystem?.AllowedPaths?.Count > 0)
                {
                    args = args
                        .Concat(config.Filesystem.AllowedPaths)
                        .ToArray();
                }

                var env = ResolveEnvVariables(serverConfig.Env, baseDir, name, verbose: VerboseInit);

                var stdioOptions = new StdioClientTransportOptions
                {
                    Name = name,
                    Command = command,
                    Arguments = args,
                    EnvironmentVariables = env!,
                    // Swallow raw child stderr into a bounded tail (surfaced via /fix + telemetry
                    // logs) instead of letting it scroll the console mid-startup.
                    StandardErrorLines = line => CaptureMcpStderr(name, line)
                };

                var stdioTransport = new StdioClientTransport(stdioOptions);

                if (VerboseInit)
                {
                    MuxConsole.WriteMuted($"Starting {name}: {command} {string.Join(" ", args)}");
                    foreach (var (k, v) in env)
                        MuxConsole.WriteMuted($"  ENV: '{k}' = '{MaskSecret(v)}'");
                }

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(McpConnectTimeoutSeconds(config)));
                var stdioClientOptions = string.IsNullOrWhiteSpace(serverConfig.ProtocolVersion)
                    ? null
                    : new McpClientOptions { ProtocolVersion = serverConfig.ProtocolVersion };
                var stdioClient = await McpClient.CreateAsync(stdioTransport, stdioClientOptions, cancellationToken: cts.Token);

                var stdioTools = await stdioClient.ListToolsAsync(cancellationToken: cts.Token);
                var namedStdioTools = stdioTools.Select(t => t.WithName($"{name}_{t.Name}")).ToList();

                return new McpInitResult(name, stdioClient, namedStdioTools, IsHttp: false);
            }
        }
        catch (Exception ex)
        {
            McpDegradedServers.Add(name);

            // Console: one intuitive badge line, not the raw exception/stderr spew. Full detail
            // (exception + captured stderr tail) goes to the telemetry plane for /fix and the
            // dashboard Logs tab.
            MuxConsole.WriteWarning(_mcpStrictMode
                ? $"[MCP] {name} unavailable - strict mode will exit if any server fails"
                : $"[MCP] {name} unavailable - continuing without it (details: /fix or /telemetry logs)");

            if (ex.Message.Contains("EACCES", StringComparison.OrdinalIgnoreCase))
            {
                if (PlatformContext.IsWindows)
                {
                    MuxConsole.WriteMuted("  Try running your terminal as Administrator, or reinstall Node.js with the default settings.");
                }
                else if (PlatformContext.IsMac)
                {
                    MuxConsole.WriteMuted("  Try: sudo chown -R $(whoami) ~/.npm");
                    MuxConsole.WriteMuted("  Or reinstall Node via Homebrew: brew install node");
                }
                else
                {
                    MuxConsole.WriteMuted("  Try Running: sudo chown -R $(whoami) ~/.npm ~/.npm-global");
                    MuxConsole.WriteMuted("  Or configure a user-level prefix: npm config set prefix '~/.npm-global'");
                    MuxConsole.WriteMuted($"  Then add to your {(PlatformContext.IsLinux ? "~/.bashrc" : "~/.zshrc")}: export PATH=\"$HOME/.npm-global/bin:$PATH\"");
                }
            }

            OtelLogger.Warn($"MCP connect failed: {name}: {ex.Message}");
            // The error only (no stderr tail: it can echo env values); capped.
            string mcpErr = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
            McpErrors[name] = mcpErr;
            HookWorker.Emit("mcp_server_failed", summary: name, data: [("server", name), ("error", mcpErr)]);
            if (McpStderrTails.TryGetValue(name, out var tail) && !tail.IsEmpty)
                OtelLogger.Warn($"MCP stderr tail [{name}]: {string.Join(" | ", tail)}");
            return null;
        }
    }

    private static void InitLlmProvider()
    {
        if (ActiveProvider != null)
            return;

        var config = LoadConfig(configPath: ConfigPath);

        var provider = config.LlmProviders.FirstOrDefault(p => p.Enabled);
        if (provider == null)
        {
            MuxConsole.WriteWarning("No LLM provider is enabled. Run /setup to configure.");
            return;
        }

        ActiveProvider = provider;

        // CLIProxyAPI sidecar provider: its bearer key lives in a persisted file and is exported to
        // the env var lazily at sidecar spawn. Export it from disk NOW (cheap, no spawn) so the
        // env-var check below passes - otherwise every launch after /login warns + prompts for a key
        // that is never user-supplied. The sidecar itself is still started lazily on first request.
        if (string.Equals(provider.ApiKeyEnvVar, CliProxyManager.ClientKeyEnvVar, StringComparison.Ordinal))
        {
            CliProxyManager.ExportPersistedKey();
            // Adopt (or start) the sidecar now, in the background: the first session would otherwise wait
            // 0.5-1 s for it on its own thread (CreateChatClient). Its result is used by EnsureRunningAsync.
            CliProxyManager.StartWarmup();
        }

        if (!string.IsNullOrWhiteSpace(provider.ApiKeyEnvVar))
        {
            var apiKeyValue = Environment.GetEnvironmentVariable(provider.ApiKeyEnvVar);
            if (string.IsNullOrWhiteSpace(apiKeyValue))
                PromptForApiKey(provider.ApiKeyEnvVar);

            // MuxConsole.WriteMuted($"API key: {MaskSecret(apiKeyValue)}");
        }

        var rawEndpoint = provider.Endpoint ?? "";
        var normalizedEndpoint = NormalizeOpenAiEndpoint(rawEndpoint);

        MuxConsole.WriteInfo($"Provider: {provider.Name}");
        MuxConsole.WriteInfo($"Endpoint: {normalizedEndpoint}");
        OtelLogger.Info($"Initialized LLM Provider: {provider.Name}, endpoint is {normalizedEndpoint}");
    }

    /// <summary>The missing-API-key prompt: how to set it, then a hidden prompt for this session. Shown in full even
    /// during quiet startup (it is interactive); quiet startup resumes afterwards.</summary>
    internal static void PromptForApiKey(string envVar)
    {
        // An interactive prompt: show every instruction line and the confirmation, then resume quiet startup.
        bool quiet = MuxConsole.QuietStartup;
        MuxConsole.EndQuietStartup();
        MuxConsole.WriteWarning($"API key env var '{envVar}' is not set.");

        MuxConsole.WriteBody("You can:");
        if (PlatformContext.IsWindows)
        {
            MuxConsole.WriteMuted($"  1. Set permanently (PowerShell):  [Environment]::SetEnvironmentVariable(\"{envVar}\", \"your-key\", \"User\")");
            MuxConsole.WriteMuted($"     Or (cmd):  setx {envVar} \"your-key\"");
        }
        else
        {
            MuxConsole.WriteMuted($"  1. Set permanently:  echo 'export {envVar}=\"your-key\"' >> ~/.{(PlatformContext.IsMac ? "zshrc" : "bashrc")}");
        }
        MuxConsole.WriteBody("  2. Set it for this session only:");
        var input = MuxConsole.Prompt("Paste API key (hidden) or press Enter if no key is necessary", secret: true);
        if (!string.IsNullOrEmpty(input))
        {
            Environment.SetEnvironmentVariable(envVar, input, EnvironmentVariableTarget.Process);
            MuxConsole.WriteSuccess("API key set for this session.");
        }
        else
        {
            MuxConsole.WriteWarning("No API key provided. LLM Invocations may fail unless no key is needed.");
        }
        MuxConsole.QuietStartup = quiet;
    }

    private static string NormalizeOpenAiEndpoint(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            throw new ArgumentException("Endpoint is empty.");

        var uri = new Uri(endpoint.Trim().TrimEnd('/'));

        var segs = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .ToList();

        static bool EndsWith(List<string> s, params string[] tail)
        {
            if (s.Count < tail.Length) return false;
            for (int i = 0; i < tail.Length; i++)
            {
                if (!s[s.Count - tail.Length + i].Equals(tail[i], StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        if (EndsWith(segs, "chat", "completions"))
            segs.RemoveRange(segs.Count - 2, 2);
        else if (EndsWith(segs, "responses"))
            segs.RemoveAt(segs.Count - 1);
        else if (EndsWith(segs, "completions"))
            segs.RemoveAt(segs.Count - 1);

        var builder = new UriBuilder(uri)
        {
            Path = "/" + string.Join('/', segs),
            Query = "",
            Fragment = ""
        };

        return builder.Uri.ToString().TrimEnd('/');
    }

    private static OpenAIClient CreateOpenAiClient()
    {
        if (ActiveProvider == null)
            InitLlmProvider();

        var provider = ActiveProvider ?? LoadConfig(configPath: ConfigPath).LlmProviders.FirstOrDefault(p => p.Enabled);

        var apiKey = !string.IsNullOrWhiteSpace(provider?.ApiKeyEnvVar)
            ? Environment.GetEnvironmentVariable(provider.ApiKeyEnvVar) ?? "no-key"
            : "no-key";

        var normalized = NormalizeOpenAiEndpoint(provider?.Endpoint ?? "https://openrouter.ai/api/v1");
        var opts = new OpenAIClientOptions
        {
            Endpoint = new Uri(normalized),
            NetworkTimeout = TimeSpan.FromSeconds(ExecutionLimits.Current.ActivityTimeoutSeconds)
        };

        if (provider?.Headers?.Count > 0)
        {
            var resolvedHeaders = new Dictionary<string, string>();
            foreach (var kvp in provider.Headers)
                resolvedHeaders[kvp.Key] = Common.ExpandEnvVars(kvp.Value);
            
            opts.AddPolicy(new CustomHeaderPolicy(resolvedHeaders), PipelinePosition.PerCall);
        }

        // CLIProxyAPI Claude-path fixes (internalized from the external cliproxy-filter shim): when the
        // active provider is the local cliproxy sidecar, strip sampling params the Claude/OAuth backend
        // rejects and fold system/developer messages into the first user turn (else the bridge drops them
        // and the agent loses all system context). Gated to Claude/Opus models inside the policy; other
        // models + other providers are untouched.
        if (string.Equals(provider?.ApiKeyEnvVar, CliProxyManager.ClientKeyEnvVar, StringComparison.Ordinal))
            opts.AddPolicy(new CliProxyClaudePolicy(), PipelinePosition.PerCall);

        return new OpenAIClient(new ApiKeyCredential(apiKey), opts);
    }

    public static IChatClient CreateChatClient(string modelId, ChatOptions? chatOptions = null)
        => CreateChatClient(modelId, chatOptions, wrapMidTurnReflection: false, reflectionAgentName: null);

    /// <summary>The /agent (and /resume) lead's client: mid-turn steer (Ctrl+N), reflection and /insight wrappers.
    /// Used at launch and when a model switch rebuilds the lead.</summary>
    internal static IChatClient CreateAgentLeadClient(string modelId)
        => CreateChatClient(modelId, null, wrapMidTurnReflection: true,
            reflectionAgentName: SingleAgentOrchestrator.AgentDef?.Name ?? "Agent", insight: true);

    /// <summary>
    /// Chat client for a lead single-agent session other than /agent (/teams lead, stateless, resume, ACP,
    /// --agent): the plain client plus the /insight line and the mid-turn steer (Ctrl+N). The session checks the client for
    /// <c>InsightClient</c> before promising the agent a context line, so a lead path built elsewhere simply
    /// gets no insight.
    /// </summary>
    public static IChatClient CreateLeadChatClient(string modelId)
        => CreateChatClient(modelId, null, wrapMidTurnReflection: false, reflectionAgentName: null, insight: true);

    /// <summary>
    /// Build a chat client. When <paramref name="wrapMidTurnReflection"/> is true the client is
    /// wrapped (INSIDE the function-invocation middleware) so freshly-gathered deep-memory deltas are
    /// injected on every model<->tool round-trip, not just at user-turn boundaries. Used for the LEAD
    /// single-agent client only; no-op pass-through in standard mode. <paramref name="insight"/> adds only the
    /// /insight line (implied by <paramref name="wrapMidTurnReflection"/>).
    /// </summary>
    public static IChatClient CreateChatClient(string modelId, ChatOptions? chatOptions,
        bool wrapMidTurnReflection, string? reflectionAgentName, bool insight = false)
    {
        // Cap the function-invocation middleware's model->tool round-trips per turn. The default
        // (unbounded-ish SDK default) made long autonomous tool chains stop mid-task with no error
        // surfaced. ExecutionLimits.MaxToolIterationsPerTurn defaults high; <= 0 means unlimited.
        int toolIters = ExecutionLimits.Current.MaxToolIterationsPerTurn;

        // Local CLIProxyAPI sidecar: subscription providers (Claude/Codex/...) route through a managed
        // loopback proxy that is a plain OpenAI-compatible endpoint. When the active provider points at it
        // (apiKeyEnvVar == the manager's key var), ensure the detached sidecar is up (lazy, reused across
        // sessions) and its api key is exported before building the byte-identical OpenAI client below.
        if (ActiveProvider == null) InitLlmProvider();
        if (string.Equals(ActiveProvider?.ApiKeyEnvVar, CliProxyManager.ClientKeyEnvVar, StringComparison.Ordinal))
        {
            try { CliProxyManager.EnsureRunningAsync().GetAwaiter().GetResult(); }
            catch (Exception ex) { MuxConsole.WriteWarning($"CLIProxyAPI sidecar unavailable: {ex.Message}"); }
        }

        var client = CreateOpenAiClient()
            .GetChatClient(modelId)
            .AsIChatClient()
            .AsBuilder()
            .UseFunctionInvocation(configure: c =>
            {
                c.MaximumIterationsPerRequest = toolIters > 0 ? toolIters : int.MaxValue;
                // Extension interceptors (tool/before, tool/after). Only installed while extensions
                // are enabled, so the default path is the SDK's own invocation; when enabled but no
                // interceptor matches, InvokeAsync falls straight through to the same call.
                if (Config.Extensions.Enabled)
                    c.FunctionInvoker = Engine.Extensions.ToolInterceptor.InvokeAsync;
                // Arm the file-change watchers while the tool runs (file_changed events; null = off).
                if (FileChangeTracker.Shared is { } fct)
                {
                    var inner = c.FunctionInvoker;
                    c.FunctionInvoker = async (ctx, ct) =>
                    {
                        using var _ = fct.BeginToolCall(ctx.Function.Name);
                        return inner != null ? await inner(ctx, ct) : await ctx.Function.InvokeAsync(ctx.Arguments, ct);
                    };
                }
                // Post-edit diagnostics: append the language server's errors for files the tool changed.
                if (Config.Lsp.Enabled)
                {
                    var inner = c.FunctionInvoker;
                    c.FunctionInvoker = (ctx, ct) => Engine.Lsp.LspWriteDiagnostics.InvokeAsync(ctx, ct, inner);
                }
                // Built-in browser: start it (downloading on first use) before the first Playwright call.
                // MCP servers may connect after this client is built, so the routing flag is read per call.
                if (Config.Serve.Browser is { Enabled: true, Playwright: true })
                {
                    var inner = c.FunctionInvoker;
                    c.FunctionInvoker = async (ctx, ct) =>
                    {
                        if (Engine.Browser.BrowserHost.SharedWithPlaywright && ctx.Function.Name.StartsWith("Playwright_", StringComparison.OrdinalIgnoreCase))
                        {
                            try { await Engine.Browser.BrowserHost.EnsureRunningAsync(ct); }
                            catch (Exception ex) { return $"[browser] The built-in browser could not start: {ex.Message}"; }
                        }
                        return inner != null ? await inner(ctx, ct) : await ctx.Function.InvokeAsync(ctx.Arguments, ct);
                    };
                }
            })
            // INSIDE function-invocation (lead single-agent only): splice a user's mid-turn steer
            // ("by the way ...", Ctrl+N) into the live message list on the next model round-trip, so
            // the agent sees it before finishing instead of at the turn boundary. Same in-place
            // mechanism as the deep-memory MidTurnReflectionClient, but sourced from the user and
            // re-checked each round-trip. Inert pass-through when no steer is queued (the common case).
            // INSIDE function-invocation (lead single-agent sessions): /insight context line, stamped in place
            // onto the newest message of every model call so the session replays it (prompt cache intact).
            // Inert while insight is off. Outside the steer client, so the line lands on the tool result
            // or the user's prompt rather than on a mid-turn steer note.
            .Use(inner => wrapMidTurnReflection || insight
                ? new Engine.Insight.InsightClient(inner, () => Engine.Insight.InsightLevels.Current)
                : inner)
            .Use(inner => wrapMidTurnReflection || insight
                ? new MidTurnSteerClient(inner, SingleAgentOrchestrator.DrainSteer, SingleAgentOrchestrator.RecordSteer)
                : inner)
            // INSIDE function-invocation: if the endpoint rejects the top reasoning tier
            // (ExtraHigh -> wire "xhigh"), transparently retry that single call one tier lower
            // instead of failing the turn. No-op unless ExtraHigh was actually requested.
            .Use(inner => new ReasoningEffortFallbackClient(inner, modelId))
            // Lead sessions: Puppet screenshots in tool results go to the model as images (no-op without them).
            .Use(inner => wrapMidTurnReflection || insight ? new Engine.Puppet.PuppetImageClient(inner) : inner)
            // Innermost (closest to the wire): strip empty text parts from the outbound history so
            // providers that reject them (e.g. Kimi/Moonshot: 400 "text content is empty") accept the
            // replayed assistant turns. No-op on clean histories; harmless for tolerant providers.
            .Use(inner => new EmptyContentSanitizerClient(inner))
            // Innermost (after empty-text sanitization, right before OpenAIChatClient): round-trip
            // assistant TextReasoningContent as messages[i].reasoning_content for interleaved-thinking
            // OpenAI-compatible endpoints (workaround for dotnet/extensions#7525). Zero-alloc no-op
            // when no reasoning content is present; skips Claude and falls back on strict 400/422.
            .Use(inner => new ReasoningContentReplayClient(inner, modelId, ActiveProvider?.Endpoint))
            .Build();

        // Lead-only: wrap so mid-turn (post-tool-result) reflection deltas reach the model on every
        // round-trip. The wrapper sits INSIDE the function-invocation loop (built above), so it is
        // invoked per tool round-trip. Inert in standard mode (BuildDelta returns empty).
        if (wrapMidTurnReflection)
            client = new MidTurnReflectionClient(client, reflectionAgentName ?? "Agent");

        return client;
    }
    
    private async Task<int> HandleParsedRun(ParsedArgs? parsed)
    {
        var cliCts = GetOrResetCts();

        var agentModels = Common.LoadAgentModels();
        if (parsed != null && !string.IsNullOrWhiteSpace(parsed.AgentName))
        {
            var agentDefs = Common.GetAgentDefinitions(PlatformContext.SwarmPath);
            var matched = agentDefs.FirstOrDefault(d => d.Name.Equals(parsed.AgentName, StringComparison.OrdinalIgnoreCase));

            if (matched == null)
            {
                var available = string.Join(", ", agentDefs.Select(d => d.Name).Distinct());
                MuxConsole.WriteError($"No agent found matching '{parsed.AgentName}'. Available: {available}");
                return 1;
            }

            SingleAgentOrchestrator.AgentDef = matched;
            var mId = agentModels.GetValueOrDefault(matched.Name, agentModels["Orchestrator"]);

            await SingleAgentOrchestrator.ChatAgentAsync(
                client: CreateLeadChatClient(mId),
                cancellationToken: cliCts.Token,
                mcpTools: McpTools,
                chatClientFactory: modelId => CreateChatClient(modelId),
                incomingGoal: parsed.Goal,
                continuous: parsed.Continuous,
                shouldPlan: ShouldPlan, 
                goalId: parsed.GoalId,
                autoCompactTokenThreshold: SwarmConfig?.CompactionAgent?.AutoCompactTokenThreshold,
                minDelaySeconds: parsed.MinDelay,
                persistIntervalSeconds: parsed.PersistInterval,
                sessionRetention: parsed.SessionRetention,
                allowSubAgents: AllowSubagents,
                allowParallelSubAgents: AllowParallelSubAgents,
                leadClientFactory: modelId => CreateLeadChatClient(modelId)
                );
            return Environment.ExitCode;
        }

        if (parsed.Parallel)
        {
            await ParallelSwarmOrchestrator.RunAsync(
                chatClientFactory: modelId => CreateChatClient(modelId),
                mcpTools: (McpTools ?? throw new InvalidOperationException()).Cast<AITool>().ToList(),
                agentModels: agentModels,
                maxDegreeOfParallelism: parsed.MaxParallelism,
                prodMode: parsed.ProdMode,
                incomingGoal: parsed.Goal,
                continuous: parsed.Continuous,
                shouldPlan: ShouldPlan, 
                goalId: parsed.GoalId,
                minDelaySeconds: parsed.MinDelay,
                persistIntervalSeconds: parsed.PersistInterval,
                sessionRetention: parsed.SessionRetention,
                cancellationToken: cliCts.Token
            );
            return Environment.ExitCode;
        }

        await MultiAgentOrchestrator.RunAsync(
            chatClientFactory: modelId => CreateChatClient(modelId),
            mcpTools: (McpTools ?? throw new InvalidOperationException()).Cast<AITool>().ToList(),
            agentModels: agentModels,
            prodMode: parsed.ProdMode,
            incomingGoal: parsed.Goal,
            continuous: parsed.Continuous,
            shouldPlan: ShouldPlan, 
            goalId: parsed.GoalId,
            minDelaySeconds: parsed.MinDelay,
            persistIntervalSeconds: parsed.PersistInterval,
            sessionRetention: parsed.SessionRetention,
            cancellationToken: cliCts.Token
            );
        return Environment.ExitCode;
    }

    private void DisableTools()
    {
        MuxConsole.WriteBody("Enter the index or range of tools to disable (e.g. 1-10):");
        var input = MuxConsole.Prompt("Range");
        var parts = input.Split('-');

        if (parts.Length == 2 &&
            int.TryParse(parts[0], out int start) &&
            int.TryParse(parts[1], out int end))
        {
            var count = end - start + 1;

            if (McpTools != null && start >= 0 && end < McpTools.Count)
            {
                for (int i = 0; i < count; i++)
                    McpTools.RemoveAt(start);
                ToolCatalog.PublishExternal(McpTools, loading: false);

                MuxConsole.WriteSuccess($"Disabled tools {start} through {end}.");
                return;
            }
        }

        MuxConsole.WriteWarning("Failed to disable tools — invalid format or range.");
    }
}