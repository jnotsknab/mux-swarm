using System.Collections.Concurrent;
using MuxSwarm.Engine.Tui;

namespace MuxSwarm.Engine.Speech;

/// <summary>
/// What the voice front end can see and do in Mux, so a user who cannot use a keyboard can run Mux by voice:
/// the current status (agent, turn, recent tools, an open question), answering an on-screen question, stopping the
/// running turn, and running slash commands. Backend-neutral: <see cref="LiveSpeechSession"/> exposes it as tools.
/// Thread-safe; the TUI and the orchestrator report into it, the voice session reads and acts.
/// </summary>
internal static class VoiceBridge
{
    private static readonly object Gate = new();
    private static readonly LinkedList<string> RecentTools = new();
    private static OpenQuestion? _question;
    private static readonly ConcurrentQueue<PromptAnswer> _answers = new();
    private static string? _turnGoal;
    private static DateTime _turnStart;
    private static string? _panelTitle;
    private static string? _panelText;

    /// <summary>A question on screen waiting for the user (ask_user, confirms, pickers).</summary>
    internal sealed record OpenQuestion(PromptModalView.Kind Kind, string Text, IReadOnlyList<string> Choices)
    {
        /// <summary>True for questions only the user may answer (see <see cref="HumanOnlyMarkers"/>).</summary>
        public bool HumanOnly => IsHumanOnly(Text);
    }

    /// <summary>
    /// Question prefixes the voice never answers: security elevation prompts (<c>[security] Allow: ...?</c>), one-time
    /// consents (<c>[consent] ...</c>) and trust/access approvals (<c>[approve] ...</c>: a share guest joining, trusting an
    /// extension). The voice model may read them out, but the user answers them on screen.
    /// </summary>
    internal static readonly string[] HumanOnlyMarkers = ["[security]", "[consent]", "[approve]"];

    /// <summary>True when <paramref name="question"/> is one only the user may answer (see <see cref="HumanOnlyMarkers"/>).</summary>
    internal static bool IsHumanOnly(string? question) =>
        question is not null && HumanOnlyMarkers.Any(m => question.TrimStart().StartsWith(m, StringComparison.OrdinalIgnoreCase));

    /// <summary>An answer the voice session gives to the open question (index/indices, or text).</summary>
    internal sealed record PromptAnswer(int Index, IReadOnlyList<int>? Checked, string? Text, bool Cancel);

    /// <summary>Raised for a milestone worth saying out loud (a question opened, a task finished or failed). Never blocks.</summary>
    internal static event Action<string>? Progress;

    /// <summary>
    /// The same milestones with a check that says whether each is still true (a question still open). A listener that
    /// delays a milestone (waiting for quiet) checks it again before speaking. Raised alongside <see cref="Progress"/>.
    /// </summary>
    internal static event Action<string, Func<bool>>? ProgressChecked;

    /// <summary>Raised for something the voice should know but not say unprompted (work in progress). Never blocks.</summary>
    internal static event Action<string>? Context;

    /// <summary>Tell the voice about work in progress without making it speak: it can mention it when the user asks.</summary>
    internal static void Note(string text)
    {
        try { Context?.Invoke(text); } catch { /* listeners never break the caller */ }
    }

    /// <summary>Raised when the user said a stop word ("stop", "cancel", ...): speech already stopped; listeners stop their
    /// own work (e.g. Puppet). Never blocks.</summary>
    internal static event Action? StopWord;

    internal static void RaiseStopWord()
    {
        try { StopWord?.Invoke(); } catch { /* listeners never break the caller */ }
    }

    /// <summary>A milestone the voice should say out loud (done, stuck, failed, needs the user).</summary>
    internal static void Milestone(string text) => Raise(text);

    // ------------------------------------------------------------ reporting (TUI + orchestrator)

    internal static void QuestionOpened(PromptModalView.Kind kind, string text, IReadOnlyList<string>? choices)
    {
        while (_answers.TryDequeue(out _)) { }   // an answer meant for an earlier question never lands here
        OpenQuestion opened;
        lock (Gate) _question = opened = new OpenQuestion(kind, text, choices ?? []);
        // Still true only while this very question is open (answered on screen or replaced = stale).
        Raise($"A question is waiting on screen: {Describe(opened)}", () => ReferenceEquals(Question, opened));
    }

    internal static void QuestionClosed() { lock (Gate) _question = null; }

    /// <summary>Most characters of a panel's text kept for the voice model (it summarizes; the full view stays on screen).</summary>
    internal const int MaxPanelChars = 2500;

    /// <summary>
    /// A full-screen panel (/resume, /history, /setmodel, /settings, /theme, /keybinds, /extensions, text panels) is showing
    /// <paramref name="rows"/> (TUI markup). Called on every repaint, so the voice model always sees what is on screen now.
    /// </summary>
    internal static void PanelShown(string title, IEnumerable<string> rows) => PanelShown(title, rows, voiceKeys: true);

    /// <param name="voiceKeys">False for panels whose keys change trust or what runs (extensions): the voice may read them
    /// but <see cref="PanelKeys"/> refuses to press anything there.</param>
    internal static void PanelShown(string title, IEnumerable<string> rows, bool voiceKeys)
    {
        // Plain text without the frame: box-drawing characters (U+2500-U+257F) become spaces, then lines are trimmed and
        // blank ones dropped, so a border with a title ("History") keeps just the title.
        var lines = rows.Select(r => new string(Tui.TuiMarkup.Plain(r).Select(c => c is >= '\u2500' and <= '\u257f' ? ' ' : c).ToArray()))
            .Select(l => System.Text.RegularExpressions.Regex.Replace(l.Trim(' ', '|'), @"\s{3,}", "  "))
            .Where(l => l.Length > 0);
        var text = string.Join("\n", lines);
        if (text.Length > MaxPanelChars) text = text[..MaxPanelChars] + "\n...";
        lock (Gate) { _panelTitle = title; _panelText = text; _panelVoiceKeys = voiceKeys; }
    }

    private static bool _panelVoiceKeys = true;

    internal static void PanelClosed() { lock (Gate) { _panelTitle = null; _panelText = null; _panelVoiceKeys = true; } }

    /// <summary>The panel on screen, or null.</summary>
    internal static (string Title, string Text)? Panel { get { lock (Gate) return _panelTitle is null ? null : (_panelTitle, _panelText ?? ""); } }

    /// <summary>Delivers a key to the open panel; tests replace it. Default: the live TUI input pump.</summary>
    internal static Func<ConsoleKeyInfo, bool> SendKey = k =>
    {
        var pump = ConsoleInputPump.Current;
        if (pump is null || pump.Disposed) return false;
        pump.Enqueue(ConsoleInputPump.InputEvent.OfKey(k));
        return true;
    };

    /// <summary>
    /// Press keys in the open panel, as the user would: a space- or comma-separated list of key names (up, down, left,
    /// right, enter, escape, tab, space, backspace, home, end, pageup, pagedown, delete), each optionally with "xN" to repeat
    /// (<c>down x3</c>), and <c>type:some text</c> to type text (search boxes). Returns what was done, for the voice model.
    /// </summary>
    internal static string PanelKeys(string keys)
    {
        if (Panel is not { } panel) return "No panel is open. Use mux_status to see what is on screen, or run_command to open one (e.g. /resume).";
        bool allowed; lock (Gate) allowed = _panelVoiceKeys;
        if (!allowed)
            return $"The {panel.Title} panel changes what runs on this computer (trust, enable): only the user can use it, with the " +
                   "keyboard. Read it to them if they ask, and ask them to press Esc to close it.";
        var plan = ParseKeys(keys, out var error);
        if (error != null) return error;
        if (plan.Count == 0) return "No keys given.";
        // One key at a time, and only while the SAME panel is still open: any key may close it (Enter, Escape, a typed
        // "q" in a text panel, ...) or open another view, and a key sent after that would land wherever the user is next,
        // e.g. the main input box, where text plus Enter runs as a prompt or a shell escape.
        int sent = 0;
        foreach (var k in plan)
        {
            if (Panel is not { } now || now.Title != panel.Title) break;
            if (!SendKey(k)) return "Could not reach the panel (the terminal UI is not taking input).";
            sent++;
            WaitForPanel();
        }
        int dropped = plan.Count - sent;
        return dropped > 0
            ? $"Pressed {sent} key(s); the panel closed or changed, so {dropped} key(s) after that were not sent. Call mux_status to see what is on screen now."
            : $"Pressed {sent} key(s). Call mux_status to see the panel now.";
    }

    /// <summary>After a key: wait until the panel loop took it (the input queue drained), so the next check sees whether
    /// it closed the panel. Tests replace it (their SendKey is synchronous).</summary>
    internal static Action WaitForPanel = () =>
    {
        var pump = ConsoleInputPump.Current;
        if (pump is null) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (pump.PendingCount > 0 && sw.ElapsedMilliseconds < 1000) Thread.Sleep(5);
        Thread.Sleep(30);   // the panel handles the key and repaints (or closes and reports PanelClosed)
    };

    /// <summary>Key names (and <c>type:</c> text) as console keys; <paramref name="error"/> names the first unknown key.</summary>
    internal static List<ConsoleKeyInfo> ParseKeys(string keys, out string? error)
    {
        error = null;
        var list = new List<ConsoleKeyInfo>();
        var s = (keys ?? "").Trim();
        // In order: key names, and "type:words" which runs to the next comma or semicolon (or the end), so
        // "type:release notes, enter" types first and then opens, and "enter, type:x" presses Enter first.
        int pos = 0;
        while (pos < s.Length)
        {
            int ti = s.IndexOf("type:", pos, StringComparison.OrdinalIgnoreCase);
            int stop = ti < 0 ? s.Length : ti;
            if (!AddKeys(list, s[pos..stop], out error)) return [];
            if (ti < 0) break;
            int end = s.IndexOfAny([',', ';'], ti + 5);
            if (end < 0) end = s.Length;
            foreach (var c in s[(ti + 5)..end].Trim())
                list.Add(new ConsoleKeyInfo(c, char.IsAsciiLetter(c) ? (ConsoleKey)char.ToUpperInvariant(c) : c == ' ' ? ConsoleKey.Spacebar : 0, char.IsUpper(c), false, false));
            pos = Math.Min(s.Length, end + 1);
        }
        return list;
    }

    private static bool AddKeys(List<ConsoleKeyInfo> list, string s, out string? error)
    {
        error = null;
        foreach (var raw in s.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var t = raw.Trim().ToLowerInvariant();
            int times = 1;
            // "x3" (or "*3", or a bare "3") after a key repeats that key; "down3"/"downx3" work too.
            var rep = System.Text.RegularExpressions.Regex.Match(t, @"^[x\*]?(\d{1,2})$");
            if (rep.Success && list.Count > 0) { for (int i = 1; i < Math.Clamp(int.Parse(rep.Groups[1].Value), 1, 50); i++) list.Add(list[^1]); continue; }
            var m = System.Text.RegularExpressions.Regex.Match(t, @"^([a-z]+?)[x\*]?(\d{1,2})$");
            if (m.Success) { t = m.Groups[1].Value; times = int.Parse(m.Groups[2].Value); }
            ConsoleKeyInfo? key = t switch
            {
                "up" => K(ConsoleKey.UpArrow), "down" => K(ConsoleKey.DownArrow), "left" => K(ConsoleKey.LeftArrow), "right" => K(ConsoleKey.RightArrow),
                "enter" or "return" or "open" or "select" => K(ConsoleKey.Enter, '\r'), "escape" or "esc" or "back" or "close" => K(ConsoleKey.Escape, '\x1b'),
                "tab" => K(ConsoleKey.Tab, '\t'), "space" => K(ConsoleKey.Spacebar, ' '), "backspace" => K(ConsoleKey.Backspace, '\b'),
                "home" => K(ConsoleKey.Home), "end" => K(ConsoleKey.End), "pageup" or "pgup" => K(ConsoleKey.PageUp),
                "pagedown" or "pgdn" => K(ConsoleKey.PageDown), "delete" or "del" => K(ConsoleKey.Delete),
                _ => null,
            };
            if (key is null) { error = $"Unknown key \"{raw}\". Use up, down, left, right, enter, escape, tab, space, backspace, home, end, pageup, pagedown, delete, or type:text."; return false; }
            for (int i = 0; i < Math.Clamp(times, 1, 50); i++) list.Add(key.Value);
        }
        return true;
    }

    private static ConsoleKeyInfo K(ConsoleKey k, char c = '\0') => new(c, k, false, false, false);

    internal static void TurnStarted(string goal)
    {
        lock (Gate) { _turnGoal = goal; _turnStart = DateTime.UtcNow; RecentTools.Clear(); }
    }

    internal static void TurnEnded() { lock (Gate) _turnGoal = null; }

    internal static void ToolCalled(string tool)
    {
        lock (Gate)
        {
            RecentTools.AddLast(tool);
            while (RecentTools.Count > 5) RecentTools.RemoveFirst();
        }
    }

    /// <summary>The TUI modal loop polls this: a voice answer for the open question, if one was given.</summary>
    internal static bool TryTakeAnswer(out PromptAnswer answer) => _answers.TryDequeue(out answer!);

    /// <summary>The modal loop's poll: a voice answer for <paramref name="question"/>, never for a human-only one
    /// (a queued answer is discarded instead, so it cannot land on a security, consent or approval prompt).</summary>
    internal static bool TryTakeAnswerFor(string question, out PromptAnswer answer)
    {
        if (IsHumanOnly(question)) { while (_answers.TryDequeue(out _)) { } answer = null!; return false; }
        return TryTakeAnswer(out answer);
    }

    // ------------------------------------------------------------ reading + acting (voice session)

    /// <summary>The open question, or null.</summary>
    internal static OpenQuestion? Question { get { lock (Gate) return _question; } }

    /// <summary>A short plain-text status for the voice model (not read verbatim; it summarizes).</summary>
    internal static string Status()
    {
        string? lead = SingleAgentOrchestrator.LeadName;
        var sb = new System.Text.StringBuilder();
        sb.Append(lead is null ? "No agent session is open (the main menu is showing). " : $"Agent: {lead}. ");
        lock (Gate)
        {
            if (SingleAgentOrchestrator.TurnRunning && _turnGoal != null)
            {
                sb.Append($"Working for {(int)(DateTime.UtcNow - _turnStart).TotalSeconds} s on: {Clip(_turnGoal, 300)}. ");
                if (RecentTools.Count > 0) sb.Append($"Recent tools: {string.Join(", ", RecentTools)}. ");
            }
            else if (lead != null) sb.Append("Idle, waiting for a request. ");
            if (_question != null) sb.Append($"Waiting for the user to answer: {Describe(_question)} ");
            if (_panelTitle != null)
                sb.Append($"The {_panelTitle} panel is open on screen (use panel_keys to move in it, enter to open, escape to close). " +
                          $"It shows:\n{_panelText}");
        }
        return sb.ToString().Trim();
    }

    /// <summary>
    /// Answer the open question with the user's spoken <paramref name="answer"/>: an option number, an option's words,
    /// "yes"/"no" for confirms, several options ("1 and 3") for multi-select, free text for text questions, or
    /// "cancel". Returns what happened, for the voice model.
    /// </summary>
    internal static string Answer(string answer)
    {
        var q = Question;
        if (q is null) return "There is no question on screen.";
        if (q.HumanOnly)
            return "This is a security or consent question: only the user can answer it, with the keyboard or mouse. " +
                   "Read it to them and ask them to answer it on screen.";
        var a = (answer ?? "").Trim();
        if (a.Length == 0) return "The answer was empty. Ask the user again.";
        if (a.Equals("cancel", StringComparison.OrdinalIgnoreCase) || a.Equals("never mind", StringComparison.OrdinalIgnoreCase))
        {
            _answers.Enqueue(new PromptAnswer(-1, null, null, Cancel: true));
            return "Cancelled the question.";
        }
        if (q.Kind == PromptModalView.Kind.Text)
        {
            _answers.Enqueue(new PromptAnswer(-1, null, a, false));
            return "Answered.";
        }
        if (q.Kind == PromptModalView.Kind.MultiSelect)
        {
            var picks = a.Split([',', ';', '+', '&'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .SelectMany(p => p.Split(" and ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Select(p => Match(q.Choices, p)).ToList();
            if (picks.Count == 0 || picks.Any(i => i < 0))
                return $"Could not match that to the options: {Options(q.Choices)}. Ask the user which ones.";
            _answers.Enqueue(new PromptAnswer(picks[0], picks.Distinct().OrderBy(i => i).ToList(), null, false));
            return $"Selected: {string.Join(", ", picks.Distinct().Select(i => q.Choices[i]))}.";
        }
        int idx = Match(q.Choices, a);
        if (idx < 0) return $"Could not match that to the options: {Options(q.Choices)}. Ask the user which one.";
        _answers.Enqueue(new PromptAnswer(idx, null, null, false));
        return $"Selected: {q.Choices[idx]}.";
    }

    /// <summary>Index of the option <paramref name="said"/> means (number, ordinal, yes/no, exact or contained words), or -1.</summary>
    internal static int Match(IReadOnlyList<string> choices, string said)
    {
        // A confirm: only a clear yes approves, as when typed. "First check the backup" or "don't say yes" is no answer.
        if (choices is ["Yes", "No"]) return MuxConsole.IsYes(said) ? 0 : MuxConsole.IsNo(said) ? 1 : -1;
        var s = said.Trim().TrimEnd('.', '!', '?').Trim();
        string[] ordinals = ["first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth", "tenth"];
        string[] numbers = ["one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten"];
        var low = s.ToLowerInvariant().Replace("option ", "").Replace("number ", "").Replace("the ", "").Trim();
        if (int.TryParse(low, out int n) && n >= 1 && n <= choices.Count) return n - 1;
        int o = Array.FindIndex(ordinals, x => low.StartsWith(x)); if (o >= 0 && o < choices.Count) return o;
        int w = Array.IndexOf(numbers, low); if (w >= 0 && w < choices.Count) return w;
        int exact = choices.ToList().FindIndex(c => c.Equals(s, StringComparison.OrdinalIgnoreCase)); if (exact >= 0) return exact;
        if (low is "yes" or "yeah" or "yep" or "sure" or "ok" or "okay")
        { int y = choices.ToList().FindIndex(c => c.StartsWith("yes", StringComparison.OrdinalIgnoreCase)); if (y >= 0) return y; }
        if (low is "no" or "nope")
        { int no = choices.ToList().FindIndex(c => c.StartsWith("no", StringComparison.OrdinalIgnoreCase)); if (no >= 0) return no; }
        var hits = Enumerable.Range(0, choices.Count)
            .Where(i => choices[i].Contains(s, StringComparison.OrdinalIgnoreCase) || s.Contains(choices[i], StringComparison.OrdinalIgnoreCase)).ToList();
        return hits.Count == 1 ? hits[0] : -1;
    }

    /// <summary>Stop the running turn (the same as pressing Esc). Returns what happened.</summary>
    internal static string StopTurn()
    {
        if (!SingleAgentOrchestrator.TurnRunning) return "Nothing is running.";
        return StopTurnHook() ? "Stopped the running task." : "Could not stop the task from here.";
    }

    /// <summary>Cancels the active turn; set by the orchestrator for the turn's lifetime (tests replace it).</summary>
    internal static Func<bool> StopTurnHook = () => false;

    /// <summary>Commands that end the session or drop its history: run only after the user said yes out loud.</summary>
    internal static readonly string[] SessionEnding = ["/qc", "/qm", "/exit", "/quit", "/wipe", "/undo", "/detach"];

    /// <summary>
    /// Check a slash command the voice model wants to run. Null = allowed; otherwise why not (for the voice model).
    /// Every command is allowed unless the user blocked it (<c>speech.blockedCommands</c>); session-ending ones need
    /// <paramref name="confirmed"/> (the user said yes after being asked). Shell escapes are never allowed by voice.
    /// </summary>
    internal static string? CheckCommand(string line, bool confirmed, IReadOnlyCollection<string>? blocked)
    {
        var t = (line ?? "").Trim();
        if (t.StartsWith('!')) return "Shell commands cannot be run by voice. Ask the agent (ask_agent) to do it instead.";
        if (!t.StartsWith('/')) return "Not a slash command. Use ask_agent for requests.";
        var name = t.Split(' ', 2)[0].ToLowerInvariant();
        static string One(string word) => word.Equals("/apps", StringComparison.OrdinalIgnoreCase) ? "/extensions" : word;   // the same command
        if (blocked != null && blocked.Any(b => string.Equals(One("/" + b.Trim().TrimStart('/')), One(name), StringComparison.OrdinalIgnoreCase)))
            return $"{name} is blocked for voice in this setup (speech.blockedCommands).";
        if (SessionEnding.Contains(name) && !confirmed)
            return $"{name} ends or clears the session. Ask the user to confirm out loud, then call run_command again with confirmed true.";
        return null;
    }

    // ------------------------------------------------------------ helpers

    private static void Raise(string text, Func<bool>? stillTrue = null)
    {
        try { Progress?.Invoke(text); } catch { /* listeners never break the caller */ }
        try { ProgressChecked?.Invoke(text, stillTrue ?? Always); } catch { }
    }

    private static readonly Func<bool> Always = () => true;

    internal static void RaiseTurnEnded(string outcome) => Raise(outcome == "ok" ? "The agent finished." : $"The agent stopped ({outcome}).");

    private static string Describe(OpenQuestion q) => (q.HumanOnly ? "(the user must answer this one on screen) " : "") + q.Kind switch
    {
        PromptModalView.Kind.Text => $"\"{Clip(q.Text, 400)}\" (free text answer)",
        PromptModalView.Kind.MultiSelect => $"\"{Clip(q.Text, 400)}\" (pick one or more): {Options(q.Choices)}",
        _ => $"\"{Clip(q.Text, 400)}\" (pick one): {Options(q.Choices)}",
    };

    private static string Options(IReadOnlyList<string> c) => string.Join("; ", c.Select((x, i) => $"{i + 1}. {Clip(x, 80)}"));

    private static string Clip(string s, int n) { s = s.Replace('\r', ' ').Replace('\n', ' ').Trim(); return s.Length <= n ? s : s[..n] + "..."; }

    /// <summary>Reset (tests, session end).</summary>
    internal static void Reset()
    {
        lock (Gate) { _question = null; _turnGoal = null; _panelTitle = null; _panelText = null; RecentTools.Clear(); }
        while (_answers.TryDequeue(out _)) { }
    }
}
