using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using MuxSwarm.Engine;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>
/// Serve's pipeline around the new web UI, in the order ServeMode builds it: the real auth gate, the real web UI
/// middleware, the real /ws handler and the classic page's static files. Only /api/health is scripted.
/// </summary>
internal sealed class WebNextServe : IAsyncDisposable
{
    private readonly WebApplication _app;
    public string Url { get; private set; } = "";
    public HttpClient Http { get; private set; } = null!;

    private WebNextServe(WebApplication app) => _app = app;

    /// <summary>The web UI as the build put it next to the program.</summary>
    public static string BuiltRoot => Path.Combine(AppContext.BaseDirectory, "Runtime", "web-ui");

    public static async Task<WebNextServe> StartAsync(string? token = null, string? root = null, int port = 0)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls($"http://127.0.0.1:{port}");
        b.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1));
        var app = b.Build();
        app.UseWebSockets();
        ServeMode.SetAuthForTests(token);
        ServeMode.UseAuthGate(app);
        ServeMode.UseWebUi(app, root);
        app.Map("/ws", ServeMode.HandleWebSocket);
        app.MapGet("/api/health", () => Results.Json(new { version = "test" }));
        var files = new PhysicalFileProvider(FakeServe.WebRoot);
        app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
        app.MapFallback(async ctx =>
        {
            ctx.Response.ContentType = "text/html";
            await ctx.Response.SendFileAsync(files.GetFileInfo("index.html"));
        });
        var serve = new WebNextServe(app);
        await app.StartAsync();
        serve.Url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        serve.Http = new HttpClient { BaseAddress = new Uri(serve.Url) };
        return serve;
    }

    public static string Revision(string page) => Regex.Match(page, "/ui/([0-9a-f]{16})/main\\.js").Groups[1].Value;

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        ServeMode.SetAuthForTests(null);
    }
}
