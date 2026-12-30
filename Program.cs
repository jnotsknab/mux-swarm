using System.Text;
using System.Text.Json;
using MuxSwarm.Engine;
using Spectre.Console;

namespace MuxSwarm
{
    internal static class Program
    {
        internal static int? TryHandleEarlyFlag(string[] args, TextWriter output)
        {
            foreach (var a in args)
            {
                if (a == "-V" || a.Equals("--version", StringComparison.OrdinalIgnoreCase))
                {
                    output.WriteLine(App.Version);
                    return 0;
                }
                if (a == "-h" || a.Equals("--help", StringComparison.OrdinalIgnoreCase))
                {
                    output.WriteLine(Help.HelpText.Replace("\r\n", "\n").Replace("\n", Environment.NewLine));
                    return 0;
                }
            }
            return null;
        }

        static async Task<int> Main(string[] args)
        {
            try
            {
                Console.InputEncoding = Encoding.UTF8;
                Console.OutputEncoding = Encoding.UTF8;
                AnsiConsole.Profile.Encoding = Encoding.UTF8;
                AnsiConsole.Profile.Capabilities.Unicode = true;

                // --version / --help: print and exit BEFORE any init (no Configs/ write, no setup, no hooks).
                if (TryHandleEarlyFlag(args, Console.Out) is { } earlyExit)
                    return earlyExit;

                // Before anything spawns MCP servers or other child processes.
                StartupThreads.Apply();

                static string? ArgValue(string[] args, string flag)
                    => Array.IndexOf(args, flag) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;

                // --join <link>: watch a shared session. Cold path - no config, setup, providers,
                // MCP or hooks are touched, so a guest needs nothing but this binary.
                if (Array.IndexOf(args, "--join") >= 0)
                    return await MuxSwarm.Engine.Share.ShareGuest.RunCliAsync(ArgValue(args, "--join"));

                // A serve thread child (started by ServeThreads) is marked in its environment; read and clear it first.
                MuxSwarm.Engine.ServeThreads.CaptureChildEnvironment();

                //Override for native multi-tenancy support
                PlatformContext.ApplyOverrides(
                    ArgValue(args, "--cfg"),
                    ArgValue(args, "--swarmcfg")
                );

                // Set StdioMode BEFORE constructing App. The App() constructor starts
                // HookWorker, whose Start() shows a blocking console Confirm prompt for
                // configured hooks unless StdioMode is set. In --serve / --stdio runs
                // there is no interactive console to answer it, so without this the
                // runtime hangs at startup whenever swarm.json has hooks. StdioMode was
                // previously only set later (ParseArgs / ServeMode.StartAsync), after the
                // constructor had already run — hence the ordering bug.
                // --selftest is a headless CI run: same early gate so a hooks Confirm can never hang it.
                if (Array.IndexOf(args, "--stdio") >= 0 || Array.IndexOf(args, "--serve") >= 0
                    || Array.IndexOf(args, "--selftest") >= 0)
                    MuxConsole.StdioMode = true;

                // --acp (Zed Agent Client Protocol) is a machine transport too: gate StdioMode
                // early (so startup hooks never block on a console prompt) and mark AcpActive so
                // structured events divert to the ACP sink instead of polluting the JSON-RPC stdout.
                if (Array.IndexOf(args, "--acp") >= 0)
                {
                    MuxConsole.StdioMode = true;
                    MuxConsole.AcpActive = true;
                }

                var app = new App();
                return await app.Run(args);
            }
            catch (JsonException ex)
            {
                MuxConsole.WriteError("Failed to parse configuration file.");
                MuxConsole.WriteMuted("This usually means your config JSON is malformed or uses an outdated format.");
                MuxConsole.WriteMuted($"Details: {ex.Message}");
                MuxConsole.WriteLine();
                MuxConsole.WriteMuted($"Config path: {PlatformContext.ConfigPath}");
                MuxConsole.WriteMuted("Try fixing the JSON manually, or delete the file and re-run /setup.");
                return 1;
            }
            catch (FileNotFoundException ex)
            {
                MuxConsole.WriteError($"Required file not found: {ex.FileName}");
                MuxConsole.WriteMuted("Re-run /setup or check your config paths.");
                return 1;
            }
            catch (UnauthorizedAccessException ex)
            {
                MuxConsole.WriteError("Permission denied accessing a file or directory.");
                MuxConsole.WriteMuted(ex.Message);
                return 1;
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("\n[FATAL] Unhandled exception:");
                Console.ResetColor();
                Console.WriteLine(ex);
                return ex.HResult != 0 ? ex.HResult : 1;
            }
        }
    }
}