using System.Diagnostics;
using System.Text.Json;

namespace MuxSwarm.Engine.Speech;

/// <summary>What the read-only hardware scan found.</summary>
internal sealed record SpeechHardware
{
    /// <summary>NVIDIA GPU name, or null when none was found.</summary>
    public string? Gpu { get; init; }
    /// <summary>GPU memory in MB (total / free), 0 when unknown.</summary>
    public int VramTotalMb { get; init; }
    public int VramFreeMb { get; init; }
    /// <summary>System memory in MB, 0 when unknown.</summary>
    public long RamMb { get; init; }
    public int Cores { get; init; }
    public bool DockerInstalled { get; init; }
    public bool DockerRunning { get; init; }
    /// <summary>OpenAI-compatible servers answering on this machine: base URL (ending in /v1) and their model ids.</summary>
    public IReadOnlyList<(string Url, IReadOnlyList<string> Models)> Servers { get; init; } = [];

    /// <summary>One line for the user.</summary>
    public string Describe() =>
        $"{(Gpu is null ? "no NVIDIA GPU" : $"{Gpu} ({VramTotalMb / 1024.0:0.#} GB, {VramFreeMb / 1024.0:0.#} GB free)")}, " +
        $"{(RamMb > 0 ? $"{RamMb / 1024.0:0} GB RAM, " : "")}{Cores} CPU threads, " +
        $"Docker {(DockerRunning ? "running" : DockerInstalled ? "installed but not running" : "not found")}" +
        (Servers.Count > 0 ? $", {Servers.Count} local model server(s) found" : "");
}

/// <summary>A suggested local voice stack.</summary>
internal sealed record SpeechRecommendation(string Tier, string Server, string SttEndpoint, string SttModel, string TtsEndpoint,
    string TtsModel, string Reason)
{
    /// <summary>Short label for a picker.</summary>
    public string Label => Tier switch
    {
        "existing" => $"Use the speech server already running at {SttEndpoint}",
        "gpu" => "Run a GPU speech server for me (Docker, whisper large-v3-turbo + Kokoro)",
        "cpu" => "Run a CPU speech server for me (Docker, distil-whisper small + Kokoro)",
        _ => "Use realtime voice instead (/speech realtime)",
    };
}

/// <summary>Prompts the setup asks; the TUI implementation uses Mux's pickers, tests script them.</summary>
internal interface ISpeechSetupPrompts
{
    bool Confirm(string question, bool defaultYes);
    string Select(string question, IReadOnlyList<string> options);
    string Ask(string question, string? defaultValue);
}

/// <summary>
/// <c>/speech setup</c> (and the first <c>/speech local</c> without a <c>speech.local</c> block): picks the local voice
/// stack with the user. Optionally scans the machine (read-only), recommends a tier, lets the user accept, change or
/// replace it with their own servers, picks the narrator, and returns the <c>speech</c> config to save. A server Mux runs
/// (Docker speaches) is started on the first <c>/speech local</c>, not here, so the TUI never blocks on a download.
/// </summary>
internal static class SpeechSetup
{
    internal const string CpuSttModel = "Systran/faster-distil-whisper-small.en";
    internal const string GpuSttModel = "deepdml/faster-whisper-large-v3-turbo-ct2";
    internal const string TtsModel = "speaches-ai/Kokoro-82M-v1.0-ONNX";
    internal const string Cancel = "Cancel";

    /// <summary>True when <paramref name="cfg"/> cannot run the local backend yet (no speech-to-text or text-to-speech server).</summary>
    internal static bool NeedsSetup(SpeechConfig? cfg) =>
        cfg?.Local is not { } l || string.IsNullOrWhiteSpace(l.SttEndpoint) || string.IsNullOrWhiteSpace(l.TtsEndpoint);

    /// <summary>The read-only machine scan; tests replace it.</summary>
    internal static Func<CancellationToken, Task<SpeechHardware>> Scan = ScanAsync;

    /// <summary>
    /// Recommend a stack for <paramref name="hw"/>: a speech server already running wins (nothing to install); else a GPU
    /// server when an NVIDIA GPU has room (8 GB total, 3 GB free) and Docker is there; else a CPU server when Docker is
    /// there and the machine has 8 GB RAM and 4 threads; else realtime voice (a hosted model does the heavy lifting).
    /// </summary>
    internal static SpeechRecommendation Recommend(SpeechHardware hw)
    {
        string managedUrl = $"http://127.0.0.1:{SpeechServer.DefaultPort}/v1";
        foreach (var (url, models) in hw.Servers)
        {
            // Mux's own managed server (a re-run of the setup while it runs) is not an "existing" server: keep it managed.
            if (string.Equals(url.TrimEnd('/'), managedUrl, StringComparison.OrdinalIgnoreCase)) continue;
            var stt = models.FirstOrDefault(IsSttModel);
            var tts = models.FirstOrDefault(IsTtsModel);
            if (stt is not null && tts is not null)
                return new("existing", "", url, stt, url, tts, "a speech server with speech-to-text and text-to-speech models is already running");
        }
        string local = $"http://127.0.0.1:{SpeechServer.DefaultPort}/v1";
        if (hw.DockerInstalled && hw.Gpu is not null && hw.VramTotalMb >= 8192 && hw.VramFreeMb >= 3072)
            return new("gpu", "speaches-cuda", local, GpuSttModel, local, TtsModel,
                $"{hw.Gpu} has {hw.VramFreeMb / 1024.0:0.#} GB free, enough for fast, accurate speech-to-text on the GPU");
        if (hw.DockerInstalled && hw.RamMb >= 8192 && hw.Cores >= 4)
            return new("cpu", "speaches-cpu", local, CpuSttModel, local, TtsModel,
                hw.Gpu is null ? "no NVIDIA GPU, but enough CPU for small speech models (about 1 s per turn)"
                               : $"{hw.Gpu} has only {hw.VramFreeMb / 1024.0:0.#} GB free, so the speech models run on the CPU (about 1 s per turn)");
        return new("realtime", "", "", "", "", "",
            !hw.DockerInstalled ? "Docker is not installed, so Mux cannot run a speech server here"
                                : "this machine is small for local speech models");
    }

    private static bool IsSttModel(string id) => id.Contains("whisper", StringComparison.OrdinalIgnoreCase) || id.Contains("parakeet", StringComparison.OrdinalIgnoreCase)
        || id.Contains("moonshine", StringComparison.OrdinalIgnoreCase);
    private static bool IsTtsModel(string id) => id.Contains("kokoro", StringComparison.OrdinalIgnoreCase) || id.Contains("piper", StringComparison.OrdinalIgnoreCase)
        || id.Contains("tts", StringComparison.OrdinalIgnoreCase);
    private static bool IsSpeechModel(string id) => IsSttModel(id) || IsTtsModel(id) || id.Contains("embed", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Run the setup. Returns the <c>speech</c> config to save (a copy of <paramref name="current"/> with the choices
    /// applied), or null when the user cancelled. <paramref name="currentModel"/> is the lead agent's model, the default
    /// narrator.
    /// </summary>
    internal static async Task<SpeechConfig?> RunAsync(SpeechConfig current, string? currentModel, ISpeechSetupPrompts ui,
        Action<string> notice, CancellationToken ct)
    {
        var cfg = Copy(current);
        cfg.Local ??= new LocalSpeechConfig();
        SpeechHardware? hw = null;
        if (ui.Confirm("Set up local voice. Scan this machine and recommend a local stack? (read-only: GPU, memory, CPU, Docker, local model servers)", true))
        {
            notice("[speech] scanning...");
            hw = await Scan(ct).ConfigureAwait(false);
            notice($"[speech] found: {hw.Describe()}.");
        }

        string local = $"http://127.0.0.1:{SpeechServer.DefaultPort}/v1";
        var cpu = new SpeechRecommendation("cpu", "speaches-cpu", local, CpuSttModel, local, TtsModel, "");
        var gpu = new SpeechRecommendation("gpu", "speaches-cuda", local, GpuSttModel, local, TtsModel, "");
        const string own = "Use my own speech servers (enter the URLs)";
        const string realtime = "Use realtime voice instead (/speech realtime)";

        var options = new List<string>();
        SpeechRecommendation? rec = null;
        string question = "How should Mux do speech-to-text and text-to-speech?";
        if (hw is not null)
        {
            rec = Recommend(hw);
            question = $"Recommended: {rec.Label}, because {rec.Reason}.";
            options.Add("Recommended: " + rec.Label);
        }
        foreach (var o in new[] { cpu.Label, gpu.Label, own, realtime })
            if (rec is null || o != rec.Label) options.Add(o);
        options.Add(Cancel);

        var pick = ui.Select(question, options);
        if (pick == Cancel) return null;
        var chosen = pick.StartsWith("Recommended: ", StringComparison.Ordinal) ? rec! : pick == cpu.Label ? cpu : pick == gpu.Label ? gpu : null;
        if (pick == realtime || chosen?.Tier == "realtime")
        {
            cfg.Backend = "realtime";
            return cfg;
        }

        var l = cfg.Local;
        if (chosen is not null)
        {
            l.Server = chosen.Server;
            l.SttEndpoint = chosen.SttEndpoint; l.SttModel = chosen.SttModel;
            l.TtsEndpoint = chosen.TtsEndpoint; l.TtsModel = chosen.TtsModel;
            if (chosen.SttModel.EndsWith(".en", StringComparison.OrdinalIgnoreCase)) l.Language = "en";
            if (SpeechServer.IsManaged(chosen.Server) && hw is { DockerInstalled: false })
                notice("[speech] Docker was not found: install it before /speech local, or run /speech setup again and enter your own servers.");
        }
        else
        {
            l.Server = "";
            l.SttEndpoint = ui.Ask("Speech-to-text server URL (serves /audio/transcriptions):", Blank(l.SttEndpoint) ?? local);
            l.SttModel = ui.Ask("Speech-to-text model:", Blank(l.SttModel) ?? CpuSttModel);
            l.TtsEndpoint = ui.Ask("Text-to-speech server URL (serves /audio/speech):", Blank(l.TtsEndpoint) ?? l.SttEndpoint);
            l.TtsModel = ui.Ask("Text-to-speech model:", Blank(l.TtsModel) ?? TtsModel);
            l.TtsVoice = ui.Ask("Voice (empty = af_heart):", Blank(l.TtsVoice) ?? "");
        }

        // Narrator: the model that writes everything Mux says.
        var narrators = new List<string> { $"Your current model{(currentModel is null ? "" : $" ({currentModel})")} - simplest" };
        var found = new List<(string Url, string Model)>();
        foreach (var (url, models) in hw?.Servers ?? [])
            foreach (var m in models.Where(m => !IsSpeechModel(m)).Take(3))
            {
                found.Add((url, m));
                narrators.Add($"Local model {m} at {url} - private, fast if it is small");
            }
        narrators.Add("Another OpenAI-compatible endpoint (enter it)");
        var n = ui.Select("Which model should talk to you? It writes everything Mux says, so a small fast model is best.", narrators);
        int ni = narrators.IndexOf(n);
        if (ni <= 0) { l.NarratorEndpoint = ""; l.NarratorModel = ""; }
        else if (ni <= found.Count) { l.NarratorEndpoint = found[ni - 1].Url; l.NarratorModel = found[ni - 1].Model; }
        else
        {
            l.NarratorEndpoint = ui.Ask("Narrator endpoint (OpenAI-compatible, ends in /v1):", Blank(l.NarratorEndpoint) ?? "http://127.0.0.1:8080/v1");
            l.NarratorModel = ui.Ask("Narrator model:", Blank(l.NarratorModel) ?? "");
        }

        cfg.Backend = "local";
        if (!ui.Confirm(Summary(cfg) + " Save this to your config?", true)) return null;
        return cfg;
    }

    /// <summary>What the setup will save, in one paragraph.</summary>
    internal static string Summary(SpeechConfig cfg)
    {
        var l = cfg.Local;
        string speech = SpeechServer.IsManaged(l.Server)
            ? $"Mux runs a speech server for you ({l.Server}, Docker container {SpeechServer.ContainerName}, started on /speech local)"
            : $"speech-to-text {l.SttModel} at {l.SttEndpoint}, text-to-speech {l.TtsModel} at {l.TtsEndpoint}";
        string narrator = string.IsNullOrWhiteSpace(l.NarratorModel) ? "your current model" : $"{l.NarratorModel} at {l.NarratorEndpoint}";
        return $"Local voice: {speech}; narrator: {narrator}.";
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    internal static SpeechConfig Copy(SpeechConfig c) =>
        JsonSerializer.Deserialize<SpeechConfig>(JsonSerializer.Serialize(c)) ?? new SpeechConfig();

    // ───────────── read-only scan ─────────────

    /// <summary>Ports where local model servers usually listen: speaches, Kokoro-FastAPI, llama.cpp, Ollama, LM Studio, vLLM.</summary>
    internal static readonly int[] ProbePorts = [SpeechServer.DefaultPort, 8000, 8880, 8080, 11434, 1234, 5000];

    private static async Task<SpeechHardware> ScanAsync(CancellationToken ct)
    {
        var gpu = Task.Run(() => NvidiaSmi(ct), ct);
        var docker = SpeechServer.Docker(["info", "--format", "{{.ServerVersion}}"], TimeSpan.FromSeconds(15), ct);
        var servers = Task.WhenAll(ProbePorts.Distinct().Select(p => ProbeAsync(p, ct)));
        var (name, total, free) = await gpu.ConfigureAwait(false);
        var d = await docker.ConfigureAwait(false);
        var found = (await servers.ConfigureAwait(false)).Where(s => s is not null).Select(s => s!.Value).ToList();
        long ram = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024);
        return new SpeechHardware
        {
            Gpu = name, VramTotalMb = total, VramFreeMb = free, RamMb = ram, Cores = Environment.ProcessorCount,
            DockerInstalled = d.Code != 127, DockerRunning = d.Code == 0, Servers = found,
        };
    }

    private static (string?, int, int) NvidiaSmi(CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi", "--query-gpu=name,memory.total,memory.free --format=csv,noheader,nounits")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi);
            if (p is null) return (null, 0, 0);
            p.StandardInput.Close();
            var line = p.StandardOutput.ReadLine();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } return (null, 0, 0); }
            return ParseNvidiaSmi(line);
        }
        catch { return (null, 0, 0); }
    }

    /// <summary>One <c>nvidia-smi --query-gpu=name,memory.total,memory.free --format=csv,noheader,nounits</c> line.</summary>
    internal static (string?, int, int) ParseNvidiaSmi(string? line)
    {
        var parts = (line ?? "").Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length < 3 || parts[0].Length == 0) return (null, 0, 0);
        int.TryParse(parts[1], out var total);
        int.TryParse(parts[2], out var free);
        return (parts[0], total, free);
    }

    private static async Task<(string, IReadOnlyList<string>)?> ProbeAsync(int port, CancellationToken ct)
    {
        string url = $"http://127.0.0.1:{port}/v1";
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(1.5) };
            var body = await http.GetStringAsync(url + "/models", ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
            var ids = data.EnumerateArray().Select(m => m.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "").Where(s => s.Length > 0).ToList();
            return (url, ids);
        }
        catch { return null; }
    }
}

/// <summary>The setup's questions as Mux pickers in the terminal UI.</summary>
internal sealed class ConsoleSpeechSetupPrompts : ISpeechSetupPrompts
{
    public bool Confirm(string question, bool defaultYes) => MuxConsole.Confirm(question, defaultYes);
    public string Select(string question, IReadOnlyList<string> options) => MuxConsole.Select(question, options);
    public string Ask(string question, string? defaultValue) => MuxConsole.Prompt(question, defaultValue).Trim();
}
