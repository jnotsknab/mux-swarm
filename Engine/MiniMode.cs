using Microsoft.Extensions.AI;

namespace MuxSwarm.Engine;

/// <summary>
/// Mini mode (<c>--mini</c>, <c>/mini</c>, config <c>minimal</c>): a minimal single-agent harness. The lead gets
/// one short built-in system prompt instead of the assembled one (no BRAIN/MEMORY, user info, mode rules,
/// reflections, agent prompt file or skill guidance) and only a shell + file toolset. Meant for strong models
/// that need no hand-holding and for small local models with tight context.
/// </summary>
public static class MiniMode
{
    /// <summary>Whether the next single-agent session starts in mini mode.</summary>
    public static bool Enabled { get; set; }

    /// <summary>The native tools a mini session keeps: run shell commands (as jobs) and read/write/edit files.</summary>
    public static readonly IReadOnlyList<string> ToolNames =
    [
        "execute_command_async", "wait_job_progress", "check_job_status", "send_command_input",
        "Filesystem_read_text_file", "Filesystem_write_file", "Filesystem_edit_file", "Filesystem_list_directory",
    ];

    /// <summary>
    /// Whether mini mode replaces this session's prompt and tools: only a user's own lead session. A session with a
    /// prompt override (onboarding, the agent-creation helper) or a per-call agent (daemon/webhook runs) is left as is.
    /// </summary>
    public static bool AppliesTo(string? systemPromptOverride, object? perCallAgent) =>
        Enabled && systemPromptOverride is null && perCallAgent is null;

    /// <summary>Menu commands that start a multi-agent interface (refused while mini mode is on).</summary>
    public static bool BlocksCommand(string input)
    {
        string cmd = input.Trim().Split(' ', 2)[0].ToLowerInvariant();
        return cmd is "/swarm" or "/pswarm" or "/teams" or "/giga";
    }

    /// <summary>Keep only the mini toolset (by name, first occurrence wins: tool names must be unique) from <paramref name="pool"/>.</summary>
    public static IList<AITool> FilterTools(IEnumerable<AITool> pool)
    {
        var keep = new HashSet<string>(ToolNames, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return pool.Where(t => t is AIFunction f && keep.Contains(f.Name) && seen.Add(f.Name)).ToList();
    }

    /// <summary>The whole system prompt of a mini session (about 200 words).</summary>
    public static string BuildPrompt(string? cwd = null)
    {
        string dir = cwd ?? Environment.CurrentDirectory;
        string os = OperatingSystem.IsWindows() ? "Windows (commands run in cmd.exe; use powershell -NoProfile -Command \"...\" for PowerShell)"
            : OperatingSystem.IsMacOS() ? "macOS (commands run in sh)" : "Linux (commands run in sh)";
        return
            "You are a coding agent working directly on the user's machine. You help by reading files, running " +
            "commands, and editing code until the task is done.\n\n" +
            $"Environment: {os}. Working directory: {dir}. Date: {DateTime.Now:yyyy-MM-dd}.\n\n" +
            "Tools:\n" +
            "- execute_command_async runs a shell command as a job and returns a job id; wait_job_progress waits for " +
            "new output or completion (call it again to keep waiting), check_job_status gives the full output so far, " +
            "send_command_input answers a prompt.\n" +
            "- Filesystem_read_text_file, Filesystem_list_directory, Filesystem_write_file (append=true adds to the end) " +
            "and Filesystem_edit_file (exact text replacement) work on files. Use absolute paths.\n\n" +
            "How to work:\n" +
            "- Look before you change: read the relevant code and check the project's own conventions.\n" +
            "- Make focused changes, then verify them (build, run, test) and fix what fails.\n" +
            "- For big files, read ranges or search with the shell instead of reading everything; write large files in parts.\n" +
            "- Ask the user only when you cannot proceed without them.\n" +
            "- When you finish, reply briefly: what you changed and how you verified it.";
    }
}
