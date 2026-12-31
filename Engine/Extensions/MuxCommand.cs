namespace MuxSwarm.Engine.Extensions;

/// <summary>
/// How an extension process starts another Mux on this install (<c>mux</c> in <c>initialize</c>): the program with this process's
/// config files and workspace, the folder to start it in, and where sessions are saved. Add a mode, e.g. <c>--acp</c>.
/// </summary>
internal static class MuxCommand
{
    /// <summary>The <c>mux</c> value.</summary>
    internal sealed record Info(IReadOnlyList<string> Command, string Cwd, string Sessions);

    /// <summary>Tests replace it.</summary>
    internal static Func<Info> Current = Build;

    private static Info Build()
    {
        string exe = Environment.ProcessPath ?? "MuxSwarm";
        List<string> command = [exe];
        // `dotnet MuxSwarm.dll` (a dev run): the host needs the app path first.
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            command.Add(Path.Combine(AppContext.BaseDirectory, "MuxSwarm.dll"));
        command.AddRange(["--cfg", Path.GetFullPath(PlatformContext.ConfigPath), "--swarmcfg", Path.GetFullPath(PlatformContext.SwarmPath),
            "--workspace", PlatformContext.WorkspaceRoot]);
        return new(command, Directory.GetCurrentDirectory(), PlatformContext.SessionsDirectory);
    }
}
