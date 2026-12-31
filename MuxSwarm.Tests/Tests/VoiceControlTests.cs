using MuxSwarm.Engine;
using MuxSwarm.Engine.Speech;
using MuxSwarm.Engine.Tui;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Voice control: everything a user who cannot use a keyboard needs, reached as voice-model tools. Status, answering an
/// on-screen question, steering, stopping, and running any slash command (session-ending ones only after a spoken
/// yes, a user blacklist, never a shell escape).
/// </summary>
[Collection("ConsoleState")]
public sealed class VoiceControlTests : IDisposable
{
    public VoiceControlTests() => VoiceBridge.Reset();
    public void Dispose() { VoiceBridge.Reset(); VoiceBridge.StopTurnHook = () => false; }

    [Theory]
    [InlineData("/agent CodeAgent", false, null)]
    [InlineData("/setmodel", false, null)]
    [InlineData("/qc", false, "confirm out loud")]
    [InlineData("/qc", true, null)]
    [InlineData("/wipe", false, "confirm out loud")]
    [InlineData("/undo", false, "confirm out loud")]
    [InlineData("/clear", false, null)]          // clears the screen only; history stays
    [InlineData("!rm -rf /", true, "Shell commands cannot be run by voice")]
    [InlineData("hello", false, "Not a slash command")]
    public void CheckCommand_AllowsEverything_ConfirmsSessionEnders_NeverShell(string line, bool confirmed, string? why)
    {
        var r = VoiceBridge.CheckCommand(line, confirmed, blocked: []);
        if (why is null) Assert.Null(r); else Assert.Contains(why, r);
    }

    [Theory]
    [InlineData("/compact", "/compact")]
    [InlineData("/compact now", "compact")]   // entries without the slash work too
    public void CheckCommand_UserBlacklistWins(string line, string blocked)
    {
        Assert.Contains("blocked", VoiceBridge.CheckCommand(line, confirmed: true, blocked: [blocked]));
    }

    [Theory]
    [InlineData("2", 1)]
    [InlineData("option 3", 2)]
    [InlineData("the second one", 1)]
    [InlineData("three", 2)]
    [InlineData("Merge now", 0)]
    [InlineData("hold", 2)]          // unique contained match
    [InlineData("something else", -1)]
    public void Match_NumbersOrdinalsWords(string said, int expected)
    {
        Assert.Equal(expected, VoiceBridge.Match(["Merge now", "Merge later", "Hold everything"], said));
    }

    [Fact]
    public void Match_YesNo_OnConfirms()
    {
        Assert.Equal(0, VoiceBridge.Match(["Yes", "No"], "Yes."));
        Assert.Equal(1, VoiceBridge.Match(["Yes", "No"], "no."));
        foreach (var unclear in new[] { "you must not", "first check the backup", "don't say yes", "yes but not today", "yeah" })
            Assert.Equal(-1, VoiceBridge.Match(["Yes", "No"], unclear));
        Assert.Equal(0, VoiceBridge.Match(["Yes, go ahead", "Not yet"], "yeah"));   // a list of options is no confirm
    }

    [Fact]
    public void Answer_QueuesForTheOpenQuestion_AndStatusDescribesIt()
    {
        Assert.Equal("There is no question on screen.", VoiceBridge.Answer("1"));
        VoiceBridge.QuestionOpened(PromptModalView.Kind.Select, "Deploy where?", ["Staging", "Production"]);
        Assert.Contains("Deploy where?", VoiceBridge.Status());
        Assert.Contains("2. Production", VoiceBridge.Status());
        Assert.Equal("Selected: Production.", VoiceBridge.Answer("production"));
        Assert.True(VoiceBridge.TryTakeAnswer(out var a));
        Assert.Equal(1, a.Index);
        Assert.False(a.Cancel);
    }

    [Fact]
    public void Answer_MultiSelect_TextAndCancel()
    {
        VoiceBridge.QuestionOpened(PromptModalView.Kind.MultiSelect, "Pick", ["A", "B", "C"]);
        VoiceBridge.Answer("1 and 3");
        Assert.True(VoiceBridge.TryTakeAnswer(out var m));
        Assert.Equal([0, 2], m.Checked);

        VoiceBridge.QuestionOpened(PromptModalView.Kind.Text, "Name?", null);
        VoiceBridge.Answer("Mux");
        Assert.True(VoiceBridge.TryTakeAnswer(out var t));
        Assert.Equal("Mux", t.Text);

        VoiceBridge.Answer("cancel");
        Assert.True(VoiceBridge.TryTakeAnswer(out var c));
        Assert.True(c.Cancel);
    }

    [Theory]
    [InlineData("[security] Allow: write C:\\Windows\\x.txt?")]
    [InlineData("  [consent] Puppet lets the agent see your whole desktop. Allow?")]
    [InlineData("[approve] Trust 'demo' so its process starts? It runs with your user permissions.")]
    public void Answer_NeverAnswersSecurityOrConsentQuestions(string question)
    {
        VoiceBridge.QuestionOpened(PromptModalView.Kind.Select, question, ["Yes", "No"]);
        var r = VoiceBridge.Answer("yes");
        Assert.Contains("only the user can answer it", r);
        Assert.False(VoiceBridge.TryTakeAnswer(out _));
        VoiceBridge.Answer("cancel");
        Assert.False(VoiceBridge.TryTakeAnswer(out _));   // not even a cancel: the user decides
        Assert.Contains("must answer this one on screen", VoiceBridge.Status());
    }

    [Fact]
    public void AnswerQueuedForAnEarlierQuestion_NeverLandsOnAHumanOnlyOne()
    {
        // A voice answer queued for an ordinary question, then a security confirm opens before the modal polled it.
        VoiceBridge.QuestionOpened(PromptModalView.Kind.Select, "Deploy where?", ["Yes", "No"]);
        VoiceBridge.Answer("yes");
        Assert.False(VoiceBridge.TryTakeAnswerFor("[security] Allow: write C:\\x?", out _));
        Assert.False(VoiceBridge.TryTakeAnswer(out _));   // discarded, not kept for later
        VoiceBridge.QuestionOpened(PromptModalView.Kind.Select, "Pick", ["a", "b"]);
        VoiceBridge.Answer("2");
        Assert.True(VoiceBridge.TryTakeAnswerFor("Pick", out var ok));
        Assert.Equal(1, ok.Index);
    }

    [Fact]
    public void NewQuestion_DropsAnAnswerMeantForTheOldOne()
    {
        VoiceBridge.QuestionOpened(PromptModalView.Kind.Select, "Old", ["x", "y"]);
        VoiceBridge.Answer("2");
        VoiceBridge.QuestionOpened(PromptModalView.Kind.Select, "New", ["p", "q"]);
        Assert.False(VoiceBridge.TryTakeAnswer(out _));
    }

    [Fact]
    public void QuestionOpened_RaisesProgress()
    {
        var seen = new List<string>();
        Action<string> h = seen.Add;
        VoiceBridge.Progress += h;
        try { VoiceBridge.QuestionOpened(PromptModalView.Kind.Select, "Continue?", ["Yes", "No"]); }
        finally { VoiceBridge.Progress -= h; }
        Assert.Contains(seen, s => s.Contains("Continue?"));
    }

    [Fact]
    public void Stop_UsesTheTurnHook()
    {
        Assert.Equal("Nothing is running.", VoiceBridge.StopTurn());   // no turn
    }

    [Fact]
    public void Tools_AreAllDeclaredToTheVoiceModel()
    {
        var upd = RealtimeProtocol.SessionUpdate("i", null);
        foreach (var name in new[] { "ask_agent", "mux_status", "answer_prompt", "steer", "stop", "run_command" })
            Assert.Contains($"\"name\":\"{name}\"", upd);
    }

    [Fact]
    public void Instructions_WithoutASession_TellTheModelHowToStartOne()
    {
        Assert.Contains("run_command with /agent", LiveSpeechSession.Instructions(null));
        Assert.Contains("CodeAgent", LiveSpeechSession.Instructions("CodeAgent"));
    }
}
