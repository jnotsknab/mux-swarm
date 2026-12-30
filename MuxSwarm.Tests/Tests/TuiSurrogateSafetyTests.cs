using MuxSwarm.Engine.Tui;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Regression coverage for unpaired UTF-16 surrogates in the TUI width/wrap math. A streamed
/// sub-agent buffer can end mid-character when a non-BMP glyph (emoji) is split across two
/// deltas; the live-region ticker repaints that partial buffer, so every width/wrap/truncate
/// path must tolerate a lone high or low surrogate instead of throwing.
/// </summary>
public class TuiSurrogateSafetyTests
{
    private const string LoneHigh = "\uD83D";          // first half of U+1F600
    private const string LoneLow = "\uDE00";           // second half of U+1F600
    private const string Emoji = "\uD83D\uDE00";       // U+1F600, well-formed

    // Inputs are looked up by index: xUnit serializes theory string data, which would replace a
    // lone surrogate with U+FFFD and silently test the well-formed path instead.
    private static readonly string[] Broken =
    {
        LoneHigh,
        LoneLow,
        "abc" + LoneHigh,                 // split emoji: buffer ends after the high half
        LoneLow + "abc",                  // split emoji: next delta starts with the low half
        "x" + LoneHigh + "y" + LoneLow + "z",
        "**bold** " + Emoji + " tail " + LoneHigh,
    };

    public static TheoryData<int> BrokenInputs => new() { 0, 1, 2, 3, 4, 5 };

    [Theory]
    [MemberData(nameof(BrokenInputs))]
    public void TextElementWidth_And_Width_DoNotThrow(int i)
    {
        string s = Broken[i];
        Assert.True(TuiMarkup.Width(s) >= 0);
        Assert.Equal(1, TuiMarkup.TextElementWidth(LoneHigh));
        Assert.Equal(1, TuiMarkup.TextElementWidth(LoneLow));
    }

    [Theory]
    [MemberData(nameof(BrokenInputs))]
    public void WrapAndTruncate_DoNotThrow(int i)
    {
        string s = Broken[i];
        Assert.NotNull(TuiMarkup.WrapPlain(s, 4));
        Assert.NotNull(TuiMarkup.WrapMarkup(TuiMarkdown.ToMarkup(s), 4));
        Assert.NotNull(TuiMarkup.TruncatePlain(s, 3));
        Assert.NotNull(TuiMarkup.TruncateMarkup(s, 3));
    }

    [Theory]
    [MemberData(nameof(BrokenInputs))]
    public void BoundedLivePanel_Markdown_DoesNotThrow(int i)
    {
        string s = Broken[i];
        var rows = TuiComponents.BoundedLivePanel("Worker", "line one\n" + s, "#7FB3D5", 40, 4, anchorTail: true, markdown: true);
        Assert.NotEmpty(rows);
        rows = TuiComponents.BoundedLivePanel("Result", s, "#7FB3D5", 40, 4, anchorTail: false);
        Assert.NotEmpty(rows);
    }

    [Fact]
    public void WellFormedEmoji_WidthUnchanged()
    {
        Assert.Equal(2, TuiMarkup.Width(Emoji));
        Assert.Equal(3, TuiMarkup.Width("a" + Emoji));
    }
}
