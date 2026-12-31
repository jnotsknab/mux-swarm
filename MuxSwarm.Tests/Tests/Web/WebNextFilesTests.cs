using System.Net;
using MuxSwarm.Engine;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>The frame the new web UI renders a previewed HTML file in.</summary>
[Collection("ConsoleState")]
public sealed class WebNextFilesTests
{
    private static string Header(HttpResponseMessage r, string name) =>
        r.Headers.TryGetValues(name, out var v) || r.Content.Headers.TryGetValues(name, out v) ? string.Join(",", v) : "";

    [Theory]
    [InlineData(null)]
    [InlineData("secret-token")]
    public async Task PreviewFrame_IsSandboxed_WithoutThisServersOrigin(string? token)
    {
        await using var serve = await WebNextServe.StartAsync(token);

        var response = await serve.Http.GetAsync("/preview-frame");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var policy = Header(response, "Content-Security-Policy");
        Assert.StartsWith("sandbox allow-scripts", policy);
        Assert.DoesNotContain("allow-same-origin", policy);
        Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains("e.source!==parent", page);
        Assert.DoesNotContain("secret-token", page);
    }

    [Fact]
    public async Task SandboxPath_NeedsTheToken()
    {
        await using var serve = await WebNextServe.StartAsync("secret-token");

        var response = await serve.Http.GetAsync("/api/sandbox-path?path=a.txt");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public void SandboxRelative_OnlyAnswersInsideTheSandbox()
    {
        var box = Path.Combine(Path.GetTempPath(), "mux-box");

        Assert.Equal("a/b.txt", ServeMode.SandboxRelative(Path.Combine(box, "a", "b.txt"), box));
        Assert.Null(ServeMode.SandboxRelative(Path.Combine(box + "-other", "b.txt"), box));
        Assert.Null(ServeMode.SandboxRelative(Path.Combine(Path.GetTempPath(), "b.txt"), box));
        Assert.Null(ServeMode.SandboxRelative(null, box));
    }

    /// <summary>A previewed page may load the pictures and styles beside it while sign-in is on, and nothing else.</summary>
    [Fact]
    public async Task PreviewTicket_OpensOnlyTheWebAssetsOfThatFolder()
    {
        var box = Directory.CreateTempSubdirectory("mux-preview-").FullName;
        var field = typeof(ServeMode).GetField("_sandboxRoot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var (oldRoot, oldConfig, oldLife) = (field.GetValue(null), App.Config, ServeMode.PreviewTicketLife);
        void Put(string rel) { var p = Path.Combine(box, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, "x"); }
        foreach (var f in new[] { "site/pages/index.html", "site/pages/own.css", "site/css/up.css", "site/pages/notes.txt", "other/secret.css", "root.css" }) Put(f);
        try
        {
            field.SetValue(null, box);
            App.Config = new AppConfig();
            await using var serve = await WebNextServe.StartAsync("secret-token");
            async Task<HttpStatusCode> Get(string url) => (await serve.Http.GetAsync(url)).StatusCode;
            async Task<HttpResponseMessage> Ask(string path, bool signedIn)
            {
                var m = new HttpRequestMessage(HttpMethod.Post, "/api/preview-ticket?path=" + Uri.EscapeDataString(path));
                if (signedIn) m.Headers.Authorization = new("Bearer", "secret-token");
                return await serve.Http.SendAsync(m);
            }
            Assert.Equal(HttpStatusCode.Unauthorized, (await Ask("site/pages/index.html", false)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Ask("../outside.html", true)).StatusCode);
            var answer = await (await Ask("site/pages/index.html", true)).Content.ReadAsStringAsync();
            Assert.DoesNotContain("secret-token", answer);
            var ticket = System.Text.Json.JsonDocument.Parse(answer).RootElement.GetProperty("ticket").GetString()!;

            var css = await serve.Http.GetAsync($"/preview-files/{ticket}/site/pages/own.css");
            Assert.Equal(HttpStatusCode.OK, css.StatusCode);
            Assert.Equal("text/css", css.Content.Headers.ContentType!.MediaType);
            Assert.Equal(HttpStatusCode.OK, await Get($"/preview-files/{ticket}/site/css/up.css"));
            Assert.Equal(HttpStatusCode.NotFound, await Get($"/preview-files/{ticket}/site/pages/notes.txt"));     // not a web asset
            Assert.Equal(HttpStatusCode.NotFound, await Get($"/preview-files/{ticket}/other/secret.css"));         // another folder
            Assert.Equal(HttpStatusCode.NotFound, await Get($"/preview-files/{ticket}/site/..%2Fother/secret.css"));
            Assert.Equal(HttpStatusCode.NotFound, await Get("/preview-files/wrong/site/pages/own.css"));

            ServeMode.PreviewTicketLife = TimeSpan.FromSeconds(-1);
            var late = System.Text.Json.JsonDocument.Parse(await (await Ask("site/pages/index.html", true)).Content.ReadAsStringAsync()).RootElement.GetProperty("ticket").GetString();
            Assert.Equal(HttpStatusCode.NotFound, await Get($"/preview-files/{late}/site/pages/own.css"));
        }
        finally
        {
            field.SetValue(null, oldRoot);
            App.Config = oldConfig;
            ServeMode.PreviewTicketLife = oldLife;
            Directory.Delete(box, recursive: true);
        }
    }

    [Fact]
    public async Task ThePageItself_KeepsItsScriptPolicy()
    {
        await using var serve = await WebNextServe.StartAsync();

        var response = await serve.Http.GetAsync("/?ui=next");

        var policy = Header(response, "Content-Security-Policy");
        Assert.DoesNotContain("'unsafe-eval'", policy);
        Assert.DoesNotContain("script-src 'self' 'unsafe-inline'", policy);
    }
}
