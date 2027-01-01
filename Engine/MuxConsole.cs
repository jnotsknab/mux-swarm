using System.Text;
using System.Text.Json;
using MuxSwarm.Engine.Memory;
using MuxSwarm.Engine.Tui;
using MuxSwarm.State;
using Spectre.Console;

namespace MuxSwarm.Engine;

/// <summary>
/// Centralized console output for the entire MUX-SWARM application.
/// Interactive mode: Spectre.Console rich rendering (panels, rules, tables, colors).
/// Stdio mode:       NDJSON (newline-delimited JSON) for machine parsing and pipeline integration.
///
/// Every file in the project should use MuxConsole instead of Console.Write/WriteLine.
/// </summary>
public static partial class MuxConsole
{
    /// <summary>
    /// When true, all output is NDJSON (one JSON object per line) suitable for piping / parsing.
    /// Set this from App.ParseArgs() when --stdio is present.
    /// </summary>
    public static bool StdioMode { get; set; } = false;

    /// <summary>
    /// True while an ACP (--acp) adapter session owns stdout. ACP and stdio are mutually
    /// exclusive transports: when AcpActive is set, structured events are routed to
    /// <see cref="AcpSink"/> instead of being written as NDJSON to stdout (which is reserved
    /// for ACP JSON-RPC). Off the --acp path this is always false and every emit path is
    /// byte-identical to before.
    /// </summary>
    public static bool AcpActive { get; set; } = false;

    /// <summary>
    /// Optional sink that receives structured events (type + fields) INSTEAD of the NDJSON
    /// stdout writer while an ACP session is active. The ACP adapter installs this to
    /// translate Mux events into ACP session/update notifications. Null off --acp.
    /// </summary>
    public static Action<string, IReadOnlyDictionary<string, object?>>? AcpSink { get; set; }

    /// <summary>
    /// Interactive render layer (v0.11.0). This is orthogonal to <see cref="StdioMode"/>:
    /// stdio/serve always emits NDJSON and short-circuits BEFORE any render-mode branch,
    /// so the machine/web contract is byte-identical regardless of this value.
    /// <list type="bullet">
    /// <item><see cref="Engine.RenderMode.Stdio"/> - reported when <see cref="StdioMode"/> is on.</item>
    /// <item><see cref="Engine.RenderMode.Tui"/> - full-screen live renderer (interactive default on a capable TTY).</item>
    /// <item><see cref="Engine.RenderMode.Classic"/> - pre-v0.11.0 line-by-line renderer (opt-out / non-capable fallback).</item>
    /// </list>
    /// </summary>
    public static RenderMode RenderMode
    {
        get
        {
            // stdio/serve is sacrosanct and takes absolute precedence.
            if (StdioMode) return RenderMode.Stdio;
            return _interactiveRenderMode;
        }
    }

    private static RenderMode _interactiveRenderMode = RenderMode.Classic;

    /// <summary>
    /// True when the active interactive renderer is the live full-screen TUI.
    /// Always false in stdio/serve mode. Render helpers use this to decide whether to
    /// route through the live layout; until the TUI layout lands it renders identically
    /// to classic, so flipping the default is behaviorally safe.
    /// </summary>
    public static bool IsTui => !StdioMode && _interactiveRenderMode == RenderMode.Tui;

    /// <summary>
    /// Resolve the interactive render mode from an explicit preference plus terminal
    /// capability. Call once at startup (after args/config are parsed) on the interactive
    /// path. No effect on the stdio/serve contract — <see cref="RenderMode"/> still reports
    /// <see cref="Engine.RenderMode.Stdio"/> whenever <see cref="StdioMode"/> is set.
    /// </summary>
    /// <param name="preference">"auto" (capability-aware), "tui" (force), or "classic" (force). Null/empty = "auto".</param>
    public static void ResolveRenderMode(string? preference)
    {
        var pref = (preference ?? "auto").Trim().ToLowerInvariant();
        _interactiveRenderMode = pref switch
        {
            "classic" => RenderMode.Classic,
            "tui"     => RenderMode.Tui,
            // "auto" and anything unrecognized: capability-aware default.
            _ => IsTuiCapableTerminal() ? RenderMode.Tui : RenderMode.Classic
        };
    }

    /// <summary>
    /// Force the classic line renderer (e.g. the <c>/classic</c> toggle or <c>--classic</c> flag).
    /// </summary>
    public static void SetClassicRenderMode() => _interactiveRenderMode = RenderMode.Classic;

    /// <summary>
    /// Force the live TUI renderer (e.g. a <c>/tui</c> toggle or <c>--tui</c> flag). Falls back to
    /// classic automatically on a non-capable terminal so a broken TUI is never shown.
    /// </summary>
    public static void SetTuiRenderMode()
        => _interactiveRenderMode = IsTuiCapableTerminal() ? RenderMode.Tui : RenderMode.Classic;

    /// <summary>
    /// Heuristic terminal-capability probe driving the capability-aware default. A terminal
    /// is considered TUI-capable when stdout is an interactive console (not redirected/piped),
    /// not a dumb terminal, and not a known non-interactive CI environment.
    /// </summary>
    public static bool IsTuiCapableTerminal()
    {
        try
        {
            // Redirected/piped stdout or stdin => no live full-screen layout.
            if (Console.IsOutputRedirected || Console.IsInputRedirected) return false;

            // Dumb terminals can't render ANSI/alt-screen.
            var term = Environment.GetEnvironmentVariable("TERM");
            if (string.Equals(term, "dumb", StringComparison.OrdinalIgnoreCase)) return false;

            // Common CI signal: default to the safe line renderer in automation.
            if (string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
                return false;

            // Spectre's own capability check (ANSI support, interactivity).
            if (!AnsiConsole.Profile.Capabilities.Ansi) return false;

            return true;
        }
        catch
        {
            // Any probe failure => safest choice is the classic line renderer.
            return false;
        }
    }

    /// <summary>
    /// Shared lock to prevent the thinking indicator's \r-based rendering
    /// from interleaving with streamed text output, which causes garbled lines.
    /// </summary>
    internal static readonly object ConsoleLock = new();


    /// <summary>
    /// Gets or sets the text reader used for console input.
    /// Defaults to <see cref="Console.In"/>. Set this property to redirect input from a different source
    /// such as a <see cref="StringReader"/> for testing or automated scenarios.
    /// </summary>
    public static TextReader InputOverride { get; set; } = Console.In;

    private static ThinkingIndicator? _activeIndicator;
    public static string? MultiLineDelimiter { get; set; }
    public static bool UsingDelimiter { get; set; }
    private static bool _isStreaming;
    public static string? MascotPath { get; set; }

    private static readonly JsonSerializerOptions _jsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    // Serve/stdio origin tag for the NDJSON stream. Independent of the TUI-bound SubAgentCapture
    // (which no-ops under StdioMode), this AsyncLocal flows into orchestrator child tasks so every
    // frame a daemon-fired goal emits -- stream, tool_call, success/error -- carries an origin+lane
    // tag. The web app routes origin=="daemon" frames to a dedicated Node-Graph lane instead of the
    // main viewport. Additive: absent tag => byte-identical legacy frames, unknown-field-ignored by
    // older clients.
    private readonly struct ServeOrigin
    {
        public readonly string Origin;
        public readonly string Lane;
        public ServeOrigin(string origin, string lane) { Origin = origin; Lane = lane; }
    }
    private static readonly AsyncLocal<ServeOrigin?> _serveOrigin = new();

    /// <summary>True on the async flow of a daemon job. It runs beside the user's session, so it leaves the session's
    /// footer and status (effort, model, session id, counters) alone.</summary>
    internal static bool BackgroundRun => _serveOrigin.Value is { Origin: "daemon" };

    /// <summary>Tag every EmitJson frame on the calling async flow (and its child tasks) with an
    /// origin + lane for the serve/stdio NDJSON stream. Returns a scope that clears the tag on
    /// dispose. Used by the daemon runner so background goal output can be routed out of the main
    /// viewport client-side.</summary>
    public static IDisposable BeginServeOrigin(string origin, string lane)
    {
        var prev = _serveOrigin.Value;
        _serveOrigin.Value = new ServeOrigin(origin, lane);
        return new ServeOriginScope(prev);
    }
    private sealed class ServeOriginScope : IDisposable
    {
        private readonly ServeOrigin? _prev;
        private bool _done;
        public ServeOriginScope(ServeOrigin? prev) { _prev = prev; }
        public void Dispose() { if (_done) return; _done = true; _serveOrigin.Value = _prev; }
    }

    private static void EmitJson(string type, object? data = null)
    {
        // Outbound webhook fan-out taps the emit chokepoint so every structured event can reach an
        // external sink independent of the console transport (serve/stdio/acp/tui). No-op + zero
        // allocation when no outbound sinks are configured (WebhookSink.IsActive == false).
        if (WebhookSink.IsActive)
        {
            IReadOnlyDictionary<string, object?>? whFields =
                data as Dictionary<string, object?>
                ?? (data is not null ? new Dictionary<string, object?> { ["message"] = data } : null);
            WebhookSink.Notify(type, whFields);
        }

        // ACP transport owns stdout (pure JSON-RPC), so structured events are diverted to the
        // ACP sink instead of being written as an NDJSON line. The 'type' field is implicit in
        // the (type, fields) pair handed to the sink; only the extra fields are forwarded.
        if (AcpSink is { } sink)
        {
            var fields = new Dictionary<string, object?>();
            if (data is Dictionary<string, object?> sdict)
            {
                foreach (var kvp in sdict)
                    fields[kvp.Key] = kvp.Value;
            }
            else if (data is not null)
            {
                fields["message"] = data;
            }
            if (_serveOrigin.Value is { } so0)
            {
                fields["origin"] = so0.Origin;
                fields["lane"] = so0.Lane;
            }
            sink(type, fields);
            return;
        }

        // ACP transport is active but its sink is not yet installed (startup events before
        // AcpServer.RunAsync wires it up). stdout is reserved for ACP JSON-RPC, so these
        // pre-session NDJSON frames are dropped rather than written.
        if (AcpActive)
            return;

        var payload = new Dictionary<string, object?> { ["type"] = type };
        if (data is Dictionary<string, object?> dict)
        {
            foreach (var kvp in dict)
                payload[kvp.Key] = kvp.Value;
        }
        else if (data is not null)
        {
            payload["message"] = data;
        }

        if (_serveOrigin.Value is { } so1)
        {
            payload["origin"] = so1.Origin;
            payload["lane"] = so1.Lane;
        }
        // Which sub-agent run a frame belongs to: names are used again, and some frames carry none.
        if (HookWorker.Caller().FlowId is { } run) payload.TryAdd("run", run);
        Console.WriteLine(JsonSerializer.Serialize(payload, _jsonOpts));
    }

    private static Dictionary<string, object?> D(params (string Key, object? Value)[] pairs)
    {
        var dict = new Dictionary<string, object?>();
        foreach (var (key, value) in pairs)
            dict[key] = value;
        return dict;
    }

    public static string PromptColor => Theme.Active.Prompt;

    // Color roles now resolve from the ACTIVE theme (see Theme.cs) rather than hardcoded consts, so
    // /theme + the setup theme step recolor all chrome live. The default theme reproduces the exact
    // pre-theme palette, so unset/default is byte-identical to prior behaviour.
    private static class C
    {
        public static string Step => Theme.Active.Step;
        public static string Success => Theme.Active.Success;
        public static string Warning => Theme.Active.Warning;
        public static string Error => Theme.Active.Error;
        public static string Info => Theme.Active.Info;
        public static string Muted => Theme.Active.Muted;
        public static string Accent => Theme.Active.Accent;
        public static string Prompt => Theme.Active.Prompt;
        public static string Banner => Theme.Active.Banner;
        public static string Agent => Theme.Active.Agent;
    }

    private static void WithConsole(Action write, bool clearIndicator = true)
    {
        lock (ConsoleLock)
        {
            if (clearIndicator && !_isStreaming && _activeIndicator is not null)
                StopActiveIndicator_NoLock();

            write();
        }
    }

    private static void StopActiveIndicator_NoLock()
    {
        if (_activeIndicator is null) return;

        var ind = _activeIndicator;
        _activeIndicator = null;

        try
        {
            if (ind.HasRendered)
                ind.ClearNow_NoLock();
        }
        catch { /* ignore */ }

        ind.CancelNoWait();
    }

    /// <summary>
    /// Whether the line <see cref="ReadInput"/> returned last was entered on this computer (terminal, stdin or a script
    /// started there), not through the web server. Only such a line may run as a <c>!</c> shell command.
    /// </summary>
    internal static bool InputIsLocal { get; private set; }

    /// <summary>What a web page or chat bridge is told instead of running its <c>!</c> line.</summary>
    internal const string ShellRefused = "Commands starting with ! only run in the terminal, so this was not run or sent. Ask the agent to run it instead.";

    /// <summary>
    /// The next line for the idle prompt (menu or session). While serving, everything but the terminal itself counts as
    /// the web: the page, threads, bridges, extension lines and the steps of a workflow. A <c>!</c> line from there is
    /// refused here for every mode. Answers to questions do not come through here.
    /// </summary>
    public static string? ReadInput(CancellationToken ct = default)
    {
        while (true)
        {
            bool local = !ServeMode.IsServing || InputOverride == Console.In;
            var line = ReadInputLine(ct);
            // A script that ran out hands over to the web page while serving (else to the keyboard).
            InputIsLocal = local;
            if (local || line is null || !SingleAgentOrchestrator.IsShellEscape(line.Trim())) return line;
            WriteError(ShellRefused);
            WriteInline($"[{PromptColor}]> [/]", "> ");   // tells the clients that the prompt is free again
        }
    }

    private static string? ReadInputLine(CancellationToken ct)
    {
        // Live-region TUI owns the input box (pinned at the bottom). Only for real keyboard
        // input without a multi-line delimiter; stdio/serve and workflow input are unaffected.
        if (TuiActive && InputOverride == Console.In && !(UsingDelimiter && MultiLineDelimiter is not null))
        {
            return TuiReadLine();
        }

        // --serve idle read: extension lines (prompt/submit, command/run) are taken only here, never by
        // a Confirm/Prompt/Select/ask_user answer, which read InputOverride directly.
        if (ServeMode.IsServing && ServeMode.OwnsInput) return ServeMode.ReadIdleLine();

        if (InputOverride != Console.In)
        {
            var line = InputOverride.ReadLine();
            if (line == null)
            {
                //exhausted workflow return to keyboard input (or to the web page, which has no keyboard)
                if (ServeMode.IsServing) { ServeMode.TakeInput(); return ServeMode.ReadIdleLine(); }
                InputOverride = Console.In;
                return Console.ReadLine();
            }
            // Not typed: the startup input box (drawn before the first keyboard read) must not stay up while the
            // agent works on this line (e.g. /setup's seeded onboarding goal).
            if (ViaDriver) lock (ConsoleLock) _driver!.ReleaseInputBox();
            return line;
        }

        if (UsingDelimiter && MultiLineDelimiter is not null)
        {
            var sb = new StringBuilder();
            while (true)
            {
                var line = StdinCancelMonitor.Instance?.ReadLine(ct) ?? Console.ReadLine();
                if (line is null || line.Trim() == MultiLineDelimiter) break;
                sb.AppendLine(line);
            }
            return sb.ToString().Trim();
        }

        return StdinCancelMonitor.Instance?.ReadLine(ct) ?? Console.ReadLine();
    }

    public static string AskText(string question, string? defaultValue)
    {
        string response = Prompt(question, defaultValue);
        return string.IsNullOrWhiteSpace(response)
            ? "User provided no input."
            : $"User response: {response}";
    }

    public static string AskSelect(string question, string? options)
    {
        var choices = ParseOptions(options);
        if (choices.Count == 0)
            return "Error: 'select' type requires at least one option in the options parameter.";

        var c = MuxConsole.SelectChoice(question, choices);
        if (c.Cancelled) return "User cancelled the prompt without choosing (no option selected).";
        if (c.Custom) return $"User entered a custom response (outside the offered options): {c.Value}";
        return $"User selected: {c.Value}";
    }

    public static string AskMultiSelect(string question, string? options)
    {
        var choices = ParseOptions(options);
        if (choices.Count == 0)
            return "Error: 'multi_select' type requires at least one option in the options parameter.";

        var c = MuxConsole.MultiSelectChoice(question, choices);
        if (c.Cancelled) return "User cancelled the prompt without choosing (no option selected).";
        if (c.Custom && c.AlsoSelected is { Length: > 0 } also)
            return $"User selected: {also}; and entered a custom response (outside the offered options): {c.Value}";
        if (c.Custom) return $"User entered a custom response (outside the offered options): {c.Value}";
        return $"User selected: {c.Value}";
    }

    // ── M-F: bailout-aware interactive prompts ───────────────────────────────────
    // The base Confirm/Select/MultiSelect lock the user into the offered set. These *Choice
    // variants add two affordances so the user is never trapped: "enter custom" (type a free-text
    // value outside the option set) and "cancel" (back out entirely, returning a Cancelled result
    // the caller handles gracefully — no wasted extra model turn). The base methods are unchanged,
    // so every existing caller keeps its current behaviour; only callers that opt into the *Choice
    // variants (and the ask_user tool) gain the bailout. NOTE: Spectre's blocking selection prompt
    // does not expose a raw Esc key hook, so cancellation is delivered via an explicit "cancel"
    // affordance (labelled with Esc for discoverability) rather than a literal key intercept.
    public const string CustomAffordanceLabel = "\u270e enter custom\u2026";
    public const string CancelAffordanceLabel = "\u2717 cancel (Esc)";

    /// <summary>Outcome of a bailout-aware prompt. Exactly one of Cancelled / Custom is true, or
    /// both false for a normal in-set selection. <see cref="Value"/> holds the chosen option, the
    /// typed free text (Custom), or empty (Cancelled).</summary>
    public readonly record struct PromptChoice(bool Cancelled, bool Custom, string Value)
    {
        /// <summary>Multi-select only: the options checked alongside "enter custom" (joined by ", "), else null.</summary>
        public string? AlsoSelected { get; init; }

        public static PromptChoice Cancel() => new(true, false, string.Empty);
        public static PromptChoice CustomText(string v) => new(false, true, v);
        public static PromptChoice Picked(string v) => new(false, false, v);

        /// <summary>Custom text plus the options checked with it (none checked = plain custom text).</summary>
        public static PromptChoice CustomWith(string v, IEnumerable<string> alsoSelected)
        {
            var also = string.Join(", ", alsoSelected);
            return new(false, true, v) { AlsoSelected = also.Length > 0 ? also : null };
        }
    }

    // Shared resolver for the scripted (StdioMode / InputOverride) path: a leading '=' means a
    // typed custom value (rest of line); "cancel"/"esc"/empty means cancel; a 1-based index picks
    // a choice; an out-of-range index equal to count+1 maps to the custom affordance (then cancel
    // if no follow-up text is available).
    private static PromptChoice ResolveScriptedBailout(string? raw, List<string> list)
    {
        var input = (raw ?? string.Empty).Trim();
        if (input.Length == 0) return PromptChoice.Cancel();
        if (input.StartsWith('=')) return PromptChoice.CustomText(input[1..].Trim());
        if (input.Equals("cancel", StringComparison.OrdinalIgnoreCase)
            || input.Equals("esc", StringComparison.OrdinalIgnoreCase))
            return PromptChoice.Cancel();
        if (int.TryParse(input, out int idx) && idx >= 1 && idx <= list.Count)
            return PromptChoice.Picked(list[idx - 1]);
        // Anything else is treated as a literal typed custom value.
        return PromptChoice.CustomText(input);
    }

    /// <summary>Single-select with custom + cancel bailout. See <see cref="PromptChoice"/>.</summary>
    public static PromptChoice SelectChoice(string title, IEnumerable<string> choices)
    {
        var list = choices.ToList();
        lock (ConsoleLock) { StopActiveIndicator_NoLock(); }

        // Frame engine: in-frame modal (no alt-screen flip; a long ask_user question body -
        // e.g. a whole plan - stays scrollable above the choices). Esc maps to Cancelled,
        // which is EXACTLY the bailout the affordance row emulated on the legacy path.
        {
            var modalRows = new List<string>(list) { CustomAffordanceLabel };
            if (TuiPromptModal(PromptModalView.Kind.Select, title, modalRows) is { } pm)
            {
                if (pm.Cancelled) return PromptChoice.Cancel();
                if (pm.Index == list.Count)
                {
                    var typedC = Prompt($"{title} (custom)", null);
                    return string.IsNullOrWhiteSpace(typedC) ? PromptChoice.Cancel() : PromptChoice.CustomText(typedC);
                }
                return PromptChoice.Picked(list[pm.Index]);
            }
        }

        TuiSuspend();
        int _resTop = SafeCursorTop();

        if (StdioMode)
        {
            var emit = new List<string>(list) { CustomAffordanceLabel, CancelAffordanceLabel };
            EmitJson("select_request", D(("prompt", title), ("choices", emit), ("bailout", true)));
            return ResolveScriptedBailout(InputOverride.ReadLine(), list);
        }
        if (InputOverride != Console.In)
            return ResolveScriptedBailout(InputOverride.ReadLine(), list);

        var withBail = new List<string>(list) { CustomAffordanceLabel, CancelAffordanceLabel };
        using var _stdinOwn = EscapeKeyListener.SuspendInput();  // exclusive stdin: Esc listener must not steal prompt keys
        var sel = AnsiConsole.Prompt(
            new SelectionPrompt<string>()
                .Title($"  [{C.Prompt}]{Md(title)}[/]")
                .HighlightStyle(AccentStyle(bold: true))
                .UseConverter(Md)
                .AddChoices(withBail));
        ErasePromptResidue(_resTop);
        TuiResume();

        if (sel == CancelAffordanceLabel) return PromptChoice.Cancel();
        if (sel == CustomAffordanceLabel)
        {
            var typed = Prompt($"{title} (custom)", null);
            return string.IsNullOrWhiteSpace(typed) ? PromptChoice.Cancel() : PromptChoice.CustomText(typed);
        }
        return PromptChoice.Picked(sel);
    }

    /// <summary>
    /// True only for a clear yes: <c>y</c> or <c>yes</c>, in any case, with or without a final dot. A sentence that
    /// merely starts with "y" ("you must NOT ...") approves nothing.
    /// </summary>
    internal static bool IsYes(string? answer) => Plain(answer) is "y" or "yes";

    internal static bool IsNo(string? answer) => Plain(answer) is "n" or "no";

    private static string Plain(string? answer) => (answer ?? "").Trim().TrimEnd('.').TrimEnd().ToLowerInvariant();

    private static PromptChoice YesNoOrText(string input, bool defaultValue)
    {
        if (input.StartsWith('=')) input = input[1..].Trim();   // how clients mark typed text
        if (input.Length == 0) return PromptChoice.Picked(defaultValue ? "yes" : "no");
        return IsYes(input) ? PromptChoice.Picked("yes") : IsNo(input) ? PromptChoice.Picked("no") : PromptChoice.CustomText(input);
    }

    /// <summary>Confirm with cancel bailout: returns yes/no, the user's own words (Custom, not a yes), or Cancelled
    /// when the user backs out.</summary>
    public static PromptChoice ConfirmChoice(string message, bool defaultValue = true)
    {
        lock (ConsoleLock) { StopActiveIndicator_NoLock(); }

        // Frame engine: in-frame modal (no alt-screen flip; see SelectChoice). Esc = Cancelled.
        if (TuiPromptModal(PromptModalView.Kind.Select, message,
                new[] { "Yes", "No" }, initialSel: defaultValue ? 0 : 1) is { } pmCc)
        {
            if (pmCc.Cancelled) return PromptChoice.Cancel();
            return PromptChoice.Picked(pmCc.Index == 0 ? "yes" : "no");
        }

        TuiSuspend();
        int _resTop = SafeCursorTop();

        var opts = new List<string> { "Yes", "No" };
        if (StdioMode)
        {
            EmitJson("confirm_request", D(("prompt", message), ("default", defaultValue), ("bailout", true)));
            var input = (InputOverride.ReadLine() ?? string.Empty).Trim();
            if (input.Equals("cancel", StringComparison.OrdinalIgnoreCase)
                || input.Equals("esc", StringComparison.OrdinalIgnoreCase))
                return PromptChoice.Cancel();
            return YesNoOrText(input, defaultValue);
        }
        if (InputOverride != Console.In)
        {
            var input = (InputOverride.ReadLine() ?? string.Empty).Trim();
            if (input.Equals("cancel", StringComparison.OrdinalIgnoreCase)
                || input.Equals("esc", StringComparison.OrdinalIgnoreCase))
                return PromptChoice.Cancel();
            return YesNoOrText(input, defaultValue);
        }

        using var _stdinOwn = EscapeKeyListener.SuspendInput();  // exclusive stdin: Esc listener must not steal prompt keys
        var sel = AnsiConsole.Prompt(
            new SelectionPrompt<string>()
                .Title($"  [{C.Prompt}]{Md(message)}[/]")
                .HighlightStyle(AccentStyle(bold: true))
                .UseConverter(Md)
                .AddChoices(new List<string>(opts) { CancelAffordanceLabel }));
        ErasePromptResidue(_resTop);
        TuiResume();
        if (sel == CancelAffordanceLabel) return PromptChoice.Cancel();
        return PromptChoice.Picked(sel.Equals("Yes", StringComparison.OrdinalIgnoreCase) ? "yes" : "no");
    }

    /// <summary>Multi-select with custom + cancel bailout. On a normal pick <see cref="PromptChoice.Value"/>
    /// is the selected options joined by ", "; Custom carries typed free text; Cancelled when backed out.</summary>
    public static PromptChoice MultiSelectChoice(string title, IEnumerable<string> choices)
    {
        var list = choices.ToList();
        lock (ConsoleLock) { StopActiveIndicator_NoLock(); }

        // Frame engine: in-frame modal (no alt-screen flip; see SelectChoice). Esc = Cancelled;
        // checking the custom affordance row routes to the free-text follow-up.
        {
            var modalRows = new List<string>(list) { CustomAffordanceLabel };
            if (TuiPromptModal(PromptModalView.Kind.MultiSelect, title, modalRows) is { } pm)
            {
                if (pm.Cancelled || pm.Checked is not { Count: > 0 } ck) return PromptChoice.Cancel();
                return MultiFromChecked(ck, list, () => Prompt($"{title} (custom)", null));
            }
        }

        TuiSuspend();
        int _resTop = SafeCursorTop();

        if (StdioMode)
        {
            var emit = new List<string>(list) { CustomAffordanceLabel, CancelAffordanceLabel };
            EmitJson("multiselect_request", D(("prompt", title), ("choices", emit), ("bailout", true)));
            return ResolveScriptedMulti(InputOverride.ReadLine(), list);
        }
        if (InputOverride != Console.In)
            return ResolveScriptedMulti(InputOverride.ReadLine(), list);

        // Spectre multi-select: add the custom/cancel affordances as selectable rows. If the user
        // selects cancel, treat the whole prompt as cancelled; if they select custom, follow up with
        // a free-text line.
        var withBail = new List<string>(list) { CustomAffordanceLabel, CancelAffordanceLabel };
        using var _stdinOwn = EscapeKeyListener.SuspendInput();  // exclusive stdin: Esc listener must not steal prompt keys
        var picked = AnsiConsole.Prompt(
            new MultiSelectionPrompt<string>()
                .Title($"  [{C.Prompt}]{Md(title)}[/]")
                .HighlightStyle(AccentStyle(bold: true))
                .UseConverter(Md)
                .NotRequired()
                .AddChoices(withBail))
            .ToList();
        ErasePromptResidue(_resTop);
        TuiResume();

        if (picked.Contains(CancelAffordanceLabel) || picked.Count == 0)
            return PromptChoice.Cancel();
        if (picked.Contains(CustomAffordanceLabel))
        {
            var typed = Prompt($"{title} (custom)", null);
            return string.IsNullOrWhiteSpace(typed)
                ? PromptChoice.Cancel()
                : PromptChoice.CustomWith(typed, picked.Where(p => p != CustomAffordanceLabel));
        }
        return PromptChoice.Picked(string.Join(", ", picked));
    }

    /// <summary>
    /// Checked modal rows -> the answer. Row <c>list.Count</c> is the "enter custom" affordance: when it is checked the
    /// other checked options are kept and the typed text (<paramref name="readCustom"/>) is added to them.
    /// </summary>
    internal static PromptChoice MultiFromChecked(IReadOnlyCollection<int> checkedRows, List<string> list, Func<string?> readCustom)
    {
        var checkedOpts = checkedRows.Where(i => i >= 0 && i < list.Count).OrderBy(i => i).Select(i => list[i]).ToList();
        if (checkedRows.Contains(list.Count))
        {
            var typed = readCustom();
            return string.IsNullOrWhiteSpace(typed) ? PromptChoice.Cancel() : PromptChoice.CustomWith(typed, checkedOpts);
        }
        return checkedOpts.Count > 0 ? PromptChoice.Picked(string.Join(", ", checkedOpts)) : PromptChoice.Cancel();
    }

    /// <summary>
    /// A scripted / client multi-select answer: <c>1,3</c> (options), <c>=text</c> (custom only), <c>cancel</c>,
    /// or <c>1,3,=text</c> (options checked alongside a custom answer; everything after the first <c>=</c> is the text).
    /// </summary>
    private static PromptChoice ResolveScriptedMulti(string? raw, List<string> list)
    {
        var input = (raw ?? string.Empty).Trim();
        if (input.Length == 0) return PromptChoice.Cancel();
        if (input.StartsWith('=')) return PromptChoice.CustomText(input[1..].Trim());
        if (input.Equals("cancel", StringComparison.OrdinalIgnoreCase)
            || input.Equals("esc", StringComparison.OrdinalIgnoreCase))
            return PromptChoice.Cancel();
        string? custom = null;
        int eq = input.IndexOf('=');
        if (eq > 0 && input[..eq].All(ch => char.IsDigit(ch) || ch == ',' || ch == ' '))
        {
            custom = input[(eq + 1)..].Trim();
            input = input[..eq];
        }
        var selected = new List<string>();
        foreach (var part in input.Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(part.Trim(), out int idx) && idx >= 1 && idx <= list.Count)
                selected.Add(list[idx - 1]);
        if (!string.IsNullOrEmpty(custom)) return PromptChoice.CustomWith(custom, selected);
        return selected.Count > 0 ? PromptChoice.Picked(string.Join(", ", selected)) : PromptChoice.Cancel();
    }

    public static List<string> ParseOptions(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        return raw
            .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length > 0)
            .ToList();
    }

    /// <summary>
    /// Renders the responsive Spectre splash screen and retains an equivalent markup-row model for
    /// the full-frame renderer. The splash is built once from shared content so entering the
    /// alternate screen never collapses the branded launch experience to a two-line substitute.
    /// </summary>
    public static void WriteSplashScreen(string version, string debugTag = "")
    {
        WithConsole(() =>
        {
            if (StdioMode)
            {
                EmitJson("splash", string.IsNullOrEmpty(debugTag) ? D(("version", version)) : D(("version", version), ("debug", debugTag)));
                return;
            }

            if (!RegionStyle.Flag("splash.show"))
            {
                // splash.show false: one quiet version line instead of the banner card (both renderers).
                string line = SplashTitleMarkup(version, debugTag);
                FrameSplashFactory = _ => new List<string> { line, "" };
                PrintSplash(() => { AnsiConsole.WriteLine(); AnsiConsole.MarkupLine(line); AnsiConsole.WriteLine(); });
                return;
            }

            // One random curated line per launch (quote / fact / tip / nudge / tagline). Both the
            // Spectre and frame layouts render the SAME pick, computed once here.
            var (splashLabel, splashText) = SplashMessages.Pick();
            var recentSessions = AnsiConsole.Profile.Width >= 180 || SplashLayout().Any(r => r.Contains("recent"))
                ? LoadSplashRecentSessions()
                : new List<SplashSession>();
            FrameSplashFactory = terminalWidth => BuildFrameSplashLines(
                version, debugTag, splashLabel, splashText, terminalWidth, recentSessions);

            PrintSplash(() =>
            {
                AnsiConsole.WriteLine();
                AnsiConsole.Write(BuildSplashRenderable(version, debugTag, splashLabel, splashText,
                    AnsiConsole.Profile.Width, recentSessions));
                AnsiConsole.WriteLine();
                AnsiConsole.Write(new Rule().RuleStyle(Style.Parse(C.Muted)));
                AnsiConsole.WriteLine();
            });
        });
    }

    /// <summary>When true, the primary-screen splash print is held until <see cref="EndQuietStartup"/>; the frame
    /// engine drops it when it paints the splash itself, so a frame start paints the splash once, in place.</summary>
    internal static bool DeferSplashToFrame { get; set; }

    private static Action? _deferredSplash;

    private static void PrintSplash(Action print)
    {
        if (DeferSplashToFrame) _deferredSplash = print;
        else print();
    }

    /// <summary>Build the primary-screen card from the same bounded rows as the frame renderer.</summary>
    internal static Spectre.Console.Rendering.IRenderable BuildSplashRenderable(
        string version, string debugTag, string splashLabel, string splashText, int width,
        IReadOnlyList<SplashSession> recentSessions)
    {
        var rows = BuildFrameSplashLines(version, debugTag, splashLabel, splashText, width, recentSessions);
        // Keep the primary-screen hyperlink; the custom frame renderer intentionally emits text only.
        string markup = string.Join("\n", rows).Replace("Check Out The Repo Here!",
            "[link=https://github.com/jnotsknab/mux-swarm]Check Out The Repo Here![/]", StringComparison.Ordinal);
        return new Markup(markup);
    }

    private static readonly string[] SplashMuxArt =
    {
        "███╗   ███╗██╗   ██╗██╗  ██╗",
        "████╗ ████║██║   ██║╚██╗██╔╝",
        "██╔████╔██║██║   ██║ ╚███╔╝ ",
        "██║╚██╔╝██║██║   ██║ ██╔██╗ ",
        "██║ ╚═╝ ██║╚██████╔╝██╔╝ ██╗",
        "╚═╝     ╚═╝ ╚═════╝ ╚═╝  ╚═╝",
    };

    private static readonly string[] SplashBotArt =
    {
        @"   █     █ ",
        @" ▄█████████▄ ",
        @" █   ◠ ◠   █ ",
        @" █    ◡    █ ",
        @" █▄▄▄▄▄▄▄▄▄█ ",
        @"  ▀▀▀▀▀▀▀▀▀  ",
    };

    private static readonly string[] SplashSwarmArt =
    {
        "███████╗██╗    ██╗ █████╗ ██████╗ ███╗   ███╗",
        "██╔════╝██║    ██║██╔══██╗██╔══██╗████╗ ████║",
        "███████╗██║ █╗ ██║███████║██████╔╝██╔████╔██║",
        "╚════██║██║███╗██║██╔══██║██╔══██╗██║╚██╔╝██║",
        "███████║╚███╔███╔╝██║  ██║██║  ██║██║ ╚═╝ ██║",
        "╚══════╝ ╚══╝╚══╝ ╚═╝  ╚═╝╚═╝  ╚═╝╚═╝     ╚═╝",
    };

    internal readonly record struct SplashSession(string Id, string Type, string Preview);

    private static string SplashTitleMarkup(string version, string debugTag)
        => $"[bold {C.Banner}]MUX-SWARM[/]  [{C.Muted}]v{Esc(version)}[/]"
            + (string.IsNullOrEmpty(debugTag) ? "" : $"  [{C.Warning}]{Esc("[debug: " + debugTag + "]")}[/]");

    private static string SplashMessageMarkup(string label, string text)
        => string.IsNullOrEmpty(label)
            ? $"[{C.Prompt}]{Esc(text)}[/]"
            : $"[{C.Prompt}]{Esc(text)}[/]  [{C.Muted}]{Esc(label)}[/]";

    private static List<string> BuildSplashBrandMarkup(
        string version, string debugTag, string splashLabel, string splashText, bool includeHelp,
        bool spectreHyperlink = true)
    {
        var lines = new List<string>();
        if (includeHelp) lines.Add(SplashHintMarkup);
        lines.AddRange(SplashArtMarkup());
        lines.Add("");
        lines.Add(SplashVersionMarkup(version, debugTag) + $"  [{C.Muted}]·[/]  {SplashMessageMarkup(splashLabel, splashText)}");
        string repo = spectreHyperlink
            ? $"[{C.Muted}][link=https://github.com/jnotsknab/mux-swarm]Check Out The Repo Here![/][/]"
            : SplashLinkMarkup;
        lines.Add(repo);
        return lines;
    }

    private static string SplashHintMarkup => $"[{C.Prompt}]/agent to start[/] [{C.Muted}]· Type /help for commands[/]";
    private static string SplashLinkMarkup => $"[{C.Muted}]Check Out The Repo Here![/]";

    private static string SplashVersionMarkup(string version, string debugTag)
        => $"[{C.Step}]v{Esc(version)}[/]"
            + (string.IsNullOrEmpty(debugTag) ? "" : $"  [{C.Warning}]{Esc("[debug: " + debugTag + "]")}[/]");

    /// <summary>The logo art: <c>splash.art</c> when set, else the MUX + robot + SWARM wordmark.</summary>
    private static List<string> SplashArtMarkup()
    {
        var lines = new List<string>();
        string artFg = RegionStyle.Color("splash.artFg");
        if (RegionStyle.Lines("splash.art") is { Length: > 0 } custom)
            foreach (var line in custom) lines.Add($"[{artFg}]{Esc(line)}[/]");
        else
        {
            int muxW = SplashMuxArt.Max(l => l.Length);
            for (int i = 0; i < SplashMuxArt.Length; i++)
            {
                string muxLine = SplashMuxArt[i].PadRight(muxW + 4);
                string botLine = i < SplashBotArt.Length ? SplashBotArt[i] : "";
                lines.Add($"[{artFg}]{Esc(muxLine)}[/][{RegionStyle.Color("splash.accentFg")}]{Esc(botLine)}[/]");
            }
            foreach (var line in SplashSwarmArt) lines.Add($"[{artFg}]{Esc(line)}[/]");
        }
        return lines;
    }

    /// <summary>A section title in the <c>splash.headings</c> style. <c>plain</c> is the stock look: the title,
    /// then (when <paramref name="underline"/> &gt; 0) a muted rule that many cells long. <paramref name="width"/>
    /// is the column width the rule/strip styles fill (-1 = just fit the title).</summary>
    private static List<string> SplashHeading(string title, int width, int underline)
    {
        string fg = RegionStyle.Color("splash.headingFg");
        string frame = RegionStyle.Choice("splash.frame");
        string g = frame == "none" ? RegionStyle.PlainGlyph("panel.rule") : Tui.ComposeShape.Borders[frame][4];
        int fill = Math.Max(0, Math.Max(width, TuiMarkup.Width(title) + 4) - TuiMarkup.Width(title));
        return RegionStyle.Choice("splash.headings") switch
        {
            "none" => [],
            "rule" => [$"[{RegionStyle.Color("splash.borderFg")}]{Esc(g + g)}[/] [{fg}]{Esc(title)}[/] "
                + $"[{RegionStyle.Color("splash.borderFg")}]{Esc(string.Concat(Enumerable.Repeat(g, Math.Max(0, fill - 4))))}[/]"],
            "strip" => [$"[{fg} on {RegionStyle.Color("splash.headingBg")}] {Esc(title)}{new string(' ', Math.Max(0, fill - 1))}[/]"],
            _ => underline > 0
                ? [$"[{fg}]{Esc(title)}[/]", $"[{C.Muted}]{new string('\u2500', underline)}[/]"]
                : [$"[{fg}]{Esc(title)}[/]"],
        };
    }

    /// <summary>A list row: two spaces, or the one-cell <c>splash.bullet</c> and a space (same width).</summary>
    private static string SplashItem(string markup)
    {
        string b = RegionStyle.PlainGlyph("splash.bullet");
        return (b.Length == 0 ? "  " : $"[{RegionStyle.Color("splash.bulletFg")}]{Esc(b)}[/] ") + markup;
    }

    private static List<string> SplashCommandItems(bool withAgent) =>
    [
        .. withAgent ? [SplashItem($"[{C.Prompt}]/agent[/]       [{C.Muted}]Main agentic interface[/]")] : Array.Empty<string>(),
        SplashItem($"[{C.Prompt}]/swarm[/]       [{C.Muted}]Serial specialists[/]"),
        SplashItem($"[{C.Prompt}]/pswarm[/]      [{C.Muted}]Concurrent batches[/]"),
        SplashItem($"[{C.Prompt}]/workflow[/]    [{C.Muted}]Repeatable execution[/]"),
        SplashItem($"[{C.Prompt}]/stateless[/]   [{C.Muted}]One-off agentic task[/]"),
        SplashItem($"[{C.Prompt}]/onboard[/]     [{C.Muted}]Set up your profile[/]"),
        SplashItem($"[{C.Prompt}]/help[/]        [{C.Muted}]Full command reference[/]"),
    ];

    private static List<string> SplashTipItems() =>
    [
        SplashItem($"[{C.Muted}]/qc or /qm to exit an active session[/]"),
        SplashItem($"[{C.Muted}]/status to view current config[/]"),
    ];

    private static List<string> BuildSplashGettingStartedMarkup(int width = -1)
    {
        // The stock look (plain headings) keeps its decorative rules; other heading styles draw their own.
        bool plain = RegionStyle.Choice("splash.headings") == "plain";
        string rule = $"[{C.Muted}]────────────────────────────────────────────[/]";
        var lines = SplashHeading("Getting Started", width, 0);
        lines.Add($"[{C.Muted}]Start here, then enter your task[/]");
        if (plain) lines.Add(rule);
        lines.Add(SplashItem($"[{C.Prompt}]/agent[/]       [{C.Muted}]Main agentic interface[/]"));
        lines.Add($"  [{C.Muted}]One lead; specialists when enabled[/]");
        lines.Add("");
        lines.AddRange(SplashHeading("Specialized execution", width, 0));
        lines.AddRange(SplashCommandItems(withAgent: false));
        lines.Add("");
        if (plain) lines.Add(rule);
        lines.AddRange(SplashHeading("Quick Tips", width, 0));
        lines.AddRange(SplashTipItems());
        return lines;
    }

    private static List<SplashSession> LoadSplashRecentSessions()
    {
        var sessions = new List<SplashSession>();
        try
        {
            string sessionsPath = PlatformContext.SessionsDirectory;
            if (!Directory.Exists(sessionsPath)) return sessions;
            foreach (var dir in Common.SessionDirs(sessionsPath).Take(Math.Max(5, RegionStyle.Number("splash.recentCount"))))
            {
                string ts = Path.GetFileName(dir);
                var files = Directory.GetFiles(dir, "*_session.json", SearchOption.AllDirectories);
                string type = files.Length > 1 ? "swarm" : "agent";
                string preview = "No preview";
                if (files.Length > 0)
                {
                    try
                    {
                        string raw = Common.GetFirstUserMessage(files[0]);
                        if (!string.IsNullOrWhiteSpace(raw)
                            && !raw.StartsWith("[SYSTEM", StringComparison.OrdinalIgnoreCase)
                            && !raw.StartsWith("[CONTEXT SUMMARY", StringComparison.OrdinalIgnoreCase)
                            && !raw.StartsWith("## User Context", StringComparison.OrdinalIgnoreCase)
                            && !raw.Contains("Context restoration", StringComparison.OrdinalIgnoreCase)
                            && !raw.Contains("Filesystem Write Rules", StringComparison.OrdinalIgnoreCase))
                        {
                            preview = TuiMarkup.TruncatePlain(NormalizeSplashText(raw), 40);
                        }
                    }
                    catch { /* preview optional */ }
                }
                sessions.Add(new SplashSession(ts, type, preview));
            }
        }
        catch { /* startup splash is best-effort */ }
        return sessions;
    }

    private static string NormalizeSplashText(string text)
    {
        string inert = new(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        return System.Text.RegularExpressions.Regex.Replace(inert, @"\s+", " ").Trim();
    }

    private static List<string> BuildSplashRecentSessionsMarkup(IReadOnlyList<SplashSession> sessions, int width = -1)
    {
        // splash.recentCount 0 drops the section; plain headings keep the stock underline and closing rule.
        int count = RegionStyle.Number("splash.recentCount");
        if (count == 0) return [];
        bool plain = RegionStyle.Choice("splash.headings") == "plain";
        var lines = SplashHeading("Recent Sessions", width, 32);
        if (sessions.Count == 0)
            lines.Add(SplashItem($"[{C.Muted}]No sessions yet[/]"));
        else
            foreach (var session in sessions.Take(count))
            {
                lines.Add(SplashItem($"[{C.Prompt}]{Esc(NormalizeSplashText(session.Id))}[/]"));
                lines.Add($"    [{C.Muted}]{Esc(NormalizeSplashText(session.Type))} · {Esc(NormalizeSplashText(session.Preview))}[/]");
            }
        lines.Add("");
        if (plain) lines.Add($"[{C.Muted}]────────────────────────────────[/]");
        lines.Add(SplashItem($"[{C.Muted}]/resume to continue a session[/]"));
        lines.Add(SplashItem($"[{C.Muted}]/sessions to view session info[/]"));
        return lines;
    }

    /// <summary>Responsive physical markup rows with fixed column budgets independent of content length.</summary>
    internal static List<string> BuildFrameSplashLines(
        string version, string debugTag, string splashLabel, string splashText, int width,
        IReadOnlyList<SplashSession>? recentSessions = null)
    {
        int w = Math.Max(20, width - 1);
        _splashVersion = version;
        var recent = recentSessions ?? Array.Empty<SplashSession>();
        // The frame driver reserves the final physical column; preserve the same responsive
        // thresholds as Spectre by comparing the actual terminal width, not the reduced content width.
        int terminalWidth = w + 1;
        if (terminalWidth < 56)
        {
            return new List<string>
            {
                SplashTitleMarkup(version, debugTag),
                SplashMessageMarkup(splashLabel, splashText),
                $"[{C.Muted}]Check Out The Repo Here! · Type /help for commands[/]",
                $"[{C.Muted}]/agent to start[/]",
            };
        }

        // splash.layout replaces the stock arrangement with the theme's own rows of sections.
        if (SplashLayout() is { Length: > 0 } layout)
            return BuildLayoutSplash(layout, version, debugTag, splashLabel, splashText, w, recent);

        // splash.columns picks which columns the wide layout shows (and their order); "all" is the stock
        // logo / getting-started / recent set. A logo-only choice keeps the narrow single-panel look at any width.
        string columns = RegionStyle.Choice("splash.columns");
        var ids = columns == "all" ? new[] { "logo", "getting-started", "recent" } : columns.Split(',');
        bool wide = terminalWidth >= 180 && ids.Length > 1;
        var brand = BuildSplashBrandMarkup(version, debugTag, splashLabel, splashText,
            includeHelp: !wide, spectreHyperlink: false);
        if (!wide)
        {
            // Centered: the panel hugs its content (widest row) so there is room to center it.
            bool center = RegionStyle.Choice("splash.align") == "center";
            int pct = RegionStyle.Number("splash.width");
            int panelW = pct > 0 ? Math.Clamp(w * pct / 100, 24, w)
                : center ? Math.Min(w, brand.Max(l => Tui.TuiMarkup.MarkupWidth(l)) + 4) : w;
            var panel = BuildFramePanel(brand, panelW);
            panel.Add("");
            return AlignSplash(panel, w);
        }

        int inner = Math.Max(20, w - 4);
        List<string> Column(string id) => id switch
        {
            "logo" => brand,
            "getting-started" => BuildSplashGettingStartedMarkup(),
            _ => BuildSplashRecentSessionsMarkup(recent),
        };
        List<(List<string> Lines, int Width)> parts;
        if (ids.Length == 3)
        {
            int leftW = Math.Min(86, Math.Max(64, (inner * 46) / 100));
            int middleW = Math.Min(52, Math.Max(44, (inner * 28) / 100));
            parts = [(Column(ids[0]), leftW), (Column(ids[1]), middleW), (Column(ids[2]), inner - leftW - middleW - 6)];
        }
        else
        {
            // Two columns: the logo keeps its stock width, the other column takes the rest.
            int logoW = Math.Min(86, Math.Max(64, (inner * 46) / 100));
            int otherW = inner - logoW - 3;
            parts = ids.Select(id => (Column(id), id == "logo" ? logoW : otherW)).ToList();
        }
        var body = ComposeFrameSplashColumns(parts);
        var widePanel = BuildFramePanel(body, w);
        widePanel.Add("");
        return AlignSplash(widePanel, w);
    }

    /// <summary>The <c>splash.layout</c> rows (each "a b | c": cells split by |, sections by spaces); empty = stock.</summary>
    internal static string[] SplashLayout() => RegionStyle.Lines("splash.layout");

    // The version the splash is being built for, for {version} in splash.borderTitle (the frame edge builder).
    private static string _splashVersion = "";

    private static string SplashTemplate(string text, string version)
        => text.Replace("{version}", version, StringComparison.Ordinal)
            .Replace("{cwd}", Environment.CurrentDirectory, StringComparison.Ordinal);

    /// <summary>
    /// splash.layout: rows of cells, each cell a stack of named sections. Cells in a row share the panel width
    /// (each gets at least what its content needs, then the rest is spread out); a row whose cells cannot fit
    /// side by side stacks them instead. splash.width sets the panel width as a percent of the terminal.
    /// </summary>
    private static List<string> BuildLayoutSplash(string[] layout, string version, string debugTag,
        string label, string text, int w, IReadOnlyList<SplashSession> recent)
    {
        List<string> Section(string id, int width) => id switch
        {
            "logo" => BuildSplashBrandMarkup(version, debugTag, label, text, includeHelp: false, spectreHyperlink: false),
            "art" => SplashArtMarkup(),
            "title" => [$"[bold {RegionStyle.Color("splash.titleFg")}]{Esc(SplashTemplate(RegionStyle.PlainGlyph("splash.title") is { Length: > 0 } t ? t : "MUX-SWARM", version))}[/]"],
            "version" => [SplashVersionMarkup(version, debugTag)],
            "message" => [SplashMessageMarkup(label, text)],
            "hint" => [SplashHintMarkup],
            "link" => [SplashLinkMarkup],
            "getting-started" => BuildSplashGettingStartedMarkup(width),
            "commands" => [.. SplashHeading("Commands", width, 0), .. SplashCommandItems(withAgent: true)],
            "tips" => [.. SplashHeading("Quick Tips", width, 0), .. SplashTipItems()],
            "recent" => BuildSplashRecentSessionsMarkup(recent, width),
            "text" => RegionStyle.Lines("splash.text").Select(l => $"[{RegionStyle.Color("splash.textFg")}]{Esc(SplashTemplate(l, version))}[/]").ToList(),
            _ => [""],   // gap
        };
        bool centerContent = RegionStyle.Choice("splash.contentAlign") == "center";
        List<string> Cell(string[] ids, int width)
        {
            // Each section is wrapped to the cell, then (contentAlign center) shifted as one block so art keeps its shape.
            var lines = new List<string>();
            foreach (var id in ids)
            {
                // A headed block (commands, tips, recent, getting-started) gets a blank row above it in a stack.
                if (lines.Count > 0 && id is "getting-started" or "commands" or "tips" or "recent" && lines[^1].Length > 0) lines.Add("");
                var block = WrapSplashColumn(Section(id, width), width);
                int pad = centerContent && block.Count > 0 ? Math.Max(0, (width - block.Max(TuiMarkup.MarkupWidth)) / 2) : 0;
                lines.AddRange(block.Select(l => pad == 0 || l.Length == 0 ? l : new string(' ', pad) + l));
            }
            return lines;
        }
        // Measure: art cannot wrap and list rows read badly wrapped, so a cell needs its widest such row; free
        // text (title, message, text) wraps, needs a little and is happy at 72. Grow = takes the leftover width.
        int artW = SplashArtMarkup().Max(TuiMarkup.MarkupWidth);
        (int Min, int Natural, bool Grow) Measure(string[] ids)
        {
            int min = 1, nat = 1;
            bool grow = false;
            foreach (var id in ids)
            {
                int widest = Section(id, -1).Select(TuiMarkup.MarkupWidth).DefaultIfEmpty(0).Max();
                bool prose = id is "title" or "message" or "text";
                grow |= id is not ("logo" or "art");
                int need = id is "logo" or "art" ? artW : prose ? Math.Min(widest, 24) : Math.Min(widest, 56);
                min = Math.Max(min, need);
                nat = Math.Max(nat, Math.Max(need, Math.Min(widest, 72)));
            }
            return (min, nat, grow);
        }

        var rows = layout.Select(r => r.Split('|', StringSplitOptions.TrimEntries)
            .Select(c => c.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray()).ToList();
        const int gutter = 3;
        int Natural(string[][] cells) => cells.Sum(c => Measure(c).Natural) + gutter * (cells.Length - 1);
        int pct = RegionStyle.Number("splash.width");
        int panelW = pct > 0 ? Math.Clamp(w * pct / 100, 24, w)
            : RegionStyle.Choice("splash.align") == "center" ? Math.Min(w, rows.Max(Natural) + 4) : w;
        int inner = Math.Max(8, panelW - 4);

        bool rule = RegionStyle.Choice("splash.divider") == "rule";
        string frameName = RegionStyle.Choice("splash.frame");
        string ruleGlyph = frameName == "none" ? RegionStyle.PlainGlyph("panel.rule") : Tui.ComposeShape.Borders[frameName][4];
        string between = rule ? $"[{RegionStyle.Color("splash.borderFg")}]{Esc(string.Concat(Enumerable.Repeat(ruleGlyph, inner)))}[/]" : "";
        var body = new List<string>();
        void Row(string[][] cells)
        {
            var m = cells.Select(Measure).ToArray();
            int avail = inner - gutter * (cells.Length - 1);
            if (cells.Length > 1 && m.Sum(x => x.Min) > avail)
            {
                foreach (var c in cells) Row([c]);   // too narrow for side by side: stack the cells
                return;
            }
            if (body.Count > 0) body.Add(between);
            // Each cell gets its minimum, then its natural width as room allows; what is left goes to the
            // cells that hold text (art-only cells stay as wide as the art), evenly.
            var widths = m.Select(x => x.Min).ToArray();
            int spare = avail - widths.Sum(), want = m.Sum(x => x.Natural - x.Min);
            for (int i = 0; i < widths.Length; i++)
                widths[i] += want >= spare ? (want == 0 ? 0 : spare * (m[i].Natural - m[i].Min) / want) : m[i].Natural - m[i].Min;
            var growers = Enumerable.Range(0, widths.Length).Where(i => m[i].Grow).DefaultIfEmpty(widths.Length - 1).ToArray();
            for (int k = 0, left = avail - widths.Sum(); k < growers.Length; k++)
                widths[growers[k]] += left / growers.Length + (k < left % growers.Length ? 1 : 0);
            if (cells.Length == 1) { body.AddRange(Cell(cells[0], inner)); return; }
            body.AddRange(ComposeFrameSplashColumns(cells.Select((c, i) => (Cell(c, widths[i]), widths[i])).ToList(), rule));
        }
        foreach (var r in rows) Row(r);
        var panel = BuildFramePanel(body, panelW);
        panel.Add("");
        return AlignSplash(panel, w);
    }

    /// <summary>splash.align center: shift the whole block right by one shared left pad, so the art does not shear.</summary>
    private static List<string> AlignSplash(List<string> rows, int width)
    {
        if (RegionStyle.Choice("splash.align") != "center") return rows;
        int widest = rows.Max(r => Tui.TuiMarkup.MarkupWidth(r));
        int pad = Math.Max(0, (width - widest) / 2);
        return pad == 0 ? rows : rows.Select(r => r.Length == 0 ? r : new string(' ', pad) + r).ToList();
    }

    private static List<string> ComposeFrameSplashColumns(IReadOnlyList<(List<string> Lines, int Width)> columns, bool rule = true)
    {
        var wrapped = columns.Select(c => WrapSplashColumn(c.Lines, c.Width)).ToList();
        int count = wrapped.Max(w => w.Count);
        string divider = rule ? SplashBorder(5) : " ";
        var rows = new List<string>(count);
        for (int i = 0; i < count; i++)
            rows.Add(string.Join($" {divider} ", columns.Select((c, k) => PadMarkup(i < wrapped[k].Count ? wrapped[k][i] : "", c.Width))));
        return rows;
    }

    // One glyph of the splash.frame border set (index as in ComposeShape.Borders), in splash.borderFg.
    // The "none" frame keeps the column divider (a plain bar) so wide columns stay readable.
    private static string SplashBorder(int glyph)
    {
        string frame = RegionStyle.Choice("splash.frame");
        string g = frame == "none" ? (glyph == 5 ? "\u2502" : " ") : Tui.ComposeShape.Borders[frame][glyph];
        return $"[{RegionStyle.Color("splash.borderFg")}]{Esc(g)}[/]";
    }

    private static List<string> WrapSplashColumn(IReadOnlyList<string> lines, int width)
    {
        var rows = new List<string>();
        foreach (var line in lines)
        {
            int indent = Math.Min(line.TakeWhile(c => c == ' ').Count(), Math.Max(0, width - 1));
            string prefix = new(' ', indent);
            foreach (var row in TuiMarkup.WrapMarkup(line[indent..], Math.Max(1, width - indent)))
                rows.Add(prefix + row);
        }
        return rows;
    }

    private static List<string> BuildFramePanel(IReadOnlyList<string> body, int width)
    {
        int inner = Math.Max(8, width - 4);
        int padY = RegionStyle.Number("splash.padY");
        bool framed = RegionStyle.Choice("splash.frame") != "none";
        string side = framed ? SplashBorder(5) : " ";
        string Edge(int left, int right, string title = "")
        {
            var g = Tui.ComposeShape.Borders[RegionStyle.Choice("splash.frame")];
            string fg = RegionStyle.Color("splash.borderFg");
            // splash.borderTitle: "╭─ title ────╮" (dropped when it does not fit).
            if (title.Length > 0 && TuiMarkup.Width(title) + 4 <= inner + 2)
                return $"[{fg}]{Esc(g[left] + g[4])}[/] [{RegionStyle.Color("splash.titleFg")}]{Esc(title)}[/] "
                    + $"[{fg}]{Esc(string.Concat(Enumerable.Repeat(g[4], inner + 2 - TuiMarkup.Width(title) - 3)) + g[right])}[/]";
            return $"[{fg}]{Esc(g[left] + string.Concat(Enumerable.Repeat(g[4], inner + 2)) + g[right])}[/]";
        }
        var rows = new List<string>(body.Count + 4);
        if (framed) rows.Add(Edge(0, 1, SplashTemplate(RegionStyle.PlainGlyph("splash.borderTitle"), _splashVersion)));
        for (int p = 0; p < padY; p++) rows.Add($"{side} {new string(' ', inner)} {side}");
        foreach (var line in body)
            foreach (var wrapped in Tui.TuiMarkup.WrapMarkup(line, inner))
                rows.Add($"{side} {PadMarkup(wrapped, inner)} {side}");
        for (int p = 0; p < padY; p++) rows.Add($"{side} {new string(' ', inner)} {side}");
        if (framed) rows.Add(Edge(2, 3));
        return rows;
    }

    private static string PadMarkup(string markup, int width)
    {
        var wrapped = Tui.TuiMarkup.WrapMarkup(markup ?? "", Math.Max(1, width));
        string row = wrapped.Count == 0 ? "" : wrapped[0];
        int pad = Math.Max(0, width - Tui.TuiMarkup.MarkupWidth(row));
        return row + new string(' ', pad);
    }



    public static void WriteBanner(string title = "MUX-SWARM SETUP")
    {
        WithConsole(() =>
        {
            if (StdioMode)
            {
                EmitJson("banner", D(("title", title)));
                return;
            }

            AnsiConsole.WriteLine();
            AnsiConsole.Write(new Rule($"[bold {C.Banner}]{Esc(title)}[/]")
                .RuleStyle(new Style(Color.Grey))
                .LeftJustified());
            AnsiConsole.WriteLine();
        });
    }

    /// <summary>
    /// Creates and starts a thinking indicator for the given agent.
    /// In StdioMode, emits thinking_start/thinking_update/thinking_end NDJSON events
    /// so integrations can render loading/spinner UI.
    /// </summary>
    public static ThinkingIndicator BeginThinking(string agentName)
    {
        // Captured (collapsed) sub-agent: do NOT start a competing per-agent spinner on the
        // shared live line - with parallel delegation, N of them flicker against each other.
        // Return an inert indicator whose status updates feed the consolidated activity panel.
        if (Capturing)
            return new ThinkingIndicator(
                renderRaw: _ => { }, clearLine: _ => { }, consoleLock: ConsoleLock,
                onStatusUpdate: status => SetCapturedLiveStatus(status),
                onToolCalls: count => SetCapturedToolCalls(count));

        if (StdioMode)
        {
            EmitJson("thinking_start", D(("agent", agentName)));
            return new ThinkingIndicator(
                renderRaw: _ => { },
                clearLine: _ => { },
                consoleLock: ConsoleLock,
                onStatusUpdate: status => EmitJson("thinking_update", D(("agent", agentName), ("status", status))),
                onDispose: () => EmitJson("thinking_end", D(("agent", agentName)))
            );
        }

        lock (ConsoleLock)
        {
            // The live-region driver pins its own footer/input; route the spinner into the
            // driver's live "thinking" line (animated) instead of the inline \r renderer,
            // which would fight the region. The indicator's status updates flow through the
            // onStatusUpdate callback below. Created even while _isStreaming: the driver's
            // per-frame paint decides visibility (hidden during active streaming, shown the
            // moment streaming ends), so the indicator is never frozen out for the whole
            // turn by a decision taken at creation time (the "looks hung" gap).
            if (ViaDriver)
            {
                var tuiInd = new ThinkingIndicator(
                    // The indicator's animation loop composes a spinner+status line every
                    // ~80ms and hands it to renderRaw; forward it to the driver's live
                    // thinking line (stripping the leading CR the inline renderer used).
                    renderRaw: raw => TuiSetThinking(raw.Replace("\r", "").TrimEnd()),
                    clearLine: _ => TuiSetThinking(null),
                    consoleLock: ConsoleLock,
                    onDispose: () => TuiSetThinking(null));
                _activeIndicator = tuiInd;
                tuiInd.Start(agentName);
                return tuiInd;
            }

            // Legacy inline renderer: a \r-spinner would interleave with streamed text, so the
            // inert indicator remains correct here while a stream is open.
            if (_isStreaming)
                return new ThinkingIndicator(_ => { }, _ => { }, ConsoleLock);

            StopActiveIndicator_NoLock();
        }

        var indicator = new ThinkingIndicator(
            renderRaw: raw => Console.Write(raw),
            clearLine: maxLen => Console.Write("\r" + new string(' ', maxLen) + "\r"),
            consoleLock: ConsoleLock
        );

        lock (ConsoleLock)
        {
            _activeIndicator = indicator;
        }

        indicator.Start(agentName);
        return indicator;
    }

    public static void EndThinking(ThinkingIndicator indicator)
    {
        lock (ConsoleLock)
        {
            try
            {
                if (indicator.HasRendered)
                    indicator.ClearNow_NoLock();
            }
            catch { /* ignore */ }

            indicator.CancelNoWait();

            if (ReferenceEquals(_activeIndicator, indicator))
                _activeIndicator = null;
        }
    }

    public static void BeginStreaming(string? agentName = null)
    {
        if (Capturing) return;   // captured sub-agent: no live stream region (output is buffered)
        lock (ConsoleLock)
        {
            _isStreaming = true;
            // Driver mode: keep the indicator ALIVE through the stream. Its ~80ms pings keep
            // hitting TuiSetThinking, the paint gate hides the line while _streaming, and the
            // spinner self-revives the instant the stream ends - closing the "agent is working
            // but nothing on screen" gap between stream end and the next tool call/resume.
            // Inline renderer keeps the hard stop (a \r spinner would corrupt streamed text).
            if (!ViaDriver)
                StopActiveIndicator_NoLock();
            TuiBeginStream();
        }
    }

    public static void EndStreaming(string? agentName = null)
    {
        if (Capturing) return;   // captured sub-agent: nothing was streamed to end
        lock (ConsoleLock)
        {
            if (!_isStreaming)
                return;

            _isStreaming = false;

            if (StdioMode)
            {
                // agent key added only when non-null so single-agent stream_end frames
                // stay byte-identical (dictionary entries are not covered by WhenWritingNull).
                if (agentName is null)
                    EmitJson("stream_end");
                else
                    EmitJson("stream_end", D(("agent", agentName)));
                return;
            }

            if (ViaDriver) { TuiEndStream(); return; }

            Console.WriteLine();
            try { Console.Out.Flush(); } catch { /* ignore */ }
        }
    }

    public static ThinkingIndicator ResumeThinking(string agentName)
    {
        if (Capturing) return BeginThinking(agentName);
        lock (ConsoleLock)
        {
            if (_isStreaming)
            {
                _isStreaming = false;

                if (StdioMode)
                    EmitJson("stream_end");
                else if (ViaDriver)
                    TuiEndStream();
                else
                {
                    Console.WriteLine();
                    try { Console.Out.Flush(); } catch { /* ignore */ }
                }
            }
        }

        return BeginThinking(agentName);
    }

    /// <summary>
    /// Client-side gate for streamed reasoning text, seeded from config.json <c>showReasoning</c>.
    /// When "none", muted (reasoning) chunks are dropped in interactive renderers so reasoning
    /// never reaches the screen or the collapsed sub-agent transcript. stdio/NDJSON/WS output is
    /// never gated (protocol parity). Set at startup and by <c>/showreasoning</c>.
    /// </summary>
    public static string ShowReasoning { get; set; } = "summary";

    /// <summary>
    /// True when streamed reasoning chunks will actually render for the user; false when
    /// <c>showReasoning=none</c> drops them client-side in interactive renderers (callers
    /// should keep the thinking indicator alive instead of opening an invisible stream).
    /// </summary>
    public static bool WillRenderReasoning
        => StdioMode || !string.Equals(ShowReasoning, "none", StringComparison.OrdinalIgnoreCase);

    public static void WriteStream(string text, bool muted = false, string? agentName = null)
    {
        if (string.IsNullOrEmpty(text)) return;

        // Collapsed sub-agent: buffer the chunk for the expandable transcript instead of
        // committing it inline. The thinking spinner keeps animating (live progress).
        if (Capturing) { CaptureAppend(text); return; }

        // Client-side reasoning gate: when showReasoning == "none", drop muted (reasoning)
        // chunks for interactive renderers so streaming reasoning text never reaches the TUI,
        // the classic console, or the captured sub-agent transcript. stdio is never gated so the
        // NDJSON/WebSocket protocol is unchanged. (The Capturing buffer above already returned
        // before this, so a suppressed reasoning chunk is also kept out of the transcript.)
        if (muted && !StdioMode && string.Equals(ShowReasoning, "none", StringComparison.OrdinalIgnoreCase))
            return;

        WithConsole(() =>
        {
            if (StdioMode)
            {
                // agent key is added only when non-null so single-agent stream frames are
                // byte-identical; parallel callers pass the specialist name so the web app
                // can demultiplex concurrent sub-agent streams. (Dictionary entries are not
                // covered by WhenWritingNull, so the key must be omitted explicitly.)
                // The reasoning flag is attached ONLY under the ACP adapter so it can split
                // agent_message_chunk vs agent_thought_chunk; off --acp the NDJSON contract is
                // unchanged (AcpActive is always false there).
                var streamFields = agentName is null
                    ? D(("text", text))
                    : D(("text", text), ("agent", agentName));
                // Mark reasoning (muted) chunks on the NDJSON/WS stream frame so the web app
                // can keep tool-call groups intact across think->call->think bursts (only
                // answer prose breaks a group). ACP already relied on this to split
                // message vs thought chunks; broadening to all stdio is additive
                // (absent => legacy; unknown-field-ignored by older web clients).
                if (muted) streamFields["reasoning"] = true;
                EmitJson("stream", streamFields);
            }
            else if (ViaDriver)
                // Live-region TUI: feed the chunk to the driver, which commits complete
                // lines into scrollback and shows the partial tail live above the footer. The
                // muted flag marks reasoning content so the driver renders it grey+italic,
                // distinct from the final answer (parity with the classic renderer below).
                TuiStreamChunk(text, reasoning: muted);
            else if (muted)
                AnsiConsole.Markup($"[{Tui.TuiComponents.ReasoningStyle}]{Esc(text)}[/]");
            else
                AnsiConsole.Markup(Esc(text));
        }, clearIndicator: false);
    }

    public static void WriteStep(int number, string title)
    {
        WithConsole(() =>
        {
            if (StdioMode)
            {
                EmitJson("step", D(("number", number), ("title", title)));
                return;
            }

            AnsiConsole.WriteLine();
            AnsiConsole.Write(new Rule($"[{C.Step}]Step {number}[/]  [{C.Prompt}]{Esc(title)}[/]")
                .RuleStyle(new Style(Color.Grey35))
                .LeftJustified());
            AnsiConsole.WriteLine();
        });
    }

    public static void WriteRule(string? label = null)
    {
        WithConsole(() =>
        {
            if (StdioMode)
            {
                EmitJson("rule", label != null ? D(("label", label)) : null);
                return;
            }
            if (Capturing) return;   // collapsed sub-agent: no inline rules

            // Under the driver, a raw Spectre rule paints below the footer and desyncs the
            // live region. Commit a markup rule line through the driver instead.
            if (ViaDriver)
            {
                string ruleLine = label != null
                    ? $"  [{C.Muted}]── {Esc(label)} ──[/]"
                    : $"[{C.Muted}]{new string('\u2500', Math.Max(8, Console.WindowWidth))}[/]";
                if (TuiCommit(ruleLine)) return;
            }

            var rule = label != null
                ? new Rule($"[{C.Muted}]{Esc(label)}[/]").RuleStyle(new Style(Color.Grey23))
                : new Rule().RuleStyle(new Style(Color.Grey23));

            AnsiConsole.Write(rule.LeftJustified());
        });
    }

    /// <summary>
    /// When the live-region driver is active, commit a single markup line into native
    /// scrollback (above the pinned footer) and return true; otherwise return false so the
    /// caller falls through to its normal AnsiConsole rendering. Keeps simple line writers
    /// from painting underneath the live region and corrupting it.
    /// </summary>
    private static bool TuiCommit(string markupLine)
    {
        if (!ViaDriver) return false;
        CommitToDriver(markupLine);
        return true;
    }

    /// <summary>
    /// Commit a titled block (header + indented detail lines) into scrollback via the live
    /// region instead of drawing a bordered Spectre panel/table. Borderless panels never get
    /// clipped at the footer and keep the cursor where it belongs. Returns false when the
    /// driver is not active so the caller can fall back to its Spectre rendering. Each detail
    /// line is already Spectre markup (caller escapes content). Claude-Code /context feel:
    ///   header
    ///     ⎿ line
    ///     ⎿ line
    /// </summary>
    private static bool TuiCommitBlock(string headerMarkup, IEnumerable<string> detailMarkupLines, string? title = null)
    {
        if (!ViaDriver) return false;
        var detail = detailMarkupLines as IReadOnlyList<string> ?? detailMarkupLines.ToList();
        // Long output reads better in a full-screen panel than as a wall in the transcript (callers open it
        // before taking ConsoleLock; under the lock TryLongPanel declines and the block prints inline).
        if (title is not null && TryLongPanel(title, detail)) return true;
        // A single continuous accent rail runs down the whole block - the rail IS the grouping,
        // so no per-row bullet is needed. Header sits on the rail; a rail-only spacer separates it
        // from the body; each detail row is the rail + one uniform space + the (already-trimmed)
        // content. Callers must NOT pre-indent or bracket their rows; the rail provides structure.
        string rail = $"  [{RegionStyle.Color("block.railFg")}]{RegionStyle.Glyph("block.rail")}[/]";
        var lines = new List<string> { "", $"{rail} {headerMarkup}", rail };
        foreach (var d in detail)
            lines.Add($"{rail} {d}");
        lines.Add("");
        CommitLinesToDriver(lines);
        return true;
    }

    private static string BlockTitle(string title) => $"[{RegionStyle.Color("block.titleFg")}]{Esc(title)}[/]";

    /// <summary>Rows above which command output opens a full-screen panel instead of an inline block.</summary>
    internal const int LongOutputRows = 12;

    /// <summary>
    /// Show long command output (more than <see cref="LongOutputRows"/> rows, or taller than the screen leaves
    /// room for) in a scrollable full-screen panel, leaving a one-line note in the transcript. False when the
    /// output is short or no panel can open (the caller then prints inline).
    /// </summary>
    internal static bool TryLongPanel(string title, IReadOnlyList<string> markupLines)
    {
        // Never block on the panel's key loop while holding ConsoleLock: every other writer (daemon, hooks,
        // the sub-agent ticker) would wait until it closes. Callers open the panel before WithConsole.
        if (!ViaDriver || InputOverride != Console.In || System.Threading.Monitor.IsEntered(ConsoleLock)) return false;
        int rows = markupLines.Count;
        if (rows <= LongOutputRows && rows <= Math.Max(4, _driver!.Height - 8)) return false;
        if (!_driver!.RunTextPanel(new Tui.TextPanelView(title, markupLines))) return false;
        TuiCommit($"  [{RegionStyle.Color("block.railFg")}]{RegionStyle.Glyph("block.rail")}[/] [{RegionStyle.Color("block.titleFg")}]{Esc(title)}[/] [{C.Muted}]({rows} lines, viewed in a panel)[/]");
        return true;
    }

    /// <summary>
    /// When true (default) the periodic "[AGENT SESSION] Saved to ..." confirmation is
    /// suppressed under the live TUI - it is noisy and the docked footer already shows the
    /// active session id. Off the TUI it still prints (muted). Set false to restore it.
    /// </summary>
    public static bool QuietSessionSaves { get; set; } = true;

    /// <summary>Session-save confirmation: muted, and suppressed entirely under the TUI when
    /// <see cref="QuietSessionSaves"/> is set (the default).</summary>
    public static void WriteSessionSaved(string message)
    {
        if (QuietSessionSaves && ViaDriver) return;   // footer carries the session id instead
        WriteMuted(message);
    }

    /// <summary>True from config load until the TUI is up: routine notices (info / success / muted) are kept in
    /// the <see cref="NoticeLog"/> for /logs instead of printed. Warnings and errors always print.</summary>
    internal static bool QuietStartup { get; set; }

    /// <summary>Stop holding back routine notices (the interactive loop is about to take input).</summary>
    internal static void EndQuietStartup()
    {
        QuietStartup = false;
        DeferSplashToFrame = false;
        // A held splash nobody painted (classic renderer, --goal, --report, daemon, driver init failure): print it now.
        if (Interlocked.Exchange(ref _deferredSplash, null) is { } splash) WithConsole(splash);
    }

    /// <summary>Recent console notices (level, text, time), newest last; at most 300. Shown by /logs.</summary>
    internal static IReadOnlyList<(string Level, string Text, DateTime At)> NoticeLog
    {
        get { lock (_noticeLog) return _noticeLog.ToList(); }
    }

    private static readonly Queue<(string Level, string Text, DateTime At)> _noticeLog = new();

    /// <summary>Add a line to the in-memory notice log only (shown by /logs; never printed, never written to disk).</summary>
    internal static void LogOnly(string level, string message) => LogNotice(level, message);

    // Record a notice; true = hold it back from the screen (quiet startup, routine level).
    private static bool LogNotice(string level, string message)
    {
        lock (_noticeLog)
        {
            _noticeLog.Enqueue((level, message, DateTime.Now));
            while (_noticeLog.Count > 300) _noticeLog.Dequeue();
        }
        return QuietStartup && !ViaDriver && level is "info" or "ok" or "muted";
    }

    public static void WriteSuccess(string message)
    {
        WithConsole(() =>
        {
            if (StdioMode) { EmitJson("success", message); return; }
            if (LogNotice("ok", message)) return;
            string line = $"  [{RegionStyle.Color("notice.ok")}]{RegionStyle.Glyph("notice.okMark")}[/] [{C.Prompt}]{Esc(message)}[/]";
            if (TuiCommit(line)) return;
            AnsiConsole.MarkupLine(line);
        });
    }

    public static void WriteWarning(string message)
    {
        WithConsole(() =>
        {
            if (StdioMode) { EmitJson("warning", message); return; }
            LogNotice("warn", message);
            string warn = RegionStyle.Color("notice.warn");
            string line = $"  [{warn}]{RegionStyle.Glyph("notice.warnMark")}[/] [{warn}]{Esc(message)}[/]";
            if (TuiCommit(line)) return;
            AnsiConsole.MarkupLine(line);
        });
    }

    public static void WriteError(string message)
    {
        WithConsole(() =>
        {
            if (StdioMode) { EmitJson("error", message); return; }
            LogNotice("error", message);
            string err = RegionStyle.Color("notice.error");
            string line = $"  [{err}]{RegionStyle.Glyph("notice.errorMark")}[/] [{err}]{Esc(message)}[/]";
            if (TuiCommit(line)) return;
            AnsiConsole.MarkupLine(line);
        });
    }

    public static void WriteInfo(string message)
    {
        WithConsole(() =>
        {
            if (StdioMode) { EmitJson("info", message); return; }
            if (LogNotice("info", message)) return;
            string line = $"  [{RegionStyle.Color("notice.info")}]{Esc(message)}[/]";
            if (TuiCommit(line)) return;
            AnsiConsole.MarkupLine(line);
        });
    }

    /// <summary>
    /// Structured signal for the size-tiered delegation engine: which posture a sub-agent result
    /// took (inline | summary | pointer | pointer-stub | summary-fallback). Surfaced to the web app
    /// / stdio via the JSON event stream; no-op visual side effect (the muted text line is written
    /// separately by the caller).
    /// </summary>
    public static void EmitDelegationCompacted(string agent, int rawLen, string posture, string? handle)
    {
        // Structured event for the web app / stdio JSON stream ONLY. EmitJson writes a raw NDJSON
        // line to stdout (or the ACP sink); in interactive TUI/console mode that line would leak
        // into the rendered transcript (the "{\"type\":\"delegation_compacted\",...}" artifact).
        // Gate it like every other EmitJson caller: emit in stdio/serve or ACP transport, never in
        // the interactive console. The muted human-readable line is written separately by the caller.
        if (!StdioMode && AcpSink is null && !AcpActive) return;
        EmitJson("delegation_compacted", D(("agent", agent), ("rawLen", rawLen), ("posture", posture), ("handle", handle)));
    }

    /// <summary>
    /// Surface a fired lifecycle hook as a structured <c>hook_fired</c> event on the JSON stream
    /// (serve NDJSON / ACP) and to outbound webhook sinks. Prior to this, HookWorker emitted nothing
    /// structured - hook dispatch was invisible to /ws listeners and outbound sinks. Additive.
    /// Emitted whenever a transport or an outbound sink can consume it; otherwise a no-op (no console
    /// artifact in interactive TUI mode).
    /// </summary>
    public static void EmitHookFired(string hookId, string eventType, string? agent, string? tool)
    {
        if (!StdioMode && AcpSink is null && !AcpActive && !WebhookSink.IsActive) return;
        EmitJson("hook_fired", D(("hookId", hookId), ("event", eventType), ("agent", agent), ("tool", tool)));
    }

    public static void WriteMuted(string message)
    {
        WithConsole(() =>
        {
            if (StdioMode) { EmitJson("debug", message); return; }
            if (LogNotice("muted", message)) return;
            if (TuiCommit($"  [{C.Muted}]{Esc(message)}[/]")) return;
            AnsiConsole.MarkupLine($"  [{C.Muted}]{Esc(message)}[/]");
        });
    }

    public static void WriteBody(string message)
    {
        WithConsole(() =>
        {
            if (StdioMode) { EmitJson("body", message); return; }
            if (TuiCommit($"  [{C.Prompt}]{Esc(message)}[/]")) return;
            AnsiConsole.MarkupLine($"  [{C.Prompt}]{Esc(message)}[/]");
        });
    }

    public static void WriteMarkup(string spectreMarkup, string? stdioFallback = null)
    {
        WithConsole(() =>
        {
            if (StdioMode) { EmitJson("markup", stdioFallback ?? StripMarkup(spectreMarkup)); return; }
            if (TuiCommit(spectreMarkup)) return;
            AnsiConsole.MarkupLine(spectreMarkup);
        });
    }

    public static void WriteInline(string spectreMarkup, string? stdioFallback = null)
    {
        WithConsole(() =>
        {
            if (StdioMode) { EmitJson("prompt", stdioFallback ?? StripMarkup(spectreMarkup)); return; }
            AnsiConsole.Markup(spectreMarkup);
        });
    }

    public static void WriteLine()
    {
        WithConsole(() =>
        {
            if (StdioMode) return;
            if (Capturing) return;   // collapsed sub-agent: no inline blank lines
            // Under the live-region driver, raw AnsiConsole writes land BELOW the pinned
            // footer and desync the painted-row count, stranding frozen copies of the
            // footer/chip in scrollback. Commit a blank line through the driver instead.
            if (TuiCommit("")) return;
            AnsiConsole.WriteLine();
        });
    }

    /// <summary>Safe cursor-row read (returns -1 when the console has no usable position).</summary>
    private static int SafeCursorTop()
    {
        try { return Console.CursorTop; } catch { return -1; }
    }

    /// <summary>
    /// Erase the residue a blocking Spectre prompt leaves in scrollback - the answered
    /// "question (current) answer" line - so only the caller's own confirmation (e.g. the
    /// "\u2713 ... saved" line) remains. Live TUI only: in the classic renderer the prompt
    /// history is intentionally kept. Best-effort; all cursor ops are guarded. <paramref name="fromTop"/>
    /// is the row captured right after the footer was suspended (i.e. the row the prompt starts on).
    /// </summary>
    private static void ErasePromptResidue(int fromTop)
    {
        if (StdioMode || !ViaDriver || fromTop < 0) return;
        try
        {
            if (Console.CursorTop < fromTop) return;
            Console.SetCursorPosition(0, fromTop);
            Console.Write("\x1b[J");   // erase from cursor to end of screen
        }
        catch { /* non-positionable console: leave residue rather than risk corruption */ }
    }

    public static string Prompt(string message, string? defaultValue = null, bool secret = false)
    {
        lock (ConsoleLock)
        {
            StopActiveIndicator_NoLock();
        }

        // Frame engine: run the prompt IN the frame (no alt-screen flip; the transcript,
        // including any plan body just streamed, stays visible above the modal). Null =
        // unavailable -> legacy Suspend + Spectre path below, unchanged.
        if (!UsingDelimiter &&
            TuiPromptModal(PromptModalView.Kind.Text, message, null, defaultValue, secret) is { } pmT)
            return pmT.Cancelled ? (defaultValue ?? string.Empty) : (pmT.Text ?? string.Empty);

        // A bare text prompt may depend on context just committed through the frame transcript
        // (e.g. /setmodel's choices). Frame mode leaves the alternate screen and replays that new
        // context onto the primary buffer before Spectre draws the input line. Inline mode simply
        // clears the docked live band as before.
        TuiSuspendForPrompt();
        int _resTop = SafeCursorTop();

        if (StdioMode)
        {
            EmitJson("input_request", D(("prompt", message), ("default", defaultValue)));
            var input = InputOverride.ReadLine()?.Trim() ?? string.Empty;
            return string.IsNullOrEmpty(input) && defaultValue != null ? defaultValue : input;
        }

        if (InputOverride != Console.In)
        {
            string input = InputOverride.ReadLine()?.Trim() ?? string.Empty;
            return string.IsNullOrEmpty(input) && defaultValue != null ? defaultValue : input;
        }

        if (UsingDelimiter && MultiLineDelimiter is not null)
        {
            if (StdioMode)
                EmitJson("input_request", D(("prompt", message), ("default", defaultValue), ("delimiter", MultiLineDelimiter)));

            var sb = new StringBuilder();
            var reader = StdioMode ? InputOverride : Console.In;
            while (reader.ReadLine() is { } line)
            {
                if (line.Trim() == MultiLineDelimiter) break;
                sb.AppendLine(line);
            }
            var result = sb.ToString().Trim();
            return string.IsNullOrEmpty(result) && defaultValue != null ? defaultValue : result;
        }

        var prompt = new TextPrompt<string>($"  [{C.Prompt}]{Md(message)}[/]")
            .PromptStyle(AccentStyle());

        if (secret) prompt.Secret();

        if (defaultValue != null)
            prompt.DefaultValue(defaultValue).DefaultValueStyle(new Style(Color.Grey));
        else
            prompt.AllowEmpty();

        using var _stdinOwn = EscapeKeyListener.SuspendInput();  // exclusive stdin: Esc listener must not steal prompt keys
        var _ans = AnsiConsole.Prompt(prompt).Trim();
        ErasePromptResidue(_resTop);
        TuiResume();
        return _ans;
    }

    public static string PromptSecret(string message)
    {
        lock (ConsoleLock)
        {
            StopActiveIndicator_NoLock();
        }

        // Frame engine: in-frame modal, no alt-screen flip (see Prompt).
        if (TuiPromptModal(PromptModalView.Kind.Text, message, null, null, secret: true) is { } pmS)
            return pmS.Cancelled ? string.Empty : (pmS.Text ?? string.Empty);

        // Clear the docked TUI footer band before a blocking interactive prompt; otherwise the
        // pinned footer is left painted and Spectre's prompt scrolls it up into scrollback,
        // leaving a stranded/duplicate badge row. The next status update repaints it cleanly.
        TuiSuspendForPrompt();

        if (StdioMode)
        {
            EmitJson("input_request", D(("prompt", message), ("secret", true)));
            return InputOverride.ReadLine()?.Trim() ?? string.Empty;
        }

        using var _stdinOwn = EscapeKeyListener.SuspendInput();  // exclusive stdin: Esc listener must not steal prompt keys
        var _sec = AnsiConsole.Prompt(
            new TextPrompt<string>($"  [{C.Prompt}]{Md(message)}[/]")
                .PromptStyle(AccentStyle())
                .Secret());
        TuiResume();
        return _sec;
    }

    public static bool Confirm(string message, bool defaultValue = true) => Confirm(message, null, defaultValue);

    /// <summary>
    /// A question about a program or files, with each of <paramref name="texts"/> (see <see cref="ExactText"/>) shown letter by letter:
    /// never drawn as Markdown or markup, never cut. Clients get them as <c>exact</c>, the question alone as <c>question</c>.
    /// </summary>
    internal static bool ConfirmExact(string question, IReadOnlyList<string> texts, bool defaultValue = false) => Confirm(question, texts, defaultValue);

    private static bool Confirm(string message, IReadOnlyList<string>? exact, bool defaultValue)
    {
        lock (ConsoleLock)
        {
            StopActiveIndicator_NoLock();
        }

        // Frame engine: in-frame modal, no alt-screen flip (see Prompt). Esc = the default.
        if (TuiPromptModal(PromptModalView.Kind.Select, message,
                new[] { "Yes", "No" }, initialSel: defaultValue ? 0 : 1, exact: exact) is { } pmC)
            return pmC.Cancelled ? defaultValue : pmC.Index == 0;

        // Clear the docked TUI footer band before a blocking interactive prompt; otherwise the
        // pinned footer is left painted and Spectre's prompt scrolls it up into scrollback,
        // leaving a stranded/duplicate badge row. The next status update repaints it cleanly.
        TuiSuspend();
        int _resTop = SafeCursorTop();

        if (StdioMode)
        {
            if (exact is null) EmitJson("confirm_request", D(("prompt", message), ("default", defaultValue)));
            else
            {
                var question = message.StartsWith('[') ? message[(message.IndexOf(']') + 1)..].TrimStart() : message;   // the marker is for the voice
                EmitJson("confirm_request", D(("prompt", question + "\n" + ExactText.Fenced(exact)), ("question", question), ("exact", exact), ("default", defaultValue)));
            }
            var input = InputOverride.ReadLine()?.Trim() ?? string.Empty;
            return YesNoOrText(input, defaultValue) is { Custom: false, Value: "yes" };
        }

        using var _stdinOwn = EscapeKeyListener.SuspendInput();  // exclusive stdin: Esc listener must not steal prompt keys
        foreach (var text in exact ?? []) AnsiConsole.WriteLine("    " + text.Replace("\n", "\n    "));
        var _c = AnsiConsole.Confirm($"  [{C.Prompt}]{Md(message)}[/]", defaultValue);
        ErasePromptResidue(_resTop);
        TuiResume();
        return _c;
    }

    public static string Select(string title, IEnumerable<string> choices)
    {
        lock (ConsoleLock)
        {
            StopActiveIndicator_NoLock();
        }

        // Frame engine: in-frame modal, no alt-screen flip (see Prompt). The legacy Spectre
        // prompt had no cancel; Esc maps to the item UNDER THE CURSOR (the modal carries its
        // selection in the cancel result), so backing out without navigating yields the first/
        // initial choice rather than silently "selecting" index 0 after the user moved.
        var selList = choices.ToList();
        if (selList.Count > 0 &&
            TuiPromptModal(PromptModalView.Kind.Select, title, selList) is { } pmSel)
            return selList[Math.Clamp(pmSel.Index, 0, selList.Count - 1)];
        choices = selList;

        // Clear the docked TUI footer band before a blocking interactive prompt; otherwise the
        // pinned footer is left painted and Spectre's prompt scrolls it up into scrollback,
        // leaving a stranded/duplicate badge row. The next status update repaints it cleanly.
        TuiSuspend();
        int _resTop = SafeCursorTop();

        if (StdioMode)
        {
            var list = choices.ToList();
            EmitJson("select_request", D(("prompt", title), ("choices", list)));

            var input = InputOverride.ReadLine()?.Trim() ?? "1";
            if (int.TryParse(input, out int idx) && idx >= 1 && idx <= list.Count)
                return list[idx - 1];
            return list[0];
        }

        using var _stdinOwn = EscapeKeyListener.SuspendInput();  // exclusive stdin: Esc listener must not steal prompt keys
        var _sel = AnsiConsole.Prompt(
            new SelectionPrompt<string>()
                .Title($"  [{C.Prompt}]{Md(title)}[/]")
                .HighlightStyle(AccentStyle(bold: true))
                .UseConverter(Md)
                .AddChoices(choices));
        ErasePromptResidue(_resTop);
        TuiResume();
        return _sel;
    }

    public static List<string> MultiSelect(string title, IEnumerable<string> choices)
    {
        lock (ConsoleLock)
        {
            StopActiveIndicator_NoLock();
        }

        // Frame engine: in-frame modal, no alt-screen flip (see Prompt). Esc/empty = first
        // choice, matching the legacy scripted fallback semantics.
        var msList = choices.ToList();
        if (msList.Count > 0 &&
            TuiPromptModal(PromptModalView.Kind.MultiSelect, title, msList) is { } pmMs)
        {
            if (!pmMs.Cancelled && pmMs.Checked is { Count: > 0 } ck)
                return ck.Select(i => msList[i]).ToList();
            return new List<string> { msList[0] };
        }
        choices = msList;

        // Clear the docked TUI footer band before a blocking interactive prompt; otherwise the
        // pinned footer is left painted and Spectre's prompt scrolls it up into scrollback,
        // leaving a stranded/duplicate badge row. The next status update repaints it cleanly.
        TuiSuspend();
        int _resTop = SafeCursorTop();

        if (StdioMode)
        {
            var list = choices.ToList();
            EmitJson("multiselect_request", D(("prompt", title), ("choices", list)));

            var input = InputOverride.ReadLine()?.Trim() ?? "";
            var selected = new List<string>();
            foreach (var part in input.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(part.Trim(), out int idx) && idx >= 1 && idx <= list.Count)
                    selected.Add(list[idx - 1]);
            }
            return selected.Count > 0 ? selected : new List<string> { list[0] };
        }

        using var _stdinOwn = EscapeKeyListener.SuspendInput();  // exclusive stdin: Esc listener must not steal prompt keys
        var _ms = AnsiConsole.Prompt(
            new MultiSelectionPrompt<string>()
                .Title($"  [{C.Prompt}]{Md(title)}[/]")
                .HighlightStyle(AccentStyle(bold: true))
                .UseConverter(Md)
                .AddChoices(choices))
            .ToList();
        ErasePromptResidue(_resTop);
        TuiResume();
        return _ms;
    }

    public static void WriteSummaryTable(string title, IEnumerable<(string Key, string Value)> rows)
    {
        if (!StdioMode && ViaDriver)
        {
            var list = rows.ToList();
            rows = list;
            int keyW = list.Count == 0 ? 0 : list.Max(r => (r.Key ?? "").Length);
            if (TryLongPanel(title, list.Select(r => $"[{C.Info}]{Esc((r.Key ?? "").PadRight(keyW))}[/]  [{C.Prompt}]{Esc(r.Value ?? "")}[/]").ToList())) return;
        }
        WithConsole(() =>
        {
            if (StdioMode)
            {
                var rowList = rows.Select(r => new Dictionary<string, object?> { ["key"] = r.Key, ["value"] = r.Value }).ToList();
                EmitJson("table", D(("title", title), ("rows", rowList)));
                return;
            }

            // TUI: borderless key/value block through the live region (no clipping, cursor safe).
            if (ViaDriver)
            {
                var rowList = rows.ToList();
                int keyW = rowList.Count == 0 ? 0 : rowList.Max(r => (r.Key ?? "").Length);
                var detail = rowList.Select(r =>
                    $"[{C.Info}]{Esc((r.Key ?? "").PadRight(keyW))}[/]  [{C.Prompt}]{Esc(r.Value ?? "")}[/]");
                if (TuiCommitBlock(BlockTitle(title), detail, title)) return;
            }

            var table = new Table()
                .Border(TableBorder.Rounded)
                .BorderStyle(new Style(Color.Grey35))
                .Title($"[{C.Step}]{Esc(title)}[/]")
                .AddColumn(new TableColumn($"[{C.Muted}]Setting[/]").PadRight(2))
                .AddColumn(new TableColumn($"[{C.Muted}]Value[/]"));

            foreach (var (key, value) in rows)
                table.AddRow($"[{C.Info}]{Esc(key)}[/]", $"[{C.Prompt}]{Esc(value)}[/]");

            AnsiConsole.WriteLine();
            AnsiConsole.Write(table);
            AnsiConsole.WriteLine();
        });
    }

    public static void WritePanel(string title, string content)
    {
        if (!StdioMode && ViaDriver && TryLongPanel(title, (content ?? "").Replace("\r\n", "\n").TrimEnd('\n').Split('\n')
                .Select(l => $"[{C.Prompt}]{Esc(l.TrimEnd())}[/]").ToList())) return;
        WithConsole(() =>
        {
            if (StdioMode)
            {
                EmitJson("panel", D(("title", title), ("content", content)));
                return;
            }

            // TUI: commit a borderless titled block through the live region so it can never be
            // clipped at the docked footer and the cursor stays put. Each content line becomes
            // an indented detail row (Claude-Code feel). Falls back to a Spectre panel in classic.
            if (ViaDriver)
            {
                var detail = (content ?? "").Replace("\r\n", "\n").TrimEnd('\n').Split('\n')
                    .Select(l => $"[{C.Prompt}]{Esc(l.TrimEnd())}[/]");
                if (TuiCommitBlock(BlockTitle(title), detail, title)) return;
            }

            AnsiConsole.Write(new Panel($"[{C.Prompt}]{Esc(content)}[/]")
                .Header($"[{C.Step}]{Esc(title)}[/]")
                .Border(BoxBorder.Rounded)
                .BorderStyle(new Style(Color.Grey35))
                .Padding(1, 0));
        });
    }

    /// <summary>Like <see cref="WritePanel"/> but the body is Markdown: each line is rendered
    /// through <see cref="Tui.TuiMarkdown.ToMarkup"/> so headings, bold, inline code, and list
    /// bullets display as styled terminal text instead of literal "#" / "-" / "**". Use for command
    /// output that is genuine Markdown (e.g. /doctor, /fix, /review); keep <see cref="WritePanel"/>
    /// for raw text (diffs, shell output) that must NOT be markdown-parsed. Stdio/serve get the raw
    /// Markdown payload (the web/SDK client renders it). Injection-safe: ToMarkup escapes brackets.</summary>
    public static void WritePanelMarkdown(string title, string content)
    {
        if (!StdioMode && ViaDriver && TryLongPanel(title, (content ?? "").Replace("\r\n", "\n").Split('\n')
                .Select(l => $"  {Tui.TuiMarkdown.ToMarkup(l.TrimEnd())}").ToList())) return;
        WithConsole(() =>
        {
            if (StdioMode)
            {
                EmitJson("panel", D(("title", title), ("content", content)));
                return;
            }

            var rendered = (content ?? "").Replace("\r\n", "\n").Split('\n')
                .Select(l => Tui.TuiMarkdown.ToMarkup(l.TrimEnd()));

            if (ViaDriver)
            {
                var detail = rendered.Select(m => $"  {m}");
                if (TuiCommitBlock(BlockTitle(title), detail, title)) return;
            }

            AnsiConsole.Write(new Panel(string.Join("\n", rendered))
                .Header($"[{C.Step}]{Esc(title)}[/]")
                .Border(BoxBorder.Rounded)
                .BorderStyle(new Style(Color.Grey35))
                .Padding(1, 0));
        });
    }

    /// <summary>Like <see cref="WritePanel"/> but each body line is ALREADY themed Spectre markup
    /// (caller owns coloring + escaping of untrusted text). Used by command output that needs
    /// per-line semantic color (e.g. /kanban status columns) while keeping its plain-text model
    /// intact. <paramref name="stdioFallback"/> supplies the unstyled payload for stdio/serve.</summary>
    public static void WritePanelMarkup(string title, IEnumerable<string> markupLines, string stdioFallback)
    {
        var lines = markupLines as IReadOnlyList<string> ?? new List<string>(markupLines);
        if (!StdioMode && ViaDriver && TryLongPanel(title, lines)) return;
        WithConsole(() =>
        {
            if (StdioMode)
            {
                EmitJson("panel", D(("title", title), ("content", stdioFallback)));
                return;
            }
            if (ViaDriver)
            {
                if (TuiCommitBlock(BlockTitle(title), lines, title)) return;
            }
            AnsiConsole.Write(new Panel(string.Join("\n", lines))
                .Header($"[{C.Step}]{Esc(title)}[/]")
                .Border(BoxBorder.Rounded)
                .BorderStyle(new Style(Color.Grey35))
                .Padding(1, 0));
        });
    }

    public static void WithSpinner(string message, Action work)
    {
        lock (ConsoleLock)
        {
            StopActiveIndicator_NoLock();
        }

        if (StdioMode)
        {
            EmitJson("task_start", message);
            work();
            EmitJson("task_done", message);
            return;
        }

        // TUI: route the spinner into the driver's docked "thinking" line (pinged on a timer to
        // animate) instead of Spectre's Status(), which paints at the raw cursor and z-fights the
        // frame's docked footer/rule (the compaction-spinner artifact). Same seam as BeginThinking.
        if (ViaDriver)
        {
            using var spinCts = new CancellationTokenSource();
            var pinger = Task.Run(async () =>
            {
                try { while (!spinCts.Token.IsCancellationRequested) { TuiSetThinking(message); await Task.Delay(80, spinCts.Token); } }
                catch (OperationCanceledException) { /* stopped */ }
            });
            try { work(); }
            finally { spinCts.Cancel(); try { pinger.Wait(500); } catch { /* ignore */ } TuiSetThinking(null); }
            return;
        }

        AnsiConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .SpinnerStyle(new Style(Color.Grey))
            .Start($"[{C.Info}]{Esc(message)}[/]", _ => work());
    }

    public static async Task WithSpinnerAsync(string message, Func<Task> work)
    {
        lock (ConsoleLock)
        {
            StopActiveIndicator_NoLock();
        }

        if (StdioMode)
        {
            EmitJson("task_start", message);
            await work();
            EmitJson("task_done", message);
            return;
        }

        // TUI: route the spinner into the driver's docked "thinking" line (pinged on a timer to
        // animate) instead of Spectre's Status(), which paints at the raw cursor and z-fights the
        // frame's docked footer/rule (the compaction-spinner artifact). Same seam as BeginThinking.
        if (ViaDriver)
        {
            using var spinCts = new CancellationTokenSource();
            var pinger = Task.Run(async () =>
            {
                try { while (!spinCts.Token.IsCancellationRequested) { TuiSetThinking(message); await Task.Delay(80, spinCts.Token); } }
                catch (OperationCanceledException) { /* stopped */ }
            });
            try { await work(); }
            finally { spinCts.Cancel(); try { await pinger; } catch { /* ignore */ } TuiSetThinking(null); }
            return;
        }

        await AnsiConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .SpinnerStyle(new Style(Color.Grey))
            .StartAsync($"[{C.Info}]{Esc(message)}[/]", async _ => await work());
    }

    public static void WriteAgentTurnHeader(string agentName)
    {
        WithConsole(() =>
        {
            if (StdioMode) { EmitJson("agent_turn_start", D(("agent", agentName))); }
            else if (Capturing) { /* collapsed sub-agent: header folded into the summary line */ }
            else if (IsTui) { RenderTuiTurnHeader(agentName); }
            else
            {
                AnsiConsole.WriteLine();
                AnsiConsole.Write(new Rule($"[{C.Agent}]{Esc(agentName)}[/]")
                    .RuleStyle(new Style(Color.Grey23))
                    .LeftJustified());
            }
        });

        HookWorker.Enqueue(new HookEvent
        {
            Event = "agent_turn_start",
            Agent = agentName,
            Timestamp = DateTimeOffset.UtcNow
        });
    }

    public static void WriteAgentTurnFooter()
    {
        WithConsole(() =>
        {
            // Carry the session token total so headless drivers (dynamic workflows) can
            // surface per-child token usage without a new event type. Additive field.
            if (StdioMode) { EmitJson("agent_turn_end", D(("tokens", SingleAgentOrchestrator.SessionTokens))); return; }
            if (Capturing) return;   // collapsed sub-agent: no inline turn spacer
            if (TuiCommit("")) return;
            AnsiConsole.WriteLine();
        }, clearIndicator: false);
    }

    /// <summary>
    /// <c>delegation</c> (stdio/serve only): a sub-agent starts. <paramref name="run"/> is on every frame of that
    /// sub-agent and on its <c>delegation_end</c>, also when it works in the background after the turn.
    /// </summary>
    internal static void EmitDelegation(string from, string to, string task, string? run)
    {
        if (!StdioMode) return;
        var fields = D(("from", from), ("to", to), ("task", task));
        if (run is not null) fields["run"] = run;
        WithConsole(() => EmitJson("delegation", fields), clearIndicator: false);
    }

    /// <summary>
    /// <c>delegation_end</c> (stdio/serve only): the sub-agent of <paramref name="run"/> is over, whatever the reason.
    /// <paramref name="status"/> is what it reported, or <c>cancelled</c>/<c>error</c>.
    /// </summary>
    internal static void EmitDelegationEnd(string from, string to, string run, string status)
    {
        if (!StdioMode) return;
        WithConsole(() => EmitJson("delegation_end", D(("from", from), ("to", to), ("status", status), ("run", run))), clearIndicator: false);
    }

    /// <summary>Show a delegation and emit <c>delegation</c>; <paramref name="flowId"/> pairs it with its <c>delegation_end</c>.</summary>
    public static void WriteDelegation(string fromAgent, string toAgent, string task, int truncLength = 800, string? flowId = null)
    {
        WithConsole(() =>
        {
            if (StdioMode)
            {
                EmitDelegation(fromAgent, toAgent, task, flowId);
            }
            else if (IsTui) { RenderTuiDelegation(fromAgent, toAgent, task, truncLength); }
            else
            {
                string truncTask = task.Length > truncLength ? task[..truncLength] + "..." : task;
                AnsiConsole.MarkupLine($"  [{C.Accent}]>>[/] [{C.Info}]{Esc(fromAgent)}[/] [{C.Muted}]->[/] [{C.Step}]{Esc(toAgent)}[/]");
                AnsiConsole.MarkupLine($"     [{C.Muted}]{Esc(truncTask)}[/]");
            }
        });

        HookWorker.Enqueue(new HookEvent
        {
            Event = "delegation",
            Agent = fromAgent,
            Summary = task.Length > truncLength ? task[..truncLength] + "..." : task,
            FlowId = flowId,
            Data = new() { ["to"] = toAgent },
            Timestamp = DateTimeOffset.UtcNow
        });
    }

    /// <summary>
    /// <c>file_changed</c> (stdio/serve only): a file under a watched root was created, modified,
    /// renamed or deleted while a tool call ran. Fields: <c>path</c> (full path), <c>change</c>
    /// (<c>created|modified|renamed|deleted</c>), <c>tool</c> (the most recent running tool, when known).
    /// </summary>
    public static void EmitFileChanged(string path, string change, string? tool)
    {
        if (!StdioMode) return;
        WithConsole(() => EmitJson("file_changed", D(("path", path), ("change", change), ("tool", tool))), clearIndicator: false);
    }

    /// <summary>Stdio-ONLY tool_call event (no TUI render, no hook enqueue) - used by the
    /// orchestrator's invocation site where rendering + hooks are already handled separately.
    /// Headless drivers (SDK / dynamic workflows) rely on this for tool counting. <paramref name="callId"/>
    /// is the provider's tool-call id (matches the later tool_result's callId) and
    /// <paramref name="args"/> the call arguments, emitted as a JSON string in <c>args</c>.</summary>
    public static void EmitToolCallStdio(string agent, string tool, string? callId = null, IDictionary<string, object?>? args = null)
    {
        if (!StdioMode) return;
        string? argsJson = null;
        if (args is { Count: > 0 })
        {
            try { argsJson = JsonSerializer.Serialize(args, _jsonOpts); }
            catch (Exception) { /* unserializable argument value: omit args, keep the event */ }
        }
        WithConsole(() => EmitJson("tool_call", D(("agent", agent), ("tool", tool), ("callId", callId), ("args", argsJson))));
    }

    public static void WriteToolCall(string agent, string tool, string? args = null)
    {
        WithConsole(() =>
        {
            if (StdioMode)
            {
                EmitJson("tool_call", D(("agent", agent), ("tool", tool), ("args", args)));
            }
            else if (IsTui) { RenderTuiToolCall(agent, tool, args); }
            else
            {
                AnsiConsole.MarkupLine($"  [{C.Muted}]--[/] [{C.Info}]{Esc(agent)}[/] [{C.Muted}]->[/] [{C.Accent}]{Esc(tool)}[/]");
            }
        });

        HookWorker.Enqueue(new HookEvent
        {
            Event = "tool_call",
            Agent = agent,
            Tool = tool,
            Args = args,
            Timestamp = DateTimeOffset.UtcNow
        });
    }

    public static void WriteToolResult(string agent, string summary)
    {
        WithConsole(() =>
        {
            if (StdioMode)
            {
                EmitJson("tool_result", D(("agent", agent), ("summary", summary)));
            }
            else if (Capturing) { CaptureToolResult(summary); }
            else if (IsTui) { RenderTuiToolResultSummary(agent, summary); }
            else
            {
                string clean = CollapseWhitespace(summary);
                if (clean.Length > 120) clean = clean[..120] + "...";
                AnsiConsole.MarkupLine($"     [{C.Muted}]{Esc(clean)}[/]");
            }
        });

        HookWorker.Enqueue(new HookEvent
        {
            Event = "tool_result",
            Agent = agent,
            Summary = summary,
            Timestamp = DateTimeOffset.UtcNow
        });

        // Deep-memory mid-turn activity: a streamed tool result is real progress, so mark the
        // gatherer dirty. Its timer-gated loop (reflectionAgent.pollIntervalSeconds) then reflects
        // on the next tick instead of waiting for the next USER turn - so a long autonomous turn
        // (many tool calls) is captured as it happens. No-op in standard mode; never fires when idle.
        ReflectionGatherer.Touch();
    }

    /// <summary>Render or emit a tool's full result. <paramref name="callId"/> (provider tool-call id)
    /// and <paramref name="isError"/> are added to the stdio tool_result event when known.</summary>
    public static void WriteToolResult(string agent, string tool, string fullResult, bool swarm = false,
        string? callId = null, bool isError = false)
    {
        //no need to display this unnecessary
        //TODO: We have to filter out .AIContent[] as there is currently no check for if the returned function content is a flat obj or not, update logic in agent orchestrators to check for dict etc
        if (fullResult.Length <= 0 || fullResult.Trim().Equals("Task marked as complete.", StringComparison.OrdinalIgnoreCase)
            || fullResult.Trim().Equals("Microsoft.Extensions.AI.AIContent[]", StringComparison.OrdinalIgnoreCase))
        {
            // Nothing worth displaying, but an ACP client still needs the call to finish.
            if (AcpSink is not null && callId is not null)
                EmitJson("tool_result", D(("agent", agent), ("tool", tool), ("result", ""), ("callId", callId), ("isError", isError ? true : null)));
            return;
        }

        // Collapsed sub-agent: fold the tool result into the buffered transcript (the hook
        // below still fires) instead of rendering a panel/merged line inline.
        if (Capturing) { CaptureToolResult($"{tool}: {Common.ExtractMcpText(fullResult)}"); return; }

        if (!StdioMode)
        {
            if (IsTui) { RenderTuiToolResultPanel(agent, tool, fullResult, swarm); return; }

            fullResult = Common.ExtractMcpText(fullResult);

            var display = fullResult.Length > 2000
                ? Esc(fullResult[..2000]) + "\n[dim]... truncated[/]"
                : Esc(fullResult);

            if (swarm)
            {
                display = fullResult.Length > 500
                    ? Esc(fullResult[..500]) + "\n[dim]... truncated[/]"
                    : Esc(fullResult);
            }

            var panel = new Panel($"[grey]{display}[/]")
            {
                Header = new PanelHeader($"[{C.Accent}] {Esc(tool)} [/]", Justify.Left),
                Border = BoxBorder.Rounded,
                BorderStyle = new Style(Color.Grey37),
                Padding = new Padding(2, 1),
                Expand = false
            };

            WriteRule();
            AnsiConsole.Write(panel);
            WriteRule();
            return;
        }
        EmitJson("tool_result", D(("agent", agent), ("tool", tool), ("result", fullResult),
            ("callId", callId), ("isError", isError ? true : null)));
    }

    /// <summary>Show an agent's completion signal and emit <c>task_complete</c> (with <paramref name="status"/> when known).</summary>
    public static void WriteTaskComplete(string agent, string summary, string? status = null)
    {
        WithConsole(() =>
        {
            if (StdioMode)
            {
                var done = D(("agent", agent), ("summary", summary));
                if (status is not null) done["status"] = status;
                EmitJson("task_complete", done);
            }
            else if (Capturing) { /* collapsed sub-agent: completion folded into the summary line */ }
            else if (IsTui) { RenderTuiTaskComplete(agent, summary); }
            else
            {
                AnsiConsole.MarkupLine($"  [{C.Success}]✓[/] [{C.Step}]{Esc(agent)}[/] [{C.Muted}]completed[/]  [{C.Info}]{Esc(summary)}[/]");
            }
        });

        HookWorker.Enqueue(new HookEvent
        {
            Event = "task_complete",
            Agent = agent,
            Summary = summary,
            Data = status is null ? null : new() { ["status"] = status },
            Timestamp = DateTimeOffset.UtcNow
        });
    }

    private static string Esc(string text) => Markup.Escape(text);

    /// <summary>Public Spectre-markup escaper for callers building themed markup strings to pass to
    /// <see cref="WriteMarkup"/> (e.g. command-output polish in CliCmdUtils). Escapes '[' / ']' in
    /// untrusted values (team/member names, task subjects) so they cannot inject markup tags.</summary>
    public static string EscapeMarkup(string? text) => Markup.Escape(text ?? "");

    /// <summary>Spectre <see cref="Style"/> built from the active theme Accent role, for prompt
    /// input + selection highlight styling. Handles hex, named, and "default" (mono theme) color
    /// strings; <paramref name="bold"/> adds bold decoration. Single source for prompt accenting.</summary>
    private static Style AccentStyle(bool bold = false)
        => Style.Parse(bold ? $"{C.Accent} bold" : C.Accent);

    /// <summary>Render one line of Markdown to Spectre markup for prompt titles / option labels,
    /// so questions and choices show styled bold/code/links instead of literal markdown. Falls back
    /// to bracket-escaping inside <see cref="Tui.TuiMarkdown.ToMarkup"/>, so it is injection-safe.</summary>
    private static string Md(string text) => Tui.TuiMarkdown.ToMarkup(text ?? "");

    private static string StripMarkup(string markup)
    {
        var result = System.Text.RegularExpressions.Regex.Replace(markup, @"\[/?[^\]]*\]", "");
        return result.Trim();
    }

    private static string CollapseWhitespace(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        return System.Text.RegularExpressions.Regex.Replace(text.Trim(), @"\s+", " ");
    }

    public static void FlushAndNewline()
    {
        WithConsole(() =>
        {
            if (StdioMode) return;
            Console.WriteLine();
            try { Console.Out.Flush(); } catch { /* ignore */ }
        });
    }

    public static void PrintHelp(string helpText)
    {
        if (StdioMode)
        {
            // The page and the chat bridges cannot run ! commands, so their help does not offer them.
            if (ServeMode.IsServing) helpText = string.Join('\n', helpText.Split('\n').Where(l => !l.TrimStart().StartsWith("!<command>", StringComparison.Ordinal)));
            WriteBody(helpText);
            return;
        }

        // Under the live-region driver, the multi-column Spectre grid paints below the
        // footer and gets clipped/desynced. Commit the help text through the driver using the
        // SAME visual language as /shortcuts (group titles + two-tone key/description columns),
        // so the two references read as one family instead of a single-color text wall.
        if (ViaDriver)
        {
            var helpRows = (helpText ?? "").Replace("\r\n", "\n").Split('\n').Select(raw => HelpLineMarkup(raw.TrimEnd())).ToList();
            if (TryLongPanel("Mux-Swarm \u2014 Command Reference", helpRows)) return;
            var lines = new List<string> { "", $"  [{C.Step}]\u2503[/] [{C.Step}]Mux-Swarm \u2014 Command Reference[/]" };
            lines.AddRange(helpRows);
            lines.Add("");
            CommitLinesToDriver(lines);
            return;
        }

        // Classic: the same two-tone treatment inside the rounded panel.
        var body = new StringBuilder();
        foreach (var raw in (helpText ?? "").Replace("\r\n", "\n").Split('\n'))
            body.AppendLine(HelpLineMarkup(raw.TrimEnd(), classic: true));
        var helpPanel = new Panel(new Markup(body.ToString().TrimEnd()))
            .Header($"[{C.Step}]Mux-Swarm \u2014 Command Reference[/]")
            .Border(BoxBorder.Rounded)
            .BorderStyle(new Style(Color.Grey35))
            .Padding(1, 0, 1, 0);
        AnsiConsole.Write(helpPanel);
    }

    /// <summary>
    /// Render one Help.HelpText line in the /shortcuts visual language: section headers (flush-
    /// left lines) as group titles, entry lines (2-space indent + a 2+ space key/description gap)
    /// as a two-tone key column + muted description, continuation/example lines fully muted.
    /// Pure presentation - the catalog string is the single source of truth and stays unchanged.
    /// </summary>
    internal static string HelpLineMarkup(string raw, bool classic = false)
    {
        string ind = classic ? "" : "  ";
        if (string.IsNullOrWhiteSpace(raw)) return "";
        // Section header: no leading whitespace ("Slash Commands", "CLI Flags", ...).
        if (raw[0] != ' ')
            return $"{ind}[{C.Step}]{Esc(raw)}[/]";
        string trimmed = raw.TrimStart();
        int indent = raw.Length - trimmed.Length;
        // Entry line: shallow indent + a 2+ space column gap => key + description columns.
        int gap = trimmed.IndexOf("  ", StringComparison.Ordinal);
        if (indent <= 2 && gap > 0)
        {
            string key = trimmed[..gap];
            string desc = trimmed[gap..].TrimStart();
            return $"{ind}  [{C.Prompt}]{Esc(key.PadRight(16))}[/][{C.Muted}]{Esc(desc)}[/]";
        }
        // Continuation / usage-example line: keep its own indentation, fully muted.
        return $"{ind}  [{C.Muted}]{Esc(trimmed)}[/]";
    }

    /// <summary>
    /// Render the keyboard-shortcut reference. Sourced entirely from the canonical
    /// <see cref="Tui.TuiCommands.Keys"/> catalog so it can never drift from the live key
    /// handlers or the /api/commands web endpoint. Grouped by context (prompt / turn / view).
    /// Honors stdio (plain text), the live driver (borderless block), and classic (panel).
    /// </summary>
    public static void PrintShortcuts()
    {
        string ContextTitle(string ctx) => ctx switch
        {
            "prompt" => "At the prompt (input line)",
            "turn"   => "During an agent turn",
            "view"   => "Transcript / expand view",
            "mouse"  => "Mouse (frame engine · /mouse buttons)",
            _         => ctx,
        };
        // The mouse group is listed while the buttons preset is active (the default); under
        // wheel/off it is elided with a one-line pointer so the reference matches what the
        // user's clicks will actually do.
        bool mouseLive = FrameEngineEnabled && string.Equals(MouseTracking, "buttons", StringComparison.OrdinalIgnoreCase);
        var order = mouseLive
            ? new[] { "prompt", "turn", "view", "mouse" }
            : new[] { "prompt", "turn", "view" };
        string mouseHint = FrameEngineEnabled
            ? $"Mouse: preset '{MouseTracking}' - /mouse buttons enables click/double-click/triple-click/drag"
            : "Mouse: full control available in the frame engine (/set renderEngine frame, then /mouse buttons)";

        // Plain text for stdio.
        if (StdioMode)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Keyboard Shortcuts");
            foreach (var ctx in order)
            {
                sb.AppendLine();
                sb.AppendLine(ContextTitle(ctx));
                foreach (var k in Tui.TuiCommands.Keys)
                    if (k.Context == ctx)
                        sb.AppendLine($"  {k.Keys,-14}{k.Desc}");
            }
            if (!mouseLive) { sb.AppendLine(); sb.AppendLine(mouseHint); }
            WriteBody(sb.ToString().TrimEnd());
            return;
        }

        // Live driver: borderless block committed into native scrollback.
        if (ViaDriver)
        {
            var keyRows = new List<string>();
            foreach (var ctx in order)
            {
                if (keyRows.Count > 0) keyRows.Add("");
                keyRows.Add($"  [{C.Step}]{Esc(ContextTitle(ctx))}[/]");
                foreach (var k in Tui.TuiCommands.Keys)
                    if (k.Context == ctx)
                        keyRows.Add($"    [{C.Prompt}]{Esc(k.Keys.PadRight(14))}[/][{C.Muted}]{Esc(k.Desc)}[/]");
            }
            if (!mouseLive) { keyRows.Add(""); keyRows.Add($"  [{C.Muted}]{Esc(mouseHint)}[/]"); }
            if (TryLongPanel("Keyboard Shortcuts", keyRows)) return;
            var lines = new List<string> { "", $"  [{C.Step}]\u2503[/] [{C.Step}]Keyboard Shortcuts[/]", "" };
            lines.AddRange(keyRows);
            lines.Add("");
            CommitLinesToDriver(lines);
            return;
        }

        // Classic: a rounded panel.
        var body = new StringBuilder();
        bool firstGroup = true;
        foreach (var ctx in order)
        {
            if (!firstGroup) body.AppendLine();
            firstGroup = false;
            body.AppendLine($"[{C.Step}]{Esc(ContextTitle(ctx))}[/]");   // classic panel gets the same conditional groups
            body.AppendLine($"[{C.Muted}]────────────────────────────────────[/]");
            foreach (var k in Tui.TuiCommands.Keys)
                if (k.Context == ctx)
                    body.AppendLine($"  [{C.Prompt}]{Esc(k.Keys.PadRight(14))}[/][{C.Muted}]{Esc(k.Desc)}[/]");
        }
        if (!mouseLive) body.AppendLine().AppendLine($"[{C.Muted}]{Esc(mouseHint)}[/]");

        var shortcutsPanel = new Panel(new Markup(body.ToString().TrimEnd()))
            .Header($"[{C.Step}]Mux-Swarm — Keyboard Shortcuts[/]")
            .Border(BoxBorder.Rounded)
            .BorderStyle(new Style(Color.Grey35))
            .Padding(1, 1)
            .Expand();
        AnsiConsole.Write(shortcutsPanel);
    }
}


/// <summary>
/// Interactive render mode for <see cref="MuxConsole"/> (v0.11.0). Distinct from the
/// stdio/serve NDJSON path, which is selected by <see cref="MuxConsole.StdioMode"/> and
/// always takes precedence.
/// </summary>
public enum RenderMode
{
    /// <summary>NDJSON line protocol for --stdio / --serve. Byte-identical, machine-parseable.</summary>
    Stdio,

    /// <summary>Full-screen live renderer (interactive default on a capable terminal).</summary>
    Tui,

    /// <summary>Pre-v0.11.0 line-by-line renderer (opt-out and non-capable-terminal fallback).</summary>
    Classic
}
