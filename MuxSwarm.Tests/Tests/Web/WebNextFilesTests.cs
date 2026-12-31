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
