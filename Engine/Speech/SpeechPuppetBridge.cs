using MuxSwarm.Engine.Puppet;

namespace MuxSwarm.Engine.Speech;

/// <summary>
/// Live voice + Puppet (Stage A: voice drives the agent, the agent drives Puppet). While a live voice session runs it
/// listens to Puppet through <see cref="PuppetVoice"/>: Puppet's work is context only (never spoken), "stuck" is a
/// milestone, the pause before a send or delete is said at once, and a stop word stops Puppet too. <c>/puppet</c> offers
/// live voice once per session; with no realtime voice model set up it recommends local speech.
/// </summary>
internal static class SpeechPuppetBridge
{
    /// <summary>The listener Puppet reports to while voice runs.</summary>
    private sealed class Listener(Action<string> say, Action<CancellationToken>? waitHeard, Action<CancellationToken>? waitUserDone) : IPuppetVoice
    {
        public void Note(string text) => VoiceBridge.Note(text);
        public void Milestone(string text) => VoiceBridge.Milestone(text);
        public void Say(string text) => say(text);
        public void WaitHeard(CancellationToken stop) => waitHeard?.Invoke(stop);
        public void WaitUserDone(CancellationToken stop) => waitUserDone?.Invoke(stop);
    }

    private static readonly object Gate = new();
    private static int _attached;

    /// <summary>Attach while a live voice session runs; dispose the result when it ends. <paramref name="say"/> speaks a
    /// line at once (the session's own milestone path); <paramref name="waitHeard"/> and <paramref name="waitUserDone"/>
    /// are <see cref="IPuppetVoice.WaitHeard"/> and <see cref="IPuppetVoice.WaitUserDone"/>.</summary>
    internal static IDisposable Attach(Action<string> say, Action<CancellationToken>? waitHeard = null, Action<CancellationToken>? waitUserDone = null)
    {
        var listener = new Listener(say, waitHeard, waitUserDone);
        lock (Gate)
        {
            PuppetVoice.Listener = listener;
            if (_attached++ == 0) VoiceBridge.StopWord += OnStopWord;
        }
        return new Detach(listener);
    }

    private sealed class Detach(IPuppetVoice listener) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            lock (Gate)
            {
                if (ReferenceEquals(PuppetVoice.Listener, listener)) PuppetVoice.Listener = null;
                if (--_attached == 0) VoiceBridge.StopWord -= OnStopWord;
            }
        }
    }

    /// <summary>"Stop" said out loud stops Puppet, the same as Esc.</summary>
    private static void OnStopWord()
    {
        if (PuppetCommand.IsActive) MuxConsole.WriteInfo(PuppetCommand.Stop("voice") + " (you said stop)");
    }

    /// <summary>Asks the user a yes/no question; tests replace it. No by default: Esc takes the default, and turning a
    /// microphone on needs an explicit yes.</summary>
    internal static Func<string, bool> Ask = q => MuxConsole.Confirm(q, defaultValue: false);

    /// <summary>Runs a <c>/speech</c> line; tests replace it.</summary>
    internal static Action<string> RunSpeech = line => SpeechCommand.Run(line);

    /// <summary>Install the <c>/puppet</c> voice offer when the assembly loads (it only sets a delegate).</summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Install() => PuppetVoice.Offer ??= Offer;

    /// <summary>
    /// The offer made when Puppet turns on: "Turn on live voice?". Yes starts <c>/speech live</c> with the configured
    /// backend; when that is realtime but no realtime voice model is set up, it recommends and starts <c>/speech local</c>
    /// (which runs the guided setup the first time). Returns a line to show, or null.
    /// </summary>
    internal static string? Offer(AppConfig config)
    {
        if (SpeechCommand.IsActive) return null;
        var speech = config.Speech ?? new SpeechConfig();
        bool local = string.Equals(speech.Backend, "local", StringComparison.OrdinalIgnoreCase);
        bool realtimeReady = !local && HasRealtimeModel(speech);
        string question = local || realtimeReady
            ? "Turn on live voice? You can talk to the agent while it works; say \"stop\" to stop it."
            : "Turn on live voice? No realtime voice model is set up, so Mux recommends local speech (it runs on this computer; " +
              "the first time, a short guided setup picks the servers).";
        if (!Ask(question)) return "Live voice not started (/speech live or /speech local any time).";
        RunSpeech(local || realtimeReady ? "/speech live" : "/speech local");
        return null;
    }

    /// <summary>True when the config names a realtime voice model and somewhere to reach it (its own endpoint, a named
    /// provider, or an active provider).</summary>
    internal static bool HasRealtimeModel(SpeechConfig speech) =>
        !string.IsNullOrWhiteSpace(speech.Model)
        && (!string.IsNullOrWhiteSpace(speech.Endpoint) || !string.IsNullOrWhiteSpace(speech.Provider) || App.ActiveProvider is not null);
}
