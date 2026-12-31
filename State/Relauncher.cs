using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using MuxSwarm.Engine;

namespace MuxSwarm.State;

/// <summary>
/// Restarts the running mux-swarm process with the same argv, working folder, environment and output.
/// Used by <c>POST /api/restart</c> and by the self-updater after a binary swap. The binary is resolved
/// from <see cref="PlatformContext.BaseDirectory"/> (never a shim).
/// <para>Unix: the process replaces itself (<c>execve</c>) as the last exit step, so it keeps its PID,
/// terminal and service supervisor. Windows: a successor is started outside Mux's kill-on-close job; a
/// server's successor waits for THIS process to exit (<c>--relaunch-after &lt;pid&gt;</c>) before it binds.</para>
/// </summary>
public static class Relauncher
{
    private const string RelaunchAfterFlag = "--relaunch-after";

    /// <summary>Original process argv, captured at startup so a relaunch reproduces the same invocation.</summary>
    public static string[] OriginalArgs { get; set; } = Array.Empty<string>();

    private static string BinaryName =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "MuxSwarm.exe" : "MuxSwarm";

    /// <summary>
    /// If argv contains <c>--relaunch-after &lt;pid&gt;</c>, block until that PID has exited (bounded),
    /// so the successor never races the predecessor for the serve port / file locks. Returns the argv
    /// with the flag pair stripped. No-op (returns argv unchanged) when the flag is absent.
    /// </summary>
    public static string[] WaitForPredecessorAndStrip(string[] args)
    {
        var idx = Array.IndexOf(args, RelaunchAfterFlag);
        if (idx < 0 || idx + 1 >= args.Length) return args;

        if (int.TryParse(args[idx + 1], out var pid))
        {
            try
            {
                var prev = Process.GetProcessById(pid);
                // Bounded wait: predecessor teardown (Kestrel + MCP children) is normally sub-second.
                prev.WaitForExit(30_000);
            }
            catch (ArgumentException) { /* already gone -- nothing to wait for */ }
            catch (Exception ex) { MuxConsole.WriteWarning($"relaunch: could not wait on pid {pid}: {ex.Message}"); }
        }

        // Strip the flag + its value from argv.
        var list = new List<string>(args);
        list.RemoveAt(idx + 1);
        list.RemoveAt(idx);
        return list.ToArray();
    }

    /// <summary>
    /// Why a restart would leave nothing running (a config or binary the successor cannot start with),
    /// or null. Checked while this process is still up, so it can stay up and say so.
    /// </summary>
    public static string? Preflight()
        => ServeThreads.IsChild ? "a thread cannot restart by itself; restart the main server"
           : CheckConfig<AppConfig>(PlatformContext.ConfigPath)
           ?? CheckConfig<SwarmConfig>(PlatformContext.SwarmPath, JsonSerializerOptions.Default)   // read strictly at the start
           ?? CheckBinary(Path.Combine(PlatformContext.BaseDirectory, BinaryName));

    internal static string? CheckConfig<T>(string path, JsonSerializerOptions? options = null)
    {
        if (!File.Exists(path)) return null;
        try { JsonSerializer.Deserialize<T>(File.ReadAllText(path), options ?? Setup.Setup.CfgSerialOpts); return null; }
        catch (Exception ex) { return $"{Path.GetFileName(path)} cannot be read: {ex.Message}"; }
    }

    internal static string? CheckBinary(string exe)
    {
        if (!File.Exists(exe)) return $"binary not found at {exe}";
        try
        {
            using var probe = Process.Start(new ProcessStartInfo(exe, "--version")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            probe.StandardInput.Close();
            probe.OutputDataReceived += (_, _) => { };
            probe.ErrorDataReceived += (_, _) => { };
            probe.BeginOutputReadLine();
            probe.BeginErrorReadLine();
            if (!probe.WaitForExit(30_000)) { probe.Kill(true); return "the binary did not answer --version"; }
            return probe.ExitCode == 0 ? null : $"the binary fails to start (--version exit code {probe.ExitCode})";
        }
        catch (Exception ex) { return $"the binary cannot be started: {ex.Message}"; }
    }

    /// <summary><paramref name="original"/> without any <c>--relaunch-after</c> pair.</summary>
    internal static List<string> SuccessorArgs(string[] original)
    {
        var list = new List<string>(original);
        var idx = list.IndexOf(RelaunchAfterFlag);
        if (idx >= 0) list.RemoveRange(idx, Math.Min(2, list.Count - idx));
        return list;
    }

    /// <summary>
    /// Start the successor. Windows: spawns it now (a terminal session: at exit). Unix: arms the <c>execve</c> that
    /// runs after every other exit handler. The CALLER must exit this process immediately afterwards.
    /// </summary>
    private static bool StartSuccessor()
    {
        try
        {
            var exe = Path.Combine(PlatformContext.BaseDirectory, BinaryName);
            var args = SuccessorArgs(OriginalArgs);
            if (!OperatingSystem.IsWindows())
            {
                // Subscribed last, so it runs after the handlers that stop children and flush telemetry.
                AppDomain.CurrentDomain.ProcessExit += (_, _) => Exec(exe, args);
                return true;
            }

            if (ServeMode.IsServing || Console.IsInputRedirected)
            {
                args.Add(RelaunchAfterFlag);
                args.Add(Environment.ProcessId.ToString());
                // A server takes no console input: leave the keyboard to the shell that gets its prompt back.
                SpawnOutsideJob(exe, args, ServeMode.IsServing);
                return true;
            }

            // A terminal session: the shell must not take the keyboard back while the successor reads it, and
            // our exit handlers must not redraw over it. So start it last, then stay (idle) until it ends.
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                EscapeKeyListener.SuspendInput();   // never released: the keyboard is the successor's now
                using var successor = Process.GetProcessById(SpawnOutsideJob(exe, args, noInput: false));
                SetConsoleCtrlHandler(IntPtr.Zero, true);   // Ctrl+C is the successor's now, too
                successor.WaitForExit();
            };
            return true;
        }
        catch (Exception ex)
        {
            MuxConsole.WriteWarning($"relaunch: failed to start the successor: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Restart: start the successor, tear down and exit this process. Returns only if the restart cannot
    /// work, in which case this process stays up.
    /// </summary>
    public static void RestartNow(Action? gracefulTeardown = null)
    {
        // A staged update takes the binary's place first, so that the successor IS the new version.
        SelfUpdater.ApplyStagedBinaryIfPresent();
        // "--update" is do-and-exit: the binary is in place now, running it again would only update again.
        var update = OriginalArgs.Contains("--update");
        var problem = update ? null : Preflight();
        if (problem != null || (!update && !StartSuccessor()))
        {
            MuxConsole.WriteError($"Restart failed: {problem ?? "could not start a successor process"}. Staying up.");
            return;
        }
        try { gracefulTeardown?.Invoke(); } catch { /* best effort */ }
        HookWorker.Stop();
        ProcessCleanup.Instance.Shutdown();
        Environment.Exit(0);
    }

    // ---- Unix: replace this process image ----

    // The terminal as we found it: execve skips the runtime's own restore.
    private static readonly byte[]? Terminal = SaveTerminal();

    private static byte[]? SaveTerminal()
    {
        if (OperatingSystem.IsWindows()) return null;
        var state = new byte[256];   // larger than struct termios on Linux and macOS
        return tcgetattr(0, state) == 0 ? state : null;
    }

    private static void Exec(string exe, List<string> args)
    {
        static IntPtr[] Native(IEnumerable<string> values) =>
            [.. values.Select(Marshal.StringToCoTaskMemUTF8), IntPtr.Zero];
        var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Select(e => $"{e.Key}={e.Value}");
        // Only in the foreground: changing the terminal from the background would stop the process.
        if (Terminal != null && tcgetpgrp(0) == getpgrp()) _ = tcsetattr(0, 0, Terminal);
        _ = execve(exe, Native(args.Prepend(exe)), Native(env));
        Console.Error.WriteLine($"Restart failed: execve error {Marshal.GetLastWin32Error()}. Start Mux-Swarm again.");
    }

    [DllImport("libc", SetLastError = true)] private static extern int execve(string path, IntPtr[] argv, IntPtr[] envp);
    [DllImport("libc")] private static extern int tcgetattr(int fd, byte[] state);
    [DllImport("libc")] private static extern int tcsetattr(int fd, int when, byte[] state);
    [DllImport("libc")] private static extern int tcgetpgrp(int fd);
    [DllImport("libc")] private static extern int getpgrp();

    // ---- Windows: spawn outside the kill-on-close job ----

    private const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;
    private const uint DETACHED_PROCESS = 0x00000008;
    private const int STARTF_USESTDHANDLES = 0x100;

    /// <summary>
    /// Like <see cref="Process.Start(ProcessStartInfo)"/> (same console, standard handles, environment and
    /// working folder), but outside this process's job, so the child survives our exit.
    /// </summary>
    internal static int SpawnOutsideJob(string exe, IReadOnlyList<string> args, bool noInput)
    {
        var command = new StringBuilder(Quote(exe));
        foreach (var a in args) command.Append(' ').Append(Quote(a));
        var line = command.ToString();

        using var nul = noInput ? File.OpenHandle("NUL", FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null;
        if (nul != null) SetHandleInformation(nul.DangerousGetHandle(), 1, 1);   // inheritable

        var si = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>(),
            dwFlags = STARTF_USESTDHANDLES,
            hStdInput = nul?.DangerousGetHandle() ?? GetStdHandle(-10),
            hStdOutput = GetStdHandle(-11),
            hStdError = GetStdHandle(-12),
        };
        // Without a console of our own the child would otherwise open a new window.
        uint flags = GetConsoleCP() == 0 ? DETACHED_PROCESS : 0;
        var cwd = Directory.GetCurrentDirectory();

        if (!CreateProcess(exe, new StringBuilder(line), IntPtr.Zero, IntPtr.Zero, true,
                flags | CREATE_BREAKAWAY_FROM_JOB, IntPtr.Zero, cwd, ref si, out var pi)
            // Refused only if the job we are in forbids breakaway (not ours then), so a plain spawn is safe.
            && !CreateProcess(exe, new StringBuilder(line), IntPtr.Zero, IntPtr.Zero, true,
                flags, IntPtr.Zero, cwd, ref si, out pi))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        return pi.dwProcessId;
    }

    /// <summary>One argument, quoted by the rules of the C runtime's command line parser.</summary>
    internal static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0) return arg;
        var sb = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { slashes++; continue; }
            sb.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return sb.Append('\\', slashes * 2).Append('"').ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string lpApplicationName, StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags,
        IntPtr lpEnvironment, string lpCurrentDirectory, ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll")] private static extern uint GetConsoleCP();
    [DllImport("kernel32.dll")] private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
    [DllImport("kernel32.dll")] private static extern bool SetHandleInformation(IntPtr handle, int mask, int flags);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
