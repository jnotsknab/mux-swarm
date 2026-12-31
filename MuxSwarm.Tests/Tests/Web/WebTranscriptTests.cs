using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>What a user reads: turns, reasoning, tool calls with their results, errors, interrupts and resumes.</summary>
[Collection("ConsoleState")]
public sealed class WebTranscriptTests(BrowserFixture browser) : WebTest(browser)
{
    [BrowserFact]
    public Task FullTurn_ShowsQuestionReasoningToolAndFormattedAnswer() => Run(async (ui, serve) =>
    {
        await serve.Play(FakeServe.Fixture("turn.jsonl"));

        await Expect(ui.UserMessages).ToHaveTextAsync(new Regex("Summarise the readme"));
        await ui.OpenReasoning();
        await Expect(ui.Reasoning).ToContainTextAsync("The user wants a summary. I will read the file first.");
        await Expect(await ui.OpenToolRow("README.md")).ToContainTextAsync("first file line");
        await Expect(ui.AgentMessages).ToHaveCountAsync(1);
        await Expect(ui.AgentMessages.Locator("strong")).ToHaveTextAsync("sample");
        await Expect(ui.AgentMessages).ToContainTextAsync("one");
        await Expect(ui.AgentMessages).Not.ToContainTextAsync("- one");
        await Expect(ui.AgentMessages.Locator("pre")).ToContainTextAsync("console.log(1);");
        await Expect(ui.AgentMessages).Not.ToContainTextAsync("The user wants a summary");
        await Expect(ui.SendButton).ToHaveTextAsync(ui.SendText);
    });

    [BrowserFact]
    public Task BackToBackTools_EachRowShowsItsOwnResult_WhateverOrderResultsArrive() => Run(async (ui, serve) =>
    {
        await serve.Play(FakeServe.Fixture("tools.jsonl"));

        await Expect(ui.AgentMessages).ToHaveTextAsync("All tools returned.");
        await Expect(ui.ToolRows).ToHaveCountAsync(4);
        string[] names = ["alpha", "bravo", "charlie", "delta"];
        foreach (var name in names)
        {
            var detail = await ui.OpenToolRow(name);
            await Expect(detail).ToContainTextAsync("output-of-" + name);
            foreach (var other in names.Where(n => n != name))
                await Expect(detail).Not.ToContainTextAsync("output-of-" + other);
        }
    });

    [BrowserFact]
    public Task ToolRow_MarksAFailedResult() => Run(async (ui, serve) =>
    {
        await serve.Play(FakeServe.Fixture("errors.jsonl"));
        await Settle(ui, serve);
        await Expect(ui.ToolRows).ToHaveCountAsync(1);
        await Expect(await ui.OpenToolRow("false")).ToContainTextAsync("exit status 1: broken");

        await Contract(ui, KnownBug.ToolStatusOnWrongRow,
            holds: () => Expect(ui.ToolRows).ToContainTextAsync("error"),
            broken: () => Expect(ui.ToolRows).Not.ToContainTextAsync("error"));
    });

    [BrowserFact]
    public Task ToolRows_StatusBelongsToItsOwnCall() => Run(async (ui, serve) =>
    {
        // Results in call order, as serve sends them: the first and last call fail, the middle one returns a diff.
        await serve.Play(FakeServe.Fixture("tools-in-order.jsonl"));
        await Expect(ui.AgentMessages).ToHaveTextAsync("All tools returned.");
        await ui.ShowAllToolRows();
        await Expect(ui.ToolRows).ToHaveCountAsync(3);
        await Settle(ui, serve);
        ILocator Row(string name) => ui.ToolRows.Filter(new() { HasText = name });

        await Expect(Row("bravo")).Not.ToContainTextAsync("error");
        await Expect(Row("charlie")).ToContainTextAsync("error");
        await Contract(ui, KnownBug.ToolStatusOnWrongRow,
            holds: async () =>
            {
                await Expect(Row("alpha")).ToContainTextAsync("error");
                await Expect(Row("bravo")).ToContainTextAsync("+1");
            },
            broken: async () =>
            {
                // The last row carries the first call's status; the others carry none.
                await Expect(Row("alpha")).Not.ToContainTextAsync("error");
                await Expect(Row("bravo")).Not.ToContainTextAsync("+1");
            });
    });

    [BrowserFact]
    public Task Errors_AreShown_AndTheComposerIsUsableAfterwards() => Run(async (ui, serve) =>
    {
        await serve.Play(FakeServe.Fixture("errors.jsonl"));

        await Expect(ui.ErrorLines).ToContainTextAsync("upstream returned HTTP 500");
        await Expect(ui.ErrorLines).ToBeVisibleAsync();
        await Expect(await ui.OpenToolRow("false")).ToContainTextAsync("exit status 1: broken");
        await Expect(ui.SendButton).ToHaveTextAsync(ui.SendText);
        await Say(ui, "try again");
        Assert.Equal("try again", await serve.Received());
    });

    [BrowserFact]
    public Task RunningTurn_CanBeInterrupted_AndKeepsWhatArrived() => Run(async (ui, serve) =>
    {
        await serve.Play(FakeServe.Fixture("interrupted.jsonl"));
        await Expect(ui.SendButton).ToHaveTextAsync(ui.StopText);
        await Expect(ui.AgentMessages).ToContainTextAsync("Once upon a time");

        await ui.Composer.PressAsync("Escape");
        Assert.Equal("__CANCEL__", await serve.Received());
        await serve.Play(FakeServe.Fixture("interrupted-end.jsonl"));

        await Expect(ui.SendButton).ToHaveTextAsync(ui.SendText);
        await Expect(ui.AgentMessages).ToContainTextAsync("Once upon a time");
        await Say(ui, "shorter, please");
        Assert.Equal("shorter, please", await serve.Received());
    });

    [BrowserFact]
    public Task StopButton_CancelsTheRunningTurn() => Run(async (ui, serve) =>
    {
        await serve.Play(FakeServe.Fixture("interrupted.jsonl"));
        await Expect(ui.SendButton).ToHaveTextAsync(ui.StopText);
        await ui.SendButton.ClickAsync();
        Assert.Equal("__CANCEL__", await serve.Received());
    });

    [BrowserFact]
    public Task ResumedSession_ShowsTheEarlierConversationOnce() => Run(async (ui, serve) =>
    {
        const string id = "2001-02-03_04-05-06";
        serve.Api["/api/sessions/" + id] = """{"resumable":true}""";
        serve.Api[$"/api/download/sessions/{id}/agent_session.json"] = File.ReadAllText(Path.Combine(
            FakeServe.RepoRoot(), "MuxSwarm.Tests", "Tests", "Web", "Fixtures", "resumed-session.json"));

        await Say(ui, "/resume " + id);
        Assert.Equal("/resume " + id, await serve.Received());
        await serve.Play(FakeServe.Fixture("resumed.jsonl"));
        var asked = ui.UserMessages.Filter(new() { HasText = "What did we decide earlier?" });

        await Expect(asked).ToHaveCountAsync(1);
        await Expect(ui.AgentMessages.Filter(new() { HasText = "keep the blue theme" })).ToHaveCountAsync(1);
        await Expect(ui.Transcript).ToContainTextAsync("Filesystem_read_text_file");

        // A reconnect replays the "/resume" line; the saved conversation must not be drawn a second time.
        await ui.ReconnectButton.ClickAsync();
        await Reconnected(serve);
        await Settle(ui, serve);
        await Expect(ui.ResumedBlocks).ToHaveCountAsync(1);
        await Expect(asked).ToHaveCountAsync(1);
    });

    [BrowserFact]
    public Task Composer_ShiftEnterAddsALine_EnterSendsAndClears() => Run(async (ui, serve) =>
    {
        await ui.Composer.PressSequentiallyAsync("first");
        await ui.Composer.PressAsync("Shift+Enter");
        await ui.Composer.PressSequentiallyAsync("second");
        serve.AssertNothingSent();
        await ui.Composer.PressAsync("Enter");

        Assert.Equal("first\nsecond", await serve.Received());
        await Expect(ui.Composer).ToHaveValueAsync("");
    });
}
