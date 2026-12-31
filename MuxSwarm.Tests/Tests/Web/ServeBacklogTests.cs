using System.Net.Sockets;
using System.Text;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Extensions;
using Xunit;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>A page that stopped reading (a sleeping laptop, a frozen tab) while an app sends without pause.</summary>
[Collection("ConsoleState")]
public sealed class ServeBacklogTests
{
    [Fact]
    public async Task AnAppThatNeverStopsSendingDoesNotFillTheMemoryForAPageThatDoesNotRead()
    {
        await using var serve = await WebNextServe.StartAsync();
        var url = new Uri(serve.Url);
        using var page = new TcpClient { ReceiveBufferSize = 4096 };
        await page.ConnectAsync(url.Host, url.Port);
        await page.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"GET /ws?replay=0 HTTP/1.1\r\nHost: {url.Authority}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Key: AAAAAAAAAAAAAAAAAAAAAA==\r\nSec-WebSocket-Version: 13\r\n\r\n"));
        for (int i = 0; i < 100 && ServeMode.PageCount == 0; i++) await Task.Delay(50);
        Assert.Equal(1, ServeMode.PageCount);

        var serving = typeof(ServeMode).GetProperty("IsServing", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        serving.SetValue(null, true);
        ServeMode.WireExtensionHub();
        long before = GC.GetTotalMemory(forceFullCollection: true);
        var params_ = System.Text.Json.JsonSerializer.SerializeToElement(new { @event = "x", data = new string('a', 200_000) });
        for (int i = 0; i < 1000; i++) ExtensionBus.Emit("flood", params_);      // 200 MB
        long kept = GC.GetTotalMemory(forceFullCollection: true) - before;
        serving.SetValue(null, false);
        Assert.True(kept > 1_000_000, "nothing was sent, so this shows nothing");
        Assert.True(kept < 80_000_000, $"{kept / 1_000_000} MB are waiting for the page");
    }
}
