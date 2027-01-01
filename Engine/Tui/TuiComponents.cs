namespace MuxSwarm.Engine.Tui;

/// <summary>
/// Pure builders that turn render events (session header, tool call/result, diff,
/// delegation, status footer, etc.) into lists of Spectre-compatible markup lines for the
/// <see cref="TuiDriver"/> to commit into scrollback or pin in the live region. No console
/// I/O and no Spectre objects, so every component's layout is unit-testable. Colors mirror
/// the palette used by the classic renderer for visual continuity.
/// </summary>
internal static class TuiComponents
{
    // Palette: foreground accent/semantic roles AND the background shades (card/input/diff fills)
    // resolve from the ACTIVE theme (Theme.cs) so /theme fully recolors the live footer/badges/panels
    // and the docked band. Remaining structural fg (Dim/Border/badge tints/gutter/lane colors below)
    // stay fixed UI semantics. Default theme reproduces the prior palette + shades exactly.
    public static string Accent  => Theme.Active.Accent;
    public static string Agent   => Theme.Active.Agent;
    public static string Ok      => Theme.Active.Success;
    public static string Warn    => Theme.Active.Warning;
    public static string Err     => Theme.Active.Error;
    public static string Muted   => Theme.Active.Muted;
    public const string Dim     = "#5A5A5A";
    public static string Text    => Theme.Active.Prompt;
    public const string Plan    = "#B48EAD";
    public const string Ultra   = "#D08770";
    public const string Giga    = "#B48EAD";
    public static string DiffAdd => Theme.Active.Success;
    public static string DiffDel => Theme.Active.Error;
    public const string Border  = "#3A3A3A";
    // Calm "working" cyan for the thinking/spinner line (NOT Warn - orange reads as an error).
    public static string Think => RegionStyle.Color("thinking.fg");
    // Dim blue fill for the cached portion of the context meter (vs the bright live portion).
    public const string CacheFill = "#3E5A6E";
    // Elevated "card" body fill (GitHub-dark canvas-subtle feel) so tool/diff panels read as a
    // solid block distinct from the airy prose on the terminal's base background. Themed (v0.12.1).
    // Content background fills (card/diff/code). When ContentBackgrounds is false these resolve to
    // "default" -> ResolveColor returns null -> NO background SGR is emitted, so the terminal's own
    // (possibly translucent/glassy) background shows through. Foreground + layout are unchanged
    // (bg tags are zero visible width). InputBg + cursor/badge fills are intentionally NOT gated
    // here (input has its own inputHighlight toggle; cursor/mode fills are functional, not chrome).
    public static bool ContentBackgrounds { get; set; } = true;
    private static string Bg(string role) => ContentBackgrounds ? role : "default";
    public static string CardBg  => Bg(Theme.Active.CardBg);
    public static string InputBg => Theme.Active.InputBg;   // shade behind the compose field (gated by inputHighlight)
    // Diff line backgrounds: faint green/red bands + a neutral context fill on the card.
    public static string DiffAddBg => Bg(Theme.Active.DiffAddBg);
    public static string DiffDelBg => Bg(Theme.Active.DiffDelBg);
    public static string DiffHunkBg => Bg(Theme.Active.DiffHunkBg);
    public const string GutterFg = "#5A6675"; // line-number gutter (dim slate)

    /// <summary>
    /// Per-agent lane tints (stable, readable) used to gutter sub-agent / swarm-specialist
    /// transcript lines so the eye can follow one agent's stream in a dense multi-agent run.
    /// </summary>
    public static readonly string[] AgentLane =
    {
        "#7FB3D5", "#82C49B", "#C9A26B", "#B49ACA", "#6FBFB8", "#D49AA6", "#9DB668", "#C58F8F",
    };

    /// <summary>Stable agent-&gt;lane-color map (deterministic by name, never random per run).</summary>
    public static string AgentTint(string? agent)
    {
        var n = (agent ?? "").Trim();
        if (n.Length == 0) return Agent;
        uint h = 2166136261u;
        foreach (char c in n) { h ^= c; h *= 16777619u; }
        return AgentLane[(int)(h % (uint)AgentLane.Length)];
    }

    /// <summary>
    /// Prefix a built transcript line with a colored lane bar (sub-agent attribution). The
    /// line's leading indent (two spaces) is replaced by "&#x258e; " in the agent's tint so the
    /// gutter aligns with the rest of the transcript. No-op when <paramref name="tintHex"/> is null.
    /// </summary>
    public static string Gutter(string line, string? tintHex)
    {
        if (string.IsNullOrEmpty(tintHex) || string.IsNullOrEmpty(line)) return line;
        // Lines from these builders lead with two spaces; swap the first space for a tinted bar
        // (keeps the second space + any deeper indent so nested rows stay aligned).
        if (line.StartsWith("  "))
            return $"[{tintHex}]\u258e[/]" + line[1..];
        return $"[{tintHex}]\u258e[/] " + line;
    }

    /// <summary>
    /// Lay out submitted display text within usable columns. The first-row accent gutter and
    /// every continuation align the body at column two, preserving explicit breaks and indentation.
    /// A leading blank line separates turns; attachment labels remain display-only.
    /// </summary>
    public static List<string> UserEcho(string line, int width = int.MaxValue)
    {
        int w = Math.Max(1, width);
        int prefixWidth = w >= 4 ? 2 : 0; // leave room for a wide grapheme in tiny viewports
        var rows = new List<string> { "" };
        string display = ComposeAttachments.SafeText((line ?? "").Replace("\r\n", "\n").Replace('\r', '\n'));
        // userMessage.style bubble: the message in a rounded outline that hugs the text ("  ╭───╮ / │ hi │ / ╰───╯").
        if (RegionStyle.Choice("userMessage.style") == "bubble" && w >= 12)
        {
            var body = TuiMarkup.WrapPlain(display, w - 6).ToList();
            int inner = Math.Max(1, body.Max(b => TuiMarkup.Width(b)));
            string b = RegionStyle.Color("userMessage.barFg");
            rows.Add($"  [{b}]\u256d{new string('\u2500', inner + 2)}\u256e[/]");
            foreach (string text in body)
                rows.Add($"  [{b}]\u2502[/] [{RegionStyle.Color("userMessage.fg")}]{Esc(text)}[/]{new string(' ', inner - TuiMarkup.Width(text))} [{b}]\u2502[/]");
            rows.Add($"  [{b}]\u2570{new string('\u2500', inner + 2)}\u256f[/]");
            return rows;
        }
        foreach (string body in TuiMarkup.WrapPlain(display, Math.Max(1, w - prefixWidth)))
        {
            string prefix = prefixWidth == 0 ? "" : rows.Count == 1 ? $"[{RegionStyle.Color("userMessage.barFg")}]{RegionStyle.Glyph("userMessage.bar")}[/] " : "  ";
            // A one-column viewport cannot represent a wide grapheme; clip only that display row.
            string fitted = TuiMarkup.Width(body) <= w - prefixWidth ? body : Trunc(body, w - prefixWidth);
            rows.Add($"{prefix}[{RegionStyle.Color("userMessage.fg")}]{Esc(fitted)}[/]");
        }
        return rows;
    }

    /// <summary>Braille spinner frames for the live "thinking/working" indicator
    /// (Claude-Code feel): a single dot-wheel that pulses. Advanced by the driver each
    /// repaint. Used only as a fallback when the status text does not already carry its
    /// own leading spinner glyph (the ThinkingIndicator bakes one in).</summary>
    public static readonly string[] ThinkFrames =
        { "\u2802", "\u2806", "\u2826", "\u2836", "\u2837", "\u2827", "\u2807", "\u2803" };

    /// <summary>Distinct spinner for delegated sub-agents - a rotating half-circle, set apart
    /// from the main agent's Braille dots so concurrent sub-agent activity reads as its own lane.</summary>
    public static readonly string[] SubAgentFrames =
        { "\u25D0", "\u25D3", "\u25D1", "\u25D2" };   // half-circle: left, top, right, bottom

    /// <summary>The single glyph used for BOTH the live pulsing dot and the static "done" dot, so
    /// the only signal is motion (alive) vs stillness (done). One fixed width-1 glyph: the pulse is
    /// a BRIGHTNESS animation (dim -> normal -> bold -> normal), never a glyph-shape change, so the
    /// rendered row width can never oscillate (the earlier ·/•/● frames were East-Asian-Width
    /// "Ambiguous" and rendered 1- or 2-cells inconsistently across terminals, leaving far-right
    /// residue as the dot pulsed). Rides the shared ~100ms ticker frame.</summary>
    public const string PulseGlyph = "\u25CF";   // ● - width-1 in our model AND the static done dot

    // Brightness cycle applied to the pulse glyph. Spectre decorations dim/bold change WEIGHT, not
    // width, so every frame is exactly one cell wide regardless of terminal.
    private static readonly string[] PulseDecos = { "dim", "", "bold", "" };

    /// <summary>The pulsing-dot cell for <paramref name="frame"/> (safe for any int incl. negative):
    /// the fixed glyph. Callers colour it; use <see cref="PulsingDot"/> for the breathing effect.</summary>
    public static string PulseDot(int frame) => PulseGlyph;

    /// <summary>Fully-styled pulsing dot in <paramref name="colorRole"/>: a fixed-width breathing dot
    /// (dim/normal/bold cycle) for the live lane head. <paramref name="frame"/> is safe for any int.</summary>
    public static string PulsingDot(int frame, string colorRole, string? glyph = null)
    {
        string deco = PulseDecos[((frame % PulseDecos.Length) + PulseDecos.Length) % PulseDecos.Length];
        string style = string.IsNullOrEmpty(deco) ? colorRole : $"{colorRole} {deco}";
        return $"[{style}]{glyph ?? PulseGlyph}[/]";
    }

    // Tool-card style lookups (toolCard region). Card backgrounds stay gated by ContentBackgrounds.
    private static string CardDot => RegionStyle.Glyph("toolCard.dot");
    private static string CardOk => $"[{RegionStyle.Color("toolCard.okFg")}]{RegionStyle.Glyph("toolCard.ok")}[/]";
    private static string CardErr => $"[{RegionStyle.Color("toolCard.errorFg")}]{RegionStyle.Glyph("toolCard.error")}[/]";
    private static string CardLabel => RegionStyle.Color("toolCard.labelFg");
    private static string CardResult => $"[{Dim}]{RegionStyle.Glyph("toolCard.result")}[/]";
    // The result on the SAME row as its tool (merged line) reads as a continuation, so it gets an arrow; the hook
    // glyph above only reads right on its own row under the call. A theme that styled only toolCard.result keeps
    // that glyph inline too.
    private static string CardResultInline => $"[{Dim}]{RegionStyle.Glyph(
        RegionStyle.IsSet("toolCard.resultInline") || !RegionStyle.IsSet("toolCard.result") ? "toolCard.resultInline" : "toolCard.result")}[/]";
    private static string CardBand => Bg(RegionStyle.Color("toolCard.bg"));

    /// <summary>True if <paramref name="s"/> already begins with a Braille spinner glyph
    /// (U+2800..U+28FF), optionally after leading whitespace. The ThinkingIndicator composes
    /// its own spinner into the status text, so we must not prepend a second one.</summary>
    private static bool HasLeadingSpinner(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        int i = 0;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        // Compare the frame as the caller's text was normalized (CollapseWs: trimmed, whitespace runs
        // collapsed), or frames with spaces such as "[=  ]" never match and a second spinner is added.
        if (ThinkingIndicator.ExtensionFrames is { } custom && custom.Any(f => s.AsSpan(i).StartsWith(CollapseWs(f), StringComparison.Ordinal)))
            return true;   // an extension spinner frame (ExtensionRegistry) leads the text
        return i < s.Length && s[i] >= '\u2800' && s[i] <= '\u28FF';
    }

    /// <summary>
    /// Claude-style working indicator: a single Braille spinner + dimmed italic status text
    /// (e.g. "\u2836 Conjuring\u2026"). The live ThinkingIndicator already bakes a Braille
    /// spinner into the status text, so when one is present we just style it and do NOT add a
    /// second glyph (fixes the double-icon). When absent (e.g. bare/empty text), a fallback
    /// spinner cell selected by <paramref name="frame"/> is prepended so the line still animates.
    /// Pure + width-agnostic.
    /// </summary>
    public static string ThinkingLine(string text, int frame)
    {
        string body = string.IsNullOrWhiteSpace(text) ? "Working\u2026" : CollapseWs(text);
        // Calm Think color (never the amber Warn) so the working indicator reads as quiet
        // activity, not an alert.
        if (HasLeadingSpinner(body))
            return $"  [{Think} italic]{Esc(body)}[/]";
        var frames = ThinkingIndicator.ExtensionFrames ?? ThinkFrames;
        string spin = Esc(frames[((frame % frames.Count) + frames.Count) % frames.Count]);
        return $"  [{Think}]{spin}[/] [{Think} italic]{Esc(body)}[/]";
    }

    /// <summary>
    /// The reverse-incremental-history-search prompt row (Ctrl+R), rendered above the input box
    /// in the readline/bash style: <c>(reverse-i-search)`query': matched line</c>. When nothing
    /// matches yet the match slot reads <c>(failed)</c> so the user knows to refine the query.
    /// </summary>
    public static string ReverseSearchRow(string query, string? match, int width)
    {
        string q = Esc(query ?? "");
        string label = $"(reverse-i-search)`{q}': ";
        if (string.IsNullOrEmpty(match))
            return $"  [{Accent}]{label}[/][{Dim}](no match)[/]";
        int room = Math.Max(8, width - TuiMarkup.Width(label) - 2);
        return $"  [{Accent}]{label}[/][{Text}]{Esc(Trunc(match, room))}[/]";
    }

    /// <summary>Compact token count: 30000 -> "30k", 1500 -> "1.5k", &lt;1000 stays exact.</summary>
    private static string Fmt(uint n)
        => n >= 1000 ? (n % 1000 == 0 ? $"{n / 1000}k" : $"{n / 1000.0:0.0}k") : n.ToString();

    /// <summary>Compact m:ss / h:mm:ss clock for the loop-clock badge (no leading "0:" hours).</summary>
    private static string ClockMS(TimeSpan t)
        => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    /// <summary>Coarse session-timer label: "12m", "1h 04m" (no seconds - it is a slow wall clock).</summary>
    private static string ClockHM(TimeSpan t)
        => t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{t.Minutes}m";

    /// <summary>Short duration for the idle last-turn chip: "12s" under a minute, m:ss above.</summary>
    private static string ShortDur(TimeSpan t)
        => t.TotalSeconds < 60 ? $"{Math.Max(0, (int)Math.Round(t.TotalSeconds))}s" : ClockMS(t);

    private static string Esc(string s) => Spectre.Console.Markup.Escape(s ?? "");

    // Selected-row chevron of the slash palette and the completion previews (palette region).
    internal static string PaletteSel => $"[{RegionStyle.Color("palette.selectedFg")}]{RegionStyle.Glyph("palette.selected")}[/]";

    /// <summary>Markup tag body for streamed reasoning text (<c>reasoning.fg</c> + <c>reasoning.italic</c>).</summary>
    public static string ReasoningStyle =>
        RegionStyle.Flag("reasoning.italic") ? RegionStyle.Color("reasoning.fg") + " italic" : RegionStyle.Color("reasoning.fg");

    /// <summary>The answer block's lead marker in place of the 2-col indent ("  ● "), per <c>answer.lead</c>.</summary>
    public static string AnswerLead => $"  [{RegionStyle.Color("answer.leadFg")}]{RegionStyle.Glyph("answer.lead")}[/] ";

    /// <summary>The toast row: mark + truncated text, per the <c>toast</c> region.</summary>
    public static string Toast(string text, int width) =>
        $"  [{RegionStyle.Color("toast.markFg")}]{RegionStyle.Glyph("toast.mark")}[/] [{RegionStyle.Color("toast.fg")}]{Esc(TuiMarkup.TruncatePlain(text, Math.Max(1, width - 4)))}[/]";

    private static string CollapseWs(string s)
        => string.IsNullOrEmpty(s) ? "" : System.Text.RegularExpressions.Regex.Replace(s.Trim(), @"\s+", " ");

    private static string Trunc(string s, int max)
        => TuiMarkup.TruncatePlain(s ?? "", max);

    /// <summary>
    /// Fixed-width sliding window over <paramref name="s"/> for hover-marquee rows: text at or
    /// under the budget is returned whole (no motion); longer text scrolls by
    /// <paramref name="offset"/> characters, wrapping through a "  \u00b7  " separator so the
    /// head follows the tail. Pure - the caller owns the tick that advances the offset.
    /// </summary>
    internal static string Marquee(string s, int budget, int offset)
    {
        s ??= "";
        if (budget <= 0) return "";
        if (offset <= 0 || TuiMarkup.Width(s) <= budget) return Trunc(s, budget);
        string loop = s + "  \u00b7  ";
        int at = offset % loop.Length;
        var sb = new System.Text.StringBuilder(budget + 2);
        int i = at;
        while (TuiMarkup.Width(sb.ToString()) < budget)
        {
            sb.Append(loop[i]);
            i = (i + 1) % loop.Length;
        }
        return sb.ToString();
    }

    /// <summary>Max candidate rows shown at once in an autocomplete preview window.</summary>
    public const int PreviewWindow = 8;

    /// <summary>
    /// Compute the [start,end) slice of a candidate list to render so that <paramref name="selected"/>
    /// stays visible inside an 8-row window: the window scrolls as the selection moves past the
    /// top/bottom edge. Returns the window start index (end = min(count, start+PreviewWindow)).
    /// </summary>
    public static int WindowStart(int count, int selected, int window = PreviewWindow)
    {
        if (count <= window || selected < 0) return 0;
        // Keep selection within the window; clamp so we never scroll past the last full page.
        int start = selected - window / 2;
        if (start < 0) start = 0;
        if (start > count - window) start = count - window;
        return start;
    }

    /// <summary>Normalize CRLF and strip trailing blank lines so bordered cards (diff/result)
    /// don't render a stack of empty interior rows before their closing border.</summary>
    private static int MarkupWidthOf(string markup) => TuiMarkup.MarkupWidth(markup);

    private static string TrimTrailingBlankLines(string s)
    {
        var norm = (s ?? "").Replace("\r\n", "\n").TrimEnd('\n');
        return norm;
    }

    /// <summary>Session header card (committed once when an interactive TUI loop starts); empty when the
    /// <c>header.show</c> style is off.</summary>
    public static List<string> SessionHeader(string agent, string model, string provider, int toolCount = 0)
    {
        if (!RegionStyle.Flag("header.show")) return new();
        string accent = RegionStyle.Color("header.accent");
        if (RegionStyle.PlainGlyph("header.template") is { Length: > 0 } template)
        {
            // Placeholders filled with escaped values; the rest of the template is plain text in the accent colour.
            string text = Esc(template)
                .Replace("{agent}", $"[/][{Agent}]{Esc(agent)}[/][{accent}]")
                .Replace("{model}", $"[/][{Text}]{Esc(model)}[/][{accent}]")
                .Replace("{provider}", $"[/][{Muted}]{Esc(provider)}[/][{accent}]")
                .Replace("{tools}", toolCount > 0 ? $"{toolCount} tool{(toolCount == 1 ? "" : "s")}" : "");
            string row = $"[{accent}]{text}[/]";
            if (RegionStyle.Choice("header.frame") == "box")
            {
                int inner = MarkupWidthOf(row) + 2;
                string b = RegionStyle.Color("header.accent");
                return new()
                {
                    "",
                    $"  [{b}]\u256d{new string('\u2500', inner)}\u256e[/]",
                    $"  [{b}]\u2502[/] {row} [{b}]\u2502[/]",
                    $"  [{b}]\u2570{new string('\u2500', inner)}\u256f[/]",
                };
            }
            return new() { "", $"  [{accent}]{RegionStyle.Glyph("header.mark")}[/] {row}" };
        }
        // Trailing tool-count badge (folded in from the old standalone "N tools available"
        // line): a dim "N tools" chip on the session header row. Hidden when count <= 0.
        string toolsBadge = toolCount > 0
            ? $"  [{Dim}]\u00b7[/]  [{Ok}]{toolCount} tool{(toolCount == 1 ? "" : "s")}[/]"
            : "";
        return new()
        {
            "",
            $"  [{accent}]{RegionStyle.Glyph("header.mark")}[/] [{accent}]session[/]  [{Dim}]\u00b7[/]  [{Agent}]{Esc(agent)}[/]  [{Dim}]\u00b7[/]  [{Text}]{Esc(model)}[/]  [{Dim}]\u00b7[/]  [{Muted}]{Esc(provider)}[/]{toolsBadge}"
        };
    }

    /// <summary>One width-bounded agent-name row with a trailing rule, plus a blank turn delimiter.</summary>
    public static List<string> TurnHeader(string agent, int width)
    {
        int w = Math.Max(1, width);
        string indent = w >= 4 ? "  " : "";
        string label = Trunc($"{RegionStyle.PlainGlyph("agentHeader.mark")} {CollapseWs(ComposeAttachments.SafeText(agent ?? ""))}", w - indent.Length);
        int remaining = Math.Max(0, w - indent.Length - TuiMarkup.Width(label));
        string rule = remaining > 0
            ? $" [{RegionStyle.Color("agentHeader.ruleFg")}]{Esc(string.Concat(Enumerable.Repeat(RegionStyle.PlainGlyph("agentHeader.rule"), remaining - 1)))}[/]"
            : "";
        return new() { "", $"{indent}[{RegionStyle.Color("agentHeader.fg")}]{Esc(label)}[/]{rule}" };
    }

    /// <summary>Tool-call line: a running glyph, a human ACTION label (verb-derived from the tool
    /// id so it reads "Running command" not "ReplShellMcp_execute_command_async"), and a compact
    /// arg hint. Falls back to a humanized name then "Working" - never a raw identifier.</summary>
    public static List<string> ToolCall(string tool, string? args) => ToolCall(tool, args, -1);

    /// <summary>Tool-call line; when <paramref name="frame"/> &gt;= 0 the head dot PULSES (live
    /// in-flight call), else a static running dot (committed/flushed line). Action label as above.</summary>
    public static List<string> ToolCall(string tool, string? args, int frame)
    {
        string hint = string.IsNullOrWhiteSpace(args)
            ? ""
            : $" [{Dim}]({Esc(Trunc(CollapseWs(args!), 56))})[/]";
        string pending = RegionStyle.Color("toolCard.pendingFg");
        string dot = frame >= 0 ? PulsingDot(frame, pending, CardDot) : $"[{pending}]{CardDot}[/]";
        return ToolLine(dot, $"[{CardLabel}]{Esc(ToolActionLabel.Describe(tool))}[/]{hint}");
    }

    /// <summary>
    /// A tool line in the <c>toolCard.style</c> layout: <c>bullet</c> (stock "  ● label"), <c>gutter</c> (one
    /// prefix glyph, then the status glyph: "┊ ● label") or <c>box</c> (the line framed in a one-row card
    /// "╭ ● label ╮"-style with side rails). <paramref name="body"/> is the markup after the status glyph.
    /// </summary>
    private static List<string> ToolLine(string glyph, string body)
    {
        switch (RegionStyle.Choice("toolCard.style"))
        {
            case "gutter":
                return new() { $"  [{RegionStyle.Color("toolCard.railFg")}]{RegionStyle.Glyph("toolCard.gutter")}[/] {glyph} {body}" };
            case "box":
            {
                string rail = RegionStyle.Color("toolCard.railFg");
                return new() { $"  [{rail}]{RegionStyle.Glyph("toolCard.boxLeft")}[/] {glyph} {body} [{rail}]{RegionStyle.Glyph("toolCard.boxRight")}[/]" };
            }
            default:
                return new() { $"  {glyph} {body}" };
        }
    }

    /// <summary>
    /// Tool call + its compact result merged into ONE line (density win on command-heavy
    /// turns): a completed glyph, tool name + arg hint, then the first informative result
    /// line and a "(+N lines)" hint. Used when a call resolves to a short, non-error,
    /// non-diff result; otherwise the call and result render as separate blocks.
    /// </summary>
    public static List<string> ToolCallResultMerged(string tool, string? args, string resultText, bool error = false, bool expandable = false)
        => ToolCallResultMerged(tool, args, resultText, error, expandable, -1);

    /// <summary>As above; when <paramref name="frame"/> &gt;= 0 the OK head dot pulses (the most-
    /// recent completed call, held in the live region) - the red failure glyph never pulses.</summary>
    public static List<string> ToolCallResultMerged(string tool, string? args, string resultText, bool error, bool expandable, int frame)
        => ToolCallResultMerged(tool, args, resultText, error, expandable, frame, 0, out _);

    /// <summary>
    /// As above with a width-aware result budget: when <paramref name="width"/> &gt; 0 the picked
    /// result line (usually the "Command:" line) may use roughly two wrapped rows of the usable
    /// columns before truncating, instead of the legacy fixed 90-char cap - so a long command is
    /// fully readable on a wide terminal. <paramref name="clipped"/> reports whether the display
    /// still had to truncate; callers use it to arm the Ctrl+E expandable card so the full text is
    /// always reachable ("show the full cmd or be expandable"). Width 0 keeps the legacy cap.
    /// </summary>
    public static List<string> ToolCallResultMerged(string tool, string? args, string resultText, bool error, bool expandable, int frame, int width, out bool clipped)
    {
        var lines = (resultText ?? "").Replace("\r\n", "\n").Split('\n')
            .Where(l => l.Trim().Length > 0).ToArray();
        string first = "";
        int more = 0;
        clipped = false;
        if (lines.Length > 0)
        {
            // For OK results prefer the "Command:" line (skip async "Job ID:" bookkeeping);
            // for failures surface the most informative error line instead.
            int pick;
            if (error)
            {
                // Prefer the most specific failure line (STDERR body / "not recognized" /
                // "command not found") over a generic "Status: failed" preamble line.
                pick = Array.FindIndex(lines, l =>
                {
                    var t = l.TrimStart();
                    return t.StartsWith("STDERR", StringComparison.OrdinalIgnoreCase)
                        || t.Contains("not recognized", StringComparison.OrdinalIgnoreCase)
                        || t.Contains("command not found", StringComparison.OrdinalIgnoreCase)
                        || t.Contains("no such file", StringComparison.OrdinalIgnoreCase);
                });
                if (pick < 0)
                    pick = Array.FindIndex(lines, l =>
                    {
                        var t = l.TrimStart();
                        return t.Contains("error", StringComparison.OrdinalIgnoreCase)
                            || t.Contains("failed", StringComparison.OrdinalIgnoreCase);
                    });
            }
            else
            {
                pick = Array.FindIndex(lines, l =>
                    l.TrimStart().StartsWith("Command:", StringComparison.OrdinalIgnoreCase));
            }
            if (pick < 0) pick = 0;
            // Result-line budget: legacy fixed 90 when no width is supplied; otherwise about two
            // wrapped rows of the usable columns (never below 90). Downstream renderers wrap
            // collapsed entries rather than clipping, so a budgeted line is fully visible.
            int budget = width > 0 ? Math.Max(90, width * 2) : 90;
            string full = CollapseWs(lines[pick]);
            first = Trunc(full, budget);
            clipped = TuiMarkup.Width(full) > budget;
            more = lines.Length - 1;
        }
        string hint = string.IsNullOrWhiteSpace(args)
            ? ""
            : $" [{Dim}]({Esc(Trunc(CollapseWs(args!), 48))})[/]";
        // The line-count hint doubles as the expand affordance (Claude Code's "(ctrl+o to
        // expand)" pattern). It shows when the result is large enough to be expandable OR when
        // the single result line had to be truncated (the caller arms the expandable card).
        string moreHint = (expandable && more > 0)
            ? $" [{Dim}](+{more} line{(more == 1 ? "" : "s")}, ctrl+e expand)[/]"
            : (clipped ? $" [{Dim}](ctrl+e expand)[/]" : "");
        // Failed calls get a red glyph + a dim "failed" tag so a non-zero result never reads
        // as success (the old path always painted a green dot regardless of exit status).
        // Most-recent completed OK call (frame>=0, held live) pulses; failures + flushed lines static.
        string okFg = RegionStyle.Color("toolCard.okFg");
        string glyph = error
            ? CardErr
            : (frame >= 0 ? PulsingDot(frame, okFg, CardDot) : $"[{okFg}]{CardDot}[/]");
        string failTag = error ? $" [{RegionStyle.Color("toolCard.errorFg")}]failed[/]" : "";
        string head = $"[{CardLabel}]{Esc(tool)}[/]{hint}{failTag}";
        if (first.Length == 0) return ToolLine(glyph, head);
        string result = $"[{Muted}]{Esc(first)}[/]{moreHint}";
        // toolCard.layout: "merged" (default) keeps the result on the call's row after an inline arrow; "stacked"
        // puts it on its own row under the call, led by the result hook, which then stems from the call above.
        if (RegionStyle.Choice("toolCard.layout") == "stacked")
            return [ToolLine(glyph, head)[0], ResultLine($"{CardResult} {result}")];
        return ToolLine(glyph, $"{head}  {CardResultInline} {result}");
    }

    /// <summary>
    /// The result row of a stacked tool card: the same left prefix as <see cref="ToolLine"/> for the current
    /// <c>toolCard.style</c> (so gutter/box rails continue down), then the body indented under the call's label.
    /// </summary>
    private static string ResultLine(string body)
    {
        switch (RegionStyle.Choice("toolCard.style"))
        {
            case "gutter":
                return $"  [{RegionStyle.Color("toolCard.railFg")}]{RegionStyle.Glyph("toolCard.gutter")}[/]   {body}";
            case "box":
            {
                string rail = RegionStyle.Color("toolCard.railFg");
                return $"  [{rail}]{RegionStyle.Glyph("toolCard.boxLeft")}[/]   {body} [{rail}]{RegionStyle.Glyph("toolCard.boxRight")}[/]";
            }
            default:
                return $"    {body}";
        }
    }

    /// <summary>Collapsed one-line tool result (Claude-Code style: first line + "(+N lines)").</summary>
    public static List<string> ToolResultCompact(string text)
    {
        var lines = (text ?? "").Replace("\r\n", "\n").Split('\n')
            .Where(l => l.Trim().Length > 0).ToArray();
        if (lines.Length == 0) return new();
        // Prefer the most informative line: shell/REPL dispatches lead with bookkeeping ("Job ID:"
        // GUID or "Status:"), so surface the line that shows WHAT actually ran instead (Claude-Code
        // style) - "Command:" for async shell jobs. (The Python REPL no longer emits a "Code:" line;
        // the code is shown to the user in the expanded card, so the collapsed line falls back to the
        // Status line - the legacy "Code:" match is kept only for any older buffered output.)
        int pick = Array.FindIndex(lines, l =>
        {
            var t = l.TrimStart();
            return t.StartsWith("Command:", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("Code:", StringComparison.OrdinalIgnoreCase);
        });
        if (pick < 0) pick = 0;
        string first = Trunc(CollapseWs(lines[pick]), 110);
        int more = lines.Length - 1;
        string moreHint = more > 0 ? $" [{Dim}](+{more} line{(more == 1 ? "" : "s")})[/]" : "";
        return new() { $"    {CardResult} [{Muted}]{Esc(first)}[/]{moreHint}" };
    }

    /// <summary>
    /// Collapsed one-line summary for a finished delegated sub-agent (Claude-Code Task style):
    /// a triangle glyph, the agent name in its lane tint, an optional status glyph, and a
    /// "(N lines, M tools — ctrl+o expand)" hint. The full transcript is retained expandable by
    /// the driver. <paramref name="status"/> is the signal_task_complete status when known.
    /// </summary>
    public static string SubAgentCollapsed(string agent, string? status, int lines, int tools, string tintHex)
    {
        string stat = (status ?? "").Trim().ToLowerInvariant();
        string glyph = stat switch
        {
            "success" or "complete" or "completed" or "done" => $"[{Ok}]{RegionStyle.Glyph("delegation.done")}[/]",
            "failure" or "failed" or "error"                 => $"[{Err}]{RegionStyle.Glyph("delegation.failed")}[/]",
            "partial"                                         => $"[{Warn}]\u2052[/]",
            _                                                  => $"[{Muted}]{RegionStyle.Glyph("delegation.done")}[/]"
        };
        var bits = new List<string>();
        if (lines > 0) bits.Add($"{lines} line{(lines == 1 ? "" : "s")}");
        if (tools > 0) bits.Add($"{tools} tool{(tools == 1 ? "" : "s")}");
        bits.Add("ctrl+e expand");
        string hint = $" [{Dim}]({string.Join(", ", bits)})[/]";
        return $"  [{tintHex}]{RegionStyle.Glyph("delegation.mark")}[/] [{Agent}]{Esc(agent)}[/] {glyph}{hint}";
    }

    /// <summary>
    /// Consolidated live activity for the currently-running collapsed sub-agents: one compact
    /// line each (animated spinner in the agent's lane tint + name + concise status). Driven by
    /// a single shared ticker so concurrent parallel agents animate in lockstep without the
    /// flicker that competing per-agent spinners on one shared line produced. <paramref name="frame"/>
    /// advances the spinner. Returns an empty list when no sub-agents are active.
    /// </summary>
    public static List<string> SubAgentActivity(
        IReadOnlyList<(string Agent, string Status, string Tint)> agents, int frame)
    {
        var outp = new List<string>(agents.Count);
        if (agents.Count == 0) return outp;
        // Pulsing dot marks the live lane head (motion = working); same dot vocabulary as static rows.
        foreach (var (agent, status, tint) in agents)
        {
            string st = string.IsNullOrWhiteSpace(status) ? "working" : CollapseWs(status);
            if (st.Length > 60) st = st[..59] + "\u2026";
            string spin = PulsingDot(frame, tint);
            // The ctrl+e affordance is shown live (not just after completion) so the user knows the
            // still-running sub-agent's buffered output can be expanded inline at any time.
            outp.Add($"  {spin} [{Agent}]{Esc(agent)}[/] [{Dim}]\u00b7[/] [{Think} italic]{Esc(st)}\u2026[/] [{Dim}](ctrl+e)[/]");
        }
        return outp;
    }

    /// <summary>One line for the sub-agents at work that have no row above: with <paramref name="shown"/> it adds up to the real number.</summary>
    public static string SubAgentsHidden(int count, int shown, int frame) =>
        $"  {PulsingDot(frame, Dim)} [{Dim}]{count}{(shown > 0 ? " more" : "")} sub-agent{(count == 1 ? "" : "s")} at work in the background (\\ to see {(count == 1 ? "it" : "them")})[/]";

    /// <summary>Expanded tool result as a bordered card with a status glyph.</summary>
    public static List<string> ToolResultPanel(string tool, string text, bool error, int width, int cap = 2000, bool expanded = false, bool markdown = false)
    {
        string glyph = error ? CardErr : CardOk;
        string col = error ? RegionStyle.Color("toolCard.errorFg") : RegionStyle.Color("toolCard.railFg");
        var body = (text ?? "");
        // When expanded (NAV cursor opened the card) show the FULL result - no truncation,
        // since the whole point of expanding is to read everything. Only the compact inline
        // path applies the cap.
        if (!expanded && body.Length > cap) body = body[..cap] + "\n\u2026 truncated";

        int inner = Math.Max(8, width - 4);
        // One continuous filled card: header band, body rows and footer band all share CardBg,
        // with the accent rail painted ON the fill (no unshaded gap, so blank rows can't notch the
        // right edge and the block reads as a single solid card rather than a floating rectangle).
        string headMarkup = $"{glyph} [{CardLabel} on {CardBand}]{Esc(tool)}[/]";
        string headPlain   = $"\u2713 {tool}";   // glyph(1)+space(1)+tool; width drives the fill pad
        var outp = new List<string> { ShadedHeader(col, headPlain, headMarkup, CardBand, inner) };
        // markdown=true renders the BODY as muted markdown (uniform with sub-agent panels): headings/
        // bold/inline-code styled but subordinate, no literal ###/**. Tool name/status stay literal.
        foreach (var raw in TrimTrailingBlankLines(body).Split('\n'))
        {
            if (markdown)
                foreach (var w in TuiMarkup.WrapMarkup(TuiMarkdown.ToMarkup(raw), inner))
                    outp.Add(ShadedMarkdownRow(col, w, CardBand, inner));
            else
                foreach (var w in TuiMarkup.WrapPlain(raw, inner))
                    outp.Add(ShadedRow(col, w, Text, CardBand, inner));
        }
        outp.Add(ShadedRow(col, "", Text, CardBand, inner));
        return outp;
    }

    /// <summary>
    /// Bounded live panel for any expandable block (running sub-agent transcript, large tool
    /// result, etc.) rendered INSIDE the repaintable live region - never committed to scrollback -
    /// so Ctrl+E toggles it open/closed and it updates in place with zero append spam. Shows at
    /// most <paramref name="maxRows"/> body rows. When <paramref name="anchorTail"/> is true the
    /// NEWEST lines are kept and older ones elided from the top ("+N earlier", for live-growing
    /// sub-agent output); when false the FIRST lines are kept and the rest elided from the bottom
    /// ("+N more", for a static result the user reads top-down). The header label and border tint
    /// are caller-supplied so tool results and sub-agents read distinctly.
    /// </summary>
    public static List<string> BoundedLivePanel(
        string title, string body, string tintHex, int width, int maxRows, bool anchorTail, bool error = false, bool markdown = false)
    {
        string tint = error ? Err : tintHex;
        int inner = Math.Max(8, width - 4);
        int cap = Math.Max(1, maxRows);
        // SubAgent panels render their transcript as MUTED markdown (headings/bold/inline-code
        // still differentiate, but subordinate to the main viewport); everything else stays plain.
        var wrapped = new List<string>();
        foreach (var raw in TrimTrailingBlankLines(body ?? "").Split('\n'))
        {
            if (markdown)
                foreach (var w in TuiMarkup.WrapMarkup(TuiMarkdown.ToMarkup(raw), inner)) wrapped.Add(w);
            else
                foreach (var w in TuiMarkup.WrapPlain(raw, inner)) wrapped.Add(w);
        }
        int hidden = 0;
        if (wrapped.Count > cap)
        {
            hidden = wrapped.Count - cap;
            wrapped = anchorTail ? wrapped.GetRange(hidden, cap) : wrapped.GetRange(0, cap);
        }
        // Same continuous filled-card treatment as ToolResultPanel so a LIVE mid-turn expand looks
        // identical to its NAV-scrollback counterpart: rail-on-fill, every band padded to `inner`.
        string headPlain = $"{title} (live \u00b7 ctrl+e collapse)";
        string headMarkup = $"[{CardLabel} on {CardBand}]{Esc(title)}[/] [{Dim} on {CardBand}](live \u00b7 ctrl+e collapse)[/]";
        var outp = new List<string> { ShadedHeader(tint, headPlain, headMarkup, CardBand, inner) };
        // Top elision marker (tail-anchored views only).
        if (hidden > 0 && anchorTail)
            outp.Add(ShadedRow(tint, $"\u2026 +{hidden} earlier line{(hidden == 1 ? "" : "s")}", Dim, CardBand, inner));
        foreach (var w in wrapped)
            outp.Add(markdown ? ShadedMarkdownRow(tint, w, CardBand, inner) : ShadedRow(tint, w, Text, CardBand, inner));
        // Bottom elision marker (head-anchored views only) - points at Ctrl+G for the full block.
        if (hidden > 0 && !anchorTail)
            outp.Add(ShadedRow(tint, $"\u2026 +{hidden} more line{(hidden == 1 ? "" : "s")} (ctrl+g for full)", Dim, CardBand, inner));
        outp.Add(ShadedRow(tint, "", Text, CardBand, inner));
        return outp;
    }

    /// <summary>Tail-anchored bounded live panel for a running sub-agent (thin wrapper over
    /// <see cref="BoundedLivePanel"/> with the agent's lane tint).</summary>
    public static List<string> SubAgentLivePanel(string agent, string body, int width, int maxRows)
        => BoundedLivePanel(agent, body, AgentTint(agent), width, maxRows, anchorTail: true);

    /// <summary>
    /// Unified/git diff rendered as a production diff card: a shaded body, an old|new line-number
    /// gutter parsed from the @@ hunk headers, per-line add/del/context background bands, and a
    /// "+adds -dels" summary in the header. Long code lines wrap with a blank gutter continuation.
    /// </summary>
    public static List<string> Diff(string title, string diff, int width)
    {
        var raws = TrimTrailingBlankLines(diff ?? "").Replace("\r\n", "\n").Split('\n');

        // First pass: count adds/dels and find the largest line number so the gutter is sized once.
        int adds = 0, dels = 0, maxLineNo = 0;
        int oldN0 = 0, newN0 = 0;
        foreach (var raw in raws)
        {
            if (TryParseHunk(raw, out var oh, out var nh)) { oldN0 = oh; newN0 = nh; continue; }
            if (IsMeta(raw)) continue;
            if (raw.StartsWith("+")) { adds++; maxLineNo = Math.Max(maxLineNo, newN0); newN0++; }
            else if (raw.StartsWith("-")) { dels++; maxLineNo = Math.Max(maxLineNo, oldN0); oldN0++; }
            else { maxLineNo = Math.Max(maxLineNo, Math.Max(oldN0, newN0)); oldN0++; newN0++; }
        }
        int gw = Math.Max(2, maxLineNo.ToString().Length);
        // prefix(2) + rail(1) + space(1) + gutter(old gw + space + new gw + space) + code
        int gutterCols = gw + 1 + gw + 1;
        int codeW = Math.Max(8, width - 5 - gutterCols);

        string addFg = RegionStyle.Color("diff.addFg"), delFg = RegionStyle.Color("diff.delFg"), railFg = RegionStyle.Color("diff.railFg");
        string addBg = Bg(RegionStyle.Color("diff.addBg")), delBg = Bg(RegionStyle.Color("diff.delBg"));
        string rail = RegionStyle.Glyph("diff.rail"), gutterFg = RegionStyle.Color("diff.gutterFg");
        string summary = $"[{addFg}]+{adds}[/] [{delFg}]\u2212{dels}[/]";
        var outp = new List<string>
        {
            $"  [{railFg}]{RegionStyle.Glyph("diff.corner")}{RegionStyle.Glyph("diff.line")}[/] [{Accent}]diff[/] [{Dim}]\u00b7 {Esc(Trunc(title, 40))}[/]  {summary}"
        };

        int oldN = 0, newN = 0;
        foreach (var raw in raws)
        {
            if (TryParseHunk(raw, out var oh2, out var nh2))
            {
                oldN = oh2; newN = nh2;
                outp.Add(HunkRow(raw, gw, gutterCols, codeW));
                continue;
            }
            if (IsMeta(raw)) { outp.Add(MetaRow(raw, gw, gutterCols, codeW)); continue; }

            string fg, bg, marker, oldS, newS;
            if (raw.StartsWith("+")) { fg = addFg; bg = addBg; marker = "+"; oldS = ""; newS = newN.ToString(); newN++; }
            else if (raw.StartsWith("-")) { fg = delFg; bg = delBg; marker = "-"; oldS = oldN.ToString(); newS = ""; oldN++; }
            else { fg = RegionStyle.Color("diff.ctxFg"); bg = CardBand; marker = " "; oldS = oldN.ToString(); newS = newN.ToString(); oldN++; newN++; }

            string code = raw.Length > 0 ? raw[1..] : "";   // strip the +/-/space marker column
            var wrapped = TuiMarkup.WrapPlain(code, codeW);
            for (int wi = 0; wi < wrapped.Count; wi++)
            {
                string gOld = (wi == 0 ? oldS : "").PadLeft(gw);
                string gNew = (wi == 0 ? newS : "").PadLeft(gw);
                string mk = wi == 0 ? marker : " ";
                // Pad by DISPLAY width (not UTF-16 length) so wide/CJK/emoji glyphs do not push
                // the shaded cell past codeW+1 and bleed the bg past the border.
                string cellText = mk + wrapped[wi];
                int cellPad = Math.Max(0, codeW + 1 - TuiMarkup.Width(cellText));
                outp.Add($"  [{railFg} on {bg}]{rail}[/][{gutterFg} on {bg}] {gOld} {gNew} [/][{fg} on {bg}]{Esc(cellText)}{new string(' ', cellPad)}[/]");
            }
        }
        outp.Add($"  [{railFg}]{RegionStyle.Glyph("diff.end")}{Esc(string.Concat(Enumerable.Repeat(RegionStyle.PlainGlyph("diff.line"), gutterCols + codeW + 2)))}[/]");  // +2 so the border spans the full shaded body width (prev +1 was one cell short -> bg read as bleeding past)
        return outp;
    }

    /// <summary>Shade one card body row: an accent rail painted ON the fill, then a full-width
    /// background band of <paramref name="content"/>. The rail-on-fill (vs a detached rail + gap)
    /// keeps the card a single continuous rectangle with no left notch or ragged blank rows.</summary>
    private static string ShadedRow(string railCol, string content, string fg, string bg, int inner)
    {
        // Pad by DISPLAY width so wide/CJK/emoji content keeps the shaded band exactly `inner` cells
        // (UTF-16 PadRight overshoots for double-width glyphs and bleeds the bg past the card edge).
        int pad = Math.Max(0, inner - TuiMarkup.Width(content));
        return $"  [{railCol} on {bg}]{RegionStyle.Glyph("toolCard.rail")}[/][{fg} on {bg}] {Esc(content)}{new string(' ', pad)}[/]";
    }

    /// <summary>Body row of a shaded card carrying PRE-STYLED markdown markup (from TuiMarkdown/
    /// WrapMarkup). The base fill is Muted so the sub-agent transcript reads as subordinate to the
    /// main viewport, while nested tags (headings/bold/inline-code) still apply on top. Padded by
    /// DISPLAY width so the band is exactly inner cells wide (matching the plain body rows).</summary>
    private static string ShadedMarkdownRow(string railCol, string markupContent, string bg, int inner)
    {
        int pad = Math.Max(0, inner - TuiMarkup.MarkupWidth(markupContent));
        return $"  [{railCol} on {bg}]{RegionStyle.Glyph("toolCard.rail")}[/][{Muted} on {bg}] {markupContent}{new string(' ', pad)}[/]";
    }

    /// <summary>Header band of a shaded card: same rail-on-fill treatment, carrying pre-styled
    /// markup (glyph + tool name) + a trailing fill computed from the header's DISPLAY width so the
    /// band is exactly `inner` cells wide (matching the body rows). Passing a full `inner` of spaces
    /// here was the overflow/soft-wrap regression - the row ran ~inner cells too wide and reflowed.</summary>
    private static string ShadedHeader(string railCol, string headerPlain, string headerMarkup, string bg, int inner)
    {
        int pad = Math.Max(0, inner - TuiMarkup.Width(headerPlain));
        return $"  [{railCol} on {bg}]{RegionStyle.Glyph("toolCard.rail")}[/][on {bg}] {headerMarkup}{new string(' ', pad)}[/]";
    }

    private static bool IsMeta(string s)
        => s.StartsWith("+++") || s.StartsWith("---") || s.StartsWith("diff ") || s.StartsWith("index ");

    private static string MetaRow(string raw, int gw, int gutterCols, int codeW)
    {
        string blank = new string(' ', gw);
        string txt = Trunc(raw, codeW + 1);
        int pad = Math.Max(0, codeW + 1 - TuiMarkup.Width(txt));
        return $"  [{RegionStyle.Color("diff.railFg")} on {CardBand}]{RegionStyle.Glyph("diff.rail")}[/][{RegionStyle.Color("diff.gutterFg")} on {CardBand}] {blank} {blank} [/][{Muted} on {CardBand}]{Esc(txt)}{new string(' ', pad)}[/]";
    }

    private static string HunkRow(string raw, int gw, int gutterCols, int codeW)
    {
        string blank = new string(' ', gw);
        string txt = Trunc(raw, codeW + 1);
        int pad = Math.Max(0, codeW + 1 - TuiMarkup.Width(txt));
        string hunkBg = Bg(RegionStyle.Color("diff.hunkBg"));
        return $"  [{RegionStyle.Color("diff.railFg")} on {hunkBg}]{RegionStyle.Glyph("diff.rail")}[/][{RegionStyle.Color("diff.gutterFg")} on {hunkBg}] {blank} {blank} [/][{Accent} on {hunkBg}]{Esc(txt)}{new string(' ', pad)}[/]";
    }

    /// <summary>Parse a "@@ -o,c +n,c @@" hunk header into the starting old/new line numbers.</summary>
    private static bool TryParseHunk(string raw, out int oldStart, out int newStart)
    {
        oldStart = 0; newStart = 0;
        if (raw is null || !raw.StartsWith("@@")) return false;
        var m = System.Text.RegularExpressions.Regex.Match(raw, @"^@@+\s*-(\d+)(?:,\d+)?\s+\+(\d+)(?:,\d+)?\s*@@");
        if (!m.Success) return false;
        oldStart = int.Parse(m.Groups[1].Value);
        newStart = int.Parse(m.Groups[2].Value);
        return true;
    }

    /// <summary>One-line collapsed delegation summary: "from -> to  <short task>  (ctrl+e expand)".
    /// The full prompt is retained as expandable data by the driver, mirroring sub-agent collapse.</summary>
    public static string DelegationSummary(string from, string to, string task)
        => $"  [{Agent}]{Esc(from)}[/] [{Dim}]delegates[/] [{RegionStyle.Color("delegation.fg")}]{RegionStyle.Glyph("delegation.arrow")} {Esc(to)}[/]  "
         + $"[{Muted}]{Esc(Trunc(CollapseWs(task), 60))}[/]  [{Dim}](ctrl+e expand)[/]";

    /// <summary>Delegation rendered as a small from -> to tree.</summary>
    public static List<string> Delegation(string from, string to, string task, int truncLength) => new()
    {
        $"  [{Agent}]{Esc(from)}[/] [{Dim}]delegates[/] [{RegionStyle.Color("delegation.fg")}]{RegionStyle.Glyph("delegation.arrow")} {Esc(to)}[/]",
        $"    [{Dim}]{RegionStyle.Glyph("delegation.branch")}[/] [{Muted}]{Esc(Trunc(CollapseWs(task), truncLength))}[/]"
    };

    /// <summary>Full completion text for the non-docked TUI, where no expansion view is available.</summary>
    public static List<string> TaskComplete(string agent, string summary) => new()
    {
        $"  [{Ok}]{RegionStyle.Glyph("delegation.done")}[/] [{Agent}]{Esc(agent)}[/] [{Dim}]completed[/]  [{Muted}]{Esc(summary)}[/]"
    };

    /// <summary>A width-bounded completion row; the caller retains the original summary when expandable.</summary>
    public static (string Markup, bool Expandable) TaskCompleteSummary(string agent, string summary, int width)
    {
        int room = Math.Max(1, width);
        string body = CollapseWs(summary);
        string label = string.Equals(agent, "Task", StringComparison.OrdinalIgnoreCase)
            ? "Done" : CollapseWs(agent) + " done";
        string plain = $"  ✓ {label}" + (body.Length > 0 ? $" · {body}" : "");
        bool expandable = TuiMarkup.Width(plain) > room || summary.Contains('\n') || summary.Contains('\r');
        string hint = expandable && room >= 16 ? (room >= 32 ? " (ctrl+e expand)" : " (ctrl+e)") : "";
        string display = TuiMarkup.TruncatePlain(plain, Math.Max(1, room - TuiMarkup.Width(hint)));
        return ($"[{Muted}]{Esc(display)}[/][{Dim}]{hint}[/]", expandable);
    }

    /// <summary>
    /// The pinned footer: mode badges + timers + a context meter. Lives at the bottom of the
    /// live region and is repainted every frame, so it never strands or scrolls away.
    /// Responsive: when <paramref name="width"/> is known, lower-value chips are dropped (and
    /// the meter compacted) until the line fits on one row - it never wraps mid-chip. Drop
    /// order: Shift+Tab hint, sys/tools breakdown, cached text, session timer + calls, model,
    /// meter shrink, meter to bare percent, idle last-turn + effort chips.
    /// <paramref name="activeMode"/> ("swarm"/"pswarm") adds a leftmost orchestration-mode chip.
    /// </summary>
    // Rendered-chrome vocabulary for clipboard classification: leading gutter/indent bars, tree
    // branch glyphs, and status/spinner dots that the TUI paints AROUND content. Content text
    // (including table cell separators mid-row) is never touched.
    // Glyphs restyled through RegionStyle join the built-in sets, so custom bars/marks are stripped too.
    private sealed record ChromeRx(int Version, System.Text.RegularExpressions.Regex Rx);
    private static volatile ChromeRx? _leadingChrome;
    private static System.Text.RegularExpressions.Regex LeadingChrome
    {
        get
        {
            if (_leadingChrome is { } cached && cached.Version == RegionStyle.Version) return cached.Rx;
            static string Alt(IEnumerable<string> glyphs) =>
                string.Concat(glyphs.Distinct().Select(g => "|" + System.Text.RegularExpressions.Regex.Escape(g)));
            string bars = Alt(RegionStyle.LeadGlyphs("userMessage.bar", "header.mark", "agentHeader.mark"));
            string marks = Alt(RegionStyle.LeadGlyphs("notice.okMark", "notice.warnMark", "notice.errorMark", "answer.lead", "toast.mark"));
            var rx = new System.Text.RegularExpressions.Regex(
                $"^\\s{{0,12}}(?:(?:[\u2502\u2503\u2514\u251c\u25b8\u221f\u258c\u258d\u258e\u258f]{bars})\\s+)*(?:(?:[\u2713\u2717\u25cf\u25d0\u25d1\u25d2\u25d3\u25cb\u203a\u00b7]{marks})\\s+)?",
                System.Text.RegularExpressions.RegexOptions.Compiled);
            _leadingChrome = new ChromeRx(RegionStyle.Version, rx);
            return rx;
        }
    }
    private static readonly System.Text.RegularExpressions.Regex TrailingHint =
        new("\\s*\\((?:\\+\\d+ lines?, )?ctrl\\+e[^)]*\\)\\s*$",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Classify-and-strip rendered chrome from one PLAIN (ANSI-stripped) transcript row
    /// for clipboard use: removes the leading lane gutter / indent guides / tree branches, one
    /// leading status glyph (checkmark, spinner dot, bullet), and a trailing ctrl+e hint. Returns
    /// null when the row is DECORATION-ONLY (borders, rules, spacer art - nothing alphanumeric),
    /// so the copy path can drop it instead of pasting box-drawing runs. Interior text - including
    /// table cell pipes - is preserved verbatim.</summary>
    public static string? ClipboardText(string plainRow)
    {
        if (plainRow is null) return null;
        string stripped = TrailingHint.Replace(LeadingChrome.Replace(plainRow, "", 1), "");
        if (string.IsNullOrWhiteSpace(plainRow)) return "";   // genuine blank line: paragraph gap
        foreach (char c in stripped)
            if (char.IsLetterOrDigit(c)) return stripped.TrimEnd();
        return null;   // decoration-only after stripping: borders / rules / stray glyph runs
    }

    /// <summary>Character-span variant of <see cref="ClipboardText(string)"/> for drag selection:
    /// the selected chars [<paramref name="start"/>, <paramref name="end"/>) of a PLAIN row,
    /// clamped to the row's content (leading chrome and the trailing ctrl+e hint are never
    /// copied), right-trimmed. Null for a decoration-only row; the full span equals
    /// <see cref="ClipboardText(string)"/>.</summary>
    public static string? ClipboardText(string plainRow, int start, int end)
    {
        if (ClipboardText(plainRow) is not { } whole) return null;
        if (whole.Length == 0) return "";
        int lead = LeadingChrome.Match(plainRow).Length;
        string body = plainRow[lead..];
        var hint = TrailingHint.Match(body);
        int bodyEnd = hint.Success ? hint.Index : body.Length;
        int s = Math.Clamp(start - lead, 0, bodyEnd);
        int e = Math.Clamp(end - lead, s, bodyEnd);
        return body[s..e].TrimEnd();
    }

    /// <summary>Badge id: the model chip (click alias = /setmodel).</summary>
    public const string BadgeModel = "model";
    /// <summary>Badge id: the reasoning-effort chip (click alias = the Shift+Tab mode cycle).</summary>
    public const string BadgeEffort = "effort";

    public static string Footer(uint tokens, uint threshold, bool plan, bool ultra, bool psub, bool sub = false, string? effort = null, bool modeCycleHint = false, uint cached = 0, uint sysTokens = 0, uint toolTokens = 0, TimeSpan? sessionElapsed = null, bool giga = false, TimeSpan? turnElapsed = null, TimeSpan? lastTurn = null, uint toolCalls = 0, string? model = null, int width = 0, int pulseFrame = -1, string? activeMode = null)
        => Footer(tokens, threshold, plan, ultra, psub, sub, effort, modeCycleHint, cached, sysTokens, toolTokens, sessionElapsed, giga, turnElapsed, lastTurn, toolCalls, model, width, pulseFrame, activeMode, null);

    /// <summary>Overload reporting clickable badge extents: (0-based visible column, visible
    /// width, badge id) for each chip that has a keyboard/command alias, measured on the SAME
    /// composed string that is returned (the final degradation level). Chips without an alias
    /// report nothing.</summary>
    public static string Footer(uint tokens, uint threshold, bool plan, bool ultra, bool psub, bool sub, string? effort, bool modeCycleHint, uint cached, uint sysTokens, uint toolTokens, TimeSpan? sessionElapsed, bool giga, TimeSpan? turnElapsed, TimeSpan? lastTurn, uint toolCalls, string? model, int width, int pulseFrame, string? activeMode, List<(int Col, int Width, string Id)>? badges)
    {
        var all = FooterSegments(tokens, threshold, plan, ultra, psub, sub, effort, modeCycleHint, cached,
            sysTokens, toolTokens, sessionElapsed, giga, turnElapsed, lastTurn, toolCalls, model, pulseFrame, activeMode);
        all.AddRange(ExtensionChips());
        var segments = ApplyFooterTemplate(all, _footerTemplate);
        var (line, chosen) = ComposeFooter(segments, 0, width);
        if (width > 8)
            for (int lvl = 1; lvl <= 7 && TuiMarkup.MarkupWidth(line) > width; lvl++)
                (line, chosen) = ComposeFooter(segments, lvl, width);
        if (badges is not null) { badges.Clear(); badges.AddRange(chosen); }
        return line;
    }

    /// <summary>One footer chip. It renders at degradation levels <see cref="MinLevel"/> (inclusive)
    /// to <see cref="DropLevel"/> (exclusive); level 0 is the widest footer and each step up sheds
    /// lower-value chips. <see cref="BadgeId"/> marks a clickable chip (see <see cref="BadgeModel"/>).</summary>
    internal readonly record struct FooterSegment(string Id, string Markup, int MinLevel = 0, int DropLevel = FooterSegment.Never, string? BadgeId = null)
    {
        /// <summary>DropLevel for chips that are never degraded away.</summary>
        public const int Never = int.MaxValue;

        /// <summary>True when the chip renders at degradation <paramref name="level"/>.</summary>
        public bool VisibleAt(int level) => level >= MinLevel && level < DropLevel;
    }

    /// <summary>
    /// The footer chips in render order, each tagged with a stable id: share, orchestration, mode,
    /// turn, session, context, cached, sys, tools, calls, model, effort, hint. Drop order under width
    /// pressure (DropLevel): hint 1, sys/tools 2, cached 3, session/calls 4, model 5, idle turn and
    /// effort 7. The context meter appears as three mutually exclusive forms (16-cell bar, 10-cell
    /// bar from level 5, bare percent from level 6). Repeated ids are allowed (e.g. plan + psub).
    /// </summary>
    internal static List<FooterSegment> FooterSegments(uint tokens, uint threshold, bool plan, bool ultra, bool psub, bool sub, string? effort, bool modeCycleHint, uint cached, uint sysTokens, uint toolTokens, TimeSpan? sessionElapsed, bool giga, TimeSpan? turnElapsed, TimeSpan? lastTurn, uint toolCalls, string? model, int pulseFrame, string? activeMode)
    {
        var segs = new List<FooterSegment>();

        // Live session share (/share): always-visible, never degraded away - the user must always
        // be able to see that their screen is being broadcast and how many people are watching.
        if (Share.ShareHost.FooterLabel is { } shareChip)
            segs.Add(new("share", $"[{Err}]\u25cf {Esc(shareChip)}[/]"));

        // Puppet (computer use) on: never degraded away - the user must always see that Mux can drive the desktop.
        if (Puppet.PuppetCommand.IsActive)
            segs.Add(new("puppet", Puppet.PuppetCommand.IsLive ? $"[{Warn} bold]\u25c9 PUPPET LIVE[/]" : $"[{Warn} bold]\u25c9 PUPPET[/]"));

        // Orchestration-mode chip: surfaces the active multi-agent mode set by the App loop
        // (ServeMode.ActiveMode) - "swarm" (sequential orchestrator) or "pswarm" (parallel
        // classroom). Static (never pulses) and always present so the user can tell at a glance
        // which orchestration the session is running.
        if (string.Equals(activeMode, "swarm", StringComparison.OrdinalIgnoreCase))
            segs.Add(new("orchestration", $"[{Accent}]swarm[/]"));
        else if (string.Equals(activeMode, "pswarm", StringComparison.OrdinalIgnoreCase))
            segs.Add(new("orchestration", $"[{Accent}]pswarm[/]"));

        // Mode chip: giga supersedes ultra (superset), ultra collapses plan/psub/sub, else the
        // discrete modes show individually. For a short window after activation the chip
        // "breathes" (dim/normal/bold cycle - weight-only, same trick as PulsingDot, so the
        // rendered width can never oscillate); pulseFrame < 0 renders it static.
        string ModeStyle(string colour)
        {
            if (pulseFrame < 0) return colour;
            string deco = PulseDecos[((pulseFrame % PulseDecos.Length) + PulseDecos.Length) % PulseDecos.Length];
            return string.IsNullOrEmpty(deco) ? colour : $"{colour} {deco}";
        }
        if (giga) segs.Add(new("mode", $"[{ModeStyle(Giga)}]giga[/]"));
        else if (ultra) segs.Add(new("mode", $"[{ModeStyle(Ultra)}]ultra[/]"));
        else
        {
            if (plan) segs.Add(new("mode", $"[{Plan}]plan[/]"));
            if (psub) segs.Add(new("mode", $"[{Accent}]psub[/]"));
            if (sub) segs.Add(new("mode", $"[{Ok}]sub[/]"));
        }

        // Turn timer: bright + ticking while the model works the current turn; between turns
        // the LAST turn's duration shows dimmed (same glyph, dim = idle) so the cost of the
        // previous exchange stays visible until the next send resets it.
        if (turnElapsed is { } te) segs.Add(new("turn", $"[{Warn}]\u25cf {ClockMS(te)}[/]"));
        else if (lastTurn is { } lt) segs.Add(new("turn", $"[{Dim}]\u25cf {ShortDur(lt)}[/]", DropLevel: 7));

        // Session timer: total wall-clock since the session opened. Hidden under a minute so a
        // fresh session does not show a noisy "0m".
        if (sessionElapsed is { } se && se.TotalSeconds >= 60) segs.Add(new("session", $"[{Dim}]{ClockHM(se)}[/]", DropLevel: 4));

        // Context meter: bar+percent when a threshold is known (bar shrinks, then collapses to
        // a bare percent+total, under width pressure); a bare token count when tokens have
        // accrued without a threshold; nothing at all when idle so the footer never shows a
        // noisy, meaningless "0 tokens". The bar plots TOTAL context (live + cached) against
        // the threshold - compaction fires on the total crossing it - split into a dim cached
        // segment and a bright live segment. `tokens` here is the live (uncached) count.
        if (threshold > 0)
        {
            uint total = tokens + cached;
            double fracTotal = Math.Clamp((double)total / threshold, 0, 1);
            string Bar(int barWidth)
            {
                int filled = (int)Math.Round(fracTotal * barWidth);
                int cachedCells = Math.Clamp((int)Math.Round((double)cached / threshold * barWidth), 0, filled);
                int liveCells = filled - cachedCells;
                int empty = Math.Max(0, barWidth - filled);
                string liveColour = fracTotal < 0.6 ? Ok : fracTotal < 0.85 ? Warn : Err;
                string bar = $"[{CacheFill}]" + new string('\u2501', cachedCells) + "[/]" +
                             $"[{liveColour}]" + new string('\u2501', liveCells) + "[/]" +
                             $"[{Dim}]" + new string('\u2501', empty) + "[/]";
                return $"{bar} [{Muted}]{Fmt(total)}/{Fmt(threshold)} ({fracTotal * 100:F0}%)[/]";
            }
            segs.Add(new("context", Bar(16), DropLevel: 5));
            segs.Add(new("context", Bar(10), MinLevel: 5, DropLevel: 6));
            segs.Add(new("context", $"[{Muted}]{fracTotal * 100:F0}% {Fmt(total)}[/]", MinLevel: 6));
        }
        else if (tokens > 0) segs.Add(new("context", $"[{Muted}]{Fmt(tokens)} tokens[/]"));

        if (cached > 0 && threshold > 0) segs.Add(new("cached", $"[{Dim}]{Fmt(cached)} cached[/]", DropLevel: 3));
        if (sysTokens > 0) segs.Add(new("sys", $"[{Muted}]sys[/] [{Text}]{Fmt(sysTokens)}[/]", DropLevel: 2));
        if (toolTokens > 0) segs.Add(new("tools", $"[{Muted}]tools[/] [{Text}]{Fmt(toolTokens)}[/]", DropLevel: 2));
        if (toolCalls > 0) segs.Add(new("calls", $"[{Muted}]calls[/] [{Text}]{Fmt(toolCalls)}[/]", DropLevel: 4));
        // Model chip: the resolved model id (path prefix stripped), high-value so it survives to
        // mid tiers - after a provider fallback/pin this is the fastest way to see what the
        // session is actually running on.
        if (!string.IsNullOrEmpty(model))
        {
            string m = model!;
            int slash = m.LastIndexOf('/');
            if (slash >= 0 && slash < m.Length - 1) m = m[(slash + 1)..];
            segs.Add(new("model", $"[{Agent}]{Esc(m)}[/]", DropLevel: 5, BadgeId: BadgeModel));
        }
        if (!string.IsNullOrEmpty(effort)) segs.Add(new("effort", $"[{Warn}]\u25d0 {Esc(effort)}[/]", DropLevel: 7, BadgeId: BadgeEffort));
        if (modeCycleHint) segs.Add(new("hint", $"[{Dim}]\u21e7\u21b9[/]", DropLevel: 1));
        return segs;
    }

    /// <summary>
    /// Chips pushed by extension processes (<c>footer/set</c>), id <c>{extension}.{id}</c>, plain text
    /// in the muted color. They go after the built-in chips and are among the first dropped (level 2).
    /// </summary>
    internal static IEnumerable<FooterSegment> ExtensionChips() =>
        Extensions.ExtensionFooter.Snapshot().Select(c => new FooterSegment(c.Id, $"[{Muted}]{Esc(c.Text)}[/]", DropLevel: 2));

    /// <summary>True for an extension chip id in a footer template: <c>{extension}.{id}</c>.</summary>
    internal static bool IsExtensionChipId(string id)
    {
        int dot = id.IndexOf('.');
        return dot > 0 && dot < id.Length - 1 && Extensions.ExtensionFooter.IsValidId(id[(dot + 1)..])
            && id[..dot].All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');
    }

    /// <summary>Every footer segment id, in default render order: the ids a footer template may name.</summary>
    internal static readonly IReadOnlyList<string> FooterSegmentIds =
        ["share", "orchestration", "mode", "turn", "session", "context", "cached", "sys", "tools", "calls", "model", "effort", "hint"];

    // Footer segment order from an extension (ExtensionRegistry). Null = built-in order. Swapped as a
    // whole array (never mutated) because the footer paints on the ticker thread.
    private static string[]? _footerTemplate;

    /// <summary>Set the footer segment order (ids from <see cref="FooterSegmentIds"/>), or null for
    /// the built-in layout. Called by the extension loader.</summary>
    internal static void SetFooterTemplate(IReadOnlyList<string>? ids) => _footerTemplate = ids is null ? null : [.. ids];

    /// <summary>
    /// Keep only the segments whose id appears in <paramref name="template"/>, in template order.
    /// Segments sharing an id keep their relative order. <c>share</c> is never dropped: when the
    /// template omits it, it stays first, so a broadcast is always visible. Null = unchanged.
    /// </summary>
    internal static List<FooterSegment> ApplyFooterTemplate(List<FooterSegment> segments, IReadOnlyList<string>? template)
    {
        if (template is null) return segments;
        var ordered = new List<FooterSegment>(segments.Count);
        if (!template.Contains("share")) ordered.AddRange(segments.Where(s => s.Id == "share"));
        foreach (var id in template.Distinct())
        {
            if (id == FooterSplit) ordered.Add(new FooterSegment(FooterSplit, ""));
            else ordered.AddRange(segments.Where(s => s.Id == id));
        }
        return ordered;
    }

    /// <summary>Template marker id between the left-aligned and right-aligned footer groups (<c>||</c> in the template).</summary>
    internal const string FooterSplit = "|";

    /// <summary>Separator glyphs per <c>footer.style</c>: between chips, and the caps around a powerline group.</summary>
    private static (string Sep, bool Powerline) FooterStyle => RegionStyle.Choice("footer.style") switch
    {
        "pipe" => ("|", false),
        "space" => (" ", false),
        "powerline" => ("", true),
        "ascii" => ("|", false),
        _ => (RegionStyle.PlainGlyph("footer.separator"), false),
    };

    /// <summary>Join the segments visible at <paramref name="level"/> with uniform middot
    /// separators, reporting (column, width, id) extents for clickable chips measured on the
    /// same composed string. With a <c>|</c> split in the template the right group is pushed to the right edge
    /// of <paramref name="width"/>; <c>footer.strip</c> fills the row with <c>footer.bg</c>.</summary>
    private static (string Line, List<(int Col, int Width, string Id)> Extents) ComposeFooter(List<FooterSegment> segments, int level, int width = 0)
    {
        var chips = segments.Where(s => s.Id == FooterSplit || s.VisibleAt(level)).ToList();
        var extents = new List<(int Col, int Width, string Id)>();
        bool styled = RegionStyle.Choice("footer.style") != "dot" || RegionStyle.Flag("footer.strip");
        int split = chips.FindIndex(s => s.Id == FooterSplit);
        if (!styled && split < 0)
        {
            string sep = RegionStyle.PlainGlyph("footer.separator");
            int sepCols = TuiMarkup.Width(sep) + 2;   // " · " (the separator glyph between two spaces)
            int col = 2;   // leading "  "
            foreach (var chip in chips)
            {
                int w = TuiMarkup.MarkupWidth(chip.Markup);
                if (chip.BadgeId is { } id) extents.Add((col, w, id));
                col += w + sepCols;
            }
            return ("  " + string.Join($" [{RegionStyle.Color("footer.separatorFg")}]{Esc(sep)}[/] ", chips.Select(c => c.Markup)), extents);
        }

        var left = split < 0 ? chips : chips[..split];
        var right = split < 0 ? new List<FooterSegment>() : chips[(split + 1)..];
        var (glyph, _) = FooterStyle;
        string sepFg = RegionStyle.Color("footer.separatorFg");
        string joint = glyph == " " ? " " : $" [{sepFg}]{Esc(glyph)}[/] ";
        int jointCols = glyph == " " ? 1 : TuiMarkup.Width(glyph) + 2;
        (string Markup, int Cols) Group(List<FooterSegment> group, int startCol)
        {
            var sb = new System.Text.StringBuilder();
            int col = startCol;
            for (int i = 0; i < group.Count; i++)
            {
                if (i > 0) { sb.Append(joint); col += jointCols; }
                int w = TuiMarkup.MarkupWidth(group[i].Markup);
                if (group[i].BadgeId is { } id) extents.Add((col, w, id));
                sb.Append(group[i].Markup);
                col += w;
            }
            return (sb.ToString(), col - startCol);
        }
        var (leftMarkup, leftCols) = Group(left, 2);
        int rightCols = right.Sum(s => TuiMarkup.MarkupWidth(s.Markup)) + Math.Max(0, right.Count - 1) * jointCols;
        int total = width > 0 ? width : 2 + leftCols + (right.Count > 0 ? 3 + rightCols : 0);
        int gap = Math.Max(right.Count > 0 ? 3 : 0, total - 2 - leftCols - rightCols - (right.Count > 0 ? 1 : 0));
        string fill = RegionStyle.Choice("footer.fill") == "rule" && gap > 2
            ? $" [{sepFg}]{Esc(new string('\u2500', gap - 2))}[/] "
            : new string(' ', gap);
        int rightStart = 2 + leftCols + gap;
        var (rightMarkup, _) = Group(right, rightStart);
        string line = "  " + leftMarkup + fill + rightMarkup + (right.Count > 0 ? " " : "");
        if (RegionStyle.Flag("footer.strip"))
        {
            int pad = Math.Max(0, total - TuiMarkup.MarkupWidth(line));
            line = $"[on {RegionStyle.Color("footer.bg")}]{line}{new string(' ', pad)}[/]";
        }
        return (line, extents);
    }

    /// <summary>A horizontal rule that spans the FULL terminal width (Claude-Code style),
    /// used to separate the transcript from the docked footer/input band. Width is computed
    /// at paint time so it tracks terminal resizes.</summary>
    public static string FullRule(int width)
    {
        int w = Math.Max(8, width);
        return $"[{RegionStyle.Color("panel.ruleFg")}]{Esc(string.Concat(Enumerable.Repeat(RegionStyle.PlainGlyph("panel.rule"), w)))}[/]";
    }

    // --- Full-screen view chrome (panel.header / panel.selectedStyle / panel.hints) ---------------
    // Every full-screen view builds its own title row, selected marker and key-hint rows; these wrap them so a
    // theme can restyle all views at once. Each returns exactly one row with the same leading columns as the
    // stock form (1-cell marker + space), so the row-based click regions never move. Default = the input unchanged.

    /// <summary>A view's title row in the <c>panel.header</c> style: <c>plain</c> (unchanged), <c>strip</c> (filled
    /// with <c>panel.headerBg</c>) or <c>rule</c> (the plain title text set in a <c>panel.rule</c> run). <c>panel.headerAlign
    /// center</c> centers it.</summary>
    public static string PanelHeader(string row, int width)
    {
        string style = RegionStyle.Choice("panel.header");
        bool center = RegionStyle.Choice("panel.headerAlign") == "center";
        if (style == "plain" && !center) return row;
        int w = TuiMarkup.MarkupWidth(row);
        int lead = center ? Math.Max(0, (width - w) / 2) : 0;
        switch (style)
        {
            case "strip":
                return $"[on {RegionStyle.Color("panel.headerBg")}]{new string(' ', lead)}{row}{new string(' ', Math.Max(0, width - lead - w))}[/]";
            case "rule":
            {
                // "── TITLE ─────": the stock title row already starts with one space inside its colour tag.
                string glyph = RegionStyle.PlainGlyph("panel.rule"), fg = RegionStyle.Color("panel.ruleFg");
                string Run(int n) => n <= 0 ? "" : $"[{fg}]{Esc(string.Concat(Enumerable.Repeat(glyph, n)))}[/]";
                int left = center ? Math.Max(1, (width - w - 1) / 2) : 2;
                return Run(left) + row + " " + Run(width - left - w - 1);
            }
            default:
                return new string(' ', lead) + row;
        }
    }

    /// <summary>The selected-row marker in the <c>panel.selectedStyle</c> style (1 cell): <c>chevron</c> = the stock
    /// <paramref name="stock"/>, <c>bar</c> = <c>panel.bar</c> in <c>palette.selectedFg</c>; <c>fill</c> keeps the chevron
    /// (the row background comes from <see cref="PanelSelectedRow"/>).</summary>
    public static string PanelMarker(string stock) => RegionStyle.Choice("panel.selectedStyle") == "bar"
        ? $"[{RegionStyle.Color("palette.selectedFg")}]{RegionStyle.Glyph("panel.bar")}[/]"
        : stock;

    /// <summary>A whole selected row: with <c>panel.selectedStyle fill</c> it is padded to <paramref name="width"/> on
    /// <c>panel.selectedBg</c>; otherwise unchanged.</summary>
    public static string PanelSelectedRow(string row, int width) => RegionStyle.Choice("panel.selectedStyle") != "fill"
        ? row
        : $"[on {RegionStyle.Color("panel.selectedBg")}]{row}{new string(' ', Math.Max(0, width - TuiMarkup.MarkupWidth(row)))}[/]";

    /// <summary>A key-hint row in the <c>panel.hints</c> style: <c>plain</c> (unchanged) or <c>strip</c> (filled with
    /// <c>panel.hintBg</c>).</summary>
    public static string PanelHint(string row, int width) => RegionStyle.Choice("panel.hints") != "strip"
        ? row
        : $"[on {RegionStyle.Color("panel.hintBg")}]{row}{new string(' ', Math.Max(0, width - TuiMarkup.MarkupWidth(row)))}[/]";

    /// <summary>The rule above the footer and above the compose box (<c>footer.rule</c>/<c>ruleFg</c>), or
    /// null when <c>footer.ruleShow</c> is off.</summary>
    public static string? FooterRule(int width)
    {
        if (!RegionStyle.Flag("footer.ruleShow")) return null;
        int w = Math.Max(8, width);
        return $"[{RegionStyle.Color("footer.ruleFg")}]{Esc(string.Concat(Enumerable.Repeat(RegionStyle.PlainGlyph("footer.rule"), w)))}[/]";
    }

    /// <summary>
    /// The /speech dictate replacement for the prompt caret: a state-driven dot animated off the wall
    /// clock (the voice poll loop repaints ~10fps while active). Null when voice is off so the
    /// normal caret renders. warming = dim slow blink, listening = steady dot, hearing = fast
    /// accent pulse, transcribing = braille spinner, error = red cross.
    /// </summary>
    internal static string? VoicePromptGlyph()
    {
        if (SpeechPromptGlyph() is { } speech) return speech;
        var st = Voice.VoiceSession.State;
        if (st == Voice.VoiceState.Off) return null;
        long ms = Environment.TickCount64;
        return st switch
        {
            Voice.VoiceState.Warming      => (ms / 600) % 2 == 0 ? $"[{Dim}]\u25cf[/]" : $"[{Dim}]\u00b7[/]",
            Voice.VoiceState.Listening    => $"[{Accent}]\u25cf[/]",
            Voice.VoiceState.Hearing      => PulsingDot((int)(ms / 120), Accent),
            Voice.VoiceState.Transcribing => $"[{Warn}]{Spinner[(int)(ms / 100) % Spinner.Length]}[/]",
            Voice.VoiceState.Error        => $"[{Err}]\u2717[/]",
            _ => null,
        };
    }

    /// <summary>The <c>/speech live</c> caret: connecting = dim blink, listening = steady dot, user speaking = pulse,
    /// Mux speaking = accent ring, agent working = spinner, error = red cross. Null when speech is off.</summary>
    internal static string? SpeechPromptGlyph()
    {
        var st = Speech.SpeechCommand.State;
        if (st == Speech.LiveState.Off) return null;
        long ms = Environment.TickCount64;
        return st switch
        {
            Speech.LiveState.Connecting => (ms / 600) % 2 == 0 ? $"[{Dim}]\u25cf[/]" : $"[{Dim}]\u00b7[/]",
            Speech.LiveState.Listening  => $"[{Accent}]\u25cf[/]",
            Speech.LiveState.Hearing    => PulsingDot((int)(ms / 120), Accent),
            Speech.LiveState.Speaking   => PulsingDot((int)(ms / 200), Accent, "\u25c9"),
            Speech.LiveState.Working    => $"[{Warn}]{Spinner[(int)(ms / 100) % Spinner.Length]}[/]",
            Speech.LiveState.Error      => $"[{Err}]\u2717[/]",
            _ => null,
        };
    }

    private static readonly string[] Spinner = { "\u280b", "\u2819", "\u2839", "\u2838", "\u283c", "\u2834", "\u2826", "\u2827", "\u2807", "\u280f" };

    /// <summary>The input row shown in the live region while awaiting/editing input.</summary>
    public static string InputRow(string buffer)
        => $"  [{RegionStyle.Color("input.promptFg")}]{RegionStyle.Glyph("input.prompt")}[/] {(string.IsNullOrEmpty(buffer) ? $"[{RegionStyle.Color("input.placeholderFg")}]{RegionStyle.Glyph("input.placeholder")}[/]" : Esc(buffer))}";

    /// <summary>
    /// Input row with a synthetic block cursor at <paramref name="cursor"/>. The real
    /// terminal cursor is hidden while the live region is painted, so we draw a reverse-video
    /// cell at the edit position (Claude-Code style) to show where typing lands.
    /// </summary>
    public static string InputRowWithCursor(string buffer, int cursor)
        => string.Join("\n", InputRowsWithCursor(buffer, cursor));

    /// <summary>
    /// Render the input/compose area as one or more markup lines. A buffer containing embedded
    /// newlines (Alt+Enter / Ctrl+J multiline compose) renders as a prompt line plus continuation
    /// lines, each gutter-aligned under the prompt, with the synthetic block cursor placed on the
    /// correct visual line. Single-line buffers return exactly one row (unchanged behaviour).
    /// </summary>
    /// <summary>Per-visual-row geometry of the compose input render: the lead's visible column
    /// count and the (segment, offset, length) of the buffer chunk the row shows. Reported by
    /// <see cref="InputRowsWithCursor"/> so mouse click-to-position maps a (row, column) back to
    /// a buffer offset with the exact math that painted the row.</summary>
    public readonly record struct InputRowMeta(int LeadCols, int Seg, int Pos, int Take, bool Caret = false);

    public static List<string> InputRowsWithCursor(string buffer, int cursor, int width = 0, bool highlight = false)
        => InputRowsWithCursor(buffer, cursor, width, highlight, null);

    /// <summary>Overload reporting per-row <see cref="InputRowMeta"/> (parallel to the returned
    /// rows) from the same pass that painted them.</summary>
    public static List<string> InputRowsWithCursor(string buffer, int cursor, int width, bool highlight, List<InputRowMeta>? meta,
        string? placeholderOverride = null)
    {
        meta?.Clear();
        string cur = $"{RegionStyle.Color("input.cursorFg")} on {RegionStyle.Color("input.cursorBg")}";
        string fgIn = RegionStyle.Color("input.fg");
        // When highlight is on, every input row is wrapped in a shaded band (InputBg) spanning the
        // full width so the compose field reads as a contained region. Applied as a final pass over
        // the rows so the cursor/markup math below is unchanged (highlight=false is byte-identical).
        // Subtle treatment (option B): a thin accent left-rail + a FAINT shade FILLING the field row.
        // The shade starts flush at the rail (the leading space is inside the band, no gap) and spans
        // the full width so the field reads as one contained region - the faint colour keeps it from
        // looking like a heavy strip. The 2-space lead each row already carries becomes rail(1)+
        // space(1), so the text stays at its original column. highlight=false stays byte-identical.
        List<string> Shade(List<string> rows)
        {
            if (!highlight || width <= 0) return rows;
            var outp = new List<string>(rows.Count);
            foreach (var r in rows)
            {
                int vis = TuiMarkup.MarkupWidth(r);          // includes the 2 leading spaces
                // Fill the rest of the row with the faint shade: rail(1) + " " + body + pad == width.
                int pad = Math.Max(0, width - vis);
                string body = r.StartsWith("  ") ? r.Substring(2) : r;
                outp.Add($"[{RegionStyle.Color("input.railFg")}]{RegionStyle.Glyph("input.rail")}[/][on {InputBg}] {body}{new string(' ', pad)}[/]");
            }
            return outp;
        }
        string prompt = VoicePromptGlyph() ?? $"[{RegionStyle.Color("input.promptFg")}]{RegionStyle.Glyph("input.prompt")}[/]";
        // Continuation gutter for wrapped/multiline rows - dim vertical bar aligned under the prompt.
        string contGutter = $"[{RegionStyle.Color("input.continuationFg")}]{RegionStyle.Glyph("input.continuation")}[/]";
        string promptLead = $"  {prompt} ";
        string contLead   = $"  {contGutter} ";
        // Visible column cost of each lead ("  " + glyph + " "). Used to size the wrap width so a
        // wrapped row's text never runs under the terminal's right edge and soft-wraps with no gutter.
        int promptLeadCols = 2 + TuiMarkup.MarkupWidth(prompt) + 1;
        int contLeadCols   = 2 + TuiMarkup.MarkupWidth(contGutter) + 1;

        if (string.IsNullOrEmpty(buffer))
        {
            meta?.Add(new InputRowMeta(promptLeadCols, 0, 0, 0, Caret: true));
            string placeholder = placeholderOverride ?? RegionStyle.Glyph("input.placeholder");
            return Shade(new List<string>
            {
                $"{promptLead}[{cur}] [/]" + (placeholder.Length > 0 ? $"[{RegionStyle.Color("input.placeholderFg")}]{placeholder}[/]" : "")
            });
        }

        cursor = Math.Clamp(cursor, 0, buffer.Length);

        // Split into logical lines on embedded newlines, tracking which line+offset the cursor is on.
        var segments = buffer.Split('\n');
        int cursorLine = 0, cursorCol = cursor;
        for (int s = 0; s < segments.Length; s++)
        {
            if (cursorCol <= segments[s].Length) { cursorLine = s; break; }
            cursorCol -= segments[s].Length + 1; // +1 for the consumed newline
            cursorLine = s + 1;
        }

        // Build visual rows. Each logical segment is hard-wrapped (by character, so the block
        // cursor maps exactly to (row,col)) to the content width left of the gutter. The prompt
        // lead is used only for the very first visual row; every other row gets the dim gutter so
        // wrapped/continuation lines hang-indent under the prompt instead of hugging column 0.
        var rows = new List<string>();
        int cursorVRow = -1, cursorVCol = 0;
        for (int s = 0; s < segments.Length; s++)
        {
            string seg = segments[s];
            int pos = 0;
            bool firstOfSeg = true;
            while (true)
            {
                bool isFirstRowOverall = s == 0 && firstOfSeg;
                string lead = isFirstRowOverall ? promptLead : contLead;
                int leadCols = isFirstRowOverall ? promptLeadCols : contLeadCols;
                int cap = width > 0 ? Math.Max(1, width - leadCols) : int.MaxValue;
                int take = Math.Min(cap, seg.Length - pos);
                string chunk = seg.Substring(pos, take);
                // Does the cursor fall on this visual chunk? A cursor sitting exactly at the chunk's
                // trailing boundary belongs here only when it is also the segment end (append spot);
                // otherwise it rolls to the start of the next wrapped row.
                if (cursorVRow < 0 && s == cursorLine && cursorCol >= pos &&
                    (cursorCol < pos + take || (cursorCol == pos + take && pos + take == seg.Length && take < cap)))
                {
                    cursorVRow = rows.Count;
                    cursorVCol = cursorCol - pos;
                }
                meta?.Add(new InputRowMeta(leadCols, s, pos, take, Caret: cursorVRow == rows.Count));

                if (cursorVRow == rows.Count)
                {
                    int col = Math.Clamp(cursorVCol, 0, chunk.Length);
                    string before = Esc(chunk[..col]);
                    if (col >= chunk.Length)
                        rows.Add($"{lead}[{fgIn}]{before}[/][{cur}] [/]");
                    else
                    {
                        string at = Esc(chunk[col].ToString());
                        string after = Esc(chunk[(col + 1)..]);
                        rows.Add($"{lead}[{fgIn}]{before}[/][{cur}]{at}[/][{fgIn}]{after}[/]");
                    }
                }
                else
                {
                    rows.Add($"{lead}[{fgIn}]{Esc(chunk)}[/]");
                }

                pos += take;
                firstOfSeg = false;
                // A caret owed at the end of a row that is already full rolls onto its own continuation row
                // (as a terminal would): drawing its cell after `cap` columns made the row one cell too wide.
                if (pos >= seg.Length && !(cursorVRow < 0 && s == cursorLine && cursorCol == seg.Length)) break;
            }
        }
        return Shade(rows);
    }

    /// <summary>
    /// Rank slash-command entries against an as-you-type token (lower score = better, -1 =
    /// no match). Command-NAME matches always beat description-only matches, and a name PREFIX
    /// beats a name substring - so "/age" ranks "/agent" (prefix) above "/swarm" (whose
    /// description "multi-agent" merely contains "age"). Pure + shared by the preview and Tab.
    /// </summary>
    public static int CommandScore(string cmd, string desc, string filter)
    {
        var f = (filter ?? "").TrimStart('/').Trim().ToLowerInvariant();
        if (f.Length == 0) return 0;
        string c = cmd.TrimStart('/').ToLowerInvariant();
        if (c.StartsWith(f)) return c.Length - f.Length;          // best: name prefix (tighter wins)
        int ci = c.IndexOf(f, StringComparison.Ordinal);
        if (ci >= 0) return 100 + ci;                             // next: name substring
        int di = (desc ?? "").ToLowerInvariant().IndexOf(f, StringComparison.Ordinal);
        if (di >= 0) return 1000 + di;                            // last: description match
        return -1;
    }

    /// <summary>Entries that match <paramref name="filter"/>, best-ranked first.</summary>
    public static List<(string Cmd, string Desc)> RankCommands(string? filter, IReadOnlyList<(string Cmd, string Desc)> entries)
    {
        var f = (filter ?? "").TrimStart('/').Trim();
        if (f.Length == 0) return entries.ToList();
        return entries
            .Select(e => (e, score: CommandScore(e.Cmd, e.Desc, f)))
            .Where(t => t.score >= 0)
            .OrderBy(t => t.score)
            .ThenBy(t => t.e.Cmd.Length)
            .ThenBy(t => t.e.Cmd, StringComparer.OrdinalIgnoreCase)
            .Select(t => t.e)
            .ToList();
    }

    /// <summary>The top-ranked command for <paramref name="filter"/>, or null. Used by Tab.</summary>
    public static string? TopCommandMatch(string? filter, IReadOnlyList<(string Cmd, string Desc)> entries)
        => RankCommands(filter, entries).Select(e => e.Cmd).FirstOrDefault();

    /// <summary>Slash-command palette rows filtered + ranked by the current as-you-type token.</summary>
    public static List<string> SlashPalette(string? filter, IReadOnlyList<(string Cmd, string Desc)> entries, int selected = -1)
    {
        var f = (filter ?? "").TrimStart('/').Trim().ToLowerInvariant();
        var ranked = RankCommands(filter, entries);
        var rows = new List<string>();
        if (ranked.Count == 0) { rows.Add($"    [{Dim}]no commands match '{Esc(f)}'[/]"); return rows; }

        int start = WindowStart(ranked.Count, selected);
        int end = Math.Min(ranked.Count, start + PreviewWindow);
        if (start > 0) rows.Add($"    [{Dim}]{RegionStyle.Glyph("palette.up")} {start} more[/]");
        for (int i = start; i < end; i++)
        {
            var (cmd, desc) = ranked[i];
            rows.Add(i == selected
                ? $"  {PaletteSel} [{RegionStyle.Color("palette.itemFg")}]{Esc(cmd),-14}[/] [{Text}]{Esc(desc)}[/]"
                : $"    [{Accent}]{Esc(cmd),-14}[/] [{Muted}]{Esc(desc)}[/]");
        }
        if (end < ranked.Count) rows.Add($"    [{Dim}]{RegionStyle.Glyph("palette.down")} {ranked.Count - end} more[/]");
        return rows;
    }

    /// <summary>
    /// Live, web-app-style skills autocomplete shown beneath the input box while typing
    /// "/skill". Fuzzy-filters the loaded skill catalog by name OR description on the text
    /// after the command word, and renders each match as "name  description" (width-aware).
    /// Pure - no console I/O - so it is unit-testable.
    /// </summary>
    /// <summary>Skill names matching <paramref name="filter"/> (name or description), sorted.</summary>
    public static List<string> RankSkills(string? filter, IReadOnlyList<(string Name, string Desc)> skills)
    {
        var f = (filter ?? "").Trim().ToLowerInvariant();
        return skills
            .Where(s => f.Length == 0 || s.Name.ToLowerInvariant().Contains(f) || (s.Desc ?? "").ToLowerInvariant().Contains(f))
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => s.Name)
            .ToList();
    }

    public static List<string> SkillsPreview(string? filter, IReadOnlyList<(string Name, string Desc)> skills, int width, int selected = -1)
    {
        var f = (filter ?? "").Trim().ToLowerInvariant();
        var rows = new List<string>();
        if (skills.Count == 0)
        {
            rows.Add($"    [{Dim}]no skills loaded[/]");
            return rows;
        }

        var names = RankSkills(filter, skills);
        var descOf = skills.ToDictionary(s => s.Name, s => s.Desc, StringComparer.Ordinal);

        rows.Add($"  [{RegionStyle.Color("palette.titleFg")}]{RegionStyle.Glyph("palette.titleMark")}[/] [{RegionStyle.Color("palette.titleFg")}]skills[/] [{Dim}]({names.Count})[/]");
        if (names.Count == 0)
        {
            rows.Add($"    [{Dim}]no skills match '{Esc(f)}'[/]");
            return rows;
        }

        int nameW = names.Max(n => n.Length);
        int descBudget = Math.Max(16, Math.Max(8, width) - 6 - nameW - 2);
        int start = WindowStart(names.Count, selected);
        int end = Math.Min(names.Count, start + PreviewWindow);
        if (start > 0) rows.Add($"    [{Dim}]{RegionStyle.Glyph("palette.up")} {start} more[/]");
        for (int i = start; i < end; i++)
        {
            string name = names[i];
            string oneLine = Trunc(CollapseWs(descOf.GetValueOrDefault(name) ?? ""), descBudget);
            rows.Add(i == selected
                ? $"  {PaletteSel} [{RegionStyle.Color("palette.itemFg")}]{Esc(name.PadRight(nameW))}[/]  [{Text}]{Esc(oneLine)}[/]"
                : $"    [{Agent}]{Esc(name.PadRight(nameW))}[/]  [{Muted}]{Esc(oneLine)}[/]");
        }
        if (end < names.Count) rows.Add($"    [{Dim}]{RegionStyle.Glyph("palette.down")} {names.Count - end} more[/]");
        return rows;
    }

    /// <summary>Agent names best-matching <paramref name="filter"/> (<see cref="AgentMatch"/>), best first.</summary>
    public static List<string> RankAgents(string? filter, IReadOnlyList<(string Name, string Desc)> agents)
        => AgentMatch.Rank(filter, agents.Select(a => a.Name));

    /// <summary>Docked "/agent &lt;name&gt;" completion list: best matches first, one row per agent.</summary>
    public static List<string> AgentsPreview(string? filter, IReadOnlyList<(string Name, string Desc)> agents, int width, int selected = -1)
    {
        var rows = new List<string>();
        if (agents.Count == 0) { rows.Add($"    [{Dim}]no agents configured[/]"); return rows; }
        var names = RankAgents(filter, agents);
        rows.Add($"  [{RegionStyle.Color("palette.titleFg")}]{RegionStyle.Glyph("palette.titleMark")}[/] [{RegionStyle.Color("palette.titleFg")}]agents[/] [{Dim}]({names.Count})[/]");
        if (names.Count == 0) { rows.Add($"    [{Dim}]no agent matches '{Esc((filter ?? "").Trim())}'[/]"); return rows; }
        var descOf = agents.GroupBy(a => a.Name).ToDictionary(g => g.Key, g => g.First().Desc, StringComparer.Ordinal);
        int nameW = names.Max(n => n.Length);
        int descBudget = Math.Max(16, Math.Max(8, width) - 6 - nameW - 2);
        int start = WindowStart(names.Count, selected);
        int end = Math.Min(names.Count, start + PreviewWindow);
        if (start > 0) rows.Add($"    [{Dim}]{RegionStyle.Glyph("palette.up")} {start} more[/]");
        for (int i = start; i < end; i++)
        {
            string name = names[i];
            string oneLine = Trunc(CollapseWs(descOf.GetValueOrDefault(name) ?? ""), descBudget);
            rows.Add(i == selected
                ? $"  {PaletteSel} [{RegionStyle.Color("palette.itemFg")}]{Esc(name.PadRight(nameW))}[/]  [{Text}]{Esc(oneLine)}[/]"
                : $"    [{Agent}]{Esc(name.PadRight(nameW))}[/]  [{Muted}]{Esc(oneLine)}[/]");
        }
        if (end < names.Count) rows.Add($"    [{Dim}]{RegionStyle.Glyph("palette.down")} {names.Count - end} more[/]");
        return rows;
    }

    /// <summary>Compatibility projection for callers with name/description-only tool metadata.</summary>
    public static List<string> RankTools(string? filter, IReadOnlyList<(string Name, string Desc)> tools)
        => ToolCatalog.Rank(filter, tools.Select(t => new ToolCatalog.Entry(t.Name, t.Desc, "Runtime", "Local")).ToArray())
            .Select(t => t.Name).ToList();

    /// <summary>Width-bounded tool preview for the legacy name/description catalog shape.</summary>
    public static List<string> ToolsPreview(string? filter, IReadOnlyList<(string Name, string Desc)> tools, int width, int selected = -1)
        => ToolsPreview(filter, new ToolCatalog.Snapshot("Available tools",
            tools.Select(t => new ToolCatalog.Entry(t.Name, t.Desc, "Runtime", "Local")).ToArray()), width, selected);

    /// <summary>Grouped, fuzzy-ranked preview with one selectable row per tool, plus selected description.</summary>
    internal static List<string> ToolsPreview(string? filter, ToolCatalog.Snapshot catalog, int width,
        int selected = -1, int maxRows = 12)
    {
        width = Math.Max(1, width); maxRows = Math.Max(1, maxRows);
        string Clip(string text) => TuiMarkup.TruncateMarkup(text, width, "");
        var matches = ToolCatalog.Rank(filter, catalog.Entries);
        var rows = new List<string>
        {
            $"  [{Accent}]tools[/] [{Muted}]{Esc(catalog.Scope)}[/] [{Dim}]({matches.Count}/{catalog.Entries.Count})[/]"
        };
        if (!catalog.Initialized) rows.Add($"    [{Dim}]Tool catalog not initialized for this scope.[/]");
        else if (matches.Count == 0)
            rows.Add($"    [{Dim}]{(catalog.Entries.Count == 0 ? "No tools available in this scope." : "No tools match: " + Esc(filter ?? ""))}[/]");
        else
        {
            int capacity = Math.Max(1, Math.Min(PreviewWindow, maxRows - 4));
            int focus = Math.Clamp(selected < 0 ? 0 : selected, 0, matches.Count - 1);
            int start = WindowStart(matches.Count, focus, capacity);
            int end = Math.Min(matches.Count, start + capacity);
            for (int i = start; i < end; i++)
            {
                var tool = matches[i];
                string prefix = i == selected ? RegionStyle.PlainGlyph("palette.selected") + " " : "  ";
                string label = $"{tool.Kind} · {tool.Group}";
                int groupWidth = Math.Min(24, Math.Max(8, width / 3));
                string group = TuiMarkup.TruncatePlain(label, groupWidth);
                group += new string(' ', Math.Max(0, groupWidth - TuiMarkup.Width(group)));
                rows.Add(width < 60
                    ? $"  [{(i == selected ? RegionStyle.Color("palette.selectedFg") : Dim)}]{Esc(prefix)}[/][{(i == selected ? RegionStyle.Color("palette.itemFg") : Agent)}]{Esc(tool.Name)}[/]"
                    : $"  [{(i == selected ? RegionStyle.Color("palette.selectedFg") : Dim)}]{Esc(prefix)}{Esc(group)}[/] [{(i == selected ? RegionStyle.Color("palette.itemFg") : Agent)}]{Esc(tool.Name)}[/]");
            }
            rows.Add($"    [{Dim}]{start + 1}-{end}/{matches.Count} · ↑↓ select · Tab/Enter choose[/]");
            if (selected >= 0)
                rows.Add($"    [{Muted}]{Esc(matches[focus].Kind + " · " + matches[focus].Group + ": " + CollapseWs(matches[focus].Description))}[/]");
        }
        if (!string.IsNullOrWhiteSpace(catalog.Note)) rows.Add($"    [{Dim}]{Esc(catalog.Note)}[/]");
        return rows.Take(maxRows).Select(Clip).ToList();
    }

    /// <summary>Readable grouped /tools output. Exact tool-name queries retain the full description.</summary>
    internal static List<string> ToolsListing(string? filter, ToolCatalog.Snapshot catalog, int width)
    {
        int bodyWidth = Math.Max(1, width - 4);
        var matches = ToolCatalog.Rank(filter, catalog.Entries);
        var exact = matches.Where(t => t.Name.Equals(filter?.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0) matches = exact;
        var rows = new List<string> { $"[{Muted}]{Esc(catalog.Scope)} · {matches.Count}/{catalog.Entries.Count} tools[/]" };
        if (!string.IsNullOrWhiteSpace(catalog.Note))
            rows.AddRange(TuiMarkup.WrapMarkup($"[{Dim}]{Esc(catalog.Note)}[/]", bodyWidth));
        if (!catalog.Initialized) rows.Add($"[{Dim}]Tool catalog not initialized for this scope.[/]");
        else if (matches.Count == 0) rows.Add($"[{Dim}]No tools match in this scope.[/]");
        foreach (var group in matches.GroupBy(t => (t.Kind, t.Group)))
        {
            rows.Add("");
            rows.AddRange(TuiMarkup.WrapMarkup($"[{Accent} bold]{Esc(group.Key.Kind)} · {Esc(group.Key.Group)} ({group.Count()})[/]", bodyWidth));
            foreach (var tool in group)
            {
                rows.AddRange(TuiMarkup.WrapMarkup($"[{Agent}]{Esc(tool.Name)}[/]", bodyWidth));
                bool selectedTool = string.Equals(filter?.Trim(), tool.Name, StringComparison.OrdinalIgnoreCase);
                string description = selectedTool ? tool.Description : TuiMarkup.TruncatePlain(CollapseWs(tool.Description), Math.Max(1, bodyWidth - 2));
                if (description.Length > 0)
                    foreach (string line in TuiMarkup.WrapMarkup($"[{Muted}]{Esc(description)}[/]", Math.Max(1, bodyWidth - 2)))
                        rows.Add("  " + line);
            }
        }
        return rows;
    }

    /// <summary>
    /// Live, web-app-style sessions autocomplete shown beneath the input box while typing
    /// "/resume". Fuzzy-filters resumable sessions by id OR first-message preview on the text
    /// after the command word, and renders each match as "id  preview" (width-aware). Pure.
    /// </summary>
    /// <summary>Session ids matching <paramref name="filter"/> (id or preview), in catalog order.</summary>
    public static List<string> RankSessions(string? filter, IReadOnlyList<(string Id, string Preview, string? Tag)> sessions)
    {
        var f = (filter ?? "").Trim().ToLowerInvariant();
        return sessions
            .Where(se => f.Length == 0 || se.Id.ToLowerInvariant().Contains(f)
                || (se.Preview ?? "").ToLowerInvariant().Contains(f)
                || (se.Tag ?? "").ToLowerInvariant().Contains(f))
            .Select(se => se.Id)
            .ToList();
    }

    public static List<string> SessionsPreview(string? filter, IReadOnlyList<(string Id, string Preview, string? Tag)> sessions, int width, int selected = -1)
        => SessionsPreview(filter, sessions, width, selected, 0);

    /// <summary>
    /// As above with a marquee offset for the SELECTED row: when its one-line preview exceeds the
    /// column budget, the visible window starts <paramref name="marqueeOffset"/> characters in
    /// (wrapping past the end through a separator), so a slow idle-timer tick scrolls the full
    /// preview text under the cursor. Unselected rows keep the plain truncation.
    /// </summary>
    public static List<string> SessionsPreview(string? filter, IReadOnlyList<(string Id, string Preview, string? Tag)> sessions, int width, int selected, int marqueeOffset)
    {
        var f = (filter ?? "").Trim().ToLowerInvariant();
        var rows = new List<string>();
        if (sessions.Count == 0)
        {
            rows.Add($"    [{Dim}]no resumable sessions[/]");
            return rows;
        }

        var ids = RankSessions(filter, sessions);
        var prevOf = sessions.ToDictionary(se => se.Id, se => se.Preview, StringComparer.Ordinal);
        var tagOf = sessions.ToDictionary(se => se.Id, se => se.Tag, StringComparer.Ordinal);

        rows.Add($"  [{RegionStyle.Color("palette.titleFg")}]{RegionStyle.Glyph("palette.titleMark")}[/] [{RegionStyle.Color("palette.titleFg")}]resume[/] [{Dim}]({ids.Count})[/]");
        if (ids.Count == 0)
        {
            rows.Add($"    [{Dim}]no sessions match '{Esc(f)}'[/]");
            return rows;
        }

        // Tagged sessions surface the TAG as the primary label (timestamp id folds into the
        // preview column as muted detail); untagged rows keep the timestamp-first layout. The
        // label column is padded to the widest primary label so the preview column stays aligned.
        string PrimaryOf(string id) => tagOf.GetValueOrDefault(id) is { Length: > 0 } tg ? tg : id;
        int idW = ids.Max(i => PrimaryOf(i).Length);
        int prevBudget = Math.Max(16, Math.Max(8, width) - 6 - idW - 2);
        int start = WindowStart(ids.Count, selected);
        int end = Math.Min(ids.Count, start + PreviewWindow);
        if (start > 0) rows.Add($"    [{Dim}]{RegionStyle.Glyph("palette.up")} {start} more[/]");
        for (int i = start; i < end; i++)
        {
            string id = ids[i];
            string primary = PrimaryOf(id);
            string detail = ReferenceEquals(primary, id) || primary == id ? "" : id + "  ";
            string full = detail + CollapseWs(prevOf.GetValueOrDefault(id) ?? "");
            string oneLine = i == selected
                ? Marquee(full, prevBudget, marqueeOffset)
                : Trunc(full, prevBudget);
            rows.Add(i == selected
                ? $"  {PaletteSel} [{RegionStyle.Color("palette.itemFg")}]{Esc(primary.PadRight(idW))}[/]  [{Text}]{Esc(oneLine)}[/]"
                : $"    [{Agent}]{Esc(primary.PadRight(idW))}[/]  [{Muted}]{Esc(oneLine)}[/]");
        }
        if (end < ids.Count) rows.Add($"    [{Dim}]{RegionStyle.Glyph("palette.down")} {ids.Count - end} more[/]");
        return rows;
    }

    /// <summary>
    /// Live fuzzy file picker shown beneath the input box while typing an "@" file reference
    /// (Claude-Code style). Filters the provided relative-path catalog by a subsequence match
    /// on the text after "@", ranking shorter / earlier matches first. Width-aware, pure.
    /// </summary>
    /// <summary>Files matching <paramref name="filter"/>, best fuzzy match first (capped).</summary>
    public static List<string> RankFiles(string? filter, IReadOnlyList<string> files)
    {
        var f = (filter ?? "").Trim();
        if (files.Count == 0) return new();
        if (f.Length == 0) return files.Take(64).ToList();
        return files
            .Select(path => (path, score: FuzzyScore(path, f)))
            .Where(t => t.score >= 0)
            .OrderBy(t => t.score).ThenBy(t => t.path.Length)
            .ThenBy(t => t.path, StringComparer.OrdinalIgnoreCase)
            .Select(t => t.path)
            .ToList();
    }

    public static List<string> FilesPreview(string? filter, IReadOnlyList<string> files, int width, int selected = -1, bool installDirHint = false)
    {
        var f = (filter ?? "").Trim();
        var rows = new List<string>();
        if (files.Count == 0)
        {
            rows.Add($"    [{Dim}]no files indexed[/]");
            // When the only reason there are no useful files is that @ is indexing mux's own
            // install dir, tell the user how to point it at their project.
            if (installDirHint)
                rows.Add($"    [{Warn}]@ is indexing the mux install dir - launch with --workspace <path>[/]");
            return rows;
        }

        var matches = RankFiles(filter, files);
        string hint = installDirHint ? $" [{Warn}](install dir - use --workspace)[/]" : "";
        rows.Add($"  [{RegionStyle.Color("palette.titleFg")}]{RegionStyle.Glyph("palette.titleMark")}[/] [{RegionStyle.Color("palette.titleFg")}]files[/] [{Dim}](@{Esc(f)})[/]{hint}");
        if (matches.Count == 0)
        {
            rows.Add($"    [{Dim}]no files match '@{Esc(f)}'[/]");
            return rows;
        }

        int budget = Math.Max(16, Math.Max(8, width) - 6);
        int start = WindowStart(matches.Count, selected);
        int end = Math.Min(matches.Count, start + PreviewWindow);
        if (start > 0) rows.Add($"    [{Dim}]{RegionStyle.Glyph("palette.up")} {start} more[/]");
        for (int i = start; i < end; i++)
        {
            rows.Add(i == selected
                ? $"  {PaletteSel} [{RegionStyle.Color("palette.itemFg")}]{Esc(Trunc(matches[i], budget))}[/]"
                : $"    [{Agent}]{Esc(Trunc(matches[i], budget))}[/]");
        }
        if (end < matches.Count) rows.Add($"    [{Dim}]{RegionStyle.Glyph("palette.down")} {matches.Count - end} more[/]");
        return rows;
    }

    /// <summary>The best (top-ranked) file match for an "@" filter, or null when none match.
    /// Mirrors <see cref="FilesPreview"/> ranking so Tab accepts what the preview shows first.</summary>
    public static string? TopFileMatch(string? filter, IReadOnlyList<string> files)
        => RankFiles(filter, files).FirstOrDefault();

    /// <summary>
    /// Subsequence fuzzy score: lower is better, -1 = no match. Rewards matches against the
    /// file name (after the last '/') and contiguous runs; a plain substring beats a scattered
    /// subsequence. Case-insensitive.
    /// </summary>
    private static int FuzzyScore(string path, string filter)
    {
        if (filter.Length == 0) return 0;
        string p = path.ToLowerInvariant();
        string q = filter.ToLowerInvariant();

        // Strong preference: substring hit (in the file name first, then the full path).
        int slash = p.LastIndexOf('/');
        string name = slash >= 0 ? p[(slash + 1)..] : p;
        int nameHit = name.IndexOf(q, StringComparison.Ordinal);
        if (nameHit >= 0) return nameHit;                 // best: earlier in the file name
        int pathHit = p.IndexOf(q, StringComparison.Ordinal);
        if (pathHit >= 0) return 100 + pathHit;           // next: substring somewhere in path

        // Fallback: in-order subsequence; score by span length (tighter = better).
        int qi = 0, first = -1, last = -1;
        for (int i = 0; i < p.Length && qi < q.Length; i++)
            if (p[i] == q[qi]) { if (first < 0) first = i; last = i; qi++; }
        if (qi < q.Length) return -1;                     // not a subsequence at all
        return 1000 + (last - first);
    }

    /// <summary>
    /// The v0.12.0 M2 TaskBoard strip (Ctrl+T): a one-line progress bar over the shared team
    /// board plus up to a few color-coded task rows (pending=dim, in-progress=accent,
    /// blocked=warn, done=ok, failed=err). Pure - the driver passes a tally + pre-flattened
    /// rows (id, status, owner, subject) so this stays free of any State dependency and is
    /// unit-testable. Rendered with auto-wrap OFF by the live region like every other strip.
    /// </summary>
    public static List<string> TaskBoardStrip(
        int total, int done, int inProgress, int blocked, int failed,
        IReadOnlyList<(string Id, string Status, string? Owner, string Subject, int Artifacts)> rows,
        int maxRows = 5, int offset = 0)
    {
        var outRows = new List<string>();
        int segs = 6;
        int filled = total > 0 ? (int)System.Math.Round(segs * (double)done / total) : 0;
        filled = System.Math.Clamp(filled, 0, segs);
        string bar = new string('\u2593', filled) + new string('\u2591', segs - filled);
        string blockedNote = blocked > 0 ? $" [{Warn}]\u00b7 {blocked} blocked[/]" : "";
        string failedNote = failed > 0 ? $" [{Err}]\u00b7 {failed} failed[/]" : "";
        outRows.Add($"  [{Accent}]\u25a4 board[/] [{Dim}]{bar}[/] [{Text}]{done}/{total} done[/]{blockedNote}{failedNote}");

        if (total == 0)
        {
            outRows.Add($"    [{Dim}]no tasks yet[/]");
            return outRows;
        }

        // Window the (possibly long) task list through a maxRows-tall viewport scrollable with
        // Up/Down while the Ctrl+T strip is open (offset clamped by the driver). The "above" /
        // "more" affordances show how many rows are hidden in each direction so the user knows
        // there is more to scroll to.
        int maxOffset = System.Math.Max(0, rows.Count - maxRows);
        offset = System.Math.Clamp(offset, 0, maxOffset);
        if (offset > 0)
            outRows.Add($"    [{Dim}]{RegionStyle.Glyph("palette.up")} {offset} above[/]");
        int shown = System.Math.Min(maxRows, rows.Count - offset);
        for (int i = 0; i < shown; i++)
        {
            var (id, status, owner, subject, artifacts) = rows[offset + i];
            string tint = status switch
            {
                "InProgress" => Accent,
                "Blocked" => Warn,
                "Done" => Ok,
                "Failed" => Err,
                _ => Dim,
            };
            string glyph = status switch
            {
                "Done" => "\u2713",
                "Failed" => "\u2717",
                "InProgress" => "\u25cf",
                "Blocked" => "\u25cb",
                _ => "\u00b7",
            };
            string who = string.IsNullOrEmpty(owner) ? "" : $" [{Dim}]@{Esc(owner)}[/]";
            string subj = subject ?? "";
            if (subj.Length > 48) subj = subj[..47] + "\u2026";
            string files = artifacts > 0 ? $" [{Dim}]\U0001F4CE{artifacts}[/]" : "";
            outRows.Add($"    [{tint}]{glyph}[/] [{Dim}]{Esc(id)}[/] [{Text}]{Esc(subj)}[/]{who}{files}");
        }
        int below = rows.Count - offset - shown;
        if (below > 0)
            outRows.Add($"    [{Dim}]{RegionStyle.Glyph("palette.down")} +{below} more[/]");
        return outRows;
    }
}
