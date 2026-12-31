using System.Text.Json;

namespace MuxSwarm.Engine.Extensions;

/// <summary>What <c>app_open</c> and <c>ui_layout</c> do when the user sits at the terminal: the same words, as tiles.</summary>
internal static class AppsInTerminal
{
    /// <summary>True when the terminal is the user's screen: the full-screen TUI runs and no web page is open.</summary>
    internal static bool Active => MuxConsole.TuiActive && ExtensionHub.Pages() == 0;

    /// <summary>Runs <c>/tiles</c>; tests replace it.</summary>
    internal static Func<string[], string?> Tiles = MuxConsole.TuiTileCommand;

    private static readonly string[] Own = ["chat", "conversation", "sessions", "log", "file"];

    // An agent asks for it, so an app that is not running starts by the agent's rules: a new one waits for the user where a gate is set.
    private static async Task<string?> StartAsync(string app, string side, CancellationToken ct)
    {
        if (ExtensionPanels.All().All(p => p.Extension != app))
        {
            var opened = await ExtensionGallery.OpenForAgentAsync(app, ct);
            if (!opened.Ok || opened.State != "on") return opened.Message;
        }
        return await ShowAsync(app, side, ct);
    }

    /// <summary>Put an app's terminal view next to the conversation. Returns why it cannot, else null.</summary>
    internal static async Task<string?> ShowAsync(string app, string side, CancellationToken ct)
    {
        ExtensionPanels.Panel? Open() => ExtensionPanels.All().FirstOrDefault(p => p.Extension == app);
        if (Open() is null)
        {
            // An app shows its terminal view when its first command runs.
            var command = ExtensionCommands.Entries.FirstOrDefault(c => ExtensionCommands.Match(c.Cmd) is { Immediate: true } m && m.Extension == app).Cmd;
            if (command is not null) ExtensionCommands.TryRunImmediate(command);
            for (int i = 0; i < 50 && Open() is null; i++) await Task.Delay(100, ct);
        }
        return Open() is { } panel ? Tiles(["open", $"{panel.Extension}/{panel.Id}", side]) : $"{app} has no terminal view; it shows in the web UI";
    }

    private static string? _themeBefore;

    /// <summary>The look tool at the terminal: its colour theme. Null reads.</summary>
    internal static string Look(JsonElement? changes)
    {
        var now = App.Config.Console.Theme;
        if (changes is not { ValueKind: JsonValueKind.Object } c)
            return $"The user is at the terminal; its look is a colour theme. Theme now: {now}. Themes: {string.Join(", ", Theme.Names)}";
        bool undo = c.TryGetProperty("undo", out var u) && u.ValueKind == JsonValueKind.True;
        var name = undo ? _themeBefore : c.TryGetProperty("theme", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (name is null) return undo ? "FAILED: there is no change of yours to take back" : "FAILED: at the terminal only theme can be changed here; more is possible with an extension (skill mux-guide)";
        if (Theme.Find(name) is not { } theme) return $"FAILED: no theme '{name}'. Themes: {string.Join(", ", Theme.Names)}";
        _themeBefore = undo ? null : now;
        CliCmdUtils.HandleTheme("/theme " + theme.Name);
        return $"OK: theme {theme.Name}" + (c.EnumerateObject().Any(p => p.Name is not ("theme" or "undo")) ? ". The other keys exist only in the web UI and were left out" : "");
    }

    /// <summary>Layout operations as <c>/tiles</c> commands. Returns the first refusal, else null.</summary>
    internal static async Task<string?> ApplyAsync(JsonElement ops, CancellationToken ct)
    {
        if (ops.ValueKind != JsonValueKind.Array) return "ops must be an array of { op, ... }";
        foreach (var o in ops.EnumerateArray())
        {
            string? Str(string key) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            int Number(string key) => o.TryGetProperty(key, out var v) && v.TryGetInt32(out var n) ? n : 0;
            string op = Str("op") ?? "", panel = Str("panel") ?? "", side = (Str("side") ?? Str("where") ?? "right") is var s && s == "center" ? "tab" : s;
            if (panel == "" && op is "open" or "close" or "focus" or "float" or "max" or "move" or "dock" or "send") return $"{op} needs a panel";
            if (op is "open" or "move" && Str("target") is { } target) Tiles(["focus", target]);
            var why = op switch
            {
                "open" or "move" when !Own.Contains(panel.Split(' ')[0]) => await StartAsync(panel.Split('/')[0], side, ct),
                "open" or "move" => Tiles(["open", panel, side]),
                "close" or "focus" or "float" or "max" => Tiles([op, panel]),
                "dock" when !Own.Contains(panel.Split(' ')[0]) && await StartAsync(panel.Split('/')[0], side, ct) is { } no => no,
                "dock" => Tiles(["dock", panel, side]),
                "toggleDock" => Tiles(["dock", side]),
                "arrange" => Tiles(["arrange", Str("preset") ?? ""]),
                "workspace" => Tiles(["workspace", (Number("n") + 1).ToString()]),
                "send" => Tiles(["workspace", "send", (Number("n") + 1).ToString(), panel]),
                _ => $"'{op}' works only in the web UI",
            };
            if (why is not null) return why;
        }
        return null;
    }
}
