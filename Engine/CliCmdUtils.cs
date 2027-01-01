using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using MuxSwarm.Engine.Memory;
using MuxSwarm.Engine.NativeTools;
using MuxSwarm.Engine.Proxy;
using MuxSwarm.Engine.Teams;
using MuxSwarm.Setup;
using MuxSwarm.State;
using static MuxSwarm.Setup.Setup;

namespace MuxSwarm.Engine;

public static class CliCmdUtils
{
    public static void ShowKnowledgeGraph(Dictionary<string, McpClient> mcpClients, IList<McpClientTool>? mcpTools = null)
    {
        MuxConsole.WithSpinner("Fetching knowledge graph...", () =>
        {
            Task.Run(async () =>
            {
                var memoryClient = mcpClients.GetValueOrDefault("Memory");
                var readGraphTool = mcpTools?.FirstOrDefault(t => t.Name == "Memory_read_graph");

                if (readGraphTool != null && memoryClient != null)
                {
                    try
                    {
                        var result = await memoryClient.CallToolAsync(
                            readGraphTool.Name.Replace("Memory_", ""),
                            new Dictionary<string, object>()!
                        );
                        var text = string.Join("\n", result.Content
                            .OfType<TextContentBlock>()
                            .Select(b => b.Text));
                        MuxConsole.WritePanel("Knowledge Graph", text);
                    }
                    catch (Exception ex)
                    {
                        MuxConsole.WriteError($"Error reading memory: {ex.Message}");
                    }
                }
                else
                {
                    MuxConsole.WriteWarning("Memory client or tool not found.");
                }
            }).Wait();
        });
    }

    public static void HandleDockerExec(string cfgPath)
    {
        // /dockerexec is shorthand for the sandbox backend: toggle between host and docker (the Docker
        // Sandboxes microVM since v0.15.1). The docker-sandbox directive skill set + the
        // IsUsingDockerForExec flag track the backend.
        bool turningOn = App.Config.Sandbox.Backend.Trim().ToLowerInvariant() is "host" or "" or "none";
        ApplySandboxBackend(turningOn ? "docker" : "host", image: null, cfgPath);
    }

    /// <summary>
    /// /sandbox [backend] [image] - hot-swap the execution sandbox backend (host/docker/podman/nerdctl/
    /// gvisor/kata/bwrap/firejail/sandbox-exec/custom). Validates the new backend BEFORE applying; on failure
    /// the current backend is untouched and the error is surfaced. With no args, prints current status.
    /// </summary>
    public static void HandleSandbox(string userInput, string cfgPath)
    {
        var parts = userInput.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            var s = App.Config.Sandbox;
            MuxConsole.WriteInfo($"Sandbox backend: {s.Backend}");
            if (!string.Equals(s.Backend, "host", StringComparison.OrdinalIgnoreCase))
            {
                MuxConsole.WriteMuted($"  image: {s.Image}");
                MuxConsole.WriteMuted(s.AllowedDomains.Count > 0
                    ? $"  network: allowlist [{string.Join(", ", s.AllowedDomains)}]"
                    : $"  network: {(s.Network ? "open" : "air-gapped")}");
                var mounts = SandboxBackend.ResolveMounts(App.Config.Filesystem);
                if (mounts.Count > 0)
                {
                    MuxConsole.WriteMuted($"  mounts (from filesystem.securityMode={App.Config.Filesystem.SecurityMode}):");
                    foreach (var m in mounts)
                        MuxConsole.WriteMuted($"    {m.HostPath} -> {m.GuestPath} {(m.ReadOnly ? "[ro]" : "[rw]")}");
                }
            }
            var err = SandboxBackend.Validate(s);
            MuxConsole.WriteMuted(err is null ? "  status: ready" : $"  status: NOT READY - {err}");
            MuxConsole.WriteMuted("Usage: /sandbox <host|docker|docker-container|podman|nerdctl|gvisor|kata|bwrap|firejail|sandbox-exec|custom> [image]");
            MuxConsole.WriteMuted("  docker = Docker Sandboxes microVM (sbx); docker-container (or docker-legacy) = plain container");
            return;
        }
        string backend = parts[1].Trim().ToLowerInvariant();
        string? image = parts.Length >= 3 ? parts[2].Trim() : null;
        ApplySandboxBackend(backend, image, cfgPath);
    }

    private static void ApplySandboxBackend(string backend, string? image, string cfgPath)
    {
        // Build a candidate config and VALIDATE before committing - never half-apply an unusable backend.
        var candidate = new SandboxConfig
        {
            Backend = backend,
            Image = image ?? App.Config.Sandbox.Image,
            Network = App.Config.Sandbox.Network,
            AllowedDomains = App.Config.Sandbox.AllowedDomains,
            Command = App.Config.Sandbox.Command,
            Runtime = App.Config.Sandbox.Runtime,
        };
        var err = SandboxBackend.Validate(candidate);
        if (err is not null)
        {
            MuxConsole.WriteWarning($"Sandbox backend '{backend}' not applied: {err}");
            return;
        }

        App.Config.Sandbox = candidate;
        // Keep the legacy docker-exec flag in sync so the preamble's docker directive + bundled-docker
        // skill set track any container backend (docker/podman/nerdctl/gvisor all imply 'use the sandbox').
        bool containerized = backend is not ("host" or "none" or "");
        App.Config.IsUsingDockerForExec = containerized;

        Common.SaveConfig(App.Config);
        App.Config = LoadConfig(cfgPath);
        SwarmDefaults.PatchPromptPaths(App.Config);
        SkillLoader.LoadSkills();   // swap bundled vs bundled-docker so the directive set matches
        // Re-resolve the authoritative sandbox state so the preamble (ACTIVE block + /work + /host/*
        // mounts) tracks the new backend instead of the stale loose intent flag.
        SandboxRuntime.Refresh();

        MuxConsole.WriteInfo($"Sandbox backend is now: {backend}");
        MuxConsole.WriteMuted(containerized
            ? "New agent sessions run shell + Python execution inside the sandbox. Existing live sessions keep their current backend until they end."
            : "Agents execute natively on the host. Sandbox disabled.");
    }

    public static void ShowExecutionLimits()
    {
        var l = ExecutionLimits.Current;
        var lines = string.Join("\n",
            "  Swarm / Parallel Swarm",
            $"    Progress Entry Budget:        {l.ProgressEntryBudget:N0} chars",
            $"    Cross-Agent Context Budget:   {l.CrossAgentContextBudget:N0} chars",
            $"    Progress Log Total Budget:    {l.ProgressLogTotalBudget:N0} chars",
            $"    Max Orchestrator Iterations:  {l.MaxOrchestratorIterations}",
            $"    Max Sub-Agent Iterations:     {l.MaxSubAgentIterations}",
            $"    Max Sub-Task Retries:         {l.MaxSubTaskRetries}",
            "",
            "  Agent / Lead Session",
            $"    Compaction Char Budget:       {l.CompactionCharBudget:N0} chars",
            $"    Compaction Max Message Chars: {l.CompactionMaxMessageChars:N0} chars",
            $"    Max Tool Iterations / Turn:   {(l.MaxToolIterationsPerTurn > 0 ? l.MaxToolIterationsPerTurn.ToString() : "unlimited")}",
            $"    Max Auto-Continues / Turn:    {l.MaxAutoContinuesPerTurn}",
            "",
            "  All Modes",
            $"    Max Stuck Count:              {l.MaxStuckCount}",
            $"    Activity Timeout:             {l.ActivityTimeoutSeconds}s",

            "  Context Injection Posture",
            $"    Mode:              {l.ContextInjection}"
        );
        MuxConsole.WritePanel("Execution Limits", lines);
    }

    public static void HandleSetMultiLineDelimiter(string? delim)
    {
        if (string.IsNullOrEmpty(delim))
        {
            MuxConsole.WriteWarning("Cannot set delimiter, invalid.");
            return;
        }

        MuxConsole.MultiLineDelimiter = delim;
        MuxConsole.UsingDelimiter = true;
        MuxConsole.WriteSuccess($"Multi-Line Delimiter set to: {delim}");
        MuxConsole.WriteMuted($"Paste your content, then type {delim} on its own line to send.");
    }

    public static void HandleMultiDelimiterToggle()
    {
        MuxConsole.UsingDelimiter = !MuxConsole.UsingDelimiter;
        MuxConsole.WriteInfo($"Multi-Line Delimiter is now: {MuxConsole.UsingDelimiter}");

        MuxConsole.WriteMuted(MuxConsole.UsingDelimiter
            ? $"Paste your content, then type {MuxConsole.MultiLineDelimiter} on its own line to send."
            : "Standard single-line input restored.");
    }

    /// <summary>
    /// <c>/speech dictate [auto|on|off|vol &lt;1-10&gt;]</c> - local speech-to-text dictation into the compose field
    /// (whisper.cpp, downloaded in the background on first use); nothing is spoken back. <paramref name="arg"/> is the
    /// text after <c>dictate</c>. TUI renderer only: stdio/serve has the web app's browser mic, and the classic line
    /// renderer has no live compose buffer to inject into. Bare toggles manual mode; "auto" submits on ~1.8s silence;
    /// saying exactly "send" submits in manual mode. Hard defaults, no config block.
    /// </summary>
    public static void HandleDictate(string arg)
    {
        arg = (arg ?? "").Trim().ToLowerInvariant();

        if (arg == "off")
        {
            MuxConsole.WriteInfo(Voice.VoiceSession.Stop());
            return;
        }

        // dictate vol [1-10]: mic sensitivity tune. Bare "vol" shows the current level; a number
        // sets it (takes effect immediately, works while voice is live). 1 = least sensitive
        // (noisy room), 10 = most sensitive (quiet/far speech). Runtime-only, not persisted.
        if (arg == "vol" || arg.StartsWith("vol "))
        {
            var volArg = arg.Length > 3 ? arg.Substring(3).Trim() : "";
            if (volArg.Length == 0)
            {
                MuxConsole.WriteInfo($"Mic sensitivity: {Voice.VoiceSession.Sensitivity}/10 (higher = picks up quieter speech). Set with /speech dictate vol <1-10>.");
                return;
            }
            if (!int.TryParse(volArg, out int lvl) || lvl < 1 || lvl > 10)
            {
                MuxConsole.WriteMuted("Usage: /speech dictate vol <1-10>  - 1 = least sensitive (noisy room), 10 = most sensitive (quiet room).");
                return;
            }
            Voice.VoiceSession.Sensitivity = lvl;
            MuxConsole.WriteSuccess($"Mic sensitivity set to {lvl}/10{(Voice.VoiceSession.IsActive ? " (live)" : "")}.");
            return;
        }

        if (!MuxConsole.IsTui)
        {
            MuxConsole.WriteWarning(MuxConsole.StdioMode
                ? "/speech dictate is a TUI feature - the web app has its own mic button (voice toggle in the composer)."
                : "/speech dictate needs the live TUI renderer (/tui). The classic renderer has no live compose field.");
            return;
        }

        bool auto = arg == "auto";
        if (arg is not ("" or "auto" or "on"))
        {
            MuxConsole.WriteMuted("Usage: /speech dictate [auto|off|vol <1-10>]  - bare = manual (say 'send' or press Enter), auto = submit on silence, vol = mic sensitivity.");
            return;
        }

        // Bare dictate while already on (same mode) = toggle off, matching /hooks-style ergonomics.
        if (Voice.VoiceSession.IsActive && !auto && !Voice.VoiceSession.AutoMode && arg != "on")
        {
            MuxConsole.WriteInfo(Voice.VoiceSession.Stop());
            return;
        }

        if (Speech.SpeechCommand.IsActive) MuxConsole.WriteInfo(Speech.SpeechCommand.Stop());   // the two share the mic
        MuxConsole.WriteInfo(Voice.VoiceSession.Start(auto));
        if (!Voice.WhisperAssets.IsProvisioned)
            MuxConsole.WriteMuted("First use downloads whisper.cpp + a ~57MB speech model to Runtime/whisper/.");
    }

    public static bool HandleToggleSingleModeSubAgents(bool current, bool parallel = false)
    {
        current = !current;

        if (current && parallel)
        {
            MuxConsole.WriteInfo("Parallel specialist delegation enabled for /agent.");
            return current;
        }

        if (current && !parallel)
        {
            MuxConsole.WriteInfo("Specialist delegation enabled for /agent.");
            return current;
        }

        MuxConsole.WriteInfo($"{(parallel ? "Parallel specialist" : "Specialist")} delegation disabled for /agent.");
        return current;
    }
    /// <summary>Choose the lead agent definition for subsequent /agent sessions. Docked TUI offers fuzzy
    /// search with explicit Enter/cancel; classic and stdio retain number-or-exact-name selection.</summary>
    /// <remarks>Updates only the in-memory agent override. Does not save configuration or rebind a
    /// running session; the existing session-to-menu confirmation remains required.</remarks>
    public static void HandleAgentSwap()
    {
        var distinctDefs = LeadAgentChoices();
        var defaultDef = distinctDefs.FirstOrDefault();
        if (distinctDefs.Count == 0)
        {
            MuxConsole.WriteWarning("No lead agents available to select.");
            return;
        }

        Common.AgentDefinition? matched;
        if (!MuxConsole.TryAgentPicker(distinctDefs, (SingleAgentOrchestrator.AgentDef ?? defaultDef)?.Name, out matched))
        {
            var idxW = distinctDefs.Count.ToString().Length;
            var agentNames = string.Join("\n", distinctDefs.Select((a, i) => $"{(i + 1).ToString().PadLeft(idxW)}  {a.Name}"));
            MuxConsole.WritePanel("Choose the lead agent for the next /agent run by number or name", agentNames);
            string choice = MuxConsole.Prompt("Lead agent: ");
            if (int.TryParse(choice, out var index) && index >= 1 && index <= distinctDefs.Count)
                matched = distinctDefs[index - 1];
            else
                matched = distinctDefs.FirstOrDefault(d => d.Name.Equals(choice, StringComparison.OrdinalIgnoreCase));
            if (matched is null)
            {
                MuxConsole.WriteWarning($"No agent found matching: {choice}");
                return;
            }
        }
        if (matched is null) return; // Picker cancel never falls through to another prompt or a switch.
        SingleAgentOrchestrator.AgentDef = matched;
        MuxConsole.WriteSuccess($"Lead agent set to {matched.Name} for the next /agent session.");
    }

    /// <summary>Agents that can lead an /agent session: the configured default lead first, then every
    /// Swarm.json agent, one entry per name.</summary>
    internal static List<Common.AgentDefinition> LeadAgentChoices()
    {
        var agentDefs = Common.GetAgentDefinitions(PlatformContext.SwarmPath, logLoaded: false);
        var defaultDef = SingleAgentOrchestrator.GetCurrSingleAgentDef(fromCfg: true);
        var allDefs = defaultDef != null
            ? new[] { defaultDef }.Concat(agentDefs.Where(a => !a.Name.Equals(defaultDef.Name, StringComparison.OrdinalIgnoreCase)))
            : agentDefs;
        return allDefs.DistinctBy(a => a.Name).ToList();
    }

    /// <summary>
    /// <c>/agent &lt;name&gt;</c>: pick the lead whose name matches best (<see cref="AgentMatch"/>) and say
    /// which one, or list the agents when nothing is close. Returns false when no agent was chosen.
    /// </summary>
    internal static bool SelectLeadAgent(string query)
    {
        var defs = LeadAgentChoices();
        var name = AgentMatch.Best(query, defs.Select(d => d.Name));
        if (name is null)
        {
            MuxConsole.WriteWarning($"No agent matches '{query}'. Agents: {string.Join(", ", defs.Select(d => d.Name))}");
            return false;
        }
        SingleAgentOrchestrator.AgentDef = defs.First(d => d.Name == name);
        if (!name.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase)) MuxConsole.WriteMuted($"\u2192 {name}");
        return true;
    }

    public static void HandleMaxP()
    {
        string input = MuxConsole.Prompt("Max number of parallel Agents: ", defaultValue: "4");
        try
        {
            int maxP = int.Parse(input);

            if (maxP > 0)
            {
                App.MaxDegreeParallelism = maxP;
                MuxConsole.WriteSuccess($"Successfully updated Max Parallelism to: {maxP} - Agents with parallel delegation capabilities can now spawn up to {maxP} subagents at once.");
                return;
            }
            MuxConsole.WriteError("Max Parallelism must be greater than 0");
        }
        catch (Exception _)
        {
            MuxConsole.WriteError("Error setting Max Parallel Agents, ensure value is a positive integer");
        }
    }

    /// <summary>
    /// Updates the model identifier for a selected agent or component in the swarm configuration.
    /// </summary>
    /// <remarks>
    /// This method reads the swarm configuration from the Swarm.json file, displays a list of available
    /// agents and components (CompactionAgent, SingleAgent, Orchestrator, and any configured Agents),
    /// prompts the user to select one, and then allows the user to specify a new model identifier.
    /// Docked TUI uses a dedicated provider-backed model/effort view with explicit Apply and cancel.
    /// Classic/stdio retain the manual model prompt. Saved TUI edits refresh in-memory configuration
    /// for subsequent runs without rebinding already-constructed agents.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the swarm configuration file cannot be deserialized.
    /// </exception>
    /// <param name="inSession">True from a live session: the caller reports the change and applies it
    /// live, so the picker does not print its "applies on the next run" note.</param>
    public static void HandleModelSwap(bool inSession = false)
    {
        if (MuxConsole.TuiDriverActive)
        {
            try
            {
                var snapshot = ModelSelectionStore.Load(PlatformContext.SwarmPath);
                if (MuxConsole.TryModelPicker(snapshot, quiet: inSession)) return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                MuxConsole.WriteError("Could not open model settings. Check Swarm.json and its permissions.");
                return;
            }
        }
        var json = File.ReadAllText(PlatformContext.SwarmPath);
        var config = JsonSerializer.Deserialize<SwarmConfig>(json)
            ?? throw new InvalidOperationException("Failed to deserialize Swarm.json");

        var slots = new List<(string Label, string? CurrentModel, Action<string> Setter)>();

        if (config.CompactionAgent != null)
            slots.Add(("CompactionAgent", config.CompactionAgent.Model, v => config.CompactionAgent.Model = v));

        if (config.SingleAgent != null)
            slots.Add((config.SingleAgent.Name.Length > 0 ? config.SingleAgent.Name : "SingleAgent", config.SingleAgent.Model, v => config.SingleAgent.Model = v));

        if (config.Orchestrator != null)
            slots.Add(("Orchestrator", config.Orchestrator.Model, v => config.Orchestrator.Model = v));

        foreach (var agent in config.Agents)
            slots.Add((agent.Name, agent.Model, v => agent.Model = v));

        if (slots.Count == 0)
        {
            MuxConsole.WriteWarning("No agents or orchestrator found in swarm.json");
            return;
        }

        var idxW = slots.Count.ToString().Length;
        var lines = string.Join("\n", slots.Select((s, i) =>
            $"{(i + 1).ToString().PadLeft(idxW)}  {s.Label} ({s.CurrentModel ?? "not set"})"));

        MuxConsole.WritePanel("Select an agent to update its model", lines);

        var choice = MuxConsole.Prompt("Agent: ");

        int selectedIndex = -1;
        if (int.TryParse(choice, out var num) && num >= 1 && num <= slots.Count)
            selectedIndex = num - 1;
        else
            selectedIndex = slots.FindIndex(s => s.Label.Equals(choice, StringComparison.OrdinalIgnoreCase));

        if (selectedIndex < 0)
        {
            MuxConsole.WriteWarning($"No agent found matching: {choice}");
            return;
        }

        var selected = slots[selectedIndex];

        MuxConsole.WriteBody("Provide a valid model ID for your configured provider. Examples by provider:");
        MuxConsole.WriteMuted("  OpenRouter:  openai/gpt-5.1-codex-max, google/gemini-2.5-pro-preview, anthropic/claude-sonnet-4.6, meta-llama/llama-4-maverick");
        MuxConsole.WriteMuted("  OpenAI:      gpt-5.1, gpt-4o, gpt-4o-mini");
        MuxConsole.WriteMuted("  Anthropic:   claude-opus-4-6, claude-sonnet-4-6, claude-haiku-4-5-20251001");
        MuxConsole.WriteMuted("  Google:      gemini-2.5-pro, gemini-2.5-flash");
        MuxConsole.WriteMuted("  DeepSeek:    deepseek-chat, deepseek-reasoner");
        MuxConsole.WriteLine();

        var modelId = MuxConsole.Prompt("Model ID: ");

        if (string.IsNullOrWhiteSpace(modelId))
        {
            MuxConsole.WriteWarning("No model ID provided.");
            return;
        }

        selected.Setter(modelId);

        File.WriteAllText(PlatformContext.SwarmPath, JsonSerializer.Serialize(config, CfgSerialOpts));
        if (selected.CurrentModel != modelId)
            State.HookWorker.Emit("model_changed", selected.Label, summary: modelId, data: [("from", selected.CurrentModel), ("to", modelId)]);

        if (!inSession) MuxConsole.WriteSuccess($"Updated {selected.Label} model to: {modelId}");
    }

    public static void HandleProviderSwap()
    {
        var config = LoadConfig(PlatformContext.ConfigPath);
        var providers = config.LlmProviders.Where(p => p.Enabled).ToList();

        if (providers.Count == 0)
        {
            MuxConsole.WriteWarning("No enabled providers found in config.");
            return;
        }

        var current = App.ActiveProvider?.Name ?? "none";
        MuxConsole.WriteInfo($"Active provider: {current} ({(App.ActiveProvider is { } ap ? ProviderEndpointLabel(ap) : "no endpoint")})");
        MuxConsole.WriteLine();

        var pIdxW = providers.Count.ToString().Length;
        var lines = string.Join("\n", providers.Select((p, i) =>
            $"{(i + 1).ToString().PadLeft(pIdxW)}  {p.Name} — {ProviderEndpointLabel(p)}{(p.Name.Equals(current, StringComparison.OrdinalIgnoreCase) ? " (active)" : "")}"));

        MuxConsole.WritePanel("Select a provider or press Enter to keep current", lines);

        var choice = MuxConsole.Prompt("Provider: ");

        if (string.IsNullOrWhiteSpace(choice))
        {
            MuxConsole.WriteMuted("No change — keeping current provider.");
            return;
        }

        ProviderConfig? matched = null;
        if (int.TryParse(choice, out var index) && index >= 1 && index <= providers.Count)
            matched = providers[index - 1];
        else
            matched = providers.FirstOrDefault(p => p.Name.Equals(choice, StringComparison.OrdinalIgnoreCase));

        if (matched == null)
        {
            MuxConsole.WriteWarning($"No provider found matching: {choice}");
            return;
        }

        string? fromProvider = App.ActiveProvider?.Name;
        App.ActiveProvider = matched;
        if (fromProvider != matched.Name)
            State.HookWorker.Emit("provider_changed", summary: matched.Name, data: [("from", fromProvider), ("to", matched.Name)]);
        MuxConsole.WriteSuccess($"Provider switched to: {matched.Name} ({ProviderEndpointLabel(matched)}), be sure to update your model ID's in Swarm.json");

        string setDefault = MuxConsole.Prompt("Set as default provider? (y/n): ");
        if (setDefault?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) == true)
        {
            config.LlmProviders.Remove(matched);
            config.LlmProviders.Insert(0, matched);

            File.WriteAllText(PlatformContext.ConfigPath, JsonSerializer.Serialize(config, CfgSerialOpts));

            MuxConsole.WriteSuccess($"{matched.Name} is now the default provider.");
        }
    }

    /// <summary>
    /// /workflow [static [path]] | [dynamic [goal]]. Static = the existing JSON step file
    /// replayed over the engine repl (unchanged behavior). Dynamic = an agent-authored Python
    /// driver script (muxswarm SDK) that spawns separate headless mux processes per task and
    /// reports into the run journal for /workflows. Bare -> mode picker.
    /// </summary>
    public static void HandleInteractiveWorkflow(string arg = "")
    {
        var a = (arg ?? "").Trim();
        string mode; string rest = "";
        if (a.StartsWith("static", StringComparison.OrdinalIgnoreCase))
        { mode = "static"; rest = a.Length > 6 ? a[6..].Trim() : ""; }
        else if (a.StartsWith("dynamic", StringComparison.OrdinalIgnoreCase))
        { mode = "dynamic"; rest = a.Length > 7 ? a[7..].Trim() : ""; }
        else if (a.Length == 0)
        {
            var pick = MuxConsole.SelectChoice("Workflow mode", new[]
            {
                "static  - run a saved JSON step file over the engine repl",
                "dynamic - author + launch a Python driver script (separate mux processes, watch via /workflows)",
            });
            if (pick.Cancelled) return;
            mode = pick.Value.StartsWith("dynamic", StringComparison.OrdinalIgnoreCase) ? "dynamic" : "static";
        }
        else { mode = "static"; rest = a; }   // bare path arg keeps the old one-arg behavior

        if (mode == "static")
        {
            string pathToLoad = string.IsNullOrEmpty(rest)
                ? MuxConsole.Prompt("Enter the path to your workflow file: ")
                : rest;
            if (string.IsNullOrEmpty(pathToLoad))
            {
                MuxConsole.WriteWarning("No workflow file path provided.");
                return;
            }
            Workflow workflow = WorkflowHelper.Load(pathToLoad);
            if (string.IsNullOrEmpty(workflow.Name) || workflow.Steps.Count == 0)
            {
                MuxConsole.WriteWarning("The workflow you provided is invalid!");
                return;
            }
            // Register the static run so it shows in /workflows alongside dynamic runs.
            var (rid, rdir) = WorkflowRunRegistry.NewRunDir(workflow.Name);
            var run = WorkflowRunRegistry.Register(new WorkflowRun
            {
                Id = rid, Name = workflow.Name, Mode = "static", RunDir = rdir,
            });
            run.Manifest = new WorkflowRunManifest
            {
                Id = rid, Name = workflow.Name, Mode = "static",
                Sections = new List<WorkflowSection>
                {
                    new()
                    {
                        Name = "Steps",
                        Tasks = workflow.Steps.Select((s, ix) => new WorkflowTask
                        {
                            Id = $"s{ix + 1}", Agent = "repl",
                            Label = s.Length > 60 ? s[..59] + "\u2026" : s,
                            Status = "pending",
                        }).ToList(),
                    },
                },
            };
            MuxConsole.WriteSuccess($"Loaded {workflow.Name} ({workflow.Steps.Count} steps) - Running workflow in 3 seconds...");
            Thread.Sleep(TimeSpan.FromSeconds(3));
            WorkflowHelper.RunWorkflow(workflow);
            return;
        }

        // dynamic
        string goal = string.IsNullOrEmpty(rest)
            ? MuxConsole.Prompt("Describe the workflow goal (the agent authors a driver script): ")
            : rest;
        if (string.IsNullOrWhiteSpace(goal))
        {
            MuxConsole.WriteWarning("No goal provided.");
            return;
        }
        var (client, opts) = ResolveWorkflowAuthorClient();
        if (client is null)
        {
            MuxConsole.WriteWarning("No model available to author the driver script (configure an Orchestrator/singleAgent model).");
            return;
        }
        string result = "";
        MuxConsole.WithSpinner("Authoring driver script", () =>
        {
            result = DynamicWorkflow.GenerateAndLaunchAsync(
                MakeWorkflowName(goal), goal, client, opts, CancellationToken.None).GetAwaiter().GetResult();
        });
        MuxConsole.WriteInfo(result);
    }

    /// <summary>/workflows [saved | delete &lt;name&gt;] - bare opens the live run viewer.</summary>
    public static void HandleWorkflowsCommand(string arg = "")
    {
        var a = (arg ?? "").Trim();
        if (a.StartsWith("delete", StringComparison.OrdinalIgnoreCase))
        {
            var name = a.Length > 6 ? a[6..].Trim() : "";
            if (name.Length == 0) { MuxConsole.WriteWarning("Usage: /workflows delete <name>"); return; }
            var file = Path.Combine(PlatformContext.TeamsDirectory,
                name.EndsWith(".workflow.json", StringComparison.OrdinalIgnoreCase) ? name : $"{name}.workflow.json");
            if (!File.Exists(file)) { MuxConsole.WriteWarning($"No saved workflow named '{name}'."); return; }
            File.Delete(file);
            MuxConsole.WriteSuccess($"Deleted saved workflow '{name}'.");
            return;
        }
        if (a.StartsWith("save", StringComparison.OrdinalIgnoreCase) && !a.StartsWith("saved", StringComparison.OrdinalIgnoreCase))
        {
            // /workflows save <runId> [as <name>]  -- persist a run's driver script as a reusable definition.
            var rest = a.Length > 4 ? a[4..].Trim() : "";
            string runId = rest, asName = "";
            var asIdx = rest.IndexOf(" as ", StringComparison.OrdinalIgnoreCase);
            if (asIdx >= 0) { runId = rest[..asIdx].Trim(); asName = rest[(asIdx + 4)..].Trim(); }
            if (runId.Length == 0) { MuxConsole.WriteWarning("Usage: /workflows save <runId> [as <name>]"); return; }
            var (saved, err) = DynamicWorkflow.SaveRunAsDefinition(runId, asName.Length > 0 ? asName : null);
            MuxConsole.WriteMuted(saved is not null
                ? $"Saved workflow '{saved}'. Re-run it with /workflows run {saved}."
                : $"[workflows] Could not save: {err}");
            return;
        }
        if (a.StartsWith("rerun", StringComparison.OrdinalIgnoreCase))
        {
            var runId = a.Length > 5 ? a[5..].Trim() : "";
            if (runId.Length == 0) { MuxConsole.WriteWarning("Usage: /workflows rerun <runId>"); return; }
            MuxConsole.WriteMuted(DynamicWorkflow.RerunFromRun(runId));
            return;
        }
        if (a.StartsWith("run ", StringComparison.OrdinalIgnoreCase))
        {
            var name = a[4..].Trim();
            if (name.Length == 0) { MuxConsole.WriteWarning("Usage: /workflows run <savedName>"); return; }
            MuxConsole.WriteMuted(DynamicWorkflow.LaunchSaved(name));
            return;
        }
                if (a.StartsWith("saved", StringComparison.OrdinalIgnoreCase))
        {
            var files = Directory.Exists(PlatformContext.TeamsDirectory)
                ? Directory.EnumerateFiles(PlatformContext.TeamsDirectory, "*.workflow.json")
                    .Select(Path.GetFileNameWithoutExtension).Select(f => f!.Replace(".workflow", "")).ToList()
                : new List<string>();
            if (files.Count == 0) { MuxConsole.WriteMuted("No saved workflows."); return; }
            MuxConsole.WritePanel("Saved workflows", string.Join(Environment.NewLine, files.Select(f => $"- {f}")));
            return;
        }

        // Bare: live viewer (TUI), or a static text summary as the non-TUI fallback.
        if (MuxConsole.TuiEnterWorkflowView()) return;
        var runs = WorkflowRunRegistry.Snapshot();
        if (runs.Count == 0) { MuxConsole.WriteMuted("No workflow runs. Start one with /workflow."); return; }
        var sb = new System.Text.StringBuilder();
        foreach (var r in runs)
        {
            sb.AppendLine($"{r.Id} [{r.State}] {r.Name} ({r.Mode})");
            foreach (var sec in r.Manifest.Sections)
            {
                sb.AppendLine($"  {sec.Name}: {sec.Tasks.Count(t => t.Status == "done")}/{sec.Tasks.Count} done");
                foreach (var t2 in sec.Tasks)
                    sb.AppendLine($"    [{t2.Status}] {t2.Agent}: {t2.Label}");
            }
        }
        MuxConsole.WritePanel("Workflow runs", sb.ToString());
    }

    private static string MakeWorkflowName(string goal)
    {
        var words = goal.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(4);
        var name = string.Join("-", words).ToLowerInvariant();
        return name.Length > 32 ? name[..32] : (name.Length == 0 ? "workflow" : name);
    }

    /// <summary>Client for authoring dynamic driver scripts: the single-agent model, else the
    /// Orchestrator's. Mirrors ResolveDecomposeClient's graceful-null contract.</summary>
    /// <summary>Resolve the chat client used to author dynamic workflow driver scripts.
    /// Internal so the serve-mode API can launch a run through the same path as /workflow.</summary>
    internal static (Microsoft.Extensions.AI.IChatClient? client, Microsoft.Extensions.AI.ChatOptions? opts) ResolveWorkflowAuthorClient()
    {
        try
        {
            var models = Common.LoadAgentModels();
            string? model = App.SwarmConfig?.SingleAgent?.Model;
            if (string.IsNullOrWhiteSpace(model))
                model = models.TryGetValue("Orchestrator", out var om) ? om : models.Values.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(model)) return (null, null);
            return (App.CreateChatClient(model!), App.SwarmConfig?.SingleAgent?.ModelOpts?.ToChatOptions());
        }
        catch { return (null, null); }
    }

    // The first message of a session file, parsed again only when the file changed: sessions can be many megabytes.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Ticks, long Size, string Text)> FirstMessages = new();
    private static string FirstMessage(string file)
    {
        var info = new FileInfo(file);
        var (ticks, size) = (info.LastWriteTimeUtc.Ticks, info.Length);
        if (FirstMessages.TryGetValue(file, out var known) && known.Ticks == ticks && known.Size == size) return known.Text;
        var text = Common.GetFirstUserMessage(file);
        FirstMessages[file] = (ticks, size, text);
        return text;
    }

    /// <summary>
    /// Lightweight catalog of resumable single-agent sessions (id + first-user-message
    /// preview), newest first, for the live "/resume" autocomplete preview. Best-effort:
    /// returns an empty list on any IO error.
    /// </summary>
    public static List<(string Id, string Preview, string? Tag)> GetResumableSessions()
    {
        var outList = new List<(string, string, string?)>();
        try
        {
            string sessionsDir = PlatformContext.SessionsDirectory;
            if (!Directory.Exists(sessionsDir)) return outList;
            foreach (var d in Common.SessionDirs(sessionsDir).Where(Common.IsResumableSession))
            {
                var id = Path.GetFileName(d);
                string preview = "";
                try
                {
                    var file = Directory.GetFiles(d, "*.json").FirstOrDefault();
                    if (file != null) preview = FirstMessage(file);
                }
                catch { /* preview optional */ }
                // Tags travel as their own field (v0.14.1): tagged sessions surface the tag as the
                // PRIMARY label in the resume dropdown + alt-screen picker, with the timestamp id
                // demoted to detail. The sidecar is .muxtag, invisible to the *.json detector.
                var tagLabel = SessionTags.TagLabel(d);
                outList.Add((id, preview, string.IsNullOrEmpty(tagLabel) ? null : tagLabel));
            }
        }
        catch { /* best-effort */ }
        return outList;
    }

    /// <summary>Parse one saved session's statebag root by id (folder name). Null on any failure -
    /// used by the /history browser and /resume preview, which surface failures as a no-op.</summary>
    public static System.Text.Json.JsonElement? LoadSessionRoot(string sessionId)
    {
        try
        {
            var dir = Path.Combine(PlatformContext.SessionsDirectory, sessionId);
            var file = Directory.GetFiles(dir, "*.json").FirstOrDefault();
            if (file is null) return null;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            return doc.RootElement.Clone();
        }
        catch { return null; }
    }

    /// <summary>
    /// /history: open the alt-screen session browser (fuzzy list -> Enter re-renders the session
    /// read-only with scroll + search). Falls back to the classic session list outside the docked
    /// TUI. Read-only: never resumes or mutates a session.
    /// </summary>
    public static void HandleHistory()
    {
        var sessions = GetResumableSessions();
        // No resumable single-agent sessions: the list still shows swarm sessions (or says there are none).
        if (sessions.Count == 0) { ListSessions(); return; }
        if (!MuxConsole.TryHistoryBrowser(sessions, LoadSessionRoot, resumePicker: false, out _))
            ListSessions();   // classic/stdio fallback: the existing readable session list
    }

    public static (JsonElement data, string sessionDir)? HandleSessionResume(string? sessionId = null)
    {
        string sessionsDir = PlatformContext.SessionsDirectory;

        if (!Directory.Exists(sessionsDir))
        {
            MuxConsole.WriteWarning("No sessions directory found.");
            return null;
        }

        List<string> sessionDirs = Common.SessionDirs(sessionsDir).Where(Common.IsResumableSession).ToList();

        if (sessionDirs.Count == 0)
        {
            MuxConsole.WriteWarning("No lead-agent sessions found.");
            return null;
        }

        // Non-interactive path: a session id was supplied (e.g. "/resume <id>" from
        // the web app's Resume button). Match by folder name and skip the prompt.
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            var direct = sessionDirs.FirstOrDefault(d =>
                Path.GetFileName(d).Equals(sessionId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (direct == null)
            {
                MuxConsole.WriteWarning($"No resumable lead-agent session found matching: {sessionId}");
                return null;
            }
            return LoadResumeSession(direct);
        }

        // Bare /resume in the docked TUI: the fuzzy alt-screen picker (Enter resumes, v previews
        // the full transcript). Cancel returns null; classic/stdio keep the numbered prompt below.
        if (MuxConsole.TryHistoryBrowser(GetResumableSessions(), LoadSessionRoot,
                resumePicker: true, out var pickedId))
        {
            if (string.IsNullOrEmpty(pickedId)) { MuxConsole.WriteMuted("No session selected."); return null; }
            var pickedDir = sessionDirs.FirstOrDefault(d =>
                Path.GetFileName(d).Equals(pickedId, StringComparison.OrdinalIgnoreCase));
            if (pickedDir == null) { MuxConsole.WriteWarning($"Session vanished: {pickedId}"); return null; }
            return LoadResumeSession(pickedDir);
        }

        var idxW = sessionDirs.Count.ToString().Length;
        var lines = string.Join("\n", sessionDirs.Select((d, i) =>
        {
            var timestamp = Path.GetFileName(d);
            // A checkpointed-but-not-yet-written session has no file; render it rather than throw.
            var file = Directory.GetFiles(d, "*.json").FirstOrDefault();
            var size = file is null ? 0L : new FileInfo(file).Length;
            var preview = file is null ? "" : Common.GetFirstUserMessage(file);
            // Collapse embedded newlines/runs of whitespace so a multi-line first message stays a
            // single list row (otherwise it splits into stray dot-prefixed orphan rows).
            preview = System.Text.RegularExpressions.Regex.Replace(preview ?? "", @"\s+", " ").Trim();
            var tagLabel = SessionTags.TagLabel(d);
            var idxLabel = (i + 1).ToString().PadLeft(idxW);
            // Tag-first: a tagged session leads with its tag; the timestamp demotes to detail.
            return string.IsNullOrEmpty(tagLabel)
                ? $"{idxLabel}  {timestamp} ({size / 1024}KB) — {preview}"
                : $"{idxLabel}  #{tagLabel} — {timestamp} ({size / 1024}KB) — {preview}";
        }));

        MuxConsole.WritePanel("Select a session to resume or press Enter to cancel", lines);

        var choice = MuxConsole.Prompt("Session: ");

        if (string.IsNullOrWhiteSpace(choice))
        {
            MuxConsole.WriteMuted("No session selected.");
            return null;
        }

        string? selectedDir = null;
        if (int.TryParse(choice, out var index) && index >= 1 && index <= sessionDirs.Count)
            selectedDir = sessionDirs[index - 1];
        else
            selectedDir = sessionDirs.FirstOrDefault(d =>
                Path.GetFileName(d).Equals(choice, StringComparison.OrdinalIgnoreCase));

        if (selectedDir == null)
        {
            MuxConsole.WriteWarning($"No session found matching: {choice}");
            return null;
        }

        return LoadResumeSession(selectedDir);
    }

    /// <summary>Load a session's persisted state from its directory for resume.</summary>
    private static (JsonElement data, string sessionDir)? LoadResumeSession(string selectedDir)
    {
        // FirstOrDefault + explicit guard: a session directory can legitimately exist with no
        // persisted file yet (the pre-turn checkpoint creates it at user-submit time, and the
        // write itself is temp+rename). .First() threw InvalidOperationException here, and it sat
        // OUTSIDE the try below, so it escaped as an unhandled crash on resume.
        var sessionFile = Directory.GetFiles(selectedDir, "*.json").FirstOrDefault();
        if (sessionFile is null)
        {
            MuxConsole.WriteWarning($"Session '{Path.GetFileName(selectedDir)}' has no saved state yet.");
            return null;
        }

        try
        {
            var json = File.ReadAllText(sessionFile);
            var doc = JsonDocument.Parse(json);
            MuxConsole.WriteSuccess($"Loaded session: {Path.GetFileName(selectedDir)}");
            return (doc.RootElement.Clone(), selectedDir);
        }
        catch (Exception ex)
        {
            MuxConsole.WriteError($"Failed to load session: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Displays the current status of the Mux-Swarm application in a formatted panel.
    /// </summary>
    /// <param name="mcpTools">The optional list of MCP client tools available to the application.</param>
    /// <param name="agentModels">A dictionary mapping agent names to their corresponding model identifiers.</param>
    public static void HandleStatus(IList<McpClientTool>? mcpTools, Dictionary<string, string> agentModels)
    {
        var provider = App.ActiveProvider;
        var agent = SingleAgentOrchestrator.AgentDef;
        var sessionsDir = PlatformContext.SessionsDirectory;

        var sessionCount = Directory.Exists(sessionsDir)
            ? Common.SessionDirs(sessionsDir).Count
            : 0;

        var toolCount = mcpTools?.Count ?? 0;
        var skillCount = SkillLoader.GetSkillMetadata().Count;

        var modelLines = agentModels.Count > 0
            ? string.Join("\n", agentModels.Select(kvp => $"  {kvp.Key} -> {kvp.Value}"))
            : "  not resolved";

        var lines = string.Join("\n",
            $"Provider     {provider?.Name ?? "not set"} ({provider?.Endpoint ?? "no endpoint"})",
            $"Selected lead {agent?.Name ?? "default"}",
            DescribeLeadSettings(App.SubAgentsMode, App.ParallelSubAgentsMode, App.UltraMode, App.GigaMode),
            $"Models",
            modelLines,
            $"Tools        {toolCount}",
            $"Skills       {skillCount}",
            $"Sessions     {sessionCount}",
            $"Docker Exec  {(App.Config.IsUsingDockerForExec ? "enabled" : "disabled")}",
            $"Sandbox      {App.Config.Sandbox.Backend}"
        );

        MuxConsole.WritePanel("Mux-Swarm Status", lines);
    }

    /// <summary>Describe next-launch /agent flags, not the current team configuration or running worker count.</summary>
    internal static string DescribeLeadSettings(bool sequential, bool parallel, bool ultra, bool giga)
        => $"Next /agent  delegation: serial {(sequential ? "on" : "off")}, parallel {(parallel ? "on" : "off")}\n"
         + $"             presets: ultra {(ultra ? "on" : "off")}, giga {(giga ? "on" : "off")}\n"
         + "             Team/workflow capabilities depend on launch and tools; flags are not active worker counts.";

    public static void ShowLoadedSkills()
    {
        var skills = SkillLoader.GetSkillMetadata();
        if (skills.Count == 0)
        {
            MuxConsole.WriteWarning("No skills loaded.");
            MuxConsole.WriteMuted($"Skills directory: {PlatformContext.SkillsDirectory}");
            return;
        }

        // TUI: clean per-skill preview (name + one-line description) via the live-region
        // driver; classic/stdio fall back to the single panel.
        if (MuxConsole.RenderTuiSkills(skills.Select(s => (s.Name, s.Description)).ToList()))
            return;

        var maxNameLen = skills.Max(s => s.Name.Length);
        var text = string.Join("\n", skills.Select(s => $"  {s.Name.PadRight(maxNameLen)}   {s.Description}"));
        MuxConsole.WritePanel($"Loaded Skills ({skills.Count})", text);
    }

    public static void ListSessions()
    {
        var sessionsDir = PlatformContext.SessionsDirectory;

        if (!Directory.Exists(sessionsDir))
        {
            MuxConsole.WriteWarning("No sessions directory found.");
            MuxConsole.WriteMuted($"Expected: {sessionsDir}");
            return;
        }

        var sessionDirs = Common.SessionDirs(sessionsDir);

        if (sessionDirs.Count == 0)
        {
            MuxConsole.WriteWarning("No sessions found.");
            return;
        }

        var lines = new List<string>();

        foreach (var dir in sessionDirs)
        {
            string name = Path.GetFileName(dir);
            int fileCount = Directory.GetFiles(dir, "*_session.json", SearchOption.AllDirectories).Length;
            string type = fileCount > 1 ? "swarm" : "single";
            lines.Add($"  {name}  ({type}, {fileCount} agent{(fileCount != 1 ? "s" : "")})");
        }

        var text = string.Join("\n", lines);
        MuxConsole.WritePanel($"Sessions ({sessionDirs.Count})", text);
        MuxConsole.WriteMuted("Use /report <id> to generate a full audit report.");
    }

    public static void ReloadSkills()
    {
        MuxConsole.WithSpinner("Reloading skills...", () =>
        {
            SkillLoader.LoadSkills();
        });

        var skills = SkillLoader.GetSkillMetadata();
        if (skills.Count == 0)
        {
            MuxConsole.WriteWarning("No skills found after reload.");
            MuxConsole.WriteMuted($"Skills directory: {PlatformContext.SkillsDirectory}");
        }
        else
        {
            MuxConsole.WriteSuccess($"Reloaded {skills.Count} skills.");
        }
    }

    // /installskill: install a skill into the live skills dir, by curated name or from a GitHub URL.
    // Bare invocation lists curated installable names. Network-resilient (never throws to the menu).
    public static async Task HandleInstallSkillAsync(string userInput)
    {
        var parts = userInput.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // strip the command token + an optional "overwrite"/"--overwrite" flag
        bool overwrite = false;
        var rest = new List<string>();
        for (int i = 1; i < parts.Length; i++)
        {
            if (parts[i].Equals("--overwrite", StringComparison.OrdinalIgnoreCase)
                || parts[i].Equals("overwrite", StringComparison.OrdinalIgnoreCase))
                overwrite = true;
            else
                rest.Add(parts[i]);
        }

        if (rest.Count == 0)
        {
            List<string> names = new();
            await MuxConsole.WithSpinnerAsync("Listing curated skills", async () =>
            {
                names = await SkillInstaller.ListCuratedAsync();
            });
            if (names.Count == 0)
            {
                MuxConsole.WriteWarning("Could not reach the curated skill sources (check your network).");
                MuxConsole.WriteMuted("Usage: /installskill <name> | <owner/repo> | <owner/repo/path/to/skill> | <github-tree-url> [overwrite]");
                return;
            }
            MuxConsole.WritePanel("Installable skills (curated)",
                string.Join("\n", names.Select(n => "- " + n))
                + "\n\nSources: " + string.Join("; ", SkillInstaller.SourceLabels())
                + "\n\nInstall with: /installskill <name>  (or owner/repo, owner/repo/path/to/skill, a GitHub tree URL; add 'overwrite' to replace).");
            return;
        }

        string target = rest[0];

        // Prompt-injection / supply-chain warning. A skill is untrusted third-party content that gets
        // loaded into the model's context (and may ship scripts). Make the user consciously accept it.
        MuxConsole.WriteWarning("\u26a0  Skills are third-party content loaded into the agent's context and may include scripts.");
        MuxConsole.WriteMuted("   A malicious skill can attempt prompt injection or run code. Only install from sources you trust,");
        MuxConsole.WriteMuted("   and AUDIT the installed SKILL.md + any scripts/ externally before relying on it (e.g. a security");
        MuxConsole.WriteMuted("   scanner or a manual read). Curated/official sources are safer but not a guarantee.");
        if (!MuxConsole.Confirm($"Install skill '{target}' now?", defaultValue: false))
        {
            MuxConsole.WriteMuted("Skill install cancelled.");
            return;
        }

        string result = "";
        await MuxConsole.WithSpinnerAsync($"Installing skill '{target}'", async () =>
        {
            result = LooksLikeExplicitTarget(target)
                ? await SkillInstaller.InstallFromTargetAsync(target, overwrite)
                : await SkillInstaller.InstallByNameAsync(target, overwrite);
        });

        if (result.StartsWith("Installed ", StringComparison.Ordinal))
        {
            MuxConsole.WriteSuccess(result);
            MuxConsole.WriteMuted("Reminder: review the installed SKILL.md + scripts/ before trusting this skill.");
        }
        else
            MuxConsole.WriteWarning(result);
    }

    // A bare token with no slash and no scheme is a curated NAME; anything with a "/" or URL scheme is
    // an explicit owner/repo, owner/repo/path, or GitHub URL target.
    private static bool LooksLikeExplicitTarget(string t) =>
        t.Contains('/') || t.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                        || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    public static async Task ReloadMcpServersAsync(
        Func<AppConfig, Task<bool>> initMcpServers,
        string configPath)
    {
        MuxConsole.WriteInfo("Reloading MCP servers...");

        App.Config = LoadConfig(configPath);

        bool success = await initMcpServers(App.Config);

        if (success)
            MuxConsole.WriteSuccess("MCP servers reloaded.");
        else
            MuxConsole.WriteError("One or more MCP servers failed to reconnect.");
    }

    /// <summary>
    /// <c>/onboard</c>: back up Config.json, Swarm.json, BRAIN.md and MEMORY.md, then run the onboarding session
    /// (ONBOARD.md as the system prompt), which may apply the setup the user confirms. <c>/onboard &lt;wish&gt;</c> starts it
    /// with that wish instead of the questions about the user ("profile" stands for those). <c>/onboard undo</c>
    /// takes that session back: what it changed and made, and nothing that was changed since.
    /// </summary>
    public static async Task HandleOnboard(
        Func<string, IChatClient> chatClientFactory,
        string singleAgentModel,
        IList<McpClientTool>? mcpTools,
        CancellationToken ct,
        string? args = null)
    {
        var contextDirectory = PlatformContext.ContextDirectory;
        var backupRoot = PlatformContext.ConfigDirectory;

        // A thread is a process of its own: hooks, tools and extensions made here would not reach the one the page belongs to.
        if (ServeThreads.IsChild)
        {
            MuxConsole.WriteWarning("Type this in the main conversation: hooks, tools and extensions belong to it.");
            return;
        }

        args = args?.Trim();
        if (string.Equals(args, "undo", StringComparison.OrdinalIgnoreCase))
        {
            await UndoOnboardAsync(backupRoot);
            return;
        }
        string? wish = string.IsNullOrEmpty(args) || args.Equals("profile", StringComparison.OrdinalIgnoreCase) ? null : args;

        var onboardPromptPath = Path.Combine(contextDirectory, "ONBOARD.md");
        if (!File.Exists(onboardPromptPath))
        {
            MuxConsole.WriteError($"ONBOARD.md not found at: {onboardPromptPath}");
            return;
        }

        var brainPath = Path.Combine(contextDirectory, "BRAIN.md");
        var memoryPath = Path.Combine(contextDirectory, "MEMORY.md");
        bool existing = File.Exists(brainPath) || File.Exists(memoryPath);

        if (existing && wish is null && !MuxConsole.Confirm("Existing profile found. Re-run onboarding to update it?", defaultValue: true))
        {
            MuxConsole.WriteMuted("Onboarding cancelled.");
            return;
        }

        string? backup;
        try
        {
            backup = OnboardSnapshot.Take(
                OnboardSnapshot.Files(PlatformContext.ConfigPath, PlatformContext.SwarmPath, contextDirectory),
                backupRoot, DateTime.UtcNow, OnboardSnapshot.Folders());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MuxConsole.WriteError($"Could not back up your config before onboarding ({ex.Message}); onboarding not started.");
            return;
        }

        var resolvedPrompt = TokenInjector.InjectTokens(File.ReadAllText(onboardPromptPath));

        MuxConsole.WriteInfo("Starting onboarding session...");
        if (backup != null)
            MuxConsole.WriteMuted($"Backed up your config, profile, skills, prompts and extensions to {backup} ('/onboard undo' is the way back).");

        MuxConsole.InputOverride = new FallbackReader(OnboardOpening(wish), MuxConsole.InputOverride);

        var configured = App.SwarmConfig?.CompactionAgent?.AutoCompactTokenThreshold;
        int? modelContext = null;
        if (configured is not > 0)   // only the fallback needs the model's window (best effort, up to 10 s: unknown = 200k)
            try
            {
                await MuxConsole.WithSpinnerAsync("Checking the model's context window", async () =>
                    modelContext = (await ProviderModelCatalog.LoadContextLengthAsync(App.ActiveProvider, singleAgentModel, ct)).Tokens);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { }

        ServeMode.EmitTransient(new { type = "onboard", state = "start", id = Path.GetFileName(backup) });
        Extensions.ExtensionLook.Changed = false;
        ServeMode.ActiveMode = "agent";   // or a message typed in the web page would be taken for one at the main menu
        try
        {
            await SingleAgentOrchestrator.ChatAgentAsync(
                client: chatClientFactory(singleAgentModel),
                ct,
                maxIterations: OnboardMaxIterations,
                mcpTools: mcpTools,
                continuous: false,
                systemPromptOverride: resolvedPrompt,
                autoCompactTokenThreshold: OnboardCompactThreshold(configured, modelContext)
            );
        }
        finally
        {
            ServeMode.ActiveMode = "interactive";
            if (backup != null) OnboardSnapshot.Close(backup, keep: Extensions.ExtensionLook.Changed);
            ServeMode.EmitTransient(new { type = "onboard", state = "end", id = Path.GetFileName(backup) });
        }
    }

    /// <summary>The first message of the session: what ONBOARD.md looks at to choose between its two ways.</summary>
    internal static string OnboardOpening(string? wish) => wish is null ? "Begin onboarding." : "My wish: " + wish;

    /// <summary>
    /// Context size at which the onboarding session auto-compacts: the user's
    /// <c>compactionAgent.autoCompactTokenThreshold</c> when set, else 200k capped at 80% of the model's context
    /// window (<paramref name="modelContext"/>, when the provider reports it). Onboarding reads DOCS.md sections and
    /// several config files in one session, so the general 80k fallback would compact it mid-setup; the cap leaves
    /// headroom so a smaller model compacts before the provider rejects a request for its size.
    /// </summary>
    internal static int OnboardCompactThreshold(int? configured, int? modelContext = null) =>
        configured is > 0 ? configured.Value
        : modelContext is > 0 ? Math.Min(OnboardDefaultCompactThreshold, (int)(modelContext.Value * 0.8))
        : OnboardDefaultCompactThreshold;

    /// <summary>Onboarding's auto-compact threshold when the user has not set one.</summary>
    internal const int OnboardDefaultCompactThreshold = 200_000;

    /// <summary>
    /// Per-turn round cap for the onboarding session. Onboarding detects tools, writes several files and verifies
    /// them in one turn, so it needs the normal agent budget (it was 3, which cut the session short).
    /// </summary>
    internal const int OnboardMaxIterations = 15;

    private static async Task UndoOnboardAsync(string backupRoot)
    {
        var latest = OnboardSnapshot.Latest(backupRoot);
        if (latest is null)
        {
            MuxConsole.WriteMuted("No onboarding backup found.");
            return;
        }
        OnboardSnapshot.Plan plan;
        List<string> failed;
        try
        {
            plan = OnboardSnapshot.Look(latest);
            var question = "Take the last setup back?" + (plan.Recorded ? "" : " There is no record of how that setup ended, so only the saved files go back, also what was changed in them since. Nothing is taken away.")
                + " The present files are copied first.";
            if (!MuxConsole.ConfirmExact(question, [.. plan.Describe(), "Copies of the present files:\n" + ExactText.Visible(plan.Aside)]))
            {
                MuxConsole.WriteMuted("Undo cancelled.");
                return;
            }
            failed = OnboardSnapshot.Undo(plan, TakeAway);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing has changed yet: the copies of the present files come first.
            MuxConsole.WriteError($"Nothing was changed: {ex.Message}. Close whatever holds the file and run /onboard undo again.");
            return;
        }

        var servers = JsonSerializer.Serialize(App.Config.McpServers);
        try
        {
            App.Config = LoadConfig(App.ConfigPath);
            App.SwarmConfig = LoadSwarm();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { MuxConsole.WriteError($"The settings could not be loaded: {ex.Message}"); }
        if (MuxSwarm.State.HookWorker.Follow(App.SwarmConfig?.Hooks ?? [], MuxSwarm.State.HookWorker.Question) is { } hooks) MuxConsole.WriteInfo(hooks);
        ReloadSkills();
        App.LoadExtensions(announce: false);
        if (JsonSerializer.Serialize(App.Config.McpServers) != servers) await ReloadMcpServersAsync(App.InitMcpServersAsync, App.ConfigPath);
        if (failed.Count == 0) ServeMode.EmitTransient(new { type = "onboard", state = "undone", id = Path.GetFileName(latest) });
        Extensions.ExtensionHub.Emit(new { type = "ui_apps_changed" });

        foreach (var s in plan.Stays) MuxConsole.WriteWarning("Stays: " + s);
        foreach (var f in failed) MuxConsole.WriteWarning("Not taken back: " + f);
        if (failed.Count > 0) MuxConsole.WriteWarning($"Run /onboard undo again for the rest. Copies of the files from before are in {latest}.");
        else MuxConsole.WriteSuccess($"The last setup is taken back: {plan.Files.Count + plan.Back.Count} file(s) restored, {plan.Take.Count} thing(s) taken away. It is in effect now. Copies: {plan.Aside}");
    }

    // Off the disk's place, not deleted. An extension is stopped first; one in the apps folder goes to its trash.
    private static string? TakeAway(string path, string to)
    {
        var name = Path.GetFileName(path);
        if (Extensions.ExtensionHub.IsAppDirectory(path) && Extensions.ExtensionHub.Find(name) is { Kind: "app" })
            return Extensions.ExtensionHub.Delete(name) is { Ok: false } no ? no.Message : null;
        if (Extensions.ExtensionRegistry.Loaded.Extensions.Any(e => e.Dir == path)) Extensions.ExtensionHost.RestartOne(name, null, []);
        if (Directory.Exists(path)) return Extensions.ExtensionHub.Move(path, to);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(path, to);
        return null;
    }

    /// <summary>
    /// <c>/keybinds</c>: open the keybinds panel (docked TUI); F4 saves the changed actions to <c>Keybinds.json</c>.
    /// Without the TUI (or with <c>/keybinds reload</c>) it reloads the file and reports problems.
    /// <c>/keybinds init</c> writes a file listing every action with its default keys (never overwrites).
    /// </summary>
    public static void HandleKeybinds(string sub)
    {
        string path = Tui.KeyBinds.FilePath;
        bool init = sub == "init";
        if (sub == "" && MuxConsole.CanUseSettingsPicker)
        {
            // The panel saves its complete set: start from the file as it is now, so hand edits made since the
            // last load are shown (and kept) instead of being overwritten by F4.
            foreach (var warning in Tui.KeyBinds.Load()) MuxConsole.WriteWarning(warning);
        }
        var panel = new Tui.KeybindsPanelView();
        if (sub == "" && MuxConsole.TryKeybindsPanel(panel, out bool saved))
        {
            if (!saved) { MuxConsole.WriteMuted("Keybinds unchanged."); return; }
            try
            {
                foreach (var warning in Tui.KeyBinds.Save(panel.Overrides())) MuxConsole.WriteWarning(warning);
                MuxConsole.WriteSuccess($"Saved {path}. /shortcuts shows the keys in effect.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MuxConsole.WriteError($"Could not write {path}: {ex.Message}"); }
            return;
        }
        if (init)
        {
            if (File.Exists(path)) { MuxConsole.WriteWarning($"{path} already exists; edit it, then run /keybinds reload."); return; }
            try { File.WriteAllText(path, Tui.KeyBinds.DefaultJson() + Environment.NewLine); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MuxConsole.WriteError($"Could not write {path}: {ex.Message}"); return; }
            MuxConsole.WriteSuccess($"Wrote {path}");
        }
        var warnings = Tui.KeyBinds.Load();
        foreach (var warning in warnings) MuxConsole.WriteWarning(warning);
        MuxConsole.WriteInfo(File.Exists(path)
            ? $"Keybinds loaded from {path}{(warnings.Count == 0 ? "" : $" ({warnings.Count} problem(s))")}. /shortcuts shows the keys in effect."
            : $"No {Tui.KeyBinds.FileName}; using defaults. /keybinds init writes {path} to edit.");
    }

    public static async Task HandleFullReload(Func<AppConfig, Task<bool>> initMcpServers,
        string configPath)
    {
        await ReloadMcpServersAsync(initMcpServers, configPath);
        ReloadSkills();
    }

    public static void HandleContextInject()
    {
        var choice = MuxConsole.Select("Auto-inject context for this session", new[]
        {
            "Full memory (BRAIN.md + MEMORY.md)",
            "Working memory only (MEMORY.md)",
            "None (preamble and system prompt only)",
            "Custom (file path or inline text)"
        });

        AutoInject.Current = choice switch
        {
            "Full memory (BRAIN.md + MEMORY.md)" => AutoInject.Mode.Full,
            "Working memory only (MEMORY.md)" => AutoInject.Mode.WorkingMemory,
            "None (preamble and system prompt only)" => AutoInject.Mode.None,
            _ => AutoInject.Mode.Custom
        };

        if (AutoInject.Current == AutoInject.Mode.Custom)
        {
            var input = MuxConsole.AskText("File path(s) comma separated or text to inject", null);
            string[] segments = input.Split(",", StringSplitOptions.TrimEntries);
            if (segments.Any(s => File.Exists(s)))
            {
                AutoInject.CustomContent = string.Join("\n", segments.Select(s =>
                    File.Exists(s) ? File.ReadAllText(s) : s));

                MuxConsole.WriteSuccess($"Auto-inject set , new sessions will be affected: {AutoInject.Current}");
                return;
            }

            AutoInject.CustomContent = input;
        }

        MuxConsole.WriteSuccess($"Auto-inject set, new sessions will be affected: {AutoInject.Current}");
    }

    public static int HandleContToggle(bool toggle)
    {
        if (!toggle)
        {
            MuxConsole.WriteSuccess("Continuous execution has successfully been disabled!");
            return 300;
        }

        int minDelay = int.Parse(MuxConsole.Prompt("Enter a minimum delay in seconds between continuous iterations (default 300) : ", "300"));
        if (minDelay <= 0)
        {
            MuxConsole.WriteError("Minimum delay must be greater than 0, default of 300 utilized.");
            return 300;
        }

        MuxConsole.WriteSuccess($"Continuous execution has successfully been enabled with a minimum delay of {minDelay} seconds between iterations!");
        return minDelay;
    }

    /// <summary>
    /// Generates report files from session data stored in the sessions directory.
    /// </summary>
    /// <param name="sessionId">
    /// The optional session identifier. If provided, generates a report only for the specified session.
    /// If null or empty, generates reports for all available sessions sorted in reverse chronological order.
    /// </param>
    public static void GenerateSessionReports(string? sessionId = null)
    {
        var sessionsDir = PlatformContext.SessionsDirectory;

        if (!Directory.Exists(sessionsDir))
        {
            MuxConsole.WriteWarning("No sessions directory found.");
            MuxConsole.WriteMuted($"Expected: {sessionsDir}");
            return;
        }

        var reportsDir = Path.Combine(PlatformContext.BaseDirectory, "Reports");
        Directory.CreateDirectory(reportsDir);

        List<string> sessionDirs;

        if (!string.IsNullOrEmpty(sessionId))
        {
            var target = Common.SessionDirs(sessionsDir)
                .FirstOrDefault(d => Path.GetFileName(d)
                    .Equals(sessionId, StringComparison.OrdinalIgnoreCase));

            if (target == null)
            {
                MuxConsole.WriteWarning($"Session '{sessionId}' not found.");
                MuxConsole.WriteMuted($"Check: {sessionsDir}");
                return;
            }

            sessionDirs = [target];
        }
        else
        {
            sessionDirs = Common.SessionDirs(sessionsDir);
        }

        if (sessionDirs.Count == 0)
        {
            MuxConsole.WriteWarning("No sessions found.");
            return;
        }

        int generated = 0;

        MuxConsole.WithSpinner($"Generating reports for {sessionDirs.Count} session(s)...", () =>
        {
            foreach (var dir in sessionDirs)
            {
                try
                {
                    string report = SessionSummarizer.GenerateDetailedReport(dir);
                    if (string.IsNullOrWhiteSpace(report)) continue;

                    string fileName = $"{Path.GetFileName(dir)}.md";
                    string outputPath = Path.Combine(reportsDir, fileName);
                    File.WriteAllText(outputPath, report);
                    generated++;
                }
                catch (Exception ex)
                {
                    MuxConsole.WriteWarning($"Failed to generate report for {Path.GetFileName(dir)}: {ex.Message}");
                }
            }
        });

        if (generated == 0)
        {
            MuxConsole.WriteWarning("No reports generated — sessions may be empty.");
        }
        else
        {
            MuxConsole.WriteSuccess($"Generated {generated} report(s) in {reportsDir}");
        }
    }

    /// <summary>
    /// Build a relative-path file index of the current working directory for the live "@" file
    /// picker. Skips heavy / noise directories (.git, bin, obj, node_modules, .vs, etc.), caps
    /// the result so a giant repo can't blow up the picker, and returns forward-slash relative
    /// paths sorted shortest-first. Best-effort: any IO error yields an empty list.
    /// </summary>
    public static List<string> GetWorkspaceFiles(int cap = 4000)
    {
        var outList = new List<string>();
        try
        {
            // Index the configured workspace root (defaults to CWD; overridable via --workspace),
            // so an alias that launches mux from its install dir still points "@" at the project.
            string root = PlatformContext.WorkspaceRoot;
            var skipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".git", "bin", "obj", "node_modules", ".vs", ".vscode", ".idea",
                "packages", "dist", "build", ".depot", "TestResults", "__pycache__", ".venv",
            };

            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0 && outList.Count < cap)
            {
                var dir = stack.Pop();
                string[] entries;
                try { entries = Directory.GetFileSystemEntries(dir); }
                catch { continue; }

                foreach (var entry in entries)
                {
                    if (outList.Count >= cap) break;
                    var name = Path.GetFileName(entry);
                    bool isDir = Directory.Exists(entry);
                    if (isDir)
                    {
                        if (skipDirs.Contains(name) || name.StartsWith('.')) continue;
                        stack.Push(entry);
                    }
                    else
                    {
                        var rel = Path.GetRelativePath(root, entry).Replace('\\', '/');
                        outList.Add(rel);
                    }
                }
            }
        }
        catch { /* best-effort */ }

        outList.Sort((a, b) => a.Length != b.Length
            ? a.Length - b.Length
            : string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
        return outList;
    }

    /// <summary>
    /// List configured teams (swarm.json teams[]) plus any persisted/resumable teams found in
    /// the install-dir Teams directory. Read-only - launching is /teams &lt;name&gt;.
    /// </summary>
    public static void HandleListTeams(SwarmConfig? config)
    {
        var configured = config?.Teams ?? new List<TeamConfig>();
        if (configured.Count == 0)
        {
            MuxConsole.WriteWarning("No teams configured. Add a \"teams\" array to swarm.json (see docs).");
        }
        else
        {
            MuxConsole.WriteInfo($"Configured teams ({configured.Count}):");
            foreach (var t in configured)
            {
                var members = t.Members is { Count: > 0 } ? string.Join(", ", t.Members) : "(none)";
                var lead = string.IsNullOrWhiteSpace(t.Lead) ? "Orchestrator" : t.Lead;
                string nm = MuxConsole.EscapeMarkup(t.Name);
                string coord = MuxConsole.EscapeMarkup(t.Coordination);
                string ld = MuxConsole.EscapeMarkup(lead);
                string mem = MuxConsole.EscapeMarkup(members);
                // Themed label/value contrast: team name accented, [mode] badge, dim labels + normal values.
                MuxConsole.WriteMarkup(
                    $"  [{Theme.Active.Accent}]{nm}[/]  [{Theme.Active.Muted}][[{coord}]][/]  " +
                    $"[{Theme.Active.Muted}]lead[/] [{Theme.Active.Prompt}]{ld}[/]  " +
                    $"[{Theme.Active.Muted}]members[/] [{Theme.Active.Prompt}]{mem}[/]",
                    stdioFallback: $"  {t.Name}  [{t.Coordination}]  lead={lead}  members: {members}");
                if (!string.IsNullOrWhiteSpace(t.Description))
                    MuxConsole.WriteMarkup($"      [{Theme.Active.Muted}]{MuxConsole.EscapeMarkup(t.Description)}[/]",
                        stdioFallback: $"      {t.Description}");
            }
            MuxConsole.WriteMarkup($"  [{Theme.Active.Muted}]Launch with[/] [{Theme.Active.Accent}]/teams <name>[/]",
                stdioFallback: "  Launch with: /teams <name>");
        }

        var live = TeamState.LoadAll();
        if (live.Count > 0)
        {
            MuxConsole.WriteInfo($"Persisted/resumable teams ({live.Count}):");
            foreach (var s in live)
            {
                string nm = MuxConsole.EscapeMarkup(s.Name);
                string coord = MuxConsole.EscapeMarkup(s.Coordination);
                string statusRaw = s.Status ?? "";
                // Semantic status color: active -> success, ended/failed -> error, else muted.
                string statusColor = statusRaw.ToLowerInvariant() switch
                {
                    "active" or "running" => Theme.Active.Success,
                    "failed" or "error" or "ended" or "stopped" => Theme.Active.Error,
                    _ => Theme.Active.Warning,
                };
                MuxConsole.WriteMarkup(
                    $"  [{Theme.Active.Accent}]{nm}[/]  [{Theme.Active.Muted}][[{coord}]][/]  " +
                    $"[{Theme.Active.Muted}]status[/] [{statusColor}]{MuxConsole.EscapeMarkup(statusRaw)}[/]  " +
                    $"[{Theme.Active.Muted}]last active {s.LastActive:yyyy-MM-dd HH:mm}[/]",
                    stdioFallback: $"  {s.Name}  [{s.Coordination}]  status={s.Status}  last active {s.LastActive:yyyy-MM-dd HH:mm}");
            }
        }
    }

    /// <summary>Display label for a provider's endpoint column: OAuth providers route direct, no URL.</summary>
    private static string ProviderEndpointLabel(ProviderConfig p) =>
        !string.IsNullOrWhiteSpace(p.AuthType) && p.AuthType.StartsWith("oauth", StringComparison.OrdinalIgnoreCase)
            ? $"direct {p.AuthType} (no endpoint)"
            : (p.Endpoint ?? "no endpoint");

    /// <summary>
    /// /login [provider] - subscription OAuth login via the local CLIProxyAPI sidecar. With no arg, shows a
    /// picker of the proxy's supported providers (claude, codex, kimi, ...). Ensures the sidecar is up,
    /// runs its native browser OAuth, and on success registers the single local 'cliproxy' provider entry
    /// (subsequent logins just join the proxy's dynamic router, routed by model id).
    /// </summary>
    public static async Task HandleLoginAsync(string userInput, string cfgPath)
    {
        var parts = userInput.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Optional trailing "headless" / "--headless" / "--no-browser" token selects the remote-friendly
        // flow (print the auth URL instead of auto-opening a browser). It may appear in any position after
        // the command so both "/login headless" and "/login claude --headless" work.
        var flags = parts.Skip(1)
            .Where(a => a.Equals("headless", StringComparison.OrdinalIgnoreCase)
                     || a.Equals("--headless", StringComparison.OrdinalIgnoreCase)
                     || a.Equals("-headless", StringComparison.OrdinalIgnoreCase)
                     || a.Equals("--no-browser", StringComparison.OrdinalIgnoreCase)
                     || a.Equals("-no-browser", StringComparison.OrdinalIgnoreCase))
            .ToList();
        bool? headlessArg = flags.Count > 0 ? true : (bool?)null;
        string? providerId = parts.Skip(1)
            .FirstOrDefault(a => !a.StartsWith('-') && !a.Equals("headless", StringComparison.OrdinalIgnoreCase))
            ?.Trim().ToLowerInvariant();

        var supported = CliProxyManager.LoginProviders.Keys.ToList();
        if (providerId is null)
        {
            var labels = supported.ToList();
            labels.Add("cancel");
            string pick = MuxConsole.Select("Log in with which subscription provider?", labels);
            if (pick.StartsWith("cancel")) { MuxConsole.WriteMuted("Login cancelled."); return; }
            providerId = pick;
        }

        if (!CliProxyManager.LoginProviders.ContainsKey(providerId))
        {
            MuxConsole.WriteWarning($"Unsupported provider '{providerId}'. Supported: {string.Join(", ", supported)}.");
            return;
        }

        // Resolve headless vs headful. If not forced by an arg, offer a choice defaulting to the
        // environment heuristic (SSH / no display => headless). Headless prints the auth URL to paste
        // into a browser on another machine - the flow for a remote / cloud VPS host.
        bool headless;
        if (headlessArg is bool forced)
        {
            headless = forced;
        }
        else
        {
            bool guessHeadless = CliProxyManager.LooksHeadless();
            var modeChoices = new List<string>
            {
                "browser - open a browser on this machine (local desktop)",
                "headless - print the auth URL to open elsewhere (remote / VPS / SSH)",
            };
            // Put the environment-guessed option first so it is the default highlighted choice.
            if (guessHeadless) modeChoices.Reverse();
            string modePick = MuxConsole.Select("How do you want to complete the OAuth login?", modeChoices);
            headless = modePick.StartsWith("headless");
        }

        if (headless)
        {
            MuxConsole.WriteInfo($"Starting the local CLIProxyAPI sidecar for a headless login with {providerId}...");
            MuxConsole.WriteMuted("(No browser will be opened. Copy the auth URL printed below into a browser on any machine, then complete the login; the callback returns here.)");
        }
        else
        {
            MuxConsole.WriteInfo($"Starting the local CLIProxyAPI sidecar and opening your browser to log in with {providerId}...");
        }
        MuxConsole.WriteMuted("(Subscription OAuth reuses the official client id - same posture as other subscription tools.)");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            bool ok = await CliProxyManager.LoginAsync(providerId, cts.Token, headless);
            if (!ok)
            {
                MuxConsole.WriteWarning($"Login for '{providerId}' did not complete.");
                return;
            }

            // Harden against a stale sidecar: the fresh credential is written to the auth-dir, but the
            // running server's watcher can occasionally miss the reload (upstream #1508/#2556), leaving it
            // serving a stale/dropped token - the exact "had to kill the proxy" failure. Confirm the provider
            // actually went ready (short watcher grace window), and if not, auto-recycle the sidecar once so
            // it cold-reads the new auth file. This removes the manual kill-and-restart step.
            bool live = await CliProxyManager
                .VerifyProviderReadyAfterLoginAsync(providerId, cts.Token);
            if (!live)
                MuxConsole.WriteWarning(
                    $"Logged in, but '{providerId}' is not reporting ready yet. If requests fail, try /proxy update or /login {providerId} again.");

            // First successful cliproxy login registers the single local provider entry; subsequent logins
            // just join the proxy's dynamic router (no new entry needed - it routes by model id).
            bool added = RegisterCliProxyProvider(cfgPath);
            if (added)
                MuxConsole.WriteSuccess($"Logged in. Registered local provider 'cliproxy' -> {CliProxyManager.OpenAiEndpoint}.");
            else
                MuxConsole.WriteSuccess($"Logged in. '{providerId}' added to the cliproxy dynamic router (select it by model id).");
            MuxConsole.WriteMuted("Set your agent model id to a provider model (e.g. claude-opus-4-6, gpt-5-codex) in Swarm.json / via /model, then activate 'cliproxy' via /provider.");
        }
        catch (OperationCanceledException)
        {
            MuxConsole.WriteWarning("Login timed out / cancelled.");
        }
        catch (Exception ex)
        {
            MuxConsole.WriteWarning($"Login failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Ensures the single local 'cliproxy' provider entry exists in config, pointing at the managed loopback
    /// endpoint with its api key resolved from the env var the manager sets at spawn. Returns true if it was
    /// newly added (false if it already existed). The entry is a plain OpenAI-compatible provider - the
    /// unchanged CreateOpenAiClient path serves it; the sidecar is lazily ensured at request time.
    /// </summary>
    private static bool RegisterCliProxyProvider(string cfgPath)
    {
        const string name = "cliproxy";
        var config = LoadConfig(cfgPath);
        config.LlmProviders ??= new List<ProviderConfig>();

        var existing = config.LlmProviders.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        string endpoint = CliProxyManager.OpenAiEndpoint
            ?? $"http://127.0.0.1:{CliProxyManager.PreferredPort}/v1";

        if (existing is not null)
        {
            existing.Endpoint = endpoint;
            existing.ApiKeyEnvVar = CliProxyManager.ClientKeyEnvVar;
            File.WriteAllText(PlatformContext.ConfigPath, JsonSerializer.Serialize(config, CfgSerialOpts));
            App.Config = LoadConfig(cfgPath);
            return false;
        }

        config.LlmProviders.Add(new ProviderConfig
        {
            Name = name,
            Enabled = true,
            Endpoint = endpoint,
            ApiKeyEnvVar = CliProxyManager.ClientKeyEnvVar,
        });
        File.WriteAllText(PlatformContext.ConfigPath, JsonSerializer.Serialize(config, CfgSerialOpts));
        App.Config = LoadConfig(cfgPath);
        return true;
    }

    /// <summary>
    /// /ping [provider] - test a configured provider's connectivity. For an OAuth provider it ensures a
    /// valid (refreshed) token and lists models via the provider endpoint; reports OK + latency or the
    /// precise error. With no arg, pings every provider that has a stored OAuth credential.
    /// </summary>
    public static async Task HandlePingAsync(string userInput)
    {
        var parts = userInput.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string? providerId = parts.Length >= 2 ? parts[1].Trim().ToLowerInvariant() : null;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await CliProxyManager.EnsureRunningAsync(cts.Token);
            sw.Stop();
            MuxConsole.WriteInfo($"  cliproxy sidecar: OK  {sw.ElapsedMilliseconds}ms  ({CliProxyManager.OpenAiEndpoint})");

            var files = await CliProxyManager.GetAuthFilesAsync(cts.Token);
            if (providerId is not null)
            {
                bool ready = await CliProxyManager.IsProviderReadyAsync(providerId, cts.Token);
                MuxConsole.WriteInfo($"  {providerId}: {(ready ? "READY" : "not logged in - run /login " + providerId)}");
            }
            else if (files.Count == 0)
            {
                MuxConsole.WriteMuted("  No providers logged in yet. Run /login <provider>.");
            }
            else
            {
                foreach (var f in files)
                {
                    string state = f.Disabled ? "disabled" : f.Unavailable ? "unavailable" : f.Status is { Length: > 0 } ? f.Status : "ready";
                    string who = f.Email is { Length: > 0 } e ? $" ({e})" : "";
                    MuxConsole.WriteInfo($"  {f.Provider}: {state}{who}");
                }
            }
        }
        catch (Exception ex)
        {
            MuxConsole.WriteWarning($"  cliproxy ping FAILED - {ex.Message}");
        }
    }

    /// <summary>
    /// /proxy [status|update|update pinned|restart] - manage the local CLIProxyAPI sidecar. `status`
    /// (default) reports the active + pinned versions, running state + endpoint, and per-provider auth
    /// readiness. `update` fetches the LATEST upstream release (checksums.txt-verified) and switches to
    /// it - newer proxy releases present newer Claude Code client versions upstream, which newly
    /// released Anthropic models require. `update pinned` reverts to this build's pinned version
    /// (recovery from a bad latest). `restart` (alias `recycle`) cold-restarts the sidecar so it
    /// re-reads the auth-dir - recovery when a fresh credential was not hot-reloaded.
    /// </summary>
    public static async Task HandleProxyAsync(string userInput)
    {
        var parts = userInput.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string sub = parts.Length >= 2 ? parts[1].Trim().ToLowerInvariant() : "status";

        try
        {
            if (sub == "update")
            {
                string arg = parts.Length >= 3 ? parts[2].Trim().ToLowerInvariant() : "latest";
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                if (arg is "pinned" or "pin")
                {
                    MuxConsole.WriteInfo($"Reverting CLIProxyAPI to the pinned v{CliProxyManager.PinnedVersion}...");
                    await CliProxyManager.UpdateAsync(cts.Token);
                    MuxConsole.WriteSuccess($"CLIProxyAPI is now at pinned v{CliProxyManager.PinnedVersion}.");
                }
                else
                {
                    string from = CliProxyManager.ActiveVersion;
                    MuxConsole.WriteInfo($"Checking the latest CLIProxyAPI release (active: v{from})...");
                    string? to = await CliProxyManager.UpdateToLatestAsync(cts.Token);
                    if (to is null)
                        MuxConsole.WriteSuccess($"Already on the latest release (v{from}); sidecar restarted if it was running.");
                    else
                        MuxConsole.WriteSuccess($"CLIProxyAPI updated v{from} -> v{to}.");
                }
                return;
            }

            if (sub is "restart" or "recycle")
            {
                // Cold-restart the sidecar so it re-reads the auth-dir from scratch - the frictionless form of
                // the manual "kill the proxy process" recovery when a credential rewrite was not hot-reloaded.
                MuxConsole.WriteInfo("Recycling the CLIProxyAPI sidecar (cold auth reload)...");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                bool ok = await CliProxyManager.RecycleAsync(cts.Token);
                if (ok) MuxConsole.WriteSuccess($"Sidecar restarted -> {CliProxyManager.OpenAiEndpoint}.");
                else MuxConsole.WriteWarning("Sidecar did not become healthy after restart. Try /proxy update.");
                return;
            }

            // status
            MuxConsole.WriteInfo($"CLIProxyAPI active version: v{CliProxyManager.ActiveVersion} (pinned: v{CliProxyManager.PinnedVersion})");
            MuxConsole.WriteMuted($"  binary present: {CliProxyManager.IsBinaryPresent} ({CliProxyManager.ExecutablePath})");
            if (CliProxyManager.IsRunning)
            {
                MuxConsole.WriteMuted($"  running: yes -> {CliProxyManager.OpenAiEndpoint}");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var files = await CliProxyManager.GetAuthFilesAsync(cts.Token);
                if (files.Count == 0) MuxConsole.WriteMuted("  providers: none logged in (run /login <provider>)");
                foreach (var f in files)
                    MuxConsole.WriteMuted($"  provider {f.Provider}: {(f.Disabled ? "disabled" : f.Unavailable ? "unavailable" : f.Status is { Length: > 0 } s ? s : "ready")}");
            }
            else
            {
                MuxConsole.WriteMuted("  running: no (starts lazily on first use or /login)");
            }
        }
        catch (Exception ex)
        {
            MuxConsole.WriteWarning($"/proxy {sub} failed: {ex.Message}");
        }
    }

    /// <summary>
    /// /memory and /deep: deep-memory (reflectionAgent) status + toggle. Replaces the old bare
    /// knowledge-graph JSON dump, which now lives behind "/memory show". Persists reflectionAgent.mode
    /// to Swarm.json so the user never edits files.
    ///   /memory               -> status (mode, model, budget, poll, scope, store health, count)
    ///   /memory deep | /deep  -> enable deep mode (persist)
    ///   /memory standard      -> back to standard (persist); "/deep off" is the alias
    ///   /memory show          -> the legacy KG JSON dump (power users)
    /// </summary>
    public static void HandleMemory(
        string userInput, Dictionary<string, McpClient> mcpClients, IList<McpClientTool>? mcpTools = null)
    {
        var parts = userInput.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string cmd = parts.Length > 0 ? parts[0].ToLowerInvariant() : "/memory";
        string? sub = parts.Length > 1 ? parts[1].ToLowerInvariant() : null;

        // "/deep" with no arg == enable; "/deep off|standard" == disable.
        if (cmd == "/deep")
            sub = sub is "off" or "standard" or "0" or "false" ? "standard" : "deep";

        switch (sub)
        {
            case "deep":
                SetMemoryMode("deep");
                break;
            case "standard":
            case "off":
                SetMemoryMode("standard");
                break;
            case "show":
            case "graph":
            case "kg":
                ShowKnowledgeGraph(mcpClients, mcpTools);
                break;
            case "set":
                // /memory set <key> <value> - mutate + persist a reflectionAgent tunable.
                SetMemoryOption(parts.Length > 2 ? parts[2] : null, parts.Length > 3 ? string.Join(' ', parts[3..]) : null);
                break;
            case null:
            case "status":
                ShowMemoryStatus();
                break;
            default:
                MuxConsole.WriteWarning("Usage: /memory [deep|standard|show|set <key> <value>] (or /deep [off]).");
                MuxConsole.WriteMuted("  set keys: model, budget, poll, floor, scope, max, historyWindow, maxDigsPerTick, digMaxFilesScanned, digMaxMatches, digMaxReadChars");
                break;
        }
    }

    private static void ShowMemoryStatus()
    {
        var s = ReflectionGatherer.Status();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"mode            : {(s.deep ? "deep" : "standard")}");
        sb.AppendLine($"reflection model: {s.model}");
        sb.AppendLine($"inject budget   : {s.budget} tokens");
        sb.AppendLine($"poll interval   : {s.poll}s");
        sb.AppendLine($"relevance floor : {s.floor:0.##}");
        sb.AppendLine($"scope           : {s.scope}");
        sb.AppendLine($"history window  : {s.historyWindow} msgs");
        sb.AppendLine($"reflections     : {s.count} / {s.max} max  in {ReflectionStore.Directory}");
        sb.AppendLine($"last reflection : {(s.last is { } t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "(none yet)")}");
        sb.AppendLine($"chroma (semantic): {(s.chroma ? "connected" : "absent - lexical fallback")}");
        sb.AppendLine($"knowledge graph : {(s.kg ? "connected" : "absent - filesystem only")}");
        if (!s.deep)
            sb.AppendLine("\nDeep memory is OFF. Enable with: /memory deep   (or /deep)");
        MuxConsole.WritePanel("Deep Memory", sb.ToString().TrimEnd());
    }


    /// <summary>
    /// /memory set &lt;key&gt; &lt;value&gt; - mutate a single reflectionAgent tunable and persist it to
    /// Swarm.json. Validates the value per key (numeric ranges, scope enum) and confirms. Never
    /// throws into the caller. Keys mirror the /memory status display + the Swarm.json schema.
    /// </summary>
    private static void SetMemoryOption(string? key, string? rawValue)
    {
        key = (key ?? string.Empty).Trim().ToLowerInvariant();
        var val = (rawValue ?? string.Empty).Trim();
        if (key.Length == 0 || val.Length == 0)
        {
            MuxConsole.WriteWarning("Usage: /memory set <key> <value>");
            MuxConsole.WriteMuted("  keys: model, budget, poll, floor, scope, max, historyWindow, maxDigsPerTick, digMaxFilesScanned, digMaxMatches, digMaxReadChars");
            return;
        }

        try
        {
            var swarm = App.SwarmConfig ?? new SwarmConfig();
            swarm.ReflectionAgent ??= new ReflectionConfig();
            var r = swarm.ReflectionAgent;

            bool Int(out int n) => int.TryParse(val, out n);
            string applied;

            switch (key)
            {
                case "model":
                    r.Model = val.Equals("null", StringComparison.OrdinalIgnoreCase) || val.Equals("default", StringComparison.OrdinalIgnoreCase)
                        ? null : val;
                    applied = $"model = {r.Model ?? "(orchestrator default)"}";
                    break;
                case "budget":
                case "injecttokenbudget":
                    if (!Int(out var b) || b < 100) { MuxConsole.WriteWarning("budget must be an integer >= 100 (tokens)."); return; }
                    r.InjectTokenBudget = b; applied = $"inject budget = {b} tokens";
                    break;
                case "poll":
                case "pollintervalseconds":
                    if (!Int(out var p) || p < 10) { MuxConsole.WriteWarning("poll must be an integer >= 10 (seconds)."); return; }
                    r.PollIntervalSeconds = p; applied = $"poll interval = {p}s";
                    break;
                case "floor":
                case "relevancefloor":
                    if (!double.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f) || f < 0 || f > 1)
                    { MuxConsole.WriteWarning("floor must be a number between 0 and 1."); return; }
                    r.RelevanceFloor = f; applied = $"relevance floor = {f:0.##}";
                    break;
                case "scope":
                    var sc = val.ToLowerInvariant();
                    if (sc != "lead" && sc != "all") { MuxConsole.WriteWarning("scope must be 'lead' or 'all'."); return; }
                    r.Scope = sc; applied = $"scope = {sc}";
                    break;
                case "max":
                case "maxreflections":
                    if (!Int(out var mx) || mx < 10) { MuxConsole.WriteWarning("max must be an integer >= 10."); return; }
                    r.MaxReflections = mx; applied = $"maxReflections = {mx}";
                    break;
                case "historywindow":
                    if (!Int(out var hw) || hw < 4) { MuxConsole.WriteWarning("historyWindow must be an integer >= 4 (messages)."); return; }
                    r.HistoryWindow = hw; applied = $"historyWindow = {hw} msgs";
                    break;
                case "maxdigspertick":
                    if (!Int(out var md) || md < 0) { MuxConsole.WriteWarning("maxDigsPerTick must be an integer >= 0."); return; }
                    r.MaxDigsPerTick = md; applied = $"maxDigsPerTick = {md}";
                    break;
                case "digmaxfilesscanned":
                    if (!Int(out var df) || df < 50) { MuxConsole.WriteWarning("digMaxFilesScanned must be an integer >= 50."); return; }
                    r.DigMaxFilesScanned = df; applied = $"digMaxFilesScanned = {df}";
                    break;
                case "digmaxmatches":
                    if (!Int(out var dm) || dm < 1) { MuxConsole.WriteWarning("digMaxMatches must be an integer >= 1."); return; }
                    r.DigMaxMatches = dm; applied = $"digMaxMatches = {dm}";
                    break;
                case "digmaxreadchars":
                    if (!Int(out var dr) || dr < 200) { MuxConsole.WriteWarning("digMaxReadChars must be an integer >= 200."); return; }
                    r.DigMaxReadChars = dr; applied = $"digMaxReadChars = {dr}";
                    break;
                default:
                    MuxConsole.WriteWarning($"Unknown memory key '{key}'. Keys: model, budget, poll, floor, scope, max, historyWindow, maxDigsPerTick, digMaxFilesScanned, digMaxMatches, digMaxReadChars.");
                    return;
            }

            File.WriteAllText(PlatformContext.SwarmPath, JsonSerializer.Serialize(swarm, CfgSerialOpts));
            App.SwarmConfig = swarm;
            MuxConsole.WriteSuccess($"Deep memory: {applied}  (persisted to Swarm.json).");
        }
        catch (Exception ex)
        {
            MuxConsole.WriteError($"Failed to update memory option: {ex.Message}");
        }
    }

    private static void SetMemoryMode(string mode)
    {
        try
        {
            var swarm = App.SwarmConfig ?? new SwarmConfig();
            swarm.ReflectionAgent ??= new ReflectionConfig();
            swarm.ReflectionAgent.Mode = mode;
            // Keep the top-level alias in sync so the persisted file is unambiguous.
            swarm.MemoryMode = mode;
            File.WriteAllText(PlatformContext.SwarmPath, JsonSerializer.Serialize(swarm, CfgSerialOpts));
            App.SwarmConfig = swarm;

            if (mode == "deep")
            {
                bool chroma = ReflectionStore.ChromaAvailable();
                bool kg = ReflectionStore.KgAvailable();
                MuxConsole.WriteSuccess("Deep memory ENABLED. Background reflection gatherer is active.");
                MuxConsole.WriteMuted(chroma || kg
                    ? $"  accelerators: {(chroma ? "chroma " : "")}{(kg ? "knowledge-graph" : "")}".TrimEnd()
                    : "  accelerators: none connected - using filesystem reflections (lexical recall).");
            }
            else
            {
                MuxConsole.WriteSuccess("Deep memory set to STANDARD. Reflection subsystem is inert.");
            }
        }
        catch (Exception ex)
        {
            MuxConsole.WriteError($"Failed to update memory mode: {ex.Message}");
        }
    }

    /// <summary>
    /// /theme  -> list presets + preview swatches; /theme &lt;name&gt; -> apply + persist to
    /// config.json (console.theme). Live-applies (the color roles read Theme.Active each render).
    /// </summary>
    public static void HandleTheme(string userInput)
    {
        var parts = (userInput ?? string.Empty).Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        string? arg = parts.Length > 1 ? parts[1].Trim() : null;

        if (string.IsNullOrWhiteSpace(arg))
        {
            // Docked TUI: the alt-screen picker with live palette previews. Apply persists the
            // same way the named path below does. Elsewhere: the classic static gallery.
            if (MuxConsole.TryThemePicker(out var picked))
            {
                if (picked is null) { MuxConsole.WriteMuted("Theme unchanged."); return; }
                string fromTheme = Theme.Active.Name;
                Theme.Set(picked);
                State.HookWorker.Emit("theme_changed", summary: picked.Name, data: [("from", fromTheme), ("to", picked.Name)]);
                try
                {
                    App.Config.Console.Theme = picked.Name;
                    Common.SaveConfig(App.Config);
                    MuxConsole.WriteSuccess($"Theme set to '{picked.Name}' (persisted to config.json).");
                }
                catch (Exception ex)
                {
                    MuxConsole.WriteWarning($"Theme applied for this session, but saving failed: {ex.Message}");
                }
                return;
            }
            ShowThemeGallery();
            return;
        }

        var theme = Theme.Find(arg);
        if (theme is null)
        {
            MuxConsole.WriteWarning($"Unknown theme '{arg}'. Available: {string.Join(", ", Theme.Names)}");
            return;
        }

        string priorTheme = Theme.Active.Name;
        Theme.Set(theme);
        State.HookWorker.Emit("theme_changed", summary: theme.Name, data: [("from", priorTheme), ("to", theme.Name)]);
        try
        {
            App.Config.Console.Theme = theme.Name;
            Common.SaveConfig(App.Config);
            MuxConsole.WriteSuccess($"Theme set to '{theme.Name}' (persisted to config.json).");
        }
        catch (Exception ex)
        {
            MuxConsole.WriteWarning($"Theme applied for this session, but could not persist: {ex.Message}");
        }
        RenderThemePreview(theme);
    }

    /// <summary>
    /// /extensions [list | enable|disable|trust|untrust &lt;name&gt; | new [name] | reload]; open, close, update and on are
    /// in <see cref="Extensions.AppsCommand"/>. Bare: the
    /// interactive panel in the docked TUI (toggle, trust, create, edit, reload; conflicts shown per
    /// extension), else a text list. Returns a prompt for the agent when the user asks the agent to
    /// draft a new extension (only offered inside a session), else null.
    /// </summary>
    public static string? HandleExtensions(string userInput = "/extensions", bool inSession = false)
    {
        var cfg = App.Config.Extensions;
        var parts = (userInput ?? "").Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        string sub = parts.Length > 1 ? parts[1].ToLowerInvariant() : "";
        string? arg = parts.Length > 2 ? parts[2].Trim() : null;
        switch (sub)
        {
            case "" or "list":
                break;
            case "enable" or "disable" or "trust" or "untrust" when arg is not null:
                MuxConsole.WriteInfo(ApplyExtensionChange(sub, arg));
                return null;
            case "new" or "create":
                return NewExtensionWizard(arg, inSession);
            case "reload":
                App.LoadExtensions(announce: true);
                return null;
            default:
                MuxConsole.WriteWarning("Usage: /extensions [list | open|close|update <name> | on [agent] | enable|disable|trust|untrust <name> | new [name] | reload]");
                return null;
        }
        if (!cfg.Enabled)
        {
            MuxConsole.WriteInfo(Extensions.AppsCommand.Off);
            return null;
        }
        Tui.ExtensionsPanelView? view = null;
        while (true)
        {
            var items = Extensions.ExtensionCatalog.WithOpenable(Extensions.ExtensionCatalog.Build(Extensions.ExtensionRegistry.Loaded, cfg, PanelProblems(),
                Extensions.ExtensionHost.Running, out var other));
            if (view is null) view = new Tui.ExtensionsPanelView(items, other);
            else view.Update(items, other, view.Selected?.Name);
            // Toggle, trust, reload and open-folder apply while the panel stays up (no flip to the transcript).
            void Apply(Tui.ExtensionsPanelView.Action a)
            {
                if (view.Selected is not { } s && a != Tui.ExtensionsPanelView.Action.Reload) return;
                view.Message = a switch
                {
                    Tui.ExtensionsPanelView.Action.Toggle when view.Selected is { FromApps: true, Enabled: true } open => $"{open.Name}: {Extensions.ExtensionHub.Close(open.Name).Message}",
                    Tui.ExtensionsPanelView.Action.Toggle => ApplyExtensionChange(view.Selected!.Enabled ? "disable" : "enable", view.Selected.Name, quiet: true),
                    Tui.ExtensionsPanelView.Action.Trust => ApplyExtensionChange(view.Selected!.Trusted ? "untrust" : "trust", view.Selected.Name, quiet: true),
                    Tui.ExtensionsPanelView.Action.OpenFolder => OpenExtensionPath(view.Selected!.Dir, edit: false),
                    _ => ReloadExtensionsQuiet(),
                };
                var fresh = Extensions.ExtensionCatalog.WithOpenable(Extensions.ExtensionCatalog.Build(Extensions.ExtensionRegistry.Loaded, cfg, PanelProblems(),
                    Extensions.ExtensionHost.Running, out var rest));
                view.Update(fresh, rest, view.Selected?.Name);
            }
            if (sub == "list" || !MuxConsole.TryExtensionsPanel(view, out var action, Apply))
            {
                PrintExtensions(items, other);
                return null;
            }
            var sel = view.Selected;
            switch (action)
            {
                case Tui.ExtensionsPanelView.Action.Close:
                    return null;
                case Tui.ExtensionsPanelView.Action.Open when sel is not null:
                    Extensions.AppsCommand.TryRunAsync("/extensions open " + sel.Name).GetAwaiter().GetResult();
                    return null;
                case Tui.ExtensionsPanelView.Action.Edit when sel is not null:
                    view.Message = OpenExtensionPath(sel.Manifest, edit: true);
                    break;
                case Tui.ExtensionsPanelView.Action.New:
                    if (NewExtensionWizard(null, inSession) is { } prompt) return prompt;
                    if (SingleAgentOrchestrator.PendingOpeningGoal is not null) return null;   // an /agent session starts next
                    view.Message = "";
                    break;
            }
        }
    }

    // Load problems plus the interceptor warnings, as the panel and the text list show them.
    private static IEnumerable<string> PanelProblems()
    {
        var toolNames = (App.GetMcpTools() ?? []).Select(t => t.Name)
            .Concat(NativeToolRegistry.BuildPool(App.Config).Select(t => t.Name)).ToList();
        return App.ExtensionProblems.Concat(Extensions.ToolInterceptor.UnmatchedPatterns(Extensions.ExtensionRegistry.Loaded.Extensions, toolNames));
    }

    // Text form of the panel for the classic console, stdio and the web UI.
    private static void PrintExtensions(List<Extensions.ExtensionCatalog.Item> items, List<string> other)
    {
        var cfg = App.Config.Extensions;
        MuxConsole.WriteInfo($"Extensions: {items.Count(i => i.Enabled)} of {items.Count(i => !i.Closed)} enabled. Search path:");
        foreach (var dir in Extensions.ExtensionRegistry.SearchDirectories(cfg))
            MuxConsole.WriteMuted($"  {dir}{(Directory.Exists(dir) ? "" : " (missing)")}");
        string? group = null;
        foreach (var it in items)
        {
            if (it.Group != group) MuxConsole.WriteInfo((group = it.Group) + ":");
            if (it.Update) MuxConsole.WriteInfo($"  Update available: /extensions update {it.Name}");
            if (it.Closed)
            {
                MuxConsole.WriteBody($"  \u25cb {it.Name}  {it.Description}");
                foreach (var p in it.Problems) MuxConsole.WriteWarning($"      {p}");
                continue;
            }
            var version = string.IsNullOrWhiteSpace(it.Version) ? "" : $" {it.Version}";
            MuxConsole.WriteBody($"  {(it.Enabled ? "\u25cf" : "\u25cb")} {it.Name}{version}{(it.Enabled ? "" : "  (disabled)")}");
            if (!string.IsNullOrWhiteSpace(it.Description)) MuxConsole.WriteMuted($"      {it.Description}");
            foreach (var line in it.Contributes) MuxConsole.WriteMuted($"      {line}");
            if (it.HasProcess) MuxConsole.WriteMuted($"      process: {it.Process}");
            foreach (var c in it.Conflicts.Where(c => c.Winner == it.Name))
                MuxConsole.WriteWarning($"      {c.What}: overrides {c.Loser} (/extensions disable {it.Name} to use {c.Loser}'s)");
            foreach (var p in it.Problems) MuxConsole.WriteWarning($"      {p}");
            foreach (var line in it.Stderr) MuxConsole.WriteMuted($"        {line}");
        }
        foreach (var p in other) MuxConsole.WriteWarning(p);
        MuxConsole.WriteMuted("/extensions open <name> opens one, /tiles <name> puts it next to the conversation. Also: close, update, enable, disable, trust, untrust <name>, new, reload.");
    }

    /// <summary>
    /// <c>/layout [shape|standard]</c>: show or switch the compose box shape (standard, rule, bracket, box, bubble, smooth,
    /// rail, bare). Saved as <c>console.tui.regions.compose.shape</c> in config.json (wins over extensions; standard removes
    /// it). Bare: a picker in the TUI, else the list.
    /// </summary>
    public static void HandleLayout(string userInput)
    {
        var choices = Extensions.LayoutCommand.Choices();
        string active = Extensions.LayoutCommand.Active();
        var parts = (userInput ?? "").Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        string? pick = parts.Length > 1 ? parts[1].Trim().ToLowerInvariant() : null;
        if (pick is null)
        {
            if (!MuxConsole.TuiActive && !MuxConsole.StdioMode)
            {
                MuxConsole.WriteInfo($"Layout: {active}. Available: {string.Join(", ", choices)}. Switch with /layout <name>.");
                return;
            }
            // Current layout first, so Esc (which keeps the row under the cursor) changes nothing.
            var order = choices.OrderBy(c => c == active ? 0 : 1).ToList();
            var labels = order.Select(c => c == active ? $"{c}  (current)" : c).ToList();
            pick = order[labels.IndexOf(MuxConsole.Select("Choose the input box layout (colours stay with /theme)", labels))];
        }
        if (!choices.Contains(pick))
        {
            MuxConsole.WriteWarning($"Unknown layout '{pick}'. Available: {string.Join(", ", choices)}");
            return;
        }
        // Already in effect (from your config or an extension; also Esc on the picker): change nothing.
        if (pick == active || !Extensions.LayoutCommand.Apply(App.Config.Console, pick, Extensions.LayoutCommand.ExtensionShape()))
        {
            MuxConsole.WriteMuted($"Layout is already {pick}.");
            return;
        }
        try { Common.SaveConfig(App.Config); }
        catch (Exception ex) { MuxConsole.WriteWarning($"Layout changed for this session, but config.json could not be saved: {ex.Message}"); }
        App.LoadExtensions(announce: false, quiet: true);   // re-applies console.tui over the extensions
        MuxConsole.WriteSuccess($"Layout set to '{pick}' (saved).");
    }

    /// <summary>Enable/disable/trust/untrust <paramref name="name"/>: save config.json, reload, and describe the result.</summary>
    private static string ApplyExtensionChange(string verb, string name, bool quiet = false)
    {
        var cfg = App.Config.Extensions;
        name = name.Trim().ToLowerInvariant();
        var loaded = Extensions.ExtensionRegistry.Loaded;
        bool known = loaded.Extensions.Any(e => e.Name == name) || loaded.Disabled.Any(e => e.Name == name);
        if (!known) return $"No installed extension named '{name}'." + (Extensions.ExtensionGallery.List().Any(i => i.Name == name) || Extensions.ExtensionHub.Find(name) is not null ? $" /extensions open {name} starts it." : "");
        bool changed = verb switch
        {
            "enable" => Extensions.ExtensionCatalog.SetEnabled(cfg, name, true),
            "disable" => Extensions.ExtensionCatalog.SetEnabled(cfg, name, false),
            "trust" => Extensions.ExtensionCatalog.SetTrusted(cfg, name, true),
            _ => Extensions.ExtensionCatalog.SetTrusted(cfg, name, false),
        };
        string done = verb switch { "enable" => "enabled", "disable" => "disabled", "trust" => "trusted", _ => "untrusted" };
        if (!changed) return $"'{name}' is already {done}.";
        if (!SaveExtensionsConfig()) return $"'{name}' {done} for this session, but config.json could not be saved.";
        App.LoadExtensions(announce: false, quiet: quiet);
        return $"'{name}' {done} (saved). New tools reach the agent from the next session.";
    }

    private static string ReloadExtensionsQuiet()
    {
        App.LoadExtensions(announce: false, quiet: true);
        return $"Reloaded: {Extensions.ExtensionRegistry.Loaded.Extensions.Count} enabled.";
    }

    private static bool SaveExtensionsConfig()
    {
        try { Common.SaveConfig(App.Config); return true; }
        catch (Exception) { return false; }   // SaveConfig already reported the error
    }

    // Open a manifest in $VISUAL/$EDITOR (waits, then reloads) or a path in the OS default app.
    private static string OpenExtensionPath(string path, bool edit)
    {
        // Only a terminal editor ($VISUAL/$EDITOR) needs the console; the OS default app opens in the background.
        bool terminal = edit && Extensions.ExtensionScaffold.TerminalEditor() is not null;
        try
        {
            bool waited;
            if (terminal) MuxConsole.TuiSuspend();
            using (terminal ? EscapeKeyListener.SuspendInput() : null) waited = Extensions.ExtensionScaffold.Open(path, edit);
            if (terminal) MuxConsole.TuiResume();
            if (!waited) return edit ? $"Opened {Path.GetFileName(path)}; press r to reload after saving." : $"Opened {path}.";
            App.LoadExtensions(announce: false, quiet: true);
            return "Saved and reloaded.";
        }
        catch (Exception ex)
        {
            if (terminal) MuxConsole.TuiResume();
            return $"Could not open {path}: {ex.Message}";
        }
    }

    // /extensions new: name, description, parts -> scaffold into <install>/Extensions, then reload.
    // Inside a session it can hand a drafting brief to the agent instead (returned as the prompt).
    private static string? NewExtensionWizard(string? name, bool inSession)
    {
        var cfg = App.Config.Extensions;
        name = string.IsNullOrWhiteSpace(name) ? MuxConsole.Prompt("New extension name (a-z, 0-9, '-')") : name;
        name = (name ?? "").Trim().ToLowerInvariant();
        if (name.Length == 0) { MuxConsole.WriteMuted("No extension created."); return null; }
        if (!Extensions.ExtensionRegistry.IsValidName(name)) { MuxConsole.WriteWarning($"'{name}' is not a valid name (a-z, 0-9 and '-', max 32 chars)."); return null; }
        var description = MuxConsole.Prompt("One-line description (optional)", "");
        var choices = new (string Label, Extensions.ExtensionScaffold.Parts Part)[]
        {
            ("Theme", Extensions.ExtensionScaffold.Parts.Theme),
            ("Spinner + quips", Extensions.ExtensionScaffold.Parts.Cosmetics),
            ("Footer chip (process)", Extensions.ExtensionScaffold.Parts.FooterChip),
            ("Slash command (process)", Extensions.ExtensionScaffold.Parts.Command),
            ("Agent tool (process)", Extensions.ExtensionScaffold.Parts.Tool),
            ("Tool interceptor (process)", Extensions.ExtensionScaffold.Parts.Intercept),
            ("Panel + command that opens it (process)", Extensions.ExtensionScaffold.Parts.Panel),
        };
        var picked = MuxConsole.MultiSelect("What should it include?", choices.Select(c => c.Label));
        var parts = choices.Where(c => picked.Contains(c.Label)).Aggregate(Extensions.ExtensionScaffold.Parts.None, (a, c) => a | c.Part);
        if (parts == Extensions.ExtensionScaffold.Parts.None) parts = Extensions.ExtensionScaffold.Parts.Theme;

        var root = Extensions.ExtensionRegistry.DefaultDirectory;
        if (Extensions.ExtensionScaffold.Scaffold(root, name, description, parts, out var error) is not { } dir)
        {
            MuxConsole.WriteWarning(error);
            return null;
        }
        bool process = (parts & Extensions.ExtensionScaffold.ProcessParts) != 0;
        var program = Extensions.ExtensionHub.ReadManifest(dir, out _)?.Process;
        if (process && MuxConsole.ConfirmExact($"[approve] Trust '{name}' so its process starts? It runs with your user permissions.",
                program is null ? [] : [ExactText.Program(program.Command, program.Args)], true))
            Extensions.ExtensionCatalog.SetTrusted(cfg, name, true);
        SaveExtensionsConfig();
        App.LoadExtensions(announce: false, quiet: true);
        MuxConsole.WriteSuccess($"Created {dir}. Edit extension.json{(process ? " and main.py" : "")}, then reload (r in /extensions).");
        if (!MuxConsole.Confirm(inSession ? "Have the agent build it out now?" : "Start an agent session to build it out?", false)) return null;
        var goal = MuxConsole.Prompt("What should it do?", "");
        if (string.IsNullOrWhiteSpace(goal)) return null;
        var brief = ExtensionBrief(name, dir, goal.Trim(), process);
        if (inSession) return brief;
        QueueAgentSession(brief);
        return null;
    }

    /// <summary>
    /// At the menu there is no agent: queue <paramref name="openingGoal"/> as the first message of a new
    /// <c>/agent</c> session, which the menu loop starts next (the session stays interactive afterwards).
    /// </summary>
    internal static void QueueAgentSession(string openingGoal)
    {
        SingleAgentOrchestrator.PendingOpeningGoal = openingGoal;
        SingleAgentOrchestrator.PendingReplCommand = "/agent";
    }

    /// <summary>The agent's brief for building out a scaffolded extension: exact paths, the docs sections, the rules.</summary>
    internal static string ExtensionBrief(string name, string dir, string goal, bool process) =>
        $"""
        Build out the Mux extension "{name}" so that it: {goal}

        - Folder: {dir}
        - Manifest: {Path.Combine(dir, Extensions.ExtensionRegistry.ManifestFileName)}{(process ? $"\n- Process: {Path.Combine(dir, "main.py")}" : "")}
        - Read these two sections of {Path.Combine(PlatformContext.ContextDirectory, "DOCS.md")} in full FIRST (grep for the
          headings, then read to the next '## '): '## Extensions' (every manifest key, built-in theme names, footer
          ids, TUI region styles (tui), limits, the JSON-RPC protocol both ways incl. the host API and panel elements, trust, sandbox) and '## Event Hooks' (the table of every
          event name and the fields it carries). Use only what they document; if you need something they do not
          cover, say so instead of guessing.
        - Edit only files inside that folder; do not edit config.json (the user trusts/enables in /extensions).{(process ? ProcessRules : "")}
        - Validate extension.json is valid JSON. When done, tell the user to press r in /extensions (or run
          /extensions reload) and check the details pane for problems.
        """;

    private const string ProcessRules = """

        - Process rules: stdout carries only JSON-RPC lines (UTF-8), logs go to stderr; test it by piping JSON
          lines into it before finishing (the scaffolded process file answers every message; keep that shape).
        """;

    /// <summary>List every preset with a one-line color swatch row + the active marker.</summary>
    private static void ShowThemeGallery()
    {
        MuxConsole.WriteInfo($"Themes (active: {Theme.Active.Name}). Apply with /theme <name>:");
        foreach (var t in Theme.All)
        {
            string mark = t.Name == Theme.Active.Name ? "*" : " ";
            string swatch =
                $"[{t.Banner}]\u2588\u2588[/]" +
                $"[{t.Accent}]\u2588\u2588[/]" +
                $"[{t.Success}]\u2588\u2588[/]" +
                $"[{t.Warning}]\u2588\u2588[/]" +
                $"[{t.Error}]\u2588\u2588[/]" +
                $"[{t.Info}]\u2588\u2588[/]" +
                $"[{t.Muted}]\u2588\u2588[/]" +
                // Background shades preview: card fill (with accent text) + the compose-band shade,
                // so /theme shows how the docked footer + expanded cards will look under each preset.
                $"  [{t.Accent} on {t.CardBg}] card [/][{t.Muted} on {t.InputBg}] input [/]";
            MuxConsole.WriteMarkup($"  {mark} {swatch}  [{t.Prompt}]{t.Name}[/]",
                stdioFallback: $"  {mark} {t.Name}");
        }
    }

    /// <summary>Render a labelled swatch + a tiny sample of themed chrome for one theme.</summary>
    private static void RenderThemePreview(Theme t)
    {
        MuxConsole.WriteMarkup($"  [{t.Banner}]\u25CF MUX-SWARM[/]  [{t.Muted}](preview)[/]", stdioFallback: null);
        MuxConsole.WriteMarkup($"  [{t.Accent}]\u203a accent[/]   [{t.Success}]\u2713 success[/]   "
            + $"[{t.Warning}]\u26a0 warning[/]   [{t.Error}]\u2717 error[/]", stdioFallback: null);
        MuxConsole.WriteMarkup($"  [{t.MdHeading}]# heading[/]   [{t.MdCode}]`code`[/]   "
            + $"[{t.MdLink}]link[/]   [{t.MdQuote}]> quote[/]", stdioFallback: null);
        MuxConsole.WriteMarkup($"  [{t.Agent}]CodeAgent[/] [{t.Prompt}]ready.[/]", stdioFallback: null);
        // Background shades: the expanded-card fill and the compose-field band (the docked footer look).
        MuxConsole.WriteMarkup($"  [{t.Accent} on {t.CardBg}] \u2502 expanded card body [/]   "
            + $"[{t.Muted} on {t.InputBg}] \u2502 input band [/]", stdioFallback: null);
    }
}
