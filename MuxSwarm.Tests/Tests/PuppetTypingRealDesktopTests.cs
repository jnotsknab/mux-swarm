using System.Diagnostics;
using System.Runtime.Versioning;
using MuxSwarm.Engine.Puppet;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Opt-in check on a real desktop (set MUX_PUPPET_DESKTOP=1; otherwise passes without doing anything): opens its own
/// Notepad on a new temp file, types through the real Puppet host, saves, and compares the saved text exactly. Sends real
/// keystrokes, but stops as soon as a different window comes to the front.
/// </summary>
public sealed class PuppetTypingRealDesktopTests
{
    private static bool Enabled => Environment.GetEnvironmentVariable("MUX_PUPPET_DESKTOP") == "1";

    [Fact]
    [SupportedOSPlatform("windows")]
    public void RealNotepad_TypedTextAndPasteArriveExactly()
    {
        if (!OperatingSystem.IsWindows() || !Enabled) return;
        var token = "puppettype-" + Guid.NewGuid().ToString("N")[..8];
        var file = Path.Combine(Path.GetTempPath(), token + ".txt");
        File.WriteAllText(file, "");
        var text = "Puppet end-to-end test: typing works. hello world 123\nabc 123 456, line two. !@#$%^&*()_+-=[]{};':\",./<>?`~ caf\u00e9 \u65e5\u672c \U0001F600 end";
        Process.Start(new ProcessStartInfo("notepad.exe", "\"" + file + "\"") { UseShellExecute = true });
        try
        {
            using var host = new WindowsPuppetHost("ctrl+alt+end", installHooks: false);
            var hwnd = IntPtr.Zero;
            for (int i = 0; i < 40 && hwnd == IntPtr.Zero; i++) { Thread.Sleep(250); hwnd = Find(token); }
            Assert.NotEqual(IntPtr.Zero, hwnd);
            SetForegroundWindow(hwnd);
            Thread.Sleep(800);
            Assert.Equal(hwnd, Win32.GetForegroundWindow());

            void Do(PuppetAction a) => host.Perform(a, 0, 0, 0, 0);
            Do(new PuppetAction(PuppetActionKind.Type) { Text = text });
            Do(new PuppetAction(PuppetActionKind.Keypress) { Keys = "ctrl+s" });
            Thread.Sleep(900);
            Assert.Equal(text, File.ReadAllText(file).Replace("\r\n", "\n"));

            // The E2E run's paste case: back-to-back key actions (end, enter, ctrl+v) pasted a literal "v".
            Do(new PuppetAction(PuppetActionKind.Keypress) { Keys = "ctrl+a" });
            Do(new PuppetAction(PuppetActionKind.Type) { Text = "Q" });
            Do(new PuppetAction(PuppetActionKind.Keypress) { Keys = "ctrl+a" });
            Do(new PuppetAction(PuppetActionKind.Keypress) { Keys = "ctrl+c" });
            Do(new PuppetAction(PuppetActionKind.Keypress) { Keys = "ctrl+end" });
            for (int i = 0; i < 5; i++)
            {
                Do(new PuppetAction(PuppetActionKind.Keypress) { Keys = "ctrl+end" });
                Do(new PuppetAction(PuppetActionKind.Keypress) { Keys = "enter" });
                Do(new PuppetAction(PuppetActionKind.Keypress) { Keys = "ctrl+v" });
            }
            Do(new PuppetAction(PuppetActionKind.Keypress) { Keys = "ctrl+s" });
            Thread.Sleep(900);
            Assert.Equal("Q\nQ\nQ\nQ\nQ\nQ", File.ReadAllText(file).Replace("\r\n", "\n"));
            if (Win32.GetForegroundWindow() == hwnd) Do(new PuppetAction(PuppetActionKind.Keypress) { Keys = "ctrl+w" });
        }
        finally
        {
            Thread.Sleep(500);
            try { File.Delete(file); } catch { }
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);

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
