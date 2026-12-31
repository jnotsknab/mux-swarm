using Microsoft.Playwright;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>
/// The browser the web tests drive: MUX_TEST_BROWSER (an executable path, or "off"), else an installed Chromium-based
/// browser, else one already in the driver's browser cache. Nothing is downloaded by the tests. Without one they are
/// skipped, unless MUX_TEST_REQUIRE_BROWSER=1 makes that a failure.
/// </summary>
internal static class TestBrowser
{
    public static readonly string? Path = Find();
    public static readonly bool Required = Environment.GetEnvironmentVariable("MUX_TEST_REQUIRE_BROWSER") == "1";
    public const string Missing =
        "No browser for web UI tests: install Chrome, Edge or Chromium, or set MUX_TEST_BROWSER to its path.";

    private static string? Find()
    {
        var env = Environment.GetEnvironmentVariable("MUX_TEST_BROWSER");
        if (env == "off") return null;
        if (!string.IsNullOrEmpty(env)) return env;   // a wrong path must fail the run, not skip it
        static string At(Environment.SpecialFolder f, string rest) => System.IO.Path.Combine(Environment.GetFolderPath(f), rest);
        string[] known = OperatingSystem.IsWindows()
            ? [At(Environment.SpecialFolder.ProgramFiles, @"Google\Chrome\Application\chrome.exe"),
               At(Environment.SpecialFolder.ProgramFilesX86, @"Microsoft\Edge\Application\msedge.exe"),
               At(Environment.SpecialFolder.ProgramFiles, @"Microsoft\Edge\Application\msedge.exe"),
               At(Environment.SpecialFolder.LocalApplicationData, @"Google\Chrome\Application\chrome.exe")]
            : OperatingSystem.IsMacOS()
                ? ["/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
                   "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge"]
                : ["/usr/bin/google-chrome", "/usr/bin/chromium", "/usr/bin/microsoft-edge"];
        return known.FirstOrDefault(File.Exists) ?? FromPlaywrightCache();
    }

    private static string? FromPlaywrightCache()
    {
        var root = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH")
            ?? System.IO.Path.Combine(OperatingSystem.IsWindows()
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    OperatingSystem.IsMacOS() ? "Library/Caches" : ".cache"), "ms-playwright");
        if (!Directory.Exists(root)) return null;
        string[] rel = OperatingSystem.IsWindows() ? [@"chrome-win64\chrome.exe", @"chrome-win\chrome.exe"]
            : OperatingSystem.IsMacOS() ? ["chrome-mac/Chromium.app/Contents/MacOS/Chromium"]
            : ["chrome-linux64/chrome", "chrome-linux/chrome"];
        return Directory.GetDirectories(root, "chromium-*").OrderByDescending(d => d, StringComparer.Ordinal)
            .SelectMany(d => rel.Select(r => System.IO.Path.Combine(d, r))).FirstOrDefault(File.Exists);
    }
}

/// <summary>A fact that needs a browser; reported as skipped, with the reason, on a machine without one.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class BrowserFactAttribute : FactAttribute
{
    public BrowserFactAttribute()
    {
        if (TestBrowser.Path is null && !TestBrowser.Required) Skip = TestBrowser.Missing;
    }
}

/// <summary>The same for a test with data rows.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class BrowserTheoryAttribute : TheoryAttribute
{
    public BrowserTheoryAttribute()
    {
        if (TestBrowser.Path is null && !TestBrowser.Required) Skip = TestBrowser.Missing;
    }
}

/// <summary>One browser process per test class; each test gets its own context (fresh storage).</summary>
public sealed class BrowserFixture : IAsyncLifetime
{
    private IPlaywright? _playwright;
    internal IBrowser Browser { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        if (TestBrowser.Path is null)
        {
            if (TestBrowser.Required) throw new InvalidOperationException(TestBrowser.Missing);
            return;
        }
        _playwright = await Playwright.CreateAsync();
        Browser = await _playwright.Chromium.LaunchAsync(new() { ExecutablePath = TestBrowser.Path, Headless = true });
    }

    public async Task DisposeAsync()
    {
        if (Browser is not null) await Browser.CloseAsync();
        _playwright?.Dispose();
    }
}
