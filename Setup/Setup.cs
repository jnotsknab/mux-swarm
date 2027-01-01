using System.Threading;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using MuxSwarm.Engine;
using MuxSwarm.Engine.NativeTools;
using MuxSwarm.Engine.Proxy;

namespace MuxSwarm.Setup;

public static class Setup
{
    private static AppConfig _appConfig = new();
    public static bool OnboardRequested { get; set; }

    public static readonly JsonSerializerOptions CfgSerialOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static void EnsureConfigInitialized()
    {
        _appConfig ??= new AppConfig();

        _appConfig.McpServers ??= new Dictionary<string, McpServerConfig>(StringComparer.OrdinalIgnoreCase);
        _appConfig.LlmProviders ??= [];
        _appConfig.Filesystem ??= new FilesystemConfig();
        // "serve": null and the like in the file mean the defaults; these are read without a check from the start on.
        _appConfig.Serve ??= new ServeConfig();
        _appConfig.Console ??= new ConsoleConfig();
        _appConfig.Extensions ??= new Engine.Extensions.ExtensionsConfig();

        _appConfig.Filesystem.AllowedPaths ??= new List<string>();
    }

    /// <summary>
    /// Loads the application configuration from the specified file path or creates a default configuration if the file does not exist.
    /// </summary>
    /// <param name="configPath">The file path to the JSON configuration file.</param>
    /// <param name="configObj">An optional pre-existing AppConfig object to use directly without loading from file.</param>
    /// <returns>The loaded or newly created AppConfig instance with defaults applied.</returns>
    public static AppConfig LoadConfig(string configPath, AppConfig? configObj = null)
    {
        if (configObj != null)
        {
            _appConfig = configObj;
            EnsureConfigInitialized();
            return _appConfig;
        }
        var cfgDir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(cfgDir))
            Directory.CreateDirectory(cfgDir);

        if (!File.Exists(configPath))
        {
            _appConfig = new AppConfig();
            EnsureConfigInitialized();
            McpServerDefaults.EnsureDefaultsPresent(_appConfig);

            File.WriteAllText(configPath, JsonSerializer.Serialize(_appConfig, CfgSerialOpts));

            MuxConsole.WriteWarning($"No config found. Wrote default config to: {configPath}");

            return _appConfig;
        }

        var json = File.ReadAllText(configPath);
        _appConfig = JsonSerializer.Deserialize<AppConfig>(json, CfgSerialOpts) ?? new AppConfig();

        EnsureConfigInitialized();
        SwarmDefaults.EnsurePresent(_appConfig);
        if (_appConfig.Daemon is { } daemon) MuxSwarm.State.DaemonStore.NameTriggers(daemon);

        if (_appConfig.Filesystem?.AllowedPaths != null
            && !_appConfig.Filesystem.AllowedPaths.Contains(PlatformContext.ContextDirectory))
        {
            _appConfig.Filesystem.AllowedPaths.Add(PlatformContext.ContextDirectory);
        }

        return _appConfig;
    }

    public static SwarmConfig? LoadSwarm() => JsonSerializer.Deserialize<SwarmConfig>(File.ReadAllText(MultiAgentOrchestrator.SwarmConfPath));

    public static void FetchSetExecLimits()
    {
        try
        {
            if (File.Exists(PlatformContext.SwarmPath))
            {
                var swarmJson = File.ReadAllText(PlatformContext.SwarmPath);
                var swarm = JsonSerializer.Deserialize<SwarmConfig>(swarmJson);
                if (swarm?.ExecutionLimits != null)
                    ExecutionLimits.Current = swarm.ExecutionLimits;

                AutoInject.Current = ExecutionLimits.Current.ContextInjection.ToLowerInvariant() switch
                {
                    "full" => AutoInject.Mode.Full,
                    "standard" => AutoInject.Mode.WorkingMemory,
                    "custom" => AutoInject.Mode.Custom,
                    _ => AutoInject.Mode.None
                };
            }
        }
        catch { /* defaults */ }
    }

    /// <summary>
    /// Executes the interactive setup process for the Mux-Swarm application.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the setup completed successfully and all configuration steps were performed;
    /// <c>false</c> if the setup was interrupted or failed at any step.
    /// </returns>
    public static bool RunSetup()
    {
        MuxConsole.WriteBanner("Mux-Swarm SETUP");

        _appConfig = new AppConfig();
        EnsureConfigInitialized();
        // New installs keep the input box up while the agent works and steer from it; configs that predate the
        // key (or never ran setup) stay on the "hide" default.
        _appConfig.Console.InputDuringTurn = "steer";
        // The same for apps and themes: a new install can use them at once. An extension still needs its own trust.
        _appConfig.Extensions.Enabled = true;

        if (!StepCheckDependencies()) return false;

        MuxConsole.WriteRule();

        if (!StepCollectFilesystemPaths()) return false;

        MuxConsole.WriteRule();

        if (!StepCollectStorageDirs()) return false;

        MuxConsole.WriteRule();

        if (!StepCollectEndpointConfig()) return false;

        MuxConsole.WriteRule();

        if (!StepCollectUserInfo()) return false;

        MuxConsole.WriteRule();

        if (!StepSecurityPosture()) return false;

        MuxConsole.WriteRule();

        if (!StepChooseTheme()) return false;

        McpServerDefaults.EnsureDefaultsPresent(_appConfig);

        MuxConsole.WriteRule();

        if (!StepCollectMcpSecrets()) return false;

        MuxConsole.WriteRule();

        if (!StepResolveMcpServerPaths()) return false;

        if (!SwarmDefaults.ForceWrite(_appConfig))
        {
            MuxConsole.WriteWarning("Setup completed, but swarm.json was not generated.");
            MuxConsole.WriteWarning("Please configure it manually before running agents.");
        }

        MuxConsole.WriteRule();

        StepPrintSummary();

        MuxConsole.WriteBody("Would you like Mux to finish setting itself up for you now?");
        MuxConsole.WriteMuted("A short guided session learns how you work and applies the setup you confirm");
        MuxConsole.WriteMuted("(security, interfaces, models, tools, memory, look). Your config is backed up first.");
        MuxConsole.WriteMuted("You can always run /onboard later, or /onboard undo to roll it back.");
        MuxConsole.WriteLine();

        OnboardRequested = MuxConsole.Confirm("Run onboarding?", defaultValue: true);

        return true;
    }

    //STEPS
    private static bool StepCheckDependencies()
    {
        MuxConsole.WriteStep(1, "Dependency Check");

        var deps = new List<DepResolver.Dep>()
        {
            new ("python", "Some skills and tooling rely on Python"),
            new ("node", "Required for npx-based MCP servers"),
            new ("npm", "Required for npx-based MCP servers"),
            new ("npx", "Required for npx-based MCP servers (memory/fetch/search/playwright)"),
            new ("uv",  "Required for uv/uvx-based MCP servers (chroma)"),
            new ("uvx", "Required for uv/uvx-based MCP servers (chroma)"),
        };

        var verbose = Debugger.IsAttached || Environment.GetEnvironmentVariable("MUXSWARM_VERBOSE") == "1";

        var results = DepResolver.EnsureDepsInteractive(
            deps,
            isBinaryAvailable: BinaryResolver.IsBinaryAvailable,
            findBinary: BinaryResolver.FindBinary,
            verbose: verbose
        );

        string choice = MuxConsole.Prompt("Install Playwright browsers for web browser functionality? (y/n)", "n");
        if (choice.ToLowerInvariant() == "y")
        {
            MuxConsole.WriteInfo("Installing Playwright browsers and system dependencies...");
            var (ok, exitCode, timedOut) = PlatformContext.IsWindows
                ? DepResolver.RunProcessInheritConsole(
                    "cmd", "/c npx -y playwright install --with-deps chromium", TimeSpan.FromMinutes(5))
                : DepResolver.RunProcessInheritConsole(
                    "npx", "-y playwright install --with-deps chromium", TimeSpan.FromMinutes(5));

            if (ok && exitCode == 0)
                MuxConsole.WriteSuccess("Playwright installed successfully.");
            else
                MuxConsole.WriteWarning("Playwright installation failed. Browser agent may not work.");
        }

        McpServerDefaults.EnsureDefaultsPresent(_appConfig);
        McpServerDefaults.PatchCommandsFromDepResults(_appConfig, results);

        MuxConsole.WriteLine();
        return true;
    }

    private static bool StepCollectFilesystemPaths()
    {
        MuxConsole.WriteStep(2, "File System Access");

        MuxConsole.WriteBody("Enter file paths MuxSwarm agents should have access to (comma separated).");

        if (PlatformContext.IsWindows)
            MuxConsole.WriteMuted(@"Example: C:\Users\john, D:\Projects, \\nas\Public");
        else
            MuxConsole.WriteMuted("Example: /home/john, /mnt/data, /opt/projects");

        // Offer sensible suggestions so the user can accept reasonable defaults with one key
        // instead of typing every path. They can still type a custom comma-separated list.
        var suggested = SuggestAllowedPaths();
        if (suggested.Count > 0)
        {
            MuxConsole.WriteLine();
            MuxConsole.WriteBody("Suggested paths (detected on this machine):");
            for (int i = 0; i < suggested.Count; i++)
                MuxConsole.WriteInfo($"[{i + 1}] {suggested[i]}");
            MuxConsole.WriteLine();
        }

        List<string> paths;
        if (suggested.Count > 0 && MuxConsole.Confirm("Use these suggested paths?", defaultValue: true))
        {
            paths = suggested;
        }
        else
        {
            MuxConsole.WriteLine();
            var input = MuxConsole.Prompt("Paths: ");
            paths = ParsePaths(input);

            if (paths.Count == 0)
            {
                MuxConsole.WriteError("No valid paths provided. Setup failed.");
                return false;
            }
        }

        MuxConsole.WriteLine();
        MuxConsole.WriteBody("Parsed paths:");
        for (int i = 0; i < paths.Count; i++)
            MuxConsole.WriteInfo($"[{i + 1}] {paths[i]}");

        MuxConsole.WriteLine();
        MuxConsole.WriteBody("Which path should be used as the agent output sandbox?");
        MuxConsole.WriteMuted("This is where agents will write files and artifacts.");

        var sandboxInput = MuxConsole.Prompt("Enter number or full path (Enter = [1])", "1");
        string sandboxPath;

        if (int.TryParse(sandboxInput, out int idx) && idx >= 1 && idx <= paths.Count)
        {
            sandboxPath = paths[idx - 1];
        }
        else if (Directory.Exists(sandboxInput))
        {
            sandboxPath = sandboxInput;
            if (!paths.Contains(sandboxPath))
                paths.Add(sandboxPath);
        }
        else
        {
            MuxConsole.WriteWarning($"Invalid selection. Defaulting to first path: {paths[0]}");
            sandboxPath = paths[0];
        }

        MuxConsole.WriteSuccess($"Sandbox set to: {sandboxPath}");

        _appConfig.Filesystem ??= new FilesystemConfig();
        _appConfig.Filesystem.AllowedPaths = paths;
        _appConfig.Filesystem.SandboxPath = sandboxPath;
        _appConfig.Filesystem.SkillsPath = PlatformContext.SkillsDirectory;
        _appConfig.Filesystem.SessionsPath = PlatformContext.SessionsDirectory;
        _appConfig.Filesystem.PromptsPath = PlatformContext.PromptsDirectory;
        _appConfig.Filesystem.ConfigDir = PlatformContext.ConfigDirectory;

        if (!_appConfig.Filesystem.AllowedPaths.Contains(sandboxPath))
            _appConfig.Filesystem.AllowedPaths.Add(sandboxPath);

        _appConfig.Filesystem.AllowedPaths.Add(_appConfig.Filesystem.SkillsPath);
        _appConfig.Filesystem.AllowedPaths.Add(_appConfig.Filesystem.SessionsPath);
        _appConfig.Filesystem.AllowedPaths.Add(_appConfig.Filesystem.PromptsPath);
        _appConfig.Filesystem.AllowedPaths.Add(_appConfig.Filesystem.ConfigDir);
        _appConfig.Filesystem.AllowedPaths.Add(PlatformContext.ContextDirectory);

        return true;
    }

    private static bool StepCollectStorageDirs()
    {
        MuxConsole.WriteStep(3, "Storage Configuration");

        MuxConsole.WriteBody("ChromaDB stores agent search indexes and vector embeddings.");
        MuxConsole.WriteBody("Enter a directory to store ChromaDB persistent data (SQLite, indexes, etc).");
        MuxConsole.WriteMuted("Press Enter to use the default inside your sandbox.");

        var sandbox = _appConfig.Filesystem?.SandboxPath;
        if (string.IsNullOrWhiteSpace(sandbox))
            throw new InvalidOperationException("Sandbox must be set before configuring storage.");

        var defaultDir = Path.Combine(sandbox, "chroma-db");

        MuxConsole.WriteLine();
        var input = MuxConsole.Prompt("Chroma data dir", defaultDir);

        var chromaDir = string.IsNullOrWhiteSpace(input) ? defaultDir : input;

        if (!PlatformContext.IsWindows && chromaDir.StartsWith("~/"))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            chromaDir = Path.Combine(home, chromaDir[2..]);
        }

        chromaDir = Path.GetFullPath(chromaDir);

        try
        {
            Directory.CreateDirectory(chromaDir);
        }
        catch (Exception ex)
        {
            MuxConsole.WriteError($"Failed to create/use directory: {chromaDir}");
            MuxConsole.WriteError(ex.Message);
            return false;
        }

        _appConfig.Filesystem ??= new FilesystemConfig();
        _appConfig.Filesystem.ChromaDbPath = chromaDir;

        if (_appConfig.McpServers.TryGetValue("ChromaDB", out var chromaServer) && chromaServer.Enabled)
        {
            chromaServer.Args = McpServerDefaults.ChromaArgs(chromaDir);
        }

        MuxConsole.WriteSuccess($"ChromaDB data dir set to: {chromaDir}");

        MuxConsole.WriteLine();

        var memoryFile = Path.Combine(sandbox, "memory.jsonl");
        _appConfig.Filesystem.KnowledgeGraphPath = memoryFile;

        if (_appConfig.McpServers.TryGetValue("Memory", out var memoryServer) && memoryServer.Enabled)
        {
            memoryServer.Env ??= new Dictionary<string, string?>();
            memoryServer.Env["MEMORY_FILE_PATH"] = memoryFile;
        }

        MuxConsole.WriteSuccess($"Knowledge graph set to: {memoryFile}");

        if (!Directory.Exists(PlatformContext.ContextDirectory))
            Directory.CreateDirectory(PlatformContext.ContextDirectory);

        return true;
    }

    private static bool StepCollectEndpointConfig()
    {
        MuxConsole.WriteStep(4, "Model Provider");

        // Two ways to provide a model backend:
        //  1) Manual OpenAI-compatible endpoint + key (default; keeps prior behavior + scripted-setup tests).
        //  2) Subscription login (Claude/Codex/...) via the local CLIProxyAPI sidecar - no endpoint/key typing.
        MuxConsole.WriteBody("How do you want to connect to a model?");
        MuxConsole.WriteLine();
        var choice = MuxConsole.Select("Choose a connection method:", new[]
        {
            "Manual - OpenAI-compatible endpoint + API key",
            "Subscription login - Claude / Codex / Kimi / ... (browser OAuth, recommended)",
        });

        if (choice.StartsWith("Subscription", StringComparison.Ordinal))
            return StepSubscriptionLogin();

        MuxConsole.WriteLine();
        MuxConsole.WriteBody("Enter your OpenAI-compatible API endpoint.");
        MuxConsole.WriteMuted("Example: https://openrouter.ai/api/v1");

        MuxConsole.WriteLine();
        var endpoint = MuxConsole.Prompt("Endpoint: ");

        if (string.IsNullOrEmpty(endpoint))
        {
            MuxConsole.WriteError("No endpoint provided. Setup failed.");
            return false;
        }

        MuxConsole.WriteLine();
        MuxConsole.WriteBody("Enter the ENVIRONMENT VARIABLE NAME that holds your API key.");
        MuxConsole.WriteMuted("Example: OPENROUTER_API_KEY, OPENAI_API_KEY");
        MuxConsole.WriteLine();
        MuxConsole.WriteMuted("If you prefer (not recommended), you may paste your RAW API key instead.");
        MuxConsole.WriteMuted("Raw keys will only be stored in-memory for this session.");
        MuxConsole.WriteMuted("Leave blank for local endpoints (e.g. Ollama).");

        MuxConsole.WriteLine();
        var input = MuxConsole.Prompt("Env var name or raw key: ");

        string? apiKeyEnvVar = null;

        if (string.IsNullOrEmpty(input))
        {
            MuxConsole.WriteMuted("No API key configured — suitable for local endpoints.");
        }
        else if (Common.LooksLikeEnvVarName(input))
        {
            apiKeyEnvVar = input;

            var existing = Environment.GetEnvironmentVariable(apiKeyEnvVar);
            if (string.IsNullOrEmpty(existing))
            {
                MuxConsole.WriteWarning($"Env var '{apiKeyEnvVar}' is not currently set.");
                MuxConsole.WriteWarning("Make sure to set it before running agents.");
            }
        }
        else
        {
            MuxConsole.WriteWarning("Raw API key detected. It will NOT be saved to config.");

            apiKeyEnvVar = "MUXSWARM_SESSION_API_KEY";
            Environment.SetEnvironmentVariable(apiKeyEnvVar, input, EnvironmentVariableTarget.Process);

            MuxConsole.WriteSuccess("API key stored securely for this session only.");
        }

        var provider = new ProviderConfig
        {
            Name = "default",
            Endpoint = endpoint,
            ApiKeyEnvVar = apiKeyEnvVar,
            Enabled = true
        };

        _appConfig.LlmProviders ??= [];
        _appConfig.LlmProviders.Clear();
        _appConfig.LlmProviders.Add(provider);

        ResolveAndPickModels(endpoint, apiKeyEnvVar, isSubscription: false);

        return true;
    }

    /// <summary>
    /// Subscription-login path for step 4: runs CLIProxyAPI's native browser OAuth for the chosen provider,
    /// then registers the single local 'cliproxy' provider entry (loopback endpoint, key via env var). The
    /// sidecar is downloaded on demand. Falls back gracefully if login is cancelled/fails - the user can
    /// re-run /login later, but setup still needs a usable provider, so a failed login returns false.
    /// </summary>
    private static bool StepSubscriptionLogin()
    {
        var providers = CliProxyManager.LoginProviders.Keys.ToList();
        MuxConsole.WriteLine();
        MuxConsole.WriteBody("Log in to a subscription provider via OAuth.");
        MuxConsole.WriteMuted("(Reuses the official client id - same posture as other subscription tools.)");
        MuxConsole.WriteLine();
        var providerChoices = providers.ToList();
        providerChoices.Add("cancel");
        string pick = MuxConsole.Select("Which provider?", providerChoices);
        if (pick == "cancel")
        {
            MuxConsole.WriteWarning("Subscription login cancelled. Re-run setup or use /login later.");
            return false;
        }

        // Pick browser vs headless login. Default follows the environment heuristic (SSH / no display
        // => headless), so a setup run on a remote / cloud VPS defaults to the URL-print flow.
        bool guessHeadless = CliProxyManager.LooksHeadless();
        var modeChoices = new System.Collections.Generic.List<string>
        {
            "browser - open a browser on this machine (local desktop)",
            "headless - print the auth URL to open elsewhere (remote / VPS / SSH)",
        };
        if (guessHeadless) modeChoices.Reverse();
        string modePick = MuxConsole.Select("How do you want to complete the OAuth login?", modeChoices);
        bool headless = modePick.StartsWith("headless");

        try
        {
            if (headless)
            {
                MuxConsole.WriteInfo($"Starting the local CLIProxyAPI sidecar for a headless login with {pick}...");
                MuxConsole.WriteMuted("(No browser will be opened. Copy the auth URL printed below into a browser on any machine to complete the login.)");
            }
            else
            {
                MuxConsole.WriteInfo($"Starting the local CLIProxyAPI sidecar and opening your browser for {pick}...");
            }
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            bool ok = CliProxyManager.LoginAsync(pick, cts.Token, headless).GetAwaiter().GetResult();
            if (!ok)
            {
                MuxConsole.WriteWarning($"Login for '{pick}' did not complete.");
                return false;
            }

            string endpoint = CliProxyManager.OpenAiEndpoint
                ?? $"http://127.0.0.1:{CliProxyManager.PreferredPort}/v1";

            _appConfig.LlmProviders ??= [];
            _appConfig.LlmProviders.Clear();
            _appConfig.LlmProviders.Add(new ProviderConfig
            {
                Name = "cliproxy",
                Enabled = true,
                Endpoint = endpoint,
                ApiKeyEnvVar = CliProxyManager.ClientKeyEnvVar,
            });

            MuxConsole.WriteSuccess($"Logged in. Provider 'cliproxy' configured -> {endpoint}.");
            MuxConsole.WriteMuted("Set your agent model id (e.g. claude-opus-4-6, gpt-5-codex) in Swarm.json or via /setmodel.");
            MuxConsole.WriteMuted("Log in to additional providers anytime with /login - they join the same router.");

            ResolveAndPickModels(endpoint, CliProxyManager.ClientKeyEnvVar, isSubscription: true);

            return true;
        }
        catch (OperationCanceledException)
        {
            MuxConsole.WriteWarning("Login timed out / cancelled.");
            return false;
        }
        catch (Exception ex)
        {
            MuxConsole.WriteWarning($"Subscription login failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// After a provider is configured (manual endpoint+key OR subscription login), probe its live model
    /// list and pick sensible default model ids for the swarm roles. Shows the recommended pick with a
    /// one-key accept, or lets the user choose a different agent model. Doubles as a connectivity check.
    /// Sets <see cref="SwarmDefaults.PreferredModels"/> so the generated swarm.json gets real ids instead
    /// of the loopback/ollama URL-heuristic fallback. Best-effort: silent on probe failure.
    /// </summary>
    private static void ResolveAndPickModels(string? endpoint, string? apiKeyEnvVar, bool isSubscription)
    {
        try
        {
            MuxConsole.WriteLine();
            MuxConsole.WriteInfo("Checking which models your provider offers...");

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            IReadOnlyList<string> models;
            if (isSubscription)
            {
                models = CliProxyManager.ListModelsAsync(cts.Token).GetAwaiter().GetResult();
            }
            else
            {
                var key = string.IsNullOrEmpty(apiKeyEnvVar) ? null : Environment.GetEnvironmentVariable(apiKeyEnvVar);
                models = CliProxyManager
                    .ProbeEndpointModelsAsync(endpoint ?? "", key, cts.Token).GetAwaiter().GetResult();
            }

            if (models.Count == 0)
            {
                MuxConsole.WriteWarning("Could not retrieve a model list (endpoint may not list models, or key not set yet).");
                MuxConsole.WriteMuted("Falling back to provider-based default model ids. You can edit them in swarm.json or via /setmodel.");
                return;
            }

            var ranked = SwarmDefaults.RankModels(models);
            if (ranked is null)
            {
                MuxConsole.WriteWarning("Model list was empty after filtering. Using provider-based defaults.");
                return;
            }

            MuxConsole.WriteSuccess($"Provider reachable - {models.Count} model(s) available.");
            MuxConsole.WriteLine();
            MuxConsole.WriteBody("Recommended model defaults:");
            MuxConsole.WriteInfo($"  Agent / Orchestrator : {ranked.Agent}");
            if (ranked.Orchestrator != ranked.Agent)
                MuxConsole.WriteInfo($"  Orchestrator         : {ranked.Orchestrator}");
            MuxConsole.WriteInfo($"  Light / Compaction   : {ranked.Light}");
            MuxConsole.WriteLine();

            if (MuxConsole.Confirm("Use these recommended models?", defaultValue: true))
            {
                SwarmDefaults.PreferredModels = ranked;
                MuxConsole.WriteSuccess("Model defaults set.");
                return;
            }

            // Customize: let the user pick the primary agent model from the full list; derive the rest.
            var choices = models.OrderByDescending(m => m == ranked.Agent).ToList();
            var pick = MuxConsole.Select("Choose your primary agent model:", choices);
            var light = SwarmDefaults.RankModels(models)?.Light ?? pick;
            SwarmDefaults.PreferredModels = new SwarmDefaults.ModelDefaults(
                Orchestrator: pick, Agent: pick, Light: light, Compaction: light);
            MuxConsole.WriteSuccess($"Primary model set to {pick}.");
        }
        catch (Exception ex)
        {
            MuxConsole.WriteWarning($"Model probe skipped: {ex.Message}");
            MuxConsole.WriteMuted("Using provider-based default model ids.");
        }
    }

    private static bool StepCollectUserInfo()
    {
        MuxConsole.WriteStep(5, "User Profile (Optional)");

        MuxConsole.WriteBody("You can optionally tell your agents who you are.");
        MuxConsole.WriteMuted("This helps agents personalize responses and address you by name.");
        MuxConsole.WriteMuted("Press Enter to skip any field, or type 'skip' to skip this step entirely.");
        MuxConsole.WriteLine();

        var nameInput = MuxConsole.Prompt("Your name");

        if (string.IsNullOrWhiteSpace(nameInput) || nameInput.Trim().Equals("skip", StringComparison.OrdinalIgnoreCase))
        {
            MuxConsole.WriteMuted("Skipped user profile.");
            return true;
        }

        var userInfo = new UserInfoConfig { Name = nameInput.Trim() };

        var role = MuxConsole.Prompt("Role (e.g. admin, developer, analyst)");
        if (!string.IsNullOrWhiteSpace(role)) userInfo.Role = role.Trim();

        var tz = MuxConsole.Prompt("Timezone (e.g. America/New_York)");
        if (!string.IsNullOrWhiteSpace(tz)) userInfo.Timezone = tz.Trim();

        var locale = MuxConsole.Prompt("Locale (e.g. en-US)");
        if (!string.IsNullOrWhiteSpace(locale)) userInfo.Locale = locale.Trim();

        MuxConsole.WriteLine();
        MuxConsole.WriteMuted("Anything else your agents should know about you?");
        MuxConsole.WriteMuted("e.g. preferred language, tech stack, communication style");
        var info = MuxConsole.Prompt("Info");
        if (!string.IsNullOrWhiteSpace(info)) userInfo.Info = info.Trim();

        _appConfig.UserInfo = userInfo;

        MuxConsole.WriteSuccess($"Profile set for {userInfo.Name}.");
        return true;
    }

    /// <summary>
    /// Configures the security posture for the NATIVE in-process Filesystem and Shell/REPL tools that Mux
    /// now owns (formerly external MCP servers). Both default to their safe/no-friction values, so a user
    /// can accept the defaults with one key. Filesystem governs read/write within AllowedPaths; Shell
    /// governs command + python execution gating.
    /// </summary>
    private static bool StepSecurityPosture()
    {
        MuxConsole.WriteStep(6, "Security Posture");

        MuxConsole.WriteBody("Mux runs the Filesystem and Shell/REPL tools in-process and can gate them.");
        MuxConsole.WriteMuted("Pick how strict each should be. The defaults keep today's no-friction behavior.");
        MuxConsole.WriteLine();

        if (!MuxConsole.Confirm("Customize security posture? (No = keep safe defaults)", defaultValue: false))
        {
            _appConfig.Filesystem ??= new FilesystemConfig();
            _appConfig.Shell ??= new ShellConfig();
            MuxConsole.WriteSuccess($"Filesystem: {_appConfig.Filesystem.SecurityMode}   Shell: {_appConfig.Shell.SecurityMode} (defaults).");
            return true;
        }

        // Filesystem posture
        MuxConsole.WriteLine();
        MuxConsole.WriteBody("Filesystem tools (read / write / edit within your allowed paths):");
        var fsChoice = MuxConsole.Select("Filesystem security mode:", new[]
        {
            "standard - read + write within allowed paths (recommended)",
            "secure   - read freely; every write/edit/move asks you first",
            "lax      - read + write anywhere except system/sensitive paths",
            "none     - unrestricted, no path checks",
        });
        _appConfig.Filesystem ??= new FilesystemConfig();
        _appConfig.Filesystem.SecurityMode = fsChoice.Split(' ')[0];
        MuxConsole.WriteSuccess($"Filesystem mode: {_appConfig.Filesystem.SecurityMode}");

        // Shell / REPL posture
        MuxConsole.WriteLine();
        MuxConsole.WriteBody("Shell + Python REPL tools (command and code execution):");
        var shChoice = MuxConsole.Select("Shell security mode:", new[]
        {
            "off       - run anything, no prompts (recommended for trusted local use)",
            "prompt    - every command + python exec asks you first",
            "allowlist - listed command prefixes run freely; everything else asks",
        });
        _appConfig.Shell ??= new ShellConfig();
        _appConfig.Shell.SecurityMode = shChoice.Split(' ')[0];

        if (_appConfig.Shell.SecurityMode == "allowlist")
        {
            MuxConsole.WriteLine();
            MuxConsole.WriteMuted("Enter command prefixes that may run without a prompt (comma separated).");
            MuxConsole.WriteMuted("Example: git, ls, cat, python, rg, dotnet");
            var allowInput = MuxConsole.Prompt("Allowed commands: ");
            var cmds = allowInput.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                 .Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            _appConfig.Shell.AllowedCommands = cmds;
            if (cmds.Count == 0)
                MuxConsole.WriteWarning("No commands listed - allowlist mode will prompt for everything.");
        }
        MuxConsole.WriteSuccess($"Shell mode: {_appConfig.Shell.SecurityMode}");

        MuxConsole.WriteLine();
        MuxConsole.WriteMuted("Note: in non-interactive contexts (serve / ACP / sub-agents / daemon) any");
        MuxConsole.WriteMuted("non-default mode auto-denies gated actions. You can change these later in config.json.");
        return true;
    }

    /// <summary>
    /// Theme picker (Claude-Code style): show each preset with a live color swatch + a small sample
    /// of themed chrome, then persist the choice to config.console.theme. Keeping the default is a
    /// no-op (byte-identical to the prior hardcoded palette).
    /// </summary>
    private static bool StepChooseTheme()
    {
        MuxConsole.WriteStep(7, "Color Theme");

        MuxConsole.WriteBody("Pick a color theme for the interactive TUI (chrome, badges, rendered markdown).");
        MuxConsole.WriteMuted("Each row shows its palette: banner / accent / success / warning / error / info / muted.");
        MuxConsole.WriteLine();

        // Swatch gallery so the user can SEE each theme before choosing.
        foreach (var t in Theme.All)
        {
            string swatch =
                $"[{t.Banner}]\u2588\u2588[/]" +
                $"[{t.Accent}]\u2588\u2588[/]" +
                $"[{t.Success}]\u2588\u2588[/]" +
                $"[{t.Warning}]\u2588\u2588[/]" +
                $"[{t.Error}]\u2588\u2588[/]" +
                $"[{t.Info}]\u2588\u2588[/]" +
                $"[{t.Muted}]\u2588\u2588[/]";
            MuxConsole.WriteMarkup($"  {swatch}  [{t.Prompt}]{t.Name}[/]", stdioFallback: $"  {t.Name}");
        }
        MuxConsole.WriteLine();

        var choice = MuxConsole.Select("Theme:", Theme.All
            .Select(t => $"{t.Name}").ToList());
        var picked = Theme.Find(choice) ?? Theme.Default;

        _appConfig.Console ??= new ConsoleConfig();
        _appConfig.Console.Theme = picked.Name;
        Theme.Set(picked);

        // Live preview of the chosen theme's chrome so the choice is confirmed visually.
        MuxConsole.WriteLine();
        MuxConsole.WriteMarkup($"  [{picked.Accent}]\u203a accent[/]   [{picked.Success}]\u2713 success[/]   "
            + $"[{picked.Warning}]\u26a0 warning[/]   [{picked.Error}]\u2717 error[/]", stdioFallback: null);
        MuxConsole.WriteMarkup($"  [{picked.MdHeading}]# heading[/]   [{picked.MdCode}]`code`[/]   "
            + $"[{picked.MdLink}]link[/]   [{picked.MdQuote}]> quote[/]", stdioFallback: null);
        MuxConsole.WriteSuccess($"Theme set to '{picked.Name}'. Change anytime with /theme.");
        return true;
    }

    private static bool StepCollectMcpSecrets()
    {
        MuxConsole.WriteStep(8, "MCP API Keys");

        MuxConsole.WriteBody("Some MCP servers require API keys.");
        MuxConsole.WriteBody("By default, MuxSwarm stores ONLY the env-var names in config (no secrets).");
        MuxConsole.WriteLine();
        MuxConsole.WriteMuted("Press ENTER to keep the default env-var name");
        MuxConsole.WriteMuted("Type a different env-var name you want MuxSwarm to use");
        MuxConsole.WriteMuted("(Not recommended) Paste a raw API key — not written to config,");
        MuxConsole.WriteMuted("but set into the current process for this run.");
        MuxConsole.WriteLine();

        bool anyPrompted = false;

        foreach (var (serverName, server) in _appConfig.McpServers)
        {
            if (!server.Enabled) continue;
            if (server.Env == null || server.Env.Count == 0) continue;

            foreach (var key in server.Env.Keys.ToList())
            {
                var raw = server.Env[key] ?? string.Empty;
                var currentMapping = raw.Trim();

                if (string.IsNullOrEmpty(currentMapping)) continue;
                if (!Common.LooksLikeEnvVarName(currentMapping)) continue;

                var existingValue = Environment.GetEnvironmentVariable(currentMapping);
                if (!string.IsNullOrEmpty(existingValue)) continue;

                if (anyPrompted) MuxConsole.WriteLine();

                MuxConsole.WriteWarning($"[{serverName}] Tool requires env var for '{key}'.");
                MuxConsole.WriteMuted($"Default env var name: {currentMapping}");
                MuxConsole.WriteMuted("Press ENTER to keep it, or type a new env var name / raw key.");

                MuxConsole.WriteLine();
                var input = MuxConsole.Prompt($"{serverName}.{key}");

                if (string.IsNullOrEmpty(input))
                {
                    MuxConsole.WriteWarning($"'{currentMapping}' is not set. {serverName} may fail until you set it.");
                    MuxConsole.WriteMuted($"  Example (PowerShell):  $env:{currentMapping} = \"...\"");
                    anyPrompted = true;
                    continue;
                }

                if (Common.LooksLikeEnvVarName(input))
                {
                    server.Env[key] = input;

                    var now = Environment.GetEnvironmentVariable(input);
                    if (string.IsNullOrEmpty(now))
                    {
                        MuxConsole.WriteWarning($"Env var '{input}' is not set yet. {serverName} may fail until you set it.");
                        MuxConsole.WriteMuted($"  Example (PowerShell):  $env:{input} = \"...\"");
                    }
                    else
                    {
                        MuxConsole.WriteSuccess($"Using env var '{input}' (currently set).");
                    }

                    anyPrompted = true;
                    continue;
                }

                Environment.SetEnvironmentVariable(currentMapping, input);
                MuxConsole.WriteSuccess($"Set '{currentMapping}' for this run (not written to config).");
                anyPrompted = true;
            }
        }

        if (!anyPrompted)
            MuxConsole.WriteSuccess("All MCP API keys are already configured.");

        return true;
    }

    private static bool StepResolveMcpServerPaths()
    {
        MuxConsole.WriteStep(9, "MCP Server Validation");

        foreach (var (name, server) in _appConfig.McpServers)
        {
            if (!server.Enabled) continue;

            // Native in-process toolsets (Filesystem + Shell) carry the native-runtime-tools marker
            // instead of a real binary - validating them against PATH would falsely warn. Show as native.
            if (NativeToolRegistry.IsNativeEntry(server))
            {
                MuxConsole.WriteSuccess($"{name} - native (in-process)");
                continue;
            }

            if (!server.Type.Equals("http", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(server.Command))
            {
                var binary = Path.GetFileName(server.Command);
                var found = BinaryResolver.IsBinaryAvailable(binary);

                if (found)
                    MuxConsole.WriteSuccess($"{name} — {binary}");
                else
                    MuxConsole.WriteWarning($"{name} — '{binary}' not found on PATH");
            }

            if (server.Env != null && server.Env.Count > 0)
            {
                foreach (var (key, rawValue) in server.Env)
                {
                    if (string.IsNullOrWhiteSpace(key)) continue;

                    var v = (rawValue ?? "").Trim();
                    if (v.Length == 0)
                    {
                        MuxConsole.WriteWarning($"{name} — env '{key}' is empty (will pass empty string).");
                        continue;
                    }

                    if (Common.LooksLikeEnvVarName(v))
                    {
                        var value = Environment.GetEnvironmentVariable(v);
                        var exists = !string.IsNullOrEmpty(value);

                        if (exists)
                        {
                            MuxConsole.WriteSuccess($"{name} — {key} sourced from env var '{v}'");
                        }
                        else
                        {
                            MuxConsole.WriteInfo($"{name} — expects env var '{v}' for '{key}', but it is not currently set.");
                            MuxConsole.WriteMuted($"  The MCP server can start, but related tool calls may fail.");

                            if (PlatformContext.IsWindows)
                            {
                                MuxConsole.WriteMuted($"  Temporary:  $env:{v} = \"your_api_key_here\"");
                                MuxConsole.WriteMuted($"  Permanent:  setx {v} \"your_api_key_here\"");
                            }
                            else
                            {
                                MuxConsole.WriteMuted($"  Temporary:  export {v}=\"your_api_key_here\"");
                                MuxConsole.WriteMuted($"  Permanent:  echo 'export {v}=\"...\"' >> {(PlatformContext.IsLinux ? "~/.bashrc" : "~/.zshrc")}");
                            }
                        }
                    }
                    else
                    {
                        MuxConsole.WriteSuccess($"{name} — {key} uses literal value");
                    }
                }
            }
        }

        MuxConsole.WriteLine();
        return true;
    }

    private static void StepPrintSummary()
    {
        _appConfig.SetupCompleted = true;
        Directory.CreateDirectory(PlatformContext.ConfigDirectory);

        var json = JsonSerializer.Serialize(_appConfig, CfgSerialOpts);
        File.WriteAllText(PlatformContext.ConfigPath, json);

        MuxConsole.WriteSummaryTable("Setup Complete", new[]
        {
            ("Config",        PlatformContext.ConfigPath),
            ("Swarm",         PlatformContext.SwarmPath),
            ("OS",            Common.GetOsFriendlyName()),
            ("Shell",         PlatformContext.Shell),
            ("Sandbox",       _appConfig.Filesystem?.SandboxPath ?? "-"),
            ("Allowed paths", string.Join(", ", _appConfig.Filesystem?.AllowedPaths ?? [])),
            ("FS security",   _appConfig.Filesystem?.SecurityMode ?? "standard"),
            ("Shell security", _appConfig.Shell?.SecurityMode ?? "off"),
            ("ChromaDB path", _appConfig.Filesystem?.ChromaDbPath ?? "-"),
            ("Knowledge graph", _appConfig.Filesystem?.KnowledgeGraphPath ?? "-"),
            ("Theme",         _appConfig.Console?.Theme ?? "default"),
            ("TUI defaults",  DescribeTuiDefaults(_appConfig)),
        });

        MuxConsole.WriteLine();
    }

    /// <summary>
    /// One-line description of the TUI defaults the just-written config carries (render engine +
    /// mouse preset) with the commands that change them. Reads the LIVE config values rather than
    /// hardcoding the v0.14.0 defaults, so this line can never drift from what was actually saved.
    /// </summary>
    internal static string DescribeTuiDefaults(AppConfig config)
    {
        var console = config.Console ?? new ConsoleConfig();
        var engine = string.IsNullOrWhiteSpace(console.RenderEngine) ? "frame" : console.RenderEngine;
        var mouse = string.IsNullOrWhiteSpace(console.MouseTracking) ? "buttons" : console.MouseTracking;
        return $"{engine} renderer, mouse {mouse}  (change: /set renderEngine, /mouse)";
    }

    public static bool IsBinaryAvailable(string binary) => BinaryResolver.IsBinaryAvailable(binary);

    public static bool TryFindBinaryPath(string binary, out string? fullPath) =>
        BinaryResolver.TryFindBinaryPath(binary, out fullPath);

    /// <summary>
    /// Builds a list of reasonable, existing allowed-path suggestions for this machine: the current working
    /// directory, the user profile, and common doc/dev folders. Deduplicated, only-existing, ordered by
    /// usefulness. The user can accept these wholesale or type their own list instead.
    /// </summary>
    private static List<string> SuggestAllowedPaths()
    {
        var candidates = new List<string?>
        {
            Environment.CurrentDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            foreach (var sub in new[] { "Projects", "Dev", "Development", "Code", "src", "Desktop" })
                candidates.Add(Path.Combine(home, sub));
        }

        var result = new List<string>();
        foreach (var c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c)) continue;
            string full;
            try { full = Path.GetFullPath(c); } catch { continue; }
            if (!Directory.Exists(full)) continue;
            if (!result.Contains(full, StringComparer.OrdinalIgnoreCase))
                result.Add(full);
        }
        return result;
    }

    private static List<string> ParsePaths(string input)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        bool inQuotes = false;

        foreach (char c in input)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (c == ',' && !inQuotes)
            {
                var path = current.ToString().Trim();
                if (!string.IsNullOrEmpty(path))
                {
                    if (PlatformContext.IsWindows && !path.StartsWith("\\\\"))
                        path = path.Replace("\\\\", "\\");
                    result.Add(path);
                }
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        var last = current.ToString().Trim();
        if (!string.IsNullOrEmpty(last))
        {
            if (PlatformContext.IsWindows && !last.StartsWith("\\\\"))
                last = last.Replace("\\\\", "\\");
            result.Add(last);
        }

        return result;
    }
}