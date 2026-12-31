using System.Text.Json;
using MuxSwarm.Engine.Tui;

namespace MuxSwarm.Tests.Tests;

/// <summary>The terminal layout engine must reach the recorded state of the reference engine after every step.</summary>
public class TileLayoutTests
{
    [Fact]
    public void Vectors_EveryStepMatches()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "layout-vectors.json")));
        int steps = 0;
        foreach (var run in doc.RootElement.EnumerateArray())
        {
            var s = Tiling.Empty();
            foreach (var step in run.EnumerateArray())
            {
                var a = step.GetProperty("args");
                string S(int i) => a[i].GetString()!;
                double D(int i) => a[i].GetDouble();
                s = step.GetProperty("op").GetString() switch
                {
                    "open" => Tiling.Open(s, S(0), S(1)), "close" => Tiling.Close(s, S(0)), "focus" => Tiling.Focus(s, S(0)),
                    "move" => Tiling.Move(s, S(0), S(1), S(2)), "float" => Tiling.Float(s, S(0)), "max" => Tiling.Max(s, S(0)),
                    "workspace" => Tiling.Workspace(s, (int)D(0)), "send" => Tiling.Send(s, S(0), (int)D(1)),
                    "arrange" => Tiling.Arrange(s, S(0)), "dock" => Tiling.Dock(s, S(0), S(1)), "toggleDock" => Tiling.ToggleDock(s, S(0)),
                    "dockSize" => Tiling.DockSize(s, S(0), D(1)),
                    "go" => Tiling.Go(s, Tiling.Rects(s.Ws[s.Cur].Root, new(0, 0, 160, 48)).Frames, S(0), S(1)),
                    var other => throw new InvalidOperationException(other),
                };
                var want = step.GetProperty("state").Deserialize<TileLayout>(Tiling.Json)!;
                Assert.Equal(JsonSerializer.Serialize(want, Tiling.Json), JsonSerializer.Serialize(s, Tiling.Json));
                Assert.True(Tiling.IsSound(s));
                steps++;
            }
        }
        Assert.True(steps >= 900);
    }
}
