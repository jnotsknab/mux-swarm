using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine.NativeTools;
using MuxSwarm.State;

namespace MuxSwarm.Engine;

/// <summary>
/// Multi-agent swarm system 
/// </summary>
public static class MultiAgentOrchestrator
{
    //TODO: Refactor this mess..

    public static readonly string PromptsDir = PlatformContext.PromptsDirectory;
    public static readonly string SessionDir = PlatformContext.SessionsDirectory;
    public static readonly string SwarmConfPath = PlatformContext.SwarmPath;
    private static readonly string FallbackOrchPromptPath = Path.Combine(PromptsDir, "orchestrator.md");
    private static bool _sessionDirty = false;
    private static uint _swarmTokens;
    private static string _orchestratorModelId;

    /// <summary>Max chars for truncated tool results shown in the indicator.</summary>
    private const int ToolResultPreviewLength = 250;

    public static Dictionary<string, (AIAgent Agent, AgentSession Session, Common.AgentDefinition Def)> Specialists = new();

    public static IChatClient? CompactionClient;
    public static SwarmConfig? SwarmConfig;
    private static List<Common.AgentDefinition> AgentDefs = Common.GetAgentDefinitions(SwarmConfPath);

    /// <summary>
    /// Captures a compacted delegation result with structured metadata.
    /// </summary>
    public record DelegationResult(
        string AgentName,
        string CompactedResult,
        string? Status,
        string? Summary,
        string? Artifacts,
        string? RawHandle = null,
        string? RawPath = null,
        int RawLen = 0
    );

    /// <summary>
    /// Tracks retry state per sub-task key (agentName + task hash) to inject
    /// progressively stronger recovery hints on each retry.
    /// </summary>
    private record RetryState(int AttemptCount, string? LastFailureReason);

    /// <summary>Truncate and collapse whitespace for tool result previews.</summary>
    private static string TruncateResult(string? result, int maxLength = ToolResultPreviewLength)
    {
        if (string.IsNullOrEmpty(result)) return "";
        string clean = System.Text.RegularExpressions.Regex.Replace(result.Trim(), @"\s+", " ");
        return clean.Length > maxLength ? clean[..maxLength] + "..." : clean;
    }


    private static IList<AITool> GetOrchestratorFilteredToolsFromConfig(IList<AITool> mcpTools)
    {
        if (!File.Exists(SwarmConfPath))
            return new List<AITool>(); // safe default

        try
        {
            var json = File.ReadAllText(SwarmConfPath);
            var config = JsonSerializer.Deserialize<SwarmConfig>(json);

            var orch = config?.Orchestrator;
            if (orch == null)
                return new List<AITool>();

            return Common.ApplyToolFilter(
                tools: mcpTools,
                mcpServers: orch.McpServers,
                toolPatterns: orch.ToolPatterns,
                includeAllWhenEmpty: false,
                agentName: "Orchestrator"
            );
        }
        catch
        {
            return new List<AITool>();
        }
    }

    private static string GetOrchestratorPromptPath()
    {
        if (File.Exists(SwarmConfPath))
        {
            try
            {
                var json = File.ReadAllText(SwarmConfPath);
                var config = JsonSerializer.Deserialize<SwarmConfig>(json);

                if (config?.Orchestrator?.PromptPath != null)
                {
                    var path = config.Orchestrator.PromptPath;
                    return Path.IsPathRooted(path) ? path : Path.Combine(PromptsDir, path);
                }
            }
            catch { /* use default */ }
        }
        return FallbackOrchPromptPath;
    }

    //Core Orchestration

    /// <summary>
    /// Run the session. <c>session_end</c> fires exactly once on every exit (completed, cancelled with
    /// Esc/Ctrl+C or an error), carrying how it ended.
    /// </summary>
    public static async Task RunAsync(
        Func<string, IChatClient> chatClientFactory,
        IList<AITool> mcpTools,
        Dictionary<string, string> agentModels,
        int maxOrchestratorIterations = -1,
        int maxSubAgentIterations = -1,
        bool prodMode = false,
        string? incomingGoal = null,
        bool continuous = false,
        bool shouldPlan = false,
        string? goalId = null,
        uint minDelaySeconds = 300,
        uint persistIntervalSeconds = 60,
        uint sessionRetention = 0,
        CancellationToken cancellationToken = default,
        bool persistSession = true)
    {
        string outcome = "complete";
        try
        {
            await RunCoreAsync(chatClientFactory: chatClientFactory, mcpTools: mcpTools, agentModels: agentModels, maxOrchestratorIterations: maxOrchestratorIterations, maxSubAgentIterations: maxSubAgentIterations, prodMode: prodMode, incomingGoal: incomingGoal, continuous: continuous, shouldPlan: shouldPlan, goalId: goalId, minDelaySeconds: minDelaySeconds, persistIntervalSeconds: persistIntervalSeconds, sessionRetention: sessionRetention, cancellationToken: cancellationToken, persistSession: persistSession);
            if (cancellationToken.IsCancellationRequested) outcome = "interrupted";
        }
        catch (OperationCanceledException) { outcome = "interrupted"; throw; }
        catch { outcome = "error"; throw; }
        finally
        {
            HookWorker.Enqueue(new HookEvent { Event = "session_end", Agent = "Orchestrator", Summary = outcome, Timestamp = DateTimeOffset.UtcNow });
        }
    }

    private static async Task RunCoreAsync(
        Func<string, IChatClient> chatClientFactory,
        IList<AITool> mcpTools,
        Dictionary<string, string> agentModels,
        int maxOrchestratorIterations = -1,
        int maxSubAgentIterations = -1,
        bool prodMode = false,
        string? incomingGoal = null,
        bool continuous = false,
        bool shouldPlan = false,
        string? goalId = null,
        uint minDelaySeconds = 300,
        uint persistIntervalSeconds = 60,
        uint sessionRetention = 0,
        CancellationToken cancellationToken = default,
        bool persistSession = true)
    {
        AgentDefs = Common.GetAgentDefinitions(SwarmConfPath);

        // Merge native tools (Filesystem + shell/REPL) into the pool so the per-agent and
        // orchestrator ToolFilters gate them like MCP tools (swarm.json mcpServers "Filesystem"/"Shell").
        mcpTools = new List<AITool>(mcpTools);
        foreach (var nt in NativeToolRegistry.BuildPool(App.Config)) mcpTools.Add(nt);

        if (maxOrchestratorIterations < 0) maxOrchestratorIterations = ExecutionLimits.Current.MaxOrchestratorIterations;
        if (maxSubAgentIterations < 0) maxSubAgentIterations = ExecutionLimits.Current.MaxSubAgentIterations;

        try
        {
            SwarmConfig = JsonSerializer.Deserialize<SwarmConfig>(File.ReadAllText(SwarmConfPath));
        }
        catch {/*Defaults*/ }

        /*
        ExecutionLimits.Current = swarmConfig?.ExecutionLimits ?? new();
        */

        string orchestratorPromptPath = GetOrchestratorPromptPath();

        // SkillLoader.LoadSkills();

        Specialists = new Dictionary<string, (AIAgent Agent, AgentSession Session, Common.AgentDefinition Def)>();

        var taskCompleteTool = AIFunctionFactory.Create(
            method: (
                [Description("Status of the task: 'success', 'failure', or 'partial'")] string status,
                [Description("Summary of what was accomplished or why it failed")] string summary,
                [Description("Optional comma-separated list of file paths or identifiers produced")] string? artifacts
            ) =>
            {
                RunResult.Report(status == "success" ? summary : $"[{status}] {summary}");   // daemon/webhook callback result
                if (status == "success")
                    MuxConsole.WriteTaskComplete("Task", summary, "success");
                else
                {
                    MuxConsole.WriteWarning($"Task {status}: {summary}");
                    HookWorker.Emit("task_complete", "Task", summary, data: ("status", status));
                }

                if (!string.IsNullOrEmpty(artifacts))
                    MuxConsole.WriteMuted($"  Artifacts: {artifacts}");

                return "Task marked as complete.";
            },
            name: "signal_task_complete",
            description: "Call this when the current goal or sub-task is completed or has failed. " +
                        "Provide a status ('success', 'failure', or 'partial'), a summary of what was accomplished, " +
                        "and optionally any file paths or identifiers produced."
        );

        var delegationResults = new List<DelegationResult>();
        var retryRegistry = new Dictionary<string, RetryState>();
        _sessionDirty = false;

        HookWorker.SetGoalId(goalId);
        HookWorker.Enqueue(new HookEvent
        {
            Event = "session_start",
            Agent = "Orchestrator",
            Summary = "swarm",
            Text = incomingGoal,
            Timestamp = DateTimeOffset.UtcNow
        });

        using var sessionSpan = OtelTracer.GetSource().StartActivity("swarm_session");
        sessionSpan?.SetTag("mode", "swarm");
        sessionSpan?.SetTag("goal_id", goalId);

        // Size-tiered delegation retention scope: spilled raw + the cumulative lead-cap counter are
        // keyed off this id so a whole swarm session shares one retention dir and budget.
        var delegationScope = goalId ?? sessionSpan?.Id ?? DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        DelegationStore.SetScope(delegationScope);
        DelegationStore.ResetScope(delegationScope);
        sessionSpan?.SetTag("continuous", continuous);
        sessionSpan?.SetTag("max_iterations", maxOrchestratorIterations);
        OtelMetrics.SessionsStarted.Add(1, new KeyValuePair<string, object?>("mode", "swarm"));

        try
        {
            var compactionModel = agentModels.GetValueOrDefault("Compaction", agentModels["Orchestrator"]);
            CompactionClient = chatClientFactory(compactionModel);
        }
        catch { /* falls back to extractive only */ }

        ChatOptions? compactionChatOptions = SwarmConfig?.CompactionAgent?.ModelOpts?.ToChatOptions();

        async Task<string> ExecuteDelegation(
            string agentName,
            string task,
            string callerName,
            bool restrictToSpecialists)
        {
            using var delegationCancellation = ExecutionCancellation.Link(cancellationToken);
            using var delegationOwnership = ExecutionCancellation.Enter(delegationCancellation.Token);
            delegationCancellation.Token.ThrowIfCancellationRequested();
            if (restrictToSpecialists && agentName == "Orchestrator")
                return "[ERROR] Sub-agents cannot delegate back to the Orchestrator.";

            if (!Specialists.TryGetValue(agentName, out var specialist))
            {
                var available = restrictToSpecialists
                    ? string.Join(", ", Specialists.Keys.Where(k => k != "Orchestrator"))
                    : string.Join(", ", Specialists.Keys);
                return $"[ERROR] Unknown agent '{agentName}'. Available agents: {available}";
            }

            // The Orchestrator may not delegate to itself; a specialist persona may fan out to
            // its own kind (isolated sub-agent per call, depth-bounded by retry/iteration limits).
            if (agentName == callerName && callerName.Equals("Orchestrator", System.StringComparison.OrdinalIgnoreCase))
                return $"[ERROR] The Orchestrator cannot delegate to itself.";

            string retryKey = $"{agentName}:{Math.Abs(task.GetHashCode())}";
            retryRegistry.TryGetValue(retryKey, out var retryState);
            int attemptNumber = (retryState?.AttemptCount ?? 0) + 1;

            using var delegationSpan = OtelTracer.GetSource().StartActivity("delegation");
            delegationSpan?.SetTag("from", callerName);
            delegationSpan?.SetTag("to", agentName);
            delegationSpan?.SetTag("attempt", attemptNumber);
            var delegationSw = Stopwatch.StartNew();

            var flowId = HookWorker.NextFlowId("d");
            // Per-copy display label (see RunSubAgentAsync); released when this delegation ends.
            var label = ParallelSwarmOrchestrator.AcquireInstanceLabel(agentName);
            MuxConsole.WriteDelegation(callerName, label, task, flowId: flowId);
            string? endStatus = null;
            using var flowScope = HookWorker.BeginFlow(callerName, flowId);
            try
            {
            if (attemptNumber > 1)
                MuxConsole.WriteWarning($"RETRY {attemptNumber}/{ExecutionLimits.Current.MaxSubTaskRetries} — Prior failure: {retryState?.LastFailureReason ?? "unknown"}");

            string enrichedTask = task;
            await MuxConsole.WithSpinnerAsync($"Preparing context for {agentName}", async () =>
            {
                enrichedTask = await EnrichTaskWithCrossAgentContext(
                    task, agentName, delegationResults, CompactionClient, compactionChatOptions);

                if (attemptNumber > 1 && retryState != null)
                    enrichedTask = InjectRetryHint(enrichedTask, attemptNumber, retryState.LastFailureReason);
            });

            var (rawResult, status, summary, artifacts) = await RunSubAgentAsync(
                specialist, enrichedTask, maxSubAgentIterations, delegationCancellation.Token, prodMode: prodMode, label: label);
            endStatus = status;

            bool succeeded = status == "success";
            if (!succeeded)
            {
                retryRegistry[retryKey] = new RetryState(
                    AttemptCount: attemptNumber,
                    LastFailureReason: summary ?? "No summary provided"
                );

                if (attemptNumber >= ExecutionLimits.Current.MaxSubTaskRetries)
                    MuxConsole.WriteError($"{agentName} failed {ExecutionLimits.Current.MaxSubTaskRetries} times on this sub-task.");
            }
            else
            {
                retryRegistry.Remove(retryKey);
            }

            string compacted = "";
            DelegationStore.Retained? retained = null;
            await MuxConsole.WithSpinnerAsync($"Compacting {agentName} result", async () =>
            {
                (compacted, retained) = await DelegationStore.TierResultAsync(
                    DelegationStore.CurrentScope,
                    agentName,
                    rawResult,
                    status,
                    summary,
                    artifacts,
                    CompactionClient,
                    compactionChatOptions);
            });

            delegationResults.Add(new DelegationResult(agentName, compacted, status, summary, artifacts,
                retained?.Handle, retained?.Path, retained?.RawLen ?? 0));

            if (prodMode)
                compacted = $"[[START_AGENT_TURN]]{agentName}[[END_AGENT_NAME]]{compacted}[[END_AGENT_TURN]]";

            if (!succeeded && attemptNumber >= ExecutionLimits.Current.MaxSubTaskRetries)
            {
                compacted += $"\n[RETRY_EXHAUSTED] {agentName} failed {ExecutionLimits.Current.MaxSubTaskRetries} attempts. " +
                             $"Last reason: {retryState?.LastFailureReason ?? summary}. " +
                             "Consider a different approach or agent, or surface this to the user.";
            }

            delegationSw.Stop();
            Telemetry.TelemetrySink.RecordDelegation(callerName, agentName, delegationSw.ElapsedMilliseconds, succeeded);
            OtelMetrics.Delegations.Add(1,
                new KeyValuePair<string, object?>("from", callerName),
                new KeyValuePair<string, object?>("to", agentName));
            OtelMetrics.DelegationDuration.Record(delegationSw.ElapsedMilliseconds,
                new KeyValuePair<string, object?>("to", agentName));

            if (!succeeded)
                OtelMetrics.SubTaskRetries.Add(1, new KeyValuePair<string, object?>("agent", agentName));

            return string.IsNullOrWhiteSpace(compacted)
                ? $"[{agentName} completed but returned no output]"
                : compacted;
            }
            catch (OperationCanceledException) { endStatus ??= "cancelled"; throw; }
            finally
            {
                ParallelSwarmOrchestrator.ReleaseInstanceLabel(label);
                HookWorker.DelegationEnd(callerName, label, flowId, endStatus, delegationSw.ElapsedMilliseconds, attemptNumber);
            }
        }

        var delegateTool = AIFunctionFactory.Create(
            method: async (
                [Description("Name of the specialist agent to delegate to")] string agentName,
                [Description("The specific sub-task or instruction for the agent")] string task,
                [Description("When true, fire the delegation into the BACKGROUND and return its job id immediately so you keep working; track it with check_delegations (waitSeconds blocks until real progress). Default false blocks until the agent finishes and returns its result.")]
                bool background = false,
                CancellationToken invocationToken = default
            ) =>
            {
                using var invocationOwner = ExecutionCancellation.Enter(invocationToken.CanBeCanceled ? invocationToken : ExecutionCancellation.Current);
                invocationToken.ThrowIfCancellationRequested();
                // Non-blocking path (v0.14.1): the orchestrator keeps sequencing other work while
                // this specialist runs detached; results are collected via check_delegations
                // (same DetachedRunner registry the single-agent lead uses).
                if (background)
                {
                    var job = await DetachedRunner.LaunchAsync(
                        agentName, task, chatClientFactory, agentModels, invocationToken);
                    return job is null
                        ? $"[delegate_to_agent] Could not launch '{agentName}' in the background (unknown agent?)."
                        : $"[delegate_to_agent \u00b7 background] {job.Id} <- {agentName} launched; it runs while you continue. " +
                          "Track/collect with check_delegations (pass waitSeconds to block until real progress).";
                }
                return await ExecuteDelegation(agentName, task, "Orchestrator", restrictToSpecialists: false);
            },
            name: "delegate_to_agent",
            description: "Delegates a sub-task to a specialist agent and returns their result. " +
                         "Use this to assign work to the appropriate agent based on the task type. " +
                         "Pass background=true to launch it detached and keep working (track with check_delegations). " +
                         Common.DelegableAgentNames()
        );

        var subAgentDelegateTool = AIFunctionFactory.Create(
            method: async (
                [Description("Name of the specialist agent to delegate to. Cannot delegate to Orchestrator.")] string agentName,
                [Description("The specific sub-task or instruction for the specialist agent")] string task,
                CancellationToken invocationToken = default
            ) =>
            {
                using var invocationOwner = ExecutionCancellation.Enter(invocationToken.CanBeCanceled ? invocationToken : ExecutionCancellation.Current);
                invocationToken.ThrowIfCancellationRequested();
                return await ExecuteDelegation(agentName, task, "SubAgent", restrictToSpecialists: true);
            },
            name: "delegate_to_agent",
            description: "Delegate a sub-task to a specialist agent by name. Use when a task would be better handled by another agent based on their specialization, or when offloading would improve efficiency. Cannot delegate to the Orchestrator. " +
                         Common.DelegableAgentNames()
        );

        //Build specialist agents
        await MuxConsole.WithSpinnerAsync("Initializing specialist agents", async () =>
        {
            foreach (var def in AgentDefs)
            {
                string prompt = await Common.LoadPromptAsync(def.SystemPromptPath);

                if (def.CanDelegate)
                {
                    var roster = AgentDefs
                        .Where(a => a.Name != def.Name && a.Name != "Orchestrator")
                        .Select(a => $"- {a.Name}: {a.Description}")
                        .ToList();

                    prompt += "\n\n(NOTICE) You have sub-agent delegation enabled via the delegate_to_agent tool. Available agents you can delegate to:\n"
                              + string.Join("\n", roster);

                    prompt += """

                                  ## Memory Policy (MANDATORY)

                                  **At the START of your task:** Relevant BRAIN.md / MEMORY.md context is usually already injected above - read it first. If a stub points to a heavy store (`-> KG:<entity>` or `-> chroma:<coll>/<id>`), follow it with a DIRECT lookup, not a fresh re-search. For broader prior context not already provided, delegate to MemoryAgent to search for related decisions, research, or artifacts before beginning work. Skip the delegation if context was already passed in your task instructions.

                                  **At the END of your task:** It is recommended you delegate to MemoryAgent to persist your findings before calling signal_task_complete. Better safe than sorry when coming to your memory. Pass it:
                                  - Task name and outcome (success/failure)
                                  - Key findings or decisions made
                                  - Artifact paths written to NAS (if any)
                                  - A summary of what you did and which agents helped

                              """;
                }

                IList<AITool> filteredTools = def.ToolFilter(mcpTools);

                if (filteredTools.Count == 0)
                    MuxConsole.WriteWarning($"{def.Name} matched 0 tools. Check mcpServers in swarm.json or ToolFilter. (Sub-Agent Delegation is {(def.CanDelegate ? "enabled" : "disabled")})");
                else if (App.VerboseInit)
                    MuxConsole.WriteSuccess($"{def.Name} has {filteredTools.Count} tools available. (Sub-Agent Delegation is {(def.CanDelegate ? "enabled" : "disabled")})");

                string modelId = agentModels.GetValueOrDefault(def.Name, agentModels["Orchestrator"]);
                // /insight: the specialist's own context line (inert while off); orchestrator/compaction clients are untouched.
                IChatClient client = Insight.InsightClient.ForSubAgent(chatClientFactory(modelId), def.Name);

                VisionConfig? swarmVision = App.SwarmConfig?.VisionAgent;
                var visionModelId = swarmVision?.Model;

                var analyzeImageTool = !string.IsNullOrEmpty(visionModelId)
                    ? LocalAiFunctions.CreateAnalyzeImageTool(chatClientFactory, visionModelId)
                    : null;

                var listSkillsTool = AIFunctionFactory.Create(
                    method: () =>
                    {
                        var skills = SkillLoader.GetSkillMetadata(def.Name);
                        return string.Join("\n", skills.Select(s => $"- {s.Name}: {s.Description}"));
                    },
                    name: "list_skills",
                    description: SkillUsageGuidance.ListDescription + "Returns available skill names and descriptions.");

                var readSkillTool = AIFunctionFactory.Create(
                    method: (
                        [System.ComponentModel.Description(SkillUsageGuidance.SkillNameDescription)]
                        string skillName) =>
                    {
                        var content = SkillLoader.ReadSkill(skillName);
                        if (content != null)
                            return content;

                        var available = SkillLoader.GetSkillMetadata(def.Name);
                        var listing = string.Join("\n", available.Select(s => $"- {s.Name}: {s.Description}"));
                        return $"Skill '{skillName}' not found. Here are the currently available skills — call read_skill again with a valid name:\n{listing}";
                    },
                    name: "read_skill",
                    description: SkillUsageGuidance.ReadDescription);

                var taskCompleteTool = AIFunctionFactory.Create(
                    method: (
                        [Description("Status of the task: 'success', 'failure', or 'partial'")] string status,
                        [Description("Summary of what was accomplished or why it failed")] string summary,
                        [Description("Optional comma-separated list of file paths or identifiers produced")] string? artifacts
                    ) =>
                    {
                        if (status == "success")
                            MuxConsole.WriteTaskComplete("Task", summary, "success");
                        else
                        {
                            MuxConsole.WriteWarning($"Task {status}: {summary}");
                            HookWorker.Emit("task_complete", "Task", summary, data: ("status", status));
                        }

                        if (!string.IsNullOrEmpty(artifacts))
                            MuxConsole.WriteMuted($"  Artifacts: {artifacts}");

                        return "Task marked as complete.";
                    },
                    name: "signal_task_complete",
                    description: "Call this when the current goal or sub-task is completed or has failed. " +
                                 "Provide a status ('success', 'failure', or 'partial'), a summary of what was accomplished, " +
                                 "and optionally any file paths or identifiers produced."
                );

                var agentTools = new List<AITool> { taskCompleteTool, listSkillsTool, readSkillTool, LocalAiFunctions.SleepTool, LocalAiFunctions.MuxRefreshTool };
                if (analyzeImageTool != null) agentTools.Add(analyzeImageTool);
                if (def.CanDelegate) agentTools.Add(subAgentDelegateTool);
                agentTools.AddRange(filteredTools);

                var agentChatOptions = new ChatOptions
                {
                    Instructions = prompt + Insight.InsightPrompt.ForSubAgent(),
                    Tools = agentTools
                };

                var agentConfigOpts = SwarmConfig?.Agents?
                    .FirstOrDefault(a => a.Name.Equals(def.Name, StringComparison.OrdinalIgnoreCase))
                    ?.ModelOpts;

                if (agentConfigOpts?.ToChatOptions() is { } modelChatOpts)
                {
                    agentChatOptions.Temperature = modelChatOpts.Temperature;
                    agentChatOptions.TopP = modelChatOpts.TopP;
                    agentChatOptions.TopK = modelChatOpts.TopK;
                    agentChatOptions.MaxOutputTokens = modelChatOpts.MaxOutputTokens;
                    agentChatOptions.FrequencyPenalty = modelChatOpts.FrequencyPenalty;
                    agentChatOptions.PresencePenalty = modelChatOpts.PresencePenalty;
                    agentChatOptions.Seed = modelChatOpts.Seed;
                    agentChatOptions.Reasoning = modelChatOpts.Reasoning;
                    agentChatOptions.AdditionalProperties = modelChatOpts.AdditionalProperties;
                }

                // /ultra: raise delegated sub-agent reasoning too when configured.
                if (App.UltraMode && App.Config.Ultra.IncludeSubAgents)
                    UltraReasoning.Apply(agentChatOptions);

                var agent = client.AsAIAgent(new ChatClientAgentOptions
                {
                    Name = def.Name,
                    ChatOptions = agentChatOptions
                });

                var session = await agent.CreateSessionAsync();

                //agents initialized
                Specialists[def.Name] = (agent, session, def);
            }
        });

        if (!App.VerboseInit)
            MuxConsole.WriteSuccess($"{Specialists.Count} specialists ready. (use /verbose for per-agent detail)");

        //Build the orchestrator

        string orchestratorPrompt = await Common.LoadPromptAsync(orchestratorPromptPath);

        orchestratorPrompt += PreambleBuilder.Build("Orchestrator", continuous, shouldPlan, App.UltraMode);

        string agentRoster = string.Join("\n", AgentDefs.Select(d =>
            $"  - {d.Name}: {d.Description}"));
        orchestratorPrompt += $"\n\nAvailable agents:\n{agentRoster}";


        // Load or create continuous state
        CurrentStateMetadata? state = null;
        if (continuous)
        {
            goalId ??= Guid.NewGuid().ToString("N")[..8];
            HookWorker.SetGoalId(goalId);
            state = ContinuousStateManager.Load(goalId, SessionDir)
                    ?? new CurrentStateMetadata(
                        goalId, incomingGoal!, 0, DateTime.MinValue,
                        DateTime.Now, "running", minDelaySeconds);

            if (state.Status == "sleeping" && state.NextWakeAt > DateTime.Now)
            {
                var remaining = state.NextWakeAt - DateTime.Now;
                await MuxConsole.WithSpinnerAsync($"Resuming — sleeping remaining {remaining.TotalSeconds:F0}s", async () =>
                {
                    await Task.Delay(remaining, cancellationToken);
                });
            }

            if (state.Iteration > 0)
                orchestratorPrompt += $"""

                                       [CONTINUOUS RESUME]
                                       Goal ID: {goalId}
                                       Iteration: {state.Iteration}
                                       Last completed: {state.LastCompletedAt:yyyy-MM-dd HH:mm:ss}
                                       """;
        }

        string sessionContext = SessionSummarizer.BuildRollingContext(SessionDir);
        if (!string.IsNullOrEmpty(sessionContext))
            orchestratorPrompt += $"\n\n{sessionContext}";

        string orchestratorModelId = agentModels["Orchestrator"];
        _orchestratorModelId = orchestratorModelId;
        IChatClient orchestratorClient = chatClientFactory(orchestratorModelId);

        var orchestratorFilteredTools = GetOrchestratorFilteredToolsFromConfig(mcpTools);

        if (orchestratorFilteredTools.Count == 0)
            MuxConsole.WriteMuted("Orchestrator has 0 MCP tools (ToolFilter). Using built-in tools only.");
        else if (App.VerboseInit)
            MuxConsole.WriteSuccess($"Orchestrator has {orchestratorFilteredTools.Count} MCP tools available");

        var orchestratorTools = (IList<AITool>)[
            delegateTool,
            taskCompleteTool,
            LocalAiFunctions.ListSkillsTool,
            LocalAiFunctions.ReadSkillTool,
            LocalAiFunctions.SleepTool,
            LocalAiFunctions.MuxRefreshTool,
            LocalAiFunctions.ReadDelegationTool,
            // Poll/WAIT on background delegations (shared with the single-agent lead;
            // wait_job_progress semantics via waitSeconds).
            DetachedRunner.CreateCheckDelegationsTool(),
            ..orchestratorFilteredTools
        ];

        if (shouldPlan) orchestratorTools.Add(LocalAiFunctions.AskUserTool);
        var orchChatOptions = new ChatOptions
        {
            Instructions = orchestratorPrompt,
            Tools = orchestratorTools
        };

        if (SwarmConfig?.Orchestrator?.ModelOpts?.ToChatOptions() is { } orchModelOpts)
        {
            orchChatOptions.Temperature = orchModelOpts.Temperature;
            orchChatOptions.TopP = orchModelOpts.TopP;
            orchChatOptions.TopK = orchModelOpts.TopK;
            orchChatOptions.MaxOutputTokens = orchModelOpts.MaxOutputTokens;
            orchChatOptions.FrequencyPenalty = orchModelOpts.FrequencyPenalty;
            orchChatOptions.PresencePenalty = orchModelOpts.PresencePenalty;
            orchChatOptions.Seed = orchModelOpts.Seed;
            orchChatOptions.Reasoning = orchModelOpts.Reasoning;
            orchChatOptions.AdditionalProperties = orchModelOpts.AdditionalProperties;
        }

        // /ultra: the orchestrator is the lead agent in swarm mode — always escalate when on.
        if (App.UltraMode)
            UltraReasoning.Apply(orchChatOptions);

        AIAgent orchestratorAgent = orchestratorClient.AsAIAgent(new ChatClientAgentOptions
        {
            Name = "Orchestrator",
            ChatOptions = orchChatOptions
        });

        var orchestratorSession = await orchestratorAgent.CreateSessionAsync();

        AgentSession currentOrchestratorSession = orchestratorSession;
        string currentIterationSessionDir = string.Empty;

        await using var persister = new SeshPersistor(
            async () =>
            {
                if (!persistSession || !_sessionDirty || string.IsNullOrEmpty(currentIterationSessionDir)) return;
                await Common.PersistSessionsAsync(orchestratorAgent, currentOrchestratorSession, Specialists, currentIterationSessionDir);
            },
            intervalSeconds: (int)persistIntervalSeconds
        );

        if (continuous)
            persister.Start();

        bool goalFromArgs = !string.IsNullOrEmpty(incomingGoal);

        if (!prodMode && !goalFromArgs)
            MuxConsole.WriteBody("Agent Swarm system ready. Enter a goal (or /qm to quit):");

        if (!prodMode)
            MuxConsole.WriteMuted("Press [Escape] during execution to cancel the current goal.");

        // The live TUI already docks a full-width rule above the footer; emitting another
        // here would double the separator. Only draw the classic rule off the TUI path.
        if (!MuxConsole.IsTui)
        {
            MuxConsole.WriteLine();
            MuxConsole.WriteRule();
        }

        // Switch the docked-footer slash palette to the in-session (unified) command set so the
        // session-agnostic meta commands (/background, /daemon, /kanban) and the slash-anywhere
        // REPL hand-off are discoverable here, not just the top-level mode-launch set. The App
        // menu re-asserts top-level scope when control returns, so this is self-restoring.
        MuxConsole.EnableDockedFooter(topLevel: false);
        var toolsCatalog = ToolCatalog.FromTools(orchestratorTools, "Orchestrator tools");
        MuxConsole.SetToolBrowserCatalog(toolsCatalog);
        MuxConsole.SetTuiModel(_orchestratorModelId);
        MuxConsole.SetTuiEffort(null);
        MuxConsole.SetTuiTokenBreakdown(0, 0);
        MuxConsole.SetTuiToolCalls(0);
        MuxConsole.ResetTuiTurnClock();
        MuxConsole.UpdateDockedFooter(0, 0, shouldPlan, App.UltraMode, false, giga: App.GigaMode);

        //Main loop 
        while (!cancellationToken.IsCancellationRequested)
        {
            string goal;

            if (goalFromArgs)
            {
                goal = incomingGoal!;
            }
            else
            {
                if (!prodMode) MuxConsole.WriteInline($"[{MuxConsole.PromptColor}]> [/]", "> ");
                string? input = ModelSwitch.NextInput(() => MuxConsole.ReadInput());

                if (string.IsNullOrEmpty(input) || input.Trim().Equals("/qm", StringComparison.OrdinalIgnoreCase) ||
                    input.Trim().Equals("/qc", StringComparison.OrdinalIgnoreCase))
                {
                    MuxConsole.WriteSuccess("Exited from Swarm interface successfully!");
                    break;
                }

                // Session-agnostic meta commands (/background, /daemon, /kanban) + slash-anywhere
                // REPL hand-off, mirroring the single-agent loop. Handled in place -> re-prompt;
                // a confirmed REPL command checkpoints to PendingReplCommand and ends the loop so
                // the top-level menu runs it. Non-meta input falls through as a goal.
                HookWorker.CommandExecuted(input, "swarm", "Orchestrator");
                // /setmodel between goals: rebuild the orchestrator (each goal starts a fresh session) and
                // any changed specialist on the new model; Swarm.json is updated either way.
                if (ModelSwitch.IsCommand(input))
                {
                    var changes = await ModelSwitch.RunAsync(input, agentModels, leadName: null);
                    if (changes.FirstOrDefault(c => c.IsLead) is { } lead)
                    {
                        orchestratorAgent = ModelSwitch.Rebuild(orchestratorAgent, chatClientFactory(lead.Model), effort: lead.Effort);
                        _orchestratorModelId = lead.Model;
                        MuxConsole.SetTuiModel(_orchestratorModelId);
                        ServeMode.EmitEvent(new { type = "model_changed", agent = "Orchestrator", model = _orchestratorModelId });
                    }
                    await ModelSwitch.RebuildSpecialistsAsync(Specialists, changes, chatClientFactory);
                    ModelSwitch.Report(changes, "from the next goal");
                    continue;
                }

                var disp = await MetaCommandDispatch.TryHandleAsync(
                    input, chatClientFactory, agentModels, cancellationToken, toolsCatalog);
                if (disp == MetaCommandDispatch.Result.QuitToMenu) break;
                if (disp == MetaCommandDispatch.Result.Handled) continue;
                if (disp == MetaCommandDispatch.Result.Prompt) input = MetaCommandDispatch.TakePrompt() ?? "";

                goal = File.Exists(input) ? File.ReadAllText(input) : input;

                HookWorker.Enqueue(new HookEvent
                {
                    Event = "user_input",
                    Agent = "Orchestrator",
                    Text = goal,
                    Timestamp = DateTimeOffset.UtcNow
                });
                OtelMetrics.GoalsReceived.Add(1, new KeyValuePair<string, object?>("mode", "swarm"));

            }

            // Fresh sessions per iteration
            await MuxConsole.WithSpinnerAsync("Preparing new sessions", async () =>
            {
                orchestratorSession = await orchestratorAgent.CreateSessionAsync();
                currentOrchestratorSession = orchestratorSession;

                foreach (var key in Specialists.Keys)
                {
                    var (agent, _, def) = Specialists[key];
                    Specialists[key] = (agent, await agent.CreateSessionAsync(), def);
                }
            });

            delegationResults.Clear();
            retryRegistry.Clear();
            _sessionDirty = false;

            //reset upon new goal
            _swarmTokens = 0;
            MuxConsole.UpdateDockedFooter(0, 0, shouldPlan, App.UltraMode, false, giga: App.GigaMode);

            currentIterationSessionDir = Path.Combine(SessionDir, Common.NewSessionId(SessionDir, claim: false));
            if (state != null)
            {
                state.Status = "running";
                ContinuousStateManager.WriteAtomic(goalId!, state, SessionDir);
            }

            //Create a linked CTS for Escape key cancellation
            using var goalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            IDisposable? escapeListener = null;

            if (!prodMode)
                escapeListener = EscapeKeyListener.Start(goalCts, cancellationToken,
                    onExpand: () => MuxConsole.TuiExpandLatestInline(),
                    onView: () => MuxConsole.TuiEnterViewMode(),
                    onAgents: () => MuxConsole.TuiEnterAgentView());

            StdinCancelMonitor.Instance?.SetActiveTurnCts(goalCts);

            bool wasInterrupted = false;
            string? goalError = null;
            var goalSw = Stopwatch.StartNew();
            MuxConsole.StartTuiTurnClock();

            try
            {
                using var goalOwnership = ExecutionCancellation.Enter(goalCts.Token);
                await RunOrchestratedGoalAsync(
                    goal: goal,
                    orchestratorAgent: orchestratorAgent,
                    orchestratorSession: orchestratorSession,
                    specialists: Specialists,
                    delegationResults: delegationResults,
                    compactionClient: CompactionClient,
                    maxOrchestratorIterations: continuous ? int.MaxValue : maxOrchestratorIterations,
                    maxSubAgentIterations: maxSubAgentIterations,
                    cancellationToken: goalCts.Token,
                    prodMode: prodMode,
                    continuous: continuous
                );
                goalCts.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (goalCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                wasInterrupted = true;
                MuxConsole.WriteLine();
                MuxConsole.WriteWarning("Goal cancelled; cancellation sent to owned subagent work (Esc / Ctrl+Q).");
                MuxConsole.WriteInfo("Any work completed by agents before interruption has been preserved to sessions dir.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { goalError = ex.Message; throw; }
            finally
            {
                // turn_complete once per goal, on every exit (same contract as /agent).
                HookWorker.Emit("turn_complete", "Orchestrator",
                    summary: SingleAgentOrchestrator.TurnOutcome(wasInterrupted || cancellationToken.IsCancellationRequested, false, goalError is not null),
                    data: [("durationMs", goalSw.ElapsedMilliseconds), ("error", goalError)]);
                StdinCancelMonitor.Instance?.ClearActiveTurnCts();
                escapeListener?.Dispose();
                MuxConsole.StopTuiTurnClock();
                // Goal usage is cumulative work, not a single-agent context-window percentage.
                MuxConsole.UpdateDockedFooter(_swarmTokens, 0, shouldPlan, App.UltraMode, false, giga: App.GigaMode);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // persistSession=false (stateless webhook deliveries): no session directory is written.
            if (_sessionDirty && persistSession)
            {
                await MuxConsole.WithSpinnerAsync(
                    wasInterrupted ? "Persisting partial progress" : "Persisting sessions",
                    async () =>
                    {
                        await Common.PersistSessionsAsync(orchestratorAgent, orchestratorSession, Specialists, currentIterationSessionDir);
                    });

                MuxConsole.WriteMuted($"{_swarmTokens:N0} tokens used this goal");
                _sessionDirty = false;
            }

            if (continuous && state != null)
            {
                state.Iteration++;
                state.LastCompletedAt = DateTime.Now;
                state.NextWakeAt = DateTime.Now.AddSeconds(state.MinDelaySeconds);
                state.Status = wasInterrupted ? "interrupted" : "sleeping";
                ContinuousStateManager.WriteAtomic(goalId!, state, SessionDir);
                Common.PruneOldSessions(SessionDir, sessionRetention);
            }

            if (goalFromArgs && !continuous)
                break;

            if (continuous && wasInterrupted)
            {
                MuxConsole.WriteInfo("Continuous mode stopped due to user interruption.");
                break;
            }

            // The docked footer already owns this separator; a terminal-width rule can wrap in frame mode.
            if (!MuxConsole.IsTui) MuxConsole.WriteRule();

            if (continuous)
            {
                MuxConsole.WriteInfo($"Iteration {state!.Iteration} complete. Enforced delay: {minDelaySeconds}s. Next run: {state.NextWakeAt:HH:mm:ss}");

                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                using var delayEsc = EscapeKeyListener.Start(delayCts, cancellationToken);

                try
                {
                    await MuxConsole.WithSpinnerAsync($"Next iteration in {minDelaySeconds}s, press [ESC] to cancel", async () =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(minDelaySeconds), delayCts.Token);
                    });
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    MuxConsole.WriteSuccess("Continuous execution stopped by user.");
                    break;
                }
            }
        }

        MuxConsole.SetTuiModel(null);
        MuxConsole.ResetTuiTurnClock();

        // Graceful shutdown
        if (continuous && state != null)
        {
            if (cancellationToken.IsCancellationRequested)
                ContinuousStateManager.MarkStopped(goalId!, state, SessionDir);
            else
                ContinuousStateManager.Clear(goalId!, SessionDir);
        }

        // session_end: emitted by RunAsync's finally so it fires on every exit path.

        sessionSpan?.SetTag("outcome", cancellationToken.IsCancellationRequested ? "interrupted" : "complete");
        sessionSpan?.SetTag("total_tokens", _swarmTokens);
        sessionSpan?.SetTag("delegations", delegationResults.Count);

        if (cancellationToken.IsCancellationRequested)
            OtelMetrics.SessionsFailed.Add(1, new KeyValuePair<string, object?>("mode", "swarm"));
        else
            OtelMetrics.SessionsCompleted.Add(1, new KeyValuePair<string, object?>("mode", "swarm"));
    }


    public static async Task BuildSpecialists(Dictionary<string, string> agentModels, Func<string, IChatClient> chatClientFactory, IList<AITool> mcpTools,
        Func<Common.AgentDefinition, IList<AITool>>? extraToolsPerAgent = null)
    {
        // Merge native tools (Filesystem + shell/REPL) into the pool BEFORE per-agent ToolFilter,
        // so each specialist gets them only when its swarm.json mcpServers lists "Filesystem"/"Shell".
        mcpTools = new List<AITool>(mcpTools);
        foreach (var nt in NativeToolRegistry.BuildPool(App.Config)) mcpTools.Add(nt);
        foreach (var def in AgentDefs)
        {
            string prompt = await Common.LoadPromptAsync(def.SystemPromptPath);

            if (def.CanDelegate)
            {
                var roster = AgentDefs
                    .Where(a => a.Name != def.Name && a.Name != "Orchestrator")
                    .Select(a => $"- {a.Name}: {a.Description}")
                    .ToList();

                prompt += "\n\n(NOTICE) You have sub-agent delegation enabled via the delegate_to_agent tool. Available agents you can delegate to:\n"
                          + string.Join("\n", roster);

                prompt += """

                              ## Memory Policy (MANDATORY)

                              **At the START of your task:** Relevant BRAIN.md / MEMORY.md context is usually already injected above - read it first. If a stub points to a heavy store (`-> KG:<entity>` or `-> chroma:<coll>/<id>`), follow it with a DIRECT lookup, not a fresh re-search. For broader prior context not already provided, delegate to MemoryAgent to search for related decisions, research, or artifacts before beginning work. Skip the delegation if context was already passed in your task instructions.

                              **At the END of your task:** It is recommended you delegate to MemoryAgent to persist your findings before calling signal_task_complete. Better safe than sorry when coming to your memory. Pass it:
                              - Task name and outcome (success/failure)
                              - Key findings or decisions made
                              - Artifact paths written to NAS (if any)
                              - A summary of what you did and which agents helped

                          """;
            }

            IList<AITool> filteredTools = def.ToolFilter(mcpTools);

            if (filteredTools.Count == 0)
                MuxConsole.WriteWarning($"{def.Name} matched 0 tools. Check mcpServers in swarm.json or ToolFilter. (Sub-Agent Delegation is {(def.CanDelegate ? "enabled" : "disabled")})");

            string modelId = agentModels.GetValueOrDefault(def.Name, agentModels["Orchestrator"]);
            // /insight: the specialist's own context line (inert while off); orchestrator/compaction clients are untouched.
            IChatClient client = Insight.InsightClient.ForSubAgent(chatClientFactory(modelId), def.Name);

            VisionConfig? swarmVision = App.SwarmConfig?.VisionAgent;
            var visionModelId = swarmVision?.Model;

            var analyzeImageTool = !string.IsNullOrEmpty(visionModelId)
                ? LocalAiFunctions.CreateAnalyzeImageTool(chatClientFactory, visionModelId)
                : null;

            var listSkillsTool = AIFunctionFactory.Create(
                method: () =>
                {
                    var skills = SkillLoader.GetSkillMetadata(def.Name);
                    return string.Join("\n", skills.Select(s => $"- {s.Name}: {s.Description}"));
                },
                name: "list_skills",
                description: SkillUsageGuidance.ListDescription + "Returns available skill names and descriptions.");

            var readSkillTool = AIFunctionFactory.Create(
                method: (
                    [System.ComponentModel.Description(SkillUsageGuidance.SkillNameDescription)]
                    string skillName) =>
                {
                    var content = SkillLoader.ReadSkill(skillName);
                    if (content != null)
                        return content;

                    var available = SkillLoader.GetSkillMetadata(def.Name);
                    var listing = string.Join("\n", available.Select(s => $"- {s.Name}: {s.Description}"));
                    return $"Skill '{skillName}' not found. Here are the currently available skills — call read_skill again with a valid name:\n{listing}";
                },
                name: "read_skill",
                description: SkillUsageGuidance.ReadDescription);

            var taskCompleteTool = AIFunctionFactory.Create(
                method: (
                    [Description("Status of the task: 'success', 'failure', or 'partial'")] string status,
                    [Description("Summary of what was accomplished or why it failed")] string summary,
                    [Description("Optional comma-separated list of file paths or identifiers produced")] string? artifacts
                ) =>
                {
                    if (status == "success")
                        MuxConsole.WriteTaskComplete("Task", summary, "success");
                    else
                    {
                        MuxConsole.WriteWarning($"Task {status}: {summary}");
                        HookWorker.Emit("task_complete", "Task", summary, data: ("status", status));
                    }

                    if (!string.IsNullOrEmpty(artifacts))
                        MuxConsole.WriteMuted($"  Artifacts: {artifacts}");

                    return "Task marked as complete.";
                },
                name: "signal_task_complete",
                description: "Call this when the current goal or sub-task is completed or has failed. " +
                             "Provide a status ('success', 'failure', or 'partial'), a summary of what was accomplished, " +
                             "and optionally any file paths or identifiers produced."
            );

            var agentTools = new List<AITool> { taskCompleteTool, listSkillsTool, readSkillTool, LocalAiFunctions.SleepTool, LocalAiFunctions.MuxRefreshTool };
            if (analyzeImageTool != null) agentTools.Add(analyzeImageTool);
            agentTools.AddRange(filteredTools);

            // v0.12.0 M4 - per-agent extra tools (e.g. a team member's identity-bound mailbox
            // send_message/read_inbox). Null factory (every off-team path) leaves the toolset
            // byte-identical to before.
            if (extraToolsPerAgent is not null)
            {
                foreach (var extra in extraToolsPerAgent(def))
                    agentTools.Add(extra);
            }

            var agentChatOptions = new ChatOptions
            {
                Instructions = prompt + Insight.InsightPrompt.ForSubAgent(),
                Tools = agentTools
            };

            var agentConfigOpts = SwarmConfig?.Agents?
                .FirstOrDefault(a => a.Name.Equals(def.Name, StringComparison.OrdinalIgnoreCase))
                ?.ModelOpts;

            if (agentConfigOpts?.ToChatOptions() is { } modelChatOpts)
            {
                agentChatOptions.Temperature = modelChatOpts.Temperature;
                agentChatOptions.TopP = modelChatOpts.TopP;
                agentChatOptions.TopK = modelChatOpts.TopK;
                agentChatOptions.MaxOutputTokens = modelChatOpts.MaxOutputTokens;
                agentChatOptions.FrequencyPenalty = modelChatOpts.FrequencyPenalty;
                agentChatOptions.PresencePenalty = modelChatOpts.PresencePenalty;
                agentChatOptions.Seed = modelChatOpts.Seed;
                agentChatOptions.Reasoning = modelChatOpts.Reasoning;
                agentChatOptions.AdditionalProperties = modelChatOpts.AdditionalProperties;
            }

            var agent = client.AsAIAgent(new ChatClientAgentOptions
            {
                Name = def.Name,
                ChatOptions = agentChatOptions
            });

            var session = await agent.CreateSessionAsync();

            //agents initialized
            Specialists[def.Name] = (agent, session, def);
        }
    }
    private static string InjectRetryHint(string task, int attemptNumber, string? lastFailureReason)
    {
        var hint = new StringBuilder();
        hint.AppendLine();
        hint.AppendLine("---");
        hint.AppendLine($"[RETRY ATTEMPT {attemptNumber}/{ExecutionLimits.Current.MaxSubTaskRetries}]");

        if (!string.IsNullOrWhiteSpace(lastFailureReason))
            hint.AppendLine($"Previous attempt failed with: {lastFailureReason}");

        hint.AppendLine(attemptNumber switch
        {
            2 => SkillUsageGuidance.RetryHint,
            3 => "Prior attempts have failed. Significantly change your strategy — " +
                 "try a simpler intermediate step, verify prerequisites, or use a different tool.",
            _ => "This is a final attempt. Decompose the problem further, verify all prerequisites exist, " +
                 "and use the most conservative approach available. If a sub-step fails, report exactly why " +
                 "so the orchestrator can re-route."
        });

        hint.AppendLine("---");
        return task + hint.ToString();
    }

    //Cross-Agent Context Enrichment

    private static async Task<string> EnrichTaskWithCrossAgentContext(
        string originalTask,
        string targetAgentName,
        List<DelegationResult> priorResults,
        IChatClient? compactionClient,
        ChatOptions? compactionChatOptions = null)
    {
        if (priorResults.Count == 0)
            return originalTask;

        var relevantResults = priorResults
            .Where(r => !r.AgentName.Equals(targetAgentName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (relevantResults.Count == 0)
            return originalTask;

        var context = new StringBuilder();
        context.AppendLine(originalTask);
        context.AppendLine();
        context.AppendLine("--- Context from prior agents ---");

        int budgetRemaining = ExecutionLimits.Current.CrossAgentContextBudget;

        foreach (var result in relevantResults)
        {
            if (budgetRemaining <= 0) break;

            string entry = result.CompactedResult;
            if (entry.Length > budgetRemaining)
            {
                entry = await ResultCompactor.CompactAsync(
                    entry,
                    result.Status, result.Summary, result.Artifacts,
                    charBudget: budgetRemaining,
                    chatClient: compactionClient,
                    chatOptions: compactionChatOptions);
            }

            context.AppendLine($"[{result.AgentName}]: {entry}");
            budgetRemaining -= entry.Length + result.AgentName.Length + 5;
        }

        int included = relevantResults.Count(r =>
            context.ToString().Contains($"[{r.AgentName}]"));
        int omitted = relevantResults.Count - included;
        if (omitted > 0)
            context.AppendLine($"[...{omitted} lower-priority lines omitted]");

        context.AppendLine("--- End context ---");
        return context.ToString();
    }

    // Goal Execution

    private static async Task RunOrchestratedGoalAsync(
        string goal,
        AIAgent orchestratorAgent,
        AgentSession orchestratorSession,
        Dictionary<string, (AIAgent Agent, AgentSession Session, Common.AgentDefinition Def)> specialists,
        List<DelegationResult> delegationResults,
        IChatClient? compactionClient,
        int maxOrchestratorIterations,
        int maxSubAgentIterations,
        CancellationToken cancellationToken,
        bool prodMode = false,
        bool continuous = false)
    {
        if (!prodMode)
        {
            /*QweConsole.WriteRule("Orchestrator Processing");
            QweConsole.WriteBody(goal);*/
            MuxConsole.WriteLine();
        }
        else
        {
            Console.WriteLine($"[[START_ORCHESTRATOR]]{DateTime.Now:yyyy-MM-dd HH:mm:ss}[[END_TIMESTAMP]]");
        }

        _sessionDirty = true;
        var progressLog = new List<string>();
        List<string> toolCalls = [];
        var callNames = new ToolCallNames();
        bool goalComplete = false;
        int stuckCount = 0;
        bool isFirstIteration = true;
        int resultsCountBefore = 0;

        for (int i = 0; i < maxOrchestratorIterations && !goalComplete; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            resultsCountBefore = delegationResults.Count;

            var messages = new List<ChatMessage>();

            if (isFirstIteration)
            {
                messages.Add(new(ChatRole.User,
                    $"""
                    Goal: {goal}
                    
                    Plan how to accomplish this by delegating to your available agents.
                    After all sub-tasks complete, synthesize results and call signal_task_complete.
                    """));
                isFirstIteration = false;
            }
            else
            {
                var continuation = new StringBuilder();

                if (progressLog.Count > 0)
                {
                    continuation.AppendLine("Progress so far:");

                    int totalChars = 0;
                    int startIndex = 0;

                    for (int p = progressLog.Count - 1; p >= 0; p--)
                    {
                        totalChars += progressLog[p].Length + 5;
                        if (totalChars > ExecutionLimits.Current.ProgressLogTotalBudget)
                        {
                            startIndex = p + 1;
                            break;
                        }
                    }

                    if (startIndex > 0)
                        continuation.AppendLine($"  [...{startIndex} earlier steps omitted for brevity]");

                    for (int p = startIndex; p < progressLog.Count; p++)
                        continuation.AppendLine($"  • {progressLog[p]}");

                    continuation.AppendLine();
                }

                if (!continuous)
                {
                    int remaining = maxOrchestratorIterations - i;
                    if (remaining <= 3)
                    {
                        continuation.AppendLine($"⚠ WARNING: Only {remaining} orchestrator iteration(s) remaining. " +
                            "Prioritize completing or gracefully wrapping up the goal now.");
                        continuation.AppendLine();
                    }
                }

                continuation.AppendLine("Determine the next step. " +
                    "Delegate to an agent if there is more work, or call signal_task_complete if the goal is fully achieved.");

                messages.Add(new(ChatRole.User, continuation.ToString()));
            }

            var responseText = new StringBuilder();
            toolCalls.Clear();

            ThinkingIndicator? thinking = null;
            bool startedStreaming = false;
            bool currentlyStreaming = false;
            var orchTurnSw = Stopwatch.StartNew();

            try
            {
                MuxConsole.WriteAgentTurnHeader("Orchestrator");
                thinking = MuxConsole.BeginThinking("Orchestrator");

                using var orchTurnSpan = OtelTracer.GetSource().StartActivity("orchestrator_turn");
                orchTurnSpan?.SetTag("agent", "Orchestrator");
                orchTurnSpan?.SetTag("iteration", i);


                string? lastUsageResponseId = null;   // a repeated usage chunk counts once
                using var agentScope = HookWorker.BeginAgent("Orchestrator");
                await foreach (var update in orchestratorAgent
                    .RunStreamingAsync(messages, orchestratorSession)
                    .WithCancellation(cancellationToken))
                {
                    // Process text first — if this update has text, we need streaming mode.
                    if (!string.IsNullOrEmpty(update.Text))
                    {
                        if (!prodMode && !currentlyStreaming)
                        {
                            // Transition: thinking → streaming
                            MuxConsole.BeginStreaming("Orchestrator");
                            currentlyStreaming = true;
                            startedStreaming = true;
                        }

                        MuxConsole.WriteStream(update.Text, agentName: "Orchestrator");
                        responseText.Append(update.Text);

                        HookWorker.Enqueue(new HookEvent
                        {
                            Event = "text_chunk",
                            Agent = "Orchestrator",
                            Text = update.Text,
                            Timestamp = DateTimeOffset.UtcNow
                        });
                    }

                    foreach (var content in update.Contents)
                    {

                        if (content is TextReasoningContent reasoningContent)
                        {
                            if (string.IsNullOrEmpty(reasoningContent.Text))
                                continue;

                            // showReasoning=none: dropped chunks must not open a stream (blanks
                            // the live band - no spinner, no pending tool - for the whole phase).
                            if (!currentlyStreaming && MuxConsole.WillRenderReasoning)
                            {
                                thinking?.Dispose();
                                thinking = null;
                                MuxConsole.BeginStreaming("Orchestrator");
                                currentlyStreaming = true;
                                startedStreaming = true;
                            }

                            MuxConsole.WriteStream(reasoningContent.Text, muted: true, agentName: "Orchestrator");

                            HookWorker.Enqueue(new HookEvent
                            {
                                Event = "thinking_chunk",
                                Agent = "Orchestrator",
                                Text = reasoningContent.Text,
                                Timestamp = DateTimeOffset.UtcNow
                            });

                            continue;
                        }

                        if (content is FunctionCallContent fc)
                        {
                            callNames.Remember(fc);
                            Telemetry.TelemetrySink.RecordToolCall(_orchestratorModelId, "Orchestrator", fc.Name);
                            HookWorker.Enqueue(HookWorker.ToolCallEvent("Orchestrator", fc));

                            var toolSpan = OtelTracer.GetSource().StartActivity("tool_call");
                            toolSpan?.SetTag("agent", "Orchestrator");
                            toolSpan?.SetTag("tool", fc.Name);

                            // If we were streaming text and now a tool call arrives,
                            // transition back to thinking mode so the indicator reappears.
                            if (!prodMode && currentlyStreaming)
                            {
                                currentlyStreaming = false;
                                thinking?.Dispose();
                                thinking = MuxConsole.ResumeThinking("Orchestrator");
                                toolCalls.Add(fc.Name);
                                thinking.UpdateStatus(toolCalls);
                            }
                            else
                            {
                                toolCalls.Add(fc.Name);
                                thinking?.UpdateStatus(toolCalls);
                            }

                        }
                        else if (content is FunctionResultContent fr)
                        {
                            string resultTool = callNames.NameFor(fr.CallId);
                            HookWorker.Enqueue(HookWorker.ToolResultEvent("Orchestrator", fr));

                            var resultText = fr.Result?.ToString();

                            if (resultText != null)
                                MuxConsole.WriteToolResult("Orchestrator", resultTool, resultText, true, callId: fr.CallId);
                            Activity.Current?.SetTag("success", true);
                            if (resultText != null)
                                Activity.Current?.SetTag("result", resultText.Length > 4096 ? resultText[..4096] : resultText);
                            Activity.Current?.Stop();

                            OtelMetrics.ToolCalls.Add(1,
                                new KeyValuePair<string, object?>("agent", "Orchestrator"),
                                new KeyValuePair<string, object?>("tool", resultTool));

                            if (!prodMode && !currentlyStreaming && thinking != null)
                            {
                                thinking.Dispose();
                                thinking = MuxConsole.BeginThinking("Orchestrator");
                                if (toolCalls.Count > 0)
                                    thinking.UpdateStatus(toolCalls);
                            }

                            if (toolCalls.Any(t => t.Contains("signal_task_complete", StringComparison.OrdinalIgnoreCase)))
                            {
                                thinking?.Dispose();
                                thinking = null;
                                goto streamComplete;
                            }
                        }
                        else if (content is UsageContent usageContent
                            && Telemetry.TelemetryUsageTracker.FirstForResponse(update.ResponseId, ref lastUsageResponseId))
                        {
                            _swarmTokens += (uint)(usageContent.Details.TotalTokenCount ?? 0);
                            Telemetry.TelemetryUsageTracker.RecordCall("Orchestrator", _orchestratorModelId,
                                usageContent.Details.InputTokenCount, usageContent.Details.OutputTokenCount,
                                usageContent.Details.CachedInputTokenCount, usageContent.Details.ReasoningTokenCount, usageContent.Details.TotalTokenCount);
                        }
                    }
                }

            streamComplete:;

                if (prodMode)
                {
                    Console.Write("[[END_AGENT_TURN]]");
                }
                else
                {
                    if (currentlyStreaming)
                        MuxConsole.EndStreaming("Orchestrator");

                    MuxConsole.WriteAgentTurnFooter();
                }
            }
            catch (OperationCanceledException)
            {
                MuxConsole.WriteWarning("Orchestrator interrupted.");
                throw;
            }
            finally
            {
                // If we began streaming but hit an exception before EndStreaming, ensure we end it.
                if (!prodMode && currentlyStreaming)
                {
                    try { MuxConsole.EndStreaming("Orchestrator"); } catch { /* ignore */ }
                }

                thinking?.Dispose();

                HookWorker.Enqueue(new HookEvent
                {
                    Event = "turn_end",
                    Agent = "Orchestrator",
                    Summary = responseText.Length > 500 ? responseText.ToString(0, 500) + "..." : responseText.ToString(),
                    Timestamp = DateTimeOffset.UtcNow
                });

                orchTurnSw.Stop();
                OtelMetrics.AgentTurns.Add(1, new KeyValuePair<string, object?>("agent", "Orchestrator"));
                OtelMetrics.AgentTurnDuration.Record(orchTurnSw.ElapsedMilliseconds,
                    new KeyValuePair<string, object?>("agent", "Orchestrator"));
                Telemetry.TelemetrySink.RecordTurn("Orchestrator", _orchestratorModelId, orchTurnSw.ElapsedMilliseconds);
                Telemetry.OtelIngest.RecordResponse("Orchestrator", responseText.ToString());
                OtelMetrics.OrchestratorIterations.Add(1);
            }

            if (!MuxConsole.IsTui) MuxConsole.WriteLine();
            cancellationToken.ThrowIfCancellationRequested();
            string response = responseText.ToString();

            for (int r = resultsCountBefore; r < delegationResults.Count; r++)
            {
                var dr = delegationResults[r];
                progressLog.Add($"[{dr.AgentName}] {dr.CompactedResult}");
            }

            if (string.IsNullOrWhiteSpace(response) && toolCalls.Count == 0)
            {
                stuckCount++;
                MuxConsole.WriteWarning($"Orchestrator stuck — empty response ({stuckCount}/{ExecutionLimits.Current.MaxStuckCount})");
                OtelMetrics.AgentStuckCount.Add(1, new KeyValuePair<string, object?>("agent", "Orchestrator"));

                if (stuckCount >= ExecutionLimits.Current.MaxStuckCount)
                {
                    MuxConsole.WriteError("Orchestrator stuck repeatedly — aborting.");
                    break;
                }

                progressLog.Add($"[System] Orchestrator produced no output on iteration {i + 1}. " +
                    "You must either delegate to an agent or call signal_task_complete.");
                continue;
            }

            stuckCount = 0;

            if (toolCalls.Any(t => t.Contains("signal_task_complete", StringComparison.OrdinalIgnoreCase)))
            {
                // The task-complete summary already acknowledges this in TUI; retain legacy/JSON output.
                if (!MuxConsole.IsTui) MuxConsole.WriteSuccess("Orchestrator reports task complete.");
                goalComplete = true;
                break;
            }

            if (toolCalls.Count == 0 && !string.IsNullOrWhiteSpace(response))
            {
                string truncated = response.Length > 200 ? response[..200] + "..." : response;
                progressLog.Add($"[Orchestrator] {truncated}");
            }
        }

        if (!goalComplete)
            MuxConsole.WriteWarning($"Max orchestrator iterations ({maxOrchestratorIterations}) reached.");
    }

    // SubAgent Execution Logic

    public static async Task<(string RawResult, string? Status, string? Summary, string? Artifacts)> RunSubAgentAsync(
        (AIAgent Agent, AgentSession Session, Common.AgentDefinition Def) specialist,
        string subTask,
        int maxIterations,
        CancellationToken cancellationToken,
        bool prodMode = false,
        bool cleanSession = false,
        bool hiddenCapture = false,
        string? label = null)
    {
        // Per-copy display label (first live copy = bare name, concurrent copies "Name 2", ...) used
        // on every user-facing frame so same-name copies stay apart; Def.Name stays the identity for
        // sessions, telemetry and hooks. A caller that already emitted a delegation passes its label.
        bool ownsLabel = label is null;
        label ??= ParallelSwarmOrchestrator.AcquireInstanceLabel(specialist.Def.Name);
        using var _labelRelease = new LabelRelease(ownsLabel ? label : null);
        specialist = await ParallelSwarmOrchestrator.SessionForCopyAsync(specialist, label, cleanSession);

        // Collapse this sub-agent's live output into a single expandable transcript line when
        // enabled (TUI only). Null scope = stream inline as before. AsyncLocal-scoped, so
        // concurrent parallel sub-agents each capture independently. hiddenCapture marks the lane
        // viewport-hidden at registration (/background) - listed in the backslash Agent View but
        // not in the main viewport, until the user selects it there (or unhides via 'h').
        using var _subAgentCapture = MuxConsole.BeginSubAgentCapture(label, hidden: hiddenCapture);

        // Native REPL/shell session scope: bind a FRESH per-child session so this sub-agent's
        // Python worker + shell jobs are its own (disposed when the run ends). This is what makes
        // parallel sub-agents isolated by construction - they never share one REPL/job table.
        using var _replScope = ReplShellTools.BeginScope(
            "sub_" + Guid.NewGuid().ToString("N")[..12]);

        // Give THIS sub-agent its own cancellation source (linked to the incoming token) and
        // register it under its capture lane, so a scoped Esc on the foregrounded/expanded
        // sub-agent cancels just this child. The whole-turn cancel still flows through the linked
        // token. The IDisposable lane-deregistration + CTS dispose run when the scope exits (no
        // try/finally needed around the method body's many returns).
        using var _subCts = ExecutionCancellation.Link(cancellationToken);
        using var childOwnership = ExecutionCancellation.Enter(_subCts.Token);
        _subCts.Token.ThrowIfCancellationRequested();
        using var _subLaneScope = MuxConsole.ScopedLaneCts(_subCts);
        cancellationToken = _subCts.Token;
        using var cancellationStatus = cancellationToken.Register(() => MuxConsole.SetCapturedStatus("cancelled"));

        using var subAgentSpan = OtelTracer.GetSource().StartActivity("agent_session");
        subAgentSpan?.SetTag("agent", specialist.Def.Name);
        subAgentSpan?.SetTag("mode", "sub_agent");

        int stuckCount = 0;
        bool isFirstIteration = true;

        string? completionStatus = null;
        string? completionSummary = null;
        string? completionArtifacts = null;

        var subProgress = new List<string>();
        var fullResponseAccumulator = new StringBuilder();

        for (int i = 0; i < maxIterations; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var messages = new List<ChatMessage>();

            if (isFirstIteration)
            {
                var taskInstruction = PreambleBuilder.WrapTask(specialist.Def.Name, subTask);

                var imageRegex = new Regex(
                    @"(?:\[image:\s*)?((?:[A-Za-z]:\\|\\\\|/)[\w\\\/.:\-\s]+\.(?:png|jpe?g|gif|webp))(?:\s*\])?",
                    RegexOptions.IgnoreCase);

                var imageMatches = imageRegex.Matches(subTask);

                if (imageMatches.Count > 0)
                {
                    var contentParts = new List<AIContent>();

                    string textPart = imageRegex.Replace(subTask, "").Trim();
                    contentParts.Add(new TextContent(
                        PreambleBuilder.WrapTask(specialist.Def.Name, textPart)));

                    foreach (Match match in imageMatches)
                    {
                        string imagePath = match.Groups[1].Value.Trim();
                        if (File.Exists(imagePath))
                        {
                            byte[] imageBytes = await File.ReadAllBytesAsync(imagePath);
                            string mediaType = Path.GetExtension(imagePath).ToLower() switch
                            {
                                ".png" => "image/png",
                                ".jpg" => "image/jpeg",
                                ".jpeg" => "image/jpeg",
                                ".gif" => "image/gif",
                                ".webp" => "image/webp",
                                _ => "image/png"
                            };
                            contentParts.Add(new DataContent(imageBytes, mediaType));
                        }
                    }

                    messages.Add(new(ChatRole.User, contentParts));
                }
                else
                {
                    messages.Add(new(ChatRole.User, taskInstruction));
                }

                isFirstIteration = false;
            }
            else
            {
                var continuation = new StringBuilder();
                if (subProgress.Count > 0)
                {
                    continuation.AppendLine("Steps completed so far:");
                    foreach (var step in subProgress.TakeLast(8))
                        continuation.AppendLine($"  • {step}");
                    continuation.AppendLine();
                }

                int remaining = maxIterations - i;
                if (remaining <= 2)
                {
                    continuation.AppendLine($"⚠ WARNING: Only {remaining} iteration(s) remaining. " +
                        "You must complete the task or call signal_task_complete with a partial/failure status now.");
                    continuation.AppendLine();
                }

                continuation.Append("Continue working on the sub-task, or call signal_task_complete if done.");
                messages.Add(new(ChatRole.User, continuation.ToString()));
            }

            var iterResponse = new StringBuilder();
            List<string> iterToolCalls = [];

            ThinkingIndicator? thinking = null;
            bool startedStreaming = false;
            var callNames = new ToolCallNames();
            bool currentlyStreaming = false;
            var turnSw = Stopwatch.StartNew();

            try
            {
                MuxConsole.WriteAgentTurnHeader(label);

                using var turnSpan = OtelTracer.GetSource().StartActivity("agent_turn");
                turnSpan?.SetTag("agent", specialist.Def.Name);
                turnSpan?.SetTag("iteration", i);

                thinking = MuxConsole.BeginThinking(label);

                using var activityTimeout = ActivityTimeout.Start(TimeSpan.FromSeconds(ExecutionLimits.Current.ActivityTimeoutSeconds), cancellationToken);
                var pendingAskUser = new HashSet<string>();

                string? lastUsageResponseId = null;   // a repeated usage chunk counts once
                using var agentScope = HookWorker.BeginAgent(specialist.Def.Name);
                await foreach (var update in specialist.Agent
                    .RunStreamingAsync(messages, specialist.Session)
                    .WithCancellation(cancellationToken))
                {

                    activityTimeout.Ping();

                    // Process text first if this update has text, we need streaming mode.
                    if (!string.IsNullOrEmpty(update.Text))
                    {
                        if (!prodMode && !currentlyStreaming)
                        {
                            // Transition: thinking -> streaming
                            MuxConsole.BeginStreaming(label);
                            currentlyStreaming = true;
                            startedStreaming = true;
                        }

                        MuxConsole.WriteStream(update.Text, agentName: label);
                        iterResponse.Append(update.Text);

                        HookWorker.Enqueue(new HookEvent
                        {
                            Event = "text_chunk",
                            Agent = specialist.Def.Name,
                            Text = update.Text,
                            Timestamp = DateTimeOffset.UtcNow
                        });
                    }

                    foreach (var content in update.Contents)
                    {

                        if (content is TextReasoningContent reasoningContent)
                        {
                            if (string.IsNullOrEmpty(reasoningContent.Text))
                                continue;

                            // showReasoning=none: dropped chunks must not open a stream (blanks
                            // the live band - no spinner, no pending tool - for the whole phase).
                            if (!currentlyStreaming && MuxConsole.WillRenderReasoning)
                            {
                                thinking?.Dispose();
                                thinking = null;
                                MuxConsole.BeginStreaming(label);
                                currentlyStreaming = true;
                                startedStreaming = true;
                            }

                            MuxConsole.WriteStream(reasoningContent.Text, muted: true, agentName: label);

                            HookWorker.Enqueue(new HookEvent
                            {
                                Event = "thinking_chunk",
                                Agent = specialist.Def.Name,
                                Text = reasoningContent.Text,
                                Timestamp = DateTimeOffset.UtcNow
                            });

                            continue;
                        }

                        if (content is FunctionCallContent fc)
                        {
                            // ask_user waits on a human and must not count against the watchdog.
                            if (fc.Name == "ask_user") { pendingAskUser.Add(fc.CallId); activityTimeout.Suspend(); }
                            callNames.Remember(fc);
                            Telemetry.TelemetrySink.RecordToolCall(specialist.Agent.Id, specialist.Def.Name, fc.Name);
                            HookWorker.Enqueue(HookWorker.ToolCallEvent(specialist.Def.Name, fc));

                            var toolSpan = OtelTracer.GetSource().StartActivity("tool_call");
                            toolSpan?.SetTag("agent", specialist.Def.Name);
                            toolSpan?.SetTag("tool", fc.Name);


                            // If we were streaming text and now a tool call arrives,
                            // transition back to thinking mode so the indicator reappears.
                            if (!prodMode && currentlyStreaming)
                            {
                                currentlyStreaming = false;
                                thinking?.Dispose();
                                thinking = MuxConsole.ResumeThinking(label);
                                iterToolCalls.Add(fc.Name);
                                thinking.UpdateStatus(iterToolCalls);
                            }
                            else
                            {
                                iterToolCalls.Add(fc.Name);
                                thinking?.UpdateStatus(iterToolCalls);
                            }

                            if (prodMode)
                                Console.Write($"[[TOOL_CALL]]{fc.Name}[[END_TOOL_CALL]]");

                            if (fc.Name.Equals("signal_task_complete", StringComparison.OrdinalIgnoreCase)
                                && fc.Arguments is not null)
                            {
                                if (fc.Arguments.TryGetValue("status", out var statusObj))
                                    completionStatus = statusObj?.ToString();
                                if (fc.Arguments.TryGetValue("summary", out var summaryObj))
                                    completionSummary = summaryObj?.ToString();
                                if (fc.Arguments.TryGetValue("artifacts", out var artifactsObj))
                                    completionArtifacts = artifactsObj?.ToString();
                                MuxConsole.SetCapturedStatus(completionStatus);
                            }

                            if (!fc.Name.Equals("signal_task_complete", StringComparison.OrdinalIgnoreCase))
                                subProgress.Add($"Called {fc.Name}");
                        }
                        else if (content is FunctionResultContent fr)
                        {
                            string resultTool = callNames.NameFor(fr.CallId);
                            pendingAskUser.Remove(fr.CallId);
                            if (pendingAskUser.Count == 0) activityTimeout.Resume();

                            HookWorker.Enqueue(HookWorker.ToolResultEvent(specialist.Def.Name, fr));

                            var resultText = fr.Result?.ToString();

                            if (resultText != null)
                                MuxConsole.WriteToolResult(label, resultTool, resultText, true, callId: fr.CallId);

                            Activity.Current?.SetTag("success", true);
                            if (resultText != null)
                                Activity.Current?.SetTag("result", resultText.Length > 4096 ? resultText[..4096] : resultText);
                            Activity.Current?.Stop();

                            OtelMetrics.ToolCalls.Add(1,
                                new KeyValuePair<string, object?>("agent", specialist.Def.Name),
                                new KeyValuePair<string, object?>("tool", resultTool));

                            if (!prodMode && !currentlyStreaming && thinking != null)
                            {
                                thinking.Dispose();
                                thinking = MuxConsole.BeginThinking(label);
                                if (iterToolCalls.Count > 0)
                                    thinking.UpdateStatus(iterToolCalls);
                            }
                        }
                        else if (content is UsageContent usageContent
                            && Telemetry.TelemetryUsageTracker.FirstForResponse(update.ResponseId, ref lastUsageResponseId))
                        {
                            _swarmTokens += (uint)(usageContent.Details.TotalTokenCount ?? 0);
                            Telemetry.TelemetryUsageTracker.RecordCall(specialist.Def.Name, specialist.Agent.Id,
                                usageContent.Details.InputTokenCount, usageContent.Details.OutputTokenCount,
                                usageContent.Details.CachedInputTokenCount, usageContent.Details.ReasoningTokenCount, usageContent.Details.TotalTokenCount);
                        }
                    }
                }

                if (prodMode)
                {
                    Console.Write("[[END_AGENT_TURN]]");
                }
                else
                {
                    if (currentlyStreaming)
                        MuxConsole.EndStreaming(label);

                    MuxConsole.WriteAgentTurnFooter();
                }
            }
            finally
            {
                // If we began streaming but hit an exception before EndStreaming, ensure we end it.
                if (!prodMode && currentlyStreaming)
                {
                    try { MuxConsole.EndStreaming(label); } catch { /* ignore */ }
                }

                thinking?.Dispose();

                HookWorker.Enqueue(new HookEvent
                {
                    Event = "turn_end",
                    Agent = specialist.Def.Name,
                    Summary = iterResponse.Length > 500 ? iterResponse.ToString(0, 500) + "..." : iterResponse.ToString(),
                    Timestamp = DateTimeOffset.UtcNow
                });

                turnSw.Stop();
                OtelMetrics.AgentTurns.Add(1, new KeyValuePair<string, object?>("agent", specialist.Def.Name));
                OtelMetrics.AgentTurnDuration.Record(turnSw.ElapsedMilliseconds,
                    new KeyValuePair<string, object?>("agent", specialist.Def.Name));
                Telemetry.TelemetrySink.RecordTurn(specialist.Def.Name, specialist.Agent.Id, turnSw.ElapsedMilliseconds);
                Telemetry.OtelIngest.RecordResponse(specialist.Def.Name, iterResponse.ToString());
            }

            cancellationToken.ThrowIfCancellationRequested();
            MuxConsole.WriteLine();
            fullResponseAccumulator.AppendLine(iterResponse.ToString());

            if (string.IsNullOrWhiteSpace(iterResponse.ToString()) && iterToolCalls.Count == 0)
            {
                stuckCount++;
                if (stuckCount >= ExecutionLimits.Current.MaxStuckCount)
                    return (fullResponseAccumulator.ToString(), "partial",
                        $"{specialist.Def.Name} reached max stuck count ({stuckCount}) with no further output",
                        null);

                subProgress.Add($"[System] No output on iteration {i + 1}. You must take an action or call signal_task_complete.");
                continue;
            }

            stuckCount = 0;

            if (iterToolCalls.Any(t => t.Contains("signal_task_complete", StringComparison.OrdinalIgnoreCase)))
            {
                MuxConsole.WriteTaskComplete(label, string.IsNullOrWhiteSpace(completionSummary) ? "sub-task" : completionSummary, completionStatus);
                if (!MuxConsole.IsTui) MuxConsole.WriteRule();


                string raw = fullResponseAccumulator.ToString();
                return (raw, completionStatus, completionSummary, completionArtifacts);
            }

            if (!string.IsNullOrWhiteSpace(iterResponse.ToString()) && iterToolCalls.Count == 0)
            {
                string note = iterResponse.ToString();
                if (note.Length > 150) note = note[..150] + "...";
                subProgress.Add($"Agent note: {note}");
            }
        }

        MuxConsole.WriteWarning($"{specialist.Def.Name} hit max iterations ({maxIterations})");

        string failRaw = fullResponseAccumulator.ToString();
        if (subProgress.Count > 0)
            failRaw += "\nProgress: " + string.Join("; ", subProgress.TakeLast(5));

        return (failRaw, "partial", $"Hit max iterations ({maxIterations}). Last steps: " +
            string.Join(", ", subProgress.TakeLast(3)), null);
    }

    /// <summary>Releases an instance label this runner acquired itself (null = caller owns it).</summary>
    private sealed class LabelRelease(string? label) : IDisposable
    {
        public void Dispose() { if (label is not null) ParallelSwarmOrchestrator.ReleaseInstanceLabel(label); }
    }
}