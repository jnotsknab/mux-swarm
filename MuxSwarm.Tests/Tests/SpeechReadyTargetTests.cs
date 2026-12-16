using System.Net.WebSockets;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Proxy;
using MuxSwarm.Engine.Speech;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// The speech target when <c>speech.provider</c> is the local sidecar but chat uses another provider: the sidecar key is
/// only exported once the sidecar starts, so both <c>/speech live</c> and the web Live relay must start it and resolve again.
/// </summary>
[Collection("ConsoleState")]
public sealed class SpeechReadyTargetTests : IAsyncLifetime
{
    private readonly AppConfig _config = App.Config;
    private readonly ProviderConfig? _active = App.ActiveProvider;
    private readonly Func<CancellationToken, Task> _ensure = SpeechCommand.EnsureSidecar;
    private readonly string? _key = Environment.GetEnvironmentVariable(CliProxyManager.ClientKeyEnvVar);
    private FakeRealtimeServer _provider = null!;
    private int _starts;

    public async Task InitializeAsync()
    {
        _provider = await FakeRealtimeServer.StartAsync();
        Environment.SetEnvironmentVariable(CliProxyManager.ClientKeyEnvVar, null);   // not exported: chat uses another provider
        var chat = new ProviderConfig { Name = "Chat", Endpoint = "http://127.0.0.1:9/v1", ApiKeyEnvVar = "MUX_TEST_UNUSED_KEY" };
        var sidecar = new ProviderConfig { Name = "Sidecar", Endpoint = _provider.Endpoint, ApiKeyEnvVar = CliProxyManager.ClientKeyEnvVar };
        App.Config = new AppConfig { LlmProviders = [chat, sidecar], Speech = new SpeechConfig { Provider = "Sidecar", Model = "m" } };
        App.ActiveProvider = chat;
        SpeechCommand.EnsureSidecar = _ =>
        {
            Interlocked.Increment(ref _starts);
            Environment.SetEnvironmentVariable(CliProxyManager.ClientKeyEnvVar, "sidecar-key");   // what starting it exports
            return Task.CompletedTask;
        };
    }

    public async Task DisposeAsync()
    {
        App.Config = _config;
        App.ActiveProvider = _active;
        SpeechCommand.EnsureSidecar = _ensure;
        Environment.SetEnvironmentVariable(CliProxyManager.ClientKeyEnvVar, _key);
        await _provider.DisposeAsync();
    }

    [Fact]
    public async Task ResolveReadyTarget_StartsTheSidecar_ThenCarriesItsKey()
    {
        var target = await SpeechCommand.ResolveReadyTargetAsync(App.Config.Speech!, CancellationToken.None);
        Assert.Equal(1, _starts);
        Assert.Equal("sidecar-key", target.ApiKey);
    }

    [Fact]
    public async Task WebRelay_DefaultConnect_StartsTheSidecar_AndAuthenticates()
    {
        // The relay's real Connect (not a test stub) must take the same path as /speech live.
        await using var rt = await SpeechLiveRelay.Connect(App.Config.Speech!, CancellationToken.None);
        await _provider.WaitConnectedAsync();
        Assert.Equal(1, _starts);
        Assert.Equal("Bearer sidecar-key", _provider.Headers!["Authorization"].ToString());
    }
}
