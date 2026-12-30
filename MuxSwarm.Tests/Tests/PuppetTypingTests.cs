using System.Runtime.Versioning;
using MuxSwarm.Engine.Puppet;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Typing that editors using the Windows text services (Windows 11 Notepad) receive intact: one character at a time with
/// a pause, a settle pause after every keyboard action, and a long typing action that stops when the window in front
/// changes or the user takes over. Never touches the real keyboard: SendInput is a recorder, sleeps are recorded.
/// </summary>
public sealed class PuppetTypingTests
{
    private static readonly ScreenRect Virt = new(0, 0, 1920, 1080);

    [Fact]
    public void Type_IsOneStepPerCharacter_Paced_AndAnEmojiStaysInOneStep()
    {
        if (!OperatingSystem.IsWindows()) return;
        var steps = WindowsPuppetHost.BuildSteps(new PuppetAction(PuppetActionKind.Type) { Text = "a\U0001F600\nb" }, 0, 0, 0, 0, Virt);
        Assert.Equal(4, steps.Count);                                    // a, emoji, Enter, b
        Assert.Equal(4, steps[1].Events.Length);                         // both surrogate halves, down and up, together
        Assert.Equal((ushort)0xD83D, steps[1].Events[0].U.ki.wScan);
        Assert.Equal((ushort)0xDE00, steps[1].Events[2].U.ki.wScan);
        Assert.Equal(Win32.VK_RETURN, steps[2].Events[0].U.ki.wVk);
        Assert.All(steps.Take(3), st => Assert.Equal(WindowsPuppetHost.TypeCharMs, st.PauseMs));
        Assert.Equal(WindowsPuppetHost.KeySettleMs, steps[^1].PauseMs);  // the last character settles like a key press
        Assert.True(WindowsPuppetHost.TypeCharMs >= 10, "measured: under 10 ms per character Windows 11 Notepad garbles text");
        Assert.Empty(WindowsPuppetHost.BuildSteps(new PuppetAction(PuppetActionKind.Type) { Text = "" }, 0, 0, 0, 0, Virt));
    }

    [Theory]
    [InlineData("ctrl+v")]
    [InlineData("enter")]
    public void Keypress_EndsWithASettlePause(string keys)
    {
        if (!OperatingSystem.IsWindows()) return;
        var step = WindowsPuppetHost.BuildSteps(new PuppetAction(PuppetActionKind.Keypress) { Keys = keys }, 0, 0, 0, 0, Virt).Single();
        Assert.Equal(WindowsPuppetHost.KeySettleMs, step.PauseMs);
        var click = WindowsPuppetHost.BuildSteps(new PuppetAction(PuppetActionKind.Click), 5, 5, 0, 0, Virt).Single();
        Assert.Equal(0, click.PauseMs);                                  // plain mouse actions are not slowed down
        var ctrlClick = WindowsPuppetHost.BuildSteps(new PuppetAction(PuppetActionKind.Click) { Modifiers = "ctrl" }, 5, 5, 0, 0, Virt).Single();
        Assert.Equal(WindowsPuppetHost.KeySettleMs, ctrlClick.PauseMs);  // ...but a held modifier settles before the next action
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Host_TypesOneCharacterPerSendInput_WithAPauseAfterEach()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var host = new WindowsPuppetHost("ctrl+alt+end", installHooks: false);
        var sent = new List<Win32.INPUT[]>(); var slept = new List<int>();
        host.SendInputFn = b => { sent.Add(b); return (uint)b.Length; };
        host.SleepFn = slept.Add;
        host.ForegroundFn = () => new IntPtr(42);
        host.Perform(new PuppetAction(PuppetActionKind.Type) { Text = "hello" }, 0, 0, 0, 0);
        Assert.Equal(5, sent.Count);
        Assert.All(sent, b => Assert.Equal(2, b.Length));
        Assert.Equal([15, 15, 15, 15, 30], slept);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Host_TypingStops_WhenTheWindowInFrontChanges()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var host = new WindowsPuppetHost("ctrl+alt+end", installHooks: false);
        var sent = new List<Win32.INPUT[]>();
        host.SendInputFn = b => { sent.Add(b); return (uint)b.Length; };
        host.SleepFn = _ => { };
        host.ForegroundFn = () => new IntPtr(sent.Count < 3 ? 42 : 99);   // another window comes up after 3 characters
        var ex = Assert.Throws<InvalidOperationException>(() => host.Perform(new PuppetAction(PuppetActionKind.Type) { Text = "secret text" }, 0, 0, 0, 0));
        Assert.Contains("stopped after typing 3 of 11 characters: the window in front changed", ex.Message);
        Assert.Equal(3, sent.Count);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Host_TypingStops_WhenTheUserTakesOver()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var host = new WindowsPuppetHost("ctrl+alt+end", installHooks: false);
        var sent = new List<Win32.INPUT[]>();
        host.SendInputFn = b => { sent.Add(b); return (uint)b.Length; };
        host.SleepFn = _ => { if (sent.Count == 2) host.NoteUserInput(); };
        host.ForegroundFn = () => new IntPtr(42);
        var ex = Assert.Throws<InvalidOperationException>(() => host.Perform(new PuppetAction(PuppetActionKind.Type) { Text = "abcdef" }, 0, 0, 0, 0));
        Assert.Contains("the user used the mouse or keyboard", ex.Message);
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public void Elements_ReadTwiceAreListedOnce_LookalikesStay()
    {
        PuppetElement El(string name, int x) => new("", "menuitem", name, null, new ScreenRect(x, 10, 80, 20), true);
        var raw = new[] { El("Paste", 10), El("Copy", 10), El("Paste", 10), El("Paste", 200) };
        var u = PuppetUi.Unique(raw);
        Assert.Equal(3, u.Count);                                        // the exact repeat goes, the one elsewhere stays
        Assert.Equal(["Paste", "Copy", "Paste"], u.Select(e => e.Name).ToArray());
    }

    [Fact]
    public void Elements_ShowLongValues_SoTypedTextCanBeChecked()
    {
        var frame = PuppetFrame.For(new ScreenRect(0, 0, 1000, 800), 1000);
        var text = "Puppet end-to-end test: typing works. hello world 123 and then some more words";
        var e = new PuppetElement("e1", "document", "Text editor", text, new ScreenRect(10, 10, 500, 300), true);
        Assert.Contains($"= \"{text}\"", PuppetUi.List([e], frame));
        var after = PuppetUi.Diff([e with { Value = "" }], [e], frame);
        Assert.Contains($"-> \"{text}\"", after);
        var huge = new string('x', 500);
        Assert.Contains(new string('x', PuppetUi.ValueChars) + "...", PuppetUi.List([e with { Value = huge }], frame));
        Assert.Contains("= \"a b\"", PuppetUi.List([e with { Value = "a\r\nb" }], frame));
    }
}
