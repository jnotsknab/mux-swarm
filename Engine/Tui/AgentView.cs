namespace MuxSwarm.Engine.Tui;

/// <summary>
/// The v0.12.0 Agent View model + renderer (Milestone M1). A keyboard-navigable, inline
/// session-list dashboard over the running parallel sub-agents, toggled with backslash
/// (the Claude-Code Agent View model). Intentionally minimal: a clear read on what is
/// running and the ability to FOREGROUND (attach) one agent's buffered stream - not a
/// multi-column cockpit. Collapsed one-line status rows for the rest; idle rows auto-hide.
///
/// This type is PURE: it holds the snapshot + selection state and produces markup rows, but
/// performs no console I/O and no foregrounding itself (the driver wires Enter to its existing
/// sub-agent expand machinery). That keeps the whole model headless-testable through the same
/// in-memory fake terminal the rest of the TUI uses.
///
/// Not thread-safe by itself - the driver serializes access through the console lock, exactly
/// like the live region it renders into.
/// </summary>
internal sealed class AgentView
{
    /// <summary>One dashboard row: a running (or just-finished) sub-agent and its live status.</summary>
    internal readonly record struct AgentRow(string Agent, string Status, string Tint, DateTime LastActive, bool Running = true);

    // Finished rows (gone from the live snapshot) stay listed this long, then hide unless selected.
    // Running rows never idle-hide: a copy busy in one long tool call keeps an unchanged status.
    internal static readonly TimeSpan IdleHideAfter = TimeSpan.FromSeconds(30);
    // At most this many rows are drawn; the window scrolls with the selection and "+N more" hints
    // count the rows above and below it (CC parity ~5).
    internal const int MaxVisible = 5;

    private List<AgentRow> _rows = new();
    private string? _selectedAgent;   // tracked by NAME so selection survives snapshot updates
    // Rows locally marked hidden via the dashboard's 'h' key (the registry already flipped the
    // lane; this tag makes the just-pressed row repaint as hidden without waiting on a refresh).
    private readonly HashSet<string> _locallyHidden = new(StringComparer.Ordinal);
    private bool _open;
    private int _top;                 // first listed row of the drawn window

    /// <summary>Match a bare printable dashboard shortcut across native keys and character-only VT
    /// records. Shift/case is allowed; Ctrl/Alt chords must not perform a printable action.</summary>
    internal static bool IsShortcut(ConsoleKeyInfo key, char character, ConsoleKey nativeKey)
        => (key.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) == 0
            && (char.ToUpperInvariant(key.KeyChar) == char.ToUpperInvariant(character) || key.Key == nativeKey);

    /// <summary>True while the dashboard is foregrounded (drawn into the live region).</summary>
    public bool IsOpen => _open;

    /// <summary>Open the dashboard. Idempotent.</summary>
    public void Open() => _open = true;

    /// <summary>Close the dashboard. Idempotent. Forgets the rows, so the next open starts from the
    /// live snapshot: only copies that finish while the view is open are kept as "finished" rows
    /// (not ones that ended while it was closed, possibly turns ago). The selection survives only
    /// while its lane is still in the snapshot (see <see cref="SetRows"/>).</summary>
    public void Close() { _open = false; _locallyHidden.Clear(); _rows.Clear(); _top = 0; }

    /// <summary>Mark a row as hidden-from-viewport within this dashboard session (the 'h' key
    /// flipped the lane in the registry; this only re-tags the local render). No-op for unknown
    /// agent names.</summary>
    public void MarkHidden(string agent, bool hidden)
    {
        if (hidden) _locallyHidden.Add(agent);
        else _locallyHidden.Remove(agent);
    }

    /// <summary>
    /// Replace the active-agent snapshot from the live registry. Each incoming entry is
    /// (agent, status, tint); the <c>LastActive</c> timestamp is preserved for an agent whose
    /// status is unchanged and stamped to <paramref name="now"/> when the agent is new or its
    /// status moved (so the idle-hide clock measures real inactivity, not snapshot churn). The
    /// selection is preserved by name; if the selected agent vanished it falls back to the first
    /// row on the next navigation/query.
    /// </summary>
    public void SetRows(IReadOnlyList<(string Agent, string Status, string Tint)> snapshot, DateTime now)
    {
        var next = new List<AgentRow>(snapshot.Count);
        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (agent, status, tint) in snapshot)
        {
            live.Add(agent);
            DateTime last = now;
            for (int i = 0; i < _rows.Count; i++)
                if (string.Equals(_rows[i].Agent, agent, StringComparison.Ordinal))
                {
                    // Unchanged status keeps its original activity time; a status change is activity.
                    last = string.Equals(_rows[i].Status, status, StringComparison.Ordinal) ? _rows[i].LastActive : now;
                    break;
                }
            next.Add(new AgentRow(agent, status, tint, last));
        }
        // A row that left the snapshot finished now: keep it (idle clock starts at its finish) and
        // drop it once it idled out, unless it is the selection (so finished rows never pile up).
        foreach (var r in _rows)
        {
            if (live.Contains(r.Agent)) continue;
            var done = r.Running ? r with { Running = false, LastActive = now } : r;
            if ((now - done.LastActive) < IdleHideAfter || string.Equals(done.Agent, _selectedAgent, StringComparison.Ordinal))
                next.Add(done);
        }
        _rows = next;
        // A selection whose lane is gone (e.g. finished while the view was closed) falls back.
        if (_selectedAgent is not null && !_rows.Exists(r => string.Equals(r.Agent, _selectedAgent, StringComparison.Ordinal)))
            _selectedAgent = null;
        _selectedAgent ??= _rows.Count > 0 ? _rows[0].Agent : null;
    }

    /// <summary>Total agents in the current snapshot (visible + idle-hidden).</summary>
    public int Count => _rows.Count;

    /// <summary>
    /// Every row the list holds, drawn or scrolled out: snapshot rows that are still active (within
    /// <see cref="IdleHideAfter"/> of <paramref name="now"/>) OR the selected row (so a focused
    /// agent never hides under you).
    /// </summary>
    private List<AgentRow> ListedRows(DateTime now)
        => _rows.FindAll(r => r.Running || (now - r.LastActive) < IdleHideAfter
            || string.Equals(r.Agent, _selectedAgent, StringComparison.Ordinal));

    // Position of the selected agent in the listed rows; the first row when it is not listed.
    private int SelectedIndex(List<AgentRow> listed)
        => Math.Max(0, listed.FindIndex(r => string.Equals(r.Agent, _selectedAgent, StringComparison.Ordinal)));

    /// <summary>
    /// The rows currently drawn: a window of at most <see cref="MaxVisible"/> listed rows that
    /// scrolls just far enough to keep the selection in it. The out param reports how many listed
    /// rows are outside the window, above and below together.
    /// </summary>
    public List<AgentRow> VisibleRows(DateTime now, out int overflow)
    {
        var listed = ListedRows(now);
        int sel = SelectedIndex(listed);
        overflow = Math.Max(0, listed.Count - MaxVisible);
        _top = Math.Clamp(_top, Math.Max(0, sel - MaxVisible + 1), sel);
        _top = Math.Min(_top, overflow);   // never scroll past the last row
        return overflow == 0 ? listed : listed.GetRange(_top, MaxVisible);
    }

    /// <summary>The agent name currently selected for foregrounding, resolved against the listed
    /// rows (falls back to the first listed row, or null when nothing is listed).</summary>
    public string? SelectedAgent(DateTime now)
    {
        var listed = ListedRows(now);
        return listed.Count == 0 ? null : listed[SelectedIndex(listed)].Agent;
    }

    /// <summary>Select a lane by agent name (mouse click alias for arrowing to it). Resolution
    /// against the listed rows happens in <see cref="SelectedAgent"/>, so an unknown/hidden name
    /// degrades to the existing first-row fallback.</summary>
    public void Select(string agent) => _selectedAgent = agent;

    /// <summary>Move the selection by <paramref name="delta"/> rows within the listed rows,
    /// clamped at the ends (no wrap). No-op when nothing is listed.</summary>
    public void Move(int delta, DateTime now)
    {
        var listed = ListedRows(now);
        if (listed.Count == 0) return;
        int idx = Math.Clamp(SelectedIndex(listed) + delta, 0, listed.Count - 1);
        _selectedAgent = listed[idx].Agent;
    }

    /// <summary>
    /// Render the dashboard as markup rows for the live region: a header, the selection-
    /// highlighted agent list (idle-hidden + windowed), optional "+N more" hints, and a one-line
    /// key hint. Pure given its inputs - unit-tested without a console. <paramref name="frame"/>
    /// advances the shared spinner so the rows animate in step with the activity strip.
    /// </summary>
    public List<string> RenderDashboard(int width, DateTime now, int frame, string? foregrounded = null)
        => RenderDashboard(width, now, frame, foregrounded, null);

    /// <summary>Render overload that also reports which emitted rows are agent-lane rows:
    /// <paramref name="laneRows"/> receives (0-based row index into the RETURNED list, agent name)
    /// pairs so the driver can register mouse hit regions from the same emission that painted
    /// them.</summary>
    public List<string> RenderDashboard(int width, DateTime now, int frame, string? foregrounded, List<(int Row, string Agent)>? laneRows)
    {
        laneRows?.Clear();
        var rows = new List<string>();
        string spin = TuiComponents.SubAgentFrames[
            ((frame % TuiComponents.SubAgentFrames.Length) + TuiComponents.SubAgentFrames.Length) % TuiComponents.SubAgentFrames.Length];
        var vis = VisibleRows(now, out int overflow);
        string sel = SelectedAgent(now) ?? "";

        rows.Add($"  [{TuiComponents.Accent}]\u25b8 agents[/] [{TuiComponents.Dim}]\u00b7 {ListedRows(now).Count(r => r.Running)} running[/]");
        if (vis.Count == 0)
        {
            rows.Add($"    [{TuiComponents.Dim}]no active agents[/]");
        }
        else
        {
            if (_top > 0)
                rows.Add($"    [{TuiComponents.Dim}]\u2191 +{_top} more[/]");
            foreach (var r in vis)
            {
                string st = !r.Running ? "finished" : string.IsNullOrWhiteSpace(r.Status) ? "working" : r.Status.Trim();
                if (st.Length > 56) st = st[..55] + "\u2026";
                bool isSel = string.Equals(r.Agent, sel, StringComparison.Ordinal);
                bool isPinned = foregrounded is not null && string.Equals(r.Agent, foregrounded, StringComparison.Ordinal);
                // A small pin tag on the foregrounded agent so it is obvious which one the live
                // panel / Ctrl+E currently tracks - switching focus reads clearly.
                string pin = isPinned ? $" [{TuiComponents.Ok}]\u2605 foreground[/]" : "";
                // The registry tags hidden lanes in their status ("hidden · ..."); a lane just
                // hidden via 'h' carries the same tag locally so the row flips on the same repaint.
                string hid = (st.StartsWith("hidden", StringComparison.OrdinalIgnoreCase) || _locallyHidden.Contains(r.Agent))
                    ? $" [{TuiComponents.Dim}][[hidden]][/]" : "";
                laneRows?.Add((rows.Count, r.Agent));
                rows.Add(isSel
                    ? $"  [{TuiComponents.Accent}]\u203a[/] [{r.Tint}]{spin}[/] [{TuiComponents.Text}]{Esc(r.Agent)}[/] [{TuiComponents.Dim}]\u00b7[/] [{TuiComponents.Text}]{Esc(st)}[/]{pin}{hid}"
                    : $"    [{r.Tint}]{spin}[/] [{TuiComponents.Agent}]{Esc(r.Agent)}[/] [{TuiComponents.Dim}]\u00b7[/] [{TuiComponents.Think} italic]{Esc(st)}[/]{pin}{hid}");
            }
        }
        if (overflow > _top)
            rows.Add($"    [{TuiComponents.Dim}]\u2193 +{overflow - _top} more[/]");
        rows.Add($"  [{TuiComponents.Dim}]\u2191\u2193 select \u00b7 enter foreground \u00b7 h hide from viewport \u00b7 esc close[/]");
        return rows;
    }

    private static string Esc(string s) => Spectre.Console.Markup.Escape(s ?? "");
}
