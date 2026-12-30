using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using MuxSwarm.Engine;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// One WebSocket message on /ws is one user message, however long it is: the server reads in 8 KB pieces, and a pasted
/// prompt longer than that must not arrive as several turns.
/// </summary>
[Collection("ConsoleState")]   // ServeMode's client list and input channel are process-wide
public sealed class ServeWebSocketMessageTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private readonly ClientWebSocket _ws = new();
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(20));

    public async Task InitializeAsync()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        _app = b.Build();
        _app.UseWebSockets();
        _app.Map("/ws", ServeMode.HandleWebSocket);
        await _app.StartAsync();
        var url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _ws.Options.Proxy = null;
        await _ws.ConnectAsync(new Uri(url.Replace("http://", "ws://") + "/ws"), _cts.Token);
        // A new client first gets a replay of recent lines (of other tests, too): skip past it.
        var ready = "ready-" + Guid.NewGuid().ToString("N");
        await Send(ready);
        while (await NextUserInput() != ready) { }
    }

    public async Task DisposeAsync()
    {
        _ws.Abort();
        _ws.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        _cts.Dispose();
    }

    /// <summary>The text of the next user_input event the server broadcasts (one per message it accepted).</summary>
    private async Task<string> NextUserInput()
    {
        var buf = new byte[64 * 1024];
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult r;
            do { r = await _ws.ReceiveAsync(buf, _cts.Token); ms.Write(buf, 0, r.Count); } while (!r.EndOfMessage);
            foreach (var line in Encoding.UTF8.GetString(ms.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.GetProperty("type").GetString() == "user_input")
                    return doc.RootElement.GetProperty("text").GetString()!;
            }
        }
    }

    private Task Send(string text) =>
        _ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, _cts.Token);

    [Theory]
    [InlineData(12_006)]
    [InlineData(8192)]      // exactly one read
    [InlineData(300_000)]
    public async Task LongMessage_ArrivesAsOneTurn(int length)
    {
        var text = string.Concat(Enumerable.Range(0, length / 6 + 1).Select(i => $"{i:D5} "))[..length].TrimEnd() + "#";
        await Send(text);
        Assert.Equal(text, await NextUserInput());
        await Send("next");
        Assert.Equal("next", await NextUserInput());   // nothing of the long message is left over
    }

    [Fact]
    public async Task CharacterSplitAcrossReads_IsNotCorrupted()
    {
        var text = new string('a', 8191) + "\u00e9\u4e16\U0001F680 end";   // the 8192-byte boundary falls inside a character
        await Send(text);
        Assert.Equal(text, await NextUserInput());
    }

    [Fact]
    public async Task MessageSentInSeveralFrames_IsOneTurn()
    {
        await _ws.SendAsync(Encoding.UTF8.GetBytes("first "), WebSocketMessageType.Text, endOfMessage: false, _cts.Token);
        await _ws.SendAsync(Encoding.UTF8.GetBytes("second"), WebSocketMessageType.Text, endOfMessage: true, _cts.Token);
        Assert.Equal("first second", await NextUserInput());
    }
}
