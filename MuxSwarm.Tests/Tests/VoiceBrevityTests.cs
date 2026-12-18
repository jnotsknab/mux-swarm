using System.Text.Json;
using MuxSwarm.Engine.Speech;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Brevity: the sectioned spoken-style prompt, <c>confirmBeforeSend</c> off by default, and agent answers handed to the
/// voice as a short structured summary (status, gist, up to three facts, more-on-screen) instead of raw text.
/// </summary>
public class VoiceBrevityTests
{
    private static JsonElement Parse(string s) => JsonDocument.Parse(s).RootElement.Clone();

    [Fact]
    public void Instructions_AreSectioned_AndSpokenStyle()
    {
        var i = LiveSpeechSession.Instructions("CodeAgent");
        foreach (var h in new[] { "# Role", "# Who you are talking to", "# Verbosity", "# Preambles", "# Tools", "# Unclear audio", "# Variety", "# About Mux" })
            Assert.Contains(h, i);
        Assert.Contains("one short sentence; two at most", i);
        Assert.Contains("Never read lists, markdown, code", i);
        Assert.Contains("PROACTIVE", i);
        Assert.Contains("CONFIRMATION FIRST", i);
        Assert.Contains("only say something was done after ask_agent returns", i);
        Assert.DoesNotContain("say only \"On it.\"", i);   // no fixed phrase repeated every time
        Assert.DoesNotContain("Ready to send", i);          // the hold is off by default
        Assert.Contains("Ready to send", LiveSpeechSession.Instructions("CodeAgent", confirmBeforeSend: true));
    }

    [Fact]
    public void ConfirmBeforeSend_IsOffByDefault_InConfigAndSession()
    {
        Assert.False(new SpeechConfig().ConfirmBeforeSend);
        Assert.False(JsonSerializer.Deserialize<MuxSwarm.Engine.AppConfig>("{}")!.Speech.ConfirmBeforeSend);
    }

    [Fact]
    public void AnswerForVoice_IsAShortSummary_NotTheRawAnswer()
    {
        var answer = "The build passed on all three platforms. Windows took 4 minutes and Linux 3.\n\n" +
                     "## Details\n\n```\ndotnet test -c Release\nPassed! 3694\n```\n\n" +
                     "- Windows: 3694 passed\n- Linux: 3677 passed\n- macOS: compile only\n- Docs: unchanged\n\n" +
                     string.Join(" ", Enumerable.Repeat("More words that only matter on screen.", 200));
        var text = LiveSpeechSession.AnswerForVoice(answer, "ok");
        Assert.True(text.Length <= LiveSpeechSession.MaxAnswerChars, $"too long: {text.Length}");
        var j = Parse(text);
        Assert.Equal("ok", j.GetProperty("status").GetString());
        Assert.Equal("The build passed on all three platforms.", j.GetProperty("gist").GetString());
        var facts = j.GetProperty("facts").EnumerateArray().Select(f => f.GetString()).ToList();
        Assert.Equal(["Windows: 3694 passed", "Linux: 3677 passed", "macOS: compile only"], facts);   // list items, at most 3
        Assert.True(j.GetProperty("more_on_screen").GetBoolean());
        Assert.DoesNotContain("dotnet test", text);   // code never reaches the voice
        Assert.DoesNotContain("##", text);
        Assert.Contains("then stop", j.GetProperty("say").GetString());
    }

    [Fact]
    public void AnswerForVoice_ShortAnswer_HasNothingMore()
    {
        var j = Parse(LiveSpeechSession.AnswerForVoice("There are **3** files.", "ok"));
        Assert.Equal("There are 3 files.", j.GetProperty("gist").GetString());
        Assert.Empty(j.GetProperty("facts").EnumerateArray());
        Assert.False(j.GetProperty("more_on_screen").GetBoolean());
    }

    [Fact]
    public void AnswerForVoice_ProseFacts_AreTheNextSentences()
    {
        var j = Parse(LiveSpeechSession.AnswerForVoice("Fixed the bug. It was an off-by-one in the parser. Tests now pass. I also updated the docs. Nothing else changed.", "ok"));
        Assert.Equal("Fixed the bug.", j.GetProperty("gist").GetString());
        Assert.Equal(3, j.GetProperty("facts").GetArrayLength());
        Assert.Equal("It was an off-by-one in the parser.", j.GetProperty("facts")[0].GetString());
        Assert.True(j.GetProperty("more_on_screen").GetBoolean());
    }

    [Theory]
    [InlineData("interrupted", "stopped")]
    [InlineData("timeout", "failed")]
    [InlineData("error", "failed")]
    public void AnswerForVoice_NotOk_HasStatus(string outcome, string status)
    {
        var j = Parse(LiveSpeechSession.AnswerForVoice("whatever", outcome));
        Assert.Equal(status, j.GetProperty("status").GetString());
    }

    [Fact]
    public void AnswerForVoice_LongSingleSentence_IsClipped()
    {
        var j = Parse(LiveSpeechSession.AnswerForVoice(string.Join(" ", Enumerable.Repeat("word", 400)), "ok"));
        Assert.True(j.GetProperty("gist").GetString()!.Length <= 224);
        Assert.EndsWith("...", j.GetProperty("gist").GetString());
        Assert.True(j.GetProperty("more_on_screen").GetBoolean());
    }
}
