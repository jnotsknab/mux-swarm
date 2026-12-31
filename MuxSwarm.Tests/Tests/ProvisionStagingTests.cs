using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Proxy;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// First-use downloads (the subscription-login proxy, the editor assets) must install when the temp folder is on another
/// filesystem than the install folder, as with a tmpfs /tmp on Linux: a directory cannot be moved across filesystems.
/// </summary>
public sealed class ProvisionStagingTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "provision-" + Guid.NewGuid().ToString("N"));

    public ProvisionStagingTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    /// <summary>One tar.gz with the given files (name, text).</summary>
    private static byte[] TarGz(params (string Name, string Text)[] files)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gz))
            foreach (var (name, text) in files)
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)) });
        return ms.ToArray();
    }

    /// <summary>Serves <paramref name="body"/> once over loopback HTTP and returns its URL.</summary>
    private static string ServeOnce(byte[] body)
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        _ = Task.Run(async () =>
        {
            using var c = await l.AcceptTcpClientAsync();
            var s = c.GetStream();
            _ = await s.ReadAsync(new byte[4096]);
            await s.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
            await s.WriteAsync(body);
            l.Stop();
        });
        return $"http://127.0.0.1:{((IPEndPoint)l.LocalEndpoint).Port}/a.tar.gz";
    }

    /// <summary>Runs <paramref name="body"/> with the temp folder on another filesystem (/dev/shm). False when this machine
    /// has none (Windows, macOS): the install then runs with the normal temp folder.</summary>
    private static async Task<bool> WithTempOnAnotherFilesystem(Func<Task> body)
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/dev/shm")) { await body(); return false; }
        var old = Environment.GetEnvironmentVariable("TMPDIR");
        try { Environment.SetEnvironmentVariable("TMPDIR", "/dev/shm"); await body(); return true; }
        finally { Environment.SetEnvironmentVariable("TMPDIR", old); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("nested/")]
    public async Task LoginProxy_Installs_ReplacesAnOldInstall_AndLeavesNothingBehind(string folder)
    {
        var tgz = TarGz((folder + CliProxyAssets.ExecutableName, "new"), (folder + "README.md", "r"));
        var install = Path.Combine(_root, "home", "7.0.0");
        for (int i = 0; i < 2; i++)   // the second run replaces an existing install
            await WithTempOnAnotherFilesystem(() => CliProxyManager.DownloadVerifyExtractAsync(
                ServeOnce(tgz), Convert.ToHexString(SHA256.HashData(tgz)), isZip: false, install, CancellationToken.None));
        Assert.Equal("new", File.ReadAllText(Path.Combine(install, CliProxyAssets.ExecutableName)));
        Assert.True(File.Exists(Path.Combine(install, "README.md")));
        Assert.Equal([install], Directory.GetFileSystemEntries(Path.Combine(_root, "home")));   // no staging or .old- folder
    }

    [Fact]
    public async Task LoginProxy_BadChecksum_InstallsNothing_AndLeavesNothingBehind()
    {
        var install = Path.Combine(_root, "home", "7.0.0");
        await Assert.ThrowsAsync<InvalidOperationException>(() => CliProxyManager.DownloadVerifyExtractAsync(
            ServeOnce(TarGz((CliProxyAssets.ExecutableName, "x"))), new string('0', 64), isZip: false, install, CancellationToken.None));
        Assert.False(Directory.Exists(install));
        var home = Path.Combine(_root, "home");
        Assert.True(!Directory.Exists(home) || Directory.GetFileSystemEntries(home).Length == 0);
    }

    [Fact]
    public async Task EditorAssets_Install_AndLeaveNothingBehind()
    {
        var tgz = TarGz(("package/min/vs/loader.js", "loader"), ("package/README.md", "skip"));
        var monaco = Path.Combine(_root, "www", "monaco");
        await WithTempOnAnotherFilesystem(() => MonacoAssets.DownloadAndExtractAsync("1.0.0", monaco, ServeOnce(tgz)));
        Assert.Equal("loader", File.ReadAllText(Path.Combine(monaco, "vs", "loader.js")));
        Assert.Equal([Path.Combine(monaco, "vs")], Directory.GetFileSystemEntries(monaco));
        Assert.Equal([monaco], Directory.GetFileSystemEntries(Path.Combine(_root, "www")));
    }
}
