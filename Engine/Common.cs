using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using MuxSwarm.Engine.NativeTools;
using static MuxSwarm.Setup.Setup;

namespace MuxSwarm.Engine;

public static class Common
{
    public static void LogAvailableTools(IList<McpClientTool> tools)
    {
        var listing = string.Join("\n", tools.OrderBy(t => t.Name).Select(t => $"  {t.Name}"));
        MuxConsole.WritePanel($"Available MCP Tools ({tools.Count})", listing);
    }

    public record AgentDefinition(
        string Name,
        string Description,
        string SystemPromptPath,
        bool CanDelegate,
        Func<IList<AITool>, IList<AITool>> ToolFilter
    );

    /// <summary>Load configured agent definitions, reporting successful loads and existing diagnostics.</summary>
    public static List<AgentDefinition> GetAgentDefinitions(string swarmConfPath)
        => GetAgentDefinitions(swarmConfPath, logLoaded: true);

    /// <summary>Load the same roster while optionally omitting only the successful-load notice.
    /// Missing-file and parse warnings are always retained.</summary>
    internal static List<AgentDefinition> GetAgentDefinitions(string swarmConfPath, bool logLoaded)
    {
        if (File.Exists(swarmConfPath))
        {
            try
            {
                var json = File.ReadAllText(swarmConfPath);
                var config = JsonSerializer.Deserialize<SwarmConfig>(json);

                if (config?.Agents != null && config.Agents.Count > 0)
                {
                    //HACK: compact agent is outside agents array we need to account for it too i.e. +1
                    if (logLoaded) MuxConsole.WriteInfo($"Loaded {config.Agents.Count + 1} agents from swarm.json");
                    return ParseAgentDefinitions(config);
                }
            }
            catch (Exception ex)
            {
                MuxConsole.WriteWarning($"Failed to parse swarm.json: {ex.Message}");
                MuxConsole.WriteWarning("Falling back to default agents...");
            }
        }
        else
        {
            MuxConsole.WriteWarning($"swarm.json not found at {swarmConfPath}");
            MuxConsole.WriteWarning("Using default agent definitions...");
        }

        return new List<AgentDefinition>();
    }

    /// <summary>
    /// Quietly read the delegable agent roster from swarm.json (excludes the Orchestrator). Used to
    /// embed the valid agent names directly into delegate_* tool descriptions so the lead never has
    /// to waste a turn probing for them. Best-effort: returns an empty list on any failure (no logs).
    /// </summary>
    public static List<AgentDefinition> DelegableAgents()
    {
        try
        {
            var path = MultiAgentOrchestrator.SwarmConfPath;
            if (!File.Exists(path)) return new();
            var config = JsonSerializer.Deserialize<SwarmConfig>(File.ReadAllText(path));
            if (config?.Agents is null) return new();
            return ParseAgentDefinitions(config)
                .Where(a => !a.Name.Equals("Orchestrator", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch { return new(); }
    }

    /// <summary>Comma-joined delegable agent names, e.g. "Available agents: CodeAgent, WebAgent".
    /// Returns empty string when none are defined.</summary>
    public static string DelegableAgentNames()
    {
        var names = DelegableAgents().Select(a => a.Name).ToList();
        return names.Count == 0 ? string.Empty : "Available agents: " + string.Join(", ", names);
    }

    /// <summary>Newline list of "- Name: Description" for the delegable agents (roster blurb).</summary>
    public static string DelegableAgentRoster()
    {
        var defs = DelegableAgents();
        return defs.Count == 0 ? string.Empty
            : string.Join("\n", defs.Select(a => $"  - {a.Name}: {a.Description}"));
    }

    /// <summary>
    /// Resolves the serialized chat-message array from a session document, tolerant of both
    /// the current shape (<c>stateBag.InMemoryChatHistoryProvider.messages</c>) and the legacy
    /// shape (<c>chatHistoryProviderState.messages</c>). Returns false if neither is present.
    /// </summary>
    public static bool TryGetSessionMessages(JsonElement root, out JsonElement messages)
    {
        if (root.TryGetProperty("stateBag", out var bag)
            && bag.TryGetProperty("InMemoryChatHistoryProvider", out var prov)
            && prov.TryGetProperty("messages", out messages)
            && messages.ValueKind == JsonValueKind.Array)
            return true;

        if (root.TryGetProperty("chatHistoryProviderState", out var legacy)
            && legacy.TryGetProperty("messages", out messages)
            && messages.ValueKind == JsonValueKind.Array)
            return true;

        messages = default;
        return false;
    }

    public static List<ChatMessage> ExtractMessagesFromSession(JsonElement serializedSession)
    {
        var messages = new List<ChatMessage>();

        if (TryGetSessionMessages(serializedSession, out var msgArray))
        {

            foreach (var msg in msgArray.EnumerateArray())
            {
                var role = msg.TryGetProperty("role", out var r) ? r.GetString() : null;
                if (role == null) continue;

                var text = "";
                if (msg.TryGetProperty("contents", out var contents)
                    && contents.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in contents.EnumerateArray())
                    {
                        if (c.TryGetProperty("$type", out var t) && t.GetString() == "text"
                                                                 && c.TryGetProperty("text", out var txt))
                        {
                            text += txt.GetString();
                        }
                    }
                }

                if (!string.IsNullOrEmpty(text))
                {
                    var chatRole = role == "assistant" ? ChatRole.Assistant : ChatRole.User;
                    messages.Add(new ChatMessage(chatRole, text));
                }
            }
        }

        return messages;
    }

    public static List<AgentDefinition> ParseAgentDefinitions(SwarmConfig config)
    {
        var definitions = new List<AgentDefinition>();

        foreach (var agent in config.Agents)
        {
            string promptPath;
            if (!string.IsNullOrEmpty(agent.PromptPath))
            {
                promptPath = Path.IsPathRooted(agent.PromptPath)
                    ? agent.PromptPath
                    : Path.Combine(MultiAgentOrchestrator.PromptsDir, agent.PromptPath);
            }
            else
            {
                promptPath = Path.Combine(MultiAgentOrchestrator.PromptsDir, $"{agent.Name.ToLowerInvariant()}.md");
            }

            Func<IList<AITool>, IList<AITool>> toolFilter = tools =>
            {
                var filtered = new List<AITool>();

                foreach (var tool in tools)
                {
                    if (Extensions.ExtensionTool.IsGranted(tool, agent.Name)) { filtered.Add(tool); continue; }

                    bool include = false;

                    foreach (var server in agent.McpServers)
                    {
                        if (NativeToolRegistry.ServerMatches(tool.Name, server))
                        {
                            include = true;
                            break;
                        }
                    }

                    if (!include && agent.ToolPatterns.Count > 0)
                    {
                        foreach (var pattern in agent.ToolPatterns)
                        {
                            if (pattern.EndsWith("*"))
                            {
                                var prefix = pattern[..^1];
                                if (tool.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                                {
                                    include = true;
                                    break;
                                }
                            }
                            else if (tool.Name.Equals(pattern, StringComparison.OrdinalIgnoreCase))
                            {
                                include = true;
                                break;
                            }
                        }
                    }

                    if (agent.McpServers.Count == 0 && agent.ToolPatterns.Count == 0)
                        include = false;

                    if (include)
                        filtered.Add(tool);
                }

                return Extensions.ExtensionTool.InScopeFor(filtered, agent.Name);
            };

            definitions.Add(new AgentDefinition(
                Name: agent.Name,
                Description: agent.Description,
                SystemPromptPath: promptPath,
                CanDelegate: agent.CanDelegate,
                ToolFilter: toolFilter
            ));
        }

        return definitions;
    }

    public static string? ResolveDirCaseInsensitive(string parent, string name)
    {
        if (!Directory.Exists(parent)) return null;
        return Directory.GetDirectories(parent)
            .FirstOrDefault(d => Path.GetFileName(d)
                .Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    public static IList<AITool> ApplyToolFilter(
        IList<AITool> tools,
        IList<string>? mcpServers,
        IList<string>? toolPatterns,
        bool includeAllWhenEmpty = false,
        string? agentName = null)
    {
        var servers = mcpServers ?? Array.Empty<string>();
        var patterns = toolPatterns ?? Array.Empty<string>();

        if (servers.Count == 0 && patterns.Count == 0)
            return Extensions.ExtensionTool.InScopeFor(
                includeAllWhenEmpty ? tools : tools.Where(t => Extensions.ExtensionTool.IsGranted(t, agentName)), agentName);

        var filtered = new List<AITool>();

        foreach (var tool in tools)
        {
            if (Extensions.ExtensionTool.IsGranted(tool, agentName)) { filtered.Add(tool); continue; }

            bool include = false;

            foreach (var server in servers)
            {
                if (NativeToolRegistry.ServerMatches(tool.Name, server))
                {
                    include = true;
                    break;
                }
            }

            if (!include && patterns.Count > 0)
            {
                foreach (var pattern in patterns)
                {
                    if (pattern.EndsWith("*", StringComparison.Ordinal))
                    {
                        var prefix = pattern[..^1];
                        if (tool.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            include = true;
                            break;
                        }
                    }
                    else if (tool.Name.Equals(pattern, StringComparison.OrdinalIgnoreCase))
                    {
                        include = true;
                        break;
                    }
                }
            }

            if (include)
                filtered.Add(tool);
        }

        return Extensions.ExtensionTool.InScopeFor(filtered, agentName);
    }

    public static AgentDefinition? ParseSingleAgentDefinition(SwarmConfig config)
    {
        var agent = config.SingleAgent;
        if (agent == null) return null;

        string promptPath;
        if (!string.IsNullOrEmpty(agent.PromptPath))
        {
            promptPath = Path.IsPathRooted(agent.PromptPath)
                ? agent.PromptPath
                : Path.Combine(MultiAgentOrchestrator.PromptsDir, agent.PromptPath);
        }
        else
        {
            promptPath = Path.Combine(MultiAgentOrchestrator.PromptsDir, $"{agent.Name.ToLowerInvariant()}.md");
        }

        Func<IList<AITool>, IList<AITool>> toolFilter = tools =>
        {
            var filtered = new List<AITool>();
            foreach (var tool in tools)
            {
                if (Extensions.ExtensionTool.IsGranted(tool, agent.Name)) { filtered.Add(tool); continue; }
                bool include = false;
                foreach (var server in agent.McpServers)
                {
                    if (NativeToolRegistry.ServerMatches(tool.Name, server))
                    { include = true; break; }
                }
                if (!include && agent.ToolPatterns.Count > 0)
                {
                    foreach (var pattern in agent.ToolPatterns)
                    {
                        if (pattern.EndsWith("*"))
                        {
                            if (tool.Name.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase))
                            { include = true; break; }
                        }
                        else if (tool.Name.Equals(pattern, StringComparison.OrdinalIgnoreCase))
                        { include = true; break; }
                    }
                }
                if (agent.McpServers.Count == 0 && agent.ToolPatterns.Count == 0)
                    include = false;
                if (include) filtered.Add(tool);
            }
            return Extensions.ExtensionTool.InScopeFor(filtered, agent.Name);
        };

        return new AgentDefinition(
            Name: agent.Name,
            Description: agent.Description ?? "",
            SystemPromptPath: promptPath,
            CanDelegate: false,
            ToolFilter: toolFilter
        );
    }

    public static bool LooksLikeEnvVarName(string s) =>
        System.Text.RegularExpressions.Regex.IsMatch(s, @"^[A-Z_][A-Z0-9_]*$");

    public static string GetOsFriendlyName()
    {
        if (PlatformContext.IsWindows) return "Windows";
        if (PlatformContext.IsMac) return "macOS";
        if (PlatformContext.IsLinux) return "Linux";
        return Environment.OSVersion.Platform.ToString();
    }

    public static async Task<string> LoadPromptAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            MuxConsole.WriteWarning("Prompt path was empty/null.");
            return "You are a helpful AI assistant. (Prompt path missing.)";
        }

        path = path.Trim().Trim('"'); // handles accidental quotes

        // Expand ~ on Unix-like systems
        if (!PlatformContext.IsWindows && path.StartsWith("~/", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            path = Path.Combine(home, path[2..]);
        }

        // Normalize common prefixes so we don't double-combine Prompts/Agents
        var normalized = NormalizePromptPath(path);

        var candidates = GetPromptCandidates(normalized)
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                var content = await File.ReadAllTextAsync(candidate);
                return TokenInjector.InjectTokens(content);
            }
        }

        var expected = Path.IsPathRooted(normalized)
            ? Path.GetFullPath(normalized)
            : Path.GetFullPath(Path.Combine(PlatformContext.PromptsDirectory, normalized));

        // Route through the managed renderer so the TUI live region commits these warnings
        // instead of a raw Console.Write that bypasses the diff and strands a ghost frame.
        MuxConsole.WriteWarning("Prompt file not found. Tried:");
        foreach (var c in candidates)
            MuxConsole.WriteMuted($"  - {c}");
        MuxConsole.WriteWarning($"Expected (convention): {expected}");

        return $"You are a helpful AI assistant. (Prompt file missing: {expected})";
    }

    public static Dictionary<string, string> LoadAgentModels()
    {
        var agentModels = new Dictionary<string, string>();

        if (File.Exists(MultiAgentOrchestrator.SwarmConfPath))
        {
            var json = File.ReadAllText(MultiAgentOrchestrator.SwarmConfPath);
            var swarm = JsonSerializer.Deserialize<SwarmConfig>(json);

            if (swarm?.Orchestrator != null && !string.IsNullOrEmpty(swarm.Orchestrator.Model))
                agentModels["Orchestrator"] = swarm.Orchestrator.Model;

            if (swarm?.CompactionAgent != null && !string.IsNullOrEmpty(swarm.CompactionAgent.Model))
                agentModels["Compaction"] = swarm.CompactionAgent.Model;

            if (swarm?.VisionAgent != null && !string.IsNullOrEmpty(swarm.VisionAgent.Model))
                agentModels["Vision"] = swarm.VisionAgent.Model;

            if (swarm?.Agents != null)
            {
                foreach (var agent in swarm.Agents)
                {
                    if (!string.IsNullOrEmpty(agent.Name) && !string.IsNullOrEmpty(agent.Model))
                        agentModels[agent.Name] = agent.Model;
                }
            }
        }

        if (!agentModels.ContainsKey("Orchestrator"))
            agentModels["Orchestrator"] = "x-ai/grok-4.1-fast";

        return agentModels;
    }

    public static string ExtractMcpText(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                var texts = content.EnumerateArray()
                    .Where(e => e.TryGetProperty("type", out var t) && t.GetString() == "text")
                    .Select(e => e.GetProperty("text").GetString())
                    .Where(t => t != null);
                var joined = string.Join("\n", texts);
                if (!string.IsNullOrEmpty(joined)) return joined;
            }
        }
        catch { /* not MCP JSON, return as-is */ }
        return raw;
    }

    private static IEnumerable<string> GetPromptCandidates(string normalizedPath)
    {
        // 1) absolute path (or already rooted)
        if (Path.IsPathRooted(normalizedPath))
        {
            yield return normalizedPath;

            // Repair case: rooted path accidentally contains "\Prompts\Agents\Prompts\Agents\"
            var repaired = RepairDoubleAgents(normalizedPath);
            if (!string.Equals(repaired, normalizedPath, StringComparison.OrdinalIgnoreCase))
                yield return repaired;

            yield break;
        }

        // 2) convention: <Base>/Prompts/Agents/<file>
        yield return Path.Combine(PlatformContext.PromptsDirectory, normalizedPath);

        // 3) base dir fallback
        yield return Path.Combine(PlatformContext.BaseDirectory, normalizedPath);
    }

    private static string NormalizePromptPath(string p)
    {
        if (string.IsNullOrWhiteSpace(p))
            return p;

        // Keep original for rooted-path detection
        var original = p.Trim().Trim('"');

        // If it's an absolute path, don't try to normalize prefixes here.
        if (Path.IsPathRooted(original))
            return original;

        // Normalize separators for searching
        var s = original.Replace('\\', '/');

        // Remove leading "./"
        if (s.StartsWith("./", StringComparison.Ordinal))
            s = s[2..];

        // Support multiple conventions (strip the LAST matching prefix)
        var aliases = new[]
        {
            "Prompts/Agents/",
            "/Prompts/Agents/",
            "Agents/",
            "/Agents/",
            "Prompts/",
            "/Prompts/"
        };

        foreach (var pre in aliases)
        {
            var idx = s.LastIndexOf(pre, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                s = s[(idx + pre.Length)..];
                break;
            }
        }

        // Convert back to OS separators
        if (PlatformContext.IsWindows)
            s = s.Replace('/', '\\');

        return s;
    }

    public static string ExpandEnvVars(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;

        return Regex.Replace(value, @"\$\{([^}]+)\}", match =>
        {
            string? val = Environment.GetEnvironmentVariable(match.Groups[1].Value);

            //return expanded string in header if no match (hardcoded header val)
            return val ?? match.Value;
        });

    }

    private static string RepairDoubleAgents(string path)
    {
        // Normalize to '/'
        var s = path.Replace('\\', '/');

        const string doubled = "Prompts/Agents/Prompts/Agents/";
        const string single = "Prompts/Agents/";

        while (s.IndexOf(doubled, StringComparison.OrdinalIgnoreCase) >= 0)
            s = ReplaceIgnoreCase(s, doubled, single);

        return PlatformContext.IsWindows ? s.Replace('/', '\\') : s;
    }

    private static string ReplaceIgnoreCase(string input, string find, string replace)
    {
        int idx = 0;
        while (true)
        {
            idx = input.IndexOf(find, idx, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) break;
            input = input.Remove(idx, find.Length).Insert(idx, replace);
            idx += replace.Length;
        }
        return input;
    }

    private static string? NextValue(string[] args, ref int i)
        => (i + 1 < args.Length) ? args[++i] : null;

    public static bool? NextBool(string[] args, ref int i)
    {
        var v = (i + 1 < args.Length) ? args[i + 1] : null;
        if (v != null && bool.TryParse(v, out var b)) { i++; return b; }
        return null;
    }

    /// <summary>True when a directory holds at least one persisted session file (<c>*_session.json</c>).
    /// Distinguishes a real session from a freshly-created checkpoint directory or a foreign folder.</summary>
    public static bool HasSessionFile(string dir)
    {
        try { return Directory.EnumerateFiles(dir, "*_session.json").Any(); }
        catch { return false; }
    }

    /// <summary>
    /// Saved session directories under <paramref name="sessionsDir"/>, newest name first. Only folders
    /// holding a <c>*_session.json</c> count: browser profiles, tool output and other folders that
    /// tools or users put in the sessions directory are never listed or resumed as sessions.
    /// </summary>
    public static List<string> SessionDirs(string sessionsDir)
    {
        try
        {
            return Directory.GetDirectories(sessionsDir)
                .Where(HasSessionFile)
                .OrderByDescending(d => d, StringComparer.Ordinal)
                .ToList();
        }
        catch { return new List<string>(); }
    }

    /// <summary>True when <paramref name="dir"/> is a saved single-agent session (resumable with /resume).</summary>
    public static bool IsResumableSession(string dir)
    {
        try { return HasSessionFile(dir) && Directory.GetFiles(dir, "*.json").Length <= 2; }
        catch { return false; }
    }

    /// <summary>
    /// Deletes all but the newest <paramref name="retention"/> sessions in <paramref name="sessionDir"/>.
    /// 0 keeps every session (the default): pruning only runs when the user passes --session-retention.
    /// </summary>
    public static void PruneOldSessions(string sessionDir, uint retention)
    {
        // 0 = retention off. Without this guard Skip(0) would select, and delete, every session.
        if (retention == 0) return;
        // Retention counts real SESSIONS, not bare directories. A session dir is only a candidate
        // once it holds a persisted *_session.json: the pre-turn checkpoint creates the directory
        // at user-submit time, and unrelated tooling drops its own folders in here (observed:
        // PlaywrightChromeProfile), so counting directories silently evicted real sessions before
        // their retention window was up.
        var dirs = Directory.GetDirectories(sessionDir)
            .Where(d => !Path.GetFileName(d).Equals("state", StringComparison.OrdinalIgnoreCase))
            .Where(d => HasSessionFile(d))
            .OrderByDescending(d => d)
            .Skip((int)retention)
            .ToList();

        foreach (var dir in dirs)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException ex)
            {
                MuxConsole.WriteWarning($"Failed to delete session dir '{dir}': {ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                MuxConsole.WriteWarning($"Access denied deleting session dir '{dir}': {ex.Message}");
            }
        }
    }

    public static string ReadGoalValue(string val)
        => File.Exists(val) ? File.ReadAllText(val) : val;

    public static bool TryNextUInt(string[] args, ref int i, out uint value)
    {
        value = 0;
        if (i + 1 >= args.Length) return false;
        if (!uint.TryParse(args[i + 1], out value)) return false;
        i++;
        return true;
    }

    public static async Task PersistSessionsAsync(
        AIAgent orchestratorAgent,
        AgentSession orchestratorSession,
        Dictionary<string, (AIAgent Agent, AgentSession Session, AgentDefinition Def)> specialists,
        string? seshDir = null)
    {
        try
        {
            var sessionSubDir = !string.IsNullOrEmpty(seshDir)
                ? seshDir
                : Path.Combine(MultiAgentOrchestrator.SessionDir, NewSessionId(MultiAgentOrchestrator.SessionDir, claim: true));

            Directory.CreateDirectory(sessionSubDir);

            var serialized = await orchestratorAgent.SerializeSessionAsync(orchestratorSession);
            await File.WriteAllTextAsync(
                Path.Combine(sessionSubDir, "orchestrator_session.json"),
                serialized.GetRawText());

            foreach (var (name, (agent, session, _)) in specialists)
            {
                serialized = await agent.SerializeSessionAsync(session);
                await File.WriteAllTextAsync(
                    Path.Combine(sessionSubDir, $"{name.ToLower().Replace(" ", "_")}_session.json"),
                    serialized.GetRawText());
            }

            MuxConsole.WriteSessionSaved($"[AGENT SESSION] Saved to {sessionSubDir}");
        }
        catch (Exception ex)
        {
            MuxConsole.WriteWarning($"[AGENT SESSION] Save failed: {ex.Message}");
        }
    }

    /// <summary>Marker file that reserves a freshly named session folder (see <see cref="NewSessionId"/>).</summary>
    internal const string SessionClaimFile = ".muxclaim";

    /// <summary>
    /// A new session id: the local-time folder stamp (<c>yyyy-MM-dd_HH-mm-ss</c>), suffixed <c>-2</c>, <c>-3</c>, ...
    /// when that name is taken. With <paramref name="claim"/> the folder is created and reserved with an exclusive
    /// marker file, so two processes starting in the same second (several serve threads, ACP sessions) can never
    /// share a folder even before either has saved anything. Without it, only existing folders are skipped.
    /// </summary>
    internal static string NewSessionId(string sessionsDir, bool claim, DateTime? now = null, string? avoid = null)
    {
        string baseId = (now ?? DateTime.Now).ToString("yyyy-MM-dd_HH-mm-ss");
        for (int n = 1; ; n++)
        {
            string id = n == 1 ? baseId : $"{baseId}-{n}";
            string dir = Path.Combine(sessionsDir, id);
            if (id == avoid || Directory.Exists(dir)) continue;
            if (!claim) return id;
            string marker = Path.Combine(dir, SessionClaimFile);
            try
            {
                Directory.CreateDirectory(dir);
                // CreateNew is exclusive across processes: exactly one caller wins a contested name.
                using (new FileStream(marker, FileMode.CreateNew, FileAccess.Write)) { }
                return id;
            }
            catch (IOException) when (Directory.EnumerateFileSystemEntries(dir).Any())
            { /* another process claimed (or already saved into) it first: try the next suffix */ }
            catch { return id; }   // unwritable Sessions dir: fall back to the unclaimed name (saves report their own errors)
        }
    }

    /// <summary>Remove a claimed session folder that never received a saved session (only the claim marker in it).</summary>
    internal static void ReleaseUnusedSessionDir(string? dir)
    {
        try
        {
            if (dir is null || !Directory.Exists(dir)) return;
            var entries = Directory.GetFileSystemEntries(dir);
            if (entries.Length == 1 && Path.GetFileName(entries[0]) == SessionClaimFile)
                Directory.Delete(dir, recursive: true);
        }
        catch { /* best-effort cleanup */ }
    }

    public static string? FindSessionDirectory(string sessionTimestamp)
    {
        try
        {
            var sessionsRoot = PlatformContext.SessionsDirectory;

            if (string.IsNullOrWhiteSpace(sessionTimestamp) || !Directory.Exists(sessionsRoot))
                return null;

            var directPath = Path.Combine(sessionsRoot, sessionTimestamp);
            if (Directory.Exists(directPath))
                return directPath;

            var match = new DirectoryInfo(sessionsRoot)
                .GetDirectories()
                .FirstOrDefault(d =>
                    d.Name.Equals(sessionTimestamp, StringComparison.OrdinalIgnoreCase));

            return match?.FullName;
        }
        catch
        {
            return null;
        }
    }

    public static async Task PersistChatSessionAsync(AIAgent agent, AgentSession session, string sessionTimestamp, string? existingSessionDir = null, bool quiet = false)
    {
        try
        {
            var sessionSubDir = Path.Combine(MultiAgentOrchestrator.SessionDir, sessionTimestamp);
            if (!string.IsNullOrEmpty(existingSessionDir)) sessionSubDir = existingSessionDir;

            Directory.CreateDirectory(sessionSubDir);

            var serialized = await agent.SerializeSessionAsync(session);
            var destination = Path.Combine(sessionSubDir, "agent_session.json");
            // Write via temp + replace so a reader can never observe a truncated file. The whole
            // session is rewritten on every save (~1 MB on long sessions), so a bare WriteAllText
            // leaves a torn-read window that widens with session length - and saves now also happen
            // at user-submit time, before the turn runs. Mirrors the temp+move discipline already
            // used by ContinuousStateManager and ContextPruneSession. The .partial suffix keeps the
            // in-flight file out of the "*.json" globs every session reader uses.
            var temporary = destination + ".partial";
            await File.WriteAllTextAsync(temporary, serialized.GetRawText());
            File.Move(temporary, destination, overwrite: true);
            // The folder now holds a real session, which keeps its name taken: the claim marker is done.
            try { File.Delete(Path.Combine(sessionSubDir, SessionClaimFile)); } catch { /* best-effort */ }

            // The pre-turn checkpoint saves on every submit; announcing each one would spam the
            // transcript, so only turn-completion saves narrate themselves.
            if (!quiet) MuxConsole.WriteSessionSaved($"[AGENT SESSION] Saved to {sessionSubDir}");
        }
        catch (Exception ex)
        {
            MuxConsole.WriteWarning($"[AGENT SESSION] Save failed: {ex.Message}");
        }
    }

    public static string GetFirstUserMessage(string sessionFile, int maxLength = 60)
    {
        try
        {
            var doc = JsonDocument.Parse(File.ReadAllText(sessionFile));
            if (!TryGetSessionMessages(doc.RootElement, out var messages))
                return "No preview";

            foreach (var msg in messages.EnumerateArray())
            {
                if (msg.TryGetProperty("role", out var role) && role.GetString() == "user" &&
                    msg.TryGetProperty("contents", out var contents))
                {
                    foreach (var content in contents.EnumerateArray())
                    {
                        if (content.TryGetProperty("$type", out var t) && t.GetString() == "text" &&
                            content.TryGetProperty("text", out var text))
                        {
                            var str = text.GetString() ?? "";
                            return str.Length > maxLength ? str[..maxLength] + "..." : str;
                        }
                    }
                }
            }
        }
        catch { }

        return "No preview";
    }

    /// <summary>Flat token cost for one inline base64 media part (a <c>data:</c> URI, e.g. a screenshot) in a
    /// serialized session. Providers bill images by pixels, not by their base64 length.</summary>
    internal const int InlineMediaTokenEstimate = 1_600;

    /// <summary>Estimate the context tokens of a serialized session: string values only (no JSON syntax or
    /// property names), with each inline base64 media part counted at <see cref="InlineMediaTokenEstimate"/>.</summary>
    public static int EstimateTokenCount(JsonElement sessionData, float charsPerToken = 2.5f)
    {
        long chars = 0, media = 0;
        CountSessionJson(sessionData, ref chars, ref media);
        return (int)Math.Min(int.MaxValue, Math.Ceiling(chars / charsPerToken) + media * InlineMediaTokenEstimate);
    }

    private static void CountSessionJson(JsonElement element, ref long chars, ref long media)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject()) CountSessionJson(property.Value, ref chars, ref media);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) CountSessionJson(item, ref chars, ref media);
                break;
            case JsonValueKind.String:
                string value = element.GetString() ?? "";
                if (value.StartsWith("data:", StringComparison.Ordinal)
                    && value.AsSpan(0, Math.Min(value.Length, 128)).Contains(";base64,", StringComparison.Ordinal))
                    media++;
                else
                    chars += value.Length;
                break;
        }
    }

    public static int EstimateTokenCount(IReadOnlyList<ChatMessage> history, float charsPerToken = 2.5f)
    {
        int totalChars = 0;
        foreach (var msg in history)
        {
            foreach (var content in msg.Contents)
            {
                if (content is TextContent text)
                    totalChars += text.Text?.Length ?? 0;
            }
        }
        return (int)Math.Ceiling(totalChars / charsPerToken);
    }

    public static void StartExternalWatchdog(string[] args, string baseDir, CancellationTokenSource cts)
    {
        string hbPath = Path.Combine(baseDir, "watchdog.heartbeat");
        var originalArgs = string.Join(" ", args.Select(a => $"\"{a}\""));

        File.WriteAllText(hbPath, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());
        Console.WriteLine($"[WATCHDOG] Heartbeat written to: {hbPath}");

        Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(PlatformContext.BaseDirectory, "Runtime", $"Watchdog{PlatformContext.ExecutableExtension}"),
            Arguments = $"\"{Path.Combine(baseDir, $"MuxSwarm{PlatformContext.ExecutableExtension}")}\" \"{hbPath}\" {originalArgs}",
            UseShellExecute = true,
            CreateNoWindow = false
        });

        _ = Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                await File.WriteAllTextAsync(hbPath, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());
                await Task.Delay(10_000, cts.Token);
            }
        }, cts.Token);
    }

    public static void SaveConfig(AppConfig config)
    {
        try
        {
            MuxSwarm.State.DaemonHost.BeforeSave(config);
            var json = JsonSerializer.Serialize(config, CfgSerialOpts);
            ConfigFile.Write(PlatformContext.ConfigPath, json);
        }
        catch (Exception ex)
        {
            MuxConsole.WriteError($"Failed to save config: {ex.Message}");
            throw;
        }
    }

    public static async Task RawChatProbeAsync(string normalizedEndpoint, string apiKey, string modelName)
    {
        var url = normalizedEndpoint.TrimEnd('/') + "/v1/chat/completions";
        using var http = new HttpClient();

        // OpenRouter: Authorization is required; referer/title are optional but helpful.
        http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

        http.DefaultRequestHeaders.TryAddWithoutValidation("HTTP-Referer", "http://localhost");
        http.DefaultRequestHeaders.TryAddWithoutValidation("X-Title", "QweCrossPlatTest");

        var payload = new
        {
            model = modelName,
            messages = new[] { new { role = "user", content = "Reply with exactly: OK" } },
            max_tokens = 10
        };

        var json = JsonSerializer.Serialize(payload);
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

        var resp = await http.PostAsync(url, content);
        var body = await resp.Content.ReadAsStringAsync();

        Console.WriteLine($"[RAW PROBE] POST {url}");
        Console.WriteLine($"[RAW PROBE] Status: {(int)resp.StatusCode} {resp.ReasonPhrase}");
        Console.WriteLine("[RAW PROBE] Body (first 2k):");
        Console.WriteLine(body.Length > 2000 ? body[..2000] : body);
    }
}