using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>Contracts a page is known to break; its adapter lists them, and the tests then expect the broken state.</summary>
internal enum KnownBug
{
    /// <summary>A result paired by callId puts its error mark, diff counts and duration on the batch's last row
    /// (a single call gets none).</summary>
    ToolStatusOnWrongRow,
    /// <summary>After a reconnect the replayed lines are appended to what is already shown.</summary>
    ReconnectRepeatsTranscript,
    /// <summary>A replayed question that was already answered is drawn as open again.</summary>
    AnsweredQuestionReopens,
    /// <summary>The page's version string differs from the engine's, so each new tab reloads itself once.</summary>
    StaleVersionReload,
    /// <summary>An input_request card focuses its own field while the user is typing in the composer.</summary>
    InputCardTakesFocus,
    /// <summary>The end-of-turn 'prompt' event focuses the composer while the user is in another field.</summary>
    TurnEndTakesFocus,
}

/// <summary>
/// The page in a user's words. Tests name what a user sees ("composer", "tool row"); only an adapter knows the markup,
/// so another page implementation needs another adapter and no new tests.
/// </summary>
internal abstract class WebPage(IPage page)
{
    public IPage Page { get; } = page;

    /// <summary>The adapter for the page under test: MUX_TEST_UI, else the current page. A new page adds a case.</summary>
    public static WebPage For(IPage page) => Environment.GetEnvironmentVariable("MUX_TEST_UI") switch
    {
        null or "" or "classic" => new ClassicWebPage(page),
        var other => throw new ArgumentException($"No web page adapter named '{other}' (MUX_TEST_UI)."),
    };

    /// <summary>Query string that opens this page.</summary>
    public abstract string Query { get; }
    /// <summary>The engine version the page was built for; serving another one may make it reload.</summary>
    public abstract string BuildVersion { get; }
    public abstract IReadOnlySet<KnownBug> KnownBugs { get; }

    public virtual string ConnectedText => "connected";
    public virtual string SendText => "Send";
    public virtual string StopText => "Stop";
    public virtual string InvalidTokenText => "Invalid token.";
    public virtual string SubmitLabel => "Submit";
    public virtual string YesLabel => "Yes";
    public virtual string NoLabel => "No";
    public virtual string CancelLabel => "Cancel";
    public abstract ILocator Composer { get; }
    /// <summary>The one button that reads "Send", or "Stop" while a turn runs.</summary>
    public abstract ILocator SendButton { get; }
    public abstract ILocator ConnectionStatus { get; }
    public abstract ILocator ReconnectButton { get; }
    public abstract ILocator Transcript { get; }
    public abstract ILocator UserMessages { get; }
    public abstract ILocator AgentMessages { get; }
    public abstract ILocator Reasoning { get; }
    public abstract ILocator ToolRows { get; }
    public abstract ILocator ErrorLines { get; }
    /// <summary>Question cards of any kind, oldest first.</summary>
    public abstract ILocator PromptCards { get; }
    public abstract ILocator AttachInput { get; }
    public abstract ILocator AttachmentChips { get; }
    public abstract ILocator LoginDialog { get; }
    public abstract ILocator LoginInput { get; }
    /// <summary>Redrawn conversations of resumed sessions.</summary>
    public abstract ILocator ResumedBlocks { get; }
    public abstract ILocator SearchSessions { get; }

    /// <summary>Open every collapsed reasoning block, so its text can be read.</summary>
    public abstract Task OpenReasoning();
    /// <summary>Show all tool rows, then open the one naming <paramref name="target"/> and return its details.</summary>
    public abstract Task<ILocator> OpenToolRow(string target);
    public abstract Task ShowAllToolRows();
    /// <summary>Frames the page received but failed to draw, in every view it hosts.</summary>
    public abstract Task<IReadOnlyList<string>> RenderFailures();

    public abstract ILocator ThreadEntry(string name);
    public abstract ILocator MainEntry { get; }
    /// <summary>The page showing one thread, as this page hosts it.</summary>
    public abstract WebPageThread Thread(string id);

    public ILocator Card => PromptCards.Last;
    public ILocator CardButton(string name) => Card.GetByRole(AriaRole.Button, new() { Name = name });
}

/// <summary>What a test needs from a hosted thread view.</summary>
internal sealed record WebPageThread(ILocator Composer, ILocator Transcript);

/// <summary>Adapter for Runtime/mux-web-app/index.html.</summary>
internal sealed class ClassicWebPage(IPage page) : WebPage(page)
{
    private const string ComposerCss = "[data-mux=\"composer-input\"]", TranscriptCss = "[data-mux=\"transcript\"]";

    public override string Query => "";
    public override string BuildVersion =>
        Regex.Match(File.ReadAllText(System.IO.Path.Combine(FakeServe.WebRoot, "index.html")), @"APP_VERSION\s*=\s*'([^']+)'")
            is { Success: true } m ? m.Groups[1].Value : "0.0.0-test";
    public override IReadOnlySet<KnownBug> KnownBugs { get; } = new HashSet<KnownBug>(Enum.GetValues<KnownBug>());
    public override ILocator Composer => Page.Locator(ComposerCss);
    public override ILocator SendButton => Page.Locator("#actionBtn");
    public override ILocator ConnectionStatus => Page.Locator("#statusText");
    public override ILocator ReconnectButton => Page.Locator("#reconnectBtn");
    public override ILocator Transcript => Page.Locator(TranscriptCss);
    public override ILocator UserMessages => Transcript.Locator("[data-mux=\"msg-user\"] .bubble");
    public override ILocator AgentMessages => Transcript.Locator("[data-mux=\"msg-agent\"]");
    public override ILocator Reasoning => Transcript.Locator("[data-mux=\"thinking\"]");
    public override ILocator ToolRows => Transcript.Locator(".tool-call");
    public override ILocator ErrorLines => Transcript.Locator(".event-error");
    public override ILocator PromptCards => Transcript.Locator(".prompt-block");
    public override ILocator AttachInput => Page.Locator("#fileInput");
    public override ILocator AttachmentChips => Page.Locator("#attachments .upload-preview");
    public override ILocator LoginDialog => Page.Locator("#muxAuthModal");
    public override ILocator LoginInput => LoginDialog.Locator("input");
    public override ILocator ResumedBlocks => Transcript.Locator(".mux-replay");
    public override ILocator SearchSessions => Page.Locator("#muxRailSearch");

    // The socket handler catches a throwing renderer and prints the frame as an info line instead.
    public override async Task<IReadOnlyList<string>> RenderFailures()
    {
        var found = new List<string>();
        foreach (var frame in Page.Frames)
            found.AddRange(await frame.EvaluateAsync<string[]>("""
                css => [...document.querySelectorAll(css + ' .event-info')].map(e => e.textContent.trim())
                    .filter(t => t.includes('{"type":')).map(t => t.slice(0, 160))
                """, TranscriptCss));
        return found;
    }

    public override async Task OpenReasoning()
    {
        foreach (var block in await Reasoning.AllAsync())
            if (!await block.Locator(".reasoning-body").IsVisibleAsync())
                await block.Locator(".reasoning-header").ClickAsync();
    }

    public override async Task ShowAllToolRows()
    {
        foreach (var header in await Transcript.Locator(".tool-group:not(.open) > .tool-group-header").AllAsync())
            await header.ClickAsync();
    }

    public override async Task<ILocator> OpenToolRow(string target)
    {
        await ShowAllToolRows();
        var row = ToolRows.Filter(new() { HasText = target });
        await row.ClickAsync();
        return row.Locator("xpath=following-sibling::div[contains(@class,'tool-detail')][1]");
    }

    public override ILocator ThreadEntry(string name) =>
        Page.Locator("#muxThreads").GetByRole(AriaRole.Listitem).Filter(new() { HasText = name }).Locator(".mux-thr-pick");
    public override ILocator MainEntry => ThreadEntry("Main");

    public override WebPageThread Thread(string id)
    {
        var frame = Page.FrameLocator($"iframe[title=\"Thread {id}\"]");
        return new(frame.Locator(ComposerCss), frame.Locator(TranscriptCss));
    }
}
