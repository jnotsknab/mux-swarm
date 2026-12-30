using System.Diagnostics;
using System.Text.Json;

namespace MuxSwarm.Engine.Speech;

/// <summary>
/// The speech server Mux runs for the local voice backend when <c>speech.local.server</c> is <c>speaches-cpu</c> or
/// <c>speaches-cuda</c>: one Docker container named <see cref="ContainerName"/> serving speech-to-text and
/// text-to-speech on the port in <c>speech.local.sttEndpoint</c>. One copy per machine, shared by every Mux process:
/// a running server is reused (early exit), and starting it is serialized across processes by a lock file. Mux never
/// stops it (other Mux processes may be using it); <c>docker stop mux-speaches</c> does.
/// </summary>
internal static class SpeechServer
{
    /// <summary>The managed container's name.</summary>
    internal const string ContainerName = "mux-speaches";
    /// <summary>The model volume, kept across container restarts.</summary>
    internal const string VolumeName = "mux-speaches-hf";
    /// <summary>The speaches release Mux pins (tested with the local backend).</summary>
    internal const string Version = "0.9.0-rc.3";
    /// <summary>The port Mux suggests for a server it runs.</summary>
    internal const int DefaultPort = 8010;

    /// <summary>True when <paramref name="server"/> names a server Mux runs.</summary>
    internal static bool IsManaged(string? server) => Image(server) is not null;

    /// <summary>The Docker image for <paramref name="server"/>, or null when Mux does not run it.</summary>
    internal static string? Image(string? server) => (server ?? "").Trim().ToLowerInvariant() switch
    {
        "speaches-cpu" => $"ghcr.io/speaches-ai/speaches:{Version}-cpu",
        "speaches-cuda" => $"ghcr.io/speaches-ai/speaches:{Version}-cuda",
        _ => null,
    };

    /// <summary>Runs <c>docker</c> with arguments; returns exit code and combined output. Tests replace it.</summary>
    internal static Func<IReadOnlyList<string>, TimeSpan, CancellationToken, Task<(int Code, string Output)>> Docker = RunDockerAsync;

    /// <summary>True when a speaches server answers at <paramref name="root"/> (scheme://host:port). Tests replace it.</summary>
    internal static Func<Uri, CancellationToken, Task<bool>> IsUp = IsUpAsync;

    /// <summary>Model ids the server at <paramref name="root"/> has downloaded. Tests replace it.</summary>
    internal static Func<Uri, CancellationToken, Task<IReadOnlyList<string>>> Models = ModelsAsync;

    /// <summary>Downloads one model into the server at <paramref name="root"/>. Tests replace it.</summary>
    internal static Func<Uri, string, CancellationToken, Task> Download = DownloadAsync;

    /// <summary>Where the cross-process start lock lives: per user (shared by every Mux install of that user) and per port.
    /// Tests replace it.</summary>
    internal static Func<int, string> LockPath = port =>
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "mux-swarm");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"speaches-{port}.lock");
    };

    /// <summary>How long to wait for a freshly started server to answer.</summary>
    internal static TimeSpan StartTimeout = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Make sure the server for <paramref name="l"/> is up and has its models. Fast path: it already answers (started by
    /// this or another Mux process) - nothing else runs. Otherwise, under a lock shared by all Mux processes: check again,
    /// then start the existing container or create it, wait until it answers, and download any missing model.
    /// <paramref name="notice"/> gets progress lines. Throws <see cref="RealtimeConnectException"/> with a user-facing
    /// message on failure.
    /// </summary>
    internal static async Task EnsureAsync(LocalSpeechConfig l, Action<string> notice, CancellationToken ct)
    {
        var image = Image(l.Server) ?? throw new RealtimeConnectException($"speech.local.server '{l.Server}' is not one Mux runs.");
        var root = Root(l.SttEndpoint);
        if (await IsUp(root, ct).ConfigureAwait(false)) { await EnsureModelsAsync(root, l, notice, ct).ConfigureAwait(false); return; }

        using (await AcquireLockAsync(LockPath(root.Port), TimeSpan.FromMinutes(15), ct).ConfigureAwait(false))
        {
            // Another Mux process may have started it while this one waited for the lock.
            if (!await IsUp(root, ct).ConfigureAwait(false))
                await StartContainerAsync(image, root, l.Server.Contains("cuda", StringComparison.OrdinalIgnoreCase), notice, ct).ConfigureAwait(false);
            await EnsureModelsAsync(root, l, notice, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Remove Mux's speech-server container (if any) so the next start creates it from the current config.
    /// Best effort: a failure is reported and the old container may still answer.</summary>
    internal static void RemoveContainer(Action<string> notice)
    {
        try
        {
            var r = Docker(["rm", "--force", ContainerName], TimeSpan.FromSeconds(60), CancellationToken.None).GetAwaiter().GetResult();
            if (r.Code == 0) notice($"[speech] removed {ContainerName}; /speech local starts the new server.");
            else if (!r.Output.Contains("No such container", StringComparison.OrdinalIgnoreCase))
                notice($"[speech] could not remove {ContainerName} ({Last(r.Output)}); run 'docker rm -f {ContainerName}'.");
        }
        catch (Exception ex) { notice($"[speech] could not remove {ContainerName}: {ex.Message}"); }
    }

    /// <summary>scheme://host:port of an endpoint like <c>http://127.0.0.1:8010/v1</c>.</summary>
    internal static Uri Root(string endpoint)
    {
        if (!Uri.TryCreate((endpoint ?? "").Trim(), UriKind.Absolute, out var u))
            throw new RealtimeConnectException("speech.local.sttEndpoint is not set; run /speech setup.");
        return new Uri($"{u.Scheme}://{u.Host}:{u.Port}");
    }

    private static async Task StartContainerAsync(string image, Uri root, bool gpu, Action<string> notice, CancellationToken ct)
    {
        var info = await Docker(["info", "--format", "{{.ServerVersion}}"], TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        if (info.Code != 0)
            throw new RealtimeConnectException(info.Output.Contains("not recognized", StringComparison.OrdinalIgnoreCase) || info.Code == 127
                ? "Docker is not installed. Install Docker, or run /speech setup and enter your own speech servers."
                : "Docker is not running. Start Docker (Docker Desktop on Windows and macOS) and try again.");

        // An existing (stopped) container is reused only when it runs the configured image; otherwise it is removed and
        // created again. A running one is replaced by /speech setup when the server changes (SpeechServer.RemoveContainer).
        var state = await Docker(["inspect", "--format", "{{.Config.Image}}", ContainerName], TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        if (state.Code == 0 && !string.Equals(state.Output.Trim(), image, StringComparison.OrdinalIgnoreCase))
        {
            notice($"[speech] replacing {ContainerName} (it runs {Last(state.Output)}, the config asks for {image})...");
            var rm = await Docker(["rm", "--force", ContainerName], TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            if (rm.Code != 0) throw new RealtimeConnectException($"Could not remove the old {ContainerName}: {Last(rm.Output)}");
            state = (1, "");
        }
        if (state.Code == 0)
        {
            notice($"[speech] starting the speech server ({ContainerName})...");
            var start = await Docker(["start", ContainerName], TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            if (start.Code != 0)
            {
                // Never started cleanly (e.g. --gpus without GPU support): remove it, so the next try creates a fresh one.
                await Docker(["rm", "--force", ContainerName], TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
                throw new RealtimeConnectException($"Could not start {ContainerName}: {Last(start.Output)}");
            }
        }
        else
        {
            notice($"[speech] setting up the speech server: downloading {image} (first time only, can take a few minutes)...");
            var args = new List<string> { "run", "--detach", "--name", ContainerName, "--publish", $"127.0.0.1:{root.Port}:8000",
                "--volume", $"{VolumeName}:/home/ubuntu/.cache/huggingface/hub" };
            if (gpu) args.Add("--gpus=all");
            args.Add(image);
            var run = await Docker(args, TimeSpan.FromMinutes(20), ct).ConfigureAwait(false);
            if (run.Code != 0)
            {
                // A failed `docker run` can leave a Created container behind; remove it so the next try (maybe on the CPU
                // server after /speech setup) does not start the same broken one.
                await Docker(["rm", "--force", ContainerName], TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
                var why = Last(run.Output);
                throw new RealtimeConnectException(
                    why.Contains("denied", StringComparison.OrdinalIgnoreCase)
                        ? $"The image registry refused the download ({why}). An expired 'docker login ghcr.io' causes this: run 'docker logout ghcr.io' and try again."
                    : gpu && (why.Contains("gpu", StringComparison.OrdinalIgnoreCase) || why.Contains("device driver", StringComparison.OrdinalIgnoreCase))
                        ? $"Docker could not use the GPU ({why}). Run /speech setup and pick the CPU server, or set up GPU support for Docker."
                    : $"Could not start the speech server: {why}");
            }
        }

        var starting = Stopwatch.StartNew();
        while (!await IsUp(root, ct).ConfigureAwait(false))
        {
            if (starting.Elapsed > StartTimeout)
                throw new RealtimeConnectException($"The speech server did not answer on {root} in time. 'docker logs {ContainerName}' shows why.");
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
        notice($"[speech] speech server ready on {root}.");
    }

    private static async Task EnsureModelsAsync(Uri root, LocalSpeechConfig l, Action<string> notice, CancellationToken ct)
    {
        var have = await Models(root, ct).ConfigureAwait(false);
        foreach (var model in new[] { l.SttModel, l.TtsModel }.Where(m => !string.IsNullOrWhiteSpace(m)).Distinct(StringComparer.Ordinal))
        {
            if (have.Contains(model, StringComparer.OrdinalIgnoreCase)) continue;
            notice($"[speech] downloading the model {model} (first time only)...");
            try { await Download(root, model, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { throw new RealtimeConnectException($"Could not download the model {model}: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Holds an exclusive lock on <paramref name="path"/> (shared by every process of this user), retrying until
    /// <paramref name="timeout"/>. The file is left in place: deleting it would let two processes lock different files.
    /// </summary>
    internal static async Task<IDisposable> AcquireLockAsync(string path, TimeSpan timeout, CancellationToken ct)
    {
        // Monotonic clock: the wall clock can jump (WSL and VMs resync it), which would end the wait early or late.
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && waited.Elapsed < timeout) { await Task.Delay(250, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { throw new RealtimeConnectException("Another Mux is still setting up the speech server; try again in a moment."); }
        }
    }

    private static string Last(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 ? "no output" : lines[^1];
    }

    private static HttpClient Http(TimeSpan timeout) =>
        new(new SocketsHttpHandler { UseProxy = false }) { Timeout = timeout };

    private static async Task<bool> IsUpAsync(Uri root, CancellationToken ct)
    {
        try
        {
            using var http = Http(TimeSpan.FromSeconds(2));
            using var res = await http.GetAsync(new Uri(root, "/health"), ct).ConfigureAwait(false);
            return res.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return false; }
    }

    private static async Task<IReadOnlyList<string>> ModelsAsync(Uri root, CancellationToken ct)
    {
        using var http = Http(TimeSpan.FromSeconds(10));
        var body = await http.GetStringAsync(new Uri(root, "/v1/models"), ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return [];
        return data.EnumerateArray().Select(m => m.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "").Where(s => s.Length > 0).ToList();
    }

    private static async Task DownloadAsync(Uri root, string model, CancellationToken ct)
    {
        using var http = Http(TimeSpan.FromMinutes(20));
        using var res = await http.PostAsync(new Uri(root, "/v1/models/" + model), content: null, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"HTTP {(int)res.StatusCode}");
    }

    private static async Task<(int, string)> RunDockerAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("docker")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process p;
        try { p = Process.Start(psi) ?? throw new InvalidOperationException("docker did not start"); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return (127, "docker: not recognized (" + ex.Message + ")"); }
        using (p)
        {
            p.StandardInput.Close();
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                if (ct.IsCancellationRequested) throw;
                return (124, $"docker {args[0]} timed out");
            }
            return (p.ExitCode, (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false)));
        }
    }
}
