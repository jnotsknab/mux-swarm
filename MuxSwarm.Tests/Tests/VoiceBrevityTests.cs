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
    [InlineData("## Summary\n\nThe build passed on all platforms. Two tests were retried.", "The build passed on all platforms.")]
    [InlineData("Here's what I found:\n\n- Three files changed\n- Tests pass", "Three files changed")]
    [InlineData("# Result\nFixed the parser bug.\n## Details\nIt was an off-by-one.", "Fixed the parser bug.")]
    [InlineData("## Summary", "Summary")]   // nothing but a heading: it is all there is
    public void AnswerForVoice_GistIsTheResult_NotAHeadingOrLeadIn(string answer, string gist)
    {
        var j = Parse(LiveSpeechSession.AnswerForVoice(answer, "ok"));
        Assert.Equal(gist, j.GetProperty("gist").GetString());
        Assert.DoesNotContain(j.GetProperty("facts").EnumerateArray().Select(f => f.GetString()), f => f == "Summary" || f == "Details" || f!.EndsWith(':'));
    }

    [Fact]
    public void AnswerForVoice_ListOnlyAfterALeadIn_FactsAreTheRest()
    {
        var j = Parse(LiveSpeechSession.AnswerForVoice("Here's what I found:\n- Three files changed\n- Tests pass\n- Docs updated", "ok"));
        Assert.Equal(["Tests pass", "Docs updated"], j.GetProperty("facts").EnumerateArray().Select(f => f.GetString()!).ToArray());
    }

    [Theory]
    [InlineData("Сборка прошла успешно на всех платформах. Тесты Windows заняли четыре минуты. Тесты Linux заняли три минуты. Документация обновлена.")]
    [InlineData("构建在所有平台上都成功了。Windows 测试用了四分钟。Linux 测试用了三分钟。文档已更新。")]
    [InlineData("L'agent a terminé: le build est passé. Les tests « flaky » ont été relancés. Les notes de version sont prêtes.")]
    public void AnswerForVoice_NonEnglish_IsNotEscaped_AndKeepsFacts(string answer)
    {
        var text = LiveSpeechSession.AnswerForVoice(answer, "ok");
        Assert.True(text.Length <= LiveSpeechSession.MaxAnswerChars, $"too long: {text.Length}");
        Assert.DoesNotContain("\\u", text);                      // readable text, not \uXXXX escapes
        var j = Parse(text);
        Assert.True(j.GetProperty("facts").GetArrayLength() >= 2, text);
        Assert.StartsWith(answer[..6], j.GetProperty("gist").GetString());
        Assert.True(j.GetProperty("gist").GetString()!.Length < answer.Length);   // split into sentences, not the whole line
    }

    [Fact]
    public void AnswerForVoice_LongNonAsciiGist_StaysUnderTheCap()
    {
        var text = LiveSpeechSession.AnswerForVoice(string.Join(" ", Enumerable.Repeat("Ошибка", 400)), "ok");
        Assert.True(text.Length <= LiveSpeechSession.MaxAnswerChars, $"too long: {text.Length}");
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
