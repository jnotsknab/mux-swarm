namespace MuxSwarm.Engine.Tui;

/// <summary>
/// REPL configuration commands: <c>/set &lt;key&gt; &lt;value&gt;</c> mutates a setting AND
/// persists it to Config.json; <c>/config</c> prints every setting; <c>/newagent</c> runs a
/// guided agent-scaffolding wizard. /set and /config are driven from ONE shared key registry
/// (<see cref="Keys"/>) so they can never drift - every key /config shows is settable by /set.
///
/// Each registry entry knows how to GET its current value (for /config) and SET it from a string
/// (for /set, with validation + optional live apply). A bare <c>/set</c> with no args opens an
/// interactive picker (scrollable key list -&gt; value prompt), command-preview style.
/// </summary>
internal static partial class TuiConfigCommands
{
    /// <summary>
    /// Parse a human token-count string: raw integers ("120000"), k-suffix thousands ("64k",
    /// "200K"), and m-suffix millions ("1m", "1.5M"). Used by /context sizing.
    /// </summary>
    internal static bool TryParseTokenCount(string s, out int tokens)
    {
        tokens = 0;
        s = (s ?? "").Trim();
        if (s.Length == 0) return false;
        double mult = 1;
        char last = char.ToLowerInvariant(s[^1]);
        if (last == 'k') { mult = 1_000; s = s[..^1]; }
        else if (last == 'm') { mult = 1_000_000; s = s[..^1]; }
        if (!double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double v) || v <= 0) return false;
        double total = v * mult;
        if (total is < 1 or > int.MaxValue) return false;
        tokens = (int)Math.Round(total);
        return tokens > 0;
    }

    /// <summary>Result of handling a config command.</summary>
    public readonly record struct Result(bool Handled, bool Ok, string Message)
    {
        /// <summary>True only when the native settings view exits without an apply; caller must not reload config.</summary>
        public bool Cancelled { get; init; }
    }

    /// <summary>One editable configuration key: how to read it, how to set it, and a value hint.</summary>
    private sealed class Key
    {
        public required string Name { get; init; }                 // canonical dotted key (matches /config)
        public string[] Aliases { get; init; } = System.Array.Empty<string>();
        public required System.Func<string> Get { get; init; }     // current value as string
        public required System.Func<string, Result> Set { get; init; } // validate + apply + persist
        public required string ValueHint { get; init; }            // e.g. "auto|tui|classic" or "<int>"
        public Func<string, (bool ok, string msg)>? Validate { get; init; } // reflected read-only preflight

        public bool Matches(string k)
            => Name.Equals(k, System.StringComparison.OrdinalIgnoreCase)
               || Aliases.Any(a => a.Equals(k, System.StringComparison.OrdinalIgnoreCase));
    }

    // ---- shared key registry (single source of truth for /set + /config) ---------------

    private static AppConfig Cfg => App.Config;

    private static Result Ok(string msg) => new(true, true, msg);
    private static Result Bad(string msg) => new(true, false, msg);

    private static Result Save(string msg)
    {
        Common.SaveConfig(Cfg);
        return Ok(msg);
    }

    // swarm.json scalar edit helper: load, mutate, persist in one call (for /set swarm.* keys).
    private static Result SaveSwarmScalar(System.Action<SwarmConfig> mutate, string msg)
    {
        try
        {
            var swarm = LoadSwarmOrNew();
            mutate(swarm);
            SaveSwarm(swarm);
            return Ok(msg + " (run /refresh to apply).");
        }
        catch (System.Exception ex) { return Bad($"Failed to update Swarm.json: {ex.Message}"); }
    }

    private static bool TryBool(string v, out bool result)
    {
        v = (v ?? "").Trim().ToLowerInvariant();
        if (v is "true" or "on" or "1" or "yes") { result = true; return true; }
        if (v is "false" or "off" or "0" or "no") { result = false; return true; }
        result = false; return false;
    }

    private static bool TryCapMode(string v, out string mode)
    {
        v = (v ?? "").Trim().ToLowerInvariant();
        if (v is "off" or "warn" or "force") { mode = v; return true; }
        mode = "off"; return false;
    }

    private static readonly Key[] Keys =
    {
        new Key
        {
            Name = "renderMode", Aliases = new[] { "render" }, ValueHint = "auto|tui|classic",
            Get = () => Cfg.Console.RenderMode,
            Set = v =>
            {
                v = v.ToLowerInvariant();
                if (v is not ("auto" or "tui" or "classic")) return Bad($"renderMode expects auto|tui|classic (got '{v}').");
                Cfg.Console.RenderMode = v;
                return Save($"renderMode = {v}. Saved (applies on next launch).");
            },
        },
        new Key
        {
            Name = "renderEngine", Aliases = new[] { "engine" }, ValueHint = "inline|frame",
            Get = () => Cfg.Console.RenderEngine,
            Set = v =>
            {
                v = v.ToLowerInvariant();
                if (v is not ("inline" or "frame")) return Bad($"renderEngine expects inline|frame (got '{v}').");
                Cfg.Console.RenderEngine = v;
                return Save($"renderEngine = {v}. Saved (applies on next launch).");
            },
        },
        new Key
        {
            Name = "toolOutput", Aliases = new[] { "verbose", "tool" }, ValueHint = "compact|full",
            Get = () => Cfg.Console.ToolOutput,
            Set = v =>
            {
                v = v.ToLowerInvariant();
                bool compact;
                if (v is "compact" or "collapsed" or "on") compact = true;
                else if (v is "full" or "expanded" or "off") compact = false;
                else return Bad($"toolOutput expects compact|full (got '{v}').");
                Cfg.Console.ToolOutput = compact ? "compact" : "full";
                MuxConsole.ToolOutputCompact = compact;          // live
                return Save($"toolOutput = {(compact ? "compact" : "full")}. Saved + applied live.");
            },
        },
        new Key
        {
            Name = "collapseToolLines", Aliases = new[] { "collapse", "collapse_threshold" }, ValueHint = "<int>=0",
            Get = () => Cfg.Console.CollapseToolLines.ToString(),
            Set = v =>
            {
                if (!int.TryParse(v, out int n) || n < 0) return Bad($"collapseToolLines expects a non-negative integer (got '{v}').");
                Cfg.Console.CollapseToolLines = n;
                MuxConsole.SetTuiCollapseThreshold(n);           // live
                return Save($"collapseToolLines = {n}{(n == 0 ? " (0 = never auto-collapse)" : "")}. Saved + applied live.");
            },
        },
        new Key
        {
            Name = "delegationSpacing", Aliases = new[] { "delegspacing", "delegation_spacing" }, ValueHint = "<int>=0",
            Get = () => Cfg.Console.DelegationSpacing.ToString(),
            Set = v =>
            {
                if (!int.TryParse(v, out int n) || n < 0) return Bad($"delegationSpacing expects a non-negative integer (got '{v}').");
                Cfg.Console.DelegationSpacing = n;
                MuxConsole.SetTuiDelegationSpacing(n);           // live
                return Save($"delegationSpacing = {n}{(n == 0 ? " (tight)" : " blank line(s) below each tool/delegation block")}. Saved + applied live.");
            },
        },
        new Key
        {
            Name = "mouseTracking", Aliases = new[] { "mouse", "mousetracking" }, ValueHint = "off|wheel|buttons",
            Get = () => Cfg.Console.MouseTracking,
            Set = v =>
            {
                var c = (v ?? "").Trim().ToLowerInvariant();
                if (c is not ("off" or "wheel" or "buttons"))
                    return Bad($"mouseTracking expects off|wheel|buttons (got '{v}').");
                Cfg.Console.MouseTracking = c;
                MuxConsole.SetTuiMouseTracking(c);                 // live (frame engine only)
                return Save($"mouseTracking = {c}. Saved + applied live (frame engine; inline keeps native scrollback/selection).");
            },
        },
        new Key
        {
            Name = "inputDuringTurn", Aliases = new[] { "turninput", "input_during_turn" }, ValueHint = "hide|steer",
            Get = () => Cfg.Console.InputDuringTurn,
            Set = v =>
            {
                var c = (v ?? "").Trim().ToLowerInvariant();
                if (c is not ("hide" or "steer")) return Bad($"inputDuringTurn expects hide|steer (got '{v}').");
                Cfg.Console.InputDuringTurn = c;
                return Save($"inputDuringTurn = {c}. Saved; applies from the next turn ({(c == "steer" ? "the input box stays up and Enter steers" : "the input box hides while the agent works; Ctrl+N steers")}).");
            },
        },
        new Key
        {
            Name = "scrollSpeedRows", Aliases = new[] { "scrollspeed", "scroll_speed_rows" }, ValueHint = "<int>=1",
            Get = () => Cfg.Console.ScrollSpeedRows.ToString(),
            Set = v =>
            {
                if (!int.TryParse(v, out int n) || n < 1) return Bad($"scrollSpeedRows expects an integer >= 1 (got '{v}').");
                Cfg.Console.ScrollSpeedRows = n;
                MuxConsole.SetTuiScrollSpeedRows(n);             // live
                return Save($"scrollSpeedRows = {n} row(s) per Ctrl+U/Ctrl+D step (frame mode). Saved + applied live.");
            },
        },
        new Key
        {
            Name = "brainMdCharLimit", Aliases = new[] { "brainlimit", "brain_limit" }, ValueHint = "<int>=0",
            Get = () => Cfg.ContextLimits.BrainMdCharLimit.ToString(),
            Set = v =>
            {
                if (!int.TryParse(v, out int n) || n < 0) return Bad($"brainMdCharLimit expects a non-negative integer (got '{v}').");
                Cfg.ContextLimits.BrainMdCharLimit = n;
                return Save($"brainMdCharLimit = {n}{(n == 0 ? " (off)" : " chars")}. Saved.");
            },
        },
        new Key
        {
            Name = "brainMdCapMode", Aliases = new[] { "brainmode", "brain_cap_mode" }, ValueHint = "off|warn|force",
            Get = () => Cfg.ContextLimits.BrainMdCapMode,
            Set = v =>
            {
                if (!TryCapMode(v, out string m)) return Bad($"brainMdCapMode expects off|warn|force (got '{v}').");
                Cfg.ContextLimits.BrainMdCapMode = m;
                return Save($"brainMdCapMode = {m}. Saved.");
            },
        },
        new Key
        {
            Name = "memoryMdCharLimit", Aliases = new[] { "memorylimit", "memory_limit" }, ValueHint = "<int>=0",
            Get = () => Cfg.ContextLimits.MemoryMdCharLimit.ToString(),
            Set = v =>
            {
                if (!int.TryParse(v, out int n) || n < 0) return Bad($"memoryMdCharLimit expects a non-negative integer (got '{v}').");
                Cfg.ContextLimits.MemoryMdCharLimit = n;
                return Save($"memoryMdCharLimit = {n}{(n == 0 ? " (off)" : " chars")}. Saved.");
            },
        },
        new Key
        {
            Name = "memoryMdCapMode", Aliases = new[] { "memorymode", "memory_cap_mode" }, ValueHint = "off|warn|force",
            Get = () => Cfg.ContextLimits.MemoryMdCapMode,
            Set = v =>
            {
                if (!TryCapMode(v, out string m)) return Bad($"memoryMdCapMode expects off|warn|force (got '{v}').");
                Cfg.ContextLimits.MemoryMdCapMode = m;
                return Save($"memoryMdCapMode = {m}. Saved.");
            },
        },
        new Key
        {
            Name = "swarm.maxOrchestratorIterations", Aliases = new[] { "swarm.orchiter", "maxorchiter" }, ValueHint = "<int>=1",
            Get = () => LoadSwarmOrNew().ExecutionLimits.MaxOrchestratorIterations.ToString(),
            Set = v =>
            {
                if (!int.TryParse(v, out int n) || n < 1) return Bad($"swarm.maxOrchestratorIterations expects a positive integer (got '{v}').");
                return SaveSwarmScalar(s => s.ExecutionLimits.MaxOrchestratorIterations = n, $"swarm.maxOrchestratorIterations = {n}");
            },
        },
        new Key
        {
            Name = "swarm.maxSubAgentIterations", Aliases = new[] { "swarm.subiter", "maxsubiter" }, ValueHint = "<int>=1",
            Get = () => LoadSwarmOrNew().ExecutionLimits.MaxSubAgentIterations.ToString(),
            Set = v =>
            {
                if (!int.TryParse(v, out int n) || n < 1) return Bad($"swarm.maxSubAgentIterations expects a positive integer (got '{v}').");
                return SaveSwarmScalar(s => s.ExecutionLimits.MaxSubAgentIterations = n, $"swarm.maxSubAgentIterations = {n}");
            },
        },
        new Key
        {
            Name = "swarm.maxSubTaskRetries", Aliases = new[] { "swarm.retries", "maxsubretries" }, ValueHint = "<int>=0",
            Get = () => LoadSwarmOrNew().ExecutionLimits.MaxSubTaskRetries.ToString(),
            Set = v =>
            {
                if (!int.TryParse(v, out int n) || n < 0) return Bad($"swarm.maxSubTaskRetries expects a non-negative integer (got '{v}').");
                return SaveSwarmScalar(s => s.ExecutionLimits.MaxSubTaskRetries = n, $"swarm.maxSubTaskRetries = {n}");
            },
        },
        new Key
        {
            Name = "swarm.maxToolIterationsPerTurn", Aliases = new[] { "swarm.tooliter", "maxtooliter" }, ValueHint = "<int> (<=0 = unlimited)",
            Get = () => LoadSwarmOrNew().ExecutionLimits.MaxToolIterationsPerTurn.ToString(),
            Set = v =>
            {
                if (!int.TryParse(v, out int n)) return Bad($"swarm.maxToolIterationsPerTurn expects an integer (got '{v}').");
                return SaveSwarmScalar(s => s.ExecutionLimits.MaxToolIterationsPerTurn = n, $"swarm.maxToolIterationsPerTurn = {n}");
            },
        },
        new Key
        {
            Name = "swarm.maxAutoContinuesPerTurn", Aliases = new[] { "swarm.autocontinue", "maxautocontinue" }, ValueHint = "<int>=0",
            Get = () => LoadSwarmOrNew().ExecutionLimits.MaxAutoContinuesPerTurn.ToString(),
            Set = v =>
            {
                if (!int.TryParse(v, out int n) || n < 0) return Bad($"swarm.maxAutoContinuesPerTurn expects a non-negative integer (got '{v}').");
                return SaveSwarmScalar(s => s.ExecutionLimits.MaxAutoContinuesPerTurn = n, $"swarm.maxAutoContinuesPerTurn = {n}");
            },
        },
        new Key
        {
            Name = "dockedFooter", Aliases = new[] { "footer" }, ValueHint = "on|off",
            Get = () => Cfg.Console.DockedFooter.ToString(),
            Set = v =>
            {
                if (!TryBool(v, out bool on)) return Bad($"dockedFooter expects a boolean (got '{v}').");
                Cfg.Console.DockedFooter = on;
                return Save($"dockedFooter = {on}. Saved (applies on next launch).");
            },
        },
        new Key
        {
            Name = "collapseSubAgents", Aliases = new[] { "subagentview", "sav", "collapsesub" }, ValueHint = "on|off",
            Get = () => Cfg.Console.CollapseSubAgents.ToString(),
            Set = v =>
            {
                if (!TryBool(v, out bool on)) return Bad($"collapseSubAgents expects a boolean (got '{v}').");
                Cfg.Console.CollapseSubAgents = on;
                MuxConsole.CollapseSubAgents = on;               // live
                return Save($"collapseSubAgents = {on}. Saved + applied live.");
            },
        },
        new Key
        {
            Name = "collapseDaemon", Aliases = new[] { "daemonview", "dv", "collapsedaemon" }, ValueHint = "on|off",
            Get = () => Cfg.Console.CollapseDaemon.ToString(),
            Set = v =>
            {
                if (!TryBool(v, out bool on)) return Bad($"collapseDaemon expects a boolean (got '{v}').");
                Cfg.Console.CollapseDaemon = on;
                MuxConsole.CollapseDaemonOutput = on;            // live
                return Save($"collapseDaemon = {on}. Saved + applied live.");
            },
        },
        new Key
        {
            Name = "inputHighlight", Aliases = new[] { "inputshade", "inputbg" }, ValueHint = "on|off",
            Get = () => Cfg.Console.InputHighlight.ToString(),
            Set = v =>
            {
                if (!TryBool(v, out bool on)) return Bad($"inputHighlight expects a boolean (got '{v}').");
                Cfg.Console.InputHighlight = on;
                MuxConsole.SetTuiInputHighlight(on);             // live
                return Save($"inputHighlight = {on}. Saved + applied live.");
            },
        },
        new Key
        {
            Name = "contentBackgrounds", Aliases = new[] { "cardbg", "cardbackground", "backgroundfills" }, ValueHint = "on|off",
            Get = () => Cfg.Console.ContentBackgrounds.ToString(),
            Set = v =>
            {
                if (!TryBool(v, out bool on)) return Bad($"contentBackgrounds expects a boolean (got '{v}').");
                Cfg.Console.ContentBackgrounds = on;
                MuxConsole.SetTuiContentBackgrounds(on);         // live
                return Save($"contentBackgrounds = {on}{(on ? "" : " (card/diff/code fills off \u2014 terminal background shows through)")}. Saved + applied live.");
            },
        },
        new Key
        {
            Name = "cardMarkdown", Aliases = new[] { "cardmd", "panelmarkdown" }, ValueHint = "on|off",
            Get = () => Cfg.Console.CardMarkdown.ToString(),
            Set = v =>
            {
                if (!TryBool(v, out bool on)) return Bad($"cardMarkdown expects a boolean (got '{v}').");
                Cfg.Console.CardMarkdown = on;
                MuxConsole.SetTuiCardMarkdown(on);               // live
                return Save($"cardMarkdown = {on}. Saved + applied live.");
            },
        },
        new Key
        {
            Name = "collapseDelegations", Aliases = new[] { "collapsedeleg", "delegcollapse" }, ValueHint = "on|off",
            Get = () => Cfg.Console.CollapseDelegations.ToString(),
            Set = v =>
            {
                if (!TryBool(v, out bool on)) return Bad($"collapseDelegations expects a boolean (got '{v}').");
                Cfg.Console.CollapseDelegations = on;
                MuxConsole.CollapseDelegations = on;             // live
                return Save($"collapseDelegations = {on}. Saved + applied live.");
            },
        },
        new Key
        {
            Name = "bracketedPaste", Aliases = new[] { "paste", "multilinepaste" }, ValueHint = "on|off",
            Get = () => Cfg.Console.BracketedPaste.ToString(),
            Set = v =>
            {
                if (!TryBool(v, out bool on)) return Bad($"bracketedPaste expects a boolean (got '{v}').");
                Cfg.Console.BracketedPaste = on;
                MuxConsole.SetTuiBracketedPaste(on);             // live
                return Save($"bracketedPaste = {on}. Saved + applied live.");
            },
        },
        new Key
        {
            Name = "ultra.thinkingBudget", Aliases = new[] { "thinkingbudget", "ultra.budget" }, ValueHint = "<int>",
            Get = () => Cfg.Ultra.ThinkingBudget.ToString(),
            Set = v =>
            {
                if (!int.TryParse(v, out int n) || n < 0) return Bad($"ultra.thinkingBudget expects a non-negative integer (got '{v}').");
                Cfg.Ultra.ThinkingBudget = n;
                return Save($"ultra.thinkingBudget = {n}. Saved (applies to the next /ultra session).");
            },
        },
        new Key
        {
            Name = "ultra.includeSubAgents", Aliases = new[] { "ultra.subagents" }, ValueHint = "on|off",
            Get = () => Cfg.Ultra.IncludeSubAgents.ToString(),
            Set = v =>
            {
                if (!TryBool(v, out bool on)) return Bad($"ultra.includeSubAgents expects a boolean (got '{v}').");
                Cfg.Ultra.IncludeSubAgents = on;
                return Save($"ultra.includeSubAgents = {on}. Saved.");
            },
        },
        new Key
        {
            Name = "ultra.autoSubAgents", Aliases = new[] { "ultra.auto" }, ValueHint = "on|off",
            Get = () => Cfg.Ultra.AutoSubAgents.ToString(),
            Set = v =>
            {
                if (!TryBool(v, out bool on)) return Bad($"ultra.autoSubAgents expects a boolean (got '{v}').");
                Cfg.Ultra.AutoSubAgents = on;
                return Save($"ultra.autoSubAgents = {on}. Saved.");
            },
        },
        new Key
        {
            Name = "isUsingDockerForExec", Aliases = new[] { "dockerexec", "docker" }, ValueHint = "on|off",
            Get = () => Cfg.IsUsingDockerForExec.ToString(),
            Set = v =>
            {
                if (!TryBool(v, out bool on)) return Bad($"isUsingDockerForExec expects a boolean (got '{v}').");
                Cfg.IsUsingDockerForExec = on;
                return Save($"isUsingDockerForExec = {on}. Saved.");
            },
        },
        new Key
        {
            Name = "serveAddress", Aliases = new[] { "serve.address" }, ValueHint = "<host>",
            Get = () => Cfg.ServeAddress,
            Set = v =>
            {
                v = v.Trim();
                if (v.Length == 0) return Bad("serveAddress cannot be empty.");
                Cfg.ServeAddress = v;
                return Save($"serveAddress = {v}. Saved (applies on next --serve).");
            },
        },
        new Key
        {
            Name = "serve.editable", ValueHint = "on|off",
            Get = () => Cfg.Serve.Editable.ToString(),
            Set = v =>
            {
                if (!TryBool(v, out bool on)) return Bad($"serve.editable expects a boolean (got '{v}').");
                Cfg.Serve.Editable = on;
                return Save($"serve.editable = {on}. Saved (applies on next --serve).");
            },
        },
        new Key
        {
            Name = "serve.auth.enabled", Aliases = new[] { "serve.auth" }, ValueHint = "on|off",
            Get = () => Cfg.Serve.Auth.Enabled.ToString(),
            Set = v =>
            {
                if (!TryBool(v, out bool on)) return Bad($"serve.auth.enabled expects a boolean (got '{v}').");
                Cfg.Serve.Auth.Enabled = on;
                return Save($"serve.auth.enabled = {on}. Saved (applies on next --serve)."
                    + (on && ServeMode.ResolvedAuthToken(Cfg.Serve.Auth) is null
                        ? " NOT PROTECTED YET: no token is set, so sign-in stays off. Set one with /set serve.auth.token <long random secret>, "
                          + "or /set serve.auth.token {MUX_SERVE_TOKEN} and that environment variable, then restart --serve." : ""));
            },
        },
        new Key
        {
            Name = "showReasoning", Aliases = new[] { "showreasoning", "reasoning" }, ValueHint = "full|summary|none",
            Get = () => Cfg.ShowReasoning,
            Set = v =>
            {
                var n = (v ?? "").Trim().ToLowerInvariant();
                string canon =
                    n is "none" or "off" or "hide" ? "none" :
                    n is "summary" or "summarized" ? "summary" :
                    n is "full" or "all" or "on" or "show" ? "full" : "";
                if (canon.Length == 0) return Bad($"showReasoning expects full|summary|none (got '{v}').");
                Cfg.ShowReasoning = canon;
                MuxConsole.ShowReasoning = canon;
                return Save($"showReasoning = {canon}. Saved ({(canon == "none" ? "streamed reasoning hidden" : "streamed reasoning shown")}).");
            },
        },
    };

    private static Key? Find(string key) => Keys.FirstOrDefault(k => k.Matches(key));

    // ---- reflection-driven coverage: every scalar leaf of config.json + swarm.json ----------
    // The hand-written Keys[] above keep priority (they carry live side-effects like instant
    // repaint). Everything ELSE in the two config object graphs is exposed automatically by
    // walking the typed models, so /set + /config cover every possible arg without hand-listing.

    private static void PersistAppConfig() => Common.SaveConfig(Cfg);

    private static void PersistSwarm()
    {
        var swarm = App.SwarmConfig;
        if (swarm is null) return;
        System.IO.File.WriteAllText(PlatformContext.SwarmPath,
            System.Text.Json.JsonSerializer.Serialize(swarm, SwarmJsonOpts));
    }

    /// <summary>Build a Key for one reflected leaf, routing persistence to the right file.</summary>
    private static Key ReflectedKey(ConfigReflector.Leaf leaf, bool swarm)
    {
        return new Key
        {
            Name = leaf.Path,
            ValueHint = leaf.TypeHint,
            Get = leaf.Get,
            Validate = leaf.Validate,
            Set = v =>
            {
                var (ok, msg) = leaf.Set(v);
                if (!ok) return Bad(msg);
                if (swarm) PersistSwarm(); else PersistAppConfig();
                return Ok(msg + (swarm
                    ? ". Saved to swarm.json (run /refresh to apply)."
                    : ". Saved to config.json."));
            },
        };
    }

    /// <summary>All settable keys: explicit (priority, with live apply) + reflected leaves for
    /// every other scalar in config.json and swarm.json. Reflected keys whose dotted path is
    /// already owned by an explicit key are skipped so the explicit (live-apply) version wins.</summary>
    private static List<Key> AllKeys(bool materializeNulls = true)
    {
        var all = new List<Key>(Keys);
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in Keys)
        {
            owned.Add(k.Name);
            foreach (var a in k.Aliases) owned.Add(a);
        }
        foreach (var leaf in ConfigReflector.Walk(Cfg, "", materializeNulls))
            if (owned.Add(leaf.Path)) all.Add(ReflectedKey(leaf, swarm: false));
        if (App.SwarmConfig is not null)
            foreach (var leaf in ConfigReflector.Walk(App.SwarmConfig, "swarm", materializeNulls))
                if (owned.Add(leaf.Path)) all.Add(ReflectedKey(leaf, swarm: true));
        return all;
    }

    private static Key? FindAny(string key) => AllKeys().FirstOrDefault(k => k.Matches(key));

    // ---- command surface ---------------------------------------------------------------

    /// <summary>True when <paramref name="cmd"/> is a config command this handler owns.</summary>
    public static bool IsConfigCommand(string cmd)
    {
        var c = (cmd ?? "").Trim().Split(' ', 2, System.StringSplitOptions.RemoveEmptyEntries);
        if (c.Length == 0) return false;
        var head = c[0].ToLowerInvariant();
        return head is "/set" or "/config" or "/newagent";
    }

    /// <summary>
    /// Handle /set or /config (non-interactive form). Returns a Result with a user-facing message;
    /// the caller decides how to print it (works in TUI + classic). The interactive bare-/set
    /// picker and the /newagent wizard are run via <see cref="RunInteractive"/> because they block
    /// on prompts.
    /// </summary>
    public static Result Handle(string raw)
    {
        var input = (raw ?? "").Trim();
        var parts = input.Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
        var head = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";

        if (head == "/config")
            return Ok(ShowConfig());

        if (head == "/newagent")
            return CreateAgentQuick(parts);   // quick path; rich wizard is RunInteractive

        if (head is "/editagent" or "/delagent" or "/removeagent")
            return Bad($"{head} is interactive; just run it with no value to open the picker.");

        if (head == "/createteam")
            return Bad("/createteam is interactive; just run it to open the guided wizard.");

        if (head != "/set")
            return new Result(false, false, "");

        if (parts.Length < 3)
            return Bad("Usage: /set <key> <value>   (run /set with no args for an interactive picker, or /config to list keys)");

        var key = parts[1];
        var value = string.Join(' ', parts[2..]).Trim();
        var entry = FindAny(key);
        if (entry is null)
            return Bad($"Unknown setting '{key}'. Run /config to see all keys, or /set for an interactive picker.");

        try { return entry.Set(value); }
        catch (System.Exception ex) { return Bad($"Failed to apply /set {key}: {ex.Message}"); }
    }

    /// <summary>
    /// True when the command needs the interactive (blocking-prompt) path: a bare <c>/set</c>
    /// (key picker) or any <c>/newagent</c> (guided wizard). The caller runs <see cref="RunInteractive"/>.
    /// </summary>
    public static bool NeedsInteractive(string raw)
    {
        var parts = (raw ?? "").Trim().Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        var head = parts[0].ToLowerInvariant();
        if (head == "/set" && parts.Length < 3) return true;     // bare /set or "/set key" -> picker
        if (head == "/newagent") return true;                    // always wizard (uses prompts)
        if (head is "/editagent" or "/delagent" or "/removeagent") return true;
        if (head == "/createteam") return true;                  // always wizard (uses prompts)
        if (head == "/createhook") return true;                  // always wizard (uses prompts)
        return false;
    }

    /// <summary>
    /// Run the interactive flows that block on prompts: the bare-<c>/set</c> key picker and the
    /// <c>/newagent</c> wizard. Returns a final Result to print. <paramref name="spawnHelper"/> is
    /// invoked when the user opts to have an agent draft the new agent's prompt (mirrors /onboard);
    /// it receives the new agent name + description and should run a scaffolding session.
    /// </summary>
    public static Result RunInteractive(string raw, System.Action<string, string>? spawnHelper = null)
    {
        var parts = (raw ?? "").Trim().Split(' ', System.StringSplitOptions.RemoveEmptyEntries);
        var head = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";

        if (head == "/set")
            return RunSetPicker(parts);

        if (head == "/newagent")
            return RunNewAgentWizard(parts, spawnHelper);

        if (head == "/editagent")
            return RunEditAgentWizard(parts);

        if (head is "/delagent" or "/removeagent")
            return RunDeleteAgentWizard(parts);

        if (head == "/createteam")
            return RunCreateTeamWizard(parts);

        if (head == "/createhook")
            return RunCreateHookWizard(parts, spawnHelper);

        return new Result(false, false, "");
    }

    // ---- /set interactive picker -------------------------------------------------------

    private static Result RunSetPicker(string[] parts)
    {
        if (MuxConsole.CanUseSettingsPicker)
        {
            var view = new SettingsPickerView(GetSettingSnapshots(), parts.Length >= 2 ? parts[1] : null);
            var baseline = CapturePickerBaseline();
            bool opened = false, attemptedApply = false;
            while (MuxConsole.TrySettingsPicker(view, out var selection))
            {
                opened = true;
                if (selection is null) return new Result(true, false,
                    attemptedApply ? "Settings view closed; previous Apply outcomes still stand." : "No changes made.") { Cancelled = true };
                // Apply after modal teardown: live setters may change mouse/paste/render settings.
                attemptedApply = true;
                var result = ApplyPickerSelection(selection, baseline);
                if (result.Ok) return result;
                view.Message = result.Message;
            }
            if (opened) return new Result(true, false, "Settings view closed; no further changes made.") { Cancelled = true };
        }

        // If a key was given (but no value), jump straight to its value prompt; otherwise show the
        // scrollable key list first.
        var keys = AllKeys();
        Key? entry = parts.Length >= 2 ? FindAny(parts[1]) : null;
        if (entry is null)
        {
            var labels = keys.Select(k => $"{k.Name}  =  {k.Get()}   [{k.ValueHint}]").ToList();
            labels.Add("(cancel)");
            var chosen = MuxConsole.Select("Select a setting to change", labels);
            if (chosen.StartsWith("(cancel)")) return Ok("No changes made.");
            int idx = labels.IndexOf(chosen);
            if (idx < 0 || idx >= keys.Count) return Ok("No changes made.");
            entry = keys[idx];
        }

        var value = MuxConsole.Prompt($"New value for {entry.Name} [{entry.ValueHint}] (current: {entry.Get()})");
        if (string.IsNullOrWhiteSpace(value)) return Ok("No changes made.");

        try { return entry.Set(value.Trim()); }
        catch (System.Exception ex) { return Bad($"Failed to apply {entry.Name}: {ex.Message}"); }
    }

    // ---- /newagent: quick path + guided wizard -----------------------------------------

    private static (bool ok, string err) ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || name.Contains(' '))
            return (false, $"Invalid agent name '{name}'. Use a single word, file-system safe (no spaces).");
        return (true, "");
    }

    private static System.Text.Json.JsonSerializerOptions SwarmJsonOpts => new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static SwarmConfig LoadSwarmOrNew()
    {
        var path = PlatformContext.SwarmPath;
        if (System.IO.File.Exists(path))
            return System.Text.Json.JsonSerializer.Deserialize<SwarmConfig>(System.IO.File.ReadAllText(path), SwarmJsonOpts) ?? new SwarmConfig();
        return new SwarmConfig();
    }

    /// <summary>Non-interactive /newagent (e.g. "/newagent name desc") used when the caller does
    /// not run the wizard. Creates a minimal agent (no MCP servers) + starter prompt.</summary>
    private static Result CreateAgentQuick(string[] parts)
    {
        if (parts.Length < 2)
            return Bad("Usage: /newagent <name> [description]   (run /newagent for the guided wizard)");
        string name = parts[1].Trim();
        var (ok, err) = ValidateName(name);
        if (!ok) return Bad(err);
        string description = parts.Length > 2 ? string.Join(' ', parts[2..]).Trim() : $"{name} agent";
        return WriteAgent(name, description, new List<string>(), model: null, canDelegate: false, spawnHelper: null, useHelper: false);
    }

    /// <summary>Guided /newagent wizard: name -> description -> MCP servers -> model -> canDelegate
    /// -> prompt authoring (helper agent or starter template). Uses the blocking MuxConsole prompts
    /// (TUI-aware), mirroring the /onboard flow.</summary>
    private static Result RunNewAgentWizard(string[] parts, System.Action<string, string>? spawnHelper)
    {
        // Name (from args or prompt).
        string name = parts.Length >= 2 ? parts[1].Trim() : MuxConsole.Prompt("New agent name (single word)").Trim();
        var (ok, err) = ValidateName(name);
        if (!ok) return Bad(err);

        var swarm = LoadSwarmOrNew();
        if (swarm.Agents.Exists(a => string.Equals(a.Name, name, System.StringComparison.OrdinalIgnoreCase)))
            return Bad($"An agent named '{name}' already exists in Swarm.json. Pick another name or edit it directly.");

        // Description.
        string descDefault = parts.Length > 2 ? string.Join(' ', parts[2..]).Trim() : $"{name} agent";
        string description = MuxConsole.Prompt("One-line description of what this agent does", descDefault).Trim();
        if (string.IsNullOrWhiteSpace(description)) description = descDefault;

        // MCP servers (multi-select from the configured servers in Config.json).
        var available = (Cfg.McpServers?.Keys ?? Enumerable.Empty<string>()).Append(Extensions.AppTools.Server).Distinct()
            .OrderBy(s => s, System.StringComparer.OrdinalIgnoreCase).ToList();
        var chosenServers = new List<string>();
        if (available.Count > 0)
        {
            if (MuxConsole.Confirm($"Grant MCP tool servers to '{name}'? ({available.Count} available)", true))
                chosenServers = MuxConsole.MultiSelect("Select MCP servers (space to toggle, enter to confirm)", available);
        }
        else
        {
            MuxConsole.WriteMuted("No MCP servers configured in Config.json; the agent will start with no MCP tools.");
        }

        // Model (default = swarm default, or pick one used elsewhere in the swarm).
        string? model = null;
        var knownModels = swarm.Agents.Where(a => !string.IsNullOrWhiteSpace(a.Model)).Select(a => a.Model!)
            .Concat(new[] { swarm.SingleAgent?.Model, swarm.Orchestrator?.Model }.Where(m => !string.IsNullOrWhiteSpace(m))!)
            .Distinct(System.StringComparer.OrdinalIgnoreCase).ToList();
        var modelChoices = new List<string> { "(use swarm default)" };
        modelChoices.AddRange(knownModels!);
        modelChoices.Add("(enter a model id)");
        var modelPick = MuxConsole.Select("Model for this agent", modelChoices);
        if (modelPick == "(enter a model id)")
        {
            var m = MuxConsole.Prompt("Model id (e.g. claude-sonnet-4-6)").Trim();
            model = string.IsNullOrWhiteSpace(m) ? null : m;
        }
        else if (modelPick != "(use swarm default)")
        {
            model = modelPick;
        }

        // Delegation.
        bool canDelegate = MuxConsole.Confirm($"Allow '{name}' to delegate to other agents?", false);

        // Prompt authoring: helper agent vs starter template.
        bool useHelper = false;
        if (spawnHelper is not null)
        {
            var promptChoice = MuxConsole.Select("How should the agent's prompt be written?", new[]
            {
                "Spawn a helper agent to draft it (interactive, like /onboard)",
                "Drop a starter template I can edit later",
            });
            useHelper = promptChoice.StartsWith("Spawn");
        }

        return WriteAgent(name, description, chosenServers, model, canDelegate, spawnHelper, useHelper);
    }

    /// <summary>Persist a new agent to Swarm.json + write/seed its prompt file. When
    /// <paramref name="useHelper"/> is true and a spawn callback is provided, the prompt file is
    /// seeded with a brief stub and the helper is invoked to flesh it out interactively.</summary>
    private static Result WriteAgent(string name, string description, List<string> mcpServers,
        string? model, bool canDelegate, System.Action<string, string>? spawnHelper, bool useHelper)
    {
        try
        {
            var swarm = LoadSwarmOrNew();
            if (swarm.Agents.Exists(a => string.Equals(a.Name, name, System.StringComparison.OrdinalIgnoreCase)))
                return Bad($"An agent named '{name}' already exists in Swarm.json.");

            string promptRel = $"{name}.md";
            string promptDir = PlatformContext.PromptsDirectory;
            System.IO.Directory.CreateDirectory(promptDir);
            string promptAbs = System.IO.Path.Combine(promptDir, promptRel);
            if (!System.IO.File.Exists(promptAbs))
            {
                string starter = string.Join("\n", new[]
                {
                    $"# {name}", "",
                    $"You are **{name}**. {description}", "",
                    "## Responsibilities", "- Describe what this agent is responsible for.", "",
                    "## Approach", "- Tone, rigor, when to delegate or ask.", "",
                    "## Constraints", "- Any guardrails or boundaries.", "",
                });
                System.IO.File.WriteAllText(promptAbs, starter);
            }

            swarm.Agents.Add(new AgentConfig
            {
                Name = name,
                Description = description,
                PromptPath = promptRel,
                CanDelegate = canDelegate,
                Model = model,
                McpServers = mcpServers ?? new List<string>(),
            });
            System.IO.File.WriteAllText(PlatformContext.SwarmPath, System.Text.Json.JsonSerializer.Serialize(swarm, SwarmJsonOpts));

            // Verify the round-trip: reload the swarm and confirm the new agent resolves to the
            // prompt file we just wrote (catches a silent promptPath drift before the user launches).
            try
            {
                var check = LoadSwarmOrNew().Agents
                    .FirstOrDefault(a => string.Equals(a.Name, name, System.StringComparison.OrdinalIgnoreCase));
                if (check is null || string.IsNullOrWhiteSpace(check.PromptPath))
                    MuxConsole.WriteWarning($"[newagent] WARNING: '{name}' was saved without a promptPath - it would fall back to a default prompt. Check Swarm.json.");
                else
                {
                    var resolved = System.IO.Path.IsPathRooted(check.PromptPath)
                        ? check.PromptPath
                        : System.IO.Path.Combine(PlatformContext.PromptsDirectory, check.PromptPath);
                    if (!System.IO.File.Exists(resolved))
                        MuxConsole.WriteWarning($"[newagent] WARNING: promptPath '{check.PromptPath}' does not resolve to a file at {resolved}.");
                }
            }
            catch { /* verification is best-effort; the write above already succeeded */ }

            string serversNote = (mcpServers is { Count: > 0 })
                ? $"MCP: {string.Join(", ", mcpServers)}"
                : "MCP: none";
            string modelNote = model is null ? "model: swarm default" : $"model: {model}";

            // Optionally hand off to a helper agent to author the prompt interactively.
            if (useHelper && spawnHelper is not null)
            {
                MuxConsole.WriteInfo($"Spawning a helper to draft the prompt for '{name}'...");
                try { spawnHelper(name, description); }
                catch (System.Exception ex) { MuxConsole.WriteWarning($"Helper session failed ({ex.Message}); starter template kept."); }
            }

            return Ok(
                $"Created agent '{name}'.\n" +
                $"  Swarm.json entry added  ({serversNote}; {modelNote}; canDelegate={canDelegate})\n" +
                $"  Prompt: {promptAbs}\n" +
                $"Run /refresh to load it, then launch with /swap or --agent {name}.");
        }
        catch (System.Exception ex)
        {
            return Bad($"Failed to create agent: {ex.Message}");
        }
    }

    // ---- /createteam: guided team-creation wizard --------------------------------------

    private static (bool ok, string err) ValidateTeamName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || name.Contains(' '))
            return (false, $"Invalid team name '{name}'. Use a single word, file-system safe (no spaces).");
        return (true, "");
    }

    /// <summary>Guided /createteam wizard: name -> description -> lead -> members -> coordination
    /// -> maxParallel. Persists an additive entry to swarm.json teams[] (mirrors /newagent). The
    /// lead + members are picked from the agents already defined in swarm.json.</summary>
    private static Result RunCreateTeamWizard(string[] parts)
    {
        var swarm = LoadSwarmOrNew();

        // Roster of selectable agents (named agents + Orchestrator as a possible lead).
        var agentNames = swarm.Agents.Select(a => a.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(System.StringComparer.OrdinalIgnoreCase).ToList();
        if (agentNames.Count == 0)
            return Bad("No agents defined in swarm.json yet. Use /newagent first, then /createteam.");

        // Name (from args or prompt).
        string name = parts.Length >= 2 ? parts[1].Trim() : MuxConsole.Prompt("New team name (single word)").Trim();
        var (ok, err) = ValidateTeamName(name);
        if (!ok) return Bad(err);
        if (swarm.Teams.Exists(t => string.Equals(t.Name, name, System.StringComparison.OrdinalIgnoreCase)))
            return Bad($"A team named '{name}' already exists in swarm.json. Pick another name or edit it directly.");

        // Description.
        string descDefault = parts.Length > 2 ? string.Join(' ', parts[2..]).Trim() : $"{name} team";
        string description = MuxConsole.Prompt("One-line description of what this team does", descDefault).Trim();
        if (string.IsNullOrWhiteSpace(description)) description = descDefault;

        // Lead: an existing agent, or the Orchestrator.
        var leadChoices = new List<string> { "Orchestrator" };
        leadChoices.AddRange(agentNames.Where(n => !n.Equals("Orchestrator", System.StringComparison.OrdinalIgnoreCase)));
        string lead = MuxConsole.Select("Lead (coordinator) for this team", leadChoices);

        // Members: multi-select from the agents (excluding the lead).
        var memberPool = agentNames
            .Where(n => !n.Equals(lead, System.StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n, System.StringComparer.OrdinalIgnoreCase).ToList();
        var members = new List<string>();
        if (memberPool.Count > 0)
            members = MuxConsole.MultiSelect("Select team members (space to toggle, enter to confirm)", memberPool);
        else
            MuxConsole.WriteMuted("No other agents available as members; the team will run with just the lead.");

        // Coordination policy.
        string coordination = MuxConsole.Select("Coordination policy", new[]
        {
            "fanout    (independent concurrent tasks)",
            "taskboard (shared task graph: deps + claiming + Ctrl+T board)",
        }).StartsWith("taskboard") ? "taskboard" : "fanout";

        // Max parallel members (optional; blank = inherit /maxp).
        int? maxParallel = null;
        var mp = MuxConsole.Prompt("Max members running in parallel (blank = use /maxp default)", "").Trim();
        if (!string.IsNullOrWhiteSpace(mp) && int.TryParse(mp, out var mpVal) && mpVal > 0)
            maxParallel = mpVal;

        return WriteTeam(name, description, lead, members, coordination, maxParallel);
    }

    /// <summary>Persist a new team to swarm.json teams[] (additive). User runs /refresh, then
    /// launches it with /teams &lt;name&gt;.</summary>
    private static Result WriteTeam(string name, string description, string lead,
        List<string> members, string coordination, int? maxParallel)
    {
        try
        {
            var swarm = LoadSwarmOrNew();
            if (swarm.Teams.Exists(t => string.Equals(t.Name, name, System.StringComparison.OrdinalIgnoreCase)))
                return Bad($"A team named '{name}' already exists in swarm.json.");

            swarm.Teams.Add(new TeamConfig
            {
                Name = name,
                Description = description,
                Lead = lead,
                Members = members ?? new List<string>(),
                Coordination = coordination,
                MaxParallel = maxParallel,
            });
            SaveSwarm(swarm);

            string membersNote = (members is { Count: > 0 }) ? string.Join(", ", members) : "(none)";
            string mpNote = maxParallel is { } v ? $"maxParallel: {v}" : "maxParallel: /maxp default";
            return Ok(
                $"Created team '{name}'.\n" +
                $"  swarm.json teams[] entry added  (lead={lead}; coordination={coordination}; {mpNote})\n" +
                $"  members: {membersNote}\n" +
                $"Run /refresh to load it, then launch with /teams {name}.");
        }
        catch (System.Exception ex)
        {
            return Bad($"Failed to create team: {ex.Message}");
        }
    }

    // ---- /createhook + /hooks: interactive hook scaffolder ------------------------------

    /// <summary>Every event a hook can match, in the order the <c>/createhook</c> picker lists them.</summary>
    internal static readonly string[] HookEvents =
    {
        "user_input", "agent_turn_start", "tool_call", "tool_result", "tool_denied", "text_chunk",
        "thinking_chunk", "turn_end", "turn_complete", "delegation", "delegation_end", "task_complete",
        "session_start", "session_end", "runtime_ready", "command_executed", "compaction",
        "job_start", "job_end", "mcp_server_connected", "mcp_server_failed", "model_changed",
        "provider_changed", "effort_changed", "theme_changed", "extension_process_exited",
        "daemon_start", "daemon_stop", "daemon_trigger", "daemon_status", "daemon_bridge",
    };

    /// <summary>Per-language seed skeleton for a new hook script: documents the stdin-JSON contract
    /// and parses the event so the file is runnable even before a helper fleshes it out.</summary>
    private static string SeedHookScript(string ext, string id, string purpose)
    {
        string hdr = $"Mux-Swarm hook: {id}  |  Purpose: {purpose}";
        return ext switch
        {
            ".ps1" =>
                $"# {hdr}\r\n" +
                "# Mux writes ONE JSON line to STDIN per event (camelCase: event, agent, tool, text,\r\n" +
                "#   args, summary, goalId, timestamp). Exit 0 = ok.\r\n" +
                "$line = [Console]::In.ReadLine()\r\n" +
                "if (-not $line) { exit 0 }\r\n" +
                "$ev = $line | ConvertFrom-Json\r\n" +
                "switch ($ev.event) {\r\n" +
                "    default { } # TODO: act on $ev.agent / $ev.tool / $ev.summary ...\r\n" +
                "}\r\n",
            ".py" =>
                "#!/usr/bin/env python3\n" +
                $"# {hdr}\n" +
                "# Mux writes ONE JSON line to STDIN per event (camelCase: event, agent, tool, text,\n" +
                "#   args, summary, goalId, timestamp). Exit 0 = ok.\n" +
                "import sys, json\n" +
                "line = sys.stdin.readline()\n" +
                "if not line:\n" +
                "    sys.exit(0)\n" +
                "ev = json.loads(line)\n" +
                "# TODO: act on ev['event'], ev.get('agent'), ev.get('tool'), ev.get('summary') ...\n",
            ".js" =>
                $"// {hdr}\n" +
                "// Mux writes ONE JSON line to STDIN per event (camelCase: event, agent, tool, text,\n" +
                "//   args, summary, goalId, timestamp). Exit 0 = ok.\n" +
                "const data = require('fs').readFileSync(0, 'utf8').trim();\n" +
                "if (!data) process.exit(0);\n" +
                "const ev = JSON.parse(data.split('\\n')[0]);\n" +
                "// TODO: act on ev.event, ev.agent, ev.tool, ev.summary ...\n",
            _ =>
                "#!/usr/bin/env bash\n" +
                $"# {hdr}\n" +
                "# Mux writes ONE JSON line to STDIN per event (camelCase: event, agent, tool, text,\n" +
                "#   args, summary, goalId, timestamp). Exit 0 = ok.\n" +
                "read -r EVENT || exit 0\n" +
                "# Parse with jq, e.g.: EV=$(printf '%s' \"$EVENT\" | jq -r .event)\n" +
                "# TODO: act on the event here.\n",
        };
    }

    /// <summary>
    /// The agent's brief for writing a new hook script: the exact path, the choices the user already
    /// made (events, filters, mode, the command that runs it) and the DOCS.md section that defines the
    /// payload, so the brief cannot drift from the emitted events.
    /// </summary>
    internal static string HookBrief(string scriptPath, string purpose, HookConfig hook)
    {
        var lang = System.IO.Path.GetExtension(scriptPath).ToLowerInvariant() switch
        {
            ".ps1" => "PowerShell", ".py" => "Python", ".js" => "Node.js", _ => "bash",
        };
        var filters = (hook.When.Agent is { } a ? $"; only for agent '{a}'" : "") + (hook.When.Tool is { } t ? $"; only for tool '{t}'" : "");
        var mode = hook.Persistent ? "persistent (one long-lived process; loop over stdin, one JSON line per event)"
            : hook.Mode == HookMode.Blocking ? $"blocking (Mux waits up to {hook.TimeoutSeconds}s, then kills it; one JSON line on stdin, then EOF)"
            : "async (fire and forget; one JSON line on stdin, then EOF)";
        return $"""
            Write the Mux hook script "{hook.Id}" so that it: {purpose}

            - Script ({lang}): {scriptPath} (a runnable seed is there; overwrite it)
            - Already saved in {PlatformContext.SwarmPath} under hooks[]; do not edit that file:
              - fires on: {string.Join(", ", hook.When.Events)}{filters}
              - mode: {mode}
              - command: {hook.Command}
            - Read the '## Event Hooks' section of {System.IO.Path.Combine(PlatformContext.ContextDirectory, "DOCS.md")} in full
              FIRST (grep the heading, read to the next '## '): the payload fields, the table of every event and
              the fields it carries, and how output is handled. Handle only the events above, use only fields
              that table lists, and say so instead of guessing if something is not covered.
            - The hook runs with the user's permissions: read secrets from environment variables, never hardcode
              them; a missing field must not crash it; exit 0.
            - Test it by piping a sample JSON line for each event into the command before finishing. Ask the user
              only if the purpose is ambiguous. When done, tell them to run /refresh to activate it.
            """;
    }

    /// <summary>
    /// Guided /createhook entry point. Branches on the KIND of background integration being created:
    /// a lifecycle <b>hook</b> (shell out on an event), an <b>outbound webhook</b> (Mux POSTs a
    /// signed JSON envelope to an external URL on matching events -> swarm.json webhooks[]), or an
    /// <b>inbound webhook</b> (an external POST to /api/hook/{id} fires an agent goal -> a webhook
    /// daemon trigger in config.json). Each path persists additively. <paramref name="spawnScriptHelper"/>
    /// (when provided) drafts a new hook script for the hook path.
    /// </summary>
    public static Result RunCreateHookWizard(string[] parts, System.Action<string, string>? spawnScriptHelper)
    {
        // Optional inline id argument is passed through to whichever builder is chosen.
        string? idArg = parts.Length >= 2 ? parts[1].Trim() : null;

        var kind = MuxConsole.Select("What do you want to create?", new List<string>
        {
            "Hook - run a script/command when an internal event fires",
            "Outbound webhook - POST to an external URL on matching events (Mux -> world)",
            "Inbound webhook - let an external POST fire an agent goal (world -> Mux)",
        });

        if (kind.StartsWith("Outbound")) return RunOutboundWebhookWizard(idArg);
        if (kind.StartsWith("Inbound"))  return RunInboundWebhookWizard(idArg);
        return RunHookWizard(idArg, spawnScriptHelper);
    }

    /// <summary>
    /// Guided hook builder: choose/author a hook script (new via a helper agent, or point at an
    /// existing script/command), pick the trigger event(s) + optional agent/tool filter + mode, and
    /// persist an additive HookConfig to swarm.json hooks[].
    /// </summary>
    private static Result RunHookWizard(string? idArg, System.Action<string, string>? spawnScriptHelper)
    {
        var swarm = LoadSwarmOrNew();

        // Hook id.
        string id = !string.IsNullOrWhiteSpace(idArg) ? idArg!.Trim()
            : MuxConsole.Prompt("Hook id (single word, e.g. notify-on-complete)").Trim();
        if (string.IsNullOrWhiteSpace(id)) return Bad("A hook id is required.");
        if (id.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || id.Contains(' '))
            return Bad($"Invalid hook id '{id}'. Use a single file-system-safe word.");
        if (swarm.Hooks.Exists(h => string.Equals(h.Id, id, System.StringComparison.OrdinalIgnoreCase)))
            return Bad($"A hook with id '{id}' already exists in Swarm.json.");

        // Script source: write a new script (helper) | existing script/command. A new script is
        // drafted by an agent AFTER every choice below is made, so its brief carries them.
        string command;
        (string Path, string Purpose)? draft = null;
        var sourceChoices = new List<string>();
        if (spawnScriptHelper is not null) sourceChoices.Add("Write a NEW hook script (an agent drafts it)");
        sourceChoices.Add("Point at an EXISTING script or shell command");
        var source = sourceChoices.Count == 1 ? sourceChoices[0]
            : MuxConsole.Select("How should this hook run?", sourceChoices);

        if (source.StartsWith("Write a NEW") && spawnScriptHelper is not null)
        {
            string purpose = MuxConsole.Prompt("What should this hook DO when it fires?").Trim();

            // Let the user CHOOSE the script language (cross-platform) rather than host-forcing it.
            // The host's native shell is offered first as the default.
            var langChoices = PlatformContext.IsWindows
                ? new[] { "PowerShell (.ps1)", "Bash (.sh)", "Python (.py)", "Node.js (.js)" }
                : new[] { "Bash (.sh)", "Python (.py)", "Node.js (.js)", "PowerShell (.ps1)" };
            string langPick = MuxConsole.Select("Hook script language", langChoices);
            (string ext, string runner) = langPick switch
            {
                var s when s.StartsWith("PowerShell") => (".ps1", "powershell"),
                var s when s.StartsWith("Python")     => (".py", "python"),
                var s when s.StartsWith("Node")       => (".js", "node"),
                _                                      => (".sh", "bash"),
            };

            string hooksDir = System.IO.Path.Combine(PlatformContext.BaseDirectory, "Hooks");
            System.IO.Directory.CreateDirectory(hooksDir);
            string scriptPath = System.IO.Path.Combine(hooksDir, id + ext);
            if (!System.IO.File.Exists(scriptPath))
                System.IO.File.WriteAllText(scriptPath, SeedHookScript(ext, id, purpose));

            command = ext switch
            {
                ".ps1" => $"powershell -ExecutionPolicy Bypass -File \"{scriptPath}\"",
                ".py"  => $"python \"{scriptPath}\"",
                ".js"  => $"node \"{scriptPath}\"",
                _      => $"bash \"{scriptPath}\"",
            };

            draft = (scriptPath, purpose);
        }
        else
        {
            command = MuxConsole.Prompt("Full command or script path to run on trigger").Trim();
            if (string.IsNullOrWhiteSpace(command)) return Bad("A command/script is required.");
        }

        // Trigger event(s): pick one or more; the hook fires on any of them.
        var evChoices = new List<string>(HookEvents) { "(type a custom event name)" };
        var events = new List<string>();
        foreach (var pick in MuxConsole.MultiSelect("Fire on which event(s)? (space to toggle, enter to confirm)", evChoices))
        {
            var name = pick == "(type a custom event name)" ? MuxConsole.Prompt("Custom event name").Trim() : pick;
            if (!string.IsNullOrWhiteSpace(name) && !events.Contains(name)) events.Add(name);
        }
        if (events.Count == 0) return Bad("Pick at least one trigger event.");
        string ev = string.Join(", ", events);

        // Optional filters.
        string? agentFilter = null;
        if (MuxConsole.Confirm("Restrict to a specific agent?", false))
        {
            var a = MuxConsole.Prompt("Agent name (blank = any)").Trim();
            agentFilter = string.IsNullOrWhiteSpace(a) ? null : a;
        }
        string? toolFilter = null;
        if (events.Exists(e => e is "tool_call" or "tool_result") && MuxConsole.Confirm("Restrict to a specific tool?", false))
        {
            var tname = MuxConsole.Prompt("Tool name (blank = any)").Trim();
            toolFilter = string.IsNullOrWhiteSpace(tname) ? null : tname;
        }

        // Mode.
        bool blocking = MuxConsole.Confirm("Run BLOCKING (wait for the hook before continuing)?", false);
        int timeout = 30;
        if (blocking)
        {
            var ts = MuxConsole.Prompt("Blocking timeout seconds", "30").Trim();
            if (!int.TryParse(ts, out timeout) || timeout <= 0) timeout = 30;
        }

        try
        {
            var hook = new HookConfig
            {
                Id = id,
                Command = command,
                Mode = blocking ? HookMode.Blocking : HookMode.Async,
                TimeoutSeconds = timeout,
                When = new HookClause { Events = events, Agent = agentFilter, Tool = toolFilter },
            };
            swarm.Hooks.Add(hook);
            SaveSwarm(swarm);
            MuxSwarm.State.HookTrust.Accept(hook);
            if (draft is { } d && spawnScriptHelper is not null)
            {
                try { spawnScriptHelper(d.Path, HookBrief(d.Path, d.Purpose, hook)); }
                catch (System.Exception ex) { MuxConsole.WriteWarning($"Agent hand-off failed ({ex.Message}); seed script kept at {d.Path}."); }
            }
            return Ok(
                $"Created hook '{id}'.\n" +
                $"  event: {ev}{(agentFilter is not null ? $"  agent: {agentFilter}" : "")}{(toolFilter is not null ? $"  tool: {toolFilter}" : "")}\n" +
                $"  mode: {(blocking ? $"blocking ({timeout}s)" : "async")}\n" +
                $"  command: {command}\n" +
                (draft is not null && spawnScriptHelper is not null ? $"An agent session starts next to write {draft.Value.Path}.\n" : "") +
                "Run /refresh (or restart) to activate it. Toggle hooks with /hooks on|off.");
        }
        catch (System.Exception ex)
        {
            return Bad($"Failed to create hook: {ex.Message}");
        }
    }

    // ---- webhook events (outbound allowlist choices) ---------------------------------------
    // Coarse, useful outbound events first (one POST per occurrence), then finer ones. These are the
    // EmitJson stream types the outbound sink filters on; the hook lifecycle names (turn_end,
    // text_chunk, thinking_chunk) are also accepted at runtime via WebhookSink's alias map, but the
    // picker offers the canonical stream names to keep the mental model of "one webhook per event".
    private static readonly string[] WebhookEvents =
    {
        "task_complete", "error", "hook_fired", "agent_turn_end", "agent_turn_start",
        "delegation", "tool_call", "tool_result", "warning", "success", "stream",
    };

    /// <summary>
    /// Guided OUTBOUND webhook builder: Mux POSTs a JSON envelope to an external URL whenever a
    /// matching event fires. Persists an additive entry to swarm.json webhooks[]. Signing (HMAC
    /// X-Hub-Signature-256) is optional; static headers optional.
    /// </summary>
    private static Result RunOutboundWebhookWizard(string? idArg)
    {
        var swarm = LoadSwarmOrNew();

        string url = MuxConsole.Prompt("Target URL to POST to (e.g. a Slack/Discord/webhook.site URL)").Trim();
        if (string.IsNullOrWhiteSpace(url) ||
            !(url.StartsWith("http://", System.StringComparison.OrdinalIgnoreCase) ||
              url.StartsWith("https://", System.StringComparison.OrdinalIgnoreCase)))
            return Bad("A valid http(s) URL is required.");

        // Event allowlist (multi-select). "*" subscribes to everything.
        var evChoices = new List<string>(WebhookEvents) { "* (ALL events - high volume)" };
        var picked = MuxConsole.MultiSelect("Fire this webhook on which events?", evChoices);
        var events = new List<string>();
        foreach (var p in picked)
            events.Add(p.StartsWith("* ") ? "*" : p);
        if (events.Count == 0) return Bad("Pick at least one event (or * for all).");

        // Optional HMAC secret so the receiver can verify the POST came from Mux.
        string? secret = null;
        if (MuxConsole.Confirm("Sign requests with an HMAC secret (X-Hub-Signature-256)?", false))
        {
            var s = MuxConsole.Prompt("Shared secret (the receiver verifies with the same value)").Trim();
            secret = string.IsNullOrWhiteSpace(s) ? null : s;
        }

        // Optional static headers.
        Dictionary<string, string>? headers = null;
        if (MuxConsole.Confirm("Add a static header (e.g. an auth token)?", false))
        {
            headers = new Dictionary<string, string>();
            while (true)
            {
                var hk = MuxConsole.Prompt("Header name (blank to finish)").Trim();
                if (string.IsNullOrWhiteSpace(hk)) break;
                var hv = MuxConsole.Prompt($"Value for {hk}").Trim();
                headers[hk] = hv;
                if (!MuxConsole.Confirm("Add another header?", false)) break;
            }
            if (headers.Count == 0) headers = null;
        }

        try
        {
            swarm.Webhooks.Add(new WebhookConfig
            {
                Url = url,
                Events = events,
                Secret = secret,
                Headers = headers,
            });
            SaveSwarm(swarm);
            return Ok(
                $"Created outbound webhook -> {url}\n" +
                $"  events: {string.Join(", ", events)}\n" +
                $"  signed: {(secret is not null ? "yes (HMAC)" : "no")}" +
                $"{(headers is not null ? $"  headers: {headers.Count}" : "")}\n" +
                "Restart (or /refresh) to arm it. It stays inert until Mux is running with events flowing.");
        }
        catch (System.Exception ex)
        {
            return Bad($"Failed to create outbound webhook: {ex.Message}");
        }
    }

    /// <summary>
    /// Guided INBOUND webhook builder: an external HTTP POST to <c>/api/hook/{id}</c> fires an agent
    /// goal, with the request body available as <c>{payload}</c>. Persists an additive <c>webhook</c>
    /// daemon trigger to config.json. Requires serve mode + the daemon to be running to receive.
    /// </summary>
    private static Result RunInboundWebhookWizard(string? idArg)
    {
        MuxSwarm.State.DaemonHost.Sync();

        string id = !string.IsNullOrWhiteSpace(idArg) ? idArg!.Trim()
            : MuxConsole.Prompt("Webhook id (becomes the route /api/hook/<id>, single word)").Trim();
        if (string.IsNullOrWhiteSpace(id)) return Bad("A webhook id is required.");
        if (id.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || id.Contains(' '))
            return Bad($"Invalid id '{id}'. Use a single file-system-safe word.");
        if (MuxSwarm.State.DaemonHost.Find(id) is not null)
            return Bad($"A daemon trigger with id '{id}' already exists in config.json.");

        string goal = MuxConsole.Prompt("Goal to run when it fires (use {payload} for the POST body)",
            "Handle webhook: {payload}").Trim();
        if (string.IsNullOrWhiteSpace(goal)) goal = "Handle webhook: {payload}";

        // Mode + optional agent.
        string mode = MuxConsole.Select("Run mode", new List<string> { "agent", "swarm", "pswarm" });
        string? agent = null;
        if (mode == "agent")
        {
            var a = MuxConsole.Prompt("Agent name (blank = default single agent)").Trim();
            agent = string.IsNullOrWhiteSpace(a) ? null : a;
        }

        // HMAC secret (strongly recommended for anything internet-facing).
        string? secret = null;
        if (MuxConsole.Confirm("Require an HMAC signature (X-Hub-Signature-256)? Recommended for public URLs.", true))
        {
            var s = MuxConsole.Prompt("Shared secret (paste the same value into the sender, e.g. GitHub)").Trim();
            secret = string.IsNullOrWhiteSpace(s) ? null : s;
            if (secret is null)
                MuxConsole.WriteWarning("No secret set - the endpoint will be open unless serve auth is enabled.");
        }

        // Default mirrors DaemonTrigger.PayloadLimit (characters, not bytes).
        int defaultLimit = new DaemonTrigger().PayloadLimit;
        var pl = MuxConsole.Prompt("Max payload characters forwarded into the goal", defaultLimit.ToString()).Trim();
        if (!int.TryParse(pl, out int payloadLimit) || payloadLimit <= 0) payloadLimit = defaultLimit;

        try
        {
            if (MuxSwarm.State.DaemonHost.Save(new DaemonTrigger
            {
                Id = id,
                Type = "webhook",
                Goal = goal,
                Mode = mode,
                Agent = agent,
                Secret = secret,
                PayloadLimit = payloadLimit,
            }) is { } error) return Bad($"Failed to create inbound webhook: {error}");
            return Ok(
                $"Created inbound webhook trigger '{id}'.\n" +
                $"  route:  POST /api/hook/{id}\n" +
                $"  goal:   {goal}\n" +
                $"  mode:   {mode}{(agent is not null ? $" ({agent})" : "")}\n" +
                $"  signed: {(secret is not null ? "yes (HMAC required)" : "no - open unless serve auth is on")}\n" +
                "Needs the daemon + serve running to receive. Start with: /daemon on  (and --serve). " +
                "Register the SAME secret in the sender (e.g. GitHub webhook settings).");
        }
        catch (System.Exception ex)
        {
            return Bad($"Failed to create inbound webhook: {ex.Message}");
        }
    }

    private static void SaveSwarm(SwarmConfig swarm) =>
        System.IO.File.WriteAllText(PlatformContext.SwarmPath, System.Text.Json.JsonSerializer.Serialize(swarm, SwarmJsonOpts));

    /// <summary>Pick an agent from swarm.Agents interactively; returns its index or -1 on cancel.</summary>
    private static int PickAgent(SwarmConfig swarm, string verb)
    {
        if (swarm.Agents.Count == 0) return -2; // sentinel: none exist
        var labels = swarm.Agents
            .Select(a => $"{a.Name}  ({a.Model ?? "swarm default"}; canDelegate={a.CanDelegate}; MCP={(a.McpServers.Count)})")
            .ToList();
        labels.Add("(cancel)");
        var chosen = MuxConsole.Select($"Select an agent to {verb}", labels);
        if (chosen.StartsWith("(cancel)")) return -1;
        int idx = labels.IndexOf(chosen);
        return (idx < 0 || idx >= swarm.Agents.Count) ? -1 : idx;
    }

    /// <summary>/editagent: pick an agent, then edit description / model / canDelegate / MCP servers.
    /// The prompt file is left to the user (path is shown). Saves swarm.json; user runs /refresh.</summary>
    private static Result RunEditAgentWizard(string[] parts)
    {
        var swarm = LoadSwarmOrNew();
        int idx;
        if (parts.Length >= 2)
        {
            idx = swarm.Agents.FindIndex(a => string.Equals(a.Name, parts[1].Trim(), System.StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return Bad($"No agent named '{parts[1].Trim()}' in Swarm.json.");
        }
        else
        {
            idx = PickAgent(swarm, "edit");
        }
        if (idx == -2) return Bad("No agents defined in Swarm.json yet. Use /newagent first.");
        if (idx < 0) return Ok("No changes made.");

        var agent = swarm.Agents[idx];
        var field = MuxConsole.Select($"Edit '{agent.Name}' - which field?", new[]
        {
            "description", "model", "canDelegate", "mcpServers", "(cancel)"
        });

        switch (field)
        {
            case "description":
            {
                var v = MuxConsole.Prompt("New description", agent.Description).Trim();
                if (string.IsNullOrWhiteSpace(v)) return Ok("No changes made.");
                agent.Description = v;
                break;
            }
            case "model":
            {
                var knownModels = swarm.Agents.Where(a => !string.IsNullOrWhiteSpace(a.Model)).Select(a => a.Model!)
                    .Concat(new[] { swarm.SingleAgent?.Model, swarm.Orchestrator?.Model }.Where(m => !string.IsNullOrWhiteSpace(m))!)
                    .Distinct(System.StringComparer.OrdinalIgnoreCase).ToList();
                var choices = new List<string> { "(use swarm default)" };
                choices.AddRange(knownModels!);
                choices.Add("(enter a model id)");
                choices.Add("(cancel)");
                var pick = MuxConsole.Select($"Model for '{agent.Name}' (current: {agent.Model ?? "swarm default"})", choices);
                if (pick.StartsWith("(cancel)")) return Ok("No changes made.");
                if (pick == "(enter a model id)")
                {
                    var m = MuxConsole.Prompt("Model id").Trim();
                    agent.Model = string.IsNullOrWhiteSpace(m) ? null : m;
                }
                else agent.Model = pick == "(use swarm default)" ? null : pick;
                break;
            }
            case "canDelegate":
            {
                agent.CanDelegate = MuxConsole.Confirm($"Allow '{agent.Name}' to delegate to other agents?", agent.CanDelegate);
                break;
            }
            case "mcpServers":
            {
                var available = (Cfg.McpServers?.Keys ?? Enumerable.Empty<string>()).Append(Extensions.AppTools.Server).Distinct()
                    .OrderBy(s => s, System.StringComparer.OrdinalIgnoreCase).ToList();
                if (available.Count == 0) return Bad("No MCP servers configured in Config.json.");
                var picked = MuxConsole.MultiSelect(
                    $"MCP servers for '{agent.Name}' (currently: {(agent.McpServers.Count > 0 ? string.Join(", ", agent.McpServers.Select(s => Extensions.AppTools.IsServer(s) ? Extensions.AppTools.Server : s)) : "none")})",
                    available);
                agent.McpServers = picked;
                break;
            }
            default:
                return Ok("No changes made.");
        }

        SaveSwarm(swarm);
        return Ok($"Updated agent '{agent.Name}'. Run /refresh to apply.");
    }

    /// <summary>/delagent: pick an agent, confirm, remove it from swarm.json. Optionally also delete
    /// its prompt file. Saves swarm.json; user runs /refresh.</summary>
    private static Result RunDeleteAgentWizard(string[] parts)
    {
        var swarm = LoadSwarmOrNew();
        int idx;
        if (parts.Length >= 2)
        {
            idx = swarm.Agents.FindIndex(a => string.Equals(a.Name, parts[1].Trim(), System.StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return Bad($"No agent named '{parts[1].Trim()}' in Swarm.json.");
        }
        else
        {
            idx = PickAgent(swarm, "remove");
        }
        if (idx == -2) return Bad("No agents defined in Swarm.json.");
        if (idx < 0) return Ok("No changes made.");

        var agent = swarm.Agents[idx];
        if (!MuxConsole.Confirm($"Remove agent '{agent.Name}' from Swarm.json? This cannot be undone.", false))
            return Ok("No changes made.");

        string? promptRel = agent.PromptPath;
        swarm.Agents.RemoveAt(idx);
        SaveSwarm(swarm);

        // Offer to also delete the prompt file (only if it lives under Prompts/Agents).
        if (!string.IsNullOrWhiteSpace(promptRel))
        {
            try
            {
                var promptAbs = System.IO.Path.IsPathRooted(promptRel)
                    ? promptRel
                    : System.IO.Path.Combine(PlatformContext.PromptsDirectory, promptRel);
                if (System.IO.File.Exists(promptAbs)
                    && MuxConsole.Confirm($"Also delete its prompt file ({System.IO.Path.GetFileName(promptAbs)})?", false))
                {
                    System.IO.File.Delete(promptAbs);
                }
            }
            catch (System.Exception ex) { MuxConsole.WriteWarning($"Could not delete prompt file: {ex.Message}"); }
        }

        return Ok($"Removed agent '{agent.Name}'. Run /refresh to apply.");
    }

    // ---- /config ----------------------------------------------------------------------

    private static string ShowConfig()
    {
        var keys = AllKeys();
        int keyW = keys.Max(k => k.Name.Length);
        int valW = keys.Max(k => System.Math.Min(k.Get().Length, 40));
        var sb = new System.Text.StringBuilder();
        sb.Append("Current configuration (every key is settable with /set):");
        foreach (var k in keys)
        {
            sb.Append('\n');
            sb.Append("  ").Append(k.Name.PadRight(keyW))
              .Append("  ").Append(k.Get().PadRight(valW))
              .Append("   [").Append(k.ValueHint).Append(']');
        }
        sb.Append("\n\nEdit: /set <key> <value>   |   /set (no args) for an interactive picker");
        return sb.ToString();
    }
}
