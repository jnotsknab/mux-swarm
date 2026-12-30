using System.Text.RegularExpressions;

namespace MuxSwarm.Engine.Puppet;

/// <summary>What the gate decided for one action.</summary>
internal enum PuppetVerdict { Allow, Ask, Refuse }

/// <summary>A gate decision with the reason shown to the user (ask) or the model (refuse).</summary>
internal sealed record PuppetDecision(PuppetVerdict Verdict, string Why)
{
    public static readonly PuppetDecision Allowed = new(PuppetVerdict.Allow, "");
}

/// <summary>
/// The safety gate every Puppet action passes before it touches the real desktop: out-of-frame points, secrets and
/// the rate limit are refused; then the approval policy decides (<c>all</c> asks for everything; <c>risky</c> asks for
/// submit/delete/close keys, newlines in typed text, drags, password fields, Mux's own window and risky stated reasons;
/// <c>none</c> asks nothing). Pure decision logic: the host supplies the facts.
/// </summary>
internal sealed class PuppetGate
{
    private static readonly Regex RiskyWords = new(
        @"\b(send|sends|sent|delete|deletes|remove|erase|wipe|pay|payment|buy|purchase|order|checkout|submit|publish|post|transfer|uninstall|format|sign out|log out)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> RiskyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "enter", "return", "ctrl+enter", "ctrl+return", "delete", "del", "shift+delete", "shift+del",
        "alt+f4", "ctrl+w", "ctrl+q", "ctrl+shift+w", "ctrl+shift+q", "win+l", "ctrl+alt+delete", "ctrl+alt+del",
        "ctrl+shift+delete", "ctrl+d",
    };

    private static readonly string[] ModOrder = ["ctrl", "alt", "shift", "win"];

    private readonly string _policy;
    private readonly int _perMinute;
    private readonly Func<IEnumerable<string>> _secrets;
    private readonly Func<int, bool> _isMuxProcess;
    private readonly Queue<long> _recent = new();

    /// <param name="policy"><c>risky</c>, <c>all</c> or <c>none</c> (anything else = <c>risky</c>).</param>
    /// <param name="perMinute">Most actions per minute (0 = unlimited).</param>
    /// <param name="secrets">Values that must never be typed (provider keys, auth tokens).</param>
    /// <param name="isMuxProcess">True for a process id that belongs to Mux or the terminal it runs in.</param>
    public PuppetGate(string? policy, int perMinute, Func<IEnumerable<string>> secrets, Func<int, bool> isMuxProcess)
    {
        var p = policy?.Trim().ToLowerInvariant();
        _policy = p is "all" or "none" ? p : "risky";
        _perMinute = perMinute;
        _secrets = secrets;
        _isMuxProcess = isMuxProcess;
    }

    /// <summary>The effective policy.</summary>
    public string Policy => _policy;

    /// <summary>Decide <paramref name="a"/>. <paramref name="nowMs"/> is a monotonic clock (rate limit).</summary>
    public PuppetDecision Check(PuppetAction a, PuppetFrame frame, IPuppetHost host, long nowMs)
    {
        if (a.HasPoint && !frame.Contains(a.X, a.Y))
            return new(PuppetVerdict.Refuse, $"({a.X},{a.Y}) is outside the {frame.FrameWidth}x{frame.FrameHeight} screenshot");
        if (a.Kind == PuppetActionKind.Drag && !frame.Contains(a.X2, a.Y2))
            return new(PuppetVerdict.Refuse, $"({a.X2},{a.Y2}) is outside the {frame.FrameWidth}x{frame.FrameHeight} screenshot");
        if (a.Kind == PuppetActionKind.Type && ContainsSecret(a.Text))
            return new(PuppetVerdict.Refuse, "the text contains a secret from Mux's configuration; Puppet never types secrets");
        if (a.Kind == PuppetActionKind.Wait) return PuppetDecision.Allowed;
        if (!TakeRateSlot(nowMs))
            return new(PuppetVerdict.Refuse, $"rate limit: more than {_perMinute} actions in a minute; wait and try again");

        if (_policy == "none") return PuppetDecision.Allowed;
        if (_policy == "all") return new(PuppetVerdict.Ask, a.Describe());
        return RiskyReason(a, frame, host) is { } why ? new(PuppetVerdict.Ask, why) : PuppetDecision.Allowed;
    }

    /// <summary>Why <paramref name="a"/> is risky under the <c>risky</c> policy, or null.</summary>
    internal string? RiskyReason(PuppetAction a, PuppetFrame frame, IPuppetHost host)
    {
        if (a.Kind == PuppetActionKind.Keypress && IsRiskyKey(a.Keys)) return $"presses {a.Keys}";
        if (a.Kind == PuppetActionKind.Type && a.Text is { } t && (t.Contains('\n') || t.Contains('\r'))) return "types text that ends a line (submits)";
        if (a.Kind == PuppetActionKind.Drag) return "drags";
        if (a.Reason is { } r && RiskyWords.Match(r) is { Success: true } m) return $"says it will {m.Value.ToLowerInvariant()}";
        if (a.Kind is PuppetActionKind.Type or PuppetActionKind.Keypress)
        {
            if (host.FocusIsPassword()) return "types into a password field";
            if (_isMuxProcess(host.Foreground().Pid)) return "types into Mux's own window";
        }
        if (a.HasPoint)
        {
            var (sx, sy) = frame.ToScreen(a.X, a.Y);
            if (_isMuxProcess(host.ProcessAt(sx, sy))) return "clicks in Mux's own window";
        }
        return null;
    }

    /// <summary>True for submit/delete/close/quit combos (order of modifiers does not matter).</summary>
    internal static bool IsRiskyKey(string? keys)
    {
        if (string.IsNullOrWhiteSpace(keys)) return false;
        var parts = keys.ToLowerInvariant().Replace(" ", "").Split('+', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        string main = parts[^1];
        var mods = parts[..^1]
            .Select(p => p switch { "control" => "ctrl", "cmd" or "meta" or "super" => "win", "option" => "alt", _ => p })
            .Distinct()
            .OrderBy(p => Array.IndexOf(ModOrder, p));
        return RiskyKeys.Contains(string.Join("+", mods.Append(main)));
    }

    private bool ContainsSecret(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var s in _secrets())
            if (!string.IsNullOrEmpty(s) && s.Length >= 8 && text.Contains(s, StringComparison.Ordinal)) return true;
        return false;
    }

    private bool TakeRateSlot(long nowMs)
    {
        if (_perMinute <= 0) return true;
        while (_recent.Count > 0 && nowMs - _recent.Peek() >= 60_000) _recent.Dequeue();
        if (_recent.Count >= _perMinute) return false;
        _recent.Enqueue(nowMs);
        return true;
    }
}
