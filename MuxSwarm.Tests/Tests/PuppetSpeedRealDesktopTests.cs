using System.Diagnostics;
using System.Runtime.Versioning;
using MuxSwarm.Engine.Puppet;
using Xunit.Abstractions;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Opt-in check on a real desktop (set MUX_PUPPET_DESKTOP=1; otherwise passes without doing anything): screenshots every
/// monitor through the real Puppet host, opens its OWN small window with a button on the monitor in view, clicks the button
/// by element id through the session (settle on) and checks the click landed (the window writes a file), then measures the
/// live-loop step cost: the old flow (after-shot + a second capture, both encoded) against the new one (one capture,
/// encoded once). Clicks only the window it opened; stops it by PID.
/// </summary>
public sealed class PuppetSpeedRealDesktopTests(ITestOutputHelper output)
{
    private static bool Enabled => Environment.GetEnvironmentVariable("MUX_PUPPET_DESKTOP") == "1";

    [Fact]
    [SupportedOSPlatform("windows")]
    public void RealDesktop_EachMonitor_ClickLands_StepCost()
    {
        if (!OperatingSystem.IsWindows() || !Enabled) return;
        var token = "puppetspeed-" + Guid.NewGuid().ToString("N")[..8];
        var flag = Path.Combine(Path.GetTempPath(), token + ".clicked");
        var log = Path.Combine(Path.GetTempPath(), token + ".jsonl");
        using var host = new WindowsPuppetHost("ctrl+alt+end", installHooks: false);
        var mons = host.Monitors;
        output.WriteLine($"monitors: {mons.Count}: " + string.Join(", ", mons));

        // 1. one screenshot per monitor, each in its own frame
        for (int i = 1; i <= mons.Count; i++)
        {
            using var pinned = new PuppetSession(host, new PuppetConfig { Monitor = i.ToString(), MaxEdge = 1280 }, new PuppetGate(0, () => [], _ => false), null);
            var shot = pinned.Capture();
            Assert.Equal(PuppetFrame.For(mons[i - 1], 1280), shot.Frame);
            output.WriteLine($"monitor {i}: {shot.View} frame {shot.Frame.FrameWidth}x{shot.Frame.FrameHeight} capture {shot.CaptureMs:F1} ms, png {shot.Image.Length / 1024} KB in {shot.EncodeMs:F1} ms");
        }

        // 2. our own window with one button; a click writes the flag file
        var ps = $"Add-Type -AssemblyName System.Windows.Forms; $f=New-Object Windows.Forms.Form; $f.Text='{token}'; " +
                 "$f.StartPosition='CenterScreen'; $f.Width=420; $f.Height=260; $f.TopMost=$true; $b=New-Object Windows.Forms.Button; " +
                 "$b.Text='Press me'; $b.Dock='Fill'; " +
                 $"$b.Add_Click({{ Set-Content -Path '{flag}' -Value 'yes'; $b.Text='Pressed' }}); $f.Controls.Add($b); [void]$f.ShowDialog()";
        var proc = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -Command \"{ps}\"") { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            var hwnd = IntPtr.Zero;
            for (int i = 0; i < 60 && hwnd == IntPtr.Zero; i++) { Thread.Sleep(250); hwnd = Find(token); }
            Assert.NotEqual(IntPtr.Zero, hwnd);
            BringToFront(host, hwnd, proc.Id);

            using var s = new PuppetSession(host, new PuppetConfig { Monitor = "auto", MaxEdge = 1280, SettleMs = 500 }, new PuppetGate(0, () => [], _ => false), log);
            for (int m = 0; m < mons.Count; m++)
            {
                // Move our window to monitor m: auto mode must follow it, and the click must land there.
                var mon = mons[m];
                SetWindowPos(hwnd, IntPtr.Zero, mon.Left + mon.Width / 2 - 300, mon.Top + mon.Height / 2 - 180, 600, 360, 0x0040);
                Thread.Sleep(500);
                BringToFront(host, hwnd, proc.Id);
                try { File.Delete(flag); } catch { }
                var (seen, elements) = s.CaptureWithElements();
                output.WriteLine($"window on monitor {m + 1}: auto view '{seen.View}' area {s.Area}");
                Assert.Equal(mon, s.Area);
                var id = elements.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Contains("Press me") || l.Contains("Pressed"))?.Split(' ')[0];
                Assert.False(id is null, "the button is not in the element list:\n" + elements);
                var r = s.ActBatch([new PuppetAction(PuppetActionKind.Click) { Element = id }]);
                output.WriteLine(r.Text().Split('\n')[0] + " | " + r.Summary.Replace("\n", " / "));
                Assert.True(r.Steps[0].Done, r.Steps[0].Message);
                for (int i = 0; i < 20 && !File.Exists(flag); i++) Thread.Sleep(100);
                Assert.True(File.Exists(flag), $"the click on monitor {m + 1} did not land on the button");
            }
            foreach (var line in File.ReadAllLines(log)) output.WriteLine("log: " + line);

            // 3. live-loop step cost (no input): old = after-shot + re-capture, both encoded; new = one capture, encoded once
            var old = new List<double>(); var now = new List<double>();
            for (int i = 0; i < 10; i++)
            {
                var t = Stopwatch.GetTimestamp();
                _ = s.Capture().Image; _ = s.Peek().Shot.Image;
                old.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                t = Stopwatch.GetTimestamp();
                _ = s.Capture().Image;
                now.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
            }
            output.WriteLine($"live step capture+encode: old median {Median(old):F1} ms, new median {Median(now):F1} ms");
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(); } catch { }
            try { File.Delete(flag); File.Delete(log); } catch { }
        }
    }

    private static double Median(List<double> v) { v.Sort(); return v[v.Count / 2]; }

    /// <summary>Activate our own window (the foreground lock refuses SetForegroundWindow from a test): click its title
    /// bar, only after checking the window under that point belongs to the process this test started.</summary>
    [SupportedOSPlatform("windows")]
    private static void BringToFront(WindowsPuppetHost host, IntPtr hwnd, int pid)
    {
        if (Win32.GetForegroundWindow() == hwnd) return;
        int x, y;
        using (PhysicalPixels.Enter()) { Assert.True(Win32.GetWindowRect(hwnd, out var r)); x = r.Left + 80; y = r.Top + 12; }
        Assert.Equal(pid, host.ProcessAt(x, y));
        host.Perform(new PuppetAction(PuppetActionKind.Click), x, y, 0, 0);
        for (int i = 0; i < 20 && Win32.GetForegroundWindow() != hwnd; i++) Thread.Sleep(100);
        Assert.Equal(hwnd, Win32.GetForegroundWindow());
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int cy, uint flags);

    private static IntPtr Find(string token)
    {
        IntPtr found = IntPtr.Zero;
        Win32.EnumWindows((h, _) =>
        {
            if (!Win32.IsWindowVisible(h)) return true;
            var sb = new System.Text.StringBuilder(512);
            Win32.GetWindowText(h, sb, sb.Capacity);
            if (sb.ToString().Contains(token, StringComparison.Ordinal)) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
