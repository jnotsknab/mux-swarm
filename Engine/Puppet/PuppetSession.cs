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

    private readonly IPuppetHost _host;
    private readonly PuppetGate _gate;
    private readonly string? _logPath;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private int _actions;
    private PuppetShot? _last;           // what the model last saw
    private PuppetPixels? _baselineCapture;  // the screen right before the latest input (baseline for wait_for change)
    private PuppetWindow _lastForeground; // the window in front when it saw it
    private IReadOnlyList<PuppetElement>? _elements; // the element view the model last saw (null = none / no UI tree)

    /// <summary>Test seam: sleep used by waits (tests replace it to run instantly).</summary>
    internal Action<int> Sleep = Thread.Sleep;

    /// <summary>The area Puppet sees and controls (virtual-screen pixels).</summary>
    public ScreenRect Area { get; }

    /// <summary>The monitors under <see cref="Area"/> (the border goes on these).</summary>
    public IReadOnlyList<ScreenRect> Controlled { get; }

    /// <summary>Frame size the model works in.</summary>
    public PuppetFrame Frame { get; }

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
        (Area, Controlled) = ResolveArea(host.Monitors, cfg.Monitor);
        Frame = PuppetFrame.For(Area, cfg.MaxEdge);
        _host.StopRequested += OnHotkey;
        _host.ShowBorder(Controlled, true);
    }

    /// <summary>
    /// The area for <paramref name="monitor"/>: <c>all</c> = the bounding box of every monitor, <c>primary</c> = the first,
    /// <c>N</c> = the N-th (1-based). Unknown values fall back to <c>all</c>.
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

    /// <summary>A fresh screenshot; remembered as what the model saw (and the window in front then).</summary>
    public PuppetShot Capture()
    {
        lock (_lock) return CaptureLocked();
    }

    /// <summary>A fresh screenshot plus the element view of the window in front (empty when the host has no UI tree).</summary>
    public (PuppetShot Shot, string Elements) CaptureWithElements()
    {
        lock (_lock)
        {
            var shot = CaptureLocked();
            return (shot, ReadElements(out _) is { } now ? PuppetUi.List(now, Frame) : "");
        }
    }

    /// <summary>
    /// A screenshot that does NOT become what the model saw (live mode's background watcher: most of these frames are never
    /// sent). Call <see cref="Saw"/> with it once it is actually sent, so the stale-target guard compares against the
    /// frame the model really has, not one taken a moment ago behind its back.
    /// </summary>
    public (PuppetShot Shot, PuppetWindow Front) Peek()
    {
        lock (_lock)
        {
            var px = _host.Capture(Frame);
            PuppetWindow front;
            try { front = _host.Foreground(); } catch { front = default; }
            return (new PuppetShot(PuppetImage.Png(px), "image/png", Frame, px), front);
        }
    }

    /// <summary>The element view of the window in front as text, without moving the guard baseline (empty when the host
    /// has no UI tree). For context-only frames.</summary>
    public string ElementsText()
    {
        lock (_lock) return ReadElements(out _) is { } now ? PuppetUi.List(now, Frame) : "";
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

    /// <summary>An action that names an element gets that element's centre as its point (frame coordinates).</summary>
    private PuppetAction? ResolveElement(PuppetAction a, out string? error)
    {
        error = null;
        if (a.Element is not { } id) return a;
        if (PuppetUi.Find(_elements, id) is not { } e) { error = $"no element {id} in the last element view; take a screenshot to get current ids"; return null; }
        if (PuppetUi.Centre(e, Frame) is not { } c) { error = $"element {id} is outside the screen area Puppet controls"; return null; }
        return a with { X = c.X, Y = c.Y, Reason = a.Reason ?? $"{e.Role} \"{e.Name}\"" };
    }

    private PuppetShot CaptureLocked()
    {
        var px = _host.Capture(Frame);
        var shot = new PuppetShot(PuppetImage.Png(px), "image/png", Frame, px);
        _last = shot;
        _lastForeground = _host.Foreground();
        return shot;
    }

    /// <summary>Run one action through the safety rules.</summary>
    public PuppetResult Act(PuppetAction a)
    {
        lock (_lock) return ActLocked(a, staleGuard: false);
    }

    /// <summary>
    /// Run up to <see cref="MaxBatch"/> actions in order, stopping at the first one that does not complete. Before each
    /// input the window in front must still be the one the model last saw (stale-target guard). Afterwards returns a
    /// change summary and a fresh screenshot.
    /// </summary>
    public PuppetBatchResult ActBatch(IReadOnlyList<PuppetAction> actions, CancellationToken cancel = default)
    {
        lock (_lock)
        {
            var before = _last;
            var fgBefore = SafeForeground();
            var steps = new List<PuppetResult>();
            if (actions.Count == 0) steps.Add(new(false, "No actions given."));
            else if (actions.Count > MaxBatch) steps.Add(new(false, $"Too many actions ({actions.Count}); at most {MaxBatch} per call."));
            else
            {
                if (before is null) { try { CaptureLocked(); } catch (Exception ex) when (ex is not OperationCanceledException) { } before = _last; }
                for (int i = 0; i < actions.Count; i++)
                {
                    var a = actions[i];
                    if (cancel.IsCancellationRequested) { steps.Add(new(false, "Stopped: the user cancelled the turn.")); break; }
                    // A following "wait_for change" compares with the screen just before this input, so a change the input
                    // causes at once still counts (only captured when such a wait follows).
                    if (a.Kind != PuppetActionKind.Wait)
                        _baselineCapture = i + 1 < actions.Count && actions[i + 1] is { Kind: PuppetActionKind.Wait, WaitFor: "change" }
                            ? TryCapture() : null;
                    PuppetResult r;
                    try { r = ActLocked(a, staleGuard: true); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // An unexpected error stops the batch like any failure, with its message (never a bare tool error).
                        Log(a, "failed", ex.Message);
                        r = new(false, $"Failed: {a.Describe()}: {ex.Message}.");
                    }
                    steps.Add(r);
                    if (!r.Done) break;
                }
                int skipped = actions.Count - steps.Count;
                if (skipped > 0) steps.Add(new(false, $"Skipped the remaining {skipped} action(s)."));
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
                elements = now is null ? "" : prevElements is null ? PuppetUi.List(now, Frame) : PuppetUi.Diff(prevElements, now, Frame);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { elements = $"Elements: could not read them ({ex.Message})."; }
            return new PuppetBatchResult(steps, Summarize(before, shot, fgBefore, _lastForeground), shot, elements);
        }
    }

    private PuppetWindow SafeForeground()
    {
        try { return _host.Foreground(); } catch { return default; }
    }

    private PuppetPixels? TryCapture()
    {
        try { return _host.Capture(Frame); } catch { return null; }
    }

    private PuppetResult ActLocked(PuppetAction requested, bool staleGuard)
    {
        if (_stop.IsCancellationRequested) return new(false, $"Puppet is stopped ({StopReason}).");
        if (ResolveElement(requested, out var elementError) is not { } a)
        {
            Log(requested, "refused", elementError);
            return new(false, "Refused: " + elementError + ".");
        }
        if (_gate.Refusal(a, Frame, _host, _clock.ElapsedMilliseconds) is { } why) { Log(a, "refused", why); return new(false, "Refused: " + why + "."); }
        if (a.Kind == PuppetActionKind.Wait) return WaitLocked(a);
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
        if (_stop.IsCancellationRequested) return new(false, $"Puppet is stopped ({StopReason}).");

        var (sx, sy) = a.HasPoint ? Frame.ToScreen(a.X, a.Y) : (0, 0);
        var (sx2, sy2) = a.Kind == PuppetActionKind.Drag ? Frame.ToScreen(a.X2, a.Y2) : (0, 0);
        if (a.Kind == PuppetActionKind.Drag && a.Via is { Count: > 0 } via)
            a = a with { ScreenVia = via.Select(p => Frame.ToScreen(p.X, p.Y)).ToList() };
        try { _host.Perform(a, sx, sy, sx2, sy2); }
        catch (Exception ex) { Log(a, "failed", ex.Message); return new(false, $"Failed: {a.Describe()}: {ex.Message}."); }
        _actions++;
        Log(a, "done", null);
        return new(true, $"Done: {a.Describe()}.");
    }

    private PuppetResult WaitLocked(PuppetAction a)
    {
        int ms = Math.Clamp(a.Amount <= 0 ? 2000 : a.Amount, 0, 10_000);
        if (a.WaitFor is null) { Sleep(ms); return new(true, $"Waited {ms} ms."); }
        bool change = a.WaitFor.Equals("change", StringComparison.OrdinalIgnoreCase);
        // "change" compares with the screen before the previous input, so a change that input already caused counts.
        var prev = change && _baselineCapture is { } b ? b : _host.Capture(Frame);
        _baselineCapture = null;
        if (change && PuppetImage.Changed(prev, _host.Capture(Frame)) is not null) return new(true, "The screen changed.");
        for (int waited = 0; waited < ms && !_stop.IsCancellationRequested; waited += 250)
        {
            Sleep(250);
            var now = _host.Capture(Frame);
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

    private void Log(PuppetAction a, string outcome, string? why)
    {
        if (_logPath is null) return;
        try
        {
            var line = JsonSerializer.Serialize(new
            {
                t = DateTime.UtcNow.ToString("o"),
                action = a.Kind.ToString().ToLowerInvariant(),
                a.X, a.Y, a.X2, a.Y2,
                // Typed text is logged by length only (it may be private).
                textLength = a.Text?.Length,
                a.Keys, a.Amount, a.WaitFor, a.Reason, outcome, why,
            });
            File.AppendAllText(_logPath, line + "\n");
        }
        catch { /* the log never breaks an action */ }
    }

    public void Dispose()
    {
        Stop("ended");
        _host.StopRequested -= OnHotkey;
        _stop.Dispose();
    }
}
