using System.Text.Json;

namespace MuxSwarm.Engine.Extensions;

/// <summary><c>app/emit</c>: a process pushes an event to every open page.</summary>
internal static class ExtensionBus
{
    /// <summary>Largest binary payload of one message, in bytes.</summary>
    internal const int MaxBinaryBytes = 8 * 1024 * 1024;

    /// <summary>One pushed event. <c>Bytes</c> is null for JSON-only events.</summary>
    internal sealed record Event(string Extension, string Name, JsonElement Data, byte[]? Bytes, bool SocketOnly = false);

    internal static event Action<Event>? Emitted;

    /// <summary>Publish <c>{ event, data?, base64?, socket? }</c>; <c>socket: true</c> (pictures, high rates) reaches only the extension's own sockets. Returns why it was refused, else null.</summary>
    internal static string? Emit(string extension, JsonElement p)
    {
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("event", out var n) || n.ValueKind != JsonValueKind.String
            || n.GetString() is not { Length: > 0 and <= 64 } name)
            return "params.event must be a string of 1-64 characters";
        var data = p.TryGetProperty("data", out var d) ? d.Clone() : default;
        byte[]? bytes = null;
        if (p.TryGetProperty("base64", out var b) && b.ValueKind == JsonValueKind.String)
        {
            if (b.GetString()!.Length > MaxBinaryBytes / 3 * 4 + 4) return "params.base64 is larger than 8 MB";
            if (!b.TryGetBytesFromBase64(out bytes)) return "params.base64 is not base64";
        }
        Emitted?.Invoke(new Event(extension, name, data, bytes,
            p.TryGetProperty("socket", out var s) && s.ValueKind == JsonValueKind.True));
        return null;
    }
}
