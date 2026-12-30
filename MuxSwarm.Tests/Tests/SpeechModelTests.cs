using MuxSwarm.Engine;
using MuxSwarm.Engine.Speech;
using MuxSwarm.Engine.Tui;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// <c>/speech model</c> (pick the voice model from the provider's catalog) and the <c>/voice</c> -> <c>/speech dictate</c>
/// merge: <c>/voice</c> is gone everywhere and dictation is a <c>/speech</c> subcommand.
/// </summary>
[Collection("ConsoleState")]
public sealed class SpeechModelTests : IDisposable
{
    private readonly Func<ProviderConfig?, CancellationToken, Task<ProviderModelCatalog.Result>> _catalog = SpeechModel.Catalog;
    private readonly Func<string, IReadOnlyList<string>, string?> _pick = SpeechModel.Pick;
    private readonly Action<SpeechConfig> _save = SpeechCommand.SaveSpeech;
    private readonly ProviderConfig? _active = App.ActiveProvider;

    public SpeechModelTests() => App.ActiveProvider = new ProviderConfig { Name = "main", Endpoint = "http://127.0.0.1:1/v1" };

    public void Dispose()
    {
        SpeechModel.Catalog = _catalog; SpeechModel.Pick = _pick; SpeechCommand.SaveSpeech = _save; App.ActiveProvider = _active;
    }

    private static Task<ProviderModelCatalog.Result> Models(params string[] ids) =>
        Task.FromResult(new ProviderModelCatalog.Result(ids, null));

    [Fact]
    public async Task Realtime_ListsVoiceModelsFirst_AndSavesThePick()
    {
        ProviderConfig? asked = null; IReadOnlyList<string>? shown = null; SpeechConfig? saved = null;
        SpeechModel.Catalog = (p, _) => { asked = p; return Models("gpt-5.5", "claude-opus-5", "gpt-realtime-2.1", "grok-voice-latest"); };
        SpeechModel.Pick = (_, o) => { shown = o; return "grok-voice-latest"; };
        SpeechCommand.SaveSpeech = s => saved = s;

        var (line, changed) = await SpeechModel.Choose("", new SpeechConfig { Model = "gpt-realtime-2.1", Duplex = false }, CancellationToken.None);

        Assert.True(changed);
        Assert.Equal("main", asked!.Name);   // the active provider's catalog
        Assert.Equal(["gpt-realtime-2.1", "grok-voice-latest", "claude-opus-5", "gpt-5.5", SpeechSetup.Cancel], shown);
        Assert.Equal("grok-voice-latest", saved!.Model);
        Assert.Equal(false, saved.Duplex);   // other keys kept
        Assert.Contains("grok-voice-latest", line);
    }

    /// <summary>Catalog per source: the configured speech server (by endpoint) or the active provider ("main").</summary>
    private static Func<ProviderConfig?, CancellationToken, Task<ProviderModelCatalog.Result>> TwoSources(
        string[] configured, string[] active, System.Collections.Concurrent.ConcurrentBag<string>? asked = null) =>
        (p, _) =>
        {
            asked?.Add(p!.Endpoint + "|" + p.ApiKeyEnvVar);
            return p!.Name == "main" ? Models(active) : Models(configured);
        };

    [Fact]
    public async Task Realtime_ListsTheSpeechEndpoint_AndTheActiveProvider()
    {
        var asked = new System.Collections.Concurrent.ConcurrentBag<string>();
        IReadOnlyList<string>? shown = null;
        SpeechModel.Catalog = TwoSources(["gpt-realtime-2.1"], ["gpt-realtime-mini", "gpt-5.5"], asked);
        SpeechModel.Pick = (_, o) => { shown = o; return o[0]; };
        SpeechCommand.SaveSpeech = _ => { };
        await SpeechModel.Choose("", new SpeechConfig { Endpoint = "https://voice.example/v1", ApiKeyEnvVar = "VOICE_KEY" }, CancellationToken.None);

        Assert.Contains("https://voice.example/v1|VOICE_KEY", asked);   // the endpoint's own catalog, with its key
        Assert.Contains("http://127.0.0.1:1/v1|", asked);               // and the active provider's
        Assert.Equal(["gpt-realtime-2.1  (voice.example:443)", "gpt-realtime-mini  (main)", "gpt-5.5  (main)", SpeechSetup.Cancel], shown);
    }

    [Fact]
    public async Task Realtime_PickFromActiveProvider_ClearsTheSpeechEndpoint()
    {
        SpeechConfig? saved = null;
        SpeechModel.Catalog = TwoSources(["gpt-realtime-2.1"], ["gpt-realtime-mini"]);
        SpeechModel.Pick = (_, o) => o.First(x => x.Contains("(main)"));
        SpeechCommand.SaveSpeech = s => saved = s;
        var cfg = new SpeechConfig { Endpoint = "https://voice.example/v1", ApiKeyEnvVar = "VOICE_KEY", Provider = "other",
            Headers = new() { ["api-key"] = "x" }, Duplex = false };
        var (line, _) = await SpeechModel.Choose("", cfg, CancellationToken.None);

        Assert.Equal("gpt-realtime-mini", saved!.Model);
        Assert.Equal(("", "", "", null), (saved.Endpoint, saved.ApiKeyEnvVar, saved.Provider, saved.Headers));   // runs on the active provider
        Assert.Equal(false, saved.Duplex);
        Assert.Contains("from main", line);
    }

    [Fact]
    public async Task Local_NarratorEndpointSet_ActiveProviderModelsAreOfferedToo_AndPickingOneClearsTheEndpoint()
    {
        IReadOnlyList<string>? shown = null; SpeechConfig? saved = null;
        SpeechModel.Catalog = TwoSources(["chat-local"], ["claude-haiku-5-5", "text-embedding-3"]);
        SpeechModel.Pick = (_, o) => { shown = o; return o.First(x => x.StartsWith("claude-haiku-5-5", StringComparison.Ordinal)); };
        SpeechCommand.SaveSpeech = s => saved = s;
        var cfg = new SpeechConfig { Backend = "local", Local = new LocalSpeechConfig
            { NarratorEndpoint = "http://127.0.0.1:9100/v1", NarratorApiKeyEnvVar = "LOCAL_KEY", NarratorModel = "chat-local", SttEndpoint = "http://a/v1" } };
        await SpeechModel.Choose("", cfg, CancellationToken.None);

        Assert.Equal(["chat-local  (127.0.0.1:9100)", "claude-haiku-5-5  (main)", SpeechSetup.Cancel], shown);
        Assert.Equal("claude-haiku-5-5", saved!.Local.NarratorModel);
        Assert.Equal(("", ""), (saved.Local.NarratorEndpoint, saved.Local.NarratorApiKeyEnvVar));   // served by the active provider now
        Assert.Equal("http://a/v1", saved.Local.SttEndpoint);
    }

    [Fact]
    public async Task Local_PickFromNarratorServer_KeepsTheEndpoint()
    {
        SpeechConfig? saved = null;
        SpeechModel.Catalog = TwoSources(["chat-local", "chat-small"], ["claude-haiku-5-5"]);
        SpeechModel.Pick = (_, o) => o.First(x => x.StartsWith("chat-small", StringComparison.Ordinal));
        SpeechCommand.SaveSpeech = s => saved = s;
        var cfg = new SpeechConfig { Backend = "local", Local = new LocalSpeechConfig { NarratorEndpoint = "http://127.0.0.1:9100/v1", NarratorModel = "chat-local" } };
        await SpeechModel.Choose("", cfg, CancellationToken.None);
        Assert.Equal(("chat-small", "http://127.0.0.1:9100/v1"), (saved!.Local.NarratorModel, saved.Local.NarratorEndpoint));
    }

    [Theory]
    [InlineData("claude-haiku-5-5", "")]                            // served by the active provider -> endpoint cleared
    [InlineData("CHAT-LOCAL", "http://127.0.0.1:9100/v1")]          // served by the narrator server -> kept (case-insensitive)
    [InlineData("not-listed-anywhere", "http://127.0.0.1:9100/v1")] // unknown -> keep where it runs
    public async Task Local_DirectId_RunsWhereItIsServed(string id, string endpoint)
    {
        SpeechConfig? saved = null;
        SpeechModel.Catalog = TwoSources(["chat-local"], ["claude-haiku-5-5"]);
        SpeechModel.Pick = (_, _) => throw new InvalidOperationException("an id needs no picker");
        SpeechCommand.SaveSpeech = s => saved = s;
        var cfg = new SpeechConfig { Backend = "local", Local = new LocalSpeechConfig { NarratorEndpoint = "http://127.0.0.1:9100/v1" } };
        await SpeechModel.Choose(id, cfg, CancellationToken.None);
        Assert.Equal(endpoint, saved!.Local.NarratorEndpoint);
    }

    [Fact]
    public async Task OneSourceDown_TheOtherIsStillListed_AndTheFailureIsShown()
    {
        string? question = null; IReadOnlyList<string>? shown = null;
        SpeechModel.Catalog = (p, _) => p!.Name == "main" ? Models("claude-haiku-5-5")
            : Task.FromResult(new ProviderModelCatalog.Result([], "connection refused"));
        SpeechModel.Pick = (q, o) => { question = q; shown = o; return null; };
        SpeechCommand.SaveSpeech = _ => throw new InvalidOperationException("cancelled: nothing saved");
        var cfg = new SpeechConfig { Backend = "local", Local = new LocalSpeechConfig { NarratorEndpoint = "http://127.0.0.1:9100/v1" } };
        var (_, changed) = await SpeechModel.Choose("", cfg, CancellationToken.None);

        Assert.False(changed);
        Assert.Equal(["claude-haiku-5-5  (main)", SpeechSetup.Cancel], shown);
        Assert.Contains("127.0.0.1:9100: connection refused", question);
    }

    [Fact]
    public async Task Local_PicksTheNarrator_SkippingSpeechAndEmbeddingModels()
    {
        IReadOnlyList<string>? shown = null; SpeechConfig? saved = null;
        SpeechModel.Catalog = (_, _) => Models("gpt-realtime-2.1", "text-embedding-3", "whisper-1", "claude-haiku-5-5", "gpt-5.5-mini");
        SpeechModel.Pick = (_, o) => { shown = o; return "claude-haiku-5-5"; };
        SpeechCommand.SaveSpeech = s => saved = s;

        var cfg = new SpeechConfig { Backend = "local", Local = new LocalSpeechConfig { SttEndpoint = "http://a/v1", TtsEndpoint = "http://a/v1" } };
        await SpeechModel.Choose("", cfg, CancellationToken.None);

        Assert.Equal(["claude-haiku-5-5", "gpt-5.5-mini", SpeechSetup.Cancel], shown);
        Assert.Equal("claude-haiku-5-5", saved!.Local.NarratorModel);
        Assert.Equal("gpt-realtime-2.1", saved.Model);   // the realtime model is untouched
        Assert.Equal("http://a/v1", saved.Local.SttEndpoint);
    }

    [Fact]
    public async Task DirectId_SkipsTheCatalog_CancelAndEmptyCatalogSaveNothing()
    {
        int saves = 0;
        SpeechCommand.SaveSpeech = _ => saves++;
        SpeechModel.Catalog = (_, _) => throw new InvalidOperationException("catalog down");   // an id still saves
        var (_, changed) = await SpeechModel.Choose("gpt-realtime-mini", new SpeechConfig(), CancellationToken.None);
        Assert.True(changed); Assert.Equal(1, saves);

        SpeechModel.Catalog = (_, _) => Models("gpt-realtime-2.1");
        SpeechModel.Pick = (_, _) => null;
        Assert.False((await SpeechModel.Choose("", new SpeechConfig(), CancellationToken.None)).Changed);

        SpeechModel.Catalog = (_, _) => Task.FromResult(new ProviderModelCatalog.Result([], "HTTP 401"));
        var (line, ch) = await SpeechModel.Choose("", new SpeechConfig(), CancellationToken.None);
        Assert.False(ch);
        Assert.Contains("HTTP 401", line);
        Assert.Contains("/speech model <id>", line);
        Assert.Equal(1, saves);
    }

    [Fact]
    public void VoiceCommand_IsGone_DictateIsUnderSpeech()
    {
        Assert.DoesNotContain(TuiCommands.All, c => c.Cmd.Equals("/voice", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(TuiCommands.All, c => c.Cmd == "/speech dictate");
        Assert.Contains(TuiCommands.All, c => c.Cmd == "/speech model");
        Assert.Equal("Usage", SpeechCommand.Parse("/speech voice", "live").ToString());
        Assert.Equal("dictate vol 7", SpeechCommand.Arg("/speech dictate vol 7").ToLowerInvariant());
        Assert.Equal("vol 7", SpeechCommand.Rest("/speech dictate vol 7"));
        Assert.Equal("gpt-Realtime-2.1", SpeechCommand.Rest("/speech model gpt-Realtime-2.1"));   // ids keep their case
    }

    [Theory]
    [InlineData("/voice", "/speech dictate")]
    [InlineData("/voice auto", "/speech dictate auto")]
    [InlineData("  /VOICE vol 7 ", "/speech dictate vol 7")]
    [InlineData("/voicemail", null)]
    [InlineData("/speech dictate", null)]
    public void OldVoiceCommand_MapsToSpeechDictate(string line, string? expected)
    {
        Assert.Equal(expected, SpeechCommand.FromOldVoice(line));
        Assert.Equal(expected is not null || line.Contains("/speech"), SpeechCommand.Matches(line));
    }
}
