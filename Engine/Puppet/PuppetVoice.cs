namespace MuxSwarm.Engine.Puppet;

/// <summary>
/// What Puppet tells a voice front end while it works. Puppet never narrates its actions: normal work only updates what
/// the voice knows (<see cref="Note"/>, never spoken), so the user can ask what it is doing. The voice speaks only when
/// Puppet is stuck or was stopped (<see cref="Milestone"/>) and for the spoken pause before a send or delete
/// (<see cref="Say"/>). Finishing the task is the agent's answer, which the voice already speaks.
/// </summary>
internal interface IPuppetVoice
{
    /// <summary>Context for the voice model; never spoken unless the user asks.</summary>
    void Note(string text);
    /// <summary>Puppet is stuck, failed or was stopped: the voice says it in one short sentence.</summary>
    void Milestone(string text);
    /// <summary>Say <paramref name="text"/> now (the pause before a send or delete).</summary>
    void Say(string text);
    /// <summary>Block until the line passed to <see cref="Say"/> was heard, so the pause after it is time the user can
    /// really use (a half-duplex mic is muted while the voice speaks). Returns early when <paramref name="stop"/> fires and
    /// gives up after a while when nothing is spoken.</summary>
    void WaitHeard(CancellationToken stop) { }
    /// <summary>At the end of the pause: if the user is talking, or just did, block until their words are known (they may
    /// be "stop"). Bounded; returns early when <paramref name="stop"/> fires.</summary>
    void WaitUserDone(CancellationToken stop) { }
}

/// <summary>
/// The seam between Puppet and a voice front end (voice-neutral: Puppet knows nothing about speech). The voice layer sets
/// <see cref="Listener"/> while live voice runs and <see cref="Offer"/> to offer voice when Puppet turns on.
/// </summary>
internal static class PuppetVoice
{
    private static volatile IPuppetVoice? _listener;

    /// <summary>The voice listening to Puppet, or null when no live voice runs (then nothing is said or paused).</summary>
    internal static IPuppetVoice? Listener { get => _listener; set => _listener = value; }

    /// <summary>
    /// Called once per Mux session when Puppet turns on (<c>/puppet</c> or <c>/puppet live</c>): may ask the user whether to
    /// turn on live voice and start it. Returns a line to show, or null. Null hook = no offer.
    /// </summary>
    internal static Func<AppConfig, string?>? Offer { get; set; }

    /// <summary>How long Puppet waits, once the user heard it say so, before a send or delete (they can say stop).</summary>
    internal const int ConfirmPauseMs = 3000;

    /// <summary>Failed batches in a row after which Puppet counts as stuck.</summary>
    internal const int StuckAfter = 3;

    private static readonly string[] SendWords = ["send", "submit", "post", "publish", "reply all", "forward"];
    private static readonly string[] DeleteWords = ["delete", "remove", "erase", "discard", "empty trash", "empty recycle", "permanently", "uninstall"];
    private static readonly string[] PayWords = ["pay", "purchase", "buy now", "place order", "checkout", "confirm order", "transfer"];

    /// <summary>
    /// What a send, delete or pay type action would do, as the start of a spoken sentence ("Sending", "Deleting",
    /// "Paying"), or null for ordinary actions. Matched on the clicked element's role and name (when the action named an
    /// element id) and on the model's stated reason, and on the keys: Delete / Shift+Delete delete; Ctrl+Enter and Alt+S
    /// send in common mail and chat apps. Known limit: a click by coordinates whose reason does not say what it does is
    /// not recognized (there is no name to match).
    /// </summary>
    internal static string? Risky(PuppetAction a)
    {
        if (a.Kind == PuppetActionKind.Keypress && a.Keys is { } keys)
        {
            var k = keys.Replace(" ", "").ToLowerInvariant();
            if (k is "delete" or "del" or "shift+delete" or "shift+del") return "Deleting";
            if (k is "ctrl+enter" or "ctrl+return" or "control+enter" or "alt+s" or "cmd+enter") return "Sending";
            return null;
        }
        if (a.Kind is not (PuppetActionKind.Click or PuppetActionKind.DoubleClick)) return null;
        // The element's own name wins over whatever the model wrote ("reply to the thread" on a Send button is a send).
        var what = ((a.Target ?? "") + " " + (a.Reason ?? "")).Trim().ToLowerInvariant();
        if (what.Length == 0) return null;
        if (DeleteWords.Any(w => ContainsWord(what, w))) return "Deleting";
        if (PayWords.Any(w => ContainsWord(what, w))) return "Paying";
        if (SendWords.Any(w => ContainsWord(what, w))) return "Sending";
        return null;
    }

    private static bool ContainsWord(string text, string word)
    {
        for (int i = text.IndexOf(word, StringComparison.Ordinal); i >= 0; i = text.IndexOf(word, i + 1, StringComparison.Ordinal))
        {
            bool start = i == 0 || !char.IsLetter(text[i - 1]);
            int end = i + word.Length;
            // "send" also matches "sending" / "sends"; "pay" does not match "paypal page" mid-word starts only.
            bool stop = end >= text.Length || !char.IsLetter(text[end]) || text[end..].StartsWith("ing", StringComparison.Ordinal) || text[end] == 's';
            if (start && stop) return true;
        }
        return false;
    }
}
