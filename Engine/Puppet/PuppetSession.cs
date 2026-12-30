using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace MuxSwarm.Engine.Puppet;

/// <summary>The outcome of one action, as text for the model.</summary>
internal sealed record PuppetResult(bool Done, string Message);

/// <summary>The outcome of a batch: per-action lines, a change summary, the screenshot taken after it, and the element
/// view (UI Automation) when the host has one.</summary>
internal sealed record PuppetBatchResult(IReadOnlyList<PuppetResult> Steps, string Summary, PuppetShot? Shot, string Elements = "")
{
    /// <summary>The text the model reads (the image travels separately).</summary>
    public string Text()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < Steps.Count; i++) sb.Append(i + 1).Append(". ").AppendLine(Steps[i].Message);
        sb.Append(Summary);
        if (Elements.Length > 0) sb.Append('\n').Append(Elements);
        return sb.ToString();
    }
}

/// <summary>
/// One Puppet session: the controlled screen area, the safety gate, the "user input wins" pause, the stop switch,
/// the stale-target guard and the action log. Every action goes Check -> user-idle -> stale guard -> Perform -> log,
/// with no approval prompts (turning Puppet on hands the agent control). Actions are serialized. The host does the OS work; this class owns the rules.
/// </summary>
internal sealed class PuppetSession : IDisposable
{
    /// <summary>Puppet pauses while the user touched mouse or keyboard within this many ms.</summary>
    internal const int UserQuietMs = 3000;
    /// <summary>Most actions in one batch.</summary>
    internal const int MaxBatch = 16;
    /// <summary>Poll step (ms) while waiting for the screen to react after an action.</summary>
    internal const int SettleStepMs = 50;
    /// <summary>A window straddling monitors moves the view only once this share of it is on another monitor.</summary>
    internal const double SwitchShare = 0.75;

    private readonly IPuppetHost _host;
    private readonly PuppetGate _gate;
    private readonly string? _logPath;
    private readonly int _maxEdge;
    private readonly int _settleMs;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private int _actions;
    private string _monitor;             // auto | primary | all | N (config, or the model's puppet_screenshot choice)
    private int _viewIndex = -1;         // the monitor in view in auto mode (-1 = not picked yet)
    private PuppetShot? _last;           // what the model last saw (its frame maps every action planned on it)
    private PuppetPixels? _baselineCapture;  // the screen right before the latest input (baseline for wait_for change)
    private PuppetWindow _lastForeground; // the window in front when it saw it
    private IReadOnlyList<PuppetElement>? _elements; // the element view the model last saw (null = none / no UI tree)

    /// <summary>Test seam: sleep used by waits (tests replace it to run instantly).</summary>
    internal Action<int> Sleep = Thread.Sleep;

    /// <summary>Test seam: the spoken pause before a send or delete; returns true when it ran out, false when Puppet was
    /// stopped meanwhile (the user said stop, pressed the hotkey or Esc).</summary>
    internal Func<int, CancellationToken, bool> Pause = (ms, stop) =>
    {
        try { return !stop.WaitHandle.WaitOne(ms); }
        catch (ObjectDisposedException) { return false; }   // /puppet off disposes the session right after stopping it
    };

    private int _failedBatches;   // failed batches in a row (stuck detection for the voice)

    /// <summary>The area Puppet looks at now (virtual-screen pixels): one monitor, or every monitor with <c>all</c>.</summary>
    public ScreenRect Area { get; private set; }

    /// <summary>The monitors under <see cref="Area"/> (the border goes on these).</summary>
    public IReadOnlyList<ScreenRect> Controlled { get; private set; } = [];

    /// <summary>The frame of the area in view now. Actions map with the frame of the screenshot they were planned on
    /// (<see cref="PuppetShot.Frame"/>), not with this.</summary>
    public PuppetFrame Frame { get; private set; } = null!;

    /// <summary>The area in view for the model, e.g. <c>Monitor 2 of 3 (2560x1440)</c>.</summary>
    public string View { get; private set; } = "";

    /// <summary>Fires when the session is stopped (hotkey, /puppet off, Esc cancelling the turn).</summary>
    public CancellationToken Stopped => _stop.Token;

    /// <summary>Why it stopped, once stopped.</summary>
    public string? StopReason { get; private set; }

    /// <summary>Actions performed so far.</summary>
    public int ActionCount => _actions;

    /// <summary>Title of the window that was in front at the last screenshot.</summary>
    public string? LastForegroundTitle => _last is null ? null : _lastForeground.Title;

    /// <param name="logPath">JSONL action log (null = no log).</param>
    public PuppetSession(IPuppetHost host, PuppetConfig cfg, PuppetGate gate, string? logPath)
    {
        _host = host;
        _gate = gate;
        _logPath = logPath;
        _maxEdge = cfg.MaxEdge;
        _settleMs = Math.Clamp(cfg.SettleMs, 0, 5000);
        _monitor = string.IsNullOrWhiteSpace(cfg.Monitor) ? "auto" : cfg.Monitor.Trim().ToLowerInvariant();
        ResolveView(force: true);
        _host.StopRequested += OnHotkey;
    }

    /// <summary>
    /// The area for <paramref name="monitor"/>: <c>all</c> = the bounding box of every monitor, <c>primary</c> = the first,
    /// <c>N</c> = the N-th (1-based). Unknown values fall back to <c>all</c>. (<c>auto</c> is resolved by the session.)
    /// </summary>
    internal static (ScreenRect Area, IReadOnlyList<ScreenRect> Controlled) ResolveArea(IReadOnlyList<ScreenRect> monitors, string? monitor)
    {
        if (monitors.Count == 0) throw new InvalidOperationException("no monitors found");
        var m = (monitor ?? "all").Trim().ToLowerInvariant();
        if (m == "primary") return (monitors[0], [monitors[0]]);
        if (int.TryParse(m, out int n) && n >= 1 && n <= monitors.Count) return (monitors[n - 1], [monitors[n - 1]]);
        int l = monitors.Min(r => r.Left), t = monitors.Min(r => r.Top);
        int rgt = monitors.Max(r => r.Left + r.Width), b = monitors.Max(r => r.Top + r.Height);
        return (new ScreenRect(l, t, rgt - l, b - t), monitors);
    }

    /// <summary>
    /// The monitor to look at in <c>auto</c> mode: the one holding most of <paramref name="window"/> (the window in front),
    /// else the one under <paramref name="cursor"/>, else <paramref name="current"/> (else the primary). Hysteresis: while
    /// the window still touches the <paramref name="current"/> monitor, the view moves only once at least
    /// <see cref="SwitchShare"/> of it is on another one, so a window straddling an edge does not flip the view.
    /// </summary>
    internal static int PickMonitor(IReadOnlyList<ScreenRect> monitors, ScreenRect? window, (int X, int Y)? cursor, int current)
    {
        bool hasCurrent = current >= 0 && current < monitors.Count;
        if (window is { } w)
        {
            var overlap = monitors.Select(m => Overlap(m, w)).ToArray();
            long total = overlap.Sum();
            if (total > 0)
            {
                int best = Array.IndexOf(overlap, overlap.Max());
                if (hasCurrent && overlap[current] > 0 && overlap[best] < total * SwitchShare) return current;
                return best;
            }
        }
        if (cursor is { } c)
            for (int i = 0; i < monitors.Count; i++)
                if (monitors[i].Contains(c.X, c.Y)) return i;
        return hasCurrent ? current : 0;
    }

    private static long Overlap(ScreenRect a, ScreenRect b)
    {
        long w = Math.Min(a.Left + a.Width, b.Left + b.Width) - Math.Max(a.Left, b.Left);
        long h = Math.Min(a.Top + a.Height, b.Top + b.Height) - Math.Max(a.Top, b.Top);
        return w > 0 && h > 0 ? w * h : 0;
    }

    /// <summary>
    /// Switch what Puppet looks at (the <c>puppet_screenshot</c> <c>monitor</c> argument): <c>auto</c>, <c>primary</c>,
    /// <c>all</c> or a 1-based monitor number. Returns an error for anything else (the view stays as it was).
    /// </summary>
    public string? SetMonitor(string monitor)
    {
        var m = (monitor ?? "").Trim().ToLowerInvariant();
        lock (_lock)
        {
            int count = _host.Monitors.Count;
            bool ok = m is "auto" or "primary" or "all" || (int.TryParse(m, out int n) && n >= 1 && n <= count);
            if (!ok) return $"there is no monitor \"{monitor}\": use auto, primary, all or 1-{count}";
            _monitor = m;
            _viewIndex = -1;
            ResolveView(force: true);
            return null;
        }
    }

    /// <summary>Pick the area in view now (auto: follow the window in front) and move the border when it changed.</summary>
    private PuppetFrame ResolveView(bool force = false)
    {
        var monitors = _host.Monitors;
        if (monitors.Count == 0) throw new InvalidOperationException("no monitors found");
        ScreenRect area;
        IReadOnlyList<ScreenRect> controlled;
        string view;
        if (_monitor == "auto")
        {
            ScreenRect? window = null;
            try
            {
                var fg = _host.Foreground();
                // Mux's own window (the terminal it runs in) does not pull the view: the model never acts there.
                if (fg.Handle != 0 && !_host.IsMuxProcess(fg.Pid)) window = _host.WindowBounds(fg.Handle);
            }
            catch { }
            (int, int)? cursor = null;
            try { cursor = _host.Cursor(); } catch { }
            _viewIndex = PickMonitor(monitors, window, cursor, _viewIndex);
            area = monitors[_viewIndex];
            controlled = [area];
            view = monitors.Count > 1 ? $"Monitor {_viewIndex + 1} of {monitors.Count} ({area.Width}x{area.Height})" : "";
        }
        else
        {
            (area, controlled) = ResolveArea(monitors, _monitor);
            int n = monitors.ToList().IndexOf(area);
            view = monitors.Count == 1 ? ""
                : controlled.Count > 1 ? $"All {monitors.Count} monitors ({area.Width}x{area.Height})"
                : $"Monitor {n + 1} of {monitors.Count} ({area.Width}x{area.Height})";
        }
        if (force || area != Area || Frame is null)
        {
            Area = area;
            Frame = PuppetFrame.For(area, _maxEdge);
            View = view;
            var old = Controlled;
            Controlled = controlled;
            if (!_stop.IsCancellationRequested && (force || !old.SequenceEqual(controlled))) _host.ShowBorder(Controlled, true);
        }
        return Frame;
    }

    /// <summary>The frame the model planned on (its last screenshot), else the one in view.</summary>
    private PuppetFrame PlanFrame => _last?.Frame ?? Frame;

    /// <summary>Capture <paramref name="frame"/> as a shot (PNG encoded later, on first use).</summary>
    private PuppetShot Shoot(PuppetFrame frame, string view)
    {
        long t0 = _clock.ElapsedMilliseconds, ts = Stopwatch.GetTimestamp();
        var px = _host.Capture(frame);
        return new PuppetShot(px, frame, view) { CapturedAtMs = t0, CaptureMs = Stopwatch.GetElapsedTime(ts).TotalMilliseconds };
    }

    /// <summary>A fresh screenshot of the area in view; remembered as what the model saw (and the window in front then).</summary>
    public PuppetShot Capture()
    {
        lock (_lock) return CaptureLocked();
    }

    /// <summary>A fresh capture of the area the model last saw (its frame and monitor, not the one in view now), for a
    /// zoom: the region is in that screenshot's coordinates. Does not become what the model saw, so the plan frame and the
    /// stale-target baseline stay as they were.</summary>
    public PuppetShot CaptureForZoom()
    {
        lock (_lock) return _last is { } last ? Shoot(last.Frame, last.View) : CaptureLocked();
    }

    /// <summary>A fresh screenshot plus the element view of the window in front (empty when the host has no UI tree).</summary>
    public (PuppetShot Shot, string Elements) CaptureWithElements()
    {
        lock (_lock)
        {
            var shot = CaptureLocked();
            return (shot, ReadElements(out _) is { } now ? PuppetUi.List(now, shot.Frame) : "");
        }
    }

    /// <summary>
    /// A screenshot that does NOT become what the model saw (live mode's background watcher: most of these frames are never
    /// sent). Pixels only: the PNG is encoded when the frame is actually sent. Call <see cref="Saw"/> with it once it is
    /// sent, so the stale-target guard compares against the frame the model really has, not one taken behind its back.
    /// </summary>
    public (PuppetShot Shot, PuppetWindow Front) Peek()
    {
        lock (_lock)
        {
            var shot = Shoot(ResolveView(), View);
            PuppetWindow front;
            try { front = _host.Foreground(); } catch { front = default; }
            return (shot, front);
        }
    }

    /// <summary>The element view of the window in front as text in <paramref name="frame"/> coordinates, without moving
    /// the guard baseline (empty when the host has no UI tree). For context-only frames.</summary>
    public string ElementsText(PuppetFrame frame)
    {
        lock (_lock) return ReadElements(out _) is { } now ? PuppetUi.List(now, frame) : "";
    }

    /// <summary>The model now plans on <paramref name="shot"/> (taken with <see cref="Peek"/>): it becomes the guard baseline.</summary>
    public void Saw(PuppetShot shot, PuppetWindow front)
    {
        lock (_lock)
        {
            _last = shot;
            _lastForeground = front;
        }
    }

    /// <summary>Read the element view (stable ids), remember it, and return it; null when the host has no UI tree.
    /// <paramref name="previous"/> is the view before this read.</summary>
    private IReadOnlyList<PuppetElement>? ReadElements(out IReadOnlyList<PuppetElement>? previous)
    {
        previous = _elements;
        if (_host is not IPuppetUiTree tree) return null;
        IReadOnlyList<PuppetElement> raw;
        try { raw = PuppetUi.Unique(tree.Elements()); } catch { raw = []; }
        _elements = PuppetUi.Assign(raw, previous);
        return _elements;
    }

    /// <summary>An action that names an element gets that element's centre as its point (in <paramref name="frame"/>).</summary>
    private PuppetAction? ResolveElement(PuppetAction a, PuppetFrame frame, out string? error)
    {
        error = null;
        if (a.Element is not { } id) return a;
        if (PuppetUi.Find(_elements, id) is not { } e) { error = $"no element {id} in the last element view; take a screenshot to get current ids"; return null; }
        if (PuppetUi.Centre(e, frame) is not { } c) { error = $"element {id} is outside the screenshot"; return null; }
        return a with { X = c.X, Y = c.Y, Reason = a.Reason ?? $"{e.Role} \"{e.Name}\"", Target = $"{e.Role} \"{e.Name}\"" };
    }

    private PuppetShot CaptureLocked()
    {
        var shot = Shoot(ResolveView(), View);
        _last = shot;
        _lastForeground = _host.Foreground();
        return shot;
    }

    /// <summary>Run one action through the safety rules (mapped with the frame of the last screenshot).</summary>
    public PuppetResult Act(PuppetAction a)
    {
        lock (_lock) return ActLocked(a, PlanFrame, staleGuard: false);
    }

    /// <summary>True for input that can change what is on screen (the settle wait follows these).</summary>
    internal static bool Mutates(PuppetAction a) => a.Kind is not (PuppetActionKind.Wait or PuppetActionKind.Move);

    /// <summary>True for a click or Enter: when nothing visible follows one, the model is told so.</summary>
    internal static bool ExpectsChange(PuppetAction a) =>
        a.Kind is PuppetActionKind.Click or PuppetActionKind.DoubleClick or PuppetActionKind.RightClick
        || (a.Kind == PuppetActionKind.Keypress && a.Keys?.Trim().ToLowerInvariant() is "enter" or "return");

    /// <summary>
    /// Run up to <see cref="MaxBatch"/> actions in order, stopping at the first one that does not complete. Every action
    /// maps with the frame of the screenshot the model planned on. Before each input the window in front must still be the
    /// one the model last saw (stale-target guard). After the last input that can change the screen, waits up to
    /// <c>puppet.settleMs</c> for the screen to react, then returns a change summary and a fresh screenshot.
    /// </summary>
    public PuppetBatchResult ActBatch(IReadOnlyList<PuppetAction> actions, CancellationToken cancel = default)
    {
        lock (_lock)
        {
            var before = _last;
            var fgBefore = SafeForeground();
            var steps = new List<PuppetResult>();
            string? settled = null;
            if (actions.Count == 0) steps.Add(new(false, "No actions given."));
            else if (actions.Count > MaxBatch) steps.Add(new(false, $"Too many actions ({actions.Count}); at most {MaxBatch} per call."));
            else
            {
                if (before is null) { try { CaptureLocked(); } catch (Exception ex) when (ex is not OperationCanceledException) { } before = _last; }
                var frame = PlanFrame;   // fixed for the whole batch: the frame the model planned on
                // The last input that can change the screen gets a "before" capture: the settle wait (and the "no visible
                // change" note) compare with it. Not when a wait_for follows it: that wait already watches the screen.
                int lastMut = -1;
                for (int i = actions.Count - 1; i >= 0 && lastMut < 0; i--) if (Mutates(actions[i])) lastMut = i;
                bool settle = _settleMs > 0 && lastMut >= 0 && !actions.Skip(lastMut + 1).Any(x => x.WaitFor is not null);
                PuppetPixels? settleBase = null;
                long lastInputMs = 0;
                for (int i = 0; i < actions.Count; i++)
                {
                    var a = actions[i];
                    if (cancel.IsCancellationRequested) { steps.Add(new(false, "Stopped: the user cancelled the turn.")); break; }
                    // A following "wait_for change" compares with the screen just before this input, so a change the input
                    // causes at once still counts (only captured when such a wait follows).
                    bool waitFollows = i + 1 < actions.Count && actions[i + 1] is { Kind: PuppetActionKind.Wait, WaitFor: "change" };
                    if (a.Kind != PuppetActionKind.Wait)
                        _baselineCapture = waitFollows ? TryCapture(frame) : null;
                    if (settle && i == lastMut) settleBase = TryCapture(frame);
                    PuppetResult r;
                    try { r = ActLocked(a, frame, staleGuard: true); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // An unexpected error stops the batch like any failure, with its message (never a bare tool error).
                        Log(a, "failed", ex.Message);
                        r = new(false, $"Failed: {a.Describe()}: {ex.Message}.");
                    }
                    steps.Add(r);
                    if (i == lastMut) lastInputMs = _clock.ElapsedMilliseconds;
                    if (!r.Done) break;
                }
                int skipped = actions.Count - steps.Count;
                if (skipped > 0) steps.Add(new(false, $"Skipped the remaining {skipped} action(s)."));
                if (settleBase is not null && steps.Count > lastMut && steps[lastMut].Done)
                    settled = Settle(actions[lastMut], frame, settleBase, lastInputMs);
            }
            // The actions above already ran: a failing screenshot (a locked desktop, a shell menu or modal in the way) must
            // not hide what happened. Retry once, then report the steps with the error instead of failing the whole call.
            PuppetShot? shot = null;
            string? captureError = null;
            for (int attempt = 0; attempt < 2 && shot is null; attempt++)
            {
                try { shot = CaptureLocked(); }
                catch (Exception ex) when (ex is not OperationCanceledException) { captureError = ex.Message; if (attempt == 0) Sleep(300); }
            }
            if (shot is null)
                return new PuppetBatchResult(steps,
                    $"After: could not take a screenshot ({captureError}). The steps above ran as reported; take a new screenshot before acting again.", null);
            string elements;
            try
            {
                var now = ReadElements(out var prevElements);
                elements = now is null ? "" : prevElements is null ? PuppetUi.List(now, shot.Frame) : PuppetUi.Diff(prevElements, now, shot.Frame);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { elements = $"Elements: could not read them ({ex.Message})."; }
            var summary = Summarize(before, shot, fgBefore, _lastForeground);
            var result = new PuppetBatchResult(steps, settled is null ? summary : settled + "\n" + summary, shot, elements);
            TellVoice(steps, result.Summary);
            return result;
        }
    }

    /// <summary>
    /// Wait (up to <c>puppet.settleMs</c>) for the first frame that differs from <paramref name="baseline"/> (the screen
    /// right before <paramref name="last"/>), so the "after" screenshot shows the app's reaction, not the screen before it
    /// repainted. Logs the app-response time. Returns "No visible change after ..." when a click or Enter changed nothing,
    /// else null.
    /// </summary>
    private string? Settle(PuppetAction last, PuppetFrame frame, PuppetPixels baseline, long inputMs)
    {
        for (int waited = 0; ; waited += SettleStepMs)
        {
            PuppetPixels now;
            try { now = _host.Capture(frame); } catch { return null; }
            if (PuppetImage.Differs(baseline, now))
            {
                LogSettle(last, "changed", _clock.ElapsedMilliseconds - inputMs);
                return null;
            }
            if (waited >= _settleMs || _stop.IsCancellationRequested) break;
            Sleep(SettleStepMs);
        }
        LogSettle(last, "no change", null);
        return ExpectsChange(last) ? $"No visible change after {last.Describe()} (waited {_settleMs} ms); check the screenshot before going on." : null;
    }

    /// <summary>
    /// Keep a live voice informed without making it talk: every batch is context only; three failed batches in a row
    /// (not pauses for the user's own input, not a stop) make Puppet "stuck", the one thing said out loud.
    /// </summary>
    private void TellVoice(List<PuppetResult> steps, string summary)
    {
        if (PuppetVoice.Listener is not { } voice) return;
        bool failed = steps.Count > 0 && !steps.All(s => s.Done);
        bool expected = steps.Any(s => s.Message.StartsWith("Paused", StringComparison.Ordinal) || s.Message.StartsWith("Stopped", StringComparison.Ordinal)
                                       || s.Message.StartsWith("Puppet is stopped", StringComparison.Ordinal));
        _failedBatches = failed && !expected ? _failedBatches + 1 : 0;
        try
        {
            voice.Note($"Puppet (computer use) did {steps.Count(s => s.Done)} of {steps.Count} actions. {summary}");
            if (_failedBatches == PuppetVoice.StuckAfter)
                voice.Milestone($"Puppet seems stuck: its last {PuppetVoice.StuckAfter} attempts failed ({steps.LastOrDefault(s => !s.Done)?.Message}).");
        }
        catch { /* the voice never breaks an action */ }
    }

    private PuppetWindow SafeForeground()
    {
        try { return _host.Foreground(); } catch { return default; }
    }

    private PuppetPixels? TryCapture(PuppetFrame frame)
    {
        try { return _host.Capture(frame); } catch { return null; }
    }

    private PuppetResult ActLocked(PuppetAction requested, PuppetFrame frame, bool staleGuard)
    {
        if (_stop.IsCancellationRequested) return new(false, $"Puppet is stopped ({StopReason}).");
        if (ResolveElement(requested, frame, out var elementError) is not { } a)
        {
            Log(requested, "refused", elementError);
            return new(false, "Refused: " + elementError + ".");
        }
        if (_gate.Refusal(a, frame, _host, _clock.ElapsedMilliseconds) is { } why) { Log(a, "refused", why); return new(false, "Refused: " + why + "."); }
        if (a.Kind == PuppetActionKind.Wait) return WaitLocked(a, frame);
        if (Blocked() is { } blocked) return blocked;

        // With live voice on, a send / delete / pay type action is announced and waits a few seconds so the user can say
        // stop (on-screen approvals stay with the user; voice can only cancel here).
        if (PuppetVoice.Listener is { } voice && PuppetVoice.Risky(a) is { } verb)
        {
            voice.Say($"{verb} in {PuppetVoice.ConfirmPauseMs / 1000} seconds. Say stop to cancel.");
            Log(a, "announced", verb);
            voice.WaitHeard(_stop.Token);
            if (!Pause(PuppetVoice.ConfirmPauseMs, _stop.Token)) return new(false, $"Puppet is stopped ({StopReason}).");
            voice.WaitUserDone(_stop.Token);
            if (Blocked() is { } late) return late;   // seconds went by: the user may have stepped in or the window changed
        }

        var (sx, sy) = a.HasPoint ? frame.ToScreen(a.X, a.Y) : (0, 0);
        var (sx2, sy2) = a.Kind == PuppetActionKind.Drag ? frame.ToScreen(a.X2, a.Y2) : (0, 0);
        if (a.Kind == PuppetActionKind.Drag && a.Via is { Count: > 0 } via)
            a = a with { ScreenVia = via.Select(p => frame.ToScreen(p.X, p.Y)).ToList() };
        long t0 = Stopwatch.GetTimestamp();
        try { _host.Perform(a, sx, sy, sx2, sy2); }
        catch (Exception ex) { Log(a, "failed", ex.Message); return new(false, $"Failed: {a.Describe()}: {ex.Message}."); }
        _actions++;
        Log(a, "done", null, Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        return new(true, $"Done: {a.Describe()}.");

        // Why the action must not run right now (user at the controls, another window in front, stopped), or null.
        PuppetResult? Blocked()
        {
            if (_host.MsSinceUserInput() < UserQuietMs)
            {
                Log(a, "paused", "user input");
                return new(false, "Paused: the user is using the mouse or keyboard. Wait a few seconds, take a new screenshot, then continue.");
            }
            if (staleGuard && _last is not null && _host.Foreground() is var fg && fg.Handle != _lastForeground.Handle)
            {
                Log(a, "stale", fg.Title);
                return new(false, $"Stopped: the window in front changed to \"{fg.Title}\" since the last screenshot; look at the new screenshot before acting.");
            }
            return _stop.IsCancellationRequested ? new(false, $"Puppet is stopped ({StopReason}).") : null;
        }
    }

    private PuppetResult WaitLocked(PuppetAction a, PuppetFrame frame)
    {
        int ms = Math.Clamp(a.Amount <= 0 ? 2000 : a.Amount, 0, 10_000);
        if (a.WaitFor is null) { Sleep(ms); return new(true, $"Waited {ms} ms."); }
        bool change = a.WaitFor.Equals("change", StringComparison.OrdinalIgnoreCase);
        // "change" compares with the screen before the previous input, so a change that input already caused counts.
        var prev = change && _baselineCapture is { } b ? b : _host.Capture(frame);
        _baselineCapture = null;
        if (change && PuppetImage.Changed(prev, _host.Capture(frame)) is not null) return new(true, "The screen changed.");
        for (int waited = 0; waited < ms && !_stop.IsCancellationRequested; waited += 250)
        {
            Sleep(250);
            var now = _host.Capture(frame);
            bool differs = PuppetImage.Changed(prev, now) is not null;
            if (change && differs) return new(true, $"The screen changed after {waited + 250} ms.");
            if (!change && !differs) return new(true, $"The screen is stable after {waited + 250} ms.");
            if (!change) prev = now;
        }
        return new(false, change ? $"Nothing changed within {ms} ms." : $"The screen kept changing for {ms} ms.");
    }

    private static string Summarize(PuppetShot? before, PuppetShot after, PuppetWindow fgBefore, PuppetWindow fgAfter)
    {
        var sb = new StringBuilder("After: ");
        sb.Append(fgAfter.Handle == fgBefore.Handle
            ? $"the window in front is still \"{fgAfter.Title}\""
            : $"the window in front changed from \"{fgBefore.Title}\" to \"{fgAfter.Title}\"");
        if (before is not null && before.Frame != after.Frame)
            return sb.Append($"; the view moved to {(after.View.Length > 0 ? after.View : "another screen area")}: coordinates now refer to the new screenshot.").ToString();
        var ch = PuppetImage.Changed(before?.Pixels, after.Pixels);
        sb.Append(ch is not { } r
            ? "; the screen did not change."
            : $"; changed region x={r.Left} y={r.Top} w={r.Width} h={r.Height} of {after.Frame.FrameWidth}x{after.Frame.FrameHeight}.");
        return sb.ToString();
    }

    /// <summary>Stop now (idempotent).</summary>
    public void Stop(string reason)
    {
        if (_stop.IsCancellationRequested) return;
        StopReason = reason;
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        try { _host.ShowBorder(Controlled, false); } catch { }
    }

    private void OnHotkey() => Stop("stop hotkey");

    /// <summary>
    /// One action log line. Timing clocks (ms) of the screenshot the action was planned on: <c>captureMs</c>,
    /// <c>encodeMs</c> and <c>frameAgeMs</c> (its age when the action ran); <c>dispatchMs</c> = sending the input.
    /// </summary>
    private void Log(PuppetAction a, string outcome, string? why, double? dispatchMs = null)
    {
        if (_logPath is null) return;
        var shot = _last;
        Write(new
        {
            t = DateTime.UtcNow.ToString("o"),
            action = a.Kind.ToString().ToLowerInvariant(),
            a.X, a.Y, a.X2, a.Y2,
            // Typed text is logged by length only (it may be private).
            textLength = a.Text?.Length,
            a.Keys, a.Amount, a.WaitFor, a.Reason, outcome, why,
            captureMs = Ms(shot?.CaptureMs),
            encodeMs = Ms(shot?.EncodeMs),
            frameAgeMs = shot is null ? (long?)null : _clock.ElapsedMilliseconds - shot.CapturedAtMs,
            dispatchMs = Ms(dispatchMs),
        });
    }

    /// <summary>The settle wait after <paramref name="a"/>: <c>appResponseMs</c> = input to the first changed frame.</summary>
    private void LogSettle(PuppetAction a, string outcome, long? appResponseMs)
    {
        if (_logPath is null) return;
        Write(new { t = DateTime.UtcNow.ToString("o"), action = "settle", after = a.Kind.ToString().ToLowerInvariant(), outcome, appResponseMs });
    }

    private static double? Ms(double? v) => v is { } d ? Math.Round(d, 1) : null;

    private void Write(object entry)
    {
        try { File.AppendAllText(_logPath!, JsonSerializer.Serialize(entry) + "\n"); }
        catch { /* the log never breaks an action */ }
    }

    public void Dispose()
    {
        Stop("ended");
        _host.StopRequested -= OnHotkey;
        _stop.Dispose();
    }
}
