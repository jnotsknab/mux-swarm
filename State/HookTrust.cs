using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MuxSwarm.Engine;

namespace MuxSwarm.State;

/// <summary>
/// The hooks the user said yes to, for each Swarm.json. A hook that is not among them never runs, also not after a restart.
/// Kept beside the state of the extensions, outside the sandbox agents write to, as hashes.
/// </summary>
internal static class HookTrust
{
    /// <summary>Test seam: another state file.</summary>
    internal static string? PathOverride;
    private static string StatePath => PathOverride ?? Path.Combine(Engine.Extensions.ExtensionHub.StateDirectory, "hooks.state.json");
    private static readonly Lock Gate = new();
    private static readonly HashSet<string> Session = [];     // also holds when the file cannot be written

    private static string Owner => PlatformContext.IsWindows ? Path.GetFullPath(PlatformContext.SwarmPath).ToLowerInvariant() : Path.GetFullPath(PlatformContext.SwarmPath);

    // Everything that decides what runs and when; only these, so that an update of Mux does not ask again.
    private static string Key(HookConfig h) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new object?[] { Owner, h.Id, h.Command, h.Args, h.When.Events, h.When.Agent, h.When.Tool, h.Mode.ToString(), h.Persistent }))));

    /// <summary>At the start. The first time this Swarm.json is seen, what it has counts as accepted: those hooks ran before this list existed.</summary>
    internal static void Begin(IReadOnlyList<HookConfig> saved)
    {
        lock (Gate)
            if (Read()?.ContainsKey(Owner) != true) Save(saved);
    }

    internal static bool Accepted(HookConfig hook)
    {
        lock (Gate)
        {
            var key = Key(hook);
            return Session.Contains(key) || (Read()?.TryGetValue(Owner, out var mine) == true && mine.Contains(key));
        }
    }

    /// <summary>The user made this hook himself (<c>/createhook</c>).</summary>
    internal static void Accept(HookConfig hook) { lock (Gate) Save([hook]); }

    /// <summary>These are accepted and no others: a hook that was taken out and comes back is asked about again.</summary>
    internal static void Only(IReadOnlyList<HookConfig> hooks)
    {
        lock (Gate)
        {
            var keys = hooks.Select(Key).ToHashSet();
            if (Read()?.GetValueOrDefault(Owner) is { } mine && keys.SetEquals(mine)) { Session.Clear(); return; }
            Session.Clear();
            Save(hooks, only: true);
        }
    }

    /// <summary>Test seam: what this process accepted is forgotten, as after a restart.</summary>
    internal static void Forget() { lock (Gate) Session.Clear(); }

    private static void Save(IReadOnlyList<HookConfig> hooks, bool only = false)
    {
        var keys = hooks.Select(Key).ToList();
        Session.UnionWith(keys);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            var all = Read() ?? [];
            all[Owner] = [.. (only ? [] : all.GetValueOrDefault(Owner) ?? []).Union(keys)];
            ConfigFile.Write(StatePath, JsonSerializer.Serialize(all));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { OtelLogger.Warn($"The accepted hooks were not saved: {ex.Message}"); }
    }

    // Null when there is no file. One that cannot be read accepts nothing, so Mux asks again.
    private static Dictionary<string, List<string>>? Read()
    {
        for (int attempt = 0; ; attempt++)
            try { return File.Exists(StatePath) ? JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(StatePath)) ?? [] : null; }
            catch (JsonException) { return new() { [Owner] = [] }; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 20) return new() { [Owner] = [] };
                Thread.Sleep(25);                              // another process is putting a new one in place
            }
    }
}
