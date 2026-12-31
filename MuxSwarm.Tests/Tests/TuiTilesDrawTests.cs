using System.Text.Json;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Extensions;
using MuxSwarm.Engine.Tui;

namespace MuxSwarm.Tests.Tests;

/// <summary>What the terminal shows after many small updates must be what a full redraw of the same state shows.</summary>
[Collection("ConsoleState")]
public class TuiTilesDrawTests : IDisposable
{
    private readonly Func<string?> _surface = ExtensionPanels.Surface;
    private readonly string _dir = Directory.CreateTempSubdirectory("tiles-draw").FullName;
    public TuiTilesDrawTests() => ExtensionPanels.Surface = () => null;
    public void Dispose()
    {
        foreach (var e in Apps) ExtensionPanels.CloseAll(e);
        ExtensionPanels.Surface = _surface;
        Directory.Delete(_dir, true);
    }

    private static readonly string[] Apps = ["alpha", "beta", "gamma", "delta", "omega"];
    private static readonly string[] Words =
    [
        "plain words in a row", "漢字かな交じり文の長い行", "ok ✅ done 🚀 go", "warn ⚠️ now ❤️ x", "👩‍💻 team 👨‍👩‍👧 🇩🇪", "e\u0301 a\u0308 combining",
        "a-very-long-token-without-any-space-that-has-to-be-cut-somewhere-in-the-middle-of-it", "[brackets] and [/] tags", "한국어 텍스트", "",
    ];

    private static string View(Random r)
    {
        string Text() => Words[r.Next(Words.Length)] + " " + r.Next(1000);
        object Leaf() => r.Next(7) switch
        {
            0 => new { type = "text", text = Text() + " " + Text(), color = "warning", bold = true },
            1 => new { type = "list", key = "l" + r.Next(1 << 30), items = Enumerable.Range(0, r.Next(1, 30)).Select(i => new { value = "" + i, label = Text() }) },
            2 => new { type = "table", columns = new[] { "name", "値" }, rows = Enumerable.Range(0, r.Next(1, 12)).Select(_ => new[] { Text(), Text() }) },
            3 => new { type = "canvas", key = "c" + r.Next(1 << 30), rows = Enumerable.Range(0, 6).Select(_ => new[] { new { t = Text(), bg = "#204060", fg = "accent" } }) },
            4 => new { type = "progress", value = r.NextDouble(), label = Text() },
            5 => new { type = "button", key = "b" + r.Next(1 << 30), label = Text() },
            _ => (object)new { type = "text", text = Text() },
        };
        return JsonSerializer.Serialize(new { type = "box", border = r.Next(2) == 0 ? "round" : "none", dir = r.Next(3) == 0 ? "row" : "col", children = Enumerable.Range(0, r.Next(1, 5)).Select(_ => Leaf()) });
    }

    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement;

    [Theory]
    [InlineData(1, false)] [InlineData(2, false)] [InlineData(3, false)] [InlineData(4, true)] [InlineData(5, true)] [InlineData(6, false)]
    public void RandomSteps_DrawWhatAFullRedrawDraws(int seed, bool sloppy)
    {
        var r = new Random(seed);
        var screen = new VtScreen(150, 44, sloppy);
        var d = new TuiDriver(screen, frameEngine: true);
        long now = 1_000_000;
        d.MouseClock = () => now;   // tiles that re-read by the clock do so between two steps only
        d.PollResize();
        var files = Enumerable.Range(0, 3).Select(i => Path.Combine(_dir, $"f{i}.txt")).ToList();
        foreach (var f in files) File.WriteAllLines(f, Enumerable.Range(0, 80).Select(i => $"{i}\t{Words[i % Words.Length]}"));
        foreach (var e in Apps) ExtensionPanels.Open(e, "main", "App " + e, Json(View(r)), r.Next(3) == 0 ? "side" : "screen");
        d.TileCommand(["open", "log"]);
        string[] sides = ["left", "right", "top", "bottom", "tab", "float"], ways = ["left", "right", "up", "down"];
        var steps = new List<string>();
        for (int step = 0; step < 220; step++)
        {
            string Side() => sides[r.Next(sides.Length)];
            string Way() => ways[r.Next(ways.Length)];
            string app = Apps[r.Next(Apps.Length)];
            string Name() => r.Next(3) switch { 0 => "log", 1 => app + "/main", _ => "chat" };
            string[]? command = null;
            now += r.Next(3) * 1500;
            string did = "";
            switch (r.Next(20))
            {
                case 0 or 1: command = ["open", app + "/main", Side()]; break;
                case 2: command = ["open", "file", files[r.Next(3)], Side()]; break;
                case 3: command = ["open", r.Next(2) == 0 ? "log" : "sessions", Side()]; break;
                case 4: command = ["close", Name()]; break;
                case 5: command = ["move", Name(), Way()]; break;
                case 6: command = ["resize", Name(), Way(), "" + r.Next(1, 6)]; break;
                case 7: command = ["float", Name()]; break;
                case 8: command = ["max", Name()]; break;
                case 9: command = ["dock", Name(), new[] { "left", "right", "bottom" }[r.Next(3)]]; break;
                case 10: command = ["arrange", new[] { "dwindle", "master", "columns", "grid" }[r.Next(4)]]; break;
                case 11: command = ["workspace", "" + (r.Next(3) == 0 ? 2 : 1)]; break;
                case 12: command = ["focus", Way()]; break;
                case 13:
                    screen.Resize(r.Next(4) == 0 ? r.Next(20, 50) : r.Next(50, 200), r.Next(4) == 0 ? r.Next(10, 16) : r.Next(16, 60));
                    did = $"resize to {screen.Width}x{screen.Height}";
                    d.PollResize();
                    break;
                case 14:
                    did = "notice";
                    MuxConsole.WriteInfo("line one\nline two \u001b[31mred\ttab " + Words[r.Next(Words.Length)]);
                    now += 2500;
                    d.PollResize();   // the idle tick shows it
                    break;
                case 15 or 16: did = "stream"; d.BeginStream(); d.StreamChunk(Words[r.Next(Words.Length)] + " " + Words[r.Next(Words.Length)] + "\nmore\n"); d.EndStream(); break;
                default:
                    did = "update " + app;
                    if (ExtensionPanels.Update(app, "main", Json(View(r))) is not null) ExtensionPanels.Open(app, "main", "App " + app, Json(View(r)));   // closed with its tile
                    d.PollResize();
                    break;
            }
            if (command is not null) { did = string.Join(' ', command); d.TileCommand(command); }
            steps.Add(did);
            var drawn = screen.Snapshot();
            d.ForceRedraw();
            var why = VtScreen.Difference(drawn, screen, Math.Max(0, screen.Height - 6));
            Assert.True(why is null, $"seed {seed}, step {step} ({screen.Width}x{screen.Height}) after: {string.Join("; ", steps.TakeLast(4))}\n{why}");
            if (d.TilesActive) AssertBorders(d, screen, $"seed {seed}, step {step} ({screen.Width}x{screen.Height}) after: {string.Join("; ", steps.TakeLast(4))}");
        }
    }

    // Every border cell that no other tile covers is there, and no tile is too small to be one.
    private static void AssertBorders(TuiDriver d, VtScreen screen, string when)
    {
        var boxes = d.TileBoxes.ToList();
        for (int i = 0; i < boxes.Count; i++)
        {
            var (panel, x, y, w, h) = boxes[i];
            void Cell(int cy, int cx, string allowed)
            {
                if (boxes.Skip(i + 1).Any(o => cx >= o.X && cx < o.X + o.W && cy >= o.Y && cy < o.Y + o.H)) return;
                Assert.True(allowed.Contains(screen[cy, cx].Text) && screen[cy, cx].Text != "", $"{when}\n{panel} {w}x{h} at {x},{y}: '{screen[cy, cx].Text}' at row {cy}, column {cx}\n{screen.Text}");
            }
            Assert.True(w >= 14 && h >= 2, $"{when}\n{panel} is {w}x{h}");
            Cell(y, x, "\u256d"); Cell(y, x + w - 1, "\u256e"); Cell(y + h - 1, x, "\u2570"); Cell(y + h - 1, x + w - 1, "\u256f");
            for (int row = y + 1; row < y + h - 1; row++) { Cell(row, x, "\u2502"); Cell(row, x + w - 1, "\u2502\u2503"); }
        }
    }
}
