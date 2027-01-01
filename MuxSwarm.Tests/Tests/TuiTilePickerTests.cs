using System.Text.Json;
using MuxSwarm.Engine.Extensions;
using MuxSwarm.Engine.Tui;

namespace MuxSwarm.Tests.Tests;

/// <summary>Opening apps as tiles by name, the picker, the keys while tiles are open, and completion.</summary>
[Collection("ConsoleState")]
public class TuiTilePickerTests : IDisposable
{
    private readonly Func<string?> _surface = ExtensionPanels.Surface;
    private readonly Func<string, CancellationToken, Task<string?>> _start = TileApps.Start;
    private readonly List<string> _started = [];
    private readonly VtScreen _screen = new(120, 36);
    private readonly TuiDriver _d;
    private static readonly TileApp[] Apps =
    [
        new("vault", "Notes folder", "Read and link notes. Needs Python.", "ready", TileApps.Shipped, Command: "vault"),
        new("kanban", "Kanban board", "Cards in columns", "ready", TileApps.Shipped, Command: "board"),
        new("model-studio", "3D studio", "Shape a pot", "ready", TileApps.Shipped, Command: "pot"),
        new("studio", "Slides", "A slide editor", "ready", TileApps.Shipped, Command: "slides"),
        new("shady", "Shady", "Wants to run", "not trusted", TileApps.Installed, Command: "shady"),
        new("page", "Page only", "A web panel", "on", TileApps.Installed, HasTerminalView: false),
    ];

    public TuiTilePickerTests()
    {
        ExtensionPanels.Surface = () => null;
        TileApps.Start = (name, _) => { lock (_started) _started.Add(name); return Task.FromResult(Show(name)); };
        _d = new TuiDriver(_screen, frameEngine: true);
        _d.SetTileApps(Apps);
    }

    public void Dispose()
    {
        foreach (var a in Apps) ExtensionPanels.CloseAll(a.Name);
        ExtensionPanels.Surface = _surface;
        TileApps.Start = _start;
    }

    private static string? Show(string name, string id = "view") =>
        ExtensionPanels.Open(name, id, "The " + name, JsonDocument.Parse("""{"type":"text","text":"body of NAME"}""".Replace("NAME", name)).RootElement);

    private string? Run(string line) => _d.TileCommand(line.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    private List<string> Open => _d.Tiles is { } t ? Tiling.PanelsOf(t.Ws[t.Cur]) : [];
    private void Until(Func<bool> done)
    {
        for (int i = 0; i < 200 && !done(); i++) { Thread.Sleep(10); _d.PollResize(); }
        Assert.True(done(), _screen.Text);
    }
    private static ConsoleKeyInfo Key(ConsoleKey k, char c = '\0', bool shift = false, bool ctrl = false) => new(c, k, shift, false, ctrl);
    private bool Press(ConsoleKey k, char c = '\0', bool shift = false, bool ctrl = false) { bool used = _d.HandleTileKey(Key(k, c, shift, ctrl)); _d.ForceRedraw(); return used; }

    [Theory]
    [InlineData("vault", "vault")] [InlineData("open vault", "vault")] [InlineData("vault open", "vault")] [InlineData("VAULT left", "vault")]
    [InlineData("open Notes folder right", "vault")] [InlineData("kan", "kanban")] [InlineData("board", "kanban")] [InlineData("3d studio", "model-studio")]
    [InlineData("studio", "studio")] [InlineData("open vault/view bottom", "vault")]
    public void AnAppThatIsNotRunning_StartsInItsTile(string line, string app)
    {
        Assert.Null(Run(line));
        Until(() => _screen.Text.Contains("body of " + app));
        Assert.Equal([app], _started);
        Assert.Contains(app + "/view", Open);
    }

    [Fact]
    public void WhileItStarts_TheTileSaysSo_AndAFailureSaysWhy_AndEnterTriesAgain()
    {
        var gate = new TaskCompletionSource<string?>();
        TileApps.Start = (_, _) => gate.Task;
        Run("vault");
        _d.ForceRedraw();
        Assert.Contains("Starting Notes folder", _screen.Text);
        gate.SetResult("python was not found");
        Until(() => _screen.Text.Contains("python was not found"));
        TileApps.Start = (name, _) => Task.FromResult(Show(name, "other"));   // the real id is not the guessed one
        Press(ConsoleKey.F6);
        Press(ConsoleKey.Enter, '\r');
        Until(() => _screen.Text.Contains("body of vault"));
        Assert.Equal("vault/other", _d.TileKeys);
        Assert.DoesNotContain("vault/view", Open);
    }

    [Fact]
    public void AnUntrustedExtension_IsNeverStarted_AndAPageOnlyAppNamesThePage()
    {
        Assert.Contains("/extensions", Run("shady"));
        Assert.Contains("no terminal view", Run("page"));
        Assert.Empty(_started);
        Assert.False(_d.TilesActive);
        var view = new TilePickerView(_d.TileEntries, "shady");
        Assert.Equal((false, null), view.Handle(Key(ConsoleKey.Enter, '\r'), 5));
        Assert.Contains("not trusted", view.Message);
    }

    [Fact]
    public void ATypo_SuggestsTheNearest_AndSeveralMatchesAskForAChoice()
    {
        Assert.Contains("Did you mean /tiles vault?", Run("vualt"));
        Assert.Contains("Did you mean /tiles close log?", Run("clsoe log"));
        Assert.Null(_d.TakeTilePick());
        Assert.Contains("fits several", Run("open s"));
        Assert.Equal("s", _d.TakeTilePick());
        Assert.Empty(_started);
        Run("log");
        Assert.Contains("Did you mean log?", Run("close lgo"));
    }

    [Fact]
    public void ClosingTheTile_ClosesThePanel_SoItDoesNotComeBackFullScreen()
    {
        Run("vault");
        Until(() => _screen.Text.Contains("body of vault"));
        Run("close vault");
        Assert.False(_d.TilesActive);
        Assert.Null(ExtensionPanels.Get("vault", "view"));
    }

    [Fact]
    public void ATileClosedWhileItsAppStarts_StaysClosed()
    {
        var gate = new TaskCompletionSource<string?>();
        TileApps.Start = (_, _) => gate.Task;
        Run("vault");
        Run("reset");
        Show("vault");
        gate.SetResult(null);
        Until(() => ExtensionPanels.Get("vault", "view") is null);
        Assert.False(_d.TilesActive);
    }

    [Fact]
    public void Picker_ListsEverything_FiltersAndOpensAtASide()
    {
        var view = new TilePickerView(_d.TileEntries);
        var all = string.Join("\n", view.Render(110, 60).Select(TuiMarkup.Plain));
        foreach (var text in new[] { "Conversation", "Sessions", "Log", "Included with Mux", "Notes folder", "Installed", "Shady", "not trusted", "web page only" }) Assert.Contains(text, all);
        foreach (char c in "kan") view.Handle(Key((ConsoleKey)char.ToUpperInvariant(c), c), 5);
        Assert.Equal("Kanban board", view.Selected!.Title);
        var (_, command) = view.Handle(Key(ConsoleKey.LeftArrow), 5);
        Assert.Equal(["open", "kanban/view", "left"], command);
        Assert.Null(_d.TileCommand(command!));
        Until(() => _screen.Text.Contains("body of kanban"));
        Assert.Equal("kanban/view", Open[0]);
        Assert.True(view.Handle(Key(ConsoleKey.Escape), 5).Close);
        var open = string.Join("\n", new TilePickerView(_d.TileEntries).Render(110, 60).Select(TuiMarkup.Plain));
        foreach (var text in new[] { "Open now", "The kanban", "a tile here", "Arrange the tiles", "Workspace 2", "Close all tiles" }) Assert.Contains(text, open);
    }

    [Theory] [InlineData(110, 36)] [InlineData(60, 20)] [InlineData(44, 12)] [InlineData(30, 8)]
    public void Picker_FitsTheScreen(int width, int height)
    {
        var hits = new MouseHitMap();
        var rows = new TilePickerView(_d.TileEntries).Render(width, height, hits);
        Assert.Equal(height, rows.Count);
        Assert.All(rows, r => Assert.True(TuiMarkup.MarkupWidth(r) <= width));
    }

    [Fact]
    public void Keys_ActOnlyWhileTilesAreOpen()
    {
        foreach (var k in new[] { ConsoleKey.F1, ConsoleKey.F7, ConsoleKey.F8, ConsoleKey.F9 }) Assert.False(_d.HandleTileKey(Key(k)));
        Run("log"); _d.ForceRedraw();
        Assert.Contains("F1 keys", _screen.Text);
        Assert.False(Press(ConsoleKey.G, 'g'));                 // typing still belongs to the input box
        Assert.True(Press(ConsoleKey.F1));
        Assert.Contains("keys for tiles", _screen.Text);
        Assert.True(Press(ConsoleKey.Escape));
        Assert.DoesNotContain("keys for tiles", _screen.Text);
        Assert.True(Press(ConsoleKey.F8));
        Assert.Equal("log", _d.Tiles!.Ws[0].Max);
        Press(ConsoleKey.F8);
        Assert.True(Press(ConsoleKey.F7));
        Assert.Contains("ARRANGE", _screen.Text);
        Press(ConsoleKey.LeftArrow, shift: true);
        Assert.Equal("log", Open[0]);
        double before = _d.Tiles.Ws[0].Root!.Sizes![0];
        Press(ConsoleKey.L, 'l');
        Assert.True(_d.Tiles.Ws[0].Root!.Sizes![0] > before);
        Assert.False(Press(ConsoleKey.C, '\u0003', ctrl: true));   // cancel keeps its meaning
        Assert.DoesNotContain("ARRANGE", _screen.Text);
        Press(ConsoleKey.F9);
        Assert.False(_d.TilesActive);
        Assert.False(_d.HandleTileKey(Key(ConsoleKey.F9)));
    }

    [Fact]
    public void Completion_OffersVerbsAppsSidesAndOpenTiles()
    {
        List<string> For(string line) => _d.TileCompletions(line).Select(c => c.Text).ToList();
        Assert.Contains("open", For("/tiles "));
        Assert.Contains("vault", For("/tiles "));
        Assert.Equal(["vault"], For("/tiles vau"));
        Assert.Equal(["open vault"], For("/tiles open Notes"));
        Assert.Equal(["open vault right"], For("/tiles open vault ri"));
        Assert.Equal(["vault left"], For("/tiles vault le"));
        Assert.Equal(["arrange grid"], For("/tiles arrange g"));
        Assert.Equal(["open kanban"], For("/extensions open kan"));
        Assert.Equal(["trust shady"], For("/extensions trust sha"));
        Assert.Contains("on", For("/extensions "));
        Run("log");
        Assert.Contains("close log", For("/tiles close "));
    }

    [Fact]
    public void Help_IsShort() => Assert.True(TuiDriver.TileHelp.Length <= 12 && TuiDriver.TileHelp.All(l => l.Length <= 110));

    [Fact]
    public void WrappingInAVeryNarrowTile_Ends()
    {
        foreach (int cols in new[] { 1, 2, 3, 5 })
            Assert.NotEmpty(LiveRegion.WrapMarkupLine("        \u25cf \u6f22\u5b57 a-long-word \ud83d\ude80", cols));
    }

    [Fact]
    public void SliceCells_KeepsColoursAndNeverCutsAWideCharacter()
    {
        string row = TuiMarkup.ToAnsi("[#ff0000]a\u6f22b[/]c");
        Assert.Equal("a ", TuiMarkup.StripAnsi(TuiMarkup.SliceCells(row, 0, 2)));
        Assert.Equal(" bc ", TuiMarkup.StripAnsi(TuiMarkup.SliceCells(row, 2, 4)));
        Assert.StartsWith("\u001b[38;2;255;0;0m", TuiMarkup.SliceCells(row, 1, 2));
        Assert.Equal("x  ", TuiMarkup.SliceCells("x\u001b[2J", 0, 3));
    }

    [Fact]
    public void ClosingEverything_InAnyOrder_GivesTheNormalScreenBack()
    {
        var r = new Random(5);
        for (int round = 0; round < 6; round++)
        {
            _d.ForceRedraw();
            var before = _screen.Snapshot();
            foreach (var name in new[] { "vault", "kanban", "studio", "log", "sessions" }) Run(name);
            Until(() => ExtensionPanels.All().Count == 3);
            Run("float log"); Run("dock kanban bottom");
            foreach (var name in new[] { "vault", "kanban", "studio", "log", "sessions" }.OrderBy(_ => r.Next())) Assert.Null(Run("close " + name));
            Assert.False(_d.TilesActive);
            Assert.Null(VtScreen.Difference(before, _screen, _screen.Height - 6));
        }
    }

    [Fact]
    public void AnAgent_StartsNothing_AsksNothing_AndLeavesTheKeyboard()
    {
        Assert.Contains("not running", _d.AgentTileCommand(["dock", "vault", "left"]));
        Assert.Contains("not running", _d.AgentTileCommand(["open", "vault"]));
        _d.AgentTileCommand(["open", "s"]);
        Assert.Null(_d.TakeTilePick());
        Assert.Empty(_started);
        Show("vault");
        Assert.Null(_d.AgentTileCommand(["open", "vault/view", "right"]));
        Assert.Null(_d.AgentTileCommand(["focus", "vault"]));
        Assert.Null(_d.TileKeys);                          // the user goes on typing in the input box
        Assert.Contains("vault/view", Open);
        Assert.Null(_d.AgentTileCommand(["dock", "vault", "left"]));
        Assert.Equal(["vault/view"], _d.Tiles!.Docks.Left.Tabs);
    }

    [Fact]
    public async Task AnAgentsDock_StartsTheAppByTheAgentsRules()
    {
        var (tiles, config) = (AppsInTerminal.Tiles, ExtensionHub.Config);
        var ran = new List<string>();
        try
        {
            AppsInTerminal.Tiles = a => { ran.Add(string.Join(' ', a)); return null; };
            ExtensionHub.Config = () => new MuxSwarm.Engine.AppConfig();      // extensions are off: the agent's way refuses
            Assert.NotNull(await AppsInTerminal.ApplyAsync(JsonDocument.Parse("""[{"op":"dock","panel":"vault/view","side":"left"}]""").RootElement, default));
            Assert.Empty(ran);
        }
        finally { (AppsInTerminal.Tiles, ExtensionHub.Config) = (tiles, config); }
    }
}
