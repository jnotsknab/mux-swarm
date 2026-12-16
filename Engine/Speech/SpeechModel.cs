namespace MuxSwarm.Engine.Speech;

/// <summary>
/// <c>/speech model [id]</c>: pick the voice model from what your providers serve. It lists the active provider's models
/// and, when one is configured, the speech server's own (realtime: <c>speech.endpoint</c> or <c>speech.provider</c>;
/// local: <c>speech.local.narratorEndpoint</c>), each labelled with where it runs. The pick also sets where it runs: a
/// model from the active provider clears the configured server, so the realtime model (<c>speech.model</c>) or the
/// narrator (<c>speech.local.narratorModel</c>) is served by the active provider; a model from the configured server
/// keeps it. An id is looked up the same way (works by voice too). Saved to the config; applies when voice next starts.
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

    /// <summary>A place models come from: the configured speech server (<see cref="Configured"/>) or the active provider.</summary>
    private sealed record Source(string Label, ProviderConfig? Provider, bool Configured);

    /// <summary>
    /// Pick (or take <paramref name="id"/>), save, and return the line for the user plus whether anything changed.
    /// </summary>
    internal static async Task<(string Line, bool Changed)> Choose(string id, SpeechConfig cfg, CancellationToken ct)
    {
        bool local = string.Equals(cfg.Backend, "local", StringComparison.OrdinalIgnoreCase);
        string what = local ? "narrator" : "realtime voice model";
        string current = local ? (string.IsNullOrWhiteSpace(cfg.Local?.NarratorModel) ? "your current model" : cfg.Local!.NarratorModel) : cfg.Model;

        var sources = Sources(cfg, local);
        var loaded = await Task.WhenAll(sources.Select(async s => (Source: s, Result: await SafeCatalog(s.Provider, ct).ConfigureAwait(false))))
            .ConfigureAwait(false);
        bool labelled = sources.Count > 1;
        // Option text -> (model, source). Configured server first so its entries win a tie on the same id.
        var entries = new List<(string Text, string Model, Source Source)>();
        foreach (var (s, r) in loaded)
            foreach (var m in Order(r.Models, local))
                entries.Add((labelled ? $"{m}  ({s.Label})" : m, m, s));
        if (!local)
        {
            // Realtime/voice models first across both sources.
            var voice = entries.Where(e => IsVoice(e.Model)).ToList();
            if (voice.Count > 0) entries = voice.Concat(entries.Where(e => !IsVoice(e.Model))).ToList();
        }
        string failed = string.Join("; ", loaded.Where(x => x.Result.Models.Count == 0)
            .Select(x => $"{x.Source.Label}: {x.Result.Error ?? "no models"}"));

        string model; Source? from;
        var wanted = id.Trim();
        if (wanted.Length > 0)
        {
            // An id: run it where it is served (the configured server wins when both serve it); unknown = keep the source.
            var hit = entries.FirstOrDefault(e => e.Model.Equals(wanted, StringComparison.OrdinalIgnoreCase));
            model = hit.Text is null ? wanted : hit.Model;
            from = hit.Text is null ? null : hit.Source;
        }
        else
        {
            if (entries.Count == 0)
                return ($"Could not list models ({(failed.Length > 0 ? failed : "empty catalog")}). " +
                        $"Set one directly: /speech model <id>. Current {what}: {current}.", false);
            var options = entries.Select(e => e.Text).ToList();
            options.Add(SpeechSetup.Cancel);
            string note = failed.Length > 0 ? $" (not listed: {failed})" : "";
            var pick = Pick($"Pick the {what} (now: {current}){note}. It applies when voice next starts.", options);
            if (pick is null || pick == SpeechSetup.Cancel) return ($"Kept the {what}: {current}.", false);
            var chosen = entries.First(e => e.Text == pick);
            (model, from) = (chosen.Model, chosen.Source);
        }

        var next = SpeechSetup.Copy(cfg);
        bool toActive = from is { Configured: false } && sources.Any(s => s.Configured);
        if (local)
        {
            next.Local.NarratorModel = model;
            if (toActive) { next.Local.NarratorEndpoint = ""; next.Local.NarratorApiKeyEnvVar = ""; }
        }
        else
        {
            next.Model = model;
            if (toActive) { next.Endpoint = ""; next.ApiKeyEnvVar = ""; next.Headers = null; next.Provider = ""; }
        }
        SpeechCommand.SaveSpeech(next);
        string where = from is null ? (wanted.Length > 0 && entries.Count > 0 ? " (not in any model list; kept where it runs)" : "")
                                    : $" from {from.Label}";
        string restart = SpeechCommand.IsActive ? " Restart voice (/speech off, then start it again) to use it now." : "";
        return ($"Saved the {what}: {model}{where}.{restart}", true);
    }

    /// <summary>The configured speech server (if any) and the active provider, without duplicates.</summary>
    private static List<Source> Sources(SpeechConfig cfg, bool local)
    {
        var list = new List<Source>();
        var configured = local ? NarratorSource(cfg) : RealtimeSource(cfg);
        var active = App.ActiveProvider;
        bool hasConfigured = configured is not null && !ReferenceEquals(configured, active)
            && !(active is not null && configured.Name.Equals(active.Name, StringComparison.OrdinalIgnoreCase));
        if (hasConfigured) list.Add(new Source(Label(configured!), configured, true));
        if (active is not null || list.Count == 0) list.Add(new Source(active is null ? "no active provider" : Label(active), active, false));
        return list;
    }

    private static string Label(ProviderConfig p) =>
        Uri.TryCreate(p.Name, UriKind.Absolute, out var u) ? $"{u.Host}:{u.Port}" : p.Name;

    private static async Task<ProviderModelCatalog.Result> SafeCatalog(ProviderConfig? p, CancellationToken ct)
    {
        try { return await Catalog(p, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { return new ProviderModelCatalog.Result([], ex.Message); }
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
