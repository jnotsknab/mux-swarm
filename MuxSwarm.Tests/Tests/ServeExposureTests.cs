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
        ServeMode.SetBoundAddressForTests(null);
        ServeMode.SetAuthForTests(null);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.0.0.53", true)]
    [InlineData("127.255.255.254", true)]
    [InlineData("localhost", true)]
    [InlineData("LocalHost", true)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("0:0:0:0:0:0:0:1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("[::ffff:127.0.0.1]", true)]
    [InlineData("localhost;http://127.0.0.1", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::", false)]
    [InlineData("[::]", false)]
    [InlineData("*", false)]
    [InlineData("+", false)]
    [InlineData("192.168.1.20", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("100.64.1.2", false)]
    [InlineData("::ffff:192.168.1.20", false)]
    [InlineData("fe80::1", false)]
    [InlineData("2001:db8::7", false)]
    [InlineData("devbox", false)]                      // a host name binds every interface
    [InlineData("localhost.example.com", false)]
    [InlineData("127.0.0.1.example.com", false)]
    [InlineData("127.0.0.1;http://0.0.0.0", false)]    // UseUrls takes a list
    [InlineData("127.0.0.1:8080", false)]              // Kestrel reads this as a host name
    [InlineData(" 127.0.0.1", false)]
    [InlineData("", false)]
    public void Only_loopback_and_localhost_are_local(string address, bool local)
    {
        Assert.Equal(local, ServeMode.IsLoopbackBind(address));
        ServeMode.SetBoundAddressForTests(address);
        Assert.Equal(!local, ServeMode.Exposed);
    }

    [Fact]
    public void Auth_on_means_not_exposed()
    {
        ServeMode.SetBoundAddressForTests("0.0.0.0");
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
        ServeMode.SetBoundAddressForTests(address);
        ServeMode.SetAuthForTests(token);
        ServeMode.WarnIfExposed(address, 7000);
        Assert.Equal("", _out.ToString() + _err);
    }

    [Fact]
    public void Banner_goes_to_stderr_and_stdout_stays_ndjson()
    {
        App.Config.Console.SuppressActionWarnings = true;   // does not silence this one
        ServeMode.SetBoundAddressForTests("0.0.0.0");
        ServeMode.WarnIfExposed("0.0.0.0", 7000);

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
    }
}
