namespace MuxSwarm.Engine.Speech;

/// <summary>
/// <c>/speech model [id]</c>: pick the voice model from what your provider serves. For the realtime backend it sets
/// <c>speech.model</c> (realtime/voice models listed first) from the speech target's own catalog: <c>speech.endpoint</c>,
/// else <c>speech.provider</c>, else the active provider. For the local backend it sets the narrator
/// (<c>speech.local.narratorModel</c>) from the narrator endpoint, or the active provider (then the narrator endpoint is
/// cleared). With an id it sets it directly (works by voice too). Saved to the config; applies when voice next starts.
/// </summary>
internal static class SpeechModel
{
    /// <summary>Loads a provider's model ids; tests replace it.</summary>
    internal static Func<ProviderConfig?, CancellationToken, Task<ProviderModelCatalog.Result>> Catalog =
        (p, ct) => ProviderModelCatalog.LoadAsync(p, ct);

    /// <summary>Picks one of the options; null = cancelled. Tests replace it.</summary>
    internal static Func<string, IReadOnlyList<string>, string?> Pick = (question, options) =>
    {
        var choice = MuxConsole.Select(question, options);
        return choice == SpeechSetup.Cancel ? null : choice;
    };

    /// <summary>Handle <c>/speech model</c> with <paramref name="id"/> (empty = picker) against <paramref name="cfg"/>.</summary>
    internal static void Run(string id, SpeechConfig cfg)
    {
        var (line, ok) = Choose(id, cfg, CancellationToken.None).GetAwaiter().GetResult();
        if (ok) MuxConsole.WriteSuccess(line); else MuxConsole.WriteMuted(line);
    }

    /// <summary>
    /// Pick (or take <paramref name="id"/>), save, and return the line for the user plus whether anything changed.
    /// </summary>
    internal static async Task<(string Line, bool Changed)> Choose(string id, SpeechConfig cfg, CancellationToken ct)
    {
        bool local = string.Equals(cfg.Backend, "local", StringComparison.OrdinalIgnoreCase);
        var source = local ? NarratorSource(cfg) : RealtimeSource(cfg);
        string what = local ? "narrator" : "realtime voice model";
        string current = local ? (string.IsNullOrWhiteSpace(cfg.Local?.NarratorModel) ? "your current model" : cfg.Local!.NarratorModel) : cfg.Model;

        string? pick = id.Trim();
        if (pick.Length == 0)
        {
            var result = await Catalog(source, ct).ConfigureAwait(false);
            if (result.Models.Count == 0)
                return ($"Could not list models from {source?.Name ?? "the provider"} ({result.Error ?? "empty catalog"}). " +
                        $"Set one directly: /speech model <id>. Current {what}: {current}.", false);
            var options = Order(result.Models, local).ToList();
            options.Add(SpeechSetup.Cancel);
            pick = Pick($"Pick the {what} from {source?.Name ?? "your provider"} (now: {current}). It applies when voice next starts.", options);
            if (pick is null || pick == SpeechSetup.Cancel) return ($"Kept the {what}: {current}.", false);
        }

        var next = SpeechSetup.Copy(cfg);
        if (local)
        {
            next.Local.NarratorModel = pick;
            if (string.IsNullOrWhiteSpace(cfg.Local?.NarratorEndpoint)) next.Local.NarratorEndpoint = "";
        }
        else next.Model = pick;
        SpeechCommand.SaveSpeech(next);
        string restart = SpeechCommand.IsActive ? " Restart voice (/speech off, then start it again) to use it now." : "";
        return ($"Saved the {what}: {pick}.{restart}", true);
    }

    /// <summary>Realtime/voice models first (they are the only ones that can talk), then the rest, each group sorted.</summary>
    internal static IEnumerable<string> Order(IReadOnlyList<string> models, bool local)
    {
        if (local)
            // A narrator only writes short replies: skip models that cannot chat (speech, image, embedding).
            return models.Where(m => !IsVoice(m) && !NotChat(m)).OrderBy(m => m, StringComparer.Ordinal);
        var voice = models.Where(IsVoice).OrderBy(m => m, StringComparer.Ordinal).ToList();
        return voice.Count > 0 ? voice.Concat(models.Where(m => !IsVoice(m)).OrderBy(m => m, StringComparer.Ordinal))
                               : models.OrderBy(m => m, StringComparer.Ordinal);
    }

    /// <summary>True for model ids that look like realtime or speech models.</summary>
    internal static bool IsVoice(string id) =>
        id.Contains("realtime", StringComparison.OrdinalIgnoreCase) || id.Contains("voice", StringComparison.OrdinalIgnoreCase)
        || id.Contains("audio", StringComparison.OrdinalIgnoreCase) || id.Contains("live", StringComparison.OrdinalIgnoreCase)
        || id.Contains("speech", StringComparison.OrdinalIgnoreCase) || id.Contains("tts", StringComparison.OrdinalIgnoreCase)
        || id.Contains("whisper", StringComparison.OrdinalIgnoreCase) || id.Contains("transcribe", StringComparison.OrdinalIgnoreCase);

    private static bool NotChat(string id) =>
        id.Contains("embed", StringComparison.OrdinalIgnoreCase) || id.Contains("image", StringComparison.OrdinalIgnoreCase)
        || id.Contains("dall-e", StringComparison.OrdinalIgnoreCase) || id.Contains("moderation", StringComparison.OrdinalIgnoreCase);

    /// <summary>Where the realtime socket goes, as a provider for its model catalog.</summary>
    internal static ProviderConfig? RealtimeSource(SpeechConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.Endpoint))
            return new ProviderConfig { Name = cfg.Endpoint.Trim(), Endpoint = cfg.Endpoint.Trim(), ApiKeyEnvVar = Blank(cfg.ApiKeyEnvVar), Headers = cfg.Headers };
        if (!string.IsNullOrWhiteSpace(cfg.Provider))
            return App.Config.LlmProviders.FirstOrDefault(p => p.Name.Equals(cfg.Provider.Trim(), StringComparison.OrdinalIgnoreCase)) ?? App.ActiveProvider;
        return App.ActiveProvider;
    }

    /// <summary>Where the narrator runs, as a provider for its model catalog.</summary>
    internal static ProviderConfig? NarratorSource(SpeechConfig cfg)
    {
        var l = cfg.Local;
        if (l is not null && !string.IsNullOrWhiteSpace(l.NarratorEndpoint))
            return new ProviderConfig { Name = l.NarratorEndpoint.Trim(), Endpoint = l.NarratorEndpoint.Trim(), ApiKeyEnvVar = Blank(l.NarratorApiKeyEnvVar) };
        return App.ActiveProvider;
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
