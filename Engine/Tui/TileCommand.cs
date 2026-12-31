namespace MuxSwarm.Engine.Tui;

/// <summary><c>/tiles</c>: opt-in tiles and sidebars in the full-screen TUI.</summary>
internal static class TileCommand
{
    internal static bool Matches(string line) =>
        line.Equals("/tiles", StringComparison.OrdinalIgnoreCase) || line.StartsWith("/tiles ", StringComparison.OrdinalIgnoreCase);

    internal static void Run(string line)
    {
        var args = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Skip(1).ToArray();
        if (MuxConsole.TuiTileCommand(args) is { } message) MuxConsole.WriteInfo(message);
    }
}
