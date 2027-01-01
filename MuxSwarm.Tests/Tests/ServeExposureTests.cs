using MuxSwarm.Engine;

namespace MuxSwarm.Tests;

/// <summary>Exposure = bound beyond loopback with no serve auth: which addresses count, and the console warning.</summary>
[Collection("ConsoleState")]
public sealed class ServeExposureTests : IDisposable
{
    private readonly AppConfig _prevConfig = App.Config;
    private readonly string? _prevBind = App.ServeBindOverride;
    private readonly bool _prevStdio = MuxConsole.StdioMode;
    private readonly TextWriter _prevOut = Console.Out;
    private readonly TextWriter _prevError = Console.Error;
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();
    private readonly TextReader? _prevInput = MuxConsole.InputOverride;
    private readonly Func<string?> _prevSurface = Engine.Extensions.ExtensionPanels.Surface;
    private readonly Func<Microsoft.AspNetCore.Builder.WebApplication, ICollection<string>> _prevBound = ServeMode.BoundAddresses;

    public ServeExposureTests()
    {
        App.Config = new AppConfig();
        App.ServeBindOverride = null;
        MuxConsole.StdioMode = true;
        Console.SetOut(_out);
        Console.SetError(_err);
        ServeMode.SetAuthForTests(null);
    }

    public void Dispose()
    {
        Console.SetOut(_prevOut);
        Console.SetError(_prevError);
        MuxConsole.StdioMode = _prevStdio;
        App.ServeBindOverride = _prevBind;
        App.Config = _prevConfig;
        MuxConsole.InputOverride = _prevInput;
        Engine.Extensions.ExtensionPanels.Surface = _prevSurface;
        ServeMode.BoundAddresses = _prevBound;
        ServeMode.RecordBoundAddresses([]);
        ServeMode.SetAuthForTests(null);
    }

    /// <summary>Record the URL Kestrel reports for a bind, without starting it.</summary>
    private static void Bind(string host) => ServeMode.RecordBoundAddresses([$"http://{host}:7000"]);

    [Theory]
    [InlineData("http://127.0.0.1:7000", true)]
    [InlineData("http://127.0.0.53:7000", true)]
    [InlineData("http://127.255.255.254:7000", true)]
    [InlineData("http://localhost:7000", true)]
    [InlineData("http://LocalHost:7000", true)]
    [InlineData("http://[::1]:7000", true)]
    [InlineData("https://127.0.0.1:7000", true)]
    [InlineData("http://[::ffff:127.0.0.1]:7000", true)]
    [InlineData("http://0.0.0.0:7000", false)]
    [InlineData("http://[::]:7000", false)]             // also what *, + and host names bind as
    [InlineData("http://192.168.1.20:7000", false)]
    [InlineData("https://10.0.0.5:7000", false)]
    [InlineData("http://100.64.1.2:7000", false)]
    [InlineData("http://[::ffff:192.168.1.20]:7000", false)]
    [InlineData("http://[fe80::1]:7000", false)]
    [InlineData("http://[2001:db8::7]:7000", false)]
    [InlineData("http://localhost.example.com:7000", false)]
    [InlineData("http://127.0.0.1.example.com:7000", false)]
    public void Only_loopback_and_localhost_are_local(string url, bool local)
    {
        Assert.Equal(local, ServeMode.IsLoopbackUrl(url));
        ServeMode.RecordBoundAddresses([url]);
        Assert.Equal(!local, ServeMode.Exposed);
    }

    [Fact]
    public void A_unix_socket_is_local()
    {
        // Kestrel accepts this form only where unix socket paths are rooted with '/'.
        if (!OperatingSystem.IsWindows()) Assert.True(ServeMode.IsLoopbackUrl("http://unix:/tmp/mux.sock"));
    }

    [Fact]
    public void One_open_address_among_local_ones_is_exposed()
    {
        ServeMode.RecordBoundAddresses(["http://127.0.0.1:7000", "http://0.0.0.0:7400"]);
        Assert.True(ServeMode.Exposed);
        ServeMode.WarnIfExposed();
        Assert.Contains("It listens on 0.0.0.0 port 7400,", _err.ToString());
    }

    // StartAsync binds loopback here; what the started server reports is injected, so nothing opens to the network.
    [Fact]
    public async Task Start_warns_about_the_address_the_server_bound()
    {
        ConfigureServe();
        ServeMode.BoundAddresses = _ => ["http://0.0.0.0:7400"];
        try
        {
            await ServeMode.StartAsync(0);
            Assert.True(ServeMode.Exposed);
            Assert.Contains("It listens on 0.0.0.0 port 7400,", _err.ToString());
        }
        finally { await ServeMode.StopForTestsAsync(); }
    }

    [Fact]
    public async Task Start_reads_the_endpoint_a_Kestrel_setting_bound_instead()
    {
        const string key = "Kestrel__Endpoints__test__Url";
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        ConfigureServe();
        ICollection<string> bound = [];
        var read = ServeMode.BoundAddresses;
        ServeMode.BoundAddresses = app => bound = read(app);
        Environment.SetEnvironmentVariable(key, $"http://127.0.0.1:{port}");
        try
        {
            await ServeMode.StartAsync(0);
            Assert.Equal($"http://127.0.0.1:{port}", Assert.Single(bound));
            Assert.False(ServeMode.Exposed);
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, null);
            await ServeMode.StopForTestsAsync();
        }
    }

    [Fact]
    public async Task A_failed_bind_gives_no_warning_and_no_address()
    {
        ConfigureServe();
        ServeMode.BoundAddresses = _ => ["http://0.0.0.0:7400"];
        var taken = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        taken.Start();
        try
        {
            await ServeMode.StartAsync(((System.Net.IPEndPoint)taken.LocalEndpoint).Port);
            Assert.False(ServeMode.Exposed);
            Assert.DoesNotContain("Web UI available", _out.ToString());
            Assert.DoesNotContain("WITHOUT A LOGIN", _err.ToString());
        }
        finally
        {
            taken.Stop();
            await ServeMode.StopForTestsAsync();
        }
    }

    /// <summary>The daemon's restart trigger starts serve again when a health check fails, also while the first server
    /// still listens. That second start cannot bind, and must not hide that the port is open.</summary>
    [Fact]
    public async Task A_second_start_while_the_first_still_listens_keeps_the_warning()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        ConfigureServe();
        ServeMode.BoundAddresses = _ => ["http://0.0.0.0:7400"];
        try
        {
            await ServeMode.StartAsync(port);
            Assert.True(ServeMode.Exposed);
            await ServeMode.StartAsync(port);
            using var http = new HttpClient();
            var health = await http.GetStringAsync($"http://127.0.0.1:{port}/api/health");
            Assert.Contains("\"exposed\":true", health.Replace(" ", ""));
        }
        finally { await ServeMode.StopForTestsAsync(); }
    }

    private static void ConfigureServe()
    {
        App.Config.ServeAddress = "127.0.0.1";
        App.Config.Serve.Editor.AutoFetch = false;
    }

    [Theory]
    [InlineData(false, "", null, "off")]
    [InlineData(true, "", null, "no-token")]
    [InlineData(true, "{MUX_TEST_TOKEN_THAT_IS_NOT_SET}", null, "no-token")]
    [InlineData(true, "secret", null, "off")]          // saved, but this server started without it
    [InlineData(true, "secret", "secret", "on")]
    [InlineData(false, "", "secret", "on")]            // turned off in the file, still enforced until the restart
    public void Auth_state_is_what_the_server_enforces(bool setting, string token, string? enforced, string expected)
    {
        App.Config.Serve.Auth = new ServeAuthConfig { Enabled = setting, Token = token };
        ServeMode.SetAuthForTests(enforced);
        Assert.Equal(expected, ServeMode.AuthState);
    }

    [Fact]
    public void Auth_on_means_not_exposed()
    {
        Bind("0.0.0.0");
        ServeMode.SetAuthForTests("secret");
        Assert.False(ServeMode.Exposed);
        ServeMode.SetAuthForTests(null);
        Assert.True(ServeMode.Exposed);
    }

    [Theory]
    [InlineData("127.0.0.1", null)]
    [InlineData("0.0.0.0", "secret")]
    public void No_output_when_not_exposed(string address, string? token)
    {
        Bind(address);
        ServeMode.SetAuthForTests(token);
        ServeMode.WarnIfExposed();
        Assert.Equal("", _out.ToString() + _err);
    }

    [Fact]
    public void Banner_goes_to_stderr_and_stdout_stays_ndjson()
    {
        App.Config.Console.SuppressActionWarnings = true;   // does not silence this one
        Bind("0.0.0.0");
        ServeMode.WarnIfExposed();

        var banner = _err.ToString();
        Assert.Contains("OPEN TO THE NETWORK WITHOUT A LOGIN", banner);
        Assert.Contains("It listens on 0.0.0.0 port 7000, and serve.auth is off.", banner);
        Assert.Contains("run any command on this computer", banner);
        Assert.Contains("\"auth\": { \"enabled\": true", banner);
        Assert.Contains("\"serveAddress\": \"127.0.0.1\"", banner);
        Assert.DoesNotContain('\u001b', banner);

        var line = Assert.Single(_out.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        using var frame = System.Text.Json.JsonDocument.Parse(line);
        Assert.Equal("warning", frame.RootElement.GetProperty("type").GetString());
        Assert.Contains("without a login", frame.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public void Banner_names_the_fix_that_applies()
    {
        var flag = ServeMode.ExposureWarning("192.168.1.20", 6000, authConfigured: true, fromBindFlag: true);
        Assert.Contains("serve.auth is enabled but its token is empty", flag);
        Assert.Contains("--bind 127.0.0.1 (--bind overrides serveAddress)", flag);
        Assert.DoesNotContain("\"serveAddress\":", flag);

        var kestrel = ServeMode.ExposureWarning("[::]", 6000, false, fromBindFlag: true, fromKestrelConfig: true);
        Assert.Contains("remove the Kestrel endpoint setting that overrides serveAddress", kestrel);
        Assert.DoesNotContain("--bind 127.0.0.1", kestrel);
    }
}
