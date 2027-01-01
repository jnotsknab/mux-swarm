using System.Text;

namespace MuxSwarm.Engine.Tui;

/// <summary>
/// The interactive live-region TUI driver (v0.11.0, Workstream G Option B). Owns a single
/// <see cref="LiveRegion"/> and a <see cref="LineEditor"/>, and is the only object that
/// talks to the real console for the TUI. It gives the renderer its Claude-Code feel:
/// a pinned footer (context meter + mode badges) and an input box at the bottom, with the
/// transcript flowing up into the terminal's NATIVE scrollback above it - no DECSTBM scroll
/// region and no alternate screen buffer, so scrollback survives and nothing is stranded.
///
/// Threading: all public methods must be called under MuxConsole.ConsoleLock (the existing
/// global serialization point), matching how every other MuxConsole writer behaves.
///
/// Teardown is guaranteed: <see cref="Shutdown"/> resets the scroll region (none),
/// re-shows the cursor, restores Ctrl-C handling, and clears the live region. It is wired
/// to AppDomain.ProcessExit / Console.CancelKeyPress by the installer.
/// </summary>
internal sealed partial class TuiDriver
{
    private readonly ITuiTerminal _term;
    private readonly LiveRegion _region;
    private readonly LineEditor _editor = new();

    // footer state
    private uint _tokens, _threshold, _cached;
    // Static per-session overhead (system prompt + serialized tool schemas), shown as a
    // breakdown in the footer so a fresh session\u0027s baseline context is explained.
    private uint _sysTokens, _toolTokens;
    private bool _plan, _ultra, _psub, _sub, _giga;
    private string? _effort;   // reasoning-effort chip (low/med/high/xhigh/max or custom), null = hidden
    private string? _sessionId; // active session id badge, null = hidden

    // streaming state - partial (un-newlined) tail shown live above the footer
    private readonly StringBuilder _streamTail = new();
    private bool _streaming;
    // True until the FIRST answer line of the current streamed assistant block is committed, so a
    // single grey lead dot (Claude-Code style) is stamped once per OUTPUT BLOCK - not per line and
    // not per turn. Set in BeginStream, cleared when the first non-reasoning line commits.
    private bool _streamBlockDotPending;
    // Left margin for streamed agent prose/reasoning so every line aligns under the lead dot's TEXT.
    // The output dot is rendered "  *" (dot at col 2, matching the turn-header marker and tool-call
    // dot), so its text begins at col 4. The first line of a block uses the dot prefix; later lines
    // use this 4-space indent so the whole block reads as one column under "* <agent>".
    private const string StreamIndent = "    ";
    // Stream repaint coalescing: model tokens arrive many-per-second and a full live-frame rebuild
    // per token (BuildLiveFrame re-runs the markdown renderer over the whole growing tail) is what
    // makes non-ACP streaming look chunky. We mark the live tail dirty per chunk but only actually
    // repaint on a ~30fps budget; completed-line commits + EndStream still flush immediately, so no
    // content is ever lost - only the intra-frame live-tail preview is throttled.
    private long _lastStreamPaintTicks;
    private const long StreamPaintIntervalTicks = TimeSpan.TicksPerMillisecond * 33;
    // One-shot trailing flush for the stream throttle: when a tail repaint is SKIPPED by the
    // 33ms budget and no later chunk arrives to paint it, the freshest tail would never reach
    // the screen (bursty providers deliver many chunks in one flush, then go quiet - the user
    // saw the first word and then nothing until the next tool call/scroll repaint). The timer
    // guarantees the final skipped state lands within one throttle interval.
    private System.Threading.Timer? _streamTrailTimer;
    private bool _streamTrailArmed;
    // True when the current stream tail is reasoning content (rendered grey+italic to distinguish
    // it from the final answer). Flushed/reset on a type switch so reasoning and answer never blend.
    private bool _streamReasoning;

    // Buffer of contiguous GFM table source rows seen during streaming. Markdown tables need
    // the whole block to align columns, but the stream commits one line at a time - so table
    // rows are accumulated here and rendered as a single aligned block when a non-table line
    // (or the stream end) breaks the run. See FlushTableBuffer.
    private readonly List<string> _tableBuf = new();

    // Buffer for a fenced code block (``` ... ```). While inside a fence, raw lines are kept
    // verbatim and rendered as a code panel on close; this is the code analog of _tableBuf.
    private readonly List<string> _codeBuf = new();
    private bool _inFence;
    private string _fenceLang = "";
    private string _fenceOpen = "";   // the opening fence line: only a matching fence closes the block

    // True after a tool call/result block commits, so the NEXT agent text block gets a single
    // blank-line separator above it (visual breathing room between a tool block and prose).
    // Consumed (and reset) the next time streamed assistant text is committed.
    private bool _pendingGap;

    // thinking/working spinner state - a single live line shown above the rule while the
    // agent is reasoning or calling tools (replaces the inline \r spinner, which would
    // fight the live region). Animated by the caller via SetThinking.
    private string? _thinkingText;
    private int _thinkFrame;   // spinner animation cell, advanced on each SetThinking tick

    // Consolidated active-sub-agent activity: one entry per running collapsed sub-agent, shown
    // as a compact stacked panel above the footer while delegation runs. Pushed by MuxConsole's
    // single shared ticker (no per-agent spinner), so concurrent parallel agents never flicker.
    private IReadOnlyList<(string Agent, string Status, string Tint)> _subAgents = System.Array.Empty<(string, string, string)>();
    private int _subAgentFrame;
    private int _subAgentsHidden;   // at work without a row here: background jobs, and those hidden by hand

    // v0.12.0 M1 - inline Agent View dashboard. The backslash key foregrounds a keyboard-
    // navigable session list over the running sub-agents (the existing _subAgents snapshot);
    // Enter attaches the selected agent's buffered stream through the same sub-agent expand
    // machinery used by Ctrl+E. Rendered INSIDE the live region (BuildLiveFrame) so scrollback
    // is preserved - never an alt-screen takeover. Bypassed entirely when not open, so the
    // off-dashboard path is byte-identical to today's frame.
    private readonly AgentView _agentView = new();
    private volatile bool _agentViewActive;
    // The /background jobs dashboard (v0.12.4): same inline pattern as the Agent View but over the
    // detached-job registry (running AND finished), so a finished bg agent stays reachable after
    // its lane vanishes from the backslash view.
    private readonly JobView _jobView = new();
    private volatile bool _jobViewActive;

    private readonly WorkflowView _workflowView = new();
    private volatile bool _workflowViewActive;
    private readonly PromptModalView _promptModal = new();
    private volatile bool _promptModalActive;
    // The sub-agent the user last FOREGROUNDED via the backslash dashboard. Ctrl+E sticks to
    // this agent (toggling its panel) instead of snapping back to the latest-registered
    // capture, so the quick-open key tracks the user's chosen focus. Null = no explicit
    // focus yet (Ctrl+E falls back to the most-recent running sub-agent).
    private volatile string? _foregroundAgent;

    // v0.12.0 M2 - team TaskBoard strip (Ctrl+T). A decoupled provider supplies a point-in-time
    // board snapshot (tally + flattened rows) so the driver never references State/Teams directly.
    // Null provider or null snapshot => no board => the strip never renders (off-team byte-identical).
    private volatile bool _taskBoardVisible;
    // Scroll offset into the (possibly long) task list while the Ctrl+T strip is open. Up/Down at
    // the idle prompt (empty buffer) adjust it; reset to 0 whenever the strip is toggled.
    private int _taskBoardOffset;
    // Rows shown in the strip viewport - kept in sync with TaskBoardStrip's maxRows so the driver
    // clamps the offset against the same window the component renders.
    private const int TaskBoardWindow = 5;
    public bool TaskBoardVisible => _taskBoardVisible;
    public Func<(int Total, int Done, int InProgress, int Blocked, int Failed,
        IReadOnlyList<(string Id, string Status, string? Owner, string Subject, int Artifacts)> Rows)?>? TaskBoardProvider { get; set; }

    // M4 Mailbox: per-agent message-log provider for the Agent View 'm' key. Given an agent name,
    // returns pre-formatted markup rows of that agent's inbox history (oldest-first), or empty.
    // Null when no team mailbox is active (the 'm' key is then a no-op).
    public Func<string, IReadOnlyList<string>>? MessageLogProvider { get; set; }

    /// <summary>Services one queued background ask (argument: caller already owns the pump).
    /// Returns true when a modal ran. Polled by whichever loop currently consumes the pump.</summary>
    public Func<bool, bool>? BackgroundAskPump { get; set; }

    // Opens the inline Agent View dashboard from the IDLE prompt (the backslash key). MuxConsole
    // wires this to TuiEnterAgentView(), which builds the running-agent snapshot + body provider
    // from the live capture registry. Null or returns false => no agents running => backslash falls
    // through to the editor as a literal char. Mirrors the mid-turn EscapeKeyListener onAgents path.
    public Func<bool>? AgentViewOpener { get; set; }

    /// <summary>
    /// Optional callback to expand/collapse the live sub-agent panel at the idle prompt, mirroring
    /// the mid-turn EscapeKeyListener Ctrl+E path (MuxConsole.TuiExpandLatestInline). When set and
    /// sub-agents are running, the prompt's Ctrl+E targets the live panel (toggle open/closed)
    /// instead of the transcript NAV overlay, so a /background or /swarm panel can be closed from
    /// the prompt. Returns true if it opened a panel. Set by the console wiring alongside
    /// AgentViewOpener; null at the top-level menu.
    /// </summary>
    public Func<bool>? OnSubAgentExpand { get; set; }

    /// <summary>
    /// Optional idle-prompt picker for DETACHED interactive sessions (v0.12.0 /detach). When the
    /// backslash key is pressed at the prompt and no sub-agents are running to foreground, this is
    /// invoked; if it returns a non-null command string (e.g. "/attach sess2") the ReadLine loop
    /// returns that line so it routes through the normal /attach dispatch. Returns null when the
    /// user cancels or there is nothing to attach (then backslash inserts literally). Set by the
    /// console wiring; null at construction.
    /// </summary>
    public Func<string?>? AttachPicker { get; set; }

    // Mid-turn EXPAND slot (generic). Any expandable block - a running sub-agent's buffered
    // transcript OR a finished large tool result - can be toggled open with Ctrl+E into a single
    // bounded panel rendered INSIDE the repaintable live region (see BuildLiveFrame), never
    // committed to scrollback. Toggling open/closed and live stream updates repaint in place with
    // zero append spam (the old approach appended a fresh panel per keypress, flooding scrollback).
    // Only one block is expanded at a time; opening another switches the slot. A second Ctrl+E on
    // the same block (or stream end / turn end) collapses it.
    private enum ExpandKind { None, SubAgent, ToolResult, Diff }
    private ExpandKind _expandKind = ExpandKind.None;
    private string _expandKey = "";       // identity for toggle-match (agent name, or "tool#<idx>")
    private string _expandTitle = "";     // panel header label
    private string _expandBody = "";      // current body (refreshed live for sub-agents)
    private string _expandTint = "";      // border tint
    private bool _expandError;            // render with error styling
    private bool _expandAnchorTail;       // true: keep newest (sub-agent); false: keep first (tool)
    private bool Expanded => _expandKind != ExpandKind.None && _expandBody.Length > 0;

    // pending tool call awaiting its result for a one-line merge. Shown live (running glyph)
    // above the footer while the tool runs, then committed as a single merged line when the
    // result lands. Flushed as its own committed line if any other content commits first.
    private (string Tool, string? Args)? _pendingTool;

    // Most-recent RESOLVED tool result, HELD in the live region so its completion dot can pulse
    // SLOWLY (a "settling" beat, ~3x slower than the in-flight dot). It is flushed down to static
    // scrollback the instant any other content commits (next tool call / stream / line), so only
    // ONE completion dot ever pulses at a time, just above the footer. Stores everything needed to
    // re-emit the merged line + retain its expandable block on flush. Null = nothing settling.
    private (string Tool, string? Args, string Result, bool Error, bool Expandable, string? ExpandBody)? _settling;

    // Wall-clock timers surfaced as footer badges. _sessionStart is fixed at construction
    // (total session age, shown by the session timer). _turnStart is set when the user submits
    // input (turn begins) and cleared at turn end, capturing the elapsed span into _lastTurn -
    // so the footer shows a live ticking turn timer while the model works and the LAST turn's
    // duration (dimmed) while idle.
    private readonly DateTime _sessionStart = DateTime.UtcNow;
    private DateTime? _turnStart;
    private TimeSpan? _lastTurn;

    // Session tool-call count pushed by the orchestrator (the footer "calls N" chip).
    private uint _toolCalls;

    // Resolved model id pushed by the orchestrator (the footer model chip). Null = hidden.
    private string? _model;

    // Mode-pulse window: when ultra/giga is toggled ON, the mode chip breathes for a short
    // period (PulseSecs) then goes static. Frame index rides the shared ~100ms ticker paints.
    private DateTime? _modePulseUntil;
    private const double ModePulseSecs = 3.0;

    // Active sub-agent lane tint for gutter attribution on committed transcript lines. Null
    // for the primary agent (no gutter); set to a per-agent color while a sub-agent/specialist
    // is producing output so its lines carry a colored bar. Owned by the caller via SetLaneTint.
    private string? _laneTint;

    /// <summary>Informative-line threshold above which a collapsed result is Ctrl+E-expandable.
    /// Owned by the caller (config-driven); 0 disables the affordance entirely.</summary>
    private int _collapseToolLines = 3;
    public void SetCollapseThreshold(int lines) => _collapseToolLines = Math.Max(0, lines);

    /// <summary>Blank lines emitted below a tool/delegation block before following agent prose
    /// (docked-below separator). 0 = tight. Owned by the caller (console.delegationSpacing).</summary>
    private int _blockGap = 1;
    public void SetBlockGap(int lines) => _blockGap = Math.Max(0, lines);

    /// <summary>Rows scrolled per Ctrl+U / Ctrl+D step while paging the frame viewport at the idle
    /// prompt (console.scrollSpeedRows). PgUp/PgDn and Ctrl+B/Ctrl+F stay full-page. Min 1.</summary>
    private int _scrollSpeedRows = 1;
    public void SetScrollSpeedRows(int rows) => _scrollSpeedRows = Math.Max(1, rows);

    /// <summary>Shade the user input/compose field on a band (console.inputHighlight).</summary>
    private bool _inputHighlight = true;
    public void SetInputHighlight(bool on) => _inputHighlight = on;

    /// <summary>Render expanded tool-result card bodies as muted markdown (console.cardMarkdown).</summary>
    private bool _cardMarkdown = true;
    public void SetCardMarkdown(bool on)
    {
        if (_cardMarkdown == on) return;
        _cardMarkdown = on;
        InvalidateFrameRowCounts();
    }

    /// <summary>Invalidate cached frame-row renders + force a repaint after a live change that only
    /// alters row STYLING, not geometry (e.g. console.contentBackgrounds). Row widths/counts are
    /// unchanged — background SGR is zero visible width — so this just re-renders in place.</summary>
    public void RefreshStyling()
    {
        InvalidateFrameRowCounts();
        ForceRedraw();
    }

    /// <summary>Capture a multi-line paste as one literal block (console.bracketedPaste, DECSET 2004)
    /// instead of submitting on the first embedded newline.</summary>
    private bool _bracketedPaste = true;
    public void SetBracketedPaste(bool on)
    {
        _bracketedPaste = on;
        _frame.BracketedPaste = on;
        try { _term.Write(on ? Ansi.BracketedPasteOn : Ansi.BracketedPasteOff); _term.Flush(); } catch { /* ignore */ }
    }

    // Wheel scrollback (frame engine only): the MouseHandler owns SGR mode + event classification;
    // the idle-prompt loop drains the raw report bytes (shared ReadKey/unget machinery) and feeds
    // them here. Wheel up/down maps onto the SAME FrameScrollBy path Ctrl+U/Ctrl+D use, stepping
    // console.scrollSpeedRows rows per notch. Press/Release/Drag are classified + dispatched to
    // (currently unwired) sinks so click-to-interact / drag-select are additive later.
    private readonly MouseHandler _mouse;
    private bool MouseTracking => _mouse.Enabled;

    /// <summary>True when SGR mouse reporting is live (frame engine, preset != off, not suspended).
    /// Read by the mid-turn EscapeKeyListener so it knows an ESC may be a mouse-report prefix.</summary>
    public bool MouseReportingActive => MouseTracking;

    /// <summary>Mid-turn wheel scroll (called on the EscapeKeyListener thread via MuxConsole hook):
    /// step console.scrollSpeedRows per net notch through the same FrameScrollBy path, then repaint.
    /// Thread-safety: the caller (MuxConsole.TuiWheelScroll) takes ConsoleLock before invoking.</summary>
    public void WheelScrollBy(int netWheelDir)
    {
        if (OnWheelScroll(netWheelDir)) Repaint();
    }
    // Win32 delivery path (Windows console hosts only): mouse arrives as MOUSE_EVENT input records
    // that Console.ReadKey discards, so it is read via Win32ConsoleInput (ReadConsoleInputW +
    // ENABLE_MOUSE_INPUT + QuickEdit off) and fed into the same MouseHandler seam as the Unix VT path.
    private bool _win32Mouse;

    // Hermes-style mouse preset: off = no reporting; wheel = report + wheel scrollback only
    // (press/release/drag parsed + swallowed); buttons = report + wheel + press/release/drag
    // dispatched to their sinks. Default "buttons" (full mouse control) since v0.14.0, matching
    // AppConfig/MuxConsole. Adjusted via /set mouseTracking or /mouse.
    private string _mousePreset = "buttons";

    public string MousePreset => _mousePreset;

    /// <summary>Set the mouse reporting preset (off|wheel|buttons). Normalizes unknown values to
    /// the buttons default. Applies immediately: off disables reporting, wheel/buttons enable it in
    /// frame mode (unless a blocking prompt is suspended), and buttons also enables the interactive
    /// sinks. Inline mode keeps native scrollback/selection and is untouched.</summary>
    public void SetMouseTrackingPreset(string preset)
    {
        _mousePreset = preset switch
        {
            "off" => "off",
            "wheel" => "wheel",
            _ => "buttons",
        };
        ApplyMouseMode();
    }

    // True while a full-screen modal picker (setmodel / set / swap) is presenting. Under the
    // frame engine this changes nothing (tracking is already on per the preset); under INLINE the
    // pickers go alt-screen through a temporary FrameRenderer, so mouse tracking is scoped to the
    // modal's lifetime exactly like that presenter - the normal inline prompt keeps tracking OFF
    // to preserve the terminal's native selection/scrollback.
    private volatile bool _modalPresenting;

    // Recompute + apply the terminal mouse mode from the current preset + lifecycle state. Only
    // meaningful under the frame engine or a presenting modal; enabling 1000/1006 at the normal
    // inline prompt would only steal the terminal's own copy/paste selection, so it stays
    // disabled there regardless of preset.
    private void ApplyMouseMode()
    {
        bool want = (_engineFrame || _modalPresenting) && !_suspended && _mousePreset != "off";
        _mouse.ButtonsEnabled = _mousePreset == "buttons";
        _mouse.SetEnabled(want);
        // Windows console hosts translate VT mouse reports into MOUSE_EVENT input records that
        // Console.ReadKey discards - enable the Win32 record reader as the delivery path there;
        // on Unix the VT parser path handles it. Off/inline/suspended -> restore the saved mode.
        if (ConsoleInputPump.Current is not null) return; // The pump owns OS input mode, independent of mouse UI.
        if (want && OperatingSystem.IsWindows())
        {
            if (!_win32Mouse) _win32Mouse = Win32ConsoleInput.EnableMouse();
        }
        else if (_win32Mouse)
        {
            Win32ConsoleInput.DisableMouse();
            _win32Mouse = false;
        }
    }
    // Keys consumed while probing an ESC sequence that turned out NOT to be a paste marker are
    // stashed here and replayed through the normal edit path so nothing is dropped.
    private readonly Queue<ConsoleKeyInfo> _ungetq = new();

    // --- /speech dictate: transcripts + submit requests from the voice worker thread. Drained by the
    // input thread inside ReadLine's poll loop (active only while voice is on), so the line
    // editor is NEVER mutated cross-thread. The poll tick doubles as the animation clock for
    // the compose-field voice indicator (pulsing dot replaces the prompt caret).
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _voiceInject = new();
    private volatile bool _voiceSubmit;
    private volatile bool _voiceDirty;

    /// <summary>Queue transcript text for insertion into the compose buffer (thread-safe).</summary>
    public void VoiceInject(string text) { if (!string.IsNullOrEmpty(text)) { _voiceInject.Enqueue(text); _voiceDirty = true; } }

    /// <summary>Request the current compose buffer be submitted as if Enter was pressed (thread-safe).</summary>
    public void VoiceSubmit() { _voiceSubmit = true; }

    /// <summary>Request an input-area repaint on the next voice poll tick (thread-safe).</summary>
    public void VoiceRepaintSoon() { _voiceDirty = true; }

    private int _panelGeneration;

    // Extension toast (ui/toast): one muted line above the footer rule until it expires.
    private string? _toast;
    private DateTime _toastUntil;

    /// <summary>Show <paramref name="text"/> above the footer for a few seconds (caller holds the console lock).</summary>
    public void ShowToast(string text)
    {
        _toast = text;
        _toastUntil = DateTime.UtcNow.AddSeconds(4);
        Repaint();
    }

    /// <summary>
    /// A line an extension queued (prompt/submit, command/run), submitted like a typed line, or null.
    /// Only taken while the draft is empty, so it never replaces what the user is typing.
    /// </summary>
    private string? TakeInjectedLine()
    {
        if (!_inInput || !_editor.IsEmpty || PastePending || _editor.IsSearching) return null;
        if (!MuxConsole.TryTakeInjected(out var ext, out var line)) return null;
        _inInput = false;
        _frameScroll = 0;
        _userScrolled = false;
        _pendingGap = false;
        if (!TuiCommands.OpensInteractivePrompt(line)) CommitLayout(width => TuiComponents.UserEcho(line, width));
        CommitLine(ext == "speech"
            ? $"  [{TuiComponents.Muted}]\u21b3 spoken (/speech live)[/]"
            : $"  [{TuiComponents.Muted}]\u21b3 sent by extension {Spectre.Console.Markup.Escape(ext)}[/]");
        return line;
    }

    // In-memory transcript retained so vim NAV mode can scroll back through committed history.
    // The live region writes finished lines straight into native scrollback (which we cannot
    // read back), so we mirror them here as ENTRIES. Most entries are a single plain markup
    // line; a tool-result entry additionally carries the data to render its full panel, so the
    // NAV cursor can expand/collapse it in place. Capped to avoid unbounded growth.
    private const int TranscriptCap = 5000;

    /// <summary>One retained transcript unit: collapsed markup line(s) plus optional expand data.</summary>
    private sealed class Entry
    {
        /// <summary>Optional semantic layout, regenerated within the requested usable column count.</summary>
        public Func<int, List<string>>? Layout;
        public required string Collapsed;                          // the normally-shown markup line
        public (string Tool, string Text, bool Error)? Expandable; // non-null => Ctrl+E expandable
        public bool Expanded;                                      // current toggle state in NAV
        public bool DiffKind;                                      // expandable body is a unified diff
        public long Sequence;                                      // monotonic prompt-replay watermark
    }

    private readonly List<Entry> _transcript = new();
    private long _transcriptSequence;
    // Ctrl+L / /clear watermark: entries at or below this sequence stay retained (NAV, Ctrl+G) but are
    // no longer drawn in the transcript viewport or reflowed back into it.
    private long _clearedThroughSequence;

    /// <summary>Index of the first transcript entry drawn in the viewport (entries before it were cleared).</summary>
    private int VisibleStart()
    {
        int i = _transcript.Count;
        while (i > 0 && _transcript[i - 1].Sequence > _clearedThroughSequence) i--;
        return i;
    }
    private long _promptContextAfterSequence;

    // Exact wrapped-row metrics for the frame scroll marker. Counts are cached per Entry at the
    // active width; appends update the cache incrementally, while width/style/expansion changes
    // invalidate it. This avoids an O(history) walk on every spinner tick or streamed line.
    private readonly Dictionary<Entry, int> _frameRowCountCache = new();
    private int _frameRowCountWidth = -1;
    private int _frameTotalRowsCache;
    private bool _frameRowCountValid;
    private bool _frameRowCountCardMarkdown;

    // Cached transcript window for ComposeFrameRows: the bottom-up render walks
    // (viewport + scroll offset) rows of retained history, so recomposing it per keystroke is
    // what made typing laggy after scrolling back (the deeper the scroll, the worse the lag).
    // While the user types only the live band changes; the window is keyed on geometry + scroll
    // + content generation and reused until any of those move. Invalidated alongside the
    // row-count cache (width/style/expansion changes).
    private List<string>? _frameWindowCache;
    private (int W, int Room, int Scroll, int Count, long Seq, bool Md, (Theme, bool, int, MarkdownStyle) Style) _frameWindowKey;

    // Rendered physical rows per Entry, so scrolling, commits while scrolled back and row counting
    // slice cached rows instead of re-wrapping history (a scroll step used to re-render every entry
    // between the live tail and the scroll position). Entries are keyed on their Expanded state;
    // the whole cache is dropped when the width, card-markdown mode or row styling changes.
    private readonly Dictionary<Entry, (bool Expanded, List<string> Rows)> _frameRowCache = new();
    // Entries whose row count was subtracted from the cached total by an expand/collapse and is
    // re-added on the next GetFrameTotalRows, so a toggle inside NAV never renders the frame card.
    private readonly HashSet<Entry> _frameRowCountDirty = new();
    private (int W, bool Md, Theme Theme, bool Bg, int Region, MarkdownStyle Markdown) _frameRowCacheKey;

    /// <summary>Styling the cached rows were rendered with (colours and glyphs; never geometry). Region and
    /// markdown styles change on extension load / /layout, so they are part of the key.</summary>
    private static (Theme Theme, bool Bg, int Region, MarkdownStyle Markdown) RowStyle
        => (Theme.Active, TuiComponents.ContentBackgrounds, RegionStyle.Version, MarkdownStyle.Active);

    private void AddTranscriptEntry(Entry entry)
    {
        entry.Sequence = ++_transcriptSequence;
        _transcript.Add(entry);
        // Tiled, the counts are for the width of the conversation tile.
        if (_frameRowCountValid && (_frameRowCountWidth == Width || TilesActive)
            && _frameRowCountCardMarkdown == _cardMarkdown)
        {
            int count = RenderEntryRows(entry, _frameRowCountWidth).Count;
            _frameRowCountCache[entry] = count;
            _frameTotalRowsCache += count;
        }
        else
        {
            InvalidateFrameRowCounts();
        }
    }

    private void InvalidateFrameRowCounts()
    {
        _frameRowCountValid = false;
        _frameRowCountCache.Clear();
        _frameTotalRowsCache = 0;
        _frameWindowCache = null;
        _frameRowCache.Clear();
        _frameRowCountDirty.Clear();
    }

    /// <summary>One entry's expansion toggled: re-render only that entry and move the cached total
    /// by its row delta, instead of invalidating (and later re-rendering) the whole transcript.</summary>
    private void InvalidateEntryRows(Entry entry)
    {
        _frameRowCache.Remove(entry);
        _frameWindowCache = null;
        if (!_frameRowCountValid) return;
        if (_frameRowCountCache.Remove(entry, out int old)) { _frameTotalRowsCache -= old; _frameRowCountDirty.Add(entry); }
        else if (!_frameRowCountDirty.Contains(entry)) InvalidateFrameRowCounts();
    }

    private int GetFrameTotalRows(int wrapWidth)
    {
        if (_frameRowCountValid && _frameRowCountWidth == wrapWidth
            && _frameRowCountCardMarkdown == _cardMarkdown)
        {
            foreach (var entry in _frameRowCountDirty)
            {
                int count = RenderEntryRows(entry, wrapWidth).Count;
                _frameRowCountCache[entry] = count;
                _frameTotalRowsCache += count;
            }
            _frameRowCountDirty.Clear();
            return _frameTotalRowsCache;
        }

        _frameRowCountDirty.Clear();
        _frameRowCountCache.Clear();
        int total = 0;
        for (int e = VisibleStart(); e < _transcript.Count; e++)
        {
            var entry = _transcript[e];
            int count = RenderEntryRows(entry, wrapWidth).Count;
            _frameRowCountCache[entry] = count;
            total += count;
        }
        _frameRowCountWidth = wrapWidth;
        _frameRowCountCardMarkdown = _cardMarkdown;
        _frameTotalRowsCache = total;
        _frameRowCountValid = true;
        return total;
    }

    /// <summary>Mirror committed plain markup lines into the transcript (one entry per line).</summary>
    private void Retain(IReadOnlyList<string> markupLines)
    {
        foreach (var l in markupLines) AddTranscriptEntry(new Entry { Collapsed = l });
        TrimTranscript();
    }

    /// <summary>Mirror a single expandable tool-result line, retaining its full-panel data.</summary>
    private void RetainExpandable(string collapsedLine, string tool, string text, bool error)
    {
        AddTranscriptEntry(new Entry { Collapsed = collapsedLine, Expandable = (tool, text, error) });
        TrimTranscript();
    }

    /// <summary>
    /// Commit a diff as a COLLAPSED one-liner that retains the full unified-diff body, so it joins
    /// the Ctrl+E / NAV collapse system exactly like a large tool result instead of permanently
    /// exploding into scrollback. NAV / inline expand render it through the production diff card.
    /// </summary>
    public void CommitDiffCollapsible(string title, string diff)
    {
        FlushPendingToolCall();
        var body = diff ?? "";
        int adds = 0, dels = 0;
        foreach (var raw in body.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.StartsWith("+") && !raw.StartsWith("+++")) adds++;
            else if (raw.StartsWith("-") && !raw.StartsWith("---")) dels++;
        }
        string shortTitle = string.IsNullOrEmpty(title) ? "diff" : title;
        if (shortTitle.Length > 44) shortTitle = shortTitle[..43] + "\u2026";
        string collapsed = Lane(new List<string>
        {
            $"  [{TuiComponents.Accent}]\u270e diff[/] [{TuiComponents.Dim}]\u00b7 {Spectre.Console.Markup.Escape(shortTitle)}[/]  "
            + $"[{TuiComponents.DiffAdd}]+{adds}[/] [{TuiComponents.DiffDel}]\u2212{dels}[/] [{TuiComponents.Dim}](ctrl+e expand)[/]"
        })[0];
        AddTranscriptEntry(new Entry { Collapsed = collapsed, Expandable = (title ?? "diff", body, false), DiffKind = true });
        TrimTranscript();
        if (!_navActive) CommitPaint(new[] { collapsed });
        _pendingGap = true;
    }

    private void TrimTranscript()
    {
        int over = _transcript.Count - TranscriptCap;
        if (over <= 0) return;
        var removed = _transcript.GetRange(0, over);
        _transcript.RemoveRange(0, over);
        foreach (var entry in removed) _frameRowCache.Remove(entry);
        if (_frameRowCountValid)
        {
            foreach (var entry in removed)
            {
                if (_frameRowCountDirty.Remove(entry)) continue;   // count already subtracted
                if (_frameRowCountCache.Remove(entry, out int count)) _frameTotalRowsCache -= count;
                else { InvalidateFrameRowCounts(); break; }
            }
        }
    }

    /// <summary>Retain + commit lines above the region (mirrors history for vim NAV scrollback).</summary>
    private void CommitMirrored(IReadOnlyList<string> lines)
    {
        Retain(lines);
        // While the NAV overlay owns the screen (possibly opened mid-turn), retain history but
        // do NOT physically write - NAV exit issues a full repaint that reflects everything.
        if (_navActive) return;
        CommitPaint(lines);
    }

    // input state - true only inside ReadLine's raw-mode loop
    private bool _inInput;
    // The empty input box is drawn before the first ReadLine (startup), so the first frame already has its final
    // layout instead of growing by the compose rows a moment later. Cleared when ReadLine takes over.
    private bool _inputReserved;

    /// <summary>Draw the (empty) input box from the next paint, before the first <c>ReadLine</c>.</summary>
    internal void ReserveInputBox() => _inputReserved = true;

    /// <summary>
    /// Drop the startup input-box reservation without a keyboard read: a line came from somewhere else (a seeded
    /// first goal, a workflow), so the agent is about to work and the empty box must not stay pinned. Repaints when
    /// the box was showing.
    /// </summary>
    internal void ReleaseInputBox()
    {
        if (!_inputReserved) return;
        _inputReserved = false;
        Repaint();
    }

    // console.inputDuringTurn = "steer": the docked input box stays up while a turn runs and collects a steer.
    // Editing reuses the prompt's LineEditor (it is idle mid-turn: ReadLine resets it on entry).
    private bool _turnInput;

    /// <summary>True while the mid-turn steer input box is shown.</summary>
    internal bool TurnInputActive => _turnInput;

    /// <summary>True while the mid-turn steer input box is shown and holds no text.</summary>
    internal bool TurnInputEmpty => _turnInput && _editor.IsEmpty;

    /// <summary>Show (or hide) the docked input box for the running turn. Showing starts with an empty box.</summary>
    internal void SetTurnInput(bool on)
    {
        if (_turnInput == on) return;
        _turnInput = on;
        _pasteStatus = null;
        // Text typed but not sent when the turn ends is kept for the next prompt instead of being lost.
        _turnDraft = on ? null : (_editor.IsEmpty ? null : _editor.Buffer);
        _editor.Reset();
        Repaint();
    }

    private string? _turnDraft;

    /// <summary>Add text to what the next prompt opens with (joined to any unsent draft with a blank line).</summary>
    internal void AppendDraft(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _turnDraft = string.IsNullOrEmpty(_turnDraft) ? text : text + "\n\n" + _turnDraft;
    }

    /// <summary>Placeholder of the mid-turn input box (console.inputDuringTurn = "steer").</summary>
    internal const string TurnInputPlaceholder = "steer the agent while it works (Enter sends) \u00b7 Esc stops the turn";

    /// <summary>
    /// One key typed into the mid-turn input box. Returns the text to send as a steer when Enter submits a
    /// non-empty line (the box is cleared), otherwise null. Keys the box does not use are ignored.
    /// </summary>
    internal string? TurnInputKey(ConsoleKeyInfo key)
    {
        if (!_turnInput) return null;
        // The command palette / autocomplete works like at the prompt: Up/Down pick, Tab or Enter accepts.
        if (PaletteOpen)
        {
            if (key.Key == ConsoleKey.UpArrow) { MovePaletteSelection(-1); Repaint(); return null; }
            if (key.Key == ConsoleKey.DownArrow) { MovePaletteSelection(+1); Repaint(); return null; }
            if (key.Key == ConsoleKey.Enter && _paletteSel >= 0) { AcceptCompletion(); _paletteSel = -1; Repaint(); return null; }
        }
        var sig = _editor.Feed(key);
        if (sig == LineEditSignal.Submit)
        {
            string text = _editor.Buffer;
            _editor.Reset();
            _paletteSel = -1;
            Repaint();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        if (sig == LineEditSignal.Complete) { AcceptCompletion(); _paletteSel = -1; Repaint(); return null; }
        if (sig is LineEditSignal.Continue) { _paletteSel = -1; Repaint(); }
        return null;
    }

    /// <summary>Text pasted into the mid-turn input box.</summary>
    internal void TurnInputPaste(string text)
    {
        if (!_turnInput || string.IsNullOrEmpty(text)) return;
        _editor.InsertText(text);
        Repaint();
    }
    private bool _shuttingDown;

    // True while the NAV (vim view) overlay owns the screen. NAV can be opened mid-turn (via
    // the EscapeKeyListener's Ctrl+G), so the streaming/commit path must NOT physically write
    // to the live region while this is set - it keeps mutating the data model + retaining into
    // _transcript, but defers the screen paint until NAV exits and issues one full Repaint.
    // Re-entrancy guard too: a second open request while NAV is active is a no-op.
    private volatile bool _navActive;
    // Saved NAV cursor (entry index, not display-line) so re-opening NAV restores roughly where
    // the user left off instead of snapping to the bottom. -1 = none yet (open at the latest).
    private int _navSavedEntry = -1;

    // Highlighted candidate index in the open autocomplete preview (palette / skill / session /
    // @file), or -1 when nothing is highlighted. Arrow keys move it while a preview is open;
    // Tab/Enter accept the highlighted row. Reset whenever the filter text changes.
    private int _paletteSel = -1;

    /// <summary>Palette entries shown as-you-type. Defaults to the in-session set; the
    /// caller may swap in the top-level (repl) set via <see cref="SetPaletteScope"/>.
    /// Both are filtered views of <see cref="TuiCommands.All"/> (the single canonical list
    /// kept in sync with App.cs's command switch + Help.cs), so no command is ever missing
    /// from the preview while a different one works.</summary>
    private bool _paletteTopLevel;
    // Built-in entries for the scope plus the extension commands (read live: /refresh can change them).
    private (string Cmd, string Desc)[] _paletteEntries => TuiCommands.WithExtensions(_paletteTopLevel ? TuiCommands.ReplUnified : TuiCommands.SessionUnified);

    /// <summary>Loaded skills catalog for the live "/skill" autocomplete preview.</summary>
    private IReadOnlyList<(string Name, string Desc)> _skills = Array.Empty<(string, string)>();

    /// <summary>Switch the as-you-type palette between session and top-level command sets.</summary>
    public void SetPaletteScope(bool topLevel) => _paletteTopLevel = topLevel;

    /// <summary>Set the skills catalog backing the live "/skill" autocomplete preview.</summary>
    public void SetSkillsCatalog(IReadOnlyList<(string Name, string Desc)> skills)
        => _skills = skills ?? Array.Empty<(string, string)>();

    /// <summary>Lead agents (name, description) for the live "/agent &lt;name&gt;" completion.</summary>
    private IReadOnlyList<(string Name, string Desc)> _agents = Array.Empty<(string, string)>();

    /// <summary>Set the agents catalog backing the live "/agent &lt;name&gt;" completion.</summary>
    public void SetAgentsCatalog(IReadOnlyList<(string Name, string Desc)> agents)
        => _agents = agents ?? Array.Empty<(string, string)>();

    /// <summary>Resumable sessions catalog for the live "/resume" autocomplete preview.</summary>
    private IReadOnlyList<(string Id, string Preview, string? Tag)> _sessions = Array.Empty<(string, string, string?)>();

    // Hover-marquee state for the /resume dropdown: the selected row's long preview slides one
    // character every few resize-poll ticks (~400ms). Offset resets when the selection moves so
    // each hovered row starts from its head.
    private int _resumeMarqueeOffset;
    private int _resumeMarqueeSel = -1;
    private int _resumeMarqueeTick;

    /// <summary>Set the sessions catalog backing the live "/resume" autocomplete preview.</summary>
    public void SetSessionsCatalog(IReadOnlyList<(string Id, string Preview, string? Tag)> sessions)
        => _sessions = sessions ?? Array.Empty<(string, string, string?)>();

    /// <summary>Relative-path file index backing the live "@" fuzzy file picker.</summary>
    private IReadOnlyList<string> _files = Array.Empty<string>();

    /// <summary>Set the file catalog backing the live "@" fuzzy file-reference picker.</summary>
    public void SetFilesCatalog(IReadOnlyList<string> files)
        => _files = files ?? Array.Empty<string>();

    /// <summary>Tool catalog (name + description) backing the live "/tools" scrollable list.</summary>
    private ToolCatalog.Snapshot _tools = new("Current scope", Array.Empty<ToolCatalog.Entry>(), false);
    private Func<ToolCatalog.Snapshot>? _toolsProvider;
    private int _toolsGeneration;

    /// <summary>Set the tools catalog backing the live "/tools" palette (expandable badge view).</summary>
    public void SetToolsCatalog(IReadOnlyList<(string Name, string Desc)> tools)
        => SetToolsCatalog(new ToolCatalog.Snapshot("Available tools",
            tools.Select(t => new ToolCatalog.Entry(t.Name, t.Desc, "Runtime", "Local")).ToArray()));

    /// <summary>Replace this scope's tool metadata; no tool function is invoked or granted.</summary>
    internal void SetToolsCatalog(ToolCatalog.Snapshot catalog)
    {
        _tools = catalog;
        _toolsProvider = null;
        _paletteSel = -1;
    }

    /// <summary>Use a fresh immutable global catalog while startup MCP discovery finishes.</summary>
    internal void SetToolsCatalogProvider(Func<ToolCatalog.Snapshot> provider)
    {
        _toolsProvider = provider;
        _toolsGeneration = ToolCatalog.Generation;
        _paletteSel = -1;
    }

    private ToolCatalog.Snapshot CurrentTools => _toolsProvider?.Invoke() ?? _tools;

    /// <summary>When true, the "@" picker is indexing the mux install dir (not a real project),
    /// so the preview surfaces a "--workspace" hint. Set by the console wiring at startup.</summary>
    private bool _filesAreInstallDir;
    public void SetFilesInstallDirHint(bool isInstallDir) => _filesAreInstallDir = isInstallDir;

    /// <summary>
    /// Optional callback invoked when the user presses Shift+Tab inside the input box. It
    /// should perform the mode cycle (e.g. advance reasoning effort + apply it live) and
    /// return the new short label to show in the footer chip (or null to hide it). The
    /// driver owns only the chip's display; the caller owns the actual mode state. When null,
    /// Shift+Tab is ignored. Set by the session loop; cleared at the top-level menu.</summary>
    public Func<string?>? OnModeCycle { get; set; }

    // v0.12.4 full-frame renderer (console.renderEngine = "frame"). When _engineFrame is set the
    // driver takes complete alternate-screen ownership through this owner instead of the inline
    // native-scrollback live region: every paint re-composes the WHOLE viewport (transcript tail
    // re-wrapped at the current width + the pinned live/footer/input band) from retained state and
    // presents one atomic diffed frame. Off (the default) the frame renderer is never touched and
    // the inline path is byte-identical to today.
    private readonly FrameRenderer _frame;
    private readonly bool _engineFrame;

    // Frame-engine SUSPEND latch (the fix for the sub-prompt shatter that killed the first frame
    // engine). Suspend() leaves the alternate screen AND latches this flag; while latched, every
    // frame-mode paint DEFERS (state is still retained) so the ~100ms sub-agent ticker / resize
    // poll can never re-enter the alt screen while a blocking Spectre prompt owns the primary
    // buffer. Resume() (paired TuiResume after each prompt, or ReadLine reclaiming the screen)
    // unlatches, invalidates, and fully repaints. Volatile: set on prompt threads, read by timers.
    private volatile bool _suspended;

    public TuiDriver(ITuiTerminal? term = null, bool frameEngine = false)
    {
        _term = term ?? new ConsoleTuiTerminal();
        _region = new LiveRegion(_term);
        _frame = new FrameRenderer(_term);
        _engineFrame = frameEngine;
        _mouse = new MouseHandler(_term);
        // Click-to-interact sinks (buttons preset only; MouseHandler.Dispatch gates them).
        _mouse.OnPress = OnMousePress;
        _mouse.OnRelease = OnMouseRelease;
        _mouse.OnDrag = OnMouseDrag;
    }

    /// <summary>Initialize shared live-TUI input and paste negotiation; the factory seam avoids stdin in activation tests.</summary>
    internal ConsoleInputPump InitializeInput(bool bracketedPaste, string mousePreset,
        Func<bool, bool, bool, ConsoleInputPump>? startPump = null)
    {
        SetBracketedPaste(bracketedPaste);
        startPump ??= (tracking, paste, nativeMouse) => ConsoleInputPump.Start(tracking, paste, nativeMouse);
        return startPump(_engineFrame && !string.Equals(mousePreset, "off", StringComparison.OrdinalIgnoreCase),
            bracketedPaste, _engineFrame);
    }

    /// <summary>True when the driver is running the v0.12.4 full-frame (alternate-screen) renderer
    /// rather than the inline native-scrollback live region. Test/wiring hook.</summary>
    public bool FrameEngine => _engineFrame;

    /// <summary>True while the frame engine is suspended for a blocking external prompt (alt screen
    /// left, presents deferred). Always false in inline mode. Test hook.</summary>
    public bool Suspended => _engineFrame && _suspended;

    // Frame mode lays out at (cols - 1): the last column is RESERVED - components never touch it,
    // so a full-width rule/panel row can never soft-wrap when re-wrapped in ComposeFrameRows (the
    // stranded "-" fragment / split-card bug), and the reserved column holds the tiny passive
    // scroll-position marker while paging. Inline mode keeps the true terminal width - byte-identical to before.
    public int Width => _engineFrame ? Math.Max(20, _term.Width - 1 - _sideCols) : Math.Max(20, _term.Width);

    /// <summary>Visible terminal height (rows), floored so panel-bounding math stays sane on
    /// tiny/again-unavailable terminals.</summary>
    public int Height => Math.Max(10, _term.Height);

    /// <summary>Update the context meter / mode badges and repaint the live region. A rising
    /// edge on ultra/giga opens the short mode-pulse window (the chip breathes, then settles).</summary>
    public void SetFooter(uint tokens, uint threshold, bool plan, bool ultra, bool psub, bool sub = false, uint cached = 0, bool giga = false)
    {
        if ((ultra && !_ultra) || (giga && !_giga))
            _modePulseUntil = DateTime.UtcNow.AddSeconds(ModePulseSecs);
        _tokens = tokens; _threshold = threshold; _plan = plan; _ultra = ultra; _psub = psub; _sub = sub; _cached = cached; _giga = giga;
        Repaint();
    }

    /// <summary>Set the static context-overhead breakdown (system prompt + tool schema tokens)
    /// shown as "sys"/"tools" chips in the footer. Computed once when the agent is built.</summary>
    public void SetTokenBreakdown(uint sysTokens, uint toolTokens)
    {
        if (_sysTokens == sysTokens && _toolTokens == toolTokens) return;
        _sysTokens = sysTokens; _toolTokens = toolTokens;
        Repaint();
    }

    /// <summary>Start the turn clock - the live "&#x25cf; m:ss" footer badge that ticks while the
    /// model works the current turn. Called when user input is submitted; resets any prior start.</summary>
    public void StartTurnClock() { _turnStart = DateTime.UtcNow; }

    /// <summary>Stop the turn clock: capture the elapsed span as the dimmed idle "last turn"
    /// chip and clear the live timer. No-op when no turn was running.</summary>
    public void StopTurnClock()
    {
        if (_turnStart is { } ts) _lastTurn = DateTime.UtcNow - ts;
        _turnStart = null;
    }

    /// <summary>Clear both turn-clock states (new/wiped session - no stale last-turn chip).</summary>
    public void ResetTurnClock() { _turnStart = null; _lastTurn = null; }

    /// <summary>Update the session tool-call count shown as the footer "calls N" chip.</summary>
    public void SetToolCalls(uint calls)
    {
        if (_toolCalls == calls) return;
        _toolCalls = calls;
        Repaint();
    }

    /// <summary>Set (or clear, with null) the resolved model id shown as the footer model chip.</summary>
    public void SetModel(string? model)
    {
        var m = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        if (m == _model) return;
        _model = m;
        Repaint();
    }

    /// <summary>Set (or clear, with null) the active-session id badge shown in the footer.</summary>
    public void SetSessionId(string? sessionId)
    {
        var s = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        if (s == _sessionId) return;
        _sessionId = s;
        Repaint();
    }

    /// <summary>Set (or clear, with null) the reasoning-effort chip shown in the footer.</summary>
    public void SetEffort(string? effort)
    {
        var e = string.IsNullOrWhiteSpace(effort) ? null : effort.Trim();
        if (e == _effort) return;
        _effort = e;
        Repaint();
    }

    /// <summary>
    /// Set (or clear, with null) the active sub-agent lane tint. While set, committed
    /// transcript lines are prefixed with a colored gutter bar so a dense multi-agent run is
    /// visually attributable at a glance. Cleared (null) for the primary agent.
    /// </summary>
    public void SetLaneTint(string? tintHex)
        => _laneTint = string.IsNullOrWhiteSpace(tintHex) ? null : tintHex.Trim();

    /// <summary>Apply the active lane gutter to a batch of built markup lines (no-op when unset).</summary>
    private IReadOnlyList<string> Lane(IReadOnlyList<string> lines)
    {
        if (_laneTint is null || lines.Count == 0) return lines;
        var outp = new List<string>(lines.Count);
        foreach (var l in lines) outp.Add(TuiComponents.Gutter(l, _laneTint));
        return outp;
    }

    /// <summary>Commit finished transcript markup lines into native scrollback above the region.</summary>
    public void Commit(IReadOnlyList<string> markupLines)
    {
        if (markupLines.Count == 0) { Repaint(); return; }
        FlushTableBuffer();
        FlushSettlingResult();
        FlushPendingToolCall();
        _thinkingText = null;
        // The retained transcript keeps any expandable tool-result entries armed for Ctrl+E /
        // NAV across subsequent commits, so nothing is cleared here.
        CommitMirrored(Lane(markupLines));
    }

    /// <summary>Seed frame-mode startup content and open it at the oldest/top edge when the full
    /// splash is taller than the available transcript pane. A normal command submission resets the
    /// viewport to the live tail. Used only during initial frame activation.</summary>
    public void CommitStartup(IReadOnlyList<string> markupLines)
    {
        if (markupLines.Count == 0) return;
        Retain(markupLines);
        _frameScroll = int.MaxValue; // ComposeFrameRows clamps this to the exact oldest position.
        CommitPaint(markupLines);
    }

    /// <summary>Retain a startup layout function so resize rebuilds the card, not its old borders.</summary>
    public void CommitStartup(Func<int, List<string>> layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var initial = layout(Width + 1);
        if (initial.Count == 0) return;
        AddTranscriptEntry(new Entry
        {
            Collapsed = string.Join("\n", initial),
            Layout = width => layout(width + 1),
        });
        TrimTranscript();
        _frameScroll = int.MaxValue;
        CommitPaint(initial);
    }

    /// <summary>Usable transcript columns; reserve the last terminal column in either renderer.</summary>
    private int TranscriptWidth => _engineFrame ? Width : Math.Max(1, Width - 1);

    /// <summary>Retain a width-dependent transcript component without freezing its physical rows.</summary>
    private void CommitLayout(Func<int, List<string>> layout)
    {
        var initial = layout(TranscriptWidth);
        AddTranscriptEntry(new Entry { Collapsed = string.Join("\n", initial), Layout = layout });
        TrimTranscript();
        if (!_navActive) CommitPaint(initial);
    }

    /// <summary>Commit an agent header whose rule is rebuilt on resize, retaining its original lane tint.</summary>
    public void CommitTurnHeader(string agentName)
    {
        FlushTableBuffer();
        FlushSettlingResult();
        FlushPendingToolCall();
        _thinkingText = null;
        string? tint = _laneTint;
        CommitLayout(width => TuiComponents.TurnHeader(agentName, width)
            .Select(line => TuiComponents.Gutter(line, tint)).ToList());
    }

    /// <summary>Commit a single markup line above the region.</summary>
    public void CommitLine(string markupLine) => Commit(new[] { markupLine });

    /// <summary>
    /// Commit a collapsed sub-agent summary line that retains its full buffered transcript as
    /// expandable data, so Ctrl+E / NAV can open it in place (same mechanism as a large tool
    /// result). The collapsed line is shown in live scrollback; the transcript lives in memory.
    /// </summary>
    public void CommitCollapsed(string collapsedLine, string agent, string fullTranscript)
    {
        // Caller (MuxConsole.CommitCapturedSubAgent) holds ConsoleLock, matching the other
        // driver commit methods which are not internally synchronized.
        FlushPendingToolCall();
        RetainExpandable(collapsedLine, agent, fullTranscript, error: false);
        if (!_navActive) CommitPaint(new[] { collapsedLine });
        _pendingGap = true;
    }

    /// <summary>Commit one compact completion row without changing agent-lane attribution.
    /// The complete summary remains expandable when it cannot fit in the current viewport.</summary>
    public void CommitTaskComplete(string agent, string summary)
    {
        FlushTableBuffer();
        FlushSettlingResult();
        FlushPendingToolCall();
        _thinkingText = null;
        var row = TuiComponents.TaskCompleteSummary(agent, summary, Width);
        if (row.Expandable)
            RetainExpandable(row.Markup, agent + " completion", summary, error: false);
        else
            Retain(new[] { row.Markup });
        if (!_navActive) CommitPaint(new[] { row.Markup });
    }

    // --- tool call/result merge ---------------------------------------------

    /// <summary>
    /// Begin a tool call that may merge with its result into a single line. The call is held
    /// (shown live above the footer with a running glyph) until <see cref="ResolveMergedToolResult"/>
    /// or <see cref="FlushPendingToolCall"/> is invoked. Any previously-pending call is flushed
    /// first so calls never silently drop.
    /// </summary>
    public void BeginToolCall(string tool, string? args)
    {
        FlushSettlingResult();
        FlushPendingToolCall();
        _pendingTool = (tool, args);
        _thinkingText = null;
        Repaint();
    }

    /// <summary>
    /// Resolve the pending tool call by committing ONE merged "call + compact result" line.
    /// When no call is pending (the single-agent loop does not announce calls in the TUI), the merged
    /// line is labelled with <paramref name="toolName"/>, so the result never shows a blank tool name.
    /// </summary>
    public void ResolveMergedToolResult(string resultText, bool error = false, string? expandBody = null, string? toolName = null)
    {
        var (tool, args) = _pendingTool ?? (toolName ?? "", null);
        _pendingTool = null;
        _thinkingText = null;
        int infoLines = (resultText ?? "").Replace("\r\n", "\n").Split('\n').Count(l => l.Trim().Length > 0);
        // An expandBody override (e.g. repl_shell_exec code shown above its output) makes the result
        // expandable even when the visible result is short, so the user can always open the card to
        // read the exact code that ran. The collapsed one-liner stays lean either way.
        bool expandable = (_collapseToolLines > 0 && infoLines > _collapseToolLines) || expandBody is not null;
        // Flush any PRIOR settling result to static scrollback, then HOLD this newest one in the
        // live region so its completion dot pulses slowly until the next event supersedes it. This
        // is the only way the most-recent completed dot can animate (committed scrollback can't be
        // repainted). The held line still retains its expandable block on flush (see FlushSettling).
        FlushSettlingResult();
        _settling = (tool, args, resultText ?? "", error, expandable, expandBody);
        Repaint();
    }

    /// <summary>
    /// Expand the most-recent collapsed (Ctrl+E-eligible) tool result into a full bordered
    /// panel committed below the current transcript. No-op when nothing is expandable. The
    /// retained block is cleared after expansion so repeated presses don't duplicate it.
    /// </summary>
    /// <summary>
    /// Open the vim NAV (view) overlay on demand - safe to call MID-TURN from the
    /// EscapeKeyListener thread (Ctrl+G). Opens focused on the latest expandable block if one
    /// exists, else the plain transcript. While open, the concurrent streaming/commit path
    /// retains history but defers screen writes (see <see cref="_navActive"/>); NAV exit issues
    /// one full repaint. No-op when the transcript is empty or NAV is already active (re-entrancy
    /// guard). Returns true if the overlay was opened. The caller holds the console lock.
    /// </summary>
    public bool EnterViewMode()
    {
        FlushSettlingResult();
        if (_navActive || _transcript.Count == 0) return false;
        int idx = -1;
        for (int i = _transcript.Count - 1; i >= 0; i--)
            if (_transcript[i].Expandable is not null) { idx = i; break; }
        if (idx >= 0) { _transcript[idx].Expanded = true; InvalidateEntryRows(_transcript[idx]); }
        EnterNavMode(focusEntry: idx);
        return true;
    }

    public bool ExpandLastBlock()
    {
        // Flush any still-settling result into the transcript so it is openable in NAV.
        FlushSettlingResult();
        // Find the most-recent expandable transcript entry and open NAV positioned on it,
        // pre-expanded. Expansion is a reversible in-overlay toggle (not a one-way commit),
        // so the user can collapse it again or scroll to other blocks.
        int idx = -1;
        for (int i = _transcript.Count - 1; i >= 0; i--)
            if (_transcript[i].Expandable is not null) { idx = i; break; }
        if (idx < 0) return false;
        _transcript[idx].Expanded = true;
        InvalidateEntryRows(_transcript[idx]);
        EnterNavMode(focusEntry: idx);
        return true;
    }

    /// <summary>
    /// TOGGLE the most-recent large tool result into the bounded live-expand slot (Ctrl+E mid-turn
    /// or at the prompt). The full result renders as a bounded panel IN the repaintable live region
    /// - never appended to scrollback - so repeated presses flip it open/closed instead of stacking
    /// duplicate panels (the prior append-based ExpandLatestInline was the source of the spam bug).
    /// Head-anchored: shows the start of the result with a "+N more (ctrl+g for full)" footer, since
    /// a static result is read top-down (Ctrl+G / NAV still opens the complete untruncated block).
    /// Returns true if a panel is now shown. Caller holds the console lock.
    /// </summary>
    public bool ExpandLatestInline()
    {
        // A just-resolved result may still be HELD in the settling slot (pulsing) and not yet in
        // the transcript - flush it first so its expandable block exists to open.
        FlushSettlingResult();
        int idx = -1;
        for (int i = _transcript.Count - 1; i >= 0; i--)
            if (_transcript[i].Expandable is not null) { idx = i; break; }
        if (idx < 0) return false;
        var blk = _transcript[idx].Expandable!.Value;
        bool isDiff = _transcript[idx].DiffKind;
        var wantKind = isDiff ? ExpandKind.Diff : ExpandKind.ToolResult;
        string key = $"tool#{idx}";
        // Same block already expanded -> collapse (reversible toggle, no spam).
        if (_expandKind == wantKind && string.Equals(_expandKey, key, StringComparison.Ordinal))
            { ClearExpanded(); return false; }
        OpenExpand(wantKind, key, blk.Tool, blk.Text ?? "",
            TuiComponents.Border, blk.Error, anchorTail: false);
        return Expanded;
    }

    /// <summary>Populate + open the generic live-expand slot, then repaint. Caller holds the lock.</summary>
    private void OpenExpand(ExpandKind kind, string key, string title, string body, string tint, bool error, bool anchorTail)
    {
        _expandKind = kind; _expandKey = key; _expandTitle = title; _expandBody = body;
        _expandTint = tint; _expandError = error; _expandAnchorTail = anchorTail;
        Repaint();
    }

    /// <summary>Collapse whatever is in the live-expand slot. No-op when empty. Holds the lock.</summary>
    private void ClearExpanded()
    {
        if (_expandKind == ExpandKind.None) return;
        _expandKind = ExpandKind.None; _expandKey = ""; _expandTitle = ""; _expandBody = "";
        _expandTint = ""; _expandError = false; _expandAnchorTail = false;
        Repaint();
    }

    /// <summary>
    /// Foreground the /background jobs dashboard (the bg-job sibling of the Agent View). Lists the
    /// detached-job registry - running AND finished - so a finished bg agent's output stays
    /// reachable after its lane vanishes from the backslash view. Keys: arrows/j-k select;
    /// o/Enter fires <paramref name="onReopen"/> for a FINISHED job (its transcript commits as a
    /// retained expandable); c fires <paramref name="onCancel"/> for a RUNNING job; Esc/q closes.
    /// Snapshot + callbacks are supplied by the caller because the driver does not own the job
    /// registry. Returns false when there are no jobs or NAV/Agent View already owns the screen.
    /// Caller holds the console lock for the session.
    /// </summary>
    public bool EnterJobView(
        IReadOnlyList<JobView.JobRow> snapshot,
        Func<string, bool> onReopen,
        Func<string, bool> onCancel)
    {
        if (_navActive || _agentViewActive || _jobViewActive) return false;
        if (snapshot.Count == 0) return false;

        _jobView.SetRows(snapshot);
        _jobView.Open();
        _jobViewActive = true;
        try
        {
            Repaint();
            while (true)
            {
                ConsoleKeyInfo key;
                var jvPump = ConsoleInputPump.Current;
                if (jvPump is not null)
                {
                    // Single input plane: consume the overlay's keys from the shared pump (the
                    // pump is the only stdin reader); wheel/paste events are swallowed here.
                    // Job-row clicks select (the arrows alias); a double-click synthesizes the
                    // SAME Enter the keyboard path handles below (reopen a finished job).
                    while (true)
                    {
                        if (!jvPump.TryTake(out var jv, 200)) continue;
                        if (jv.Kind == ConsoleInputPump.EventKind.Mouse)
                        {
                            RouteMouse(jv);
                            if (TakePendingJobActivate())
                            {
                                key = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
                                break;
                            }
                            continue;
                        }
                        if (jv.Kind != ConsoleInputPump.EventKind.Key) continue;
                        key = jv.Key; break;
                    }
                }
                else
                {
                    try { key = Console.ReadKey(intercept: true); }
                    catch (InvalidOperationException) { break; }
                }

                if (key.Key == ConsoleKey.UpArrow || key.Key == ConsoleKey.K)
                    { _jobView.Move(-1); Repaint(); continue; }
                if (key.Key == ConsoleKey.DownArrow || key.Key == ConsoleKey.J)
                    { _jobView.Move(+1); Repaint(); continue; }

                // Esc / backslash / q: close the dashboard.
                if (key.Key == ConsoleKey.Escape || key.KeyChar == '\\' || key.Key == ConsoleKey.Q)
                    break;

                // c: cancel the selected RUNNING job (no-op on finished rows).
                if (key.Key == ConsoleKey.C)
                {
                    var row = _jobView.Selected();
                    if (row is { Running: true } r && onCancel(r.Id))
                        Repaint();
                    continue;
                }

                // o / Enter: reopen the selected FINISHED job's transcript as a retained expandable
                // committed to scrollback (Ctrl+E / NAV can then expand it in place). Stays open on
                // a running job / empty body so the user can keep browsing.
                if (key.Key == ConsoleKey.O || key.Key == ConsoleKey.Enter)
                {
                    var row = _jobView.Selected();
                    if (row is { Running: false } r && onReopen(r.Id))
                    {
                        _jobViewActive = false;
                        _jobView.Close();
                        Repaint();
                        return true;
                    }
                    continue;
                }
            }
        }
        finally
        {
            _jobViewActive = false;
            _jobView.Close();
            Repaint();
        }
        return true;
    }

    /// <summary>
    /// Foreground the /workflows dashboard FULLSCREEN (v0.13.1): a blocking, keyboard-navigable
    /// viewer that owns the whole terminal (like NAV) instead of docking above the footer, so a
    /// deep run's phases/tasks get the full screen. The selected run expands into per-section
    /// panels (task rows + telemetry). Keys: up/down select task, left/right switch phase, Tab
    /// cycles runs, 1-9 jump to a run, Enter/o expand, c cancels a RUNNING run (dynamic driver
    /// tree killed), Esc/q closes. The registry snapshot is re-pulled on the ~200ms input-poll
    /// timeout via <paramref name="snapshotProvider"/> so live dynamic-run updates (and resizes)
    /// stream in while open. Caller holds the console lock for the session.
    /// </summary>
    public bool EnterWorkflowView(
        Func<IReadOnlyList<MuxSwarm.State.WorkflowRun>> snapshotProvider,
        Func<string, bool> onCancel)
    {
        if (_navActive || _agentViewActive || _jobViewActive || _workflowViewActive) return false;

        _workflowView.SetRuns(snapshotProvider());
        _workflowView.Open();
        _workflowViewActive = true;
        // FULLSCREEN view (v0.13.1): own the whole screen like NAV. _navActive latches so the
        // ~100ms ticker (Repaint) and PollResize both defer while we paint (they early-return on
        // _navActive), and ComposeFrameRows already suppresses the frame while _workflowViewActive.
        _navActive = true;

        // Last-painted physical rows for diff repaint - only changed rows are rewritten, so moving
        // the selection does not clear+redraw the whole screen (kills flicker). null forces a full
        // paint (first paint / geometry change).
        List<string>? lastRows = null;

        // Compose the viewer at full terminal height and diff-repaint it into the (shared) alt
        // screen: RenderDashboard returns markup rows sized to the height; we convert to ANSI, pad
        // to width so a rewrite fully overwrites the prior row, and blank-fill the rest of the screen.
        // Fullscreen view owns a PRIVATE hit map (like the modal pickers): run rows + the
        // selected phase's task rows, rebuilt per paint from the same render that painted them.
        var wfHits = new MouseHitMap();
        var wfRunRows = new List<(int Row, int Ordinal)>();
        var wfTaskRows = new List<(int Row, int Task)>();
        var wfClicks = new MouseClickTracker();
        void Paint()
        {
            int w = Width;
            int screenH = Math.Max(1, _term.Height);
            int cap = Math.Max(1, _term.Width - 1);   // never render into the last column (no wrap)
            var markupRows = _workflowView.RenderDashboard(w, screenH, wfRunRows, wfTaskRows);
            wfHits.Begin(_term.Width, screenH);
            foreach (var (row, ordinal) in wfRunRows)
                wfHits.Add(new HitRegion(row + 1, 1, 1, cap, MouseTargetKind.WorkflowRow, ordinal));
            foreach (var (row, task) in wfTaskRows)
                wfHits.Add(new HitRegion(row + 1, 1, 1, cap, MouseTargetKind.WorkflowRow, -(task + 1)));
            var rows = new List<string>(screenH);
            for (int i = 0; i < markupRows.Count && rows.Count < screenH; i++)
            {
                int plainW = TuiMarkup.MarkupWidth(markupRows[i]);
                int pad = Math.Max(0, cap - plainW);
                rows.Add(TuiMarkup.ToAnsi(markupRows[i]) + (pad > 0 ? new string(' ', pad) : ""));
            }
            while (rows.Count < screenH) rows.Add(new string(' ', cap));

            var sb = new System.Text.StringBuilder();
            if (lastRows is null || lastRows.Count != rows.Count)
            {
                sb.Append(Ansi.ClearScreen).Append(Ansi.Home);
                for (int i = 0; i < rows.Count; i++)
                    sb.Append(Ansi.MoveTo(i + 1, 1)).Append(rows[i]);
            }
            else
            {
                for (int i = 0; i < rows.Count; i++)
                    if (!string.Equals(rows[i], lastRows[i], StringComparison.Ordinal))
                        sb.Append(Ansi.MoveTo(i + 1, 1)).Append(Ansi.EraseLine).Append(rows[i]);
            }
            lastRows = rows;
            if (sb.Length > 0) { _term.Write(sb.ToString()); _term.Flush(); }
        }

        bool prevCtrlC;
        try { prevCtrlC = Console.TreatControlCAsInput; } catch { prevCtrlC = false; }
        try
        {
            try { Console.TreatControlCAsInput = true; } catch { /* ignore */ }
            _region.HideCursor();
            // In frame mode the FrameRenderer already OWNS the alt screen, so do not nest another
            // EnterAltScreen (?1049h is not a stack); just paint over it and Invalidate on exit.
            // Inline mode enters/leaves the alt screen as usual.
            if (!_engineFrame) _term.Write(Ansi.EnterAltScreen);
            _term.Write(Ansi.AutoWrapOff);   // full-width rows must not wrap
            _term.Write(Ansi.HideCursor);
            Paint();
            while (true)
            {
                ConsoleKeyInfo key;
                var wvPump = ConsoleInputPump.Current;
                if (wvPump is not null)
                {
                    bool got = false;
                    key = default;
                    while (!got)
                    {
                        if (!wvPump.TryTake(out var wv, 200))
                        {
                            // Poll timeout: refresh the snapshot so running dynamic runs stream
                            // their journal updates into the open view (also picks up a resize).
                            _workflowView.SetRuns(snapshotProvider());
                            Paint();
                            continue;
                        }
                        if (wv.Kind == ConsoleInputPump.EventKind.Mouse)
                        {
                            // Run row click = the 1-9 jump alias; task row click = select that
                            // task (the arrows alias); DOUBLE task click = the Enter expand.
                            if (wfClicks.Feed(wv, wfHits, out var wfHit, out _, out _, out int wfClickCount)
                                && wfHit.Kind == MouseTargetKind.WorkflowRow)
                            {
                                if (wfHit.Payload > 0) _workflowView.SelectRunAt(wfHit.Payload);
                                else
                                {
                                    _workflowView.SelectTaskAt(-wfHit.Payload - 1);
                                    if (wfClickCount >= 2) _workflowView.ToggleTaskExpand();
                                }
                                Paint();
                            }
                            continue;
                        }
                        if (wv.Kind != ConsoleInputPump.EventKind.Key) continue;
                        key = wv.Key; got = true;
                    }
                }
                else
                {
                    try { key = Console.ReadKey(intercept: true); }
                    catch (InvalidOperationException) { break; }
                }

                // Up/Down move the task selection - or, when a task is expanded, scroll THROUGH
                // its output buffer (handled inside MoveTask). Left/Right switch phases (suppressed
                // while expanded); Tab cycles runs; 1-9 jump straight to a run.
                if (key.Key == ConsoleKey.UpArrow || key.Key == ConsoleKey.K)
                    { _workflowView.MoveTask(-1); Paint(); continue; }
                if (key.Key == ConsoleKey.DownArrow || key.Key == ConsoleKey.J)
                    { _workflowView.MoveTask(+1); Paint(); continue; }
                if (!_workflowView.IsTaskExpanded && (key.Key == ConsoleKey.LeftArrow || key.Key == ConsoleKey.H))
                    { _workflowView.MovePhase(-1); Paint(); continue; }
                if (!_workflowView.IsTaskExpanded && (key.Key == ConsoleKey.RightArrow || key.Key == ConsoleKey.L))
                    { _workflowView.MovePhase(+1); Paint(); continue; }
                if (key.Key == ConsoleKey.Tab)
                    { _workflowView.Move(+1); Paint(); continue; }
                if (key.KeyChar is >= '1' and <= '9')
                    { _workflowView.SelectRunAt(key.KeyChar - '0'); Paint(); continue; }
                if (key.Key == ConsoleKey.Enter || key.Key == ConsoleKey.O)
                    { _workflowView.ToggleTaskExpand(); Paint(); continue; }

                // Esc collapses an expanded task first (vim-like); q always closes the view.
                if (key.Key == ConsoleKey.Escape && _workflowView.IsTaskExpanded)
                    { _workflowView.ToggleTaskExpand(); Paint(); continue; }
                if (key.Key == ConsoleKey.Escape || key.Key == ConsoleKey.Q)
                    break;

                if (key.Key == ConsoleKey.C)
                {
                    var id = _workflowView.SelectedId();
                    if (id is not null && onCancel(id))
                    {
                        _workflowView.SetRuns(snapshotProvider());
                        Paint();
                    }
                    continue;
                }
            }
        }
        finally
        {
            _term.Write(Ansi.AutoWrapOn);
            // Inline mode pops back to the primary buffer; frame mode STAYS on the shared alt screen
            // (the frame renderer owns it) and force-invalidates so the transcript that streamed
            // while the view was open is fully redrawn on the next present.
            if (_engineFrame) _frame.Invalidate();
            else _term.Write(Ansi.LeaveAltScreen);
            try { Console.TreatControlCAsInput = prevCtrlC; } catch { /* ignore */ }
            _navActive = false;
            _workflowViewActive = false;
            _workflowView.Close();
            Repaint();
        }
        return true;
    }

    /// <summary>
    /// True when <see cref="RunPromptModal"/> could open right now: frame engine live, a pump exists,
    /// no other full-frame view or modal owns the screen, and no concurrent prompt holds the pump
    /// (unless <paramref name="ownerReentry"/>: the caller is the loop that holds it).
    /// </summary>
    internal bool CanOpenPromptModal(bool ownerReentry)
    {
        if (!_engineFrame || _suspended || _shuttingDown || ConsoleInputPump.Current is null) return false;
        if (_navActive || _agentViewActive || _jobViewActive || _workflowViewActive || _promptModalActive) return false;
        // The idle-prompt ReadLine loop is a CONCURRENT pump consumer; two blocking TryTake
        // loops on one queue would split typed keys randomly between the input editor and the
        // modal. If a prompt already owns the pump (e.g. a background agent's ask_user fires
        // while the user sits at the idle prompt), fall back to the legacy path, whose
        // SuspendInput stand-down the ReadLine loop already tolerates. ownerReentry: the caller IS
        // the loop that holds the claim (the idle prompt servicing a background ask on its own
        // thread), so there is no second consumer and the modal may borrow the pump.
        return !ConsoleInputPump.PromptActive || ownerReentry;
    }

    /// <summary>
    /// Run a blocking prompt IN the frame (v0.12.4): renders the <see cref="PromptModalView"/>
    /// inside the live band and drives it from the single input plane until the user submits
    /// or cancels. The alternate screen is NEVER left, so the transcript above (a streamed
    /// plan, a /command's output) stays visible the whole time - this replaces the jarring
    /// Suspend/Resume buffer flip for ask_user-class prompts on the frame engine. Long
    /// question bodies get a tail-anchored scrollable viewport (PgUp/PgDn/wheel). Returns
    /// null when the frame-modal path is unavailable (not frame engine, no pump, or another
    /// modal owns the screen) - the caller then falls back to the legacy Spectre prompt.
    /// </summary>
    public PromptModalResult? RunPromptModal(
        PromptModalView.Kind kind, string question, IReadOnlyList<string>? choices,
        string? defaultValue = null, bool secret = false, int initialSel = 0, bool ownerReentry = false, IReadOnlyList<string>? exact = null)
    {
        if (!CanOpenPromptModal(ownerReentry)) return null;
        var pump = ConsoleInputPump.Current!;
        if (kind != PromptModalView.Kind.Text && (choices is null || choices.Count == 0)) return null;
        _promptModal.Open(kind, question, choices, defaultValue, secret, initialSel, exact);
        _promptModalActive = true;
        // Voice control: the question is visible to /speech, which may answer it (polled below).
        if (!secret) Speech.VoiceBridge.QuestionOpened(kind, question, choices);
        // Claim the pump: the mid-turn EscapeKeyListener must stand down for the modal's
        // lifetime exactly as it does for the idle prompt (same ownership contract), and the
        // pump itself must keep reading THROUGH EscapeKeyListener.IsInputSuspended - the
        // ask_user tool wrapper Pause()s the listener around the whole prompt, which is the
        // pump's legacy-Spectre stand-down signal. Without ModalActive the modal deadlocks:
        // it blocks on TryTake while the pump waits for a suspension only the modal's return
        // can lift (the frame-engine ask_user freeze).
        bool prevPromptActive = ConsoleInputPump.PromptActive;
        ConsoleInputPump.PromptActive = true;
        ConsoleInputPump.ModalActive = true;
        // The in-frame modal hit-tests against the MAIN frame map (it renders in the live band,
        // so ComposeFrameRows registered its option rows); a private tracker keeps press/release
        // pairing local to this loop.
        var modalClicks = new MouseClickTracker();
        try
        {
            Repaint();
            while (true)
            {
                // A human-only question (security, consent, approvals) never takes a voice answer, even one queued early.
                if (!secret && Speech.VoiceBridge.TryTakeAnswerFor(question, out var spoken))
                {
                    // Answered by voice: same result shapes as the keyboard paths below.
                    if (spoken.Cancel) return new PromptModalResult(true, null, _promptModal.Sel, null);
                    if (kind == PromptModalView.Kind.Text) return new PromptModalResult(false, spoken.Text ?? "", -1, null);
                    if (kind == PromptModalView.Kind.MultiSelect)
                        return new PromptModalResult(false, null, spoken.Index, spoken.Checked ?? [spoken.Index]);
                    return new PromptModalResult(false, null, spoken.Index, null);
                }
                if (!pump.TryTake(out var ev, 100))
                {
                    if (pump.Disposed) return new PromptModalResult(true, null, _promptModal.Sel, null);
                    // Timeout tick: keep the frame fresh (resize polls, ticker-driven chrome).
                    Repaint();
                    continue;
                }
                if (ev.Kind == ConsoleInputPump.EventKind.Wheel)
                {
                    _promptModal.ScrollBody(ev.WheelDir > 0 ? +3 : -3);
                    Repaint();
                    continue;
                }
                if (ev.Kind is ConsoleInputPump.EventKind.Paste or ConsoleInputPump.EventKind.InferredPaste)
                {
                    if (kind == PromptModalView.Kind.Text && ev.PasteText is { } pt)
                        { _promptModal.InputAppend(pt); Repaint(); }
                    continue;
                }
                if (ev.Kind == ConsoleInputPump.EventKind.Mouse)
                {
                    // GUI convention: single click = move the cursor there (Select) or toggle the
                    // box (MultiSelect); DOUBLE click = the Enter the keyboard path dispatches
                    // (choose / accept). A single click never commits the modal.
                    if (_frameHits is { } fh && modalClicks.Feed(ev, fh, out var mHit, out _, out _, out int mClicks)
                        && mHit.Kind == MouseTargetKind.PromptModalOption)
                    {
                        _promptModal.SetSel(mHit.Payload);
                        if (kind == PromptModalView.Kind.MultiSelect)
                        {
                            if (mClicks >= 2)
                                return new PromptModalResult(false, null, _promptModal.Sel,
                                    _promptModal.CheckedIndices.OrderBy(i => i).ToList());
                            _promptModal.ToggleChecked(); Repaint();
                        }
                        else if (mClicks >= 2) return new PromptModalResult(false, null, _promptModal.Sel, null);
                        else Repaint();
                    }
                    continue;
                }
                if (ev.Kind != ConsoleInputPump.EventKind.Key) continue;
                var key = ev.Key;

                // Cancel carries the CURSOR position so legacy-contract callers (no cancel
                // affordance) can map Esc to "the item under the cursor" instead of index 0;
                // Esc-without-navigation therefore yields the initial selection.
                if (key.Key == ConsoleKey.Escape)
                    return new PromptModalResult(true, null, _promptModal.Sel, null);
                if (key.Key == ConsoleKey.PageUp) { _promptModal.ScrollBody(+5); Repaint(); continue; }
                if (key.Key == ConsoleKey.PageDown) { _promptModal.ScrollBody(-5); Repaint(); continue; }

                if (kind == PromptModalView.Kind.Text)
                {
                    if (key.Key == ConsoleKey.Enter)
                    {
                        var txt = _promptModal.InputText;
                        if (txt.Length == 0 && !string.IsNullOrEmpty(defaultValue)) txt = defaultValue!;
                        return new PromptModalResult(false, txt, -1, null);
                    }
                    if (key.Key == ConsoleKey.Backspace) { _promptModal.InputBackspace(); Repaint(); continue; }
                    if (key.KeyChar != '\0' && !char.IsControl(key.KeyChar))
                        { _promptModal.InputAppend(key.KeyChar); Repaint(); }
                    continue;
                }

                if (key.Key == ConsoleKey.UpArrow || key.Key == ConsoleKey.K)
                    { _promptModal.MoveSel(-1); Repaint(); continue; }
                if (key.Key == ConsoleKey.DownArrow || key.Key == ConsoleKey.J)
                    { _promptModal.MoveSel(+1); Repaint(); continue; }
                if (kind == PromptModalView.Kind.MultiSelect && key.Key == ConsoleKey.Spacebar)
                    { _promptModal.ToggleChecked(); Repaint(); continue; }
                if (key.Key == ConsoleKey.Enter)
                {
                    if (kind == PromptModalView.Kind.MultiSelect)
                        return new PromptModalResult(false, null, _promptModal.Sel,
                            _promptModal.CheckedIndices.OrderBy(i => i).ToList());
                    return new PromptModalResult(false, null, _promptModal.Sel, null);
                }
            }
        }
        finally
        {
            Speech.VoiceBridge.QuestionClosed();
            ConsoleInputPump.ModalActive = false;
            ConsoleInputPump.PromptActive = prevPromptActive;
            _promptModalActive = false;
            _promptModal.Close();
            // Defer the teardown paint (v0.14.2 /tag-confirm freeze mitigation). TuiPromptModal commits
            // the Q/A trace line right after we return, which presents the post-modal frame under
            // ConsoleLock anyway; other callers (e.g. the steer box on Esc/empty) commit nothing, and the
            // frame then updates on the next ticker tick or ReadLine repaint. NOTE: no lock/pump cycle has been proven (ConsoleLock is re-entrant
            // and the pump never takes it), so the freeze's root cause is unconfirmed. On a
            // recurrence, capture a dotnet-dump and check syncblk + clrstack -all.
            _frame.Invalidate();
        }
    }

    /// <summary>
    /// TOGGLE the mid-turn expansion of a still-running sub-agent's buffered transcript. The
    /// expanded view is a bounded panel rendered INSIDE the repaintable live region (see
    /// BuildLiveFrame), not committed to scrollback - so pressing Ctrl+E repeatedly just flips
    /// it open/closed and live stream updates repaint in place, with zero append spam (the prior
    /// inline-commit approach appended a fresh panel per keypress, flooding scrollback). Passing a
    /// different agent while already expanded switches the target rather than collapsing. Returns
    /// true if a panel is now shown. Caller holds the console lock.
    /// </summary>
    public bool ToggleSubAgentExpanded(string agent, string body)
    {
        string key = $"sub:{agent}";
        // Same agent already open -> collapse (reversible toggle, no spam).
        if (_expandKind == ExpandKind.SubAgent && string.Equals(_expandKey, key, StringComparison.Ordinal))
            { ClearExpanded(); return false; }
        if (string.IsNullOrEmpty(body)) return false;
        OpenExpand(ExpandKind.SubAgent, key, agent, body, TuiComponents.AgentTint(agent), error: false, anchorTail: true);
        return Expanded;
    }

    /// <summary>Refresh the buffered body of the currently-expanded sub-agent so the bounded live
    /// panel grows in place as the agent streams. No-op when nothing is expanded or the update is
    /// for a different agent. Repaints only when the body actually changed (avoids ticker thrash).
    /// Caller holds the console lock.</summary>
    public void UpdateSubAgentExpandedBody(string agent, string body)
    {
        if (_expandKind != ExpandKind.SubAgent || !string.Equals(_expandKey, $"sub:{agent}", StringComparison.Ordinal)) return;
        if (string.Equals(_expandBody, body, StringComparison.Ordinal)) return;
        _expandBody = body;
        Repaint();
    }

    /// <summary>Collapse any active sub-agent expansion (e.g. when the agent finishes and its
    /// collapsed line commits). Leaves a tool-result expansion untouched. Caller holds the lock.</summary>
    public void ClearSubAgentExpanded()
    {
        if (_expandKind == ExpandKind.SubAgent) ClearExpanded();
    }

    /// <summary>If a sub-agent panel is currently open, collapse it and return true; else return
    /// false. Lets Ctrl+E act as a true toggle - close whatever is open - instead of recomputing a
    /// (possibly different) target agent and opening THAT, which read as "collapse changed the
    /// content instead of closing" when focus had drifted. Caller holds the console lock.</summary>
    public bool CollapseOpenSubAgentPanel()
    {
        if (_expandKind != ExpandKind.SubAgent) return false;
        ClearExpanded();
        return true;
    }

    /// <summary>True if <paramref name="agent"/> is the sub-agent currently expanded in the live
    /// region. Lets the completion path keep a user-opened panel open through finish (instead of
    /// snapping it collapsed) while still committing the expandable collapsed line. Caller holds
    /// the console lock.</summary>
    public bool IsSubAgentExpanded(string agent) =>
        _expandKind == ExpandKind.SubAgent && string.Equals(_expandKey, $"sub:{agent}", StringComparison.Ordinal);

    /// <summary>The sub-agent most recently foregrounded through the backslash dashboard, or
    /// null when none has been chosen this turn. Lets the Ctrl+E quick-open prefer the user's
    /// selected focus over the latest-registered capture. Caller holds the console lock.</summary>
    public string? ForegroundAgent => _foregroundAgent;

    /// <summary>Clear the sticky foreground focus (e.g. when its capture finishes). Caller
    /// holds the console lock.</summary>
    public void ClearForegroundAgent(string agent)
    {
        if (string.Equals(_foregroundAgent, agent, StringComparison.Ordinal)) _foregroundAgent = null;
    }

    /// <summary>
    /// Foreground the inline Agent View dashboard (v0.12.0 M1, the backslash key). Seeds the
    /// session list from the current live sub-agent snapshot and runs a small key loop ON THE
    /// CALLING THREAD (the mid-turn EscapeKeyListener thread, exactly like the Ctrl+G view
    /// overlay) so there is never a second concurrent key reader. Up/Down move the selection,
    /// Enter foregrounds the selected agent's buffered stream via <paramref name="bodyProvider"/>
    /// + the existing sub-agent expand machinery, Esc/backslash/q close. Rendered inline through
    /// the live region (BuildLiveFrame) - scrollback preserved, no alt-screen takeover. The caller
    /// holds the console lock for the whole session (so concurrent commits defer), and the
    /// snapshot is supplied by the caller because the driver does not own the capture buffers.
    /// No-op (returns false) when there are no running agents or NAV already owns the screen.
    /// </summary>
    public bool EnterAgentView(
        IReadOnlyList<(string Agent, string Status, string Tint)> snapshot,
        Func<string, string?> bodyProvider,
        Func<string, string?>? onHide = null,
        Func<string, string?>? onUnhide = null,
        Func<IReadOnlyList<(string Agent, string Status, string Tint)>>? refresh = null)
    {
        if (_navActive || _agentViewActive) return false;
        if (snapshot.Count == 0) return false;

        _agentView.SetRows(snapshot, DateTime.UtcNow);
        _agentView.Open();
        _agentViewActive = true;
        try
        {
            Repaint();
            while (true)
            {
                ConsoleKeyInfo key;
                var avPump = ConsoleInputPump.Current;
                if (avPump is not null)
                {
                    // Single input plane: consume the overlay's keys from the shared pump (the
                    // pump is the only stdin reader); wheel/paste events are swallowed here.
                    while (true)
                    {
                        if (!avPump.TryTake(out var av, 200))
                        {
                            if (avPump.Disposed || _shuttingDown) return true;
                            // Re-read the live lanes while open so copies that start (or finish)
                            // after the dashboard opened show up without reopening it.
                            if (refresh is not null) { _agentView.SetRows(refresh(), DateTime.UtcNow); Repaint(); }
                            continue;
                        }
                        if (av.Kind == ConsoleInputPump.EventKind.Mouse)
                        {
                            // Single click on a lane row = select it (the arrows alias); a
                            // DOUBLE click = the Enter alias (foreground the lane) - synthesized
                            // as a real Enter key through the dashboard's own key handling below,
                            // so the two paths cannot drift. Dashboard is already open, so any
                            // pending open request is just consumed.
                            RouteMouse(av);
                            _ = TakePendingLaneOpen();
                            if (TakePendingLaneActivate())
                            {
                                key = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
                                break;
                            }
                            continue;
                        }
                        if (av.Kind != ConsoleInputPump.EventKind.Key) continue;
                        key = av.Key; break;
                    }
                }
                else
                {
                    try { key = Console.ReadKey(intercept: true); }
                    catch (InvalidOperationException) { break; }
                }

                if (key.Key == ConsoleKey.UpArrow || AgentView.IsShortcut(key, 'k', ConsoleKey.K))
                    { _agentView.Move(-1, DateTime.UtcNow); Repaint(); continue; }
                if (key.Key == ConsoleKey.DownArrow || AgentView.IsShortcut(key, 'j', ConsoleKey.J))
                    { _agentView.Move(+1, DateTime.UtcNow); Repaint(); continue; }

                // h: hide the selected lane from the main viewport (activity strip + expanded
                // panel). It stays in this dashboard (tagged hidden), Enter unhides + attaches.
                if (AgentView.IsShortcut(key, 'h', ConsoleKey.H) && onHide is not null)
                {
                    string? lane = _agentView.SelectedAgent(DateTime.UtcNow);
                    if (lane is not null)
                    {
                        string? resolved = onHide(lane);
                        if (resolved is not null)
                        {
                            if (IsSubAgentExpanded(resolved))
                                ToggleSubAgentExpanded(resolved, bodyProvider(resolved) ?? "");  // close it
                            _agentView.MarkHidden(resolved, hidden: true);
                            Repaint();
                        }
                    }
                    continue;
                }

                // m: audit the selected agent's mailbox (M4). Commits its message-log rows to the
                // transcript so cross-agent chatter is visible on demand (off by default - nothing
                // shows until the user presses m). No-op when no team mailbox is active.
                if (AgentView.IsShortcut(key, 'm', ConsoleKey.M) && MessageLogProvider is { } mlog)
                {
                    string? sel = _agentView.SelectedAgent(DateTime.UtcNow);
                    if (sel is not null)
                    {
                        var rows = mlog(sel);
                        _agentViewActive = false;
                        _agentView.Close();
                        if (rows.Count == 0)
                            Commit(new[] { $"[{TuiComponents.Dim}]\u00b7 no messages for {sel}[/]" });
                        else
                            Commit(rows);
                        Repaint();
                        return true;
                    }
                    continue;
                }

                // Esc / backslash / q: close the dashboard and return to the foregrounded stream.
                if (key.Key == ConsoleKey.Escape || key.KeyChar == '\\' || AgentView.IsShortcut(key, 'q', ConsoleKey.Q)
                    || (key.Key == ConsoleKey.Q && key.Modifiers == ConsoleModifiers.Control))
                    break;

                // Enter: foreground (attach) the selected agent's buffered transcript. Reuses the
                // proven ToggleSubAgentExpanded bounded-panel path so the attached stream renders
                // in-region and keeps growing live; closing the dashboard hands the screen back.
                if (key.Key == ConsoleKey.Enter)
                {
                    string? agent = _agentView.SelectedAgent(DateTime.UtcNow);
                    if (agent is not null)
                    {
                        string body = bodyProvider(agent) ?? "";
                        _agentViewActive = false;
                        _agentView.Close();
                        // Stick Ctrl+E to this agent from now on (issue #1).
                        _foregroundAgent = agent;
                        // Selecting a hidden lane unhides it (promotes it into the main viewport
                        // like a standard sub-agent) before its panel attaches.
                        onUnhide?.Invoke(agent);
                        if (body.Length > 0 && !IsSubAgentExpanded(agent))
                            ToggleSubAgentExpanded(agent, body);
                        Repaint();
                        return true;
                    }
                    break;
                }
            }
        }
        finally
        {
            _agentViewActive = false;
            _agentView.Close();
            Repaint();
        }
        return true;
    }

    /// <summary>
    /// Flush a pending tool call as its own committed line (used when the result will render
    /// as a separate block - diff/error/expanded - or when other content commits first).
    /// Idempotent: no-op when nothing is pending.
    /// </summary>
    public void FlushPendingToolCall()
    {
        if (_pendingTool is not ( {} pend)) return;
        _pendingTool = null;
        CommitMirrored(Lane(TuiComponents.ToolCall(pend.Tool, pend.Args)));
        _pendingGap = true;
    }

    /// <summary>Flush the held "settling" tool result down to static scrollback (dot frozen) and
    /// retain its expandable block. No-op when nothing is settling. Called from every commit
    /// chokepoint so the next event supersedes the pulse. Caller holds the console lock.</summary>
    public void FlushSettlingResult()
    {
        if (_settling is not ( {} s)) return;
        _settling = null;
        string toolName = string.IsNullOrEmpty(s.Tool) ? "tool" : s.Tool;
        // Width-aware result line: the full command is shown when it fits the current usable
        // columns; when it still has to clip, the entry is armed expandable so Ctrl+E/NAV/click
        // always reaches the complete text (never a dead "..." the user cannot open).
        var merged = Lane(TuiComponents.ToolCallResultMerged(
            s.Tool, s.Args, s.Result, s.Error, s.Expandable, -1, TranscriptWidth, out bool clippedLine));
        bool retain = s.Expandable || clippedLine;
        if (retain && merged.Count > 0)
        {
            // The expandable entry is the row that carries the result: the single merged row, or the last row
            // (the result under the call) in the stacked toolCard.layout. Rows above it are plain entries.
            int expandRow = merged.Count - 1;
            for (int k = 0; k < expandRow; k++) AddTranscriptEntry(new Entry { Collapsed = merged[k] });
            RetainExpandable(merged[expandRow], toolName, s.ExpandBody ?? s.Result, s.Error);
            TrimTranscript();
            if (!_navActive) CommitPaint(merged);
        }
        else CommitMirrored(merged);
        _pendingGap = true;
    }

    // --- streaming -----------------------------------------------------------

    public void BeginStream() { FlushSettlingResult(); FlushPendingToolCall(); FlushTableBuffer(); if (_inFence) FlushCodeBuffer(); _streaming = true; _thinkingText = null; _streamTail.Clear(); _streamReasoning = false; _streamBlockDotPending = true; _lastStreamPaintTicks = 0; Repaint(); }

    /// <summary>
    /// Feed a chunk of streamed assistant text. Complete lines (split on '\n') are committed
    /// into scrollback; the trailing partial line is shown live just above the footer so the
    /// user watches it type in real time.
    /// </summary>
    public void StreamChunk(string text, bool reasoning = false)
    {
        if (string.IsNullOrEmpty(text)) return;
        // Switching between reasoning and answer text: flush whatever partial tail we have under
        // the OLD style first, so the two never share a rendered line. A switch must paint
        // immediately (bypass the stream throttle) so the boundary is shown without delay.
        bool forcePaint = false;
        if (reasoning != _streamReasoning && _streamTail.Length > 0)
        {
            var pending = _streamTail.ToString();
            _streamTail.Clear();
            CommitStreamLine(pending);
            forcePaint = true;
        }
        _streamReasoning = reasoning;
        _streamTail.Append(text);
        bool committed = FlushCompleteStreamLines();
        // A completed line repainted via CommitMirrored already; only the leftover live tail needs
        // a frame. Coalesce those tail-only repaints to a ~30fps budget so a burst of tokens does
        // not trigger a full live-frame rebuild each. A type switch (forcePaint) and EndStream are
        // unthrottled so no boundary or final token is ever left unpainted.
        long now = DateTime.UtcNow.Ticks;
        if (!forcePaint && !committed && now - _lastStreamPaintTicks < StreamPaintIntervalTicks)
        {
            ArmStreamTrailFlush();
            return;
        }
        _lastStreamPaintTicks = now;
        _streamTrailArmed = false;   // this paint carries the current tail; no trailing flush owed
        Repaint();
    }

    /// <summary>Arm the one-shot trailing flush for a throttled-away tail paint (idempotent
    /// while armed). Fires ~one throttle interval later on the timer thread and repaints only
    /// if no later chunk already painted (armed flag still set) and the stream is still open.</summary>
    private void ArmStreamTrailFlush()
    {
        if (_streamTrailArmed) return;
        _streamTrailArmed = true;
        _streamTrailTimer ??= new System.Threading.Timer(_ => StreamTrailFlush(),
            null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
        try { _streamTrailTimer.Change(35, System.Threading.Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    /// <summary>Timer-thread callback: paint the freshest stream tail if it is still owed.</summary>
    internal void StreamTrailFlush()
    {
        lock (MuxConsole.ConsoleLock)
        {
            if (!_streamTrailArmed || !_streaming) { _streamTrailArmed = false; return; }
            _streamTrailArmed = false;
            _lastStreamPaintTicks = DateTime.UtcNow.Ticks;
            Repaint();
        }
    }

    /// <summary>
    /// Set (or clear, with null) the live "thinking/working" line shown above the rule.
    /// Each call advances the spinner frame so repeated calls animate. Cleared automatically
    /// when streaming begins or the next transcript content is committed.
    /// </summary>
    public void SetThinking(string? text)
    {
        if (text is null) { if (_thinkingText is null) return; _thinkingText = null; Repaint(); return; }
        var t = text.Trim();
        // Advance the spinner each tick so the indicator animates even when the working text
        // is unchanged (the caller pings SetThinking on a timer).
        _thinkFrame++;
        _thinkingText = t;
        // While text is streaming the thinking line is hidden by the paint gate; keep the state
        // (so the spinner self-revives on the first ping after EndStream) but skip the ~80ms
        // full repaints - the stream's own throttled paints own the frame during that window.
        if (!_streaming)
            Repaint();
    }

    /// <summary>
    /// Set the consolidated active-sub-agent activity snapshot (one entry per running collapsed
    /// sub-agent). Rendered as a compact stacked panel above the footer; <paramref name="frame"/>
    /// drives the shared spinner. An empty list clears the panel. Repaints only when the snapshot
    /// actually changed, so the ticker does not thrash the region when nothing moved.
    /// </summary>
    /// <summary>Toggle the team TaskBoard strip (Ctrl+T). No-op visual when no board is active.</summary>
    public bool ToggleTaskBoard()
    {
        _taskBoardVisible = !_taskBoardVisible;
        _taskBoardOffset = 0;
        return _taskBoardVisible;
    }

    /// <summary>Toggle the TaskBoard strip and repaint IN PLACE (Ctrl+T). The strip changes the
    /// live frame height, so this drives a normal diff/erase+repaint via <see cref="Repaint"/>
    /// (the same path the mid-turn Ctrl+E expand uses) rather than a full ClearScreen redraw -
    /// a ClearScreen would re-anchor the frame at the top of the viewport and strand the footer
    /// in scrollback as streaming resumed (the buffer-artifact bug). Safe from the listener
    /// thread: the caller holds the console lock, exactly like every other repaint.</summary>
    public void ToggleTaskBoardRepaint()
    {
        _taskBoardVisible = !_taskBoardVisible;
        _taskBoardOffset = 0;
        Repaint();
    }

    /// <summary>Scroll the open TaskBoard strip by <paramref name="delta"/> rows (Up/Down at the
    /// idle prompt). Clamped to [0, rows-window]; a no-op when the strip is closed or there is no
    /// board. Returns true if it consumed the key (so the caller skips history nav).</summary>
    public bool ScrollTaskBoard(int delta)
    {
        if (!_taskBoardVisible) return false;
        if (TaskBoardProvider?.Invoke() is not { } bd) return false;
        int maxOffset = Math.Max(0, bd.Rows.Count - TaskBoardWindow);
        if (maxOffset == 0) return false;   // nothing to scroll - let the key fall through
        int next = Math.Clamp(_taskBoardOffset + delta, 0, maxOffset);
        if (next == _taskBoardOffset) return true;  // consumed (at an edge) but no repaint needed
        _taskBoardOffset = next;
        Repaint();
        return true;
    }

    /// <param name="hidden">Sub-agents at work that have no row; the strip says how many.</param>
    public void SetSubAgentActivity(IReadOnlyList<(string Agent, string Status, string Tint)> agents, int frame, int hidden = 0)
    {
        bool changed = frame != _subAgentFrame || agents.Count != _subAgents.Count || hidden != _subAgentsHidden;
        if (!changed)
            for (int i = 0; i < agents.Count; i++)
                if (agents[i].Agent != _subAgents[i].Agent || agents[i].Status != _subAgents[i].Status)
                    { changed = true; break; }
        if (!changed) return;
        _subAgents = agents;
        _subAgentFrame = frame;
        _subAgentsHidden = hidden;
        // Driven by the ~100ms BACKGROUND ticker thread (under ConsoleLock via
        // PushSubAgentActivity). Repaint() now serializes on that same lock, so painting live is
        // safe even while the idle-prompt ReadLine loop is active (_inInput) - the spinner/activity
        // strip animates at the prompt instead of freezing. (g12.25 deferred this paint to dodge a
        // torn-frame race; the real fix was locking the idle-prompt repaints - see Repaint().)
        Repaint();
    }

    public void EndStream()
    {
        _streamTrailArmed = false;   // EndStream's own repaint below carries the final tail
        bool hadTail = _streamTail.Length > 0;
        string tail = _streamTail.ToString();
        _streamTail.Clear();
        _streaming = false;
        if (hadTail)
            CommitStreamLine(tail);
        // An unterminated fence (model omitted the closing ```) is flushed so code still renders.
        if (_inFence) FlushCodeBuffer();
        // Any table rows buffered up to the very end of the turn are rendered now.
        FlushTableBuffer();
        // Always repaint at end-of-stream: the per-chunk live-tail repaint is throttled, so the
        // final partial frame may be stale; this guarantees the last tokens are on screen.
        Repaint();
    }

    private bool FlushCompleteStreamLines()
    {
        string s = _streamTail.ToString();
        int nl;
        var commit = new List<string>();
        while ((nl = s.IndexOf('\n')) >= 0)
        {
            commit.Add(s[..nl].TrimEnd('\r'));
            s = s[(nl + 1)..];
        }
        if (commit.Count > 0)
        {
            _streamTail.Clear();
            _streamTail.Append(s);
            foreach (var raw in commit) CommitStreamLine(raw);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Commit one finished line of streamed assistant text, routing contiguous GFM table rows
    /// through a buffer so the whole table can be column-aligned (a single line cannot align
    /// against its neighbours). A non-table line first flushes any pending table block, then
    /// commits itself as normal Markdown-to-markup.
    /// </summary>
    private void CommitStreamLine(string raw)
    {
        // Fenced code takes precedence over every other block rule: while inside a fence, lines are
        // captured verbatim (a closing fence flushes the block); an opening fence starts capture.
        if (_inFence)
        {
            if (TuiMarkdown.ClosesFence(raw, _fenceOpen)) { FlushCodeBuffer(); return; }
            _codeBuf.Add(raw);
            return;
        }
        if (TuiMarkdown.IsFence(raw))
        {
            FlushTableBuffer();
            ConsumeGap();
            _inFence = true;
            _fenceLang = TuiMarkdown.FenceInfo(raw);
            _fenceOpen = raw;
            _codeBuf.Clear();
            return;
        }

        if (TuiTable.IsTableRow(raw))
        {
            ConsumeGap();
            _tableBuf.Add(raw);
            return;
        }
        FlushTableBuffer();
        // A blank line between a preceding tool block and this agent prose gives the two
        // visually distinct bands (requested density tweak). Skip if the line is itself blank.
        if (!string.IsNullOrWhiteSpace(raw)) ConsumeGap();
        // Reasoning streams as grey+italic so it is visually distinct from the answer. It is NOT
        // run through the markdown renderer (reasoning is free-form thought, not formatted output).
        if (_streamReasoning)
        {
            // Indent reasoning to the same col-2 text margin as the turn header / output dot so the
            // whole agent block reads as one aligned column (no flush-left stagger). Blanks stay bare.
            string r = string.IsNullOrWhiteSpace(raw)
                ? $"[{TuiComponents.ReasoningStyle}]{Spectre.Console.Markup.Escape(raw)}[/]"
                : StreamIndent + $"[{TuiComponents.ReasoningStyle}]{Spectre.Console.Markup.Escape(raw)}[/]";
            CommitMirrored(Lane(new[] { r }));
            return;
        }
        string built = TuiMarkdown.ToMarkup(raw);
        // Align every answer line to the col-2 text margin (matching the turn header and the dot's
        // text), so continuation lines sit under the message instead of falling back to col 0. The
        // FIRST non-blank line of the block carries the grey lead dot IN PLACE OF the indent (the
        // dot sits at col 0, its text at col 2 - same margin); later lines get a plain 2-col indent.
        // Claude-Code style: one quiet marker per block, never on reasoning, blanks, code, or tables.
        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (_streamBlockDotPending)
            {
                _streamBlockDotPending = false;
                built = TuiComponents.AnswerLead + built;
            }
            else
            {
                built = StreamIndent + built;
            }
        }
        CommitMirrored(Lane(new[] { built }));
    }

    /// <summary>Emit the one-line separator owed after a tool block, if any.</summary>
    private void ConsumeGap()
    {
        if (!_pendingGap) return;
        _pendingGap = false;
        if (_blockGap <= 0) return;                       // tight: no separator
        CommitMirrored(Enumerable.Repeat("", _blockGap).ToList());
    }

    /// <summary>Render and commit any buffered table rows as one aligned, bordered block.</summary>
    /// <summary>Render and commit a buffered fenced code block as a verbatim, dim-background panel.</summary>
    private void FlushCodeBuffer()
    {
        _inFence = false;
        var code = new List<string>(_codeBuf);
        _codeBuf.Clear();
        var outl = new List<string>(code.Count == 0 ? 1 : code.Count);
        if (code.Count == 0)
            outl.Add(TuiMarkdown.CodeLine(""));   // empty fence still shows a thin band
        else if (TuiMarkdown.LooksLikeDiff(code, _fenceLang))
            foreach (var ln in code) outl.Add(TuiMarkdown.DiffLine(ln));  // git-style diff: per-line +/- coloring
        else
            foreach (var ln in code) outl.Add(TuiMarkdown.CodeLine(ln));
        // CodeLine/DiffLine carry a 2-col indent; add the rest so code shares the answer's text margin.
        string extra = new string(' ', StreamIndent.Length - 2);
        CommitMirrored(Lane(outl.Select(l => extra + l).ToList()));
        _pendingGap = true;
    }

    private void FlushTableBuffer()
    {
        if (_tableBuf.Count == 0) return;
        var rows = new List<string>(_tableBuf);
        _tableBuf.Clear();
        // A lone table-looking row (e.g. stray prose with pipes, no separator) is not really a
        // table; fall back to per-line markdown so we never swallow non-table content.
        bool looksTable = rows.Count >= 2 || rows.Exists(TuiTable.IsSeparatorRow);
        if (looksTable)
        {
            // Commit as a width-parameterized LAYOUT, not frozen rows: a resize re-renders the
            // table from its SOURCE at the new width (RenderEntryRows calls the layout). The old
            // frozen-string commit re-WRAPPED box-drawing rows at the new width, which is exactly
            // the mangled-borders corruption dogfooding caught. Lane tint is captured NOW - the
            // layout re-runs long after the turn ends.
            var tint = _laneTint;
            CommitLayout(w => TuiTable.Render(rows, w, StreamIndent.Length)
                .Select(l => TuiComponents.Gutter(l, tint)).ToList());
        }
        else
            CommitMirrored(Lane(rows.Select(r => StreamIndent + TuiMarkdown.ToMarkup(r)).ToList()));
    }

    // --- live-region composition (pure, testable) ----------------------------

    /// <summary>
    /// Build the live-region markup lines from current state: optional streaming tail, a
    /// thin rule, the footer, and (during input) the input row + slash palette. Pure given
    /// the inputs - unit-tested without a console.
    /// </summary>
    internal List<string> BuildLiveFrame(int width)
    {
        var lines = new List<string>();

        if (_streaming && _streamTail.Length > 0)
        {
            // Live partial-tail preview must use the SAME col-2 margin the committed line will get,
            // so the text does not jump left->right when the line finalizes. First non-blank answer
            // line of the block shows the lead dot (its text at col 2); reasoning + later lines get
            // the plain 2-col indent; blanks stay bare.
            string t = _streamTail.ToString();
            string previewBody = _streamReasoning
                ? $"[{TuiComponents.ReasoningStyle}]{Spectre.Console.Markup.Escape(t)}[/]"
                : TuiMarkdown.ToMarkup(t);
            string preview;
            if (string.IsNullOrWhiteSpace(t))
                preview = previewBody;
            else if (!_streamReasoning && _streamBlockDotPending)
                preview = TuiComponents.AnswerLead + previewBody;
            else
                preview = StreamIndent + previewBody;
            lines.Add(preview);
        }

        // Mid-turn EXPANDED sub-agent: a bounded, tail-anchored panel rendered IN the live region
        // (toggled by Ctrl+E, never committed to scrollback). Bounded to a slice of the viewport so
        // the footer + input always stay on screen no matter how long the sub-agent transcript gets;
        // this is the whole point of model B (paintable buffer) - long output can't shove the footer
        // off-screen the way an unbounded inline commit would. The compact activity panel still
        // renders below it so the user keeps the at-a-glance status for ALL running agents.
        if (Expanded)
        {
            // Reserve room for footer/rule/input + the activity panel; cap the body to the rest so
            // the footer + input always stay on screen no matter how long the expanded block is.
            int reserved = 6 + Math.Min(_subAgents.Count, 4);
            int maxRows = Math.Max(3, Height - reserved);
            if (_expandKind == ExpandKind.Diff)
            {
                // Render the production diff card, then bound it to the viewport slice (head-anchored:
                // a diff is read top-down) with a "+N more (ctrl+g for full)" footer when it overflows.
                var full = TuiComponents.Diff(_expandTitle, _expandBody, width);
                if (full.Count > maxRows)
                {
                    int shown = Math.Max(1, maxRows - 1);
                    lines.AddRange(full.GetRange(0, shown));
                    lines.Add($"  [{TuiComponents.Dim}]\u2026 +{full.Count - shown} more line(s) (ctrl+g for full)[/]");
                }
                else lines.AddRange(full);
            }
            else
                lines.AddRange(TuiComponents.BoundedLivePanel(
                    _expandTitle, _expandBody, _expandTint, width, maxRows, _expandAnchorTail, _expandError,
                    // Inline Ctrl+E tool-result expansion renders markdown to match the NAV path
                    // (ToolResultPanel markdown:_cardMarkdown) and RenderEntryRows. Diffs use a
                    // separate branch; sub-agent panels already rendered markdown.
                    markdown: _expandKind == ExpandKind.SubAgent
                        || (_expandKind == ExpandKind.ToolResult && _cardMarkdown)));
        }

        // Consolidated sub-agent activity panel takes precedence over the single thinking line:
        // while one or more collapsed sub-agents run, show one animated line each (no flicker).
        // When the backslash dashboard is foregrounded it becomes the SOLE session list, so the
        // compact strip is suppressed to avoid duplicate per-agent rows (issue #2).
        _liveLaneLines.Clear();   // cleared every paint: stale lane regions must not outlive their rows
        _liveJobLines.Clear();
        if (_agentViewActive)
        {
            // dashboard owns the agent list this frame; no compact strip / thinking line.
        }
        else if (_subAgents.Count > 0 || _subAgentsHidden > 0)
        {
            // Record each strip row's live-band line + lane identity so ComposeFrameRows can
            // register AgentLane hit regions (click = the backslash-then-select alias).
            for (int i = 0; i < _subAgents.Count; i++)
                _liveLaneLines.Add((lines.Count + i, _subAgents[i].Agent));
            lines.AddRange(TuiComponents.SubAgentActivity(_subAgents, _subAgentFrame));
            if (_subAgentsHidden > 0)
                lines.Add(TuiComponents.SubAgentsHidden(_subAgentsHidden, _subAgents.Count, _subAgentFrame));
        }

        // A pending (unresolved) tool call is shown live with a running glyph until its
        // result lands and the two merge into a single committed line.
        if (!_streaming && _pendingTool is { } pt)
            lines.AddRange(Lane(TuiComponents.ToolCall(pt.Tool, pt.Args, _thinkFrame)));

        // Most-recent RESOLVED tool result held live so its completion dot pulses SLOWLY (~1/3 the
        // in-flight cadence). Flushed to static scrollback the instant anything else commits.
        if (!_streaming && _settling is { } sr)
            lines.AddRange(Lane(TuiComponents.ToolCallResultMerged(
                sr.Tool, sr.Args, sr.Result, sr.Error, sr.Expandable, _thinkFrame / 3, TranscriptWidth, out _)));

        // The italic "thinking" indicator renders BELOW the live dot line(s) - the dot is the
        // primary action, the spinner+status is the running tail beneath it (rendering it above the
        // dot looked off when both animate). It COEXISTS with the sub-agent strip: while collapsed
        // sub-agents run, the lead's own spinner still renders beneath their lanes (suppressing it
        // made the lead look hung whenever a delegation was in flight). Hidden only while text is
        // actively streaming or the Agent View dashboard owns the frame.
        if (!_agentViewActive && !_streaming && !string.IsNullOrEmpty(_thinkingText))
            lines.Add(TuiComponents.ThinkingLine(_thinkingText, _thinkFrame));

        _liveActivityLines = lines.Count;   // above this the band belongs to the conversation (its tile, when tiled)

        // v0.12.0 M1 Agent View: when foregrounded (backslash), the keyboard-navigable session
        // dashboard renders inline just above the rule/footer. The always-on activity strip above
        // still shows, so the dashboard is an expansion of it rather than a replacement. Off (the
        // default) this adds nothing, keeping the frame byte-identical to today's.
        if (_agentViewActive)
        {
            // Dashboard lane rows register the same AgentLane regions (click = select that lane,
            // the arrows alias) - resolved against the dashboard's own consumer loop.
            int dashBase = lines.Count;
            lines.AddRange(_agentView.RenderDashboard(width, DateTime.UtcNow, _subAgentFrame, _foregroundAgent, _agentLaneRows));
            foreach (var (row, agent) in _agentLaneRows)
                _liveLaneLines.Add((dashBase + row, agent));
        }

        // /background jobs dashboard: same inline-list pattern as the Agent View above. Rendered in
        // the live region so scrollback is preserved; off (the default) adds nothing. Job rows
        // register JobRow hit regions (click = select, double = the o/Enter reopen alias).
        if (_jobViewActive)
        {
            int jobBase = lines.Count;
            lines.AddRange(_jobView.RenderDashboard(width, _subAgentFrame, _jobRowLines));
            for (int i = 0; i < _jobRowLines.Count; i++)
                _liveJobLines.Add((jobBase + _jobRowLines[i].Row, _jobRowLines[i].Id));
        }

        // v0.12.4 in-frame prompt modal (ask_user / confirm / select / text): rendered INSIDE
        // the live band so the alternate screen is never left - the transcript (e.g. the plan
        // body the agent just streamed) stays visible above, the footer stays pinned below.
        // Replaces the jarring Suspend->primary-buffer->Spectre->Resume flip on the frame
        // engine; inline mode and non-TTY paths keep the legacy prompt path.
        if (_promptModalActive)
        {
            // Record which live-band lines are option rows so ComposeFrameRows can register
            // PromptModalOption hit regions at their final physical rows (the modal is rendered
            // INSIDE the live band, so its geometry is only known after band placement).
            _promptModalOptionLines.Clear();
            int modalBase = lines.Count;
            lines.AddRange(_promptModal.Render(width, Height, _promptModalOptionRows));
            foreach (var (row, opt) in _promptModalOptionRows)
                _promptModalOptionLines.Add((modalBase + row, opt));
        }

        // v0.12.0 M2: the team TaskBoard strip (Ctrl+T). Renders below the agent activity/dashboard
        // and above the rule when toggled on AND a board snapshot is available. Off (or no team) it
        // adds nothing, keeping the frame identical to today.
        if (_taskBoardVisible && TaskBoardProvider?.Invoke() is { } bd)
            lines.AddRange(TuiComponents.TaskBoardStrip(
                bd.Total, bd.Done, bd.InProgress, bd.Blocked, bd.Failed, bd.Rows,
                maxRows: TaskBoardWindow, offset: _taskBoardOffset));

        if (_toast is { } toast && DateTime.UtcNow < _toastUntil)
            lines.Add(TuiComponents.Toast(toast, width));

        // Docked extension panels placed as a band (or side panels where no side pane fits).
        var band = TilesActive ? [] : BuildBand(width);   // tiled: docked panels are tiles
        _bandLine = band.Count > 0 ? lines.Count : -1;   // the tab row; body row r is line _bandLine + 1 + r
        lines.AddRange(band);

        // Pinned zone: footer block (rule + status row) and compose block (rule + input + completions). The
        // footer.position style puts the footer above (default), below, or nowhere; compose.gap adds blank
        // rows above the zone. Everything from here down is never trimmed for competing live activity.
        for (int g = RegionStyle.Number("compose.gap"); g > 0; g--) lines.Add("");
        int footerStart = lines.Count;
        string footerPos = RegionStyle.Choice("footer.position");
        // "border" needs a shape with a top edge and an input box on screen; otherwise the footer stays above.
        bool showInput = _inInput || _inputReserved || (_turnInput && !_promptModalActive);
        if (footerPos == "border" && !(showInput && !_editor.IsSearching && ComposeShape.HasTitleEdge(ComposeShape.Active))) footerPos = "above";
        _footerLine = -1;
        _footerBadgeShift = 0;
        if (footerPos == "hidden") _footerBadges.Clear();
        if (footerPos == "above") AddFooterBlock(lines, width);

        if (showInput)
        {
            // A second full-width rule gives the input/compose area its own visible band,
            // clearly separated from the footer above it (shaped compose boxes draw their own chrome).
            if (!ComposeShape.OwnsTopRule && TuiComponents.FooterRule(width) is { } inputRule) lines.Add(inputRule);
            // While reverse-incremental search (Ctrl+R) is active, the readline-style search row
            // replaces the normal input row and its completions; accepting/cancelling restores them.
            if (_editor.IsSearching)
                lines.Add(TuiComponents.ReverseSearchRow(_editor.SearchQuery, _editor.SearchMatch, width));
            else
            {
                int pinnedRows = lines.Skip(footerStart).Sum(row => LiveRegion.WrapMarkupLine(row, width).Count)
                    + (footerPos == "below" ? FooterBlockRows(width) : 0);
                RenderCompose(lines, width, Math.Max(1, Height - pinnedRows), footerPos == "border");
                AddCompletions(lines, width);
            }
        }
        if (footerPos == "below") AddFooterBlock(lines, width);

        if (_inInput && !_editor.IsSearching && _editor.Attachments.Items.Count > 0)
        {
            // Budget physical rows once for BOTH render engines. Preserve footer + compose;
            // competing live activity gets only the remaining space, never another full viewport.
            int rows = lines.Sum(row => LiveRegion.WrapMarkupLine(row, width).Count);
            int remove = 0;
            while (rows > Height && remove < footerStart)
                rows -= LiveRegion.WrapMarkupLine(lines[remove++], width).Count;
            if (remove > 0) { lines.RemoveRange(0, remove); ShiftLiveLines(remove); _liveActivityLines = Math.Max(0, _liveActivityLines - remove); }
        }
        return lines;
    }

    /// <summary>The footer block: its rule (when shown) and the status row, recording the row for badge clicks.</summary>
    private void AddFooterBlock(List<string> lines, int width)
    {
        // Full-width rule separates the transcript from the docked footer (Claude-Code feel). A shaped compose box
        // draws its own chrome, so the footer's rule would double it: shapes keep the footer row bare.
        if (!ComposeShape.OwnsTopRule && TuiComponents.FooterRule(width) is { } footerRule) lines.Add(footerRule);
        _footerLine = lines.Count;
        lines.Add(BuildFooterRow(width));
    }

    /// <summary>Physical rows the footer block takes (for the compose budget when it sits below the input).</summary>
    private int FooterBlockRows(int width) => (ComposeShape.OwnsTopRule || TuiComponents.FooterRule(width) is null ? 0 : 1) + 1;

    private string BuildFooterRow(int width)
    {
        // Mode-pulse frame: derived from the wall clock (~100ms ticker cadence) only inside the
        // short post-activation window; -1 renders the chip static and schedules nothing extra.
        int pulseFrame = _modePulseUntil is { } pu && DateTime.UtcNow < pu
            ? (int)(Environment.TickCount64 / 150)
            : -1;
        return TuiComponents.Footer(_tokens, _threshold, _plan, _ultra, _psub, _sub, _effort,
            OnModeCycle is not null, _cached,
            _sysTokens, _toolTokens,
            DateTime.UtcNow - _sessionStart,
            _giga,
            _turnStart is { } ts2 ? DateTime.UtcNow - ts2 : null,
            _lastTurn,
            _toolCalls,
            _model,
            width,
            pulseFrame,
            ServeMode.ActiveMode,
            _footerBadges);
    }

    /// <summary>The completion list under the input: @files, /skill, /tools, /resume, or the slash palette.</summary>
    private void AddCompletions(List<string> lines, int width)
    {
        // "/skill[s]" gets a live, web-app-style skills autocomplete; any other "/" token
        // gets the command palette. Skills check first so "/skills" isn't eaten by the
        // generic slash filter.
        if (!_editor.Attachments.Focused && _editor.IsAtFilter)
            lines.AddRange(TuiComponents.FilesPreview(_editor.AtFilter, _files, width, _paletteSel, _filesAreInstallDir));
        else if (!_editor.Attachments.Focused && _editor.IsSkillsFilter)
            lines.AddRange(TuiComponents.SkillsPreview(_editor.SkillsFilter, _skills, width, _paletteSel));
        else if (!_editor.Attachments.Focused && _editor.IsToolsFilter)
            lines.AddRange(TuiComponents.ToolsPreview(_editor.ToolsFilter, CurrentTools, width, _paletteSel, Math.Max(1, Height - lines.Sum(row => LiveRegion.WrapMarkupLine(row, width).Count))));
        else if (!_editor.Attachments.Focused && _editor.IsAgentFilter)
            lines.AddRange(TuiComponents.AgentsPreview(_editor.AgentFilter, _agents, width, _paletteSel));
        else if (!_editor.Attachments.Focused && _editor.IsTilesFilter)
            lines.AddRange(TileCompletionRows(width));
        else if (!_editor.Attachments.Focused && _editor.IsResumeFilter)
        {
            if (_paletteSel != _resumeMarqueeSel) { _resumeMarqueeSel = _paletteSel; _resumeMarqueeOffset = 0; _resumeMarqueeTick = 0; }
            lines.AddRange(TuiComponents.SessionsPreview(_editor.ResumeFilter, _sessions, width, _paletteSel, _resumeMarqueeOffset));
        }
        else if (!_editor.Attachments.Focused && _editor.IsSlashFilter)
            lines.AddRange(TuiComponents.SlashPalette(_editor.SlashFilter, _paletteEntries, _paletteSel));
    }

    /// <summary>
    /// Keep every recorded live-band line index valid after the first <paramref name="removed"/> lines were
    /// trimmed off the top: indexes shift up, and regions whose rows were trimmed are dropped.
    /// </summary>
    private void ShiftLiveLines(int removed)
    {
        static int Shift(int line, int by) => line < 0 ? line : line >= by ? line - by : -1;
        _footerLine = Shift(_footerLine, removed);
        _bandLine = Shift(_bandLine, removed);
        void ShiftList<T>(List<(int Line, T Value)> list)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                int line = Shift(list[i].Line, removed);
                if (line < 0) list.RemoveAt(i); else list[i] = (line, list[i].Value);
            }
        }
        ShiftList(_composeVisible);
        ShiftList(_liveLaneLines);
        ShiftList(_liveJobLines);
        ShiftList(_promptModalOptionLines);
    }

    private void Repaint()
    {
        if (_shuttingDown) return;
        if (_navActive) return;   // NAV overlay owns the screen; defer paint until it exits
        // Serialize against the ~100ms sub-agent ticker thread (which paints through
        // MuxConsole.ConsoleLock via PushSubAgentActivity). The idle-prompt ReadLine loop runs
        // UNLOCKED (TuiReadLine holds no lock so blocking input never starves the ticker), so its
        // Repaint() previously raced the ticker's SetLive and stranded duplicate footers. The lock
        // is reentrant, so the many callers already under ConsoleLock are unaffected.
        lock (MuxConsole.ConsoleLock)
            PaintNow();
    }

    // --- render-engine routing (inline live-region vs full-frame) -----------
    // These helpers are the ONLY seam between the two renderers. In inline mode they call the
    // native-scrollback LiveRegion exactly as before (byte-identical). In frame mode they route to
    // the alternate-screen FrameRenderer, which re-composes and presents the WHOLE viewport from
    // retained state each time - so a "commit above" is not a distinct physical operation, it is
    // just another present of the (already-Retained) transcript. While the frame engine is
    // SUSPENDED for a blocking prompt (see Suspend/Resume) every present is deferred: retained
    // state still accrues, and Resume()'s invalidate+repaint reflects it all at once.

    /// <summary>Repaint the live view: inline live band, or a full recomposed frame.</summary>
    private void PaintNow()
    {
        if (_engineFrame) PresentFrame();
        else _region.SetLive(BuildLiveFrame(Width));
    }

    /// <summary>Commit finished lines: inline pushes them into native scrollback and repaints the
    /// live band; frame mode just presents (the lines are already retained in <c>_transcript</c>).</summary>
    private void CommitPaint(IReadOnlyList<string> committedLines)
    {
        if (_engineFrame) PresentFrame();
        else _region.CommitAbove(committedLines, BuildLiveFrame(Width));
    }

    /// <summary>Force a clean full repaint (resize / Ctrl+L): inline reflows the visible transcript
    /// window; frame mode invalidates its cache so the next present is a full clear+redraw.</summary>
    private void ForcePaint()
    {
        if (_engineFrame) { _frame.Invalidate(); PresentFrame(); }
        else ReflowNow();
    }

    /// <summary>Hand the terminal back cleanly before a blocking external prompt / mode switch /
    /// exit: inline erases the live band and shows the cursor; frame mode leaves the alternate
    /// screen (restoring the primary buffer + native scrollback verbatim) and LATCHES suspended so
    /// no timer-driven present can re-enter the alt screen while the prompt owns the terminal.</summary>
    private void HandBack()
    {
        if (_engineFrame)
        {
            // Suspend first, then re-apply the mouse mode: the terminal is handed back without
            // mouse events being emitted while a blocking prompt owns the primary buffer.
            _suspended = true;
            ApplyMouseMode();
            _frame.Leave();
        }
        else _region.Clear();
    }

    /// <summary>Present one full-frame viewport (frame engine only). Deferred while suspended.</summary>
    private void PresentFrame()
    {
        // Hard gate: NOTHING may re-enter the alternate screen while a blocking prompt owns the
        // primary buffer (suspended) or during teardown. The ticker/resize timers race prompt
        // windows, and a single stray present paints the alt screen over a half-drawn Spectre
        // list (the "cut-off prompt" artifact).
        if (_suspended || _shuttingDown) return;
        var rows = ComposeFrameRows();
        // With a side pane the gutter is the divider between transcript and pane (scrollbar on the transcript's edge).
        var gutter = Enumerable.Range(0, rows.Count).Select(r => _sideCols > 0 ? DividerCell(r) : _frameScrollBar.Cell(r)).ToList();
        _frame.Present(rows, gutter, _sideCols > 0 ? Width + 1 : null);
    }

    /// <summary>
    /// Frame engine only: return from a blocking external prompt. Unlatches the suspend, discards
    /// the cached frame (the prompt drew arbitrary content on the primary buffer; the next present
    /// re-enters the alt screen from a clean slate), and repaints everything retained while
    /// suspended. Inline mode is a no-op - the next status repaint restores its footer as before.
    /// </summary>
    public void Resume()
    {
        if (!_engineFrame || !_suspended) return;
        _suspended = false;
        _promptContextAfterSequence = _transcriptSequence;
        ApplyMouseMode();   // re-arm reporting per the preset on return to the frame
        _frame.Invalidate();
        Repaint();
    }

    /// <summary>
    /// Compose the full-frame viewport: the visible transcript tail (retained <c>_transcript</c>
    /// entries re-wrapped at the CURRENT width, bottom-anchored) topped up to fill the space above
    /// the live band, then the live stream/tool/footer/input band pinned at the bottom. Every row is
    /// rendered to ANSI through the SAME wrapper the inline region uses, so frame output is visually
    /// identical to inline output. Honors <see cref="_frameScroll"/>: when the user has paged back,
    /// the transcript window slides up by that many physical rows (a real viewport over retained
    /// history - the frame engine's replacement for native scrollback). Returns exactly
    /// <c>height</c> physical rows.
    /// </summary>
    internal List<string> ComposeFrameRows()
    {
        int h = Math.Max(1, _term.Height);
        // Opt-in tiling: a second composing path, taken only while a tile or dock is open.
        if (_engineFrame && _tiles is not null)
        {
            SyncTiles();
            if (TilesActive) return ComposeTiledRows(h);
        }
        // Docked side pane: the transcript and live band lay out narrower; the pane fills the right columns.
        int sideCols = _engineFrame ? SidePaneColumns() : 0;
        if (sideCols != _sideCols) { _sideCols = sideCols; InvalidateFrameRowCounts(); }
        // Layout and wrap BOTH use the driver's Width, which in frame mode is already (cols - 1)
        // with the last physical column reserved for independently addressed scrollbar chrome. Using one width for component layout AND the wrap
        // pass is what keeps full-width rules/panels to exactly one physical row each (the earlier
        // layout-at-cols/wrap-at-cols-1 mismatch split every full-width row and stranded "-"
        // fragments at the left margin).
        int wrapW = Width;

        // Live band (bottom): built and wrapped at the same width. Per-line wrap extents are
        // tracked so live-band components (the prompt modal) can be mapped to physical rows.
        var liveRows = new List<string>();
        var liveLineStarts = new List<(int Start, int Count)>();
        foreach (var ml in BuildLiveFrame(wrapW))
        {
            var wrapped = LiveRegion.WrapMarkupLine(ml, wrapW);
            liveLineStarts.Add((liveRows.Count, wrapped.Count));
            liveRows.AddRange(wrapped);
        }
        int liveTrimmed = 0;
        if (liveRows.Count > h)
        {
            liveTrimmed = liveRows.Count - h;                     // keep the freshest tail on screen
            liveRows = liveRows.GetRange(liveTrimmed, h);
        }

        int transcriptRoom = h - liveRows.Count;
        var transcriptRows = new List<string>();
        int totalRows = transcriptRoom > 0 ? GetFrameTotalRows(wrapW) : 0;
        if (transcriptRoom > 0)
        {
            // Render retained entries bottom-up until we have enough rows to satisfy the visible
            // window PLUS the requested scroll offset, then slide the window up by the offset.
            // The marker/clamp use the exact cached total above, not this deliberately-bounded
            // render window (the old code treated the partial count as the total and pinned the
            // marker at the top after the first PgUp).
            int maxScroll = Math.Max(0, totalRows - transcriptRoom);
            if (_frameScroll > maxScroll) _frameScroll = maxScroll;
            var windowKey = (wrapW, transcriptRoom, _frameScroll, _transcript.Count, _transcriptSequence, _cardMarkdown, RowStyle);
            if (_frameWindowCache is not null && _frameWindowKey == windowKey)
            {
                // Unchanged window (typing at the prompt only mutates the live band): reuse the
                // rendered slice instead of re-walking history. The caller never mutates this
                // list (the composed `rows` below is a fresh list; the indicator pass replaces
                // elements of `rows`, not of this cache).
                transcriptRows = _frameWindowCache;
            }
            else
            {
                // Collect cached per-entry rows bottom-up, then copy out only the visible slice.
                int want = transcriptRoom + Math.Max(0, _frameScroll);
                int first = VisibleStart();
                var parts = new List<List<string>>();
                int have = 0;
                for (int e = _transcript.Count - 1; e >= first && have < want; e--)
                {
                    var part = RenderEntryRows(_transcript[e], wrapW);
                    parts.Add(part);
                    have += part.Count;
                }
                int end = have - Math.Max(0, _frameScroll);
                int start = Math.Max(0, end - transcriptRoom);
                transcriptRows = new List<string>(Math.Max(0, end - start));
                int at = 0;   // index of the current part's first row in the oldest-first concatenation
                for (int p = parts.Count - 1; p >= 0 && at < end; p--)
                {
                    var part = parts[p];
                    for (int i = Math.Max(0, start - at); i < part.Count && at + i < end; i++) transcriptRows.Add(part[i]);
                    at += part.Count;
                }
                _frameWindowCache = transcriptRows;
                _frameWindowKey = windowKey;
            }
        }

        var rows = new List<string>(h);
        _dockHits.RemoveAll(hh => hh.Row >= 0);   // side hits are rebuilt with the pane
        _sideRows = _sideCols > 0 ? BuildSidePane(_sideCols, h) : [];
        // Anchor transcript content to the BOTTOM of the pane (directly above the live band), so
        // short startup/early-session content sits just over the input box instead of being stranded
        // at the top with a large empty gap below it. Unused rows are inserted ABOVE the transcript;
        // the footer/input stay bottom-pinned. Once history fills the pane this is naturally
        // tail-anchored, and a scrolled-back window (_frameScroll > 0) already carries its own slice.
        for (int i = transcriptRows.Count; i < transcriptRoom; i++) rows.Add("");
        rows.AddRange(transcriptRows);
        rows.AddRange(liveRows);
        if (rows.Count > h) rows = rows.GetRange(rows.Count - h, h);
        while (rows.Count < h) rows.Add("");

        // Chrome never enters transcript/cache rows: the renderer addresses it independently.
        _frameScrollBar = FrameScrollBar.Create(_frameScroll, totalRows, transcriptRoom);

        // Rebuild the mouse hit map from the SAME geometry that painted this frame and publish it
        // whole (reference swap; readers never see a half-built map). Rebuilt per compose, so
        // resize/scroll invalidation cannot exist by construction. The rail hit zone is the last
        // TWO physical columns (a 1-cell rail is a hard pointer target and terminals differ by one
        // in how they report the final column - the a358fde lesson); the thumb region sits on top
        // of the rail (later Add wins the reverse containment scan).
        var hits = new MouseHitMap();
        hits.Begin(_term.Width, h);
        // Transcript pane BACKDROP (added first = bottom of the reverse containment scan, so
        // every semantic region above wins): the drag-selection surface. Spans the transcript
        // room minus the scrollbar columns; payload carries the pane top so the release handler
        // can map physical rows back into the row snapshot.
        if (transcriptRoom > 0)
            hits.Add(new HitRegion(1, 1, transcriptRoom, Math.Max(1, _term.Width - 2 - _sideCols), MouseTargetKind.ExpandedPanel, 0));
        {
            int railEdge = _sideCols > 0 ? wrapW + 1 : _term.Width;   // the gutter column (the divider with a side pane)
            int railLeft = Math.Max(1, railEdge - 1);
            int railWidth = railEdge - railLeft + 1;
            hits.Add(new HitRegion(1, railLeft, transcriptRoom, railWidth, MouseTargetKind.ScrollBarRail, 0));
            hits.Add(new HitRegion(_frameScrollBar.Top + 1, railLeft, _frameScrollBar.Length, railWidth, MouseTargetKind.ScrollBarThumb, 0));
        }
        // Live-band component regions: map recorded live-band LINE indices through the wrap
        // extents to final physical rows (band is bottom-anchored; liveRows[k] sits at physical
        // row h - liveRows.Count + 1 + k, 1-based).
        int liveTopPhys = h - liveRows.Count + 1;
        bool MapLiveLine(int line, out int top, out int height)
        {
            top = height = 0;
            if (line < 0 || line >= liveLineStarts.Count) return false;
            var (start, count) = liveLineStarts[line];
            int first = start - liveTrimmed, last = first + count - 1;
            if (last < 0) return false;                            // fully trimmed off the top
            first = Math.Max(0, first);
            top = liveTopPhys + first;
            height = last - first + 1;
            return true;
        }
        if (_promptModalActive)
            foreach (var (line, opt) in _promptModalOptionLines)
            {
                if (MapLiveLine(line, out int top, out int height))
                    hits.Add(new HitRegion(top, 1, height, wrapW, MouseTargetKind.PromptModalOption, opt));
            }
        // Agent lanes (activity strip or dashboard rows): click = select/foreground that lane,
        // the same action the backslash-then-arrows path dispatches.
        foreach (var (line, agent) in _liveLaneLines)
        {
            if (MapLiveLine(line, out int top, out int height))
                hits.Add(new HitRegion(top, 1, height, wrapW, MouseTargetKind.AgentLane, 0, agent));
        }
        // Job dashboard rows: click = select (the arrows alias); double = o/Enter reopen,
        // dispatched by the job-view loop.
        foreach (var (line, id) in _liveJobLines)
        {
            if (MapLiveLine(line, out int top, out int height))
                hits.Add(new HitRegion(top, 1, height, wrapW, MouseTargetKind.JobRow, 0, id));
        }
        // Compose input rows: click = move the caret (the arrows alias). Payload = index into
        // _composeMeta for the clicked visual row; local column maps to a chunk offset.
        if (_inInput && !_editor.IsSearching)
            foreach (var (line, metaRow) in _composeVisible)
            {
                if (metaRow < _composeMeta.Count && MapLiveLine(line, out int top, out int height))
                    hits.Add(new HitRegion(top, 1, height, wrapW, MouseTargetKind.ComposeArea, metaRow));
            }
        // Footer badges with a command alias: model chip -> /setmodel, effort chip -> the
        // Shift+Tab mode cycle. Extents were measured on the same composed footer string; the
        // footer never wraps (Footer degrades to fit), so one physical row per badge.
        if (_footerLine >= 0 && _footerBadges.Count > 0
            && MapLiveLine(_footerLine, out int footTop, out _))
            foreach (var (col, bw, id) in _footerBadges)
                hits.Add(new HitRegion(footTop, col + 1 + _footerBadgeShift, 1, bw,
                    MouseTargetKind.FooterBadge, id == TuiComponents.BadgeModel ? 0 : 1, id));
        // Transcript entries with expandable payloads: click toggles expand/collapse (the NAV
        // Enter alias). Walk the visible window bottom-up mirroring the render walk, mapping each
        // entry's wrapped extent to physical rows; only expandable entries register.
        if (transcriptRoom > 0 && transcriptRows.Count > 0)
        {
            int transcriptTopPhys = 1 + (transcriptRoom - transcriptRows.Count);
            int skipTail = Math.Max(0, _frameScroll);
            int cursor = transcriptRows.Count + skipTail;   // rows below the current entry (window-relative bottom)
            int firstHit = VisibleStart();
            for (int e = _transcript.Count - 1; e >= firstHit && cursor > 0; e--)
            {
                var entry = _transcript[e];
                // GetFrameTotalRows(wrapW) above populated the per-entry count cache at this
                // width; falling back to a render only on a miss keeps this walk O(window).
                if (!_frameRowCountCache.TryGetValue(entry, out int count))
                    count = RenderEntryRows(entry, wrapW).Count;
                int entryBottom = cursor - 1;
                int entryTop = cursor - count;
                cursor -= count;
                if (entry.Expandable is null) continue;
                // Clip to the visible window [0, transcriptRows.Count).
                int visTop = Math.Max(0, entryTop);
                int visBottom = Math.Min(transcriptRows.Count - 1, entryBottom);
                if (visTop > visBottom) continue;
                hits.Add(new HitRegion(transcriptTopPhys + visTop, 1, visBottom - visTop + 1,
                    wrapW, MouseTargetKind.TranscriptEntry, e));
            }
        }
        AddDockHits(hits, wrapW + 2, h, r => MapLiveLine(_bandLine >= 0 ? _bandLine + 1 + r : -1, out int t, out _) ? (true, t) : (false, 0));
        _frameHits = hits;
        // Selection support: remember THIS frame's rows + pane bounds (same publish cadence as
        // the map). The overlay pass below reads the live drag state; the copy on release reads
        // the snapshot, so what you highlighted is exactly what you copy. A copy, taken before the
        // side pane's cells are appended below, so a copy never picks up the divider or the pane.
        _dragRowsSnapshot = rows.ToList();
        _dragPaneTop = 1;
        _dragPaneBottom = transcriptRoom;
        // Reverse-video overlay for the active drag selection: post-process the composed ANSI
        // rows (the NAV RenderRow inversion approach - style-safe because Invert survives the
        // row's own SGR runs and the row ends with a Reset).
        if (_dragSelecting)
        {
            // Stream selection (text-editor style): the start row from the start cell, middle rows
            // whole, the end row up to the end cell. InvertCells re-asserts the invert after every
            // embedded SGR reset (transcript rows are full of [0m runs) and maps wide chars by cell.
            var (sr, sc, er, ec) = DragSpan();
            for (int r = Math.Max(1, sr); r <= Math.Min(rows.Count, er); r++)
                rows[r - 1] = TuiMarkup.InvertCells(rows[r - 1], r == sr ? sc : 1, r == er ? ec : int.MaxValue);
        }
        // Transient copy chip: replace the footer row briefly (same slot the NAV status uses;
        // mapped through the SAME wrap-extent walk as the badge regions).
        if (_copyStatus.Length > 0)
        {
            if (MouseClock() <= _copyStatusUntil && _footerLine >= 0
                && MapLiveLine(_footerLine, out int chipTop, out _) && chipTop >= 1 && chipTop <= rows.Count)
                rows[chipTop - 1] = "  " + Ansi.Invert + " " + _copyStatus + " " + Ansi.Reset;
            else _copyStatus = "";
        }
        // Side pane: append its cells after each row's transcript/live content (padded to the layout width).
        if (_sideRows.Count > 0)
            for (int r = 0; r < rows.Count && r < _sideRows.Count; r++)
            {
                // Pad to the transcript edge, then jump to the pane's column (absolute, so a mis-measured glyph in
                // the transcript cannot shift the pane); the divider column between is the renderer's gutter.
                int pad = Math.Max(0, wrapW - TuiMarkup.Width(TuiMarkup.StripAnsi(rows[r])));
                rows[r] = rows[r] + Ansi.Reset + new string(' ', pad) + $"\u001b[{wrapW + 2}G" + TuiMarkup.ToAnsi(_sideRows[r]);
            }
        return rows;
    }

    /// <summary>Render one retained entry to physical rows at <paramref name="wrapW"/>: expanded
    /// entries get their full panel (diff or tool-result card - the same rendering NAV uses),
    /// collapsed entries their one-line summary, wrapped.</summary>
    private List<string> RenderEntryRows(Entry ent, int wrapW)
    {
        // Cached per entry (see _frameRowCache); callers copy or count the list, never mutate it.
        var (theme, bg, region, markdown) = RowStyle;
        var key = (wrapW, _cardMarkdown, theme, bg, region, markdown);
        if (_frameRowCacheKey != key) { _frameRowCache.Clear(); _frameRowCacheKey = key; }
        if (_frameRowCache.TryGetValue(ent, out var hit) && hit.Expanded == ent.Expanded) return hit.Rows;
        var rows = RenderEntryRowsUncached(ent, wrapW);
        _frameRowCache[ent] = (ent.Expanded, rows);
        return rows;
    }

    private List<string> RenderEntryRowsUncached(Entry ent, int wrapW)
    {
        if (ent.Layout is { } layout)
            return layout(wrapW).SelectMany(line => LiveRegion.WrapMarkupLine(line, wrapW)).ToList();
        if (ent.Expandable is { } x && ent.Expanded)
        {
            var panel = ent.DiffKind
                ? TuiComponents.Diff(x.Tool, x.Text, wrapW)
                : TuiComponents.ToolResultPanel(x.Tool, x.Text, x.Error, wrapW, expanded: true, markdown: _cardMarkdown);
            var outRows = new List<string>();
            foreach (var l in panel) outRows.AddRange(LiveRegion.WrapMarkupLine(l, wrapW));
            return outRows;
        }
        return LiveRegion.WrapMarkupLine(ent.Collapsed, wrapW);
    }

    private FrameScrollBar _frameScrollBar;

    /// <summary>Geometry of the last composed transcript viewport, before any terminal writes.</summary>
    internal FrameScrollBar ScrollBar => _frameScrollBar;

    // Frame-engine viewport scroll offset, in physical rows above the live tail (0 = pinned to the
    // newest content). PgUp/PgDn / Ctrl+U/Ctrl+D at the prompt adjust it; any commit/stream keeps
    // the offset (the user is reading history) until they page back to 0 or press End/Esc. Clamped
    // in ComposeFrameRows to the oldest retained row.
    private int _frameScroll;

    // True once the user has actively paged the frame viewport (Ctrl+U/D, PgUp/Dn, Ctrl+B/F) this
    // session. Gates the Esc/End snap-to-tail so a seeded startup
    // offset (a tall splash opened at its top) never swallows the first Esc.
    // Reset when the viewport returns to the live tail (snap or submit).
    private bool _userScrolled;

    /// <summary>Frame engine: scroll the viewport by <paramref name="rows"/> physical rows
    /// (positive = back in history). Returns true when the offset changed (caller repaints).</summary>
    internal bool FrameScrollBy(int rows)
    {
        if (!_engineFrame) return false;
        int prev = _frameScroll;
        _frameScroll = (int)Math.Clamp((long)_frameScroll + rows, 0, int.MaxValue);
        // Upper clamp happens in ComposeFrameRows (needs the wrapped row count). Return the actual
        // post-clamp movement so paging at the oldest boundary does not trigger redundant repaints.
        if (rows > 0) _ = ComposeFrameRows();
        // A key-driven page into history arms the Esc/End snap. A seeded startup
        // offset (CommitStartup, which bypasses this method) never sets it, so a tall splash opened
        // at its top does not swallow the first Esc.
        if (_frameScroll > 0 && _frameScroll != prev) _userScrolled = true;
        return _frameScroll != prev;
    }

    /// <summary>
    /// v0.12.4 Option A - build the viewport-bounded window of RECENT transcript, re-wrapped at the
    /// CURRENT terminal width, that a resize repaint reflows. This is the reflow: <c>_transcript</c>
    /// holds the logical markup lines (width-independent); <see cref="TuiMarkup.WrapMarkup"/> re-wraps
    /// each at the live width, so a narrow-&gt;wide (or wide-&gt;narrow) drag re-lays-out the on-screen
    /// text instead of preserving its old hard-wrap geometry. Only the last viewport-worth of entries
    /// is wrapped (older history stays in immutable native scrollback, which no terminal can reflow),
    /// so the work is bounded regardless of transcript length.
    /// </summary>
    private List<string> BuildReflowWindow()
    {
        int wrapW = Math.Max(1, Width - 1);   // never render into the last column (no soft-wrap)
        int room = Math.Max(1, Height);       // at most a viewport of transcript rows is ever visible
        var rows = new List<string>();
        // Walk entries newest-first, wrapping each at the current width, until we have a viewport's
        // worth of physical rows; then keep the freshest `room` rows. Bounded work: we stop early.
        // Use LiveRegion.WrapMarkupLine (markup -> wrapped ANSI rows) - the SAME renderer the live
        // band uses - so the reflowed transcript is real ANSI, not literal "[#RRGGBB]" markup tokens.
        // (TuiMarkup.WrapMarkup returns MARKUP slices for NAV, which re-parses them; writing those
        // straight to the terminal printed the raw tags and bloated every row's width.)
        int first = VisibleStart();
        for (int e = _transcript.Count - 1; e >= first && rows.Count < room; e--)
            rows.InsertRange(0, RenderEntryRows(_transcript[e], wrapW));
        if (rows.Count > room) rows = rows.GetRange(rows.Count - room, room);
        return rows;
    }

    /// <summary>Reflow repaint for a resize / manual redraw: re-wrap the recent transcript window at
    /// the new width and repaint it plus the live band as one bottom-anchored atomic frame.</summary>
    private void ReflowNow()
    {
        lock (MuxConsole.ConsoleLock)
            _region.ReflowRepaint(BuildReflowWindow(), BuildLiveFrame(Width));
    }

    // Last terminal size observed by the resize poll (see PollResize). -1 until first checked.
    private int _lastSeenWidth = -1;
    private int _lastSeenHeight = -1;

    /// <summary>
    /// Resize poll: called on a timer (~100ms). Detects a terminal width/height change and, when
    /// one is seen, forces a clean full repaint of the live region - the only reliable way to clear
    /// the artifacts a buffer reflow leaves on a width change (conhost + Windows Terminal both
    /// reflow already-emitted rows). No-op when the size is unchanged, during NAV (which owns the
    /// screen), or while shutting down, so it is cheap to call frequently.
    /// </summary>
    public void PollResize()
    {
        if (_shuttingDown || _navActive) return;
        if (_engineFrame && _suspended) return;   // a blocking prompt owns the terminal; defer
        // The global catalog can finish loading while the user is idle in /tools. Repaint only
        // on metadata publication; session snapshots stay fixed to their actual supplied toolset.
        if (_toolsProvider is not null && _inInput && _editor.IsToolsFilter
            && _toolsGeneration != ToolCatalog.Generation)
        {
            _toolsGeneration = ToolCatalog.Generation;
            _paletteSel = -1;
            Repaint();
        }
        // /resume hover marquee: advance the selected row's preview window one character every
        // 4th poll tick (~400ms - readable, not frantic) while the resume dropdown is live with
        // a hovered row. Zero work in every other state.
        if (_inInput && _editor.IsResumeFilter && _paletteSel >= 0 && !_suspended)
        {
            if (++_resumeMarqueeTick >= 4)
            {
                _resumeMarqueeTick = 0;
                _resumeMarqueeOffset++;
                Repaint();
            }
        }
        // A docked extension panel opened, changed or closed: repaint (the pane reads the registry on paint).
        if (Extensions.ExtensionPanels.Generation != _panelGeneration) { _panelGeneration = Extensions.ExtensionPanels.Generation; Repaint(); }
        PollTiles();
        // An extension toast just expired: one repaint removes it.
        if (_toast is not null && DateTime.UtcNow >= _toastUntil) { _toast = null; Repaint(); }
        // Mode-pulse animation: this ~100ms poll is the only steady heartbeat at an idle
        // prompt, so it drives the short post-activation breathe of the ultra/giga chip.
        // Repaints ONLY inside the pulse window (plus one settle paint when it closes);
        // outside the window this adds zero work.
        if (_modePulseUntil is { } pulseUntil)
        {
            if (DateTime.UtcNow < pulseUntil) Repaint();
            else { _modePulseUntil = null; Repaint(); }
        }
        int w = _term.Width, h = _term.Height;
        if (w == _lastSeenWidth && h == _lastSeenHeight) return;
        bool first = _lastSeenWidth < 0;
        _lastSeenWidth = w;
        _lastSeenHeight = h;
        if (first) return;        // just record the baseline on the first tick; nothing to redraw
        // Inline: v0.12.4 Option A reflow of the visible transcript window at the new width.
        // Frame: invalidate + full recomposed present at the new geometry (no reflow seam at all).
        ForcePaint();
    }

    /// <summary>
    /// Manual redraw (Ctrl+L): clear the viewport and repaint the live region from scratch,
    /// discarding any artifacts. Never cancels the turn. Safe mid-stream or at the prompt.
    /// </summary>
    public void ForceRedraw()
    {
        if (_shuttingDown || _navActive) return;
        // Re-sync the size baseline so the poll does not immediately re-fire after a manual redraw.
        _lastSeenWidth = _term.Width;
        _lastSeenHeight = _term.Height;
        ForcePaint();
    }

    /// <summary>
    /// Clear the screen (Ctrl+L, /clear): everything committed so far leaves the viewport and only the
    /// live band (footer, input) is repainted; new output starts on a clean screen. The transcript is
    /// kept, so Ctrl+G / NAV still browses the full history. Never cancels the turn.
    /// </summary>
    public void ClearScreen()
    {
        if (_shuttingDown || _navActive) return;
        FlushTableBuffer();
        FlushSettlingResult();
        FlushPendingToolCall();
        _clearedThroughSequence = _transcriptSequence;
        _promptContextAfterSequence = _transcriptSequence;   // a prompt replay must not bring them back either
        _frameScroll = 0;
        _userScrolled = false;
        InvalidateFrameRowCounts();
        _lastSeenWidth = _term.Width;
        _lastSeenHeight = _term.Height;
        if (_engineFrame) { _frame.Invalidate(); PresentFrame(); }
        else _region.ForceRepaint();
    }

    // --- bracketed paste -----------------------------------------------------

    private static readonly char[] _pasteOpenTail = { '[', '2', '0', '0', '~' };

    // Called right after an ESC was read. Probe the next queued chars for the "[200~" opener tail.
    // On a full match the chars are consumed (returns true). On any mismatch the probed keys are
    // pushed to the unget queue (replayed as normal input) and the ESC keeps its normal meaning.
    private bool TryConsumePasteOpen() => MatchTail(_pasteOpenTail);

    private bool MatchTail(char[] tail)
    {
        var probed = new List<ConsoleKeyInfo>(tail.Length);
        for (int i = 0; i < tail.Length; i++)
        {
            ConsoleKeyInfo k;
            if (_ungetq.Count > 0) k = _ungetq.Dequeue();
            else if (TryReadKeyNonBlocking(out k)) { }
            else { foreach (var p in probed) _ungetq.Enqueue(p); return false; }
            probed.Add(k);
            if (k.KeyChar != tail[i]) { foreach (var p in probed) _ungetq.Enqueue(p); return false; }
        }
        return true;
    }

    private static bool TryReadKeyNonBlocking(out ConsoleKeyInfo key)
    {
        try
        {
            if (Console.KeyAvailable) { key = Console.ReadKey(intercept: true); return true; }
        }
        catch { /* not a real console */ }
        key = default;
        return false;
    }

    private ConsoleInputPump.InputEvent DrainBracketedPaste() => ReadBracketedPaste(() =>
    {
        if (_ungetq.Count > 0) return _ungetq.Dequeue();
        return TryReadKeyNonBlocking(out var key) ? key : null;
    });

    /// <summary>Read a recognized bracketed transaction using the frame pump's parser, not timing heuristics.</summary>
    internal static ConsoleInputPump.InputEvent ReadBracketedPaste(Func<ConsoleKeyInfo?> read)
    {
        var assembler = new SgrInputAssembler(mouseTracking: false, bracketedPaste: true);
        // The legacy reader already consumed the opener; seed the same transaction state.
        foreach (char c in "\x1b[200~")
            foreach (var ignored in assembler.Feed(new ConsoleKeyInfo(c, ConsoleKey.NoName, false, false, false))) { }
        while (true)
        {
            if (read() is not { } key)
            {
                if (assembler.PendingExpired(50))
                    foreach (var ev in assembler.FlushTimeout()) return ev;
                Thread.Sleep(2); continue;
            }
            foreach (var ev in assembler.Feed(key))
            {
                // A mouse report interleaved with the legacy drain is typed, not a transaction
                // result - returning it would surface a default key to the editor. Skip it.
                if (ev.Kind == ConsoleInputPump.EventKind.Mouse) continue;
                return ev;
            }
        }
    }

    // Wheel -> scrollback bridge: step console.scrollSpeedRows rows per net notch through the SAME
    // FrameScrollBy path Ctrl+U/Ctrl+D use. Returns true when the offset changed (caller repaints).
    private bool OnWheelScroll(int netWheelDir) => WheelTile(netWheelDir) || FrameScrollBy(netWheelDir * _scrollSpeedRows);

    /// <summary>Consumer-side mouse routing: classify a pump Mouse event through the MouseHandler
    /// seam (which owns held-button state and the ButtonsEnabled gate) and dispatch it to the
    /// press/drag/release sinks. Under the <c>wheel</c> preset the sinks are gated off, so routing
    /// is a no-op - reports are tracked and swallowed exactly as before. Runs on the consuming
    /// thread (prompt loop / modal loop), never the pump thread.</summary>
    internal void RouteMouse(in ConsoleInputPump.InputEvent ev)
    {
        if (ev.Kind != ConsoleInputPump.EventKind.Mouse) return;
        if (_mouse.Classify(ev.MouseButton, ev.MouseCol, ev.MouseRow, ev.MouseRelease) is { } mev)
            lock (MuxConsole.ConsoleLock) _mouse.Dispatch(mev);
    }

    // ---- main-frame mouse hit-testing (frame engine) -----------------------------------------
    // The hit map is REBUILT by every ComposeFrameRows from the same geometry that painted the
    // rows and published by reference swap; press/drag/release handlers below hit-test against
    // the last published map. Capture semantics (hermes): press remembers the target, drag routes
    // ONLY to the capture target, release-in-region is the click; release outside cancels.
    private volatile MouseHitMap? _frameHits;

    // Prompt-modal option rows, as (live-band line index, option index) resolved per paint:
    // filled by BuildLiveFrame from the view's render, consumed by ComposeFrameRows when
    // registering hit regions. Single-threaded with painting (ConsoleLock).
    private readonly List<(int Row, int Option)> _promptModalOptionRows = new();
    private readonly List<(int Line, int Option)> _promptModalOptionLines = new();

    // Agent-lane rows (activity strip OR Agent View dashboard - mutually exclusive per frame), as
    // (live-band line index, agent name). Same per-paint lifecycle as the modal option lines.
    private readonly List<(int Row, string Agent)> _agentLaneRows = new();
    private readonly List<(int Line, string Agent)> _liveLaneLines = new();

    // Compose input-row geometry (RenderCompose): per-visual-row lead/segment/offset metadata
    // parallel to the full input render, plus which live-band lines show which meta rows.
    // Click-to-position maps (region, localCol) back to a buffer offset with this.
    private readonly List<TuiComponents.InputRowMeta> _composeMeta = new();
    private readonly List<(int Line, int MetaRow)> _composeVisible = new();

    // Footer badge extents (visible column, width, id) on the footer's live-band line, captured
    // by BuildLiveFrame from the same composition that painted the chips. Only badges with a
    // command alias are reported (model -> /setmodel, effort -> the Shift+Tab cycle).
    private readonly List<(int Col, int Width, string Id)> _footerBadges = new();
    private int _footerLine = -1;
    // Columns the footer's badges moved by when the footer sits in the compose box's top edge.
    private int _footerBadgeShift;

    // Job dashboard rows, same per-paint lifecycle as the lane lines: view-relative rows from
    // the render, then live-band line indices for region registration.
    private readonly List<(int Row, string Id)> _jobRowLines = new();
    private readonly List<(int Line, string Id)> _liveJobLines = new();

    /// <summary>Hit map of the last composed main frame (test hook; null before first compose /
    /// in inline mode, where no frame is composed).</summary>
    internal MouseHitMap? FrameHitMap => _frameHits;

    private HitRegion _mouseCapture;
    private bool _mouseCaptured;
    private int _mouseGrabOffset;   // thumb-local row at press (pi's grabOffset: no jump-center)

    // Double-click chain on main-frame targets (same contract as MouseClickTracker): two clicks
    // on the same Kind+Payload+Tag within the window make the second a DOUBLE. Injectable clock
    // so tests can cross or stay inside the window deterministically.
    internal Func<long> MouseClock = () => Environment.TickCount64;
    private int _clickChain;   // clicks so far in the active chain (0 = none; reset after a triple)
    private MouseTargetKind _lastClickKind;
    private int _lastClickPayload;
    private string? _lastClickTag;
    private int _lastClickRow, _lastClickCol;
    private long _lastClickTick;

    // Set when a dashboard-open AgentLane DOUBLE-click wants the Enter/foreground action; the
    // Agent View loop consumes it and dispatches its existing Enter path.
    private bool _pendingLaneActivate;

    /// <summary>Consume the pending lane-activate request raised by a double-click on a lane row
    /// while the Agent View dashboard is open (the Enter alias).</summary>
    internal bool TakePendingLaneActivate()
    {
        bool activate = _pendingLaneActivate;
        _pendingLaneActivate = false;
        return activate;
    }

    // Set when a FooterBadge click resolves to a slash command (model chip -> "/setmodel"): the
    // idle prompt loop consumes it and returns the command line through the normal dispatch,
    // exactly like the backslash AttachPicker path. Mid-turn badge clicks are dropped.
    private string? _pendingBadgeCommand;

    // ---- transcript drag-selection (frame engine; batch 8) ----------------------------------
    // Character-granularity drag-select-to-copy: press in the transcript pane + motion = a
    // stream selection from the press cell to the pointer cell, spanning rows like a text editor
    // (rendered as reverse-video overlay), release = copy exactly that text (TuiClipboard OSC52 +
    // shell fallback, the NAV yank pair). A release without motion is a CLICK and falls through
    // to normal click routing, so expand/collapse and drag-select coexist on the same button.
    // Inline mode never registers the backdrop - the terminal's native selection owns that plane
    // (herdr/WT convention takes precedence).
    private bool _dragSelecting;                     // motion left the press cell since press
    private int _dragAnchorRow, _dragLastRow;        // 1-based physical rows (press origin, latest)
    private int _dragAnchorCol, _dragLastCol;        // 1-based display cells (press origin, latest)
    private IReadOnlyList<string>? _dragRowsSnapshot; // the composed rows the selection indexes
    private int _dragPaneTop, _dragPaneBottom;       // inclusive physical bounds of the pane
    private string _copyStatus = "";                 // transient "copied N lines" chip (footer row)
    private long _copyStatusUntil;                   // MouseClock deadline for the chip

    /// <summary>True while a transcript drag-selection is active (test/diagnostic hook).</summary>
    internal bool DragSelecting => _dragSelecting;

    // Set when a JobRow DOUBLE-click wants the o/Enter reopen action; the job-view loop consumes
    // it and dispatches its existing Enter path.
    private bool _pendingJobActivate;

    /// <summary>Consume the pending job-activate request raised by a double-click on a job row
    /// (the o/Enter alias).</summary>
    internal bool TakePendingJobActivate()
    {
        bool activate = _pendingJobActivate;
        _pendingJobActivate = false;
        return activate;
    }

    /// <summary>Consume the pending badge command raised by a footer-badge click (null when none).</summary>
    internal string? TakePendingBadgeCommand()
    {
        var cmd = _pendingBadgeCommand;
        _pendingBadgeCommand = null;
        return cmd;
    }

    // True while routing a MID-TURN mouse event (EscapeKeyListener consuming): ScrollBar*,
    // AgentLane, and TranscriptEntry targets are honored there (scroll, lane select/open, and
    // card expand/collapse are all mid-turn keyboard actions already - wheel, backslash, Ctrl+E).
    // Compose and other targets are dropped, never deferred (replaying a stale click into the
    // next prompt would be the mouse version of the queued-Enter burst bug).
    private bool _mouseMidTurn;

    // Set when an AgentLane release wants the Agent View opened (idle prompt: ReadLineCore calls
    // AgentViewOpener; mid-turn: the listener calls its onAgents callback). The lane is already
    // Select()ed, so the view opens on the clicked lane. Consumed via TakePendingLaneOpen.
    private string? _pendingLaneOpen;

    /// <summary>Consume the pending lane-open request raised by an AgentLane click (null when
    /// none). The clicked lane is already selected on the Agent View.</summary>
    internal string? TakePendingLaneOpen()
    {
        var lane = _pendingLaneOpen;
        _pendingLaneOpen = null;
        return lane;
    }

    /// <summary>Mid-turn mouse routing (EscapeKeyListener thread, under ConsoleLock): same
    /// classify/dispatch seam as the idle path, but release actions are filtered to ScrollBar*,
    /// AgentLane, and TranscriptEntry (each already has a mid-turn keyboard twin). Returns the
    /// lane name when a lane click wants the dashboard opened (the caller owns that nested
    /// loop), else null.</summary>
    internal string? RouteMouseMidTurn(in ConsoleInputPump.InputEvent ev)
    {
        _mouseMidTurn = true;
        try
        {
            RouteMouse(ev);
            return TakePendingLaneOpen();
        }
        finally { _mouseMidTurn = false; }
    }

    private void OnMousePress(MouseEvent ev)
    {
        if (!_engineFrame) return;
        _mouseCaptured = false;
        _dragSelecting = false;
        _dragAnchorRow = _dragLastRow = ev.Row;
        _dragAnchorCol = _dragLastCol = ev.Col;
        var hits = _frameHits;
        bool found = hits is not null && hits.TryHit(ev.Row, ev.Col, out _, out _, out _);
        HitRegion hit = default; int localRow = 0;
        if (found) hits!.TryHit(ev.Row, ev.Col, out hit, out localRow, out _);
        UnfocusDockOnPress(found ? hit.Kind : null);   // click away from a docked panel = back to the prompt
        if (!found) return;
        _mouseCapture = hit;
        _mouseCaptured = true;
        _mouseGrabOffset = hit.Kind == MouseTargetKind.ScrollBarThumb ? localRow : 0;
        if (hit.Kind == MouseTargetKind.DockSash) BeginSash(hit, ev.Row);
        if (hit.Kind is not (MouseTargetKind.Tile or MouseTargetKind.TileRow or MouseTargetKind.DockedPanel)) _tileKeys = null;
        if (hit.Kind == MouseTargetKind.Tile) PressTile(hit, ev.Row, ev.Col);
    }

    private void OnMouseDrag(MouseEvent ev)
    {
        if (!_engineFrame || !_mouseCaptured) return;
        if (_mouseCapture.Kind == MouseTargetKind.Tile) { DragTile(ev.Row, ev.Col); return; }
        // Drag routes ONLY to the capture target. The thumb tracks vertical position wherever the
        // pointer drifts (standard scrollbar behavior).
        if (_mouseCapture.Kind == MouseTargetKind.ScrollBarThumb) { if (DragThumbTo(ev.Row)) Repaint(); return; }
        if (_mouseCapture.Kind == MouseTargetKind.DockSash) { if (DragSash(_mouseCapture, ev.Row, ev.Col)) Repaint(); return; }
        // Transcript pane targets (backdrop, cards, lanes): motion converts the gesture into a
        // CHARACTER SELECTION - leaving the press cell is the motion-vs-click discriminator (a
        // press+release with no motion stays a click). Works MID-TURN
        // too: the overlay is STATE applied by every compose (ticker repaints re-apply it, they
        // cannot erase it), and the copy reads the frozen row snapshot from the same compose the
        // user saw - streaming may shift rows under a long-held selection, but the selection
        // tracks physical rows exactly like every terminal's native selection does.
        bool paneTarget = _mouseCapture.Kind is MouseTargetKind.ExpandedPanel
            or MouseTargetKind.TranscriptEntry or MouseTargetKind.AgentLane;
        if (!paneTarget || TilesActive) return;   // no drag selection across tiles
        var (row, col) = DragCell(ev);
        if (!_dragSelecting && (row != _dragAnchorRow || col != _dragAnchorCol))
            _dragSelecting = true;   // first move off the press cell arms the selection
        if (_dragSelecting && (row != _dragLastRow || col != _dragLastCol))
        {
            _dragLastRow = row;
            _dragLastCol = col;
            Repaint();               // overlay tracks the pointer (diff repaint: only changed rows)
        }
    }

    /// <summary>Pointer cell clamped to the transcript pane; leaving the pane above/below snaps to
    /// the start/end of the edge row (text-editor drag semantics).</summary>
    private (int Row, int Col) DragCell(MouseEvent ev)
    {
        int bottom = Math.Max(_dragPaneTop, _dragPaneBottom);
        if (ev.Row < _dragPaneTop) return (_dragPaneTop, 1);
        if (ev.Row > bottom) return (bottom, int.MaxValue);
        return (ev.Row, Math.Max(1, ev.Col));
    }

    /// <summary>The active selection as an ordered inclusive cell span (start row/col, end row/col).</summary>
    private (int StartRow, int StartCol, int EndRow, int EndCol) DragSpan()
        => (_dragAnchorRow, _dragAnchorCol).CompareTo((_dragLastRow, _dragLastCol)) <= 0
            ? (_dragAnchorRow, _dragAnchorCol, _dragLastRow, _dragLastCol)
            : (_dragLastRow, _dragLastCol, _dragAnchorRow, _dragAnchorCol);

    private void OnMouseRelease(MouseEvent ev)
    {
        if (!_engineFrame || !_mouseCaptured) return;
        var captured = _mouseCapture;
        _mouseCaptured = false;
        if (captured.Kind == MouseTargetKind.DockSash) { EndSash(); return; }
        if (captured.Kind == MouseTargetKind.Tile) { ReleaseTile(ev.Row, ev.Col); return; }
        // Drag-selection release: copy the selected rows' visible text and END the gesture -
        // it never falls through to click routing (the motion already disambiguated intent).
        if (_dragSelecting)
        {
            _dragSelecting = false;
            (_dragLastRow, _dragLastCol) = DragCell(ev);
            CopyDragSelection();
            Repaint();
            return;
        }
        // Click = release INSIDE the capture region (a release elsewhere is a drag-cancel). The
        // thumb's action already happened live during the drag.
        bool inRegion = ev.Row >= captured.Top && ev.Row < captured.Top + captured.Height
            && ev.Col >= captured.Left && ev.Col < captured.Left + captured.Width;
        if (!inRegion) return;
        // Click chain: 1 = single (select/toggle), 2 = double (the Enter alias), 3 = triple
        // (the Apply alias where one exists). Chains on same TARGET *or* same SPOT (row + col
        // slop) - identity alone breaks when the prior click's action mutates the UI under the
        // pointer (rows shift when a card expands). Same contract as MouseClickTracker.
        long now = MouseClock();
        bool sameTarget = captured.Kind == _lastClickKind && captured.Payload == _lastClickPayload
            && string.Equals(captured.Tag, _lastClickTag, StringComparison.Ordinal);
        bool sameSpot = ev.Row == _lastClickRow && Math.Abs(ev.Col - _lastClickCol) <= MouseClickTracker.ChainColSlop;
        bool chains = _clickChain > 0 && (sameTarget || sameSpot)
            && now - _lastClickTick <= MouseClickTracker.DoubleClickWindowMs;
        _clickChain = chains ? _clickChain + 1 : 1;
        int clickCount = _clickChain;
        if (_clickChain >= 3) _clickChain = 0;
        bool isDouble = clickCount >= 2;   // for targets where 2+ shares the double action
        _lastClickKind = captured.Kind; _lastClickPayload = captured.Payload; _lastClickTag = captured.Tag;
        _lastClickRow = ev.Row; _lastClickCol = ev.Col; _lastClickTick = now;
        _clickCol = ev.Col - captured.Left;
        switch (captured.Kind)
        {
            case MouseTargetKind.TileRow:
                _sessionSel = captured.Payload;
                _tileKeys = captured.Tag;
                if (isDouble) ResumeSession(captured.Payload);
                Repaint();
                break;

            case MouseTargetKind.ScrollBarRail:
                // Rail click outside the thumb: page one viewport toward the click - the same
                // motion PgUp/PgDn dispatch (recovered 9466811 behavior, expressed as the
                // keyboard alias). Above the thumb = older content (positive rows).
                var sb = _frameScrollBar;
                if (!sb.Visible) return;
                int page = Math.Max(1, sb.TrackRows - 1);
                if (FrameScrollBy(ev.Row - 1 < sb.Top ? page : ev.Row - 1 >= sb.Top + sb.Length ? -page : 0))
                    Repaint();
                break;

            case MouseTargetKind.DockedPanel:
                // Click on a docked extension panel control: focus that panel and activate (works mid-turn).
                ClickDocked(captured);
                break;

            case MouseTargetKind.TranscriptEntry:
                // Click = the NAV Enter alias: toggle the entry's expanded panel in place. Works
                // MID-TURN too - it is the Ctrl+E alias, which already acts during streaming.
                // The second click of a double is SUPPRESSED so a double-click never
                // opens-then-instantly-closes the card.
                if (isDouble) break;
                if (captured.Payload < 0 || captured.Payload >= _transcript.Count) break;
                var ent = _transcript[captured.Payload];
                if (ent.Expandable is null) break;
                ent.Expanded = !ent.Expanded;
                InvalidateEntryRows(ent);
                Repaint();
                break;

            case MouseTargetKind.AgentLane:
                // Single click = the backslash-then-select alias: select/highlight the lane
                // (opens the dashboard when it is not up - a reversible view action). With the
                // dashboard open, a DOUBLE click is the Enter alias: foreground the lane (the
                // consumer loop dispatches its existing Enter path).
                if (captured.Tag is not { } lane) break;
                _agentView.Select(lane);
                if (_agentViewActive)
                {
                    if (isDouble) _pendingLaneActivate = true;
                    Repaint();
                }
                else _pendingLaneOpen = lane;
                break;

            case MouseTargetKind.JobRow:
                // Single click = select the job (the arrows alias); DOUBLE click = the o/Enter
                // reopen, dispatched by the job-view loop (mirrors the Agent View lane contract).
                if (captured.Tag is not { } jobId) break;
                _jobView.Select(jobId);
                if (isDouble) _pendingJobActivate = true;
                Repaint();
                break;

            case MouseTargetKind.FooterBadge:
                // Click = the badge's documented alias: model chip -> /setmodel (queued for the
                // prompt loop to submit through normal dispatch), effort chip -> the SAME
                // Shift+Tab mode cycle the keyboard uses. Mid-turn badge clicks are dropped
                // (commands cannot dispatch mid-turn).
                if (_mouseMidTurn) break;
                if (string.Equals(captured.Tag, TuiComponents.BadgeModel, StringComparison.Ordinal))
                    _pendingBadgeCommand = "/setmodel";
                else if (string.Equals(captured.Tag, TuiComponents.BadgeEffort, StringComparison.Ordinal)
                    && OnModeCycle is not null)
                {
                    try { SetEffort(OnModeCycle()); } catch { /* same guard as the keyboard path */ }
                    Repaint();
                }
                break;

            case MouseTargetKind.ComposeArea:
                // Click-to-position: map (meta row, local column) back to a DISPLAY-text offset
                // using the exact geometry that painted the row, then snap outside attachment
                // cards via the editor's existing cursor API. Mid-turn compose clicks are dropped.
                if (_mouseMidTurn) break;
                if (captured.Payload < 0 || captured.Payload >= _composeMeta.Count) break;
                var m = _composeMeta[captured.Payload];
                var disp = _editor.Display;
                // Column left of the lead = start of the chunk; beyond the chunk = its end.
                int chunkCol = Math.Clamp((ev.Col - captured.Left + 1) - 1 - _composeLeftCols - m.LeadCols, 0, m.Take);
                int displayOffset = 0;
                var segs = disp.Text.Split('\n');
                for (int s = 0; s < m.Seg && s < segs.Length; s++) displayOffset += segs[s].Length + 1;
                displayOffset += Math.Min(m.Pos + chunkCol, m.Seg < segs.Length ? segs[m.Seg].Length : 0);
                _editor.MoveCursorTo(_editor.Attachments.DisplayToRaw(_editor.Buffer, displayOffset));
                Repaint();
                break;
        }
    }

    /// <summary>Copy a completed drag selection: the cell span from <see cref="DragSpan"/>
    /// (clamped to the transcript pane) is pulled from the LAST COMPOSED row snapshot - the exact
    /// cells the overlay highlighted - ANSI-stripped to visible text, right-trimmed, and yanked
    /// through the SAME dual path as NAV's y (OSC 52 via the terminal sink + platform shell
    /// fallback). Shows a transient "copied N lines" chip in the footer slot.</summary>
    private void CopyDragSelection()
    {
        var snapshot = _dragRowsSnapshot;
        if (snapshot is null || snapshot.Count == 0) return;
        var (fromRow, fromCol, toRow, toCol) = DragSpan();
        int top = Math.Clamp(fromRow, Math.Max(1, _dragPaneTop), snapshot.Count);
        int bottom = Math.Clamp(toRow, top, Math.Min(snapshot.Count, Math.Max(top, _dragPaneBottom)));
        // Classify every selected row: strip leading gutter/tree/status chrome and trailing
        // hints, DROP decoration-only rows (borders/rules), and collapse blank runs to one -
        // the clipboard receives readable text, not a screen scrape of the frame art.
        var kept = new List<string>();
        bool lastBlank = false;
        for (int r = top; r <= bottom; r++)
        {
            string plain = TuiMarkup.StripAnsi(snapshot[r - 1]);
            var (start, end) = TuiMarkup.CellSpanToChars(plain, r == fromRow ? fromCol : 1, r == toRow ? toCol : int.MaxValue);
            string? line = TuiComponents.ClipboardText(plain, start, end);
            if (line is null) continue;                       // decoration-only: never paste it
            bool blank = line.Length == 0;
            if (blank && (lastBlank || kept.Count == 0)) continue;
            kept.Add(line);
            lastBlank = blank;
        }
        while (kept.Count > 0 && kept[^1].Length == 0) kept.RemoveAt(kept.Count - 1);
        string text = string.Join('\n', kept);
        if (text.Length == 0 || string.IsNullOrWhiteSpace(text)) return;
        TuiClipboard.CopyViaTerminal(_term, text);   // OSC 52 -> local clipboard (SSH-safe)
        TuiClipboard.CopyViaShell(text);             // fallback -> OS clipboard
        int n = bottom - top + 1;
        _copyStatus = $"copied {n} line{(n == 1 ? "" : "s")}";
        _copyStatusUntil = MouseClock() + 2500;
    }

    /// <summary>Absolute thumb drag: map the desired 0-based thumb top (pointer row minus the
    /// grab offset) back to a scroll offset by inverting the proportional-thumb placement in
    /// <see cref="FrameScrollBar.Create"/>, so the thumb lands under the pointer without
    /// jump-centering on grab. Returns true when the offset changed (caller repaints).</summary>
    private bool DragThumbTo(int termRow)
    {
        var sb = _frameScrollBar;
        if (!sb.Visible) return false;
        int travel = sb.TrackRows - sb.Length;
        if (travel <= 0) return false;
        int totalRows = GetFrameTotalRows(Width);
        int maxScroll = Math.Max(0, totalRows - sb.TrackRows);
        if (maxScroll == 0) return false;
        int top = Math.Clamp(termRow - 1 - _mouseGrabOffset, 0, travel);
        double fraction = 1.0 - (double)top / travel;
        int target = (int)Math.Round(fraction * maxScroll);
        if (target == _frameScroll) return false;
        _frameScroll = Math.Clamp(target, 0, maxScroll);
        if (_frameScroll > 0) _userScrolled = true;
        return true;
    }

    // --- input ---------------------------------------------------------------

    /// <summary>
    /// Read a line of input with a live-edited input box pinned at the bottom (raw-mode key
    /// loop). Returns the submitted text, or null on EOF/cancel (caller treats like Ctrl-C).
    /// The submitted line is echoed into scrollback so history reads naturally.
    /// </summary>
    public string? ReadLine() => ReadLineCore(ConsoleInputPump.Current);

    internal string? ReadLineCore(ConsoleInputPump? pump)
    {
        _editor.Reset();
        _draftGeneration++;
        ConsoleInputPump.IsComposing = () => _inInput && !_editor.IsSearching && !_navActive
            && !_agentViewActive && !_jobViewActive && !_workflowViewActive && !_promptModalActive;
        _pasteStatus = null; _pasteDeferred.Clear();
        _inferredPasteGuard = false; _inferredStart = -1;
        _paletteSel = -1;
        _remoteAuthors.Clear();
        _inInput = true;
        _inputReserved = false;
        if (_turnInput) SetTurnInput(false);
        if (_turnDraft is { } draft) { _editor.SetBuffer(draft); _turnDraft = null; }
        // Replay keys the mid-turn EscapeKeyListener read but did not act on (typed chars the user
        // pressed while the agent was streaming). On the frame engine they go back to the FRONT of
        // the shared input pump (the single input plane) so they are the next events this loop
        // sees; on the legacy path they go to the local unget queue as before.
        if (pump is not null)
        {
            var replay = new List<ConsoleInputPump.InputEvent>();
            EscapeKeyListener.DrainReplayEventsTo(replay);
            if (replay.Count > 0) pump.PushFront(replay);
        }
        else
        {
            EscapeKeyListener.DrainReplayTo(_ungetq);
        }
        BeginPromptContext();
        // Collapse any mid-turn live-expand panel before the idle prompt so a stale tool-result /
        // sub-agent expansion never lingers into the input frame. The block stays Ctrl+E/NAV
        // expandable from its committed collapsed line in scrollback.
        ClearExpanded();
        ConsoleInputPump.InputEvent? carry = null;
        bool prevCtrlC;
        try { prevCtrlC = Console.TreatControlCAsInput; } catch { prevCtrlC = false; }
        // PROMPT OWNERSHIP: for the lifetime of this ReadLine the prompt is the pump's only
        // consumer. The orchestrators' mid-turn EscapeKeyListener outlives its turn (its scope
        // spans the goal iteration, including this idle prompt), so without this claim both
        // loops block on the same queue and typed events round-robin between them - the
        // listener's share detoured through its replay queue and surfaced one turn late.
        if (pump is not null)
        {
            ConsoleInputPump.PromptActive = true;
            Share.RemoteInput.BeginPrompt();   // share guests may type only while this prompt is open
            // Close the entry race: a key the listener stole AFTER the replay-drain above but
            // BEFORE the claim landed would otherwise sit in its replay queue until the NEXT
            // prompt. Re-drain now that the listener is standing down.
            var replay = new List<ConsoleInputPump.InputEvent>();
            EscapeKeyListener.DrainReplayEventsTo(replay);
            if (replay.Count > 0) pump.PushFront(replay);
        }
        try
        {
            // The pump owns TreatControlCAsInput for its lifetime; only the legacy path manages it here.
            try { if (pump is null) Console.TreatControlCAsInput = true; } catch { /* ignore */ }
            if (pump is not null)
            {
                _terminalPaste = new TerminalPasteProtocol(s => { _term.Write(s); _term.Flush(); }, ReceiveTerminalPayload);
                _terminalPaste.Start();
            }
            Repaint();

            while (true)
            {
                if (PastePending)
                {
                    FinishPasteIfReady();
                    if (PastePending)
                    {
                        ConsoleInputPump.InputEvent pending = default;
                        bool got = _pasteTask is null && TakeDeferred(out pending, protocolOnly: true);
                        if (!got && pump is not null) got = pump.TryTake(out pending, 40);
                        if (pump is null)
                        {
                            pending = default;
                            if (Console.KeyAvailable) { pending = ConsoleInputPump.InputEvent.OfKey(Console.ReadKey(true)); got = true; }
                            else Thread.Sleep(20);
                        }
                        if (got)
                        {
                            if (pending.Kind == ConsoleInputPump.EventKind.Terminal && _pasteTask is null)
                                HandleTerminalPaste(pending.PasteText ?? "");
                            else if (pending.Kind == ConsoleInputPump.EventKind.Key &&
                                (pending.Key.Key == ConsoleKey.Escape || (pending.Key.Key == ConsoleKey.C && pending.Key.Modifiers.HasFlag(ConsoleModifiers.Control))))
                                CancelPendingPaste();
                            else if (pending.Kind == ConsoleInputPump.EventKind.Mouse) { /* stale click during a paste transaction: drop, never replay */ }
                            else if (_pasteDeferred.Count < 65536) _pasteDeferred.AddLast(pending);
                            else { CancelPendingPaste(); _pasteStatus = "Paste backlog limit reached; paste again in smaller chunks."; }
                        }
                        if (pump?.Disposed == true) return null;
                        Repaint(); continue;
                    }
                    Repaint();
                }
                if (carry is null && TakeDeferred(out var deferred)) { carry = deferred; }
                ConsoleKeyInfo key;
                if (carry is not null)
                {
                    // A non-wheel event stashed while coalescing a wheel burst / draining a paste.
                    var cv = carry.Value; carry = null;
                    if (cv.Kind == ConsoleInputPump.EventKind.Terminal) { HandleTerminalPaste(cv.PasteText ?? ""); continue; }
                    if (cv.Kind == ConsoleInputPump.EventKind.Wheel)
                    {
                        if (_editor.Attachments.Focused) { _editor.Attachments.ScrollBy(-cv.WheelDir * 3); Repaint(); }
                        else if (_engineFrame && cv.WheelDir != 0 && OnWheelScroll(cv.WheelDir)) Repaint();
                        continue;
                    }
                    if (cv.Kind == ConsoleInputPump.EventKind.InferredPaste)
                    { ApplyInferredPaste(cv.PasteText ?? ""); Repaint(); continue; }
                    if (cv.Kind == ConsoleInputPump.EventKind.Paste)
                    {
                        BeginTextPaste(cv.PasteText ?? ""); Repaint();
                        continue;
                    }
                    if (cv.Kind == ConsoleInputPump.EventKind.Mouse)
                    {
                        RouteMouse(cv);
                        if (TakePendingLaneOpen() is not null && AgentViewOpener is { } laneOpen1 && laneOpen1()) Repaint();
                        if (TakePendingBadgeCommand() is { } badgeCmd1) { _inInput = false; return badgeCmd1; }
                        continue;
                    }
                    key = cv.Key;
                }
                else if (_ungetq.Count > 0) { key = _ungetq.Dequeue(); }
                else if (pump is not null)
                {
                    // FRAME ENGINE - single input plane: the pump is the ONLY stdin reader; this
                    // loop consumes typed events. Mouse reports are reassembled upstream into Wheel
                    // events (no byte of one can ever surface here as text), explicit paste transactions
                    // arrive whole as Paste events, and a bare/Alt ESC is already classified.
                    ConsoleInputPump.InputEvent ev;
                    while (true)
                    {
                        // Share guests allowed to type feed the draft from their own queue (never the pump).
                        if (DrainRemoteInput() is { } remoteLine) return remoteLine;
                        if (TakeInjectedLine() is { } injected) return injected;
                        if (RunOpenPanels(pump)) { Repaint(); continue; }
                        if (Speech.SpeechCommand.IsActive)
                        {
                            // /speech live: poll so spoken requests (injected lines) and the indicator animate between keys.
                            if (pump.TryTake(out ev, 66)) break;
                            Repaint();
                            if (!Speech.SpeechCommand.IsActive) Repaint();
                            continue;
                        }
                        if (Voice.VoiceSession.IsActive)
                        {
                            // dictation on: poll so the loop services transcript injects, voice-driven
                            // submits, and the indicator animation between keys (~30 fps).
                            bool changed = DrainVoice(out var submitted);
                            if (submitted is not null) return submitted;
                            if (pump.TryTake(out ev, 33)) break;
                            if (changed) Repaint();
                            if (!Voice.VoiceSession.IsActive) Repaint();   // voice off: restore caret
                            continue;
                        }
                        // A background thread (e.g. a /share join request) is waiting for the
                        // user's answer: the idle prompt owns the pump, so it hosts the modal.
                        if (BackgroundAskPump is { } bgAsk && bgAsk(true)) { Repaint(); continue; }
                        // Bounded take, not blocking-forever: a transition-race key the listener
                        // hands back via PushFront lands in the FRONT lane, which TryTake only
                        // checks on entry - an infinite block on the inner queue would strand it.
                        // Poll faster while a guest can type so remote keystrokes feel live.
                        if (!pump.TryTake(out ev, Share.RemoteInput.TypistCount > 0 ? 15 : 100))
                        {
                            if (pump.Disposed)
                            {
                                // Pump torn down: behave like a cancel.
                                _inInput = false;
                                HandBack();
                                return null;
                            }
                            continue;
                        }
                        break;
                    }
                    switch (ev.Kind)
                    {
                        case ConsoleInputPump.EventKind.Terminal:
                            HandleTerminalPaste(ev.PasteText ?? ""); Repaint(); continue;
                        case ConsoleInputPump.EventKind.Wheel:
                        {
                            // Coalesce a wheel burst into ONE net scroll + ONE repaint.
                            int net = ev.WheelDir;
                            while (pump.TryTake(out var nx, 0))
                            {
                                if (nx.Kind == ConsoleInputPump.EventKind.Wheel) { net += nx.WheelDir; continue; }
                                carry = nx; break;
                            }
                            if (_editor.Attachments.Focused) { _editor.Attachments.ScrollBy(-net * 3); Repaint(); }
                            else if (_engineFrame && net != 0 && OnWheelScroll(net)) Repaint();
                            continue;
                        }
                        case ConsoleInputPump.EventKind.InferredPaste:
                            ApplyInferredPaste(ev.PasteText ?? ""); Repaint(); continue;
                        case ConsoleInputPump.EventKind.Paste when DockFocused:
                            HandleDockPaste(ev.PasteText ?? ""); Repaint(); continue;
                        case ConsoleInputPump.EventKind.Paste:
                        {
                            string pasted = ev.PasteText ?? string.Empty;
                            BeginTextPaste(pasted);
                            Repaint();
                            continue;
                        }
                        case ConsoleInputPump.EventKind.Mouse:
                            RouteMouse(ev);
                            // A lane click at the idle prompt opens the Agent View on that lane
                            // (the backslash alias; the lane is already selected).
                            if (TakePendingLaneOpen() is not null && AgentViewOpener is { } laneOpen && laneOpen()) Repaint();
                            // A model-badge click submits its command through normal dispatch
                            // (the AttachPicker pattern - ReadLine returns the line).
                            if (TakePendingBadgeCommand() is { } badgeCmd) { _inInput = false; return badgeCmd; }
                            continue;
                    }
                    key = ev.Key;
                }
                else if (Voice.VoiceSession.IsActive)
                {
                    // dictation on: poll instead of blocking so the loop can service transcript
                    // injects, voice-driven submits, and the indicator animation between keys.
                    ConsoleKeyInfo? polled = null;
                    int frame = 0;
                    while (true)
                    {
                        // Drain voice work first so dictation lands even while no key arrives.
                        bool changed = DrainVoice(out var submitted);
                        if (submitted is not null) return submitted;
                        try { if (Console.KeyAvailable) { polled = Console.ReadKey(intercept: true); break; } }
                        catch (InvalidOperationException)
                        {
                            _inInput = false;
                            HandBack();
                            return Console.ReadLine();
                        }
                        // ~10 fps indicator animation while listening/hearing/transcribing.
                        if (changed || (++frame % 3) == 0) Repaint();
                        Thread.Sleep(33);
                        if (!Voice.VoiceSession.IsActive)
                        {
                            Repaint();   // voice turned off elsewhere - restore the normal caret
                            break;
                        }
                    }
                    if (polled is null) continue;
                    key = polled.Value;
                }
                else if (_win32Mouse)
                {
                    // Windows console host with mouse records active: a BLOCKING Console.ReadKey
                    // would discard mouse events while waiting, so poll the Win32 input queue
                    // instead - mouse records dispatch immediately, keydowns flow through
                    // the adapter's own native-key translation. 10ms idle sleep keeps the poll
                    // negligible (same cadence as the voice loop). Mouse records are fed through the
                    // shared MouseHandler seam; wheel -> FrameScrollBy (scrollSpeedRows per notch).
                    ConsoleKeyInfo? gotKey = null;
                    int netWheel = 0;   // coalesce a wheel burst into ONE net scroll + ONE repaint
                    while (true)
                    {
                        if (Win32ConsoleInput.TryReadEvent(out var wev))
                        {
                            if (wev.HasKey) { gotKey = wev.Key; break; }
                            if (wev.IsMouse && _mouse.Classify(wev.Button, wev.X, wev.Y, wev.Release) is { } mev)
                            {
                                netWheel += _mouse.Dispatch(mev);
                                continue;   // keep draining the burst; repaint once below
                            }
                            // No-op record: if a wheel burst just ended, flush its single repaint now.
                            if (netWheel != 0 && OnWheelScroll(netWheel)) Repaint();
                            netWheel = 0;
                            continue;
                        }
                        // Queue empty for now: flush any pending wheel repaint, then idle-poll.
                        if (netWheel != 0 && OnWheelScroll(netWheel)) Repaint();
                        netWheel = 0;
                        Thread.Sleep(10);
                    }
                    // A key arrived mid-burst: flush the accumulated scroll before handling it.
                    if (netWheel != 0 && OnWheelScroll(netWheel)) Repaint();
                    key = gotKey.Value;
                }
                else
                {
                    try { key = Console.ReadKey(intercept: true); }
                    catch (InvalidOperationException)
                    {
                        // stdin not a real console (shouldn't happen in TUI) - fall back.
                        _inInput = false;
                        HandBack();
                        return Console.ReadLine();
                    }
                }

                // Bracketed paste (DECSET 2004) - LEGACY path only: on the frame engine the pump
                // reassembles pastes upstream and delivers them as Paste events above.
                if (pump is null && _bracketedPaste && key.KeyChar == '\u001b' && TryConsumePasteOpen())
                {
                    var pasted = DrainBracketedPaste();
                    if (pasted.Kind == ConsoleInputPump.EventKind.InferredPaste)
                    { ApplyInferredPaste(pasted.PasteText ?? ""); Repaint(); continue; }
                    if (pasted.Kind == ConsoleInputPump.EventKind.Paste)
                    {
                        BeginTextPaste(pasted.PasteText ?? "");
                        Repaint();
                        continue;
                    }
                    key = pasted.Key; // Explicit cancellation keeps its normal editor meaning.
                }

                // Ctrl+] while sharing: take typing away from every guest (host hotkey, never text).
                if (TryRevokeGuestTyping(key)) { Repaint(); continue; }
                // Docked extension panels: F6 moves the keyboard into them; while focused they get every key.
                // Tiles (opt-in): bound tile actions, F6 between tiles, and the focused tile's keys.
                if (HandleTileKey(key))
                {
                    Repaint();
                    if (TakePendingBadgeCommand() is { } resume) { _inInput = false; return resume; }
                    continue;
                }
                if (key.Key == ConsoleKey.F6 && CycleDockFocus(key.Modifiers.HasFlag(ConsoleModifiers.Shift))) { Repaint(); continue; }
                if (HandleDockKey(key)) { Repaint(); continue; }

                // Uncertain legacy input may only stage a draft. An explicit non-newline chord sends;
                // a delayed pasted newline cannot silently dispatch a paragraph.
                if (_inferredPasteGuard && !_editor.Attachments.Focused && key.Key == ConsoleKey.Enter
                    && (key.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt | ConsoleModifiers.Shift)) == 0)
                {
                    ApplyInferredPaste("\n"); // Plain Enter is literal while the uncertain transaction is guarded.
                    Repaint(); continue;
                }
                if (_inferredPasteGuard && (key.Key == ConsoleKey.F4 || (key.Key == ConsoleKey.Enter && key.Modifiers.HasFlag(ConsoleModifiers.Control))))
                { _inferredPasteGuard = false; key = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false); }


                // Reverse-incremental history search (Ctrl+R, readline/bash style). While active it
                // OWNS every keystroke: printable keys refine the query, Ctrl+R steps to older
                // matches, Enter accepts+submits, Esc accepts into the buffer, Ctrl+C/Ctrl+G cancel.
                if (_editor.IsSearching)
                {
                    var rs = _editor.SearchFeed(key);
                    switch (rs)
                    {
                        case ReverseSearchSignal.AcceptAndSubmit:
                        {
                            string line = _editor.Buffer;
                            if (!RemoteSubmitAllowed(line)) { Repaint(); continue; }
                            _editor.Remember(line);
                            _inInput = false;
                            _pendingGap = false;
                            EchoDraft(line);
                            return line;
                        }
                        case ReverseSearchSignal.Accept:
                        case ReverseSearchSignal.Cancel:
                            _paletteSel = -1;
                            Repaint();
                            continue;
                        case ReverseSearchSignal.Redraw:
                        default:
                            Repaint();
                            continue;
                    }
                }

                // `/paste` + Enter is a shortcut for the host's clipboard. A guest-typed `/paste` must hit the
                // guest-draft check instead (refused + cleared), or Enter would stream the host's clipboard.
                if (key.Key == ConsoleKey.Enter && _remoteAuthors.Count > 0
                    && _editor.Buffer.Trim().Equals("/paste", StringComparison.OrdinalIgnoreCase)
                    && !RemoteSubmitAllowed(_editor.Buffer))
                { Repaint(); continue; }
                if (KeyBinds.Matches(KeyAction.Paste, key)
                    || (key.Key == ConsoleKey.Enter && _editor.Buffer.Trim().Equals("/paste", StringComparison.OrdinalIgnoreCase)))
                {
                    if (key.Key == ConsoleKey.Enter) _editor.SetBuffer("");
                    BeginClipboardPaste(); Repaint(); continue;
                }
                if (KeyBinds.Matches(KeyAction.UndoAttachment, key) && _editor.UndoAttachment())
                { Repaint(); continue; }
                if (_editor.Attachments.HandleKey(key, _editor.RemoveRange)) { Repaint(); continue; }

                // Ctrl+R at the prompt: enter reverse-incremental history search. No-op (falls
                // through) when there is no history yet, so the key is never silently swallowed.
                if (KeyBinds.Matches(KeyAction.Search, key) && _editor.History.Count > 0)
                {
                    _editor.BeginReverseSearch();
                    if (_editor.IsSearching) { _paletteSel = -1; Repaint(); continue; }
                }

                // Palette navigation intercept: when an autocomplete preview is open, Up/Down
                // move the highlighted candidate (instead of browsing command history), and
                // Enter on a highlighted row accepts it (instead of submitting the line). Tab
                // always accepts. This is the bridge toward full vim-style nav.
                //
                // EXCEPTION: when the buffer holds a line just RECALLED from history (e.g. a
                // previously-run slash command), Up/Down must keep browsing history rather than be
                // captured by the palette - otherwise history gets stuck the moment a recalled entry
                // starts with '/'. The palette re-engages as soon as the recalled line is edited.
                if (PaletteOpen && !_editor.RecalledFromHistory)
                {
                    if (key.Key == ConsoleKey.UpArrow)   { MovePaletteSelection(-1); Repaint(); continue; }
                    if (key.Key == ConsoleKey.DownArrow) { MovePaletteSelection(+1); Repaint(); continue; }
                    if (key.Key == ConsoleKey.Enter && _paletteSel >= 0)
                    {
                        AcceptCompletion();
                        _paletteSel = -1;
                        Repaint();
                        continue;
                    }
                }

                // Up/Down while the Ctrl+T TaskBoard strip is open AND the input buffer is empty:
                // scroll the board's windowed task list instead of browsing command history, so a
                // long board's lower tasks become reachable. Only consumes the key when the strip
                // actually scrolled (more rows than the window); otherwise falls through to normal
                // history nav. Closed board / non-empty buffer => arrows behave exactly as before.
                if (_taskBoardVisible && _editor.IsEmpty
                    && (key.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt | ConsoleModifiers.Shift)) == 0)
                {
                    if (key.Key == ConsoleKey.UpArrow && ScrollTaskBoard(-1)) continue;
                    if (key.Key == ConsoleKey.DownArrow && ScrollTaskBoard(+1)) continue;
                    if (key.Key == ConsoleKey.PageUp && ScrollTaskBoard(-TaskBoardWindow)) continue;
                    if (key.Key == ConsoleKey.PageDown && ScrollTaskBoard(+TaskBoardWindow)) continue;
                }

                // Ctrl+E at the prompt: when sub-agents are live (e.g. a /background or /swarm
                // panel), target THAT live panel - expand/collapse it in place like the mid-turn
                // EscapeKeyListener path - so the running panel can be closed from the prompt
                // instead of falling into the transcript NAV overlay. Otherwise open the NAV overlay
                // on the most-recent large tool result, pre-expanded (reversible). Falls through to
                // the editor's emacs Ctrl+E (end-of-line) when neither applies.
                if (KeyBinds.Matches(KeyAction.Expand, key))
                {
                    if (_subAgents.Count > 0 && OnSubAgentExpand is { } expandSub)
                    {
                        expandSub();
                        Repaint();
                        continue;
                    }
                    if (_transcript.Any(e => e.Expandable is not null))
                    {
                        ExpandLastBlock();
                        Repaint();
                        continue;
                    }
                }

                // Ctrl+G at the prompt: open the transcript / expand view unconditionally - a
                // secondary affordance to Esc-on-empty for users whose terminal binds Esc to
                // cancel-the-turn. Opens NAV focused on the latest expandable block if one exists,
                // else the plain transcript overlay. Never cancels.
                if (KeyBinds.Matches(KeyAction.View, key))
                {
                    if (!ExpandLastBlock()) EnterNavMode();
                    Repaint();
                    continue;
                }

                // Ctrl+L at the prompt: clear the screen (history stays in Ctrl+G). Does not cancel or submit.
                if (KeyBinds.Matches(KeyAction.Redraw, key))
                {
                    ClearScreen();
                    continue;
                }

                // Frame engine only: page a REAL viewport over the retained transcript - the frame
                // engine's replacement for the native scrollback the alt screen forfeits. Binds
                // MIRROR the standard NAV pager so muscle memory carries over: Ctrl+U/Ctrl+D step
                // by console.scrollSpeedRows rows (default 1), Ctrl+B/Ctrl+F = full page, PgUp/PgDn
                // = full page (fallback), and Esc/End snap back to the live tail while paged. A tiny fixed-size passive marker
                // moves in the reserved last column to show position. Inline mode ignores all of
                // these
                // (native scrollback already works there). Ctrl+U keeps its kill-to-start editing
                // role whenever the input buffer is non-empty - paging only owns it on an empty
                // buffer, same as the Esc-opens-NAV convention.
                if (_engineFrame)
                {
                    bool ctrlMod = (key.Modifiers & ConsoleModifiers.Control) != 0;
                    int full = Math.Max(1, Height - 2);
                    int delta = 0;
                    if (key.Key == ConsoleKey.PageUp || (ctrlMod && key.Key == ConsoleKey.B)) delta = full;
                    else if (key.Key == ConsoleKey.PageDown || (ctrlMod && key.Key == ConsoleKey.F)) delta = -full;
                    else if (ctrlMod && key.Key == ConsoleKey.U && _editor.Buffer.Length == 0) delta = _scrollSpeedRows;
                    else if (ctrlMod && key.Key == ConsoleKey.D && _editor.Buffer.Length == 0) delta = -_scrollSpeedRows;
                    else if (_userScrolled && _frameScroll > 0 && (key.Key == ConsoleKey.End || key.Key == ConsoleKey.Escape))
                    {
                        _frameScroll = 0;
                        _userScrolled = false;
                        Repaint();
                        continue;
                    }
                    if (delta != 0)
                    {
                        if (FrameScrollBy(delta)) Repaint();
                        continue;
                    }
                }

                // Ctrl+T at the prompt: toggle the team TaskBoard strip (v0.12.0 M2). No-op visual
                // when no team board is active. Does not cancel or submit.
                if (KeyBinds.Matches(KeyAction.TaskBoard, key))
                {
                    ToggleTaskBoard();
                    Repaint();
                    continue;
                }

                // Backslash at the prompt opens the Agent View dashboard - but ONLY when it is the
                // FIRST char (empty buffer), so the user can still type a literal '\\' mid-line.
                // No-op fall-through (insert the char) when no agents are running or the opener is
                // unset, so the key is never silently swallowed. Mirrors the mid-turn '\\' path.
                if (key.KeyChar == '\\' && _editor.IsEmpty && (key.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) == 0)
                {
                    if (AgentViewOpener is { } open && open()) { Repaint(); continue; }
                    // No live sub-agents to foreground: offer the detached-session picker. If it
                    // yields an /attach command, submit it as the line so the menu's /attach
                    // dispatch re-enters that parked session.
                    if (AttachPicker is { } pick && pick() is { } attachCmd)
                    {
                        _inInput = false;
                        return attachCmd;
                    }
                    // else: fall through and insert '\\' as a normal character.
                }

                var sig = _editor.Feed(key);
                // Any buffer/cursor edit invalidates the highlighted candidate (the filtered
                // list just changed); a fresh preview starts with nothing highlighted.
                if (sig == LineEditSignal.Continue) _paletteSel = -1;
                switch (sig)
                {
                    case LineEditSignal.Submit:
                    {
                        string line = _editor.Buffer;
                        // Enter on an empty (or blank) box sends nothing: callers read "" as quit. /qc and /qm
                        // still quit; Ctrl+D (Eof) still returns null.
                        if (string.IsNullOrWhiteSpace(line)) { _editor.Reset(); Repaint(); break; }
                        // A draft a share guest typed into stays guest-authored: same policy on host submit.
                        if (!RemoteSubmitAllowed(line)) { Repaint(); break; }
                        return SubmitDraft(line);
                    }
                    case LineEditSignal.Cancel:
                        _inInput = false;
                        HandBack();
                        return null;
                    case LineEditSignal.Eof:
                        _inInput = false;
                        HandBack();
                        return null;
                    case LineEditSignal.ModeCycle:
                        if (OnModeCycle is not null)
                        {
                            try { SetEffort(OnModeCycle()); } catch { /* ignore */ }
                        }
                        break;
                    case LineEditSignal.Complete:
                        AcceptCompletion();
                        _paletteSel = -1;
                        Repaint();
                        break;
                    case LineEditSignal.ModeChanged:
                        // Vim Insert<->Normal toggle: repaint so the mode badge/prompt updates.
                        _paletteSel = -1;
                        Repaint();
                        break;
                    case LineEditSignal.NavEnter:
                        // Normal-mode scroll chord: browse the retained transcript in a NAV
                        // overlay, then resume input where we left off.
                        EnterNavMode();
                        Repaint();
                        break;
                    case LineEditSignal.Continue:
                        // Coalesce repaints: when more keys are already queued (fast typing,
                        // held key, or a paste), skip the repaint and let the next iteration
                        // process the buffered key - only the LAST key in the burst triggers a
                        // paint. This is the key fix for multiline-input lag, where each
                        // keystroke would otherwise force a full wrapped-frame re-render.
                        // Under the pump, stdin is drained into the pump's queue almost
                        // instantly, so Console.KeyAvailable is ~always false - the pump's
                        // PendingCount is the real backlog signal (KeyQueued() here broke
                        // coalescing entirely and repainted per keystroke).
                        if (!(pump is not null ? pump.PendingCount > 0 : KeyQueued())) Repaint();
                        break;
                    case LineEditSignal.Ignored:
                    default:
                        break;
                }
            }
        }
        finally
        {
            ConsoleInputPump.IsComposing = null;
            CancelPendingPaste(discardQueued: true);
            _terminalPaste?.Stop(); _terminalPaste = null;
            _inInput = false;
            if (pump is not null) { ConsoleInputPump.PromptActive = false; Share.RemoteInput.EndPrompt(); }
            try { Console.TreatControlCAsInput = prevCtrlC; } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// Drain queued voice transcripts into the line editor and honor a pending voice submit.
    /// MUST run on the input thread (mutates the editor). Returns true when the buffer changed;
    /// when a submit fires with a non-empty buffer, <paramref name="submitted"/> carries the line
    /// exactly as the Enter path would return it (echoed + remembered) and ReadLine returns it.
    /// </summary>
    private bool DrainVoice(out string? submitted)
    {
        submitted = null;
        bool changed = _voiceDirty;
        _voiceDirty = false;
        while (_voiceInject.TryDequeue(out var text))
        {
            // Separate from existing content with a space, like the web app's mic append.
            if (!_editor.IsEmpty && !_editor.Buffer.EndsWith(' ') && !_editor.Buffer.EndsWith('\n'))
                _editor.InsertText(" ");
            _editor.InsertText(text);
            changed = true;
        }
        if (_voiceSubmit)
        {
            _voiceSubmit = false;
            string line = _editor.Buffer.Trim();
            if (line.Length > 0)
            {
                if (!RemoteSubmitAllowed(line)) return true;   // guest-typed draft refused (cleared + noticed)
                _editor.Remember(line);
                _inInput = false;
                _pendingGap = false;
                EchoDraft(line);
                submitted = line;
                return true;
            }
        }
        return changed;
    }

    /// <summary>True when more console key events are already buffered (fast typing / paste /
    /// held key). Used to coalesce repaints so a burst of input renders once, not per keystroke -
    /// the fix for laggy multiline editing. Safe-guards against non-console stdin.</summary>
    private static bool KeyQueued()
    {
        try { return Console.KeyAvailable; }
        catch { return false; }
    }

    /// <summary>Resolve a workspace-relative file path (as shown in the @-file autocomplete) to
    /// its absolute form so the committed @reference is unambiguous to the agent. Falls back to
    /// the input unchanged if resolution fails.</summary>
    private static string ToAbsoluteWorkspacePath(string relative)
    {
        try
        {
            var root = PlatformContext.WorkspaceRoot;
            var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, relative.Replace('/', System.IO.Path.DirectorySeparatorChar)));
            return full;
        }
        catch { return relative; }
    }

    /// <summary>True when an autocomplete preview is currently open (and thus arrow keys
    /// should drive its selection rather than command history).</summary>
    private bool PaletteOpen => (_inInput || _turnInput) && (_editor.IsAtFilter || _editor.IsSkillsFilter
        || _editor.IsToolsFilter || _editor.IsAgentFilter || _editor.IsResumeFilter || _editor.IsSlashFilter
        || _editor.IsTilesFilter && TileCompletions(_editor.Buffer).Count > 0);

    /// <summary>The ranked candidate list backing the currently open preview (empty if none).</summary>
    private IReadOnlyList<string> PaletteCandidates()
    {
        if (_editor.IsAtFilter)    return TuiComponents.RankFiles(_editor.AtFilter, _files);
        if (_editor.IsSkillsFilter) return TuiComponents.RankSkills(_editor.SkillsFilter, _skills);
        if (_editor.IsToolsFilter)  return ToolCatalog.Rank(_editor.ToolsFilter, CurrentTools.Entries).Select(t => t.Name).ToList();
        if (_editor.IsAgentFilter)  return TuiComponents.RankAgents(_editor.AgentFilter, _agents);
        if (_editor.IsTilesFilter)  return TileCompletions(_editor.Buffer).Select(c => c.Text).ToList();
        if (_editor.IsResumeFilter) return TuiComponents.RankSessions(_editor.ResumeFilter, _sessions);
        if (_editor.IsSlashFilter)  return TuiComponents.RankCommands(_editor.SlashFilter, _paletteEntries).Select(e => e.Cmd).ToList();
        return Array.Empty<string>();
    }

    /// <summary>Move the highlighted palette candidate by <paramref name="delta"/> (wraps within
    /// the visible 8-row window). No-op when no preview is open. Returns true if it consumed the key.</summary>
    private bool MovePaletteSelection(int delta)
    {
        if (!PaletteOpen) return false;
        int count = PaletteCandidates().Count;   // full list - the preview window scrolls to follow
        if (count == 0) { _paletteSel = -1; return true; }
        int next = _paletteSel < 0 ? (delta > 0 ? 0 : count - 1) : _paletteSel + delta;
        // wrap around the whole list (top<->bottom)
        if (next < 0) next = count - 1;
        if (next >= count) next = 0;
        _paletteSel = next;
        return true;
    }

    /// <summary>
    /// Accept the highlighted (or, when none highlighted, the top) autocomplete candidate for
    /// the active input context. Resolves which live list is showing - @file / /skill / /resume /
    /// command palette - and applies the replacement into the editor buffer. No-op when nothing
    /// is completable.
    /// </summary>
    private void AcceptCompletion()
    {
        int sel = _paletteSel;
        // @-file reference: replace the current @token with the chosen fuzzy match.
        if (_editor.IsAtFilter)
        {
            var cands = TuiComponents.RankFiles(_editor.AtFilter, _files);
            var pick = Pick(cands, sel) ?? TuiComponents.TopFileMatch(_editor.AtFilter, _files);
            // Insert the ABSOLUTE path on selection so the agent knows exactly where the file
            // lives (the autocomplete preview shows relative paths to save space, but the
            // committed reference must be unambiguous regardless of the agent's working dir).
            if (pick is not null) _editor.ReplaceCurrentToken("@" + ToAbsoluteWorkspacePath(pick));
            return;
        }
        // /skill[s] <filter>: complete to "/skill <name>".
        if (_editor.IsSkillsFilter)
        {
            var cands = TuiComponents.RankSkills(_editor.SkillsFilter, _skills);
            var pick = Pick(cands, sel);
            if (pick is not null) _editor.SetBuffer($"/skill {pick}");
            return;
        }
        // /tools <filter>: choose metadata for a follow-up listing, never invoke the tool.
        if (_editor.IsToolsFilter)
        {
            var candidates = ToolCatalog.Rank(_editor.ToolsFilter, CurrentTools.Entries).Select(t => t.Name).ToList();
            var pick = Pick(candidates, sel);
            if (pick is not null) _editor.SetBuffer($"/tools {pick}");
            return;
        }
        // /agent <filter>: complete to "/agent <name>" (the best match when nothing is highlighted).
        if (_editor.IsAgentFilter)
        {
            var pick = Pick(TuiComponents.RankAgents(_editor.AgentFilter, _agents), sel);
            if (pick is not null) _editor.SetBuffer($"/agent {pick}");
            return;
        }
        // /tiles and /extensions: complete the word being typed; the space leads to the next one.
        if (_editor.IsTilesFilter)
        {
            var pick = Pick(TileCompletions(_editor.Buffer).Select(c => c.Text).ToList(), sel);
            if (pick is not null) _editor.SetBuffer($"{_editor.Buffer.Split(' ', 2)[0]} {pick} ");
            return;
        }
        // /resume <filter>: complete to "/resume <id>".
        if (_editor.IsResumeFilter)
        {
            var cands = TuiComponents.RankSessions(_editor.ResumeFilter, _sessions);
            var pick = Pick(cands, sel);
            if (pick is not null) _editor.SetBuffer($"/resume {pick}");
            return;
        }
        // bare slash command: complete to the chosen (or best-ranked) command, so "/age" ->
        // "/agent", not "/swarm" (whose description contains "multi-agent"). Commands that take
        // an inline argument get a trailing space (ready for the arg); arg-less commands are
        // completed bare, because the dispatcher exact-matches and "/agent " != "/agent".
        if (_editor.IsSlashFilter)
        {
            var cands = TuiComponents.RankCommands(_editor.SlashFilter, _paletteEntries).Select(e => e.Cmd).ToList();
            var pick = Pick(cands, sel) ?? TuiComponents.TopCommandMatch(_editor.SlashFilter, _paletteEntries);
            if (pick is not null)
                _editor.SetBuffer(TuiCommands.TakesArgument(pick) ? pick + " " : pick);
        }
    }

    /// <summary>The highlighted candidate when <paramref name="sel"/> is a valid index, else the
    /// first candidate, else null.</summary>
    private static string? Pick(IReadOnlyList<string> cands, int sel)
    {
        if (cands.Count == 0) return null;
        if (sel >= 0 && sel < cands.Count) return cands[sel];
        return cands[0];
    }

    /// <summary>
    /// Enter the vim transcript-NAV overlay: a scrollable viewport over the retained transcript
    /// rendered in the live region. Runs its own key loop (j/k + arrows, Ctrl+D/U half-page,
    /// Ctrl+F/B + PgUp/PgDn full-page, g/G + Home/End to ends, q/Esc/i to exit). NAV is only
    /// ever entered from the idle input prompt (agent not streaming), so there is no concurrent
    /// writer to the screen and no render race. On exit the editor returns to Insert mode and
    /// the normal input frame repaints.
    /// </summary>
    /// <summary>
    /// Enter the vim transcript-NAV overlay: a scrollable viewport over the retained transcript
    /// with a MOVABLE CURSOR. j/k (+ arrows) move the cursor through entries (view scrolls to
    /// follow); the focused entry is highlighted. When the cursor sits on an expandable tool
    /// result, Ctrl+E or Enter toggles its full panel open/closed in place (reversible). Other
    /// keys: Ctrl+D/U half-page, Ctrl+F/B + PgUp/PgDn full-page, g/G + Home/End to ends,
    /// q/Esc/i to exit. NAV is only entered from the idle prompt, so there is no render race.
    /// </summary>
    /// <param name="focusEntry">Entry index to place the cursor on at entry (-1 = last).</param>
    private void EnterNavMode(int focusEntry = -1)
    {
        if (_transcript.Count == 0) return;

        // Mark the overlay active so the (possibly concurrent, mid-turn) streaming/commit path
        // defers its physical writes while NAV owns the screen. Cleared in the finally below.
        _navActive = true;

        // Build the flat DISPLAY-line list + a per-line owning-entry map, expanding open entries
        // into their full panels. Rebuilt whenever an entry is toggled. Returned lines are MARKUP;
        // the cursor model strips them to plain text for unambiguous column/selection math.
        (List<string> Disp, List<int> Owner) Build()
        {
            var disp = new List<string>();
            var owner = new List<int>();
            for (int e = 0; e < _transcript.Count; e++)
            {
                var ent = _transcript[e];
                if (ent.Expandable is { } x && ent.Expanded)
                {
                    var panel = ent.DiffKind
                        ? TuiComponents.Diff(x.Tool, x.Text, Width)
                        : TuiComponents.ToolResultPanel(x.Tool, x.Text, x.Error, Width, expanded: true, markdown: _cardMarkdown);
                    foreach (var l in panel) { disp.Add(l); owner.Add(e); }
                }
                else
                {
                    // Wrap long prose rows to the viewport so they are fully readable in NAV
                    // (expanded tool panels are already pre-wrapped to Width by ToolResultPanel;
                    // unexpandable prose was emitted as one long row and clipped at the edge).
                    foreach (var wl in ent.Layout is { } layout
                        ? layout(Math.Max(1, Width - 1)).SelectMany(line => TuiMarkup.WrapMarkup(line, Math.Max(1, Width - 1)))
                        : TuiMarkup.WrapMarkup(ent.Collapsed, Math.Max(1, Width - 1)))
                    { disp.Add(wl); owner.Add(e); }
                }
            }
            if (disp.Count == 0) { disp.Add(""); owner.Add(0); }
            return (disp, owner);
        }

        int FirstLineOf(List<int> owner, int e)
        {
            for (int i = 0; i < owner.Count; i++) if (owner[i] == e) return i;
            return Math.Max(0, owner.Count - 1);
        }

        var (disp, owner) = Build();
        var model = new NavCursorModel(disp);
        int startEntry = focusEntry >= 0 ? focusEntry
            : (_navSavedEntry >= 0 && _navSavedEntry < _transcript.Count ? _navSavedEntry : -1);
        if (startEntry >= 0) model.SeekRow(FirstLineOf(owner, startEntry));
        else model.Bottom();

        int top = 0;
        int navClickRow = -1;   // physical row of the last mouse press (press+release same row = click)
        int navLastClickLine = -1;      // model line of the last completed click (double-click chain)
        bool navChainArmed = false;
        long navLastClickTick = 0;
        string status = "";   // transient status line (e.g. "copied N chars")
        // Last-painted physical rows (ANSI) for diff repaint - only changed rows are rewritten,
        // so moving the cursor does NOT clear+redraw the whole screen (kills the flicker). null
        // until the first full paint; reset to force a full repaint after a resize/expand.
        List<string>? lastRows = null;

        // Render one transcript row to a full-width ANSI string at the current model state: the
        // styled markup is preserved (color is NOT lost - we parse spans and re-emit their SGR),
        // and the cursor cell + any visual selection are overlaid with reverse-video on top of the
        // underlying style. Padded to terminal width so a diff-rewrite fully overwrites the prior
        // row with no residue.
        string RenderRow(int r)
        {
            var sb = new System.Text.StringBuilder();
            var spans = TuiMarkup.Parse(model.DisplayLine(r));
            int col = 0;
            int rowCap = Math.Max(1, _term.Width - 1);   // never render into the last column
            // One SGR per run: re-emit only when the cell's style changes (span edge, cursor cell,
            // selection edge). Per-character SGR+Reset made a styled row ~20x larger on the wire.
            string open = "";
            foreach (var span in spans)
            {
                string sgr = span.Style.ToAnsi();
                foreach (char ch in span.Text)
                {
                    if (col >= rowCap) break;
                    bool sel = model.InSelection(r, col);
                    bool cur = r == model.Row && col == model.Col;
                    string want = sel || cur ? Ansi.Invert : sgr;
                    if (!string.Equals(want, open, StringComparison.Ordinal))
                    {
                        if (open.Length > 0) sb.Append(Ansi.Reset);
                        sb.Append(want);
                        open = want;
                    }
                    sb.Append(ch);
                    col++;
                }
                if (col >= rowCap) break;
            }
            if (open.Length > 0) sb.Append(Ansi.Reset);
            // Cursor parked just past the last char: show an inverted space.
            if (model.Row == r && model.Col >= col) { sb.Append(Ansi.Invert).Append(' ').Append(Ansi.Reset); col++; }
            // Pad to width-1 (never touch the last column) - combined with AutoWrapOff this
            // guarantees the row cannot wrap and strand a stray line below the footer.
            int cap = Math.Max(1, _term.Width - 1);
            int pad = Math.Max(0, cap - col);
            if (pad > 0) sb.Append(new string(' ', pad));
            return sb.ToString();
        }

        // Diff repaint into the ALT SCREEN: compute every visible row's ANSI, compare against what
        // is already on screen, and rewrite ONLY the rows that changed (cursor-addressed). The
        // status/help rows are likewise only redrawn when their text changes. No full clear, so the
        // view does not flicker as the cursor moves.
        void Paint()
        {
            int viewH = Math.Max(1, _term.Height - 2);   // rows for transcript; 2 for status+help
            if (model.Row < top) top = model.Row;
            else if (model.Row >= top + viewH) top = model.Row - viewH + 1;
            int maxTop = Math.Max(0, model.LineCount - viewH);
            if (top > maxTop) top = maxTop;
            if (top < 0) top = 0;

            // Build the desired physical rows: viewH transcript rows + 1 help + 1 status.
            var rows = new List<string>(viewH + 2);
            int endLine = Math.Min(model.LineCount, top + viewH);
            for (int r = top; r < endLine; r++) rows.Add(RenderRow(r));
            while (rows.Count < viewH) rows.Add(new string(' ', _term.Width)); // blank filler rows

            var ent = _transcript[owner[Math.Clamp(model.Row < owner.Count ? model.Row : owner.Count - 1, 0, owner.Count - 1)]];
            string expandHint = ent.Expandable is not null
                ? (ent.Expanded ? "ctrl+e/enter collapse  " : "ctrl+e/enter expand  ")
                : "";
            string selHint = model.Select switch
            {
                NavSelect.Char => "[char-select] y copy  Esc clear  ",
                NavSelect.Line => "[line-select] y copy  Esc clear  ",
                _ => "v char-sel  V line-sel  ",
            };
            string help = $"{Ansi.Invert} NAV {Ansi.Reset} "
                + $"{model.Row + 1}/{model.LineCount}  hjkl/arrows move  ctrl+d/u page  g/G ends  "
                + expandHint + selHint + "ctrl+q close";
            rows.Add(help);
            rows.Add(status.Length > 0 ? status : "");

            var sb = new System.Text.StringBuilder();
            if (lastRows is null || lastRows.Count != rows.Count)
            {
                // First paint (or geometry changed): full clear + draw, then record.
                sb.Append(Ansi.ClearScreen).Append(Ansi.Home);
                for (int i = 0; i < rows.Count; i++)
                    sb.Append(Ansi.MoveTo(i + 1, 1)).Append(rows[i]);
            }
            else
            {
                // Diff: rewrite only the rows whose ANSI changed.
                for (int i = 0; i < rows.Count; i++)
                    if (!string.Equals(rows[i], lastRows[i], StringComparison.Ordinal))
                        sb.Append(Ansi.MoveTo(i + 1, 1)).Append(Ansi.EraseLine).Append(rows[i]);
            }
            lastRows = rows;
            if (sb.Length > 0) { _term.Write(sb.ToString()); _term.Flush(); }
        }

        bool prevCtrlC;
        try { prevCtrlC = Console.TreatControlCAsInput; } catch { prevCtrlC = false; }
        try
        {
            try { Console.TreatControlCAsInput = true; } catch { /* ignore */ }
            _region.HideCursor();
            // In frame mode the FrameRenderer already OWNS the alternate screen, so NAV must not
            // nest another EnterAltScreen (?1049h is not a stack - a later single LeaveAltScreen
            // would then pop us to the primary buffer while the frame renderer still believed it
            // owned the alt screen). NAV just paints over the shared alt screen and, on exit,
            // invalidates the frame so it fully redraws. Inline mode enters/leaves as before.
            if (!_engineFrame) _term.Write(Ansi.EnterAltScreen);
            _term.Write(Ansi.AutoWrapOff);   // full-width rows must not wrap (kills the stray line below the footer)
            _term.Write(Ansi.HideCursor);
            Paint();

            while (true)
            {
                ConsoleKeyInfo key;
                var navPump = ConsoleInputPump.Current;
                if (navPump is not null)
                {
                    // Single input plane: the pump is the only stdin reader. Wheel events scroll
                    // the NAV cursor (a bonus over the legacy keyboard-only overlay); pastes are
                    // swallowed (there is no text field in NAV).
                    while (true)
                    {
                        if (!navPump.TryTake(out var nv, 200)) continue;
                        if (nv.Kind == ConsoleInputPump.EventKind.Wheel)
                        {
                            if (nv.WheelDir > 0) model.MoveUp(); else model.MoveDown();
                            Paint();
                            continue;
                        }
                        if (nv.Kind == ConsoleInputPump.EventKind.Mouse)
                        {
                            // Single click = SeekRow to the clicked transcript line (the hjkl
                            // alias); DOUBLE click on the same line = the existing NAV Enter
                            // (expand/collapse the card); DRAG across rows = the Shift+V line
                            // selection through the SAME NavCursorModel machinery (anchor at the
                            // press row, cursor follows the pointer; release keeps the selection
                            // so y copies it - or the next click clears it). Keyboard v/V and
                            // mouse therefore share one selection model and cannot conflict.
                            // NAV paints rows 1..viewH from `top`, so physical row r shows model
                            // line top + r - 1.
                            int navViewHNow = Math.Max(1, _term.Height - 2);
                            int ModelLine(int mouseRow) => Math.Clamp(top + mouseRow - 1, 0, model.LineCount - 1);
                            if (!nv.MouseRelease && (nv.MouseButton & 0x20) == 0x20 && navClickRow > 0
                                && nv.MouseRow != navClickRow)
                            {
                                // Motion with the button held, off the press row: arm/extend a
                                // LINE selection anchored at the press row.
                                if (model.Select != NavSelect.Line)
                                {
                                    model.SeekRow(ModelLine(navClickRow));
                                    model.ToggleSelect(NavSelect.Line);
                                }
                                model.SeekRow(ModelLine(Math.Clamp(nv.MouseRow, 1, navViewHNow)));
                                Paint();
                                continue;
                            }
                            if (!nv.MouseRelease && (nv.MouseButton & 0x20) == 0) navClickRow = nv.MouseRow;
                            else if (nv.MouseRelease && model.Select == NavSelect.Line && navClickRow > 0
                                && nv.MouseRow != navClickRow)
                            {
                                // Drag release: selection stays active for y (or Esc to clear).
                                navClickRow = -1;
                                continue;
                            }
                            else if (nv.MouseRelease && navClickRow == nv.MouseRow)
                            {
                                navClickRow = -1;
                                int navViewH = Math.Max(1, _term.Height - 2);
                                int line = top + nv.MouseRow - 1;
                                if (nv.MouseRow >= 1 && nv.MouseRow <= navViewH && line >= 0 && line < model.LineCount)
                                {
                                    long navNow = MouseClock();
                                    bool navDouble = navChainArmed && line == navLastClickLine
                                        && navNow - navLastClickTick <= MouseClickTracker.DoubleClickWindowMs;
                                    navChainArmed = !navDouble;
                                    if (!navDouble) { navLastClickLine = line; navLastClickTick = navNow; }
                                    if (model.Select != NavSelect.None) model.ClearSelect();   // click = new position, drops a stale selection
                                    model.SeekRow(line);
                                    if (navDouble)
                                    {
                                        key = new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
                                        break;
                                    }
                                    Paint();
                                }
                            }
                            else if (nv.MouseRelease) navClickRow = -1;
                            continue;
                        }
                        if (nv.Kind != ConsoleInputPump.EventKind.Key) continue;
                        key = nv.Key; break;
                    }
                }
                else
                {
                    try { key = Console.ReadKey(intercept: true); }
                    catch (InvalidOperationException) { break; }
                }
                bool ctrl = (key.Modifiers & ConsoleModifiers.Control) != 0;
                bool shift = (key.Modifiers & ConsoleModifiers.Shift) != 0;
                int viewH = Math.Max(1, _term.Height - 2);
                int half = Math.Max(1, viewH / 2);
                status = "";

                // Match printable shortcuts by CHARACTER first, ConsoleKey second: under the
                // buttons preset the terminal delivers printables as VT text with VirtualKey 0
                // (the 2026-09-13 VT-printable reflex), so bare ConsoleKey.X tests silently die
                // there. EVERY letter binding below carries both forms; KeyChar owns the case.
                if (key.KeyChar is 'q' or 'i' || key.Key == ConsoleKey.Q || key.Key == ConsoleKey.Escape || key.Key == ConsoleKey.I)
                {
                    // Esc/q exits; but if a selection is active, Esc first clears it (vim-like).
                    if (key.Key == ConsoleKey.Escape && model.Select != NavSelect.None) { model.ClearSelect(); Paint(); continue; }
                    break;
                }
                else if (key.KeyChar == 'j' || key.Key == ConsoleKey.J || key.Key == ConsoleKey.DownArrow) model.MoveDown();
                else if (key.KeyChar == 'k' || key.Key == ConsoleKey.K || key.Key == ConsoleKey.UpArrow)   model.MoveUp();
                else if (key.KeyChar == 'h' || key.Key == ConsoleKey.H || key.Key == ConsoleKey.LeftArrow) model.MoveLeft();
                else if (key.KeyChar == 'l' || key.Key == ConsoleKey.L || key.Key == ConsoleKey.RightArrow) model.MoveRight();
                else if (ctrl && key.Key == ConsoleKey.D) model.Page(half);
                else if (ctrl && key.Key == ConsoleKey.U) model.Page(-half);
                else if ((ctrl && key.Key == ConsoleKey.F) || key.Key == ConsoleKey.PageDown) model.Page(viewH);
                else if ((ctrl && key.Key == ConsoleKey.B) || key.Key == ConsoleKey.PageUp)   model.Page(-viewH);
                else if (key.Key == ConsoleKey.Home) model.LineStart();
                else if (key.Key == ConsoleKey.End)  model.LineEnd();
                else if (key.KeyChar == 'g' || (key.Key == ConsoleKey.G && !shift)) model.Top();
                else if (key.KeyChar == 'G' || (key.Key == ConsoleKey.G && shift))  model.Bottom();
                else if (key.KeyChar == 'v' || (key.Key == ConsoleKey.V && !shift)) model.ToggleSelect(NavSelect.Char);
                else if (key.KeyChar == 'V' || (key.Key == ConsoleKey.V && shift))  model.ToggleSelect(NavSelect.Line);
                else if (key.KeyChar is 'y' or 'Y' || key.Key == ConsoleKey.Y)
                {
                    string text = model.SelectedText();
                    if (text.Length > 0)
                    {
                        TuiClipboard.CopyViaTerminal(_term, text);   // OSC 52 -> local clipboard
                        TuiClipboard.CopyViaShell(text);             // fallback -> OS clipboard
                        model.ClearSelect();
                        int chars = text.Length;
                        status = $"{Ansi.Invert} copied {chars} char{(chars == 1 ? "" : "s")} {Ansi.Reset}";
                    }
                    else status = "(nothing selected - press v then move, then y)";
                }
                else if ((ctrl && key.Key == ConsoleKey.E) || key.Key == ConsoleKey.Enter)
                {
                    int e = owner[Math.Clamp(model.Row, 0, owner.Count - 1)];
                    var ent2 = _transcript[e];
                    if (ent2.Expandable is null) { Paint(); continue; }
                    ent2.Expanded = !ent2.Expanded;
                    InvalidateEntryRows(ent2);
                    (disp, owner) = Build();
                    model.Load(disp);
                    model.SeekRow(FirstLineOf(owner, e));   // stay on the toggled card, no top-snap
                    Paint();
                    continue;
                }
                else continue;
                Paint();
            }

            // Remember where the cursor was (as an entry index) so the next NAV open restores it.
            _navSavedEntry = owner[Math.Clamp(model.Row, 0, owner.Count - 1)];
            // Leaving NAV: collapse all entries again (keep live scrollback compact) and return to
            // Insert mode at the live input prompt.
            // Only entries that were actually expanded change geometry; a plain open/close keeps
            // every cached row (re-rendering the whole transcript here made NAV exit O(history)).
            foreach (var e in _transcript)
                if (e.Expanded) { e.Expanded = false; InvalidateEntryRows(e); }
        }
        finally
        {
            // Restore the primary screen buffer (scrollback intact) and repaint one fresh live
            // frame reflecting everything that streamed/committed (deferred) while NAV was open.
            _term.Write(Ansi.AutoWrapOn);
            // Inline mode pops back to the primary buffer; frame mode STAYS on the shared alt
            // screen (the frame renderer owns it) and force-invalidates so the deferred stream/
            // commit history that accrued while NAV was open is fully redrawn on the next present.
            if (_engineFrame) _frame.Invalidate();
            else _term.Write(Ansi.LeaveAltScreen);
            try { Console.TreatControlCAsInput = prevCtrlC; } catch { /* ignore */ }
            _navActive = false;
            Repaint();
        }
    }

    /// <summary>
    /// Clear the live region and hand the terminal back cleanly (cursor shown, no residue).
    /// Called before any blocking external prompt, mode switch, or exit. Idempotent.
    /// </summary>
    public void Suspend() { FlushSettlingResult(); FlushPendingToolCall(); HandBack(); }

    /// <summary>Mark the transcript boundary for context produced by the next submitted command or
    /// turn. A subsequent bare text prompt can replay only that newly-produced context after frame
    /// mode leaves the alternate screen.</summary>
    internal void BeginPromptContext() => _promptContextAfterSequence = _transcriptSequence;

    /// <summary>Frame-mode bridge for a blocking bare Spectre text prompt. Leaves the alternate
    /// screen, then writes transcript entries committed since the current prompt-context watermark
    /// onto the restored primary buffer before Spectre draws its input line. This preserves lists
    /// and explanatory panels from commands such as /setmodel, /swap and /provider. Inline mode is
    /// identical to Suspend().</summary>
    public void SuspendForPrompt()
    {
        FlushSettlingResult();
        FlushPendingToolCall();
        HandBack();
        if (!_engineFrame) return;

        var replay = new List<string>();
        foreach (var entry in _transcript)
        {
            if (entry.Sequence <= _promptContextAfterSequence) continue;
            replay.AddRange(RenderEntryRows(entry, Width));
        }
        _promptContextAfterSequence = _transcriptSequence;
        if (replay.Count == 0) return;
        int maxReplayRows = Math.Max(20, Height * 4);
        if (replay.Count > maxReplayRows)
        {
            replay = replay.GetRange(replay.Count - maxReplayRows + 1, maxReplayRows - 1);
            replay.Insert(0, TuiMarkup.ToAnsi($"[{TuiComponents.Dim}]… earlier prompt context omitted[/]"));
        }

        var sb = new System.Text.StringBuilder();
        sb.Append(Ansi.AutoWrapOff);
        // Each replayed row is framed CR..CRLF: the leading \r returns to column 0 (the cursor is
        // wherever the restored primary buffer left it after HandBack), EraseLine clears the row, and
        // the trailing \r\n prevents column drift/stair-stepping on stacks where LF is not implicitly
        // CR+LF (raw ssh/tmux, some VT passthrough).
        foreach (var row in replay) sb.Append('\r').Append(Ansi.EraseLine).Append(row).Append("\r\n");
        sb.Append(Ansi.AutoWrapOn);
        _term.Write(sb.ToString());
        _term.Flush();
    }

    /// <summary>
    /// Full teardown for process exit / mode switch: clear the live region, show the cursor.
    /// Idempotent and exception-safe so it is safe on ProcessExit / CancelKeyPress.
    /// </summary>
    public void Shutdown()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        _pasteCancellation?.Cancel();
        try { _terminalPaste?.Stop(); } catch { }
        try { if (_bracketedPaste) { _term.Write(Ansi.BracketedPasteOff); _term.Flush(); } } catch { /* ignore */ }
        try { HandBack(); } catch { /* ignore */ }
    }
}
