namespace MuxSwarm.Engine.Puppet;

/// <summary>What a Puppet action does.</summary>
internal enum PuppetActionKind { Click, DoubleClick, RightClick, Move, Type, Keypress, Scroll, Drag, Wait }

/// <summary>
/// One action the model asked for. Coordinates are in FRAME space (the scaled screenshot the model saw);
/// <see cref="PuppetFrame.ToScreen"/> maps them to virtual-screen pixels.
/// </summary>
internal sealed record PuppetAction(PuppetActionKind Kind)
{
    public int X { get; init; }
    public int Y { get; init; }
    public int X2 { get; init; }
    public int Y2 { get; init; }
    /// <summary>Text for <see cref="PuppetActionKind.Type"/>.</summary>
    public string? Text { get; init; }
    /// <summary>Key combo for <see cref="PuppetActionKind.Keypress"/>, e.g. <c>ctrl+s</c>, <c>enter</c>.</summary>
    public string? Keys { get; init; }
    /// <summary>Scroll notches (positive = down) or wait milliseconds.</summary>
    public int Amount { get; init; }
    /// <summary>Element id from the UI view (<c>e3</c>); when set, the point is the element's centre.</summary>
    public string? Element { get; init; }
    /// <summary>The model's stated reason (used for approval and the log).</summary>
    public string? Reason { get; init; }
    /// <summary>Role and name of the element an <see cref="Element"/> id resolved to (set by the session), e.g.
    /// <c>button "Send"</c>; null for coordinate actions.</summary>
    public string? Target { get; init; }
    /// <summary>For <see cref="PuppetActionKind.Wait"/>: <c>change</c> (until the screen changes) or <c>stable</c> (until it
    /// stops changing); null = a plain wait of <see cref="Amount"/> ms. <see cref="Amount"/> is then the timeout.</summary>
    public string? WaitFor { get; init; }
    /// <summary>For a drag: the points between start and end (frame coordinates), followed in order.</summary>
    public IReadOnlyList<(int X, int Y)>? Via { get; init; }
    /// <summary>The same points in virtual-screen pixels (set by the session just before the host performs the drag).</summary>
    public IReadOnlyList<(int X, int Y)>? ScreenVia { get; init; }
    /// <summary>Modifier keys held during a click, scroll or drag, e.g. <c>ctrl</c> or <c>ctrl+shift</c> (null = none).</summary>
    public string? Modifiers { get; init; }

    /// <summary>True for actions that need a point on screen.</summary>
    public bool HasPoint => Kind is PuppetActionKind.Click or PuppetActionKind.DoubleClick or PuppetActionKind.RightClick
        or PuppetActionKind.Move or PuppetActionKind.Scroll or PuppetActionKind.Drag;

    /// <summary>Short human description, e.g. <c>click (412,230)</c>.</summary>
    public string Describe() => (Modifiers is { Length: > 0 } m ? m + "+" : "") + DescribeAction();

    private string DescribeAction() => Kind switch
    {
        PuppetActionKind.Type => $"type \"{Clip(Text)}\"",
        PuppetActionKind.Keypress => $"keypress {Keys}",
        PuppetActionKind.Scroll => $"scroll {Amount} at ({X},{Y})",
        PuppetActionKind.Drag => $"drag ({X},{Y}) -> ({X2},{Y2})" + (Via is { Count: > 0 } v ? $" via {v.Count} point(s)" : ""),
        PuppetActionKind.Wait => WaitFor is null ? $"wait {Amount} ms" : $"wait_for {WaitFor} (up to {Amount} ms)",
        PuppetActionKind.DoubleClick => $"double_click ({X},{Y})",
        PuppetActionKind.RightClick => $"right_click ({X},{Y})",
        _ when Element is { } el => $"{Kind.ToString().ToLowerInvariant()} {el} ({X},{Y})",
        _ => $"{Kind.ToString().ToLowerInvariant()} ({X},{Y})",
    };

    private static string Clip(string? s) => s is null ? "" : s.Length <= 40 ? s : s[..40] + "...";
}

/// <summary>
/// The controlled screen area (virtual-screen pixels) and the frame size the model sees. Maps model coordinates
/// back to the screen; points outside the frame are refused, not clamped (a wrong click is worse than no click).
/// </summary>
internal sealed record PuppetFrame(int Left, int Top, int Width, int Height, int FrameWidth, int FrameHeight)
{
    /// <summary>The frame for <paramref name="area"/> scaled so its long edge is at most <paramref name="maxEdge"/>.</summary>
    public static PuppetFrame For(ScreenRect area, int maxEdge)
    {
        int edge = Math.Max(area.Width, area.Height);
        double s = maxEdge > 0 && edge > maxEdge ? (double)maxEdge / edge : 1.0;
        return new PuppetFrame(area.Left, area.Top, area.Width, area.Height,
            Math.Max(1, (int)Math.Round(area.Width * s)), Math.Max(1, (int)Math.Round(area.Height * s)));
    }

    /// <summary>True when (<paramref name="x"/>,<paramref name="y"/>) is inside the frame.</summary>
    public bool Contains(int x, int y) => x >= 0 && y >= 0 && x < FrameWidth && y < FrameHeight;

    /// <summary>Frame point -> virtual-screen point (pixel centre).</summary>
    public (int X, int Y) ToScreen(int x, int y) =>
        (Left + (int)((x + 0.5) * Width / FrameWidth), Top + (int)((y + 0.5) * Height / FrameHeight));

    /// <summary>Virtual-screen point -> frame point, or null when outside the area.</summary>
    public (int X, int Y)? ToFrame(int sx, int sy)
    {
        if (sx < Left || sy < Top || sx >= Left + Width || sy >= Top + Height) return null;
        return ((int)((long)(sx - Left) * FrameWidth / Width), (int)((long)(sy - Top) * FrameHeight / Height));
    }
}

/// <summary>A rectangle in virtual-screen pixels.</summary>
internal readonly record struct ScreenRect(int Left, int Top, int Width, int Height)
{
    public bool Contains(int x, int y) => x >= Left && y >= Top && x < Left + Width && y < Top + Height;
}
