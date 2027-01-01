namespace MuxSwarm.Engine.Extensions;

/// <summary>
/// Owns the running extension processes. Only extensions that declare a <c>process</c> AND are
/// listed in <c>extensions.trusted</c> are started. Inert (one volatile read per event) when no
/// process runs.
/// </summary>
internal static class ExtensionHost
{
    // Replaced wholesale (never mutated), so readers just take the current reference.
    private static volatile ExtensionProcess[] _running = [];

    /// <summary>The running extension processes.</summary>
    internal static IReadOnlyList<ExtensionProcess> Running => _running;

    // Intercept rules of the processes a Restart stopped, until the new set is installed; null otherwise.
    private static volatile (string Name, IReadOnlyList<InterceptRule> Rules)[]? _restarting;

    /// <summary>While a <see cref="Restart"/> runs: the stopped processes' intercept rules. Tool calls in that
    /// window resolve them like a dead process (each rule's <c>onTimeout</c>), so a deny guard never lapses.</summary>
    internal static IReadOnlyList<(string Name, IReadOnlyList<InterceptRule> Rules)>? Restarting => _restarting;

    /// <summary>Test seam: runs inside <see cref="Restart"/> after the old processes stop, before new ones start.</summary>
    internal static Action? BeforeStart;

    /// <summary>
    /// Stop every running process, then start the trusted process extensions in
    /// <paramref name="extensions"/>. Returns problems (untrusted, failed to start).
    /// </summary>
    /// <param name="unsandboxed">Trusted extensions exempted from the sandbox by config.</param>
    /// <param name="sandbox">The configured sandbox; null runs every process on the host.</param>
    /// <param name="scopes"><c>extensions.agents</c>: extension name -> the agents it is limited to.</param>
    internal static IReadOnlyList<string> Restart(IReadOnlyList<ExtensionRegistry.Extension> extensions, ICollection<string> trusted,
        ICollection<string>? unsandboxed = null, SandboxConfig? sandbox = null, IReadOnlyDictionary<string, List<string>>? scopes = null)
    {
        _restarting = [.. _running.Where(p => p.Intercepts.Count > 0).Select(p => (p.Name, p.Intercepts))];
        try { return StartAll(extensions, trusted, unsandboxed, sandbox, scopes); }
        finally { _restarting = null; }
    }

    private static IReadOnlyList<string> StartAll(IReadOnlyList<ExtensionRegistry.Extension> extensions, ICollection<string> trusted,
        ICollection<string>? unsandboxed, SandboxConfig? sandbox, IReadOnlyDictionary<string, List<string>>? scopes)
    {
        StopAll();
        BeforeStart?.Invoke();
        var problems = new List<string>();
        var started = StartProcesses(extensions, trusted, unsandboxed, sandbox, scopes, problems);
        lock (Swap) _running = [.. _running, .. started];
        return problems;
    }

    private static readonly object Swap = new();

    /// <summary>
    /// Restart one extension's process and leave the others running (live reload, opening or closing an extension from the apps folder).
    /// <paramref name="extension"/> null only stops it.
    /// </summary>
    internal static IReadOnlyList<string> RestartOne(string name, ExtensionRegistry.Extension? extension, ICollection<string> trusted,
        ICollection<string>? unsandboxed = null, SandboxConfig? sandbox = null, IReadOnlyDictionary<string, List<string>>? scopes = null)
    {
        var problems = new List<string>();
        lock (Swap)
        {
            var old = _running.Where(p => p.Name == name).ToArray();
            _restarting = [.. old.Where(p => p.Intercepts.Count > 0).Select(p => (p.Name, p.Intercepts))];
            try
            {
                _running = [.. _running.Where(p => p.Name != name)];
                foreach (var p in old) p.Dispose();
                if (extension is not null)
                    _running = [.. _running, .. StartProcesses([extension], trusted, unsandboxed, sandbox, scopes, problems)];
            }
            finally { _restarting = null; }
        }
        return problems;
    }

    private static List<ExtensionProcess> StartProcesses(IReadOnlyList<ExtensionRegistry.Extension> extensions, ICollection<string> trusted,
        ICollection<string>? unsandboxed, SandboxConfig? sandbox, IReadOnlyDictionary<string, List<string>>? scopes, List<string> problems)
    {
        NativeTools.SandboxSpec? spec = null;
        string? sandboxError = null;
        if (sandbox is not null)
        {
            try { spec = NativeTools.SandboxBackend.Resolve(sandbox); }
            catch (NativeTools.SandboxException ex) { sandboxError = ex.Message; }
        }
        var started = new List<ExtensionProcess>();
        foreach (var ext in extensions)
        {
            if (ext.Process is not { } procSpec) continue;
            if (!trusted.Contains(ext.Name))
            {
                problems.Add($"{ext.Name}: process not started; add \"{ext.Name}\" to extensions.trusted to allow it.");
                continue;
            }
            // A thread shares the app process of the main serve. Gates and event listeners stay local: they concern this process.
            if (ServeThreads.IsChild && ext.Components.Count > 0 && ext.Intercepts.Count == 0 && ext.Events.Count == 0)
            {
                var shared = ExtensionProcess.Remote(ext.Name);
                shared.Scope = ScopeOf(ext.Name, scopes);
                started.Add(shared);
                continue;
            }
            bool exempt = unsandboxed?.Contains(ext.Name) == true;
            if (!exempt && sandboxError is not null)
            {
                // Never fall back to the host when the configured sandbox is unusable.
                problems.Add($"{ext.Name}: process not started: the sandbox is not usable ({sandboxError}). " +
                             $"Fix sandbox.backend or add \"{ext.Name}\" to extensions.unsandboxed.");
                continue;
            }
            try
            {
                var process = ExtensionProcess.Start(ext.Name, ext.Dir, procSpec, ext.Events, exempt ? null : spec, ext.Intercepts,
                    ext.Manifest?.Web?.Api is null ? null : Directory.CreateDirectory(ExtensionHub.DataDirectory(ext.Name)).FullName);
                process.Scope = ScopeOf(ext.Name, scopes);
                started.Add(process);
            }
            catch (Exception ex)
            {
                problems.Add($"{ext.Name}: process failed to start: {ex.Message}");
                ExtensionHub.LogError(ext.Dir, $"process failed to start: {ex.Message}");
            }
        }
        return started;
    }

    /// <summary>Stop and dispose every running extension process.</summary>
    internal static void StopAll()
    {
        ExtensionProcess[] running;
        lock (Swap) { running = _running; _running = []; }
        foreach (var p in running) p.Dispose();
    }

    /// <summary>
    /// Forward a lifecycle event to every running extension subscribed to it. A scoped extension gets an
    /// agent's events only for its agents (or their sub-agents); events tied to no agent reach everyone.
    /// Never blocks.
    /// </summary>
    internal static void Publish(HookEvent e)
    {
        var running = _running;
        if (running.Length == 0) return;
        foreach (var p in running)
            if (p.Wants(e.Event) && p.InScope(e.Agent, e.ParentAgent, e.Ancestors)) p.PostEvent(e);
    }

    /// <summary>The agents <paramref name="extension"/> is limited to, or null when it is not scoped (or the list is empty).</summary>
    internal static IReadOnlySet<string>? ScopeOf(string extension, IReadOnlyDictionary<string, List<string>>? scopes)
    {
        if (scopes is null || !scopes.TryGetValue(extension, out var agents)) return null;
        var set = new HashSet<string>(agents.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()), StringComparer.OrdinalIgnoreCase);
        return set.Count == 0 ? null : set;
    }
}
