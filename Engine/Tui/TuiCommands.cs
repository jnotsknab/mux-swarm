namespace MuxSwarm.Engine.Tui;

/// <summary>
/// The single canonical list of interactive slash commands, kept in sync with the two
/// real command handlers: the App.cs top-level menu switch (REPL-only commands) and the
/// SingleAgentOrchestrator in-session meta-loop (session-native commands). Both palette
/// scopes are filtered views of this list, so the as-you-type preview can never show a
/// command in a scope where it does not actually work. Each entry is tagged with where it
/// applies.
///
/// GROUND TRUTH (verified against the handlers, not guessed):
///   - In-session meta-loop (SingleAgentOrchestrator): /compact /wipe /tokens /context
///     /undo /retry /redo /effort /max, plus the quit aliases /qc /qm and the bare "/" palette.
///     These are the ONLY commands that act inside a live session.
///   - Everything else is handled by the App.cs top-level switch and is REPL-only: typing
///     it inside a session does NOT work today (it would be sent to the agent as text), so
///     the in-session palette must offer "slash-anywhere": intercept it and offer to end
///     the session first.
/// </summary>
internal static class TuiCommands
{
    /// <summary>Where a command is offered/handled.</summary>
    public enum Scope
    {
        /// <summary>Handled only by the App.cs top-level menu switch.</summary>
        ReplOnly,
        /// <summary>Handled only by the in-session meta-loop.</summary>
        SessionOnly,
        /// <summary>Handled in BOTH contexts: the App.cs top-level menu switch AND the in-session
        /// meta-loop. Used for session-agnostic background-control commands (e.g. /daemon) that act
        /// on process-level state independent of any live session, so they belong in both palettes
        /// with no "(ends session)"/"(needs a session)" hint.</summary>
        Both,
    }

    public readonly record struct Entry(string Cmd, string Desc, Scope Scope);

    /// <summary>
    /// Canonical command catalog. REPL-only mirrors App.cs's switch (lines ~370-724);
    /// SessionOnly mirrors SingleAgentOrchestrator's meta-loop (lines ~1043-1091).
    /// </summary>
    public static readonly Entry[] All =
    {
        // --- in-session meta-loop (SingleAgentOrchestrator) ---
        new("/compact",      "Compact the live session context (/compact [steering])", Scope.SessionOnly),
        new("/prune",        "Trim context locally (dupes|tools|stale; bare = all); cache may reset", Scope.SessionOnly),
        new("/prune dupes",  "Elide older exact duplicate text blocks; keep an untouched copy", Scope.SessionOnly),
        new("/prune tools",  "Elide older large completed tool-result text; protect recent context", Scope.SessionOnly),
        new("/prune stale",  "Elide superseded known read-only results, not age-guessed prose", Scope.SessionOnly),
        new("/handoff",      "Write a cold-resume handoff doc (/handoff [steering|path.md])", Scope.SessionOnly),
        new("/heal",         "Review session, propose BRAIN/MEMORY write-backs (/heal [deep] [steering])", Scope.SessionOnly),
        new("/reflect",      "Alias of /heal - self-review + memory write-backs (/reflect [deep])", Scope.SessionOnly),
        new("/fix",          "Diagnose + propose repairs for a misbehaving Mux subsystem (/fix [what is wrong])", Scope.SessionOnly),
        new("/diff",         "Show the working-tree git diff (collapsible)", Scope.SessionOnly),
        new("/doctor",       "Health check: providers, MCP, sandbox, proxy (no model call)", Scope.SessionOnly),
        new("/cost",         "Session token usage + estimated cost (usage-only for subscriptions)", Scope.SessionOnly),
        new("/init",         "Analyze the workspace and scaffold a project context file (AGENTS.md)", Scope.SessionOnly),
        new("/review",       "AI review of the working-tree diff (read-only findings)", Scope.SessionOnly),
        new("/wipe",         "Wipe session context, start fresh", Scope.SessionOnly),
        new("/tokens",       "Show context/token usage", Scope.SessionOnly),
        new("/context",      "Show usage, or set the context window: /context <n|64k|max> (max queries the provider)", Scope.SessionOnly),
        new("/undo",         "Undo the last exchange", Scope.SessionOnly),
        new("/retry",        "Retry the last message", Scope.SessionOnly),
        new("/redo",         "Retry the last message", Scope.SessionOnly),
        new("/paste",        "Paste clipboard text or screenshot into the TUI draft", Scope.Both),
        new("/effort",       "Cycle or set effort (low/med/high/xhigh/max)", Scope.SessionOnly),
        new("/effort xhigh", "Select extra-high effort (wire xhigh, not max)", Scope.SessionOnly),
        new("/effort max",   "Select real provider max (no silent fallback)", Scope.SessionOnly),
        new("/effort custom", "Send a raw provider effort (/effort custom <raw-value>)", Scope.SessionOnly),
        new("/max",          "Select real max reasoning (alias /effort max)", Scope.SessionOnly),
        new("/tag",          "Tag this session for easy resume/search (/tag <text>)", Scope.SessionOnly),
        new("/kanban",        "Editable team board (taskboard teams) - shows the board", Scope.SessionOnly),
        new("/kanban add",    "Add a TODO task to the team board (/kanban add <subject>)", Scope.SessionOnly),
        new("/kanban assign", "Designate a member for a task (/kanban assign <id> <member>)", Scope.SessionOnly),
        new("/kanban block",  "Set task dependencies (/kanban block <id> <dep-ids>)", Scope.SessionOnly),
        new("/kanban ready",  "Clear blockers/owner so a task is claimable (/kanban ready <id>)", Scope.SessionOnly),
        new("/kanban move",   "Set a task's status (/kanban move <id> <todo|blocked|inprogress|done|failed>)", Scope.SessionOnly),
        new("/kanban remove", "Remove a task, or 'clear' the whole board (/kanban remove <id>)", Scope.SessionOnly),
        new("/kanban peer",   "Toggle the peer self-claim engine (/kanban peer <on|off>)", Scope.SessionOnly),
        new("/background",        "Run an agent on a goal in the background, watchable via \\ (alias /bg) (/background <agent> <goal>)", Scope.SessionOnly),
        new("/background jobs",   "List background agent jobs", Scope.SessionOnly),
        new("/background cancel", "Cancel a running background job (/background cancel <id>)", Scope.SessionOnly),
        new("/share",         "Share this session live - others ask to watch, you approve (/share [--local|--lan])", Scope.Both),
        new("/share status",  "Show the join link and who is watching", Scope.Both),
        new("/share kick",    "Disconnect a guest (/share kick <name|#id>)", Scope.Both),
        new("/share control", "Let a guest type, or make them view-only (/share control <name|#id|all> on|off)", Scope.Both),
        new("/share stop",    "Stop sharing: invalidate the link and disconnect everyone", Scope.Both),
        new("/join",          "Watch someone's shared session (/join <link>)", Scope.Both),
        new("/logs",          "Recent notices (incl. startup) and runtime log lines, in a panel", Scope.Both),
        new("/daemon",        "Schedules and other triggers (alias /da) - on|off|jobs|cron|watch|fire|mute|unmute|cancel", Scope.Both),
        new("/daemon on",     "Start the daemon; saved, so it also runs after a restart", Scope.Both),
        new("/daemon off",    "Stop the daemon; it stays off after a restart", Scope.Both),
        new("/daemon jobs",   "List daemon triggers + detached jobs", Scope.Both),
        new("/daemon cron",   "Add a cron trigger - bare = interactive builder (plain-English schedule OK)", Scope.Both),
        new("/daemon watch",  "Add a file-watch trigger - bare = interactive builder", Scope.Both),
        new("/daemon fire",   "Run a trigger's goal now (/daemon fire <id>)", Scope.Both),
        new("/daemon cancel", "Stop a trigger, and remove a saved one if you want (/daemon cancel <id>)", Scope.Both),
        new("/daemon mute",   "Keep a trigger from firing, also after a restart (/daemon mute <id>)", Scope.Both),
        new("/daemon unmute", "Let a muted trigger fire again (/daemon unmute <id>)", Scope.Both),
        new("/insight",       "Show or set the agent's context self-awareness (/insight off|basic|full|max)", Scope.Both),
        new("/insight off",   "Agent gets no context line (default)", Scope.Both),
        new("/insight basic", "Agent sees context used / threshold on every model call", Scope.Both),
        new("/insight full",  "Basic + growth per turn, tool-output share, compactions", Scope.Both),
        new("/insight max",   "Full + context_map / context_drop tools (from the next session)", Scope.Both),
        new("/update",        "Update Mux-Swarm from the latest GitHub release (verifies hash; restarts if the binary changed)", Scope.Both),
        new("/extensions",    "Extensions: list, open, close, update, on, new, reload; enable/disable, trust, conflicts", Scope.Both),
        new("/extensions open", "Open an extension by name, also one included with Mux (/extensions open vault)", Scope.Both),
        new("/extensions on", "Turn extensions on and give the agent the tools for them", Scope.Both),
        new("/extensions new", "Scaffold a new extension (theme, footer chip, slash command, tool, ...)", Scope.Both),
        new("/extensions reload", "Reload extensions from disk (same as /refresh for extensions)", Scope.Both),
        new("/puppet",       "Toggle Puppet: the agent sees and controls the desktop (/puppet off|status)", Scope.Both),
        new("/puppet live",  "Toggle Puppet live mode (experimental): the agent can hand desktop work to a realtime model", Scope.Both),
        new("/detach",       "Detach this session to the background (re-attach with /attach)", Scope.SessionOnly),
        new("/speech",       "Voice: talk with Mux and control it by voice (/speech local|realtime|live|setup|model|off|status) - TUI only", Scope.Both),
        new("/speech dictate", "Dictate into the compose field, nothing spoken back (/speech dictate [auto|off|vol <1-10>]) - TUI only", Scope.Both),
        new("/speech model", "Pick the voice model from your provider (/speech model [id])", Scope.Both),
        new("/unhide",       "Restore a hidden sub-agent to the viewport (/unhide <agent>; hide via \\ Agent View 'h')", Scope.SessionOnly),
        new("/qc",           "Quit the session loop", Scope.SessionOnly),
        new("/qm",           "Quit the session loop", Scope.SessionOnly),

        // --- mode launch (App.cs top-level menu) ---
        new("/agent",        "Open the main agentic interface with the selected lead", Scope.ReplOnly),
        new("/swarm",        "Specialty: serial specialist orchestration", Scope.ReplOnly),
        new("/pswarm",       "Specialty: concurrent specialist batches", Scope.ReplOnly),
        new("/stateless",    "Stateless agentic session (one-off tasks)", Scope.ReplOnly),
        new("/subagents",    "Enable sub-agent delegation (/sub)", Scope.ReplOnly),
        new("/parasubagents","Enable parallel sub-agent delegation (/psub)", Scope.ReplOnly),
        new("/workflow",     "Run a workflow - static (JSON steps) or dynamic (scripted mux processes)", Scope.ReplOnly),
        new("/workflow static",  "Run a saved JSON step workflow over the engine repl (/workflow static [path])", Scope.ReplOnly),
        new("/workflow dynamic", "Author + launch a Python driver script of separate mux processes (/workflow dynamic [goal])", Scope.ReplOnly),
        new("/workflows",        "Live workflow-run viewer - panels per section w/ sub-agent status", Scope.Both),
        new("/workflows saved",  "List saved workflow files", Scope.Both),
        new("/workflows save",   "Save a run's driver script as a reusable definition (/workflows save <runId> [as <name>])", Scope.Both),
        new("/workflows rerun",  "Re-launch a run from its driver script (/workflows rerun <runId>)", Scope.Both),
        new("/workflows run",    "Launch a saved dynamic workflow (/workflows run <name>)", Scope.Both),
        new("/workflows delete", "Delete a saved workflow file (/workflows delete <name>)", Scope.Both),
        new("/teams",        "List or launch a named team (/teams [name])", Scope.ReplOnly),
        new("/createteam",   "Guided wizard to create a team (/createteam [name])", Scope.ReplOnly),
        new("/createhook",   "Guided wizard to scaffold a swarm hook (/createhook [id])", Scope.ReplOnly),
        new("/hooks",        "Hooks status / toggle / create (/hooks on|off|create)", Scope.ReplOnly),
        new("/onboard",      "Guided setup, or /onboard <wish> to build what you want; /onboard undo is the way back", Scope.ReplOnly),
        new("/split",        "Arm optional lead-context sharing for delegated sub-agents (toggle)", Scope.ReplOnly),
        new("/history",      "Browse past sessions full-screen: fuzzy find, open, scroll, search", Scope.ReplOnly),
        new("/telemetry",    "Start/stop the telemetry dashboard (tokens + cost, all-time): /telemetry [port|off]", Scope.ReplOnly),

        // --- session/mode toggles (App.cs menu - applied to the NEXT launched session) ---
        new("/plan",         "Toggle plan mode (approve before exec)", Scope.ReplOnly),
        new("/ultra",        "Toggle ultra (plan + reasoning; delegation when configured)", Scope.ReplOnly),
        new("/giga",         "Toggle giga mode (ultra + dynamic team/workflow orchestration)", Scope.ReplOnly),
        new("/mini",         "Toggle mini mode: minimal prompt + shell/file tools only (/mini on|off|status)", Scope.ReplOnly),
        new("/continuous",   "Toggle autonomous execution (/cont)", Scope.ReplOnly),
        new("/addcontext",   "Configure per-agent injected context", Scope.ReplOnly),
        new("/maxp",         "Max agents running in parallel (default 4)", Scope.ReplOnly),
        new("/setmodel",     "Pick a model/effort; in a session it switches live (/setmodel [agent] <model>)", Scope.Both),
        new("/set",          "Search/edit settings in a native view (F4 Apply), or /set key value", Scope.ReplOnly),
        new("/showreasoning","Show/hide streamed reasoning (full|summary|none)", Scope.ReplOnly),
        new("/mouse",        "Mouse preset for the frame engine (off|wheel|buttons; default buttons)", Scope.ReplOnly),
        new("/config",       "Show all current config settings", Scope.ReplOnly),
        new("/newagent",     "Scaffold a new swarm agent (/newagent <name> [desc])", Scope.ReplOnly),
        new("/editagent",    "Edit a swarm agent (model/desc/MCP/delegate)", Scope.ReplOnly),
        new("/delagent",     "Remove a swarm agent (/delagent [name])", Scope.ReplOnly),
        new("/swap",         "Choose the lead agent with fuzzy search", Scope.ReplOnly),
        new("/verbose",      "Toggle compact/full tool output", Scope.ReplOnly),
        new("/subagentview", "Toggle collapsed/expanded sub-agent output (/sav)", Scope.ReplOnly),
        new("/daemonview",   "Toggle collapsed/expanded daemon-fired goal output (/dv)", Scope.ReplOnly),
        new("/dockerexec",   "Toggle the docker sandbox (microVM) on/off", Scope.ReplOnly),
        new("/sandbox",      "Show or hot-swap the execution sandbox backend", Scope.ReplOnly),
        new("/login",        "Log in with Claude / ChatGPT (subscription OAuth; add 'headless' for remote/VPS)", Scope.ReplOnly),
        new("/ping",         "Test a configured provider\u0027s connectivity", Scope.ReplOnly),
        new("/proxy",        "CLIProxyAPI sidecar status: versions, endpoint, provider auth", Scope.ReplOnly),
        new("/proxy update", "Update the proxy to the LATEST upstream release (newest model support)", Scope.ReplOnly),
        new("/proxy update pinned", "Revert the proxy to this build's pinned version", Scope.ReplOnly),
        new("/proxy restart","Cold-restart the sidecar (re-reads auth-dir)", Scope.ReplOnly),
        new("/delimiter",    "Toggle multi-line input delimiter", Scope.ReplOnly),

        // --- global utilities (App.cs menu) ---
        new("/classic",      "Switch to the classic line renderer", Scope.ReplOnly),
        new("/tui",          "Switch to the live TUI renderer", Scope.ReplOnly),
        new("/resume",       "Resume a previous lead-agent session", Scope.ReplOnly),
        new("/attach",       "Re-enter a detached session (/attach [id])", Scope.ReplOnly),
        new("/model",        "View selected lead and configured agent models", Scope.ReplOnly),
        new("/provider",     "View or switch the active LLM provider", Scope.ReplOnly),
        new("/workspace",    "Show or set the @-file workspace root (/workspace <path>)", Scope.ReplOnly),
        new("/limits",       "Display current execution limits", Scope.ReplOnly),
        new("/tools",        "Find tools by name, group, or description (read-only)", Scope.Both),
        new("/skills",       "List available local skills", Scope.ReplOnly),
        new("/memory",       "Deep-memory status/toggle (/memory [deep|standard|show])", Scope.ReplOnly),
        new("/deep",         "Toggle deep memory on/off (/deep [off])", Scope.ReplOnly),
        new("/taskgraph",    "Auto-decompose goals into a blockedBy task graph (/taskgraph on|off|status)", Scope.ReplOnly),
        new("/theme",        "View or switch the TUI color theme (/theme [name])", Scope.ReplOnly),
        new("/layout",       "Switch the input box layout: standard, rule, bracket, box, bubble, smooth, rail, bare (/layout [name])", Scope.Both),
        new("/sessions",     "List all saved sessions", Scope.ReplOnly),
        new("/setup",        "Run initial setup / reconfigure", Scope.ReplOnly),
        new("/reloadskills", "Refresh the skills directory", Scope.ReplOnly),
        new("/installskill", "Install an agent skill: by name (anthropics/obra/dotnet/...), owner/repo, owner/repo/path, or a GitHub URL", Scope.ReplOnly),
        new("/refresh",      "Full refresh: config, MCP servers, skills", Scope.ReplOnly),
        new("/report",       "Generate a session audit report", Scope.ReplOnly),
        new("/clear",        "Clear the screen (history stays in Ctrl+G)", Scope.Both),
        new("/status",       "View full system status", Scope.ReplOnly),
        new("/help",         "Full command reference", Scope.ReplOnly),
        new("/shortcuts",    "Show keyboard shortcuts (/keys)", Scope.ReplOnly),
        new("/tiles",        "Open extensions, files, the log or sessions next to the conversation (/tiles vault, /tiles help)", Scope.Both),
        new("/keybinds",     "Edit keyboard shortcuts in a panel (saves Configs/Keybinds.json)", Scope.ReplOnly),
        new("/keybinds reload", "Re-read a hand-edited Configs/Keybinds.json and show problems", Scope.ReplOnly),
        new("/keybinds init", "Write Configs/Keybinds.json with every action and its default keys", Scope.ReplOnly),
        new("/exit",         "Exit Mux-Swarm", Scope.ReplOnly),
    };

    /// <summary>
    /// Commands that expect an inline argument after the command word, so Tab-completion leaves
    /// a trailing space ready for it. Everything else completes bare (no trailing space) because
    /// the dispatcher exact-matches the command token and "/agent " would not be recognized.
    /// </summary>
    private static readonly HashSet<string> ArgTaking = new(StringComparer.OrdinalIgnoreCase)
    {
        "/tools", "/skill", "/skills", "/installskill", "/resume", "/agent", "/setmodel", "/swap", "/provider", "/maxp",
        "/workflow", "/report", "/addcontext", "/set", "/newagent", "/createhook", "/hooks", "/editagent", "/delagent",
        "/tag", "/showreasoning", "/workspace", "/teams", "/kanban", "/background", "/bg", "/daemon", "/da", "/join", "/share kick", "/share control",
        "/compact", "/prune", "/handoff", "/heal", "/reflect", "/mouse", "/effort", "/effort custom", "/proxy",
        "/insight", "/extensions open",
    };

    /// <summary>True when <paramref name="cmd"/> expects an inline argument (Tab keeps a space).</summary>
    public static bool TakesArgument(string cmd)
        => ArgTaking.Contains((cmd ?? "").Trim());

    /// <summary>
    /// Commands whose handler opens a BLOCKING interactive picker/prompt (Spectre TextPrompt /
    /// SelectionPrompt). For these the submitted command line is NOT echoed into scrollback: the
    /// picker draws its own UI and the handler prints a "&#x2713; ... saved" confirmation, so an
    /// extra echo of the bare "/set" / "/swap" line is just residue. Bare invocation only - a
    /// command WITH an inline argument (e.g. "/set key value") runs non-interactively and is echoed
    /// normally so the turn stays delimited.
    /// </summary>
    private static readonly HashSet<string> InteractivePicker = new(StringComparer.OrdinalIgnoreCase)
    {
        "/set", "/swap", "/setmodel", "/provider", "/resume", "/editagent", "/delagent", "/addcontext", "/createteam", "/workflow", "/tiles",
    };

    /// <summary>True when <paramref name="line"/> is a bare command that opens an interactive picker
    /// (no inline argument), so its echo should be suppressed.</summary>
    public static bool OpensInteractivePrompt(string line)
    {
        var t = (line ?? "").Trim();
        return InteractivePicker.Contains(t);   // bare token only (no space/arg)
    }

    /// <summary>True when <paramref name="cmd"/> can run inside a session (SessionOnly or Both scope).</summary>
    public static bool IsAvailableInSession(string cmd)
    {
        var c = (cmd ?? "").Trim().ToLowerInvariant();
        foreach (var e in All)
            if ((e.Scope == Scope.SessionOnly || e.Scope == Scope.Both) && e.Cmd == c) return true;
        return false;
    }

    /// <summary>True when <paramref name="cmd"/> can run at the main REPL menu (ReplOnly or Both scope).</summary>
    public static bool IsAvailableInRepl(string cmd)
    {
        var c = (cmd ?? "").Trim().ToLowerInvariant();
        foreach (var e in All)
            if ((e.Scope == Scope.ReplOnly || e.Scope == Scope.Both) && e.Cmd == c) return true;
        return false;
    }

    private static (string Cmd, string Desc)[] ForScope(Scope scope)
    {
        var list = new List<(string, string)>();
        var seen = new HashSet<string>();
        // Scope.Both belongs in BOTH base palettes, so a command handled in both contexts
        // (e.g. /daemon) is listed at the menu and in-session with no consequence hint.
        foreach (var e in All)
            if ((e.Scope == scope || e.Scope == Scope.Both) && seen.Add(e.Cmd))
                list.Add((e.Cmd, e.Desc));
        return list.ToArray();
    }

    /// <summary>Commands offered at the top-level mode-select menu (REPL-only set).</summary>
    public static readonly (string Cmd, string Desc)[] Repl = ForScope(Scope.ReplOnly);

    /// <summary>Commands offered inside an agent/swarm session (session-native set).</summary>
    public static readonly (string Cmd, string Desc)[] Session = ForScope(Scope.SessionOnly);

    /// <summary>
    /// Unified in-session palette: session-native commands FIRST, then the REPL/mode-launch
    /// commands so they are discoverable everywhere (v0.12.0 - one palette). Selecting a REPL-only
    /// command inside a live session is still handled by the slash-anywhere path, which WARNS that
    /// it ends the active session before running it at the top-level menu. The descriptions of the
    /// mode-launch commands here carry an "(ends session)" hint so the consequence is visible.
    /// </summary>
    public static readonly (string Cmd, string Desc)[] SessionUnified = BuildUnified();

    private static (string Cmd, string Desc)[] BuildUnified()
    {
        var list = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cmd, desc) in Session)
            if (seen.Add(cmd)) list.Add((cmd, desc));
        foreach (var e in All)
            if (e.Scope == Scope.ReplOnly && seen.Add(e.Cmd))
                list.Add((e.Cmd, e.Desc + "  (ends session)"));
        return list.ToArray();
    }

    /// <summary>
    /// Unified TOP-LEVEL (menu) palette: REPL/mode-launch commands FIRST, then the session-native
    /// commands so they are discoverable at the menu too (v0.12.0 full symmetry). Selecting a
    /// session-native command at the menu does NOT run it (there is no live session); the App menu
    /// WARNS that it needs an active session. Their descriptions carry a "(needs a session)" hint
    /// so the consequence is visible before selecting.
    /// </summary>
    public static readonly (string Cmd, string Desc)[] ReplUnified = BuildReplUnified();

    private static (string Cmd, string Desc)[] BuildReplUnified()
    {
        var list = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cmd, desc) in Repl)
            if (seen.Add(cmd)) list.Add((cmd, desc));
        foreach (var e in All)
            if (e.Scope == Scope.SessionOnly && seen.Add(e.Cmd))
                list.Add((e.Cmd, e.Desc + "  (needs a session)"));
        return list.ToArray();
    }

    /// <summary>
    /// <paramref name="builtIn"/> followed by the commands of loaded extensions (they work in every
    /// context, so they carry no scope hint). Returns <paramref name="builtIn"/> itself when none are loaded.
    /// </summary>
    public static (string Cmd, string Desc)[] WithExtensions((string Cmd, string Desc)[] builtIn)
    {
        var ext = Extensions.ExtensionCommands.Entries;
        return ext.Length == 0 ? builtIn : [.. builtIn, .. ext];
    }

    /// <summary>A user-facing keyboard shortcut: the key chord, what it does, and where it
    /// applies (prompt = the input line; turn = while an agent turn is streaming; view = inside
    /// the transcript/expand overlay). <paramref name="Action"/> names the rebindable
    /// <see cref="KeyBinds"/> action the row documents, if any.</summary>
    public readonly record struct Shortcut(string Keys, string Desc, string Context, string? Action = null);

    /// <summary>
    /// Canonical keyboard-shortcut catalog. Single source of truth for the /shortcuts command,
    /// the Help.cs reference block, and the /api/commands web endpoint, so the three never drift.
    /// Verified against the live handlers: LineEditor.Feed (prompt editing + vim), TuiDriver.ReadLine
    /// (prompt-level Ctrl+E / Ctrl+G), EscapeKeyListener (mid-turn Esc / Ctrl+E / Ctrl+G), and the
    /// EnterNavMode overlay loop (view navigation).
    /// </summary>
    public static Shortcut[] Keys => Catalog.Select(Live).Where(k => k.Keys.Length > 0).ToArray();

    /// <summary>A row bound to an action shows the user's chords once <c>Keybinds.json</c> changes them;
    /// at defaults the hand-written text (with its aliases and notes) is kept.</summary>
    private static Shortcut Live(Shortcut row)
    {
        if (row.Action is null || !KeyBinds.Current.TryGetValue(row.Action, out var bind)) return row;
        var defaults = bind.Defaults.Select(d => KeyChord.TryParse(d, out var c) ? c : default);
        return defaults.SequenceEqual(bind.Combination) ? row : row with { Keys = bind.Combination.Count == 0 && row.Keys.Length == 0 ? "" : bind.Label };
    }

    private static readonly Shortcut[] Catalog =
    {
        // --- prompt (input line) ---
        new("Enter",       "Submit the current message", "prompt", KeyAction.Submit),
        new("Ctrl+V / Alt+V", "Paste clipboard text or screenshot (terminal-dependent; /paste fallback)", "prompt", KeyAction.Paste),
        new("Ctrl+Z",      "Undo the last attachment insertion/removal before any further text edit", "prompt", KeyAction.UndoAttachment),
        new("F2",          "Focus paste cards; arrows select, Enter preview, Delete detach, Esc return", "prompt", KeyAction.Attachments),
        new("Ctrl+J / Ctrl+Enter", "Insert a newline without submitting (Shift/Alt+Enter too where the terminal passes them; Windows Terminal takes Alt+Enter)", "prompt", KeyAction.Newline),
        new("Tab",         "Accept the top autocomplete (/command, @file, /skill, /resume)", "prompt", KeyAction.Complete),
        new("Shift+Tab",   "Cycle effort (low/med/high/xhigh/max; custom returns to low)", "prompt", KeyAction.CycleEffort),
        new("Up/Down",     "Browse command history (or move the autocomplete selection)", "prompt"),
        new("Ctrl+A",      "Move cursor to start of line", "prompt", KeyAction.LineStart),
        new("Ctrl+E",      "Move cursor to end of line", "prompt", KeyAction.LineEnd),
        new("Ctrl+E",      "Expand the latest tool result / live panel when there is one (else end of line)", "prompt", KeyAction.Expand),
        new("Ctrl+U",      "Delete to start of line", "prompt", KeyAction.KillToStart),
        new("Ctrl+K",      "Delete to end of line", "prompt", KeyAction.KillToEnd),
        new("Ctrl+W",      "Delete the previous word", "prompt", KeyAction.DeleteWord),
        new("Ctrl+C",      "Cancel the current input line", "prompt", KeyAction.Cancel),
        new("Ctrl+D",      "Exit (on an empty line)", "prompt", KeyAction.Exit),
        new("Ctrl+R",      "Reverse-search command history", "prompt", KeyAction.Search),
        new("Esc",         "Empty prompt: open the transcript view; with text: enter vim Normal mode", "prompt"),
        new("Ctrl+G",      "Open the transcript/expand view (does not cancel)", "prompt", KeyAction.View),
        new("Ctrl+L",      "Clear the screen (history stays in Ctrl+G)", "prompt", KeyAction.Redraw),
        new("Ctrl+T",      "Toggle the team TaskBoard strip (in a team session)", "prompt", KeyAction.TaskBoard),
        new("F6 / F7 / F8 / F9 / F1", "With tiles open: next tile, move and size, full size, close, all tile keys", "prompt"),

        // --- during an agent turn (mid-stream) ---
        new("Esc / q",     "Cancel the current turn (q = alternate when Esc is captured by the terminal)", "turn", KeyAction.TurnCancel),
        new("Ctrl+E",      "Expand the latest large tool result inline without cancelling", "turn", KeyAction.TurnExpand),
        new("Ctrl+G",      "Expand the latest large tool result inline (alias for Ctrl+E)", "turn", KeyAction.TurnView),
        new("Ctrl+L",      "Clear the screen (does not cancel; history stays in Ctrl+G)", "turn", KeyAction.TurnRedraw),
        new("Ctrl+T",      "Toggle the team TaskBoard strip", "turn", KeyAction.TurnTaskBoard),
        new("Ctrl+N",      "Open the steer compose box (the agent keeps working)", "turn", KeyAction.TurnSteer),
        // Tiling actions have no default key; a row appears only once it is bound.
        new("", "Show or hide the sessions sidebar", "prompt", KeyAction.TileSidebar),
        new("", "Close the focused tile", "prompt", KeyAction.TileClose),
        new("", "Maximize or restore the focused tile", "prompt", KeyAction.TileMax),
        new("", "Float or dock the focused tile", "prompt", KeyAction.TileFloat),
        new("", "Focus the tile to the left", "prompt", KeyAction.TileFocusLeft),
        new("", "Focus the tile to the right", "prompt", KeyAction.TileFocusRight),
        new("", "Focus the tile up", "prompt", KeyAction.TileFocusUp),
        new("", "Focus the tile down", "prompt", KeyAction.TileFocusDown),
        new("", "Move the focused tile to the left", "prompt", KeyAction.TileMoveLeft),
        new("", "Move the focused tile to the right", "prompt", KeyAction.TileMoveRight),
        new("", "Move the focused tile up", "prompt", KeyAction.TileMoveUp),
        new("", "Move the focused tile down", "prompt", KeyAction.TileMoveDown),
        new("", "Resize the focused tile to the left", "prompt", KeyAction.TileGrowLeft),
        new("", "Resize the focused tile to the right", "prompt", KeyAction.TileGrowRight),
        new("", "Resize the focused tile up", "prompt", KeyAction.TileGrowUp),
        new("", "Resize the focused tile down", "prompt", KeyAction.TileGrowDown),
        new("", "Switch to tile workspace 1", "prompt", KeyAction.TileWorkspace1),
        new("", "Switch to tile workspace 2", "prompt", KeyAction.TileWorkspace2),
        new("", "Switch to tile workspace 3", "prompt", KeyAction.TileWorkspace3),
        new("", "Switch to tile workspace 4", "prompt", KeyAction.TileWorkspace4),

        // --- transcript / expand view (NAV overlay) ---
        new("j / k",       "Move cursor down / up one line", "view"),
        new("Ctrl+D/U",    "Scroll half a page down / up", "view"),
        new("Ctrl+F/B",    "Scroll a full page down / up (also PgDn/PgUp)", "view"),
        new("g / G",       "Jump to top / bottom (also Home/End)", "view"),
        new("v / V",       "Char / line selection (then y to copy)", "view"),
        new("y",           "Copy the selection to the clipboard (OSC 52 + OS fallback)", "view"),
        new("Ctrl+E/Enter","Toggle the focused tool result open / closed", "view"),
        new("q / Esc / i", "Exit the view and return to the prompt", "view"),

        // --- mouse (frame engine, mouseTracking=buttons; /mouse adjusts the preset) ---
        new("Wheel",        "Scroll the transcript viewport (all presets except off)", "mouse"),
        new("Click",        "Select: picker/modal items, agent lanes, jobs, settings; position the compose caret", "mouse"),
        new("Click card",   "Expand / collapse a tool-result or sub-agent card (works mid-turn)", "mouse"),
        new("Double-click", "Activate: choose the item / accept the option (the Enter alias)", "mouse"),
        new("Triple-click", "Apply: /setmodel and /set staged changes (the F4 alias)", "mouse"),
        new("Drag",         "Select transcript text character by character; release copies it to the clipboard", "mouse"),
        new("Scrollbar",    "Click the rail to page; drag the thumb to scroll", "mouse"),
        new("Footer chips", "Click the model chip = /setmodel; the effort chip = cycle effort (\u21e7\u21b9)", "mouse"),
        new("NAV click",    "Seek cursor; drag = line selection (y copies); double-click = expand", "mouse"),
    };
}
