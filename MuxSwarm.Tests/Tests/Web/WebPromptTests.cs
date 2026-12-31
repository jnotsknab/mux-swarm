namespace MuxSwarm.Tests.Tests.Web;

/// <summary>Every kind of question the engine asks, the exact line each answer sends, and who keeps the focus.</summary>
[Collection("ConsoleState")]
public sealed class WebPromptTests(BrowserFixture browser) : WebTest(browser)
{
    private const string Custom = "\u270e enter custom\u2026", Cancel = "\u2717 cancel (Esc)";

    private static async Task Ask(WebPage ui, FakeServe serve, string fixture)
    {
        await serve.Play(FakeServe.Fixture(fixture));
        await Expect(ui.Card).ToBeVisibleAsync();
    }

    [BrowserFact]
    public Task Select_ClickingAnOptionSendsItsNumber_AndClosesTheCard() => Run(async (ui, serve) =>
    {
        await Ask(ui, serve, "select.jsonl");
        await Expect(ui.Card).ToContainTextAsync("Which colour?");

        await ui.CardButton("Green").ClickAsync();

        Assert.Equal("2", await serve.Received());
        await Expect(ui.Card.GetByRole(Microsoft.Playwright.AriaRole.Button)).ToHaveCountAsync(0);
        await Expect(ui.Card).ToContainTextAsync("Green");
    });

    [BrowserFact]
    public Task Select_NumberKeyPicks() => Run(async (ui, serve) =>
    {
        await ui.Transcript.ClickAsync();   // focus is not in a text field
        await Ask(ui, serve, "select.jsonl");
        await ui.Page.Keyboard.PressAsync("3");
        Assert.Equal("3", await serve.Received());
    });

    [BrowserFact]
    public Task Select_EscapeCancels() => Run(async (ui, serve) =>
    {
        await ui.Transcript.ClickAsync();
        await Ask(ui, serve, "select.jsonl");
        await ui.Page.Keyboard.PressAsync("Escape");
        Assert.Equal("cancel", await serve.Received());
    });

    [BrowserFact]
    public Task Select_CustomAnswerIsSentWithItsMarker_AndCancelSendsCancel() => Run(async (ui, serve) =>
    {
        await Ask(ui, serve, "select.jsonl");
        await ui.CardButton(Custom).ClickAsync();
        await ui.Page.Keyboard.TypeAsync("teal 2");   // the field has focus; a digit stays text
        serve.AssertNothingSent();
        await ui.Page.Keyboard.PressAsync("Enter");
        Assert.Equal("=teal 2", await serve.Received());

        await Ask(ui, serve, "multiselect.jsonl");
        await ui.CardButton(Cancel).ClickAsync();
        Assert.Equal("cancel", await serve.Received());
    });

    [BrowserFact]
    public Task MultiSelect_SendsTheCheckedNumbers() => Run(async (ui, serve) =>
    {
        await Ask(ui, serve, "multiselect.jsonl");
        await ui.CardButton("Plum").ClickAsync();
        await ui.CardButton("Apple").ClickAsync();
        await ui.CardButton("Pear").ClickAsync();
        await ui.CardButton("Pear").ClickAsync();   // unchecked again
        serve.AssertNothingSent();
        await ui.CardButton(ui.SubmitLabel).ClickAsync();
        Assert.Equal("1,3", await serve.Received());
    });

    [BrowserFact]
    public Task MultiSelect_CustomAnswerKeepsTheCheckedOptions() => Run(async (ui, serve) =>
    {
        await Ask(ui, serve, "multiselect.jsonl");
        await ui.CardButton("Pear").ClickAsync();
        await ui.CardButton(Custom).ClickAsync();
        await ui.Page.Keyboard.TypeAsync("kiwi");
        await ui.Page.Keyboard.PressAsync("Enter");
        Assert.Equal("2,=kiwi", await serve.Received());
    });

    [BrowserFact]
    public Task SelectWithoutCancel_EveryChoiceIsAnOption() => Run(async (ui, serve) =>
    {
        await Ask(ui, serve, "select-plain.jsonl");
        await ui.CardButton("large").ClickAsync();
        Assert.Equal("2", await serve.Received());
    });

    [BrowserFact]
    public Task Confirm_YesNoAndCancelSendTheirAnswers() => Run(async (ui, serve) =>
    {
        foreach (var (button, sent) in new[] { (ui.YesLabel, "y"), (ui.NoLabel, "n"), (ui.CancelLabel, "cancel") })
        {
            await Ask(ui, serve, "confirm.jsonl");
            await Expect(ui.Card).ToContainTextAsync("Delete the sample file?");
            await ui.CardButton(button).ClickAsync();
            Assert.Equal(sent, await serve.Received());
        }
    });

    [BrowserFact]
    public Task Input_SendsTheTypedText_OrTheDefaultWhenLeftEmpty() => Run(async (ui, serve) =>
    {
        await Ask(ui, serve, "input.jsonl");
        await ui.Card.GetByRole(Microsoft.Playwright.AriaRole.Textbox).FillAsync("river");
        await ui.Page.Keyboard.PressAsync("Enter");
        Assert.Equal("river", await serve.Received());

        await Ask(ui, serve, "input.jsonl");
        await ui.CardButton(ui.SubmitLabel).ClickAsync();
        Assert.Equal("untitled", await serve.Received());
    });

    [BrowserFact]
    public Task QuestionCard_DoesNotTakeFocusFromTheComposer() => Run(async (ui, serve) =>
    {
        await ui.Composer.PressSequentiallyAsync("I want ");
        await Ask(ui, serve, "select.jsonl");
        await ui.Page.Keyboard.TypeAsync("2 of them");

        await Expect(ui.Composer).ToBeFocusedAsync();
        await Expect(ui.Composer).ToHaveValueAsync("I want 2 of them");
        serve.AssertNothingSent();
    });

    [BrowserFact]
    public Task StreamingOutput_DoesNotDisturbTheDraft() => Run(async (ui, serve) =>
    {
        await ui.Composer.PressSequentiallyAsync("next ");
        await serve.Play(FakeServe.Fixture("tools.jsonl").Skip(1));
        await Expect(ui.AgentMessages).ToHaveTextAsync("All tools returned.");
        await ui.Page.Keyboard.TypeAsync("question");
        await Expect(ui.Composer).ToHaveValueAsync("next question");
    });

    [BrowserFact]
    public Task InputCard_DoesNotTakeFocusFromTheComposer() => Run(async (ui, serve) =>
    {
        await ui.Composer.PressSequentiallyAsync("half a ");
        await Ask(ui, serve, "input.jsonl");
        await Settle(ui, serve);
        await Contract(ui, KnownBug.InputCardTakesFocus,
            holds: () => Expect(ui.Composer).ToBeFocusedAsync(),
            broken: () => Expect(ui.Card.GetByRole(Microsoft.Playwright.AriaRole.Textbox)).ToBeFocusedAsync());
    });

    [BrowserFact]
    public Task EndOfTurn_DoesNotTakeFocusFromAnotherField() => Run(async (ui, serve) =>
    {
        await ui.SearchSessions.ClickAsync();
        await ui.Page.Keyboard.TypeAsync("abc");
        await serve.Play(FakeServe.Fixture("turn.jsonl").Skip(1));
        await Expect(ui.AgentMessages).ToContainTextAsync("sample");
        await Settle(ui, serve);
        await Contract(ui, KnownBug.TurnEndTakesFocus,
            holds: () => Expect(ui.SearchSessions).ToBeFocusedAsync(),
            broken: () => Expect(ui.Composer).ToBeFocusedAsync());
    });
}
