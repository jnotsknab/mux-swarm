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
/// Parallel Swarm System (The "Classroom" Approach).
/// High-throughput orchestration for independent, non-blocking sub-tasks.
/// </summary>
public static class ParallelSwarmOrchestrator
{
    public static readonly string PromptsDir = PlatformContext.PromptsDirectory;
    public static readonly string SwarmConfPath = PlatformContext.SwarmPath;
    private static readonly string FallbackOrchPromptPath = Path.Combine(PromptsDir, "orchestrator_parallel.md");

    private static readonly object _stateLock = new();
    private static bool _sessionDirty;
    private static uint _swarmTokens;

    // ── Sub-agent instance labels ────────────────────────────────────────────────
    // When the SAME agent is spawned multiple times concurrently (delegate_parallel with
    // duplicate AgentNames, e.g. CompanionAgent x3), each run must present a DISTINCT identity on
    // its emitted frames (tool_call/tool_result/stream/turn_end/task_complete/delegation). Otherwise
    // every duplicate stamps agent="CompanionAgent" and the web app's roster (keyed by agent name)
    // collapses them into one row AND, when the LEAD shares that name, the lead's own frames get
    // misrouted into the sub-agent roster. This registry hands out a unique display label per LIVE
    // instance of a base name ("CompanionAgent", then "CompanionAgent 2", "CompanionAgent 3"...),
    // mirroring the TUI's NextLane_NoGate, but mode-independent so it drives the serve/web + stdio
    // emit path too. The label is released when the run ends, so labels are reused across batches.
    // The FIRST live instance keeps the bare name (byte-identical to prior behaviour for the common
    // single/unique-delegation case; suffixes only appear on genuine concurrent collision).
    // Set of currently-LIVE labels (across all base names). We pick against the live SET rather than
    // a bare count so that if the first "Name" finishes while "Name 2" is still running, a new
    // instance does NOT re-pick "Name 2" and collide - it takes the lowest free slot instead.
    private static readonly HashSet<string> _liveInstanceLabels = new(StringComparer.Ordinal);

    /// <summary>Reserve a unique display label for a new live instance of <paramref name="baseName"/>
    /// among the currently-live labels: first = the bare name, concurrent duplicates get " 2",
    /// " 3", ... (lowest free slot). Release with <see cref="ReleaseInstanceLabel"/> at run end.</summary>
    internal static string AcquireInstanceLabel(string baseName)
    {
        var name = string.IsNullOrWhiteSpace(baseName) ? "agent" : baseName.Trim();
        lock (_stateLock)
        {
            if (_liveInstanceLabels.Add(name)) return name;
            for (int n = 2; ; n++)
            {
                var cand = $"{name} {n}";
                if (_liveInstanceLabels.Add(cand)) return cand;
            }
        }
    }

    /// <summary>Release a live-instance label so it is reused by later instances/batches.</summary>
    internal static void ReleaseInstanceLabel(string label)
    {
        if (string.IsNullOrEmpty(label)) return;
        lock (_stateLock) { _liveInstanceLabels.Remove(label); }
    }

    /// <summary>The session a sub-agent copy runs on. The first live copy (label == agent name) keeps
    /// the shared specialist session (cleared when <paramref name="cleanSession"/>), so single-copy
    /// warm reuse is unchanged. A concurrent copy ("Name 2", ...) gets its own fresh session, so it
    /// neither wipes nor interleaves the running copy's chat history.</summary>
    internal static async Task<(AIAgent Agent, AgentSession Session, Common.AgentDefinition Def)> SessionForCopyAsync(
        (AIAgent Agent, AgentSession Session, Common.AgentDefinition Def) specialist, string label, bool cleanSession)
    {
        if (!string.Equals(label, specialist.Def.Name, StringComparison.Ordinal))
            return (specialist.Agent, await specialist.Agent.CreateSessionAsync(), specialist.Def);
        if (cleanSession)
            specialist.Session.SetInMemoryChatHistory(new List<ChatMessage>());
        return specialist;
    }
    private static string _orchestratorModelId = string.Empty;


    public record ParallelTaskRequest(
        [Description("Name of the agent to assign (e.g., CodeAgent, WebAgent)")] string AgentName,
        [Description("The specific sub-task or instruction for this agent")] string Task
    );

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

    public record RetryState(int AttemptCount, string? LastFailureReason);

    private static IList<AITool> GetOrchestratorFilteredToolsFromConfig(IList<AITool> mcpTools)
    {
        if (!File.Exists(SwarmConfPath))
            return new List<AITool>();

        try
        {
            var json = File.ReadAllText(SwarmConfPath);
            var config = JsonSerializer.Deserialize<SwarmConfig>(json);
            var orch = config?.Orchestrator;
            if (orch == null) return new List<AITool>();

            return Common.ApplyToolFilter(
                tools: mcpTools,
                mcpServers: orch.McpServers,
                toolPatterns: orch.ToolPatterns,
                includeAllWhenEmpty: false,
                agentName: "Orchestrator"
            );
        }
        catch { return new List<AITool>(); }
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
        return task + hint;
    }

    private static async Task<string> EnrichTaskWithCrossAgentContext(
        string originalTask,
        string targetAgentName,
        List<DelegationResult> priorResults,
        IChatClient? compactionClient,
        ChatOptions? compactionChatOptions = null)
    {
        List<DelegationResult> snapshot;
        lock (_stateLock)
        {
            if (priorResults.Count == 0) return originalTask;
            snapshot = priorResults
                .Where(r => !r.AgentName.Equals(targetAgentName, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (snapshot.Count == 0) return originalTask;

        var context = new StringBuilder();
        context.AppendLine(originalTask);
        context.AppendLine();
        context.AppendLine("--- Context from prior agents ---");

        int budgetRemaining = ExecutionLimits.Current.CrossAgentContextBudget;

        foreach (var result in snapshot)
        {
            if (budgetRemaining <= 0) break;

            string entry = result.CompactedResult;
            if (entry.Length > budgetRemaining)
            {
                entry = await ResultCompactor.CompactAsync(
                    entry, result.Status, result.Summary, result.Artifacts,
                    charBudget: budgetRemaining,
                    chatClient: compactionClient,
                    chatOptions: compactionChatOptions);
            }

            context.AppendLine($"[{result.AgentName}]: {entry}");
            budgetRemaining -= entry.Length + result.AgentName.Length + 5;
        }

        context.AppendLine("--- End context ---");
        return context.ToString();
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
        int maxDegreeOfParallelism = 4,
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
            await RunCoreAsync(chatClientFactory: chatClientFactory, mcpTools: mcpTools, agentModels: agentModels, maxDegreeOfParallelism: maxDegreeOfParallelism, maxOrchestratorIterations: maxOrchestratorIterations, maxSubAgentIterations: maxSubAgentIterations, prodMode: prodMode, incomingGoal: incomingGoal, continuous: continuous, shouldPlan: shouldPlan, goalId: goalId, minDelaySeconds: minDelaySeconds, persistIntervalSeconds: persistIntervalSeconds, sessionRetention: sessionRetention, cancellationToken: cancellationToken, persistSession: persistSession);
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
        int maxDegreeOfParallelism = 4,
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
        // Merge native tools (Filesystem + shell/REPL) into the pool so per-agent + orchestrator
        // ToolFilters gate them like MCP tools (swarm.json mcpServers "Filesystem"/"Shell").
        mcpTools = new List<AITool>(mcpTools);
        foreach (var nt in NativeToolRegistry.BuildPool(App.Config)) mcpTools.Add(nt);

        if (maxOrchestratorIterations < 0) maxOrchestratorIterations = ExecutionLimits.Current.MaxOrchestratorIterations;
        if (maxSubAgentIterations < 0) maxSubAgentIterations = ExecutionLimits.Current.MaxSubAgentIterations;

        var agentDefs = Common.GetAgentDefinitions(SwarmConfPath);

        SwarmConfig? swarmConfig = null;
        try { swarmConfig = JsonSerializer.Deserialize<SwarmConfig>(File.ReadAllText(SwarmConfPath)); }
        catch { /* defaults */ }

        string orchestratorPromptPath = GetOrchestratorPromptPath();

        var specialists = new Dictionary<string, (AIAgent Agent, AgentSession Session, Common.AgentDefinition Def)>();
        var delegationResults = new List<DelegationResult>();
        var retryRegistry = new Dictionary<string, RetryState>();
        var semaphore = new SemaphoreSlim(App.MaxDegreeParallelism);
        _sessionDirty = false;

        HookWorker.SetGoalId(goalId);
        HookWorker.Enqueue(new HookEvent
        {
            Event = "session_start",
            Agent = "Orchestrator",
            Summary = "pswarm",
            Text = incomingGoal,
            Timestamp = DateTimeOffset.UtcNow
        });

        using var sessionSpan = OtelTracer.GetSource().StartActivity("swarm_session");
        sessionSpan?.SetTag("mode", "pswarm");
        sessionSpan?.SetTag("goal_id", goalId);

        // Size-tiered delegation retention scope (see MultiAgentOrchestrator.RunAsync).
        var delegationScope = goalId ?? sessionSpan?.Id ?? DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        DelegationStore.SetScope(delegationScope);
        DelegationStore.ResetScope(delegationScope);
        sessionSpan?.SetTag("continuous", continuous);
        sessionSpan?.SetTag("max_parallelism", App.MaxDegreeParallelism);
        OtelMetrics.SessionsStarted.Add(1, new KeyValuePair<string, object?>("mode", "pswarm"));

        IChatClient? compactionClient = null;
        try
        {
            var compactionModel = agentModels.GetValueOrDefault("Compaction", agentModels["Orchestrator"]);
            compactionClient = chatClientFactory(compactionModel);
        }
        catch { /* falls back to extractive only */ }

        ChatOptions? compactionChatOptions = swarmConfig?.CompactionAgent?.ModelOpts?.ToChatOptions();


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

        // Sub-agent delegation tool (for agents with CanDelegate)
        var subAgentDelegateTool = AIFunctionFactory.Create(
            method: async (
                [Description("Name of the specialist agent to delegate to. Cannot delegate to Orchestrator.")] string agentName,
                [Description("The specific sub-task or instruction for the specialist agent")] string task,
                CancellationToken invocationToken = default
            ) =>
            {
                using var invocationOwner = ExecutionCancellation.Enter(invocationToken.CanBeCanceled ? invocationToken : ExecutionCancellation.Current);
                invocationToken.ThrowIfCancellationRequested();
                if (agentName == "Orchestrator")
                    return "[ERROR] Sub-agents cannot delegate back to the Orchestrator.";

                if (!specialists.TryGetValue(agentName, out var specialist))
                {
                    var available = string.Join(", ", specialists.Keys.Where(k => k != "Orchestrator"));
                    return $"[ERROR] Unknown agent '{agentName}'. Available agents: {available}";
                }

                return await ExecuteParallelWorker(
                    agentName, task, "SubAgent",
                    specialists, delegationResults, retryRegistry,
                    chatClientFactory, agentModels, compactionClient, compactionChatOptions,
                    maxSubAgentIterations, prodMode, ct: cancellationToken);
            },
            name: "delegate_to_agent",
            description: "Delegate a sub-task to a specialist agent by name. Cannot delegate to the Orchestrator. " +
                         Common.DelegableAgentNames()
        );

        // Build specialist agents

        await MuxConsole.WithSpinnerAsync("Initializing specialist agents", async () =>
        {
            foreach (var def in agentDefs)
            {
                string prompt = await Common.LoadPromptAsync(def.SystemPromptPath);

                if (def.CanDelegate)
                {
                    var roster = agentDefs
                        .Where(a => a.Name != def.Name && a.Name != "Orchestrator")
                        .Select(a => $"- {a.Name}: {a.Description}")
                        .ToList();

                    prompt += "\n\n(NOTICE) You have sub-agent delegation enabled via the delegate_to_agent tool. Available agents:\n"
                              + string.Join("\n", roster);

                    prompt += """

                              ## Memory Policy (MANDATORY)

                              **At the START of your task:** Relevant BRAIN.md / MEMORY.md context is usually already injected above - read it first. If a stub points to a heavy store (`-> KG:<entity>` or `-> chroma:<coll>/<id>`), follow it with a DIRECT lookup, not a fresh re-search. For broader prior context not already provided, delegate to MemoryAgent to search for related decisions, research, or artifacts before beginning work. Skip the delegation if context was already passed in your task instructions.

                              **At the END of your task:** It is recommended you delegate to MemoryAgent to persist your findings before calling signal_task_complete. Pass it:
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
                    description: SkillUsageGuidance.ListDescription + "Returns available skill names and descriptions."
                );

                var readSkillTool = AIFunctionFactory.Create(
                    method: (
                        [Description(SkillUsageGuidance.SkillNameDescription)] string skillName
                    ) =>
                    {
                        var content = SkillLoader.ReadSkill(skillName);
                        if (content != null) return content;

                        var available = SkillLoader.GetSkillMetadata(def.Name);
                        var listing = string.Join("\n", available.Select(s => $"- {s.Name}: {s.Description}"));
                        return $"Skill '{skillName}' not found. Available:\n{listing}";
                    },
                    name: "read_skill",
                    description: SkillUsageGuidance.ReadDescription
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

                var agentConfigOpts = swarmConfig?.Agents?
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
                specialists[def.Name] = (agent, session, def);
            }
        });

        if (!App.VerboseInit)
            MuxConsole.WriteSuccess($"{specialists.Count} specialists ready. (use /verbose for per-agent detail)");

        // ── 5. The Parallel "Assignment" Tool ────────────────────────────

        var delegateParallelTool = AIFunctionFactory.Create(
            method: async (
                [Description("A list of agent assignments to run simultaneously")]
                IEnumerable<ParallelTaskRequest> assignments,
                CancellationToken invocationToken = default
            ) =>
            {
                using var invocationOwner = ExecutionCancellation.Enter(invocationToken.CanBeCanceled ? invocationToken : ExecutionCancellation.Current);
                invocationToken.ThrowIfCancellationRequested();
                using var batchCancellation = ExecutionCancellation.Link(cancellationToken);
                using var batchOwnership = ExecutionCancellation.Enter(batchCancellation.Token);
                var batchToken = batchCancellation.Token;
                batchToken.ThrowIfCancellationRequested();
                var assignmentList = assignments.ToList();
                if (App.VerboseInit) MuxConsole.WriteInfo($"Dispatching {assignmentList.Count} tasks concurrently...");

                var taskBatch = assignmentList.Select(async req =>
                {
                    await semaphore.WaitAsync(batchToken);
                    try
                    {
                        return await ExecuteParallelWorker(
                            req.AgentName, req.Task, "Orchestrator",
                            specialists, delegationResults, retryRegistry,
                            chatClientFactory, agentModels, compactionClient, compactionChatOptions,
                            maxSubAgentIterations, prodMode, ct: batchToken);
                    }
                    catch (OperationCanceledException) when (batchToken.IsCancellationRequested)
                    {
                        // Real turn cancellation propagates and unwinds the batch.
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // One agent throwing (rate-limit/provider error) must not nuke the batch:
                        // return its error string so siblings' results are preserved.
                        return $"[ERROR {req.AgentName}] {ex.Message}";
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                });

                var results = await Task.WhenAll(taskBatch);

                var synthesis = new StringBuilder();
                synthesis.AppendLine("### PARALLEL BATCH COMPLETED ###");
                foreach (var res in results) synthesis.AppendLine(res);
                return synthesis.ToString();
            },
            name: "delegate_parallel",
            description: "Executes multiple sub-tasks simultaneously. Use this for independent tasks like " +
                         "researching different topics or auditing multiple files. Each assignment specifies " +
                         "an AgentName and a Task string. " +
                         Common.DelegableAgentNames()
        );

        //Build the orchestrator

        string orchestratorPrompt = await Common.LoadPromptAsync(orchestratorPromptPath);

        orchestratorPrompt += PreambleBuilder.Build("Orchestrator", continuous, shouldPlan, App.UltraMode);

        string agentRoster = string.Join("\n", agentDefs.Select(d =>
            $"  - {d.Name}: {d.Description}"));
        orchestratorPrompt += $"\n\nAvailable agents:\n{agentRoster}";

        orchestratorPrompt += """


                              ## Parallel Dispatch
                              You have access to `delegate_parallel` which dispatches multiple agent tasks concurrently.
                              Use this when sub-tasks are independent and can run simultaneously.
                              Group related but independent work into a single batch call for maximum throughput.
                              After the batch returns, review all results and either dispatch another batch or
                              call signal_task_complete.
                              """;

        // Load or create continuous state
        CurrentStateMetadata? state = null;
        if (continuous)
        {
            goalId ??= Guid.NewGuid().ToString("N")[..8];
            HookWorker.SetGoalId(goalId);
            state = ContinuousStateManager.Load(goalId, PlatformContext.SessionsDirectory)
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

        string sessionContext = SessionSummarizer.BuildRollingContext(PlatformContext.SessionsDirectory);
        if (!string.IsNullOrEmpty(sessionContext))
            orchestratorPrompt += $"\n\n{sessionContext}";

        string orchestratorModelId = agentModels["Orchestrator"];
        _orchestratorModelId = orchestratorModelId;
        IChatClient orchestratorClient = chatClientFactory(orchestratorModelId);

        var orchestratorFilteredTools = GetOrchestratorFilteredToolsFromConfig(mcpTools);

        if (orchestratorFilteredTools.Count == 0)
            MuxConsole.WriteMuted("Orchestrator has 0 MCP tools. Using built-in tools only.");
        else if (App.VerboseInit)
            MuxConsole.WriteSuccess($"Orchestrator has {orchestratorFilteredTools.Count} MCP tools available");

        var orchestratorTools = (IList<AITool>)[
            delegateParallelTool,
            taskCompleteTool,
            LocalAiFunctions.ListSkillsTool,
            LocalAiFunctions.ReadSkillTool,
            LocalAiFunctions.SleepTool,
            LocalAiFunctions.MuxRefreshTool,
            LocalAiFunctions.ReadDelegationTool,
            ..orchestratorFilteredTools
        ];

        if (shouldPlan) orchestratorTools.Add(LocalAiFunctions.AskUserTool);

        var orchChatOptions = new ChatOptions
        {
            Instructions = orchestratorPrompt,
            Tools = orchestratorTools
        };

        if (swarmConfig?.Orchestrator?.ModelOpts?.ToChatOptions() is { } orchModelOpts)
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

        // /ultra: orchestrator is the lead agent — always escalate when on.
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
                if (!_sessionDirty || string.IsNullOrEmpty(currentIterationSessionDir)) return;
                if (!persistSession) return;
                await Common.PersistSessionsAsync(orchestratorAgent, currentOrchestratorSession, specialists, currentIterationSessionDir);
            },
            intervalSeconds: (int)persistIntervalSeconds
        );

        if (continuous)
            persister.Start();


        bool goalFromArgs = !string.IsNullOrEmpty(incomingGoal);

        if (!prodMode && !goalFromArgs)
            MuxConsole.WriteBody("Parallel Swarm ready. Enter a goal (or /qm to quit):");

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

                if (string.IsNullOrEmpty(input) ||
                    input.Trim().Equals("/qm", StringComparison.OrdinalIgnoreCase) ||
                    input.Trim().Equals("/qc", StringComparison.OrdinalIgnoreCase))
                {
                    MuxConsole.WriteSuccess("Exited from Parallel Swarm interface successfully!");
                    break;
                }

                // Session-agnostic meta commands (/background, /daemon, /kanban) + slash-anywhere
                // REPL hand-off, mirroring the single-agent loop. Handled in place -> re-prompt;
                // a confirmed REPL command checkpoints to PendingReplCommand and ends the loop so
                // the top-level menu runs it. Non-meta input falls through as a goal.
                HookWorker.CommandExecuted(input, "pswarm", "Orchestrator");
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
                    await ModelSwitch.RebuildSpecialistsAsync(specialists, changes, chatClientFactory);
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

                OtelMetrics.GoalsReceived.Add(1, new KeyValuePair<string, object?>("mode", "pswarm"));

            }

            // Fresh sessions per goal
            await MuxConsole.WithSpinnerAsync("Preparing new sessions", async () =>
            {
                orchestratorSession = await orchestratorAgent.CreateSessionAsync();
                currentOrchestratorSession = orchestratorSession;

                foreach (var key in specialists.Keys)
                {
                    var (agent, _, def) = specialists[key];
                    specialists[key] = (agent, await agent.CreateSessionAsync(), def);
                }
            });

            delegationResults.Clear();
            retryRegistry.Clear();
            _sessionDirty = false;

            //reset upon new goal
            _swarmTokens = 0;
            MuxConsole.UpdateDockedFooter(0, 0, shouldPlan, App.UltraMode, false, giga: App.GigaMode);

            currentIterationSessionDir = Path.Combine(PlatformContext.SessionsDirectory, Common.NewSessionId(PlatformContext.SessionsDirectory, claim: false));

            if (state != null)
            {
                state.Status = "running";
                ContinuousStateManager.WriteAtomic(goalId!, state, PlatformContext.SessionsDirectory);
            }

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
                    delegationResults: delegationResults,
                    maxOrchestratorIterations: continuous ? int.MaxValue : maxOrchestratorIterations,
                    cancellationToken: goalCts.Token,
                    prodMode: prodMode,
                    continuous: continuous);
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
                        await Common.PersistSessionsAsync(orchestratorAgent, orchestratorSession, specialists, currentIterationSessionDir);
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
                ContinuousStateManager.WriteAtomic(goalId!, state, PlatformContext.SessionsDirectory);
                Common.PruneOldSessions(PlatformContext.SessionsDirectory, sessionRetention);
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
                ContinuousStateManager.MarkStopped(goalId!, state, PlatformContext.SessionsDirectory);
            else
                ContinuousStateManager.Clear(goalId!, PlatformContext.SessionsDirectory);
        }

        // session_end: emitted by RunAsync's finally so it fires on every exit path.

        sessionSpan?.SetTag("outcome", cancellationToken.IsCancellationRequested ? "interrupted" : "complete");
        sessionSpan?.SetTag("total_tokens", _swarmTokens);
        sessionSpan?.SetTag("delegations", delegationResults.Count);

        if (cancellationToken.IsCancellationRequested)
            OtelMetrics.SessionsFailed.Add(1, new KeyValuePair<string, object?>("mode", "pswarm"));
        else
            OtelMetrics.SessionsCompleted.Add(1, new KeyValuePair<string, object?>("mode", "pswarm"));
    }

    //Goal Execution (Orchestrator Loop)

    private static async Task RunOrchestratedGoalAsync(
        string goal,
        AIAgent orchestratorAgent,
        AgentSession orchestratorSession,
        List<DelegationResult> delegationResults,
        int maxOrchestratorIterations,
        CancellationToken cancellationToken,
        bool prodMode = false,
        bool continuous = false)
    {
        if (!prodMode)
            MuxConsole.WriteLine();
        else
            Console.WriteLine($"[[START_ORCHESTRATOR]]{DateTime.Now:yyyy-MM-dd HH:mm:ss}[[END_TIMESTAMP]]");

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

            lock (_stateLock)
            {
                resultsCountBefore = delegationResults.Count;
            }

            var messages = new List<ChatMessage>();

            if (isFirstIteration)
            {
                messages.Add(new(ChatRole.User,
                    $"""
                    Goal: {goal}

                    Plan how to accomplish this by dispatching parallel batches to your available agents
                    via delegate_parallel. Group independent sub-tasks into a single batch for concurrency.
                    After all work completes, synthesize results and call signal_task_complete.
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
                    "Dispatch another parallel batch if there is more work, or call signal_task_complete if done.");

                messages.Add(new(ChatRole.User, continuation.ToString()));
            }

            var responseText = new StringBuilder();
            toolCalls.Clear();

            ThinkingIndicator? thinking = null;
            bool currentlyStreaming = false;
            var orchTurnSw = Stopwatch.StartNew();

            try
            {
                if (prodMode)
                {
                    Console.Write("[[START_AGENT_TURN]]Orchestrator[[END_AGENT_NAME]]");
                }
                else
                {
                    MuxConsole.WriteAgentTurnHeader("Orchestrator");
                    thinking = MuxConsole.BeginThinking("Orchestrator");
                }

                using var orchTurnSpan = OtelTracer.GetSource().StartActivity("orchestrator_turn");
                orchTurnSpan?.SetTag("agent", "Orchestrator");
                orchTurnSpan?.SetTag("iteration", i);

                string? lastUsageResponseId = null;   // a repeated usage chunk counts once
                using var agentScope = HookWorker.BeginAgent("Orchestrator");
                await foreach (var update in orchestratorAgent
                    .RunStreamingAsync(messages, orchestratorSession)
                    .WithCancellation(cancellationToken))
                {
                    if (!string.IsNullOrEmpty(update.Text))
                    {
                        if (!prodMode && !currentlyStreaming)
                        {
                            MuxConsole.BeginStreaming("Orchestrator");
                            currentlyStreaming = true;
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

                            HookWorker.Enqueue(HookWorker.ToolResultEvent("Orchestrator", fr));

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
                            lock (_stateLock)
                            {
                                _swarmTokens += (uint)(usageContent.Details.TotalTokenCount ?? 0);
                            }
                            Telemetry.TelemetryUsageTracker.RecordCall("Orchestrator", _orchestratorModelId,
                                usageContent.Details.InputTokenCount, usageContent.Details.OutputTokenCount,
                                usageContent.Details.CachedInputTokenCount, usageContent.Details.ReasoningTokenCount, usageContent.Details.TotalTokenCount);
                        }
                    }
                }

            streamComplete:;

                if (prodMode)
                    Console.Write("[[END_AGENT_TURN]]");
                else
                {
                    if (currentlyStreaming) MuxConsole.EndStreaming("Orchestrator");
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

            lock (_stateLock)
            {
                for (int r = resultsCountBefore; r < delegationResults.Count; r++)
                {
                    var dr = delegationResults[r];
                    progressLog.Add($"[{dr.AgentName}] {dr.CompactedResult}");
                }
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
                    "You must either dispatch a parallel batch or call signal_task_complete.");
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


    public static async Task<string> ExecuteParallelWorker(
        string agentName,
        string task,
        string callerName,
        Dictionary<string, (AIAgent Agent, AgentSession Session, Common.AgentDefinition Def)> specialists,
        List<DelegationResult> delegationResults,
        Dictionary<string, RetryState> retryRegistry,
        Func<string, IChatClient> chatClientFactory,
        Dictionary<string, string> agentModels,
        IChatClient? compactionClient,
        ChatOptions? compactionChatOptions,
        int maxSubAgentIterations,
        bool prodMode,
        CancellationToken ct,
        bool cleanSession = false)
    {
        using var invocation = ExecutionCancellation.Link(ct);
        using var workerOwnership = ExecutionCancellation.Enter(invocation.Token);
        ct = invocation.Token;
        ct.ThrowIfCancellationRequested();
        if (!specialists.TryGetValue(agentName, out var specialist))
        {
            var available = string.Join(", ", specialists.Keys.Where(k => k != "Orchestrator"));
            return $"[ERROR] Unknown agent '{agentName}'. Available agents: {available}";
        }

        // The Orchestrator may not delegate to itself; a specialist persona may fan out to its
        // own kind (isolated sub-agent per call, depth-bounded by maxSubAgentIterations).
        if (agentName == callerName && callerName.Equals("Orchestrator", System.StringComparison.OrdinalIgnoreCase))
            return $"[ERROR] The Orchestrator cannot delegate to itself.";

        // Unique per-instance display identity for THIS run, so concurrent duplicates of the same
        // agent (delegate_parallel with repeated AgentNames) are distinguishable on every emitted
        // frame - the delegation target, the sub-agent's own tool_call/result/stream, and its
        // task_complete. First live instance keeps the bare name; concurrent collisions get " 2",
        // " 3", ... Released in finally so labels are recycled across batches.
        var label = AcquireInstanceLabel(agentName);
        // Hoisted so the finally can emit delegation_end on every exit.
        string? flowId = null, endStatus = null;
        Stopwatch? delegationSw = null;
        int attemptNumber = 1;
        try
        {
        specialist = await SessionForCopyAsync(specialist, label, cleanSession);

        string retryKey = $"{agentName}:{Math.Abs(task.GetHashCode())}";
        RetryState? retryState;

        lock (_stateLock)
        {
            retryRegistry.TryGetValue(retryKey, out retryState);
            attemptNumber = (retryState?.AttemptCount ?? 0) + 1;
        }

        using var delegationSpan = OtelTracer.GetSource().StartActivity("delegation");
        delegationSpan?.SetTag("from", callerName);
        delegationSpan?.SetTag("to", agentName);
        delegationSpan?.SetTag("attempt", attemptNumber);
        delegationSpan?.SetTag("parallel", true);
        delegationSw = Stopwatch.StartNew();

        flowId = HookWorker.NextFlowId("d");
        MuxConsole.WriteDelegation(callerName, label, $"[Parallel] {task}", flowId: flowId);
        using var flowScope = HookWorker.BeginFlow(callerName, flowId);

        if (attemptNumber > 1)
            MuxConsole.WriteWarning($"RETRY {attemptNumber}/{ExecutionLimits.Current.MaxSubTaskRetries} — Prior failure: {retryState?.LastFailureReason ?? "unknown"}");

        // Enrich with cross-agent context (thread-safe snapshot inside)
        string enrichedTask = task;

        if (!cleanSession)
        {
            enrichedTask = await EnrichTaskWithCrossAgentContext(
                task, agentName, delegationResults, compactionClient, compactionChatOptions);
        }

        if (attemptNumber > 1 && retryState != null)
            enrichedTask = InjectRetryHint(enrichedTask, attemptNumber, retryState.LastFailureReason);

        // Run the sub-agent
        var (rawResult, status, summary, artifacts) = await RunSubAgentAsync(
            specialist, enrichedTask, maxSubAgentIterations, ct, label, prodMode: prodMode);
        endStatus = status;

        bool succeeded = status == "success";

        lock (_stateLock)
        {
            if (!succeeded)
            {
                retryRegistry[retryKey] = new RetryState(
                    AttemptCount: attemptNumber,
                    LastFailureReason: summary ?? "No summary provided");

                if (attemptNumber >= ExecutionLimits.Current.MaxSubTaskRetries)
                    MuxConsole.WriteError($"{agentName} failed {ExecutionLimits.Current.MaxSubTaskRetries} times on this sub-task.");
            }
            else
            {
                retryRegistry.Remove(retryKey);
            }
        }

        // Compact the result (size-tiered: small inline, medium summary, large -> spill + pointer)
        var (compacted, retained) = await DelegationStore.TierResultAsync(
            DelegationStore.CurrentScope,
            agentName,
            rawResult,
            status,
            summary,
            artifacts,
            compactionClient,
            compactionChatOptions);

        lock (_stateLock)
        {
            delegationResults.Add(new DelegationResult(agentName, compacted, status, summary, artifacts,
                retained?.Handle, retained?.Path, retained?.RawLen ?? 0));
        }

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
            ReleaseInstanceLabel(label);
            if (flowId is not null) HookWorker.DelegationEnd(callerName, label, flowId, endStatus, delegationSw?.ElapsedMilliseconds ?? 0, attemptNumber);
        }
    }

    //SubAgent Execution (mirrors MultiAgentOrchestrator.RunSubAgentAsync)

    private static async Task<(string RawResult, string? Status, string? Summary, string? Artifacts)> RunSubAgentAsync(
        (AIAgent Agent, AgentSession Session, Common.AgentDefinition Def) specialist,
        string subTask,
        int maxIterations,
        CancellationToken cancellationToken,
        string label,
        bool prodMode = false)
    {
        // `label` is a unique per-instance DISPLAY identity (allocated by the caller) so concurrent
        // duplicates of the same agent (e.g. CompanionAgent x3) present distinct identities on their
        // emitted frames. specialist.Def.Name stays the IDENTITY for session/def lookups + the task
        // preamble; `label` is used everywhere the agent is surfaced to the user / web app.

        // Collapse this (concurrent) sub-agent's live output into one expandable transcript line
        // when enabled (TUI only). AsyncLocal-scoped so sibling parallel agents never mix. Uses the
        // instance label so the TUI lane matches the web roster identity.
        using var _subAgentCapture = MuxConsole.BeginSubAgentCapture(label);

        // Native REPL/shell session scope: bind a FRESH per-child session so this sub-agent's
        // Python worker + shell jobs are its own (disposed when the run ends). This is what makes
        // parallel sub-agents isolated by construction - they never share one REPL/job table.
        using var _replScope = ReplShellTools.BeginScope(
            "sub_" + Guid.NewGuid().ToString("N")[..12]);

        // Per-child cancellation source registered under this lane, so a scoped Esc on the
        // foregrounded/expanded sub-agent cancels only this child (siblings keep their shared
        // batch token). Whole-turn cancel still flows through the linked token. Auto-deregisters.
        using var _subCts = ExecutionCancellation.Link(cancellationToken);
        using var childOwnership = ExecutionCancellation.Enter(_subCts.Token);
        _subCts.Token.ThrowIfCancellationRequested();
        using var _subLaneScope = MuxConsole.ScopedLaneCts(_subCts);
        cancellationToken = _subCts.Token;
        using var cancellationStatus = cancellationToken.Register(() => MuxConsole.SetCapturedStatus("cancelled"));

        using var subAgentSpan = OtelTracer.GetSource().StartActivity("agent_session");
        subAgentSpan?.SetTag("agent", specialist.Def.Name);
        subAgentSpan?.SetTag("mode", "parallel_sub_agent");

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
                            byte[] imageBytes = await File.ReadAllBytesAsync(imagePath, cancellationToken);
                            string mediaType = Path.GetExtension(imagePath).ToLower() switch
                            {
                                ".png" => "image/png",
                                ".jpg" or ".jpeg" => "image/jpeg",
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
            bool currentlyStreaming = false;
            var callNames = new ToolCallNames();
            var turnSw = Stopwatch.StartNew();

            try
            {
                MuxConsole.WriteAgentTurnHeader(label);
                thinking = MuxConsole.BeginThinking(label);

                using var turnSpan = OtelTracer.GetSource().StartActivity("agent_turn");
                turnSpan?.SetTag("agent", specialist.Def.Name);
                turnSpan?.SetTag("iteration", i);

                using var activityTimeout = ActivityTimeout.Start(TimeSpan.FromSeconds(ExecutionLimits.Current.ActivityTimeoutSeconds), cancellationToken);
                var pendingAskUser = new HashSet<string>();

                string? lastUsageResponseId = null;   // a repeated usage chunk counts once
                using var agentScope = HookWorker.BeginAgent(specialist.Def.Name);
                await foreach (var update in specialist.Agent
                    .RunStreamingAsync(messages, specialist.Session)
                    .WithCancellation(cancellationToken))
                {
                    activityTimeout.Ping();

                    if (!string.IsNullOrEmpty(update.Text))
                    {
                        if (!prodMode && !currentlyStreaming)
                        {
                            MuxConsole.BeginStreaming(label);
                            currentlyStreaming = true;
                        }

                        MuxConsole.WriteStream(update.Text, agentName: label);
                        iterResponse.Append(update.Text);

                        HookWorker.Enqueue(new HookEvent
                        {
                            Event = "text_chunk",
                            Agent = label,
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
                            }

                            MuxConsole.WriteStream(reasoningContent.Text, muted: true, agentName: label);

                            HookWorker.Enqueue(new HookEvent
                            {
                                Event = "thinking_chunk",
                                Agent = label,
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
                            HookWorker.Enqueue(HookWorker.ToolCallEvent(label, fc));

                            var toolSpan = OtelTracer.GetSource().StartActivity("tool_call");
                            toolSpan?.SetTag("agent", specialist.Def.Name);
                            toolSpan?.SetTag("tool", fc.Name);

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

                            HookWorker.Enqueue(HookWorker.ToolResultEvent(label, fr));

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
                            lock (_stateLock)
                            {
                                _swarmTokens += (uint)(usageContent.Details.TotalTokenCount ?? 0);
                            }
                            Telemetry.TelemetryUsageTracker.RecordCall(specialist.Def.Name, specialist.Agent.Id,
                                usageContent.Details.InputTokenCount, usageContent.Details.OutputTokenCount,
                                usageContent.Details.CachedInputTokenCount, usageContent.Details.ReasoningTokenCount, usageContent.Details.TotalTokenCount);
                        }
                    }
                }

                if (prodMode)
                    Console.Write("[[END_AGENT_TURN]]");
                else
                {
                    if (currentlyStreaming) MuxConsole.EndStreaming(label);
                    MuxConsole.WriteAgentTurnFooter();
                }
            }
            finally
            {
                if (!prodMode && currentlyStreaming)
                {
                    try { MuxConsole.EndStreaming(label); } catch { /* ignore */ }
                }
                thinking?.Dispose();

                HookWorker.Enqueue(new HookEvent
                {
                    Event = "turn_end",
                    Agent = label,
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
                    return ($"[{specialist.Def.Name} stuck after {stuckCount} empty responses]", "failure",
                            "Agent produced no output repeatedly", null);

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
}