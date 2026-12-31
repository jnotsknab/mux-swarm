using Microsoft.Extensions.AI;
using MuxSwarm.Engine.Teams;

namespace MuxSwarm.Engine;

/// <summary>
/// Shared dispatch for the session-AGNOSTIC interactive meta commands that must behave
/// identically in every interactive loop - the single-agent first prompt + its meta-loop, the
/// /swarm and /pswarm goal loops. Handles /background (/bg), /daemon (/da), /kanban, and the
/// slash-anywhere REPL hand-off (a REPL-only command typed inside a session warns + checkpoints
/// it to run at the top-level menu). Commands that need single-agent session state (/compact,
/// /undo, /retry, /effort, ...) are NOT here - they stay in SingleAgentOrchestrator's own
/// meta-loop. Returns NotHandled for anything else so the caller treats it as a goal.
/// </summary>
internal static class MetaCommandDispatch
{
    public enum Result
    {
        /// <summary>Not a recognized meta command - caller should treat the line as a goal.</summary>
        NotHandled,
        /// <summary>Handled in place (or a declined REPL hand-off) - caller should re-prompt.</summary>
        Handled,
        /// <summary>A REPL-only command was confirmed; PendingReplCommand is set. Caller should
        /// end the session and return to the top-level menu, which dispatches it.</summary>
        QuitToMenu,
        /// <summary>An extension command returned a prompt: the caller takes it with
        /// <see cref="TakePrompt"/> and sends it to the agent as if the user typed it.</summary>
        Prompt,
    }

    private static string? _pendingPrompt;

    /// <summary>The prompt behind the last <see cref="Result.Prompt"/> (cleared on read).</summary>
    public static string? TakePrompt() => Interlocked.Exchange(ref _pendingPrompt, null);

    /// <summary>
    /// Try to handle <paramref name="input"/> as a session-agnostic meta command. The factory and
    /// model map are only needed by /background; when omitted they default to the app-wide
    /// chat-client factory and the configured agent models, so swarm callers can pass nothing.
    /// The optional tool snapshot is metadata for the caller's actual scope, never a global fallback.
    /// </summary>
    public static async Task<Result> TryHandleAsync(
        string? input,
        System.Func<string, IChatClient>? chatClientFactory = null,
        Dictionary<string, string>? agentModels = null,
        CancellationToken ct = default,
        ToolCatalog.Snapshot? tools = null)
    {
        var line = (input ?? string.Empty).Trim();
        if (line.Length == 0 || line[0] != '/') return Result.NotHandled;

        if (ContextPruner.TryParse(line, out _, out var pruneError))
        {
            MuxConsole.WriteMuted(pruneError ?? "/prune needs an idle lead session after its first turn. Delegated sessions and /swarm or /pswarm coordinator contexts are unchanged.");
            return Result.Handled;
        }

        if (ToolCatalog.TryQuery(line, out var query))
        {
            MuxConsole.WriteToolsCatalog(query, tools ?? new ToolCatalog.Snapshot("Current session", Array.Empty<ToolCatalog.Entry>(), false));
            return Result.Handled;
        }
        string cmd = line.Split(' ', 2)[0].ToLowerInvariant();
        if (Extensions.ExtensionCommands.Match(line) is not null)
        {
            var outcome = await Extensions.ExtensionCommands.RunAsync(line, ct);
            if (outcome.Prompt is null) return Result.Handled;
            _pendingPrompt = outcome.Prompt;
            return Result.Prompt;
        }
        switch (cmd)
        {
            case "/background":
            case "/bg":
                await DetachedRunner.RunCommand(
                    line,
                    chatClientFactory ?? (m => App.CreateChatClient(m)),
                    agentModels ?? Common.LoadAgentModels(),
                    ct);
                return Result.Handled;

            case "/clear":
                // Session-agnostic: clear the screen in place (history stays in Ctrl+G); never ends the session.
                if (MuxConsole.IsTui) MuxConsole.TuiClearScreen();
                else if (!MuxConsole.StdioMode) Console.Clear();
                return Result.Handled;

            case "/daemon":
            case "/da":
                MuxSwarm.State.DaemonCommand.Run(line);
                // Re-present the frame so the committed status panel paints before the next input
                // line (no follow-up prompt does it, unlike /setmodel). No-op outside the TUI.
                MuxConsole.TuiForceRedraw();
                return Result.Handled;

            case "/kanban":
                KanbanCommand.Run(line);
                return Result.Handled;

            case "/logs":
                LogsCommand.Run();
                return Result.Handled;

            case "/share":
            case "/join":
                await Share.ShareCommand.RunAsync(line);
                return Result.Handled;

            case "/workflows":
                // Live workflow-run viewer + saved/delete. Session-agnostic: the run registry
                // and the TUI modal are process-level state, so it works identically at the
                // menu, on turn one, and inside a live session.
                CliCmdUtils.HandleWorkflowsCommand(
                    line.Length > "/workflows".Length ? line.Substring("/workflows".Length).Trim() : "");
                return Result.Handled;

            case "/speech":
            case "/voice":   // renamed to /speech dictate; SpeechCommand maps it with a hint
                Speech.SpeechCommand.Run(line);
                return Result.Handled;

            case "/layout":
                CliCmdUtils.HandleLayout(line);
                return Result.Handled;

            case "/tiles":
                Tui.TileCommand.Run(line);
                return Result.Handled;

            case "/apps":
                Extensions.AppsCommand.RunAsync(line).GetAwaiter().GetResult();
                return Result.Handled;

            case "/puppet":
                MuxConsole.WriteInfo(Puppet.PuppetCommand.Run(line, App.Config));
                return Result.Handled;

            case "/extensions":
                // Panel + subcommands; works at any prompt. Drafting with the agent returns a prompt.
                if (CliCmdUtils.HandleExtensions(line, inSession: true) is not { } draft) return Result.Handled;
                _pendingPrompt = draft;
                return Result.Prompt;

            case "/unhide":
            {
                var arg = line.Length > cmd.Length ? line.Substring(cmd.Length).Trim() : "";
                var hiddenLanes = MuxConsole.HiddenSubAgentLanes();
                if (arg.Length == 0)
                {
                    MuxConsole.WriteMuted(hiddenLanes.Count == 0
                        ? "No hidden sub-agents."
                        : "Usage: /unhide <agent>. Hidden: " + string.Join(", ", hiddenLanes));
                    return Result.Handled;
                }
                var shown = MuxConsole.UnhideSubAgentLane(arg);
                MuxConsole.WriteMuted(shown is not null
                    ? $"Unhid '{shown}'."
                    : $"No hidden sub-agent matching '{arg}'.");
                return Result.Handled;
            }
        }

        if (Tui.TuiCommands.IsAvailableInRepl(cmd))
        {
            // Slash-anywhere: a REPL-only command typed inside a live session does not work here.
            // Offer to end the session and run it at the top-level menu (the App menu consumes
            // SingleAgentOrchestrator.PendingReplCommand). Declining is a no-op (never sent to the
            // agent as text), so the user is not surprised by the slash text becoming a goal.
            if (ConfirmEndSession(cmd))
            {
                SingleAgentOrchestrator.PendingReplCommand = line;
                return Result.QuitToMenu;
            }
            return Result.Handled;
        }

        return Result.NotHandled;
    }

    /// <summary>
    /// Ask before ending a live session to run main-menu-only command <paramref name="cmd"/> there.
    /// <c>/resume</c> skips the question unless <c>console.confirmResume</c> is true: switching
    /// sessions is the whole point of typing it, and the current session is saved every turn.
    /// A session that is not saved (<paramref name="persisted"/> false, e.g. <c>/stateless</c>) always
    /// asks, because ending it loses the conversation.
    /// </summary>
    internal static bool ConfirmEndSession(string cmd, bool persisted = true) =>
        (persisted && cmd.Equals("/resume", StringComparison.OrdinalIgnoreCase) && !(App.Config?.Console.ConfirmResume ?? false))
        || MuxConsole.Confirm($"'{cmd}' only runs at the main menu. End this session and run it there?", false);
}
