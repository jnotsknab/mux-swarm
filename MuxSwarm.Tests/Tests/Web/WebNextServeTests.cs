using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>What serve sends for the web UI, and how the classic page is still reached.</summary>
[Collection("ConsoleState")]
public sealed class WebNextServeTests
{
    private static string Header(HttpResponseMessage r, string name) =>
        r.Headers.TryGetValues(name, out var v) || r.Content.Headers.TryGetValues(name, out v) ? string.Join(",", v) : "";

    [Theory]
    [InlineData("/?ui=classic")]
    [InlineData("/index.html?ui=classic")]
    [InlineData("/?ui=classic&host=tauri-win")]
    [InlineData("/?thread=0a1b")]           // how the classic page opens its threads
    [InlineData("/anything?ui=next")]
    public async Task TheClassicPage_IsStillServed_ByteForByte_WithoutAPolicy(string path)
    {
        await using var serve = await WebNextServe.StartAsync();

        var response = await serve.Http.GetAsync(path);

        Assert.Equal(File.ReadAllBytes(Path.Combine(FakeServe.WebRoot, "index.html")), await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("", Header(response, "Content-Security-Policy"));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/index.html")]
    [InlineData("/?host=tauri-win")]        // the desktop shell
    [InlineData("/?token=abc")]
    [InlineData("/?safe=1")]
    [InlineData("/?ui=next")]
    [InlineData("/index.html?ui=next")]
    public async Task NextPage_CarriesAPolicy_ThatAllowsOnlyItsOwnScripts_AndItsOneInlineOne(string path)
    {
        await using var serve = await WebNextServe.StartAsync();

        var response = await serve.Http.GetAsync(path);
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", Header(response, "Cache-Control"));
        var inline = Assert.Single(Regex.Matches(page, "<script(?![^>]*\\ssrc=)[^>]*>(.*?)</script>", RegexOptions.Singleline));
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(inline.Groups[1].Value)));
        var policy = Header(response, "Content-Security-Policy").Split("; ");
        Assert.Contains($"script-src 'self' 'sha256-{hash}' 'wasm-unsafe-eval'", policy);
        Assert.Contains("frame-src 'self' blob: http: https:", policy);
        Assert.Contains("default-src 'self'", policy);
        Assert.Contains("object-src 'none'", policy);
        Assert.Contains("base-uri 'none'", policy);
        Assert.DoesNotContain("{rev}", page);
    }

    [Fact]
    public async Task EveryFileThePageNames_IsServed_UnderTheRevision_AndCachedForGood()
    {
        await using var serve = await WebNextServe.StartAsync();
        var page = await serve.Http.GetStringAsync("/?ui=next");
        var rev = WebNextServe.Revision(page);
        var named = Regex.Matches(page, "\"(/ui/[^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(3, named.Count);   // stylesheet, the 'mux' module, the entry script

        foreach (var path in named.Append($"/ui/{rev}/connection.js").Append($"/ui/{rev}/vendor/mux-vendor.js"))
        {
            var response = await serve.Http.GetAsync(path);
            Assert.True(response.IsSuccessStatusCode, path);
            Assert.StartsWith($"/ui/{rev}/", path);
            Assert.Equal(path.EndsWith(".css") ? "text/css" : "text/javascript", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("public, max-age=31536000, immutable", Header(response, "Cache-Control"));
            Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
        }
    }

    [Theory]
    [InlineData("/ui/0000000000000000/main.js")]
    [InlineData("/ui/{rev}/nope.js")]
    [InlineData("/ui/{rev}/index.html")]
    [InlineData("/ui/{rev}/..%2F..%2Fmux-web-app%2Findex.html")]
    [InlineData("/ui/main.js")]
    [InlineData("/ui")]
    public async Task UnknownUiAddresses_AreNotFound_NotTheClassicPage(string path)
    {
        await using var serve = await WebNextServe.StartAsync();
        var rev = WebNextServe.Revision(await serve.Http.GetStringAsync("/?ui=next"));

        var response = await serve.Http.GetAsync(path.Replace("{rev}", rev));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("Not found", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AnUpdate_ChangesEveryAddress_SoOldAndNewFilesNeverMix()
    {
        var root = CopyOfTheBuild();
        try
        {
            await using var serve = await WebNextServe.StartAsync(root: root);
            var before = WebNextServe.Revision(await serve.Http.GetStringAsync("/?ui=next"));

            File.AppendAllText(Path.Combine(root, "connection.js"), "\n// updated\n");
            var after = WebNextServe.Revision(await serve.Http.GetStringAsync("/?ui=next"));

            Assert.NotEqual(before, after);
            Assert.Equal(HttpStatusCode.NotFound, (await serve.Http.GetAsync($"/ui/{before}/main.js")).StatusCode);
            Assert.Contains("// updated", await serve.Http.GetStringAsync($"/ui/{after}/connection.js"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task WithoutTheBuiltFiles_ThePageSaysSo()
    {
        await using var serve = await WebNextServe.StartAsync(root: Path.Combine(Path.GetTempPath(), "mux-no-web-ui"));

        var response = await serve.Http.GetAsync("/?ui=next");
        var page = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("The new web UI is not built", page);
        Assert.Contains("<a href=\"/?ui=classic\">", page);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/index.html")]
    [InlineData("/?host=webkitgtk-linux")]
    public async Task WithoutTheBuiltFiles_TheDefaultIsTheClassicPage(string path)
    {
        await using var serve = await WebNextServe.StartAsync(root: Path.Combine(Path.GetTempPath(), "mux-no-web-ui"));

        var response = await serve.Http.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(File.ReadAllBytes(Path.Combine(FakeServe.WebRoot, "index.html")), await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task WithAuthOn_ThePageAndItsFilesLoad_ButTheApiStaysClosed()
    {
        await using var serve = await WebNextServe.StartAsync(token: "s3cret");
        var page = await serve.Http.GetStringAsync("/?ui=next");

        Assert.True((await serve.Http.GetAsync($"/ui/{WebNextServe.Revision(page)}/main.js")).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await serve.Http.GetAsync("/api/health")).StatusCode);
    }

    [Fact]
    public void ServeAddsTheWebUi_BehindTheAuthGate_AndBeforeItsRoutes()
    {
        var source = File.ReadAllText(Path.Combine(FakeServe.RepoRoot(), "Engine", "ServeMode.cs"));
        var gate = source.IndexOf("UseAuthGate(app);", StringComparison.Ordinal);
        var ui = source.IndexOf("UseWebUi(app);", StringComparison.Ordinal);
        Assert.True(gate >= 0 && ui > gate && ui < source.IndexOf("app.Map(\"/ws\"", StringComparison.Ordinal));
    }

    private static string CopyOfTheBuild()
    {
        var root = Directory.CreateTempSubdirectory("mux-web-ui-").FullName;
        foreach (var file in Directory.EnumerateFiles(WebNextServe.BuiltRoot, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(root, Path.GetRelativePath(WebNextServe.BuiltRoot, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        return root;
    }
}
