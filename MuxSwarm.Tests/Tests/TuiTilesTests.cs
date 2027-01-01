using System.Text.Json;
using MuxSwarm.Engine.Extensions;
using MuxSwarm.Engine.Tui;

namespace MuxSwarm.Tests.Tests;

[Collection("ConsoleState")]
public class TuiTilesTests : IDisposable
{
    private sealed class Terminal : ITuiTerminal
    {
        public int Width { get; set; } = 120;
        public int Height { get; set; } = 36;
        public void Write(string text) { }
        public void Flush() { }
    }

    private readonly Func<string?> _surface = ExtensionPanels.Surface;
    public TuiTilesTests() => ExtensionPanels.Surface = () => null;
    public void Dispose()
    {
        ExtensionPanels.CloseAll("demo");
        ExtensionPanels.Surface = _surface;
    }

    private static TuiDriver Driver()
    {
        var driver = new TuiDriver(new Terminal(), frameEngine: true);
        driver.BeginStream();
        driver.StreamChunk("hello from the agent\nsecond line\n");
        driver.EndStream();
        return driver;
    }

    private static string Screen(TuiDriver d) => string.Join("\n", d.ComposeFrameRows().Select(TuiMarkup.StripAnsi));

    private static void Open(string id, string view, string placement) =>
        Assert.Null(ExtensionPanels.Open("demo", id, id, JsonDocument.Parse(view).RootElement, placement));

    [Fact]
    public void ClosingTheLastTile_RestoresTheNormalScreen()
    {
        var d = Driver();
        var before = d.ComposeFrameRows();
        Assert.Null(d.TileCommand(["open", "log"]));
        Assert.True(d.TilesActive);
        var tiled = Screen(d);
        Assert.Contains("conversation", tiled);
        Assert.Contains("hello from the agent", tiled);
        Assert.Contains("This session", tiled);
        Assert.Null(d.TileCommand(["close", "log"]));
        Assert.False(d.TilesActive);
        Assert.Equal(before, d.ComposeFrameRows());
    }

    [Fact]
    public void DockedPanel_BecomesATileWithTheFirstOne_AndReturns()
    {
        Open("side", """{"type":"text","text":"docked body"}""", "side");
        var d = Driver();
        var before = d.ComposeFrameRows();
        d.TileCommand(["open", "log"]);
        Assert.Contains("demo/side", Tiling.PanelsOf(d.Tiles!.Ws[0]));
        Assert.Contains("docked body", Screen(d));
        d.TileCommand(["close", "log"]);
        Assert.Equal(before, d.ComposeFrameRows());
    }

    [Fact]
    public void SessionsOpenInTheLeftDock_WhichIsClosedByDefault()
    {
        var d = Driver();
        Assert.Null(d.Tiles);
        d.TileCommand(["open", "sessions"]);
        Assert.True(d.Tiles!.Docks.Left.Open);
        Assert.Equal("sessions", d.Tiles.Docks.Left.Active);
        d.TileCommand(["sessions"]);
        Assert.False(d.TilesActive);
    }

    [Fact]
    public void MoveResizeFloatMaxArrangeWorkspace_AllKeepTheScreenInBounds()
    {
        var d = Driver();
        d.TileCommand(["open", "log"]);
        foreach (var command in new[]
        {
            "move log left", "resize log right 3", "float log", "move log right 2", "float log", "max log", "max log",
            "arrange grid", "workspace send 2 log", "workspace 1", "workspace 2", "dock log bottom", "resize log up 2", "workspace 1",
        })
        {
            Assert.Null(d.TileCommand(command.Split(' ')));
            var rows = d.ComposeFrameRows();
            Assert.Equal(36, rows.Count);
            Assert.All(rows, r => Assert.DoesNotContain("\n", r));
        }
    }

    [Fact]
    public void SaveAndLoad_RoundTrip_AndBadNamesAreRefused()
    {
        var d = Driver();
        d.TileCommand(["open", "log"]);
        Assert.StartsWith("Usage", d.TileCommand(["save", "..\\x"]));
        string name = "test-" + Guid.NewGuid().ToString("N")[..8];
        var file = Path.Combine(TuiDriver.TileLayoutsDirectory, name + ".json");
        try
        {
            Assert.StartsWith("Saved", d.TileCommand(["save", name]));
            d.TileCommand(["reset"]);
            Assert.False(d.TilesActive);
            d.TileCommand(["load", name]);
            Assert.True(d.TilesActive);
            File.WriteAllText(file, """{"ws":[{"root":{"split":"row"}},{},{},{}]}""");
            Assert.Contains("not a tile layout", d.TileCommand(["load", name]));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Keys_DoNothingUntilTilesAreOpen_ThenF6CyclesAndEscReturns()
    {
        var d = Driver();
        var f6 = new ConsoleKeyInfo('\0', ConsoleKey.F6, false, false, false);
        Assert.False(d.HandleTileKey(f6));
        d.TileCommand(["open", "log"]);
        d.ComposeFrameRows();
        Assert.True(d.HandleTileKey(f6));
        Assert.Equal("log", d.TileKeys);
        Assert.True(d.HandleTileKey(new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, false, false, false)));
        Assert.Null(d.TileKeys);
    }

    [Fact]
    public void TileActions_HaveNoDefaultKeys()
    {
        var tiles = KeyBinds.Defaults.Where(b => b.Action.StartsWith("tiles.")).ToList();
        Assert.Equal(20, tiles.Count);
        Assert.All(tiles, b => Assert.Empty(b.Combination));
    }

    private const string Board = """
        {"type":"box","children":[
          {"type":"list","key":"todo","items":[{"value":"1","label":"buy milk","detail":"today"},{"value":"2","label":"ship it"}]},
          {"type":"box","dir":"row","gap":1,"children":[
            {"type":"button","key":"left","label":"Column left","hotkey":"h"},{"type":"button","key":"right","label":"Column right","hotkey":"l"},
            {"type":"button","key":"up","label":"Up","hotkey":"k"},{"type":"button","key":"down","label":"Down","hotkey":"j"},
            {"type":"button","key":"delete","label":"Delete","hotkey":"d"}]}]}
        """;

    private static (string[] Plain, string[] Ansi, List<(int Row, int Col, int Width, int Payload)> Hits) Body(ExtensionPanelView view, int width)
    {
        var hits = new List<(int Row, int Col, int Width, int Payload)>();
        var ansi = view.RenderBody(width, 20, hits).Select(TuiMarkup.ToAnsi).ToArray();
        return ([.. ansi.Select(TuiMarkup.StripAnsi)], ansi, hits);
    }

    [Fact]
    public void TheChosenRow_IsInverseOverItsWidth_OnlyWhereTheKeysAre()
    {
        Open("el", Board, "screen");
        var view = new ExtensionPanelView(ExtensionPanels.Get("demo", "el")!);
        var (plain, ansi, _) = Body(view, 40);
        Assert.Contains("\u001b[7m", ansi[0]);
        Assert.DoesNotContain("\u001b[7m", ansi[1]);
        Assert.Equal(" \u203a buy milk  today".PadRight(39), plain[0]);
        view.Handle(new ConsoleKeyInfo('\0', ConsoleKey.DownArrow, false, false, false), 5);
        Assert.Contains("\u001b[7m", Body(view, 40).Ansi[1]);
        view.ShowFocus = false;
        Assert.DoesNotContain(Body(view, 40).Ansi, r => r.Contains("\u001b[7m"));
    }

    [Theory]
    [InlineData(100, " [ h: Column left ] [ l: Column right ] [ k: Up ] [ j: Down ] [ d: Delete ]")]
    [InlineData(66, " [h: Column left] [l: Column right] [k: Up] [j: Down] [d: Delete]")]
    [InlineData(56, " [h: Column left] [l: Column rig\u2026] [k: Up] [j: Down] +d")]
    [InlineData(30, " [h: Column left] +l k j d")]
    [InlineData(12, " +h l k j d")]
    public void ButtonRow_ShortensNamesReadably_ThenNamesTheKeys(int width, string expected)
    {
        Open("el", Board, "screen");
        var view = new ExtensionPanelView(ExtensionPanels.Get("demo", "el")!);
        var (plain, _, hits) = Body(view, width);
        Assert.Equal(expected, plain[2].TrimEnd());
        Assert.True(TuiMarkup.Width(plain[2].TrimEnd()) < width);
        // Every button can be clicked, also one of which only the key is shown.
        var pressed = hits.Where(h => h.Row == 2).Select(h => view.Click(ExtensionPanelView.DecodeHit(h.Payload).Index).Key);
        Assert.Equal(["left", "right", "up", "down", "delete"], pressed);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(30)]
    [InlineData(56)]
    public void TheFocusedButton_IsAlwaysThere(int width)
    {
        Open("el", Board, "screen");
        var view = new ExtensionPanelView(ExtensionPanels.Get("demo", "el")!);
        for (int i = 0; i < 5; i++) view.Handle(new ConsoleKeyInfo('\t', ConsoleKey.Tab, false, false, false), 5);
        Assert.Equal("delete", view.FocusedKey);
        Assert.Contains("[d: Delete]", Body(view, width).Plain[2]);
    }

    [Fact]
    public void ASingleNarrowButton_KeepsItsKey()
    {
        Open("el", """{"type":"button","key":"b","label":"Create card","hotkey":"h"}""", "screen");
        var view = new ExtensionPanelView(ExtensionPanels.Get("demo", "el")!);
        Assert.Equal(" [h: Create\u2026]", Body(view, 14).Plain[0]);
        Assert.Equal(" [h]", Body(view, 8).Plain[0]);
    }

    [Fact]
    public void NewElements_Draw_AndControlSequencesAreRemoved()
    {
        Open("el", """
            {"type":"box","children":[
              {"type":"table","columns":["name","n"],"rows":[["alpha",1],["beta\u001b[2J",22]]},
              {"type":"spark","values":[1,5,3,9],"label":"load"},
              {"type":"canvas","key":"c","rows":[[{"t":"red\u001b]0;x\u0007cell","fg":"#ff0000","bg":"accent"}],"plain\u001b[31m row"]}]}
            """, "screen");
        var view = new ExtensionPanelView(ExtensionPanels.Get("demo", "el")!);
        var hits = new List<(int Row, int Col, int Width, int Payload)>();
        var text = string.Join("\n", view.RenderBody(60, 20, hits).Select(r => TuiMarkup.StripAnsi(TuiMarkup.ToAnsi(r))));
        Assert.Contains("alpha", text);
        Assert.Contains("beta", text);
        Assert.Contains("redcell", text);
        Assert.Contains("plain row", text);
        Assert.Contains('\u2588', text);
        Assert.DoesNotContain('\u001b', text);
        Assert.DoesNotContain("2J", text);

        var (index, row) = ExtensionPanelView.DecodeHit(hits[^1].Payload);
        var click = view.Click(index, row, 3);
        Assert.Equal(("c", "click", "3,1"), (click.Key, click.Type, click.Value));
        var key = view.Handle(new ConsoleKeyInfo('x', ConsoleKey.X, false, false, false), 5);
        Assert.Equal(("c", "key", "x"), (key.Key, key.Type, key.Value));
        Assert.Equal("Up", view.Handle(new ConsoleKeyInfo('\0', ConsoleKey.UpArrow, false, false, false), 5).Value);
        Assert.True(view.Handle(new ConsoleKeyInfo('\u001b', ConsoleKey.Escape, false, false, false), 5).Close);
    }

    [Theory]
    [InlineData("""{"type":"canvas","key":"c","rows":[[{"t":"a","fg":"red]x"}]]}""")]
    [InlineData("""{"type":"table","rows":["x"]}""")]
    [InlineData("""{"type":"spark","values":["a"]}""")]
    public void BadElements_AreRefused(string view) =>
        Assert.NotNull(ExtensionPanels.Parse(JsonDocument.Parse(view).RootElement, out _));

    [Fact]
    public void MouseDragOnATileBorder_Resizes_AndCloseButtonCloses()
    {
        var d = Driver();
        d.SetMouseTrackingPreset("buttons");
        d.TileCommand(["open", "log"]);
        d.ComposeFrameRows();
        double before = d.Tiles!.Ws[0].Root!.Sizes![0];
        var map = d.FrameHitMap!;
        // the log tile is on the right: its left border is the split boundary
        int col = Enumerable.Range(2, 118).First(c => map.TryHit(5, c, out var h, out _, out _) && h.Tag == "log" && h.Payload == 2);
        void Mouse(int button, int c, int r, bool release) =>
            d.RouteMouse(ConsoleInputPump.InputEvent.OfMouse(button, c, r, release));
        Mouse(0, col, 5, false);
        Mouse(32, col + 10, 5, false);
        Mouse(0, col + 10, 5, true);
        Assert.True(d.Tiles.Ws[0].Root!.Sizes![0] > before);
        d.ComposeFrameRows();
        int close = Enumerable.Range(2, 118).Last(c => d.FrameHitMap!.TryHit(1, c, out var h, out _, out _) && h.Tag == "log" && h.Payload == 7);
        Mouse(0, close, 1, false);
        Mouse(0, close, 1, true);
        Assert.False(d.TilesActive);
    }
}
