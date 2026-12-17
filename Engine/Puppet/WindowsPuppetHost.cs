using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MuxSwarm.Engine.Puppet;

/// <summary>
/// Puppet on Windows: monitors via EnumDisplayMonitors, capture with GDI (StretchBlt of the screen into a frame-sized
/// bitmap, read back as BGRA),
/// input with SendInput, process under a point via WindowFromPoint, the stop hotkey via RegisterHotKey, physical input
/// via low-level hooks (injected events are ignored, so Puppet never pauses itself), and a click-through border window
/// on each controlled monitor. All Win32 calls run on one message-loop thread owned by this host.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsPuppetHost : IPuppetHost, IPuppetUiTree
{
    /// <summary>Sends the INPUT batch; tests replace it to record instead of moving the real cursor.</summary>
    internal Func<Win32.INPUT[], uint> SendInputFn = batch =>
        Win32.SendInput((uint)batch.Length, batch, Marshal.SizeOf<Win32.INPUT>());

    private readonly Thread _loop;
    private readonly ManualResetEventSlim _ready = new();
    private uint _loopThreadId;
    private readonly string _hotkey;
    private readonly bool _hooks;
    private long _lastUserInputTick = Environment.TickCount64 - 1_000_000;
    private IntPtr _kbHook, _mouseHook;
    private Win32.HookProc? _kbProc, _mouseProc;     // kept alive: the OS holds raw pointers to them
    private readonly List<IntPtr> _borders = [];
    private readonly HashSet<int> _muxPids;
    private string? _startError;

    /// <param name="hotkey">Global stop hotkey, e.g. <c>ctrl+alt+end</c>.</param>
    /// <param name="installHooks">False in tests: no global hooks, hotkey or border windows.</param>
    public WindowsPuppetHost(string hotkey, bool installHooks = true)
    {
        _hotkey = hotkey;
        _hooks = installHooks;
        _muxPids = MuxProcessTree();
        _loop = new Thread(Loop) { IsBackground = true, Name = "mux-puppet-win32" };
        _loop.SetApartmentState(ApartmentState.STA);
        _loop.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
        if (_startError != null) throw new InvalidOperationException(_startError);
        StartTreeThread();
    }

    public event Action? StopRequested;

    // ------------------------------------------------------------------ screen

    public IReadOnlyList<ScreenRect> Monitors
    {
        get
        {
            using var _ = PhysicalPixels.Enter();
            var list = new List<(ScreenRect R, bool Primary)>();
            Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref Win32.RECT _, IntPtr _) =>
            {
                var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
                if (Win32.GetMonitorInfo(h, ref mi))
                    list.Add((new ScreenRect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right - mi.rcMonitor.Left,
                        mi.rcMonitor.Bottom - mi.rcMonitor.Top), (mi.dwFlags & 1) != 0));
                return true;
            }, IntPtr.Zero);
            return list.OrderByDescending(m => m.Primary).Select(m => m.R).ToList();
        }
    }

    public PuppetPixels Capture(PuppetFrame frame)
    {
        using var _ = PhysicalPixels.Enter();
        return new(CaptureBgra(frame), frame.FrameWidth, frame.FrameHeight);
    }

    /// <summary>The area of <paramref name="frame"/> scaled to the frame size, as top-down 32-bit BGRA rows.</summary>
    internal static byte[] CaptureBgra(PuppetFrame frame)
    {
        int w = frame.FrameWidth, h = frame.FrameHeight;
        IntPtr screen = Win32.GetDC(IntPtr.Zero);
        IntPtr mem = Win32.CreateCompatibleDC(screen);
        IntPtr bmp = Win32.CreateCompatibleBitmap(screen, w, h);
        IntPtr old = Win32.SelectObject(mem, bmp);
        try
        {
            Win32.SetStretchBltMode(mem, Win32.HALFTONE);
            Win32.SetBrushOrgEx(mem, 0, 0, IntPtr.Zero);
            if (!Win32.StretchBlt(mem, 0, 0, w, h, screen, frame.Left, frame.Top, frame.Width, frame.Height, Win32.SRCCOPY | Win32.CAPTUREBLT))
                throw new InvalidOperationException("screen capture failed (the desktop may be locked)");
            var bi = new Win32.BITMAPINFOHEADER { biSize = Marshal.SizeOf<Win32.BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            var px = new byte[w * h * 4];
            Win32.SelectObject(mem, old);
            if (Win32.GetDIBits(mem, bmp, 0, (uint)h, px, ref bi, 0) == 0) throw new InvalidOperationException("reading the captured pixels failed");
            return px;
        }
        finally
        {
            Win32.DeleteObject(bmp);
            Win32.DeleteDC(mem);
            Win32.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    // ------------------------------------------------------------------ input

    public void Perform(PuppetAction a, int sx, int sy, int sx2, int sy2)
    {
        using var _ = PhysicalPixels.Enter();
        var batch = BuildInput(a, sx, sy, sx2, sy2, VirtualScreen());
        if (batch.Length == 0) return;
        uint sent = SendInputFn(batch);
        if (sent != batch.Length) throw new InvalidOperationException($"Windows accepted {sent} of {batch.Length} input events (another app may be blocking input)");
    }

    /// <summary>The INPUT events for one action (pure: no side effects). Mouse uses absolute virtual-desk coordinates.</summary>
    internal static Win32.INPUT[] BuildInput(PuppetAction a, int sx, int sy, int sx2, int sy2, ScreenRect virt)
    {
        var list = new List<Win32.INPUT>();
        switch (a.Kind)
        {
            case PuppetActionKind.Move: list.Add(Move(sx, sy, virt)); break;
            case PuppetActionKind.Click: list.Add(Move(sx, sy, virt)); list.AddRange(Button(Win32.MOUSEEVENTF_LEFTDOWN, Win32.MOUSEEVENTF_LEFTUP)); break;
            case PuppetActionKind.DoubleClick:
                list.Add(Move(sx, sy, virt));
                list.AddRange(Button(Win32.MOUSEEVENTF_LEFTDOWN, Win32.MOUSEEVENTF_LEFTUP));
                list.AddRange(Button(Win32.MOUSEEVENTF_LEFTDOWN, Win32.MOUSEEVENTF_LEFTUP));
                break;
            case PuppetActionKind.RightClick: list.Add(Move(sx, sy, virt)); list.AddRange(Button(Win32.MOUSEEVENTF_RIGHTDOWN, Win32.MOUSEEVENTF_RIGHTUP)); break;
            case PuppetActionKind.Scroll:
                list.Add(Move(sx, sy, virt));
                list.Add(Mouse(0, 0, Win32.MOUSEEVENTF_WHEEL, unchecked((uint)(-a.Amount * 120))));
                break;
            case PuppetActionKind.Drag:
                list.Add(Move(sx, sy, virt));
                list.Add(Mouse(0, 0, Win32.MOUSEEVENTF_LEFTDOWN, 0));
                list.Add(Move(sx2, sy2, virt));
                list.Add(Mouse(0, 0, Win32.MOUSEEVENTF_LEFTUP, 0));
                break;
            case PuppetActionKind.Type:
                foreach (char c in (a.Text ?? "").Replace("\r\n", "\n"))
                {
                    if (c == '\n') { list.AddRange(Vk(Win32.VK_RETURN)); continue; }
                    list.Add(Key(0, c, Win32.KEYEVENTF_UNICODE));
                    list.Add(Key(0, c, Win32.KEYEVENTF_UNICODE | Win32.KEYEVENTF_KEYUP));
                }
                break;
            case PuppetActionKind.Keypress:
                var (mods, main) = ParseCombo(a.Keys ?? "");
                foreach (var m in mods) list.Add(Key(m, 0, 0));
                list.Add(Key(main, 0, ExtendedFlag(main)));
                list.Add(Key(main, 0, ExtendedFlag(main) | Win32.KEYEVENTF_KEYUP));
                foreach (var m in Enumerable.Reverse(mods)) list.Add(Key(m, 0, Win32.KEYEVENTF_KEYUP));
                break;
        }
        return [.. list];
    }

    /// <summary>A combo like <c>ctrl+shift+s</c> as modifier VKs and the main VK. Throws on an unknown key name.</summary>
    internal static (ushort[] Mods, ushort Main) ParseCombo(string combo)
    {
        var parts = combo.ToLowerInvariant().Replace(" ", "").Split('+', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new ArgumentException("no key given");
        var mods = new List<ushort>();
        foreach (var p in parts[..^1])
            mods.Add(p switch
            {
                "ctrl" or "control" => Win32.VK_CONTROL,
                "alt" or "option" => Win32.VK_MENU,
                "shift" => Win32.VK_SHIFT,
                "win" or "cmd" or "meta" or "super" => Win32.VK_LWIN,
                _ => throw new ArgumentException($"'{p}' is not a modifier (ctrl, alt, shift, win)"),
            });
        return ([.. mods.Distinct()], KeyCode(parts[^1]));
    }

    private static ushort KeyCode(string k)
    {
        if (k.Length == 1 && char.IsAsciiLetterOrDigit(k[0])) return char.ToUpperInvariant(k[0]);
        if (k.Length >= 2 && k[0] == 'f' && int.TryParse(k[1..], out int f) && f is >= 1 and <= 24) return (ushort)(0x70 + f - 1);
        return k switch
        {
            "enter" or "return" => Win32.VK_RETURN, "tab" => 0x09, "esc" or "escape" => 0x1B, "space" => 0x20,
            "backspace" or "back" => 0x08, "delete" or "del" => 0x2E, "insert" or "ins" => 0x2D,
            "home" => 0x24, "end" => 0x23, "pageup" or "pgup" => 0x21, "pagedown" or "pgdn" => 0x22,
            "left" => 0x25, "up" => 0x26, "right" => 0x27, "down" => 0x28,
            "ctrl" or "control" => Win32.VK_CONTROL, "alt" => Win32.VK_MENU, "shift" => Win32.VK_SHIFT, "win" => Win32.VK_LWIN,
            "-" or "minus" => 0xBD, "=" or "plus" => 0xBB, "," or "comma" => 0xBC, "." or "period" => 0xBE,
            "/" => 0xBF, ";" => 0xBA, "'" => 0xDE, "[" => 0xDB, "]" => 0xDD, "\\" => 0xDC, "`" => 0xC0,
            _ => throw new ArgumentException($"unknown key '{k}'"),
        };
    }

    private static uint ExtendedFlag(ushort vk) =>
        vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E ? Win32.KEYEVENTF_EXTENDEDKEY : 0;

    private static Win32.INPUT Move(int sx, int sy, ScreenRect v)
    {
        // Absolute coordinates over the virtual desktop are normalized to 0..65535.
        int nx = (int)Math.Round((sx - v.Left) * 65535.0 / Math.Max(1, v.Width - 1));
        int ny = (int)Math.Round((sy - v.Top) * 65535.0 / Math.Max(1, v.Height - 1));
        return Mouse(nx, ny, Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK, 0);
    }

    private static Win32.INPUT[] Button(uint down, uint up) => [Mouse(0, 0, down, 0), Mouse(0, 0, up, 0)];

    private static Win32.INPUT[] Vk(ushort vk) => [Key(vk, 0, 0), Key(vk, 0, Win32.KEYEVENTF_KEYUP)];

    private static Win32.INPUT Mouse(int dx, int dy, uint flags, uint data) => new()
    {
        type = Win32.INPUT_MOUSE,
        U = new Win32.InputUnion { mi = new Win32.MOUSEINPUT { dx = dx, dy = dy, dwFlags = flags, mouseData = data, dwExtraInfo = Win32.PuppetTag } },
    };

    private static Win32.INPUT Key(ushort vk, int scan, uint flags) => new()
    {
        type = Win32.INPUT_KEYBOARD,
        U = new Win32.InputUnion { ki = new Win32.KEYBDINPUT { wVk = vk, wScan = (ushort)scan, dwFlags = flags, dwExtraInfo = Win32.PuppetTag } },
    };

    private static ScreenRect VirtualScreen() => new(
        Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN), Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN),
        Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN), Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN));

    // ------------------------------------------------------------------ facts for the gate

    public int ProcessAt(int sx, int sy)
    {
        using var _ = PhysicalPixels.Enter();   // the point is in physical pixels (like Monitors/Capture/Perform)
        var h = Win32.WindowFromPoint(new Win32.POINT { X = sx, Y = sy });
        return h == IntPtr.Zero ? 0 : PidOf(Win32.GetAncestor(h, Win32.GA_ROOT));
    }

    public PuppetWindow Foreground()
    {
        var h = Win32.GetForegroundWindow();
        if (h == IntPtr.Zero) return default;
        var sb = new System.Text.StringBuilder(256);
        Win32.GetWindowText(h, sb, sb.Capacity);
        return new PuppetWindow(h.ToInt64(), PidOf(h), sb.ToString());
    }

    public bool FocusIsPassword()
    {
        var gti = new Win32.GUITHREADINFO { cbSize = Marshal.SizeOf<Win32.GUITHREADINFO>() };
        if (!Win32.GetGUIThreadInfo(0, ref gti) || gti.hwndFocus == IntPtr.Zero) return false;
        long style = Win32.GetWindowLongPtr(gti.hwndFocus, Win32.GWL_STYLE).ToInt64();
        return (style & Win32.ES_PASSWORD) != 0;
    }

    public bool IsMuxProcess(int pid) => pid != 0 && _muxPids.Contains(pid);

    private readonly WindowsUiTree _tree = new();
    private readonly object _treeLock = new();

    /// <summary>
    /// UI Automation elements of the window in front, or empty on timeout. Read on a dedicated STA thread, never on the
    /// message loop: a slow cross-process UIA call must not hold up the stop hotkey or the low-level input hooks (Windows
    /// drops hooks that keep timing out, and then user input would no longer pause Puppet).
    /// </summary>
    public IReadOnlyList<PuppetElement> Elements()
    {
        var hwnd = Win32.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return [];
        lock (_treeLock)
        {
            if (_treeBusy is { IsCompleted: false }) return [];   // the last read is still stuck in UIA: skip, do not queue up
            var done = new TaskCompletionSource<IReadOnlyList<PuppetElement>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _treeBusy = done.Task;
            _treeQueue.Add(() => { try { done.TrySetResult(_tree.Read(hwnd)); } catch (Exception ex) { done.TrySetException(ex); } });
            try { return done.Task.Wait(WindowsUiTree.Budget + TimeSpan.FromMilliseconds(500)) ? done.Task.Result : []; }
            catch { return []; }
        }
    }

    private readonly System.Collections.Concurrent.BlockingCollection<Action> _treeQueue = new();
    private Task? _treeBusy;
    private Thread? _treeThread;

    /// <summary>The UIA reader thread: STA, owns the COM objects, runs reads one at a time until the host is disposed.</summary>
    private void StartTreeThread()
    {
        _treeThread = new Thread(() => { foreach (var work in _treeQueue.GetConsumingEnumerable()) work(); })
            { IsBackground = true, Name = "mux-puppet-uia" };
        _treeThread.SetApartmentState(ApartmentState.STA);
        _treeThread.Start();
    }

    /// <summary>The thread UIA reads run on (tests check it is not the hotkey/hook loop).</summary>
    internal int TreeThreadId => _treeThread?.ManagedThreadId ?? 0;

    public long MsSinceUserInput() => Environment.TickCount64 - Interlocked.Read(ref _lastUserInputTick);

    private static int PidOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return 0;
        Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        return (int)pid;
    }

    /// <summary>Mux and its ancestors (the terminal or multiplexer app it runs in), up to 10 levels. The walk stops at the
    /// desktop shell (explorer: it owns the taskbar and desktop, which must stay usable) and at a "parent" that started
    /// after its child (the real parent exited and its id was reused by an unrelated process).</summary>
    private static HashSet<int> MuxProcessTree()
    {
        var set = MuxProcessTree(Environment.ProcessId, PidOf(Win32.GetShellWindow()), Win32.ParentPid, Win32.StartTime);
        // The console window of a classic console host belongs to conhost/OpenConsole, not to Mux: add its owner.
        var con = Win32.GetConsoleWindow();
        if (con != IntPtr.Zero) set.Add(PidOf(con));
        return set;
    }

    /// <summary>The ancestor walk with its OS lookups passed in (tests use fakes).</summary>
    internal static HashSet<int> MuxProcessTree(int self, int shell, Func<int, int?> parentOf, Func<int, long?> startOf)
    {
        var set = new HashSet<int> { self };
        int pid = self;
        for (int i = 0; i < 10 && parentOf(pid) is int parent && parent > 4 && parent != shell; i++)
        {
            if (startOf(parent) is long ps && startOf(pid) is long cs && ps > cs) break;   // reused id: not our ancestor
            set.Add(parent);
            pid = parent;
        }
        return set;
    }

    // ------------------------------------------------------------------ message loop: hotkey, hooks, border

    private void Loop()
    {
        try
        {
            _loopThreadId = Win32.GetCurrentThreadId();
            PhysicalPixels.Enter();   // the loop thread (border windows) stays per-monitor DPI aware for its life
            if (_hooks)
            {
                var (mods, vk) = ParseCombo(_hotkey);
                uint m = Win32.MOD_NOREPEAT;
                foreach (var mod in mods) m |= mod switch { Win32.VK_CONTROL => Win32.MOD_CONTROL, Win32.VK_MENU => Win32.MOD_ALT, Win32.VK_SHIFT => Win32.MOD_SHIFT, _ => Win32.MOD_WIN };
                if (!Win32.RegisterHotKey(IntPtr.Zero, 1, m, vk))
                    throw new InvalidOperationException($"the stop hotkey {_hotkey} is taken by another app; set puppet.stopHotkey");
                _kbProc = (code, w, l) => { OnHook(code, l, keyboard: true); return Win32.CallNextHookEx(IntPtr.Zero, code, w, l); };
                _mouseProc = (code, w, l) => { OnHook(code, l, keyboard: false); return Win32.CallNextHookEx(IntPtr.Zero, code, w, l); };
                var mod0 = Win32.GetModuleHandle(null);
                _kbHook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _kbProc, mod0, 0);
                _mouseHook = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _mouseProc, mod0, 0);
            }
        }
        catch (Exception ex) { _startError = ex.Message; _ready.Set(); return; }
        _ready.Set();

        while (Win32.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == Win32.WM_HOTKEY) { try { StopRequested?.Invoke(); } catch { } continue; }
            if (msg.message == Win32.WM_APP_BORDER) { ApplyBorders(); continue; }
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessage(ref msg);
        }
        foreach (var b in _borders) Win32.DestroyWindow(b);
        _borders.Clear();
        if (_kbHook != IntPtr.Zero) Win32.UnhookWindowsHookEx(_kbHook);
        if (_mouseHook != IntPtr.Zero) Win32.UnhookWindowsHookEx(_mouseHook);
        if (_hooks) Win32.UnregisterHotKey(IntPtr.Zero, 1);
    }

    private void OnHook(int code, IntPtr l, bool keyboard)
    {
        if (code < 0) return;
        // Low-level hook structs: flags at offset 8 (keyboard) / 12 (mouse), dwExtraInfo after time.
        uint flags = (uint)Marshal.ReadInt32(l, keyboard ? 8 : 12);
        IntPtr extra = Marshal.ReadIntPtr(l, keyboard ? 16 : 20 + (IntPtr.Size == 8 ? 4 : 0));
        bool injected = (flags & (keyboard ? Win32.LLKHF_INJECTED : Win32.LLMHF_INJECTED)) != 0;
        if (injected && extra == Win32.PuppetTag) return;   // Puppet's own events never count as the user
        Interlocked.Exchange(ref _lastUserInputTick, Environment.TickCount64);
    }

    private IReadOnlyList<ScreenRect> _borderTargets = [];
    private bool _borderOn;

    public void ShowBorder(IReadOnlyList<ScreenRect> monitors, bool on)
    {
        if (!_hooks) return;
        _borderTargets = monitors;
        _borderOn = on;
        Win32.PostThreadMessage(_loopThreadId, Win32.WM_APP_BORDER, IntPtr.Zero, IntPtr.Zero);
    }

    private void ApplyBorders()
    {
        foreach (var b in _borders) Win32.DestroyWindow(b);
        _borders.Clear();
        if (!_borderOn) return;
        const int t = 4;
        foreach (var m in _borderTargets)
            foreach (var (x, y, w, h) in new[] { (m.Left, m.Top, m.Width, t), (m.Left, m.Top + m.Height - t, m.Width, t),
                                                  (m.Left, m.Top, t, m.Height), (m.Left + m.Width - t, m.Top, t, m.Height) })
            {
                var hwnd = Win32.CreateWindowEx(
                    Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_TRANSPARENT | Win32.WS_EX_LAYERED | Win32.WS_EX_NOACTIVATE,
                    "Static", "", Win32.WS_POPUP | Win32.WS_VISIBLE, x, y, w, h, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (hwnd == IntPtr.Zero) continue;
                Win32.SetLayeredWindowAttributes(hwnd, 0, 230, Win32.LWA_ALPHA);
                // Excluded from screen capture, so the model never sees (or clicks) the border itself.
                Win32.SetWindowDisplayAffinity(hwnd, Win32.WDA_EXCLUDEFROMCAPTURE);
                var brush = Win32.CreateSolidBrush(0x0000A5FF);     // BGR: orange
                Win32.SetClassLongPtr(hwnd, Win32.GCLP_HBRBACKGROUND, brush);
                Win32.InvalidateRect(hwnd, IntPtr.Zero, true);
                _borders.Add(hwnd);
            }
    }

    public void Dispose()
    {
        if (_loopThreadId != 0) Win32.PostThreadMessage(_loopThreadId, Win32.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _loop.Join(TimeSpan.FromSeconds(2));
        _ready.Dispose();
        _treeQueue.CompleteAdding();   // the UIA thread ends after its current read (background thread, never blocks exit)
    }
}

/// <summary>
/// Makes the calling thread per-monitor DPI aware for a scope, so monitor rectangles, capture and injected input all use
/// physical pixels. Without it a console process (no DPI manifest) gets scaled coordinates on 125%/150% displays while a
/// screen DC copies physical pixels: screenshots come out cropped and clicks land off target. Thread-scoped, so the rest
/// of Mux is unaffected; dispose restores the previous context.
/// </summary>
[SupportedOSPlatform("windows")]
internal readonly struct PhysicalPixels : IDisposable
{
    private readonly IntPtr _previous;
    private PhysicalPixels(IntPtr previous) => _previous = previous;

    public static PhysicalPixels Enter() => new(Win32.SetThreadDpi(Win32.PerMonitorAwareV2));

    public void Dispose() { if (_previous != IntPtr.Zero) Win32.SetThreadDpi(_previous); }
}

/// <summary>Win32 declarations used by <see cref="WindowsPuppetHost"/>.</summary>
[SupportedOSPlatform("windows")]
internal static class Win32
{
    /// <summary>Tag in dwExtraInfo of every event Puppet injects (so the hooks can tell them from the user).</summary>
    public static readonly IntPtr PuppetTag = new(0x4D555850);   // "MUXP"

    public const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    public const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004,
        MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010, MOUSEEVENTF_WHEEL = 0x0800,
        MOUSEEVENTF_VIRTUALDESK = 0x4000, MOUSEEVENTF_ABSOLUTE = 0x8000;
    public const uint KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;
    public const ushort VK_RETURN = 0x0D, VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B;
    public const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;
    public const uint WM_QUIT = 0x0012, WM_HOTKEY = 0x0312, WM_APP_BORDER = 0x8001;
    public const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
    public const uint LLKHF_INJECTED = 0x10, LLMHF_INJECTED = 0x01;
    public const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;
    public const uint GA_ROOT = 2;
    public const int GWL_STYLE = -16;
    public const long ES_PASSWORD = 0x20;
    public const uint WS_POPUP = 0x80000000, WS_VISIBLE = 0x10000000;
    public const uint WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x8000000;
    public const uint LWA_ALPHA = 0x2, WDA_EXCLUDEFROMCAPTURE = 0x11;
    public const int GCLP_HBRBACKGROUND = -10;

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [StructLayout(LayoutKind.Sequential)] public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)]
    public struct GUITHREADINFO { public int cbSize; public uint flags; public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret; public RECT rcCaret; }
    [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] public struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }   // ushort, not char: a char field makes INPUT non-blittable and the union marshals with mouse dwFlags zeroed
    [StructLayout(LayoutKind.Sequential)] public struct HARDWAREINPUT { public uint uMsg; public ushort wParamL, wParamH; }
    [StructLayout(LayoutKind.Explicit)] public struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; [FieldOffset(0)] public HARDWAREINPUT hi; }
    [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint type; public InputUnion U; }

    public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rc, IntPtr data);
    public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfo(IntPtr h, ref MONITORINFO mi);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool GetGUIThreadInfo(uint tid, ref GUITHREADINFO info);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")] public static extern IntPtr SetClassLongPtr(IntPtr h, int i, IntPtr v);
    [DllImport("kernel32.dll")] public static extern IntPtr GetConsoleWindow();
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint tid);
    [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern int GetMessage(out MSG msg, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] public static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] public static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] public static extern bool PostThreadMessage(uint tid, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);
    [DllImport("user32.dll")] public static extern bool InvalidateRect(IntPtr h, IntPtr rect, bool erase);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int max);

    public const int HALFTONE = 4;
    public const uint SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000;
    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] public static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] public static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr prev);
    [DllImport("gdi32.dll")] public static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
    [DllImport("gdi32.dll")] public static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER bi, uint usage);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32 { public int dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID; public int th32ModuleID, cntThreads, th32ParentProcessID, pcPriClassBase, dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);
    [DllImport("user32.dll")] public static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    /// <summary>DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2.</summary>
    public static readonly IntPtr PerMonitorAwareV2 = new(-4);

    /// <summary>Sets this thread's DPI awareness; returns the previous context (zero when unsupported or refused).</summary>
    public static IntPtr SetThreadDpi(IntPtr context)
    {
        try { return SetThreadDpiAwarenessContext(context); } catch (EntryPointNotFoundException) { return IntPtr.Zero; }
    }

    /// <summary>Creation time of <paramref name="pid"/> (FILETIME ticks), or null when it cannot be read.</summary>
    public static long? StartTime(int pid)
    {
        IntPtr h = OpenProcess(0x1000, false, pid);   // PROCESS_QUERY_LIMITED_INFORMATION
        if (h == IntPtr.Zero) return null;
        try { return GetProcessTimes(h, out long c, out _, out _, out _) ? c : null; }
        finally { CloseHandle(h); }
    }

    /// <summary>Parent process id of <paramref name="pid"/>, or null.</summary>
    public static int? ParentPid(int pid)
    {
        IntPtr snap = CreateToolhelp32Snapshot(0x2, 0);   // TH32CS_SNAPPROCESS
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return null;
        try
        {
            var e = new PROCESSENTRY32 { dwSize = Marshal.SizeOf<PROCESSENTRY32>() };
            for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                if (e.th32ProcessID == pid) return e.th32ParentProcessID;
            return null;
        }
        finally { CloseHandle(snap); }
    }
}
