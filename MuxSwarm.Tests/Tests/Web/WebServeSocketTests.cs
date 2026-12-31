using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;
using MuxSwarm.Engine;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>The page against serve's own /ws handler, so the scripted server cannot drift from what serve does.</summary>
[Collection("ConsoleState")]
public sealed class WebServeSocketTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    [BrowserFact]
    public async Task LongPrompt_ThroughTheRealSocket_IsOneMessage_AndSurvivesAReload()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1));
        await using var app = b.Build();
        app.UseWebSockets();
        app.Map("/ws", ServeMode.HandleWebSocket);
        var files = new PhysicalFileProvider(FakeServe.WebRoot);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
        ServeMode.SetAuthForTests(null);
        ServeMode.UseWebInputForTests(true);
        try
        {
            await app.StartAsync();
            var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            await using var context = await browser.Browser.NewContextAsync();
            var page = await context.NewPageAsync();
            var errors = WebTest.WatchErrors(page);
            var ui = WebPage.For(page);
            await page.GotoAsync(url + "/" + ui.Query);
            await Assertions.Expect(ui.ConnectionStatus).ToHaveTextAsync(ui.ConnectedText);
            // The replay buffer is process-wide, so earlier tests' lines may show: count only this marker.
            var marker = "REAL-" + Guid.NewGuid().ToString("N");
            var text = marker + " " + new string('a', 20_000) + " END-" + marker;

            await ui.Composer.FillAsync(text);
            await ui.Composer.PressAsync("Enter");

            var mine = ui.UserMessages.Filter(new() { HasText = marker });
            await Assertions.Expect(mine).ToHaveCountAsync(1);
            await Assertions.Expect(mine).ToContainTextAsync("END-" + marker);
            await ui.Page.ReloadAsync();
            await Assertions.Expect(mine).ToHaveCountAsync(1);
            await Assertions.Expect(mine).ToContainTextAsync("END-" + marker);
            await WebTest.AssertClean(ui, errors);
        }
        finally
        {
            ServeMode.UseWebInputForTests(false);
            await app.StopAsync();
        }
    }
}
