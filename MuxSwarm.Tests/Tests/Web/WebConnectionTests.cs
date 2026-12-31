using Microsoft.Playwright;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>Dropped sockets, reloads and replay; threads; uploads; the access token.</summary>
[Collection("ConsoleState")]
public sealed class WebConnectionTests(BrowserFixture browser) : WebTest(browser)
{
    private const string Question = "Summarise the readme";

    [BrowserFact]
    public Task DroppedConnection_ReconnectsByItself_AndShowsNewEvents() => Run(async (ui, serve) =>
    {
        serve.Drop();
        await Reconnected(serve);
        await Connected(ui);
        await serve.Emit(new { type = "error", message = "after-reconnect" });
        await Expect(ui.ErrorLines).ToContainTextAsync("after-reconnect");
        await Say(ui, "still there?");
        Assert.Equal("still there?", await serve.Received());
    });

    [BrowserFact]
    public Task Connecting_ToThisBuild_DoesNotReloadThePage() => Run(async (ui, serve) =>
    {
        // Every other test serves the version the page expects; this one serves the real engine version.
        serve.SetServerVersion(App.Version);
        var loads = 0;
        ui.Page.FrameNavigated += (_, f) => { if (f == ui.Page.MainFrame) Interlocked.Increment(ref loads); };
        var versionRead = ui.Page.WaitForResponseAsync(r => r.Url.Contains("/api/health"));
        await ui.Page.GotoAsync(serve.Url + "/" + ui.Query);
        await Connected(ui);
        await Contract(ui, KnownBug.StaleVersionReload,
            holds: async () =>
            {
                await versionRead;
                await Task.Delay(5000);   // a reload would follow the version check
                Assert.Equal(1, loads);
            },
            broken: async () =>
            {
                for (var i = 0; i < 100 && Volatile.Read(ref loads) < 2; i++) await Task.Delay(100);
                await Connected(ui);
                await Task.Delay(1500);   // time for a second reload, which must not come
                Assert.Equal(2, loads);
            });
        await Connected(ui);
    }, connect: false);

    [BrowserFact]
    public Task Reload_ReplaysTheConversationOnce() => Run(async (ui, serve) =>
    {
        await serve.Play(FakeServe.Fixture("turn.jsonl"));
        await Expect(ui.AgentMessages).ToHaveCountAsync(1);

        await ui.Page.ReloadAsync();
        await Connected(ui);

        await Expect(ui.AgentMessages).ToContainTextAsync("sample");
        await Expect(ui.UserMessages.Filter(new() { HasText = Question })).ToHaveCountAsync(1);
        await Expect(ui.AgentMessages).ToHaveCountAsync(1);
        await ui.ShowAllToolRows();
        await Expect(ui.ToolRows).ToHaveCountAsync(1);
    });

    [BrowserFact]
    public Task Reconnect_DoesNotRepeatTheConversation() => Run(async (ui, serve) =>
    {
        await serve.Play(FakeServe.Fixture("turn.jsonl"));
        await Expect(ui.AgentMessages).ToHaveCountAsync(1);
        await Expect(ui.UserMessages.Filter(new() { HasText = Question })).ToHaveCountAsync(1);

        await ui.ReconnectButton.ClickAsync();
        await Reconnected(serve);
        await Settle(ui, serve);

        var asked = ui.UserMessages.Filter(new() { HasText = Question });
        await Contract(ui, KnownBug.ReconnectRepeatsTranscript,
            holds: () => Expect(asked).ToHaveCountAsync(1),
            broken: () => Expect(asked).ToHaveCountAsync(2));
    });

    [BrowserFact]
    public Task Reload_DoesNotOfferAnAnsweredQuestionAgain() => Run(async (ui, serve) =>
    {
        await serve.Play(FakeServe.Fixture("select.jsonl"));
        await ui.CardButton("Red").ClickAsync();
        Assert.Equal("1", await serve.Received());

        await ui.Page.ReloadAsync();
        await Connected(ui);
        await Expect(ui.Card).ToContainTextAsync("Which colour?");
        await Settle(ui, serve);

        await Contract(ui, KnownBug.AnsweredQuestionReopens,
            holds: () => Expect(ui.CardButton("Red")).ToHaveCountAsync(0),
            broken: () => Expect(ui.CardButton("Red")).ToHaveCountAsync(1));
    });

    [BrowserFact]
    public Task Threads_KeepTheirOwnTranscriptDraftAndSocket() => Run(async (ui, serve) =>
    {
        const string id = "abc123", name = "<img src=x onerror=window.__pwned=1> notes";
        serve.Api["/api/threads"] = System.Text.Json.JsonSerializer.Serialize(
            new { max = 2, items = new[] { new { id, name, agent = "Tester" } } });
        await ui.Page.ReloadAsync();
        await Connected(ui);
        await serve.Emit(new { type = "error", message = "only-in-main" });
        await serve.Emit(new { type = "error", message = "only-in-thread" }, id);
        await Expect(ui.ThreadEntry("notes")).ToContainTextAsync(name);   // the name is text, not markup
        await ui.Composer.FillAsync("main draft");

        await ui.ThreadEntry("notes").ClickAsync();
        var thread = ui.Thread(id);
        await Expect(thread.Transcript).ToContainTextAsync("only-in-thread");
        await Expect(thread.Transcript).Not.ToContainTextAsync("only-in-main");
        await thread.Composer.FillAsync("to the thread");
        await thread.Composer.PressAsync("Enter");
        Assert.Equal("to the thread", await serve.Received(id));
        serve.AssertNothingSent();

        await ui.MainEntry.ClickAsync();
        await Expect(ui.Composer).ToHaveValueAsync("main draft");
        await Expect(ui.Transcript).ToContainTextAsync("only-in-main");
        await Expect(ui.Transcript).Not.ToContainTextAsync("only-in-thread");
        await Expect(ui.Transcript).Not.ToContainTextAsync("to the thread");
        Assert.Contains(serve.Requests, r => r.Path.StartsWith("/api/status") && r.Path.Contains("thread=" + id));
        Assert.DoesNotContain(serve.Requests, r => r.Path.StartsWith("/api/threads") && r.Path.Contains("thread="));
        Assert.Null(await ui.Page.EvaluateAsync<int?>("() => window.__pwned ?? null"));
    });

    // The reply to a multipart upload: the server's own path and timestamped name, never the picked name on top.
    private const string Stored = "/srv/work/uploads/20010203_040506_0a1b2c3d.txt";
    private const string Uploaded = $$"""
        {"filename":"{{Stored}}","files":[{"filename":"{{Stored}}","name":"20010203_040506_0a1b2c3d.txt","originalName":"notes.txt","size":19}]}
        """;

    private static FilePayload TextFile(string name) =>
        new() { Name = name, MimeType = "text/plain", Buffer = "synthetic file body"u8.ToArray() };

    [BrowserFact]
    public Task Upload_PostsTheFile_AndTheNextMessageRefersToIt() => Run(async (ui, serve) =>
    {
        serve.Api["/api/upload"] = Uploaded;
        await ui.AttachInput.SetInputFilesAsync(TextFile("notes.txt"));
        await Expect(ui.AttachmentChips).ToContainTextAsync("notes.txt");

        await Say(ui, "read this");

        Assert.Equal($"[file: {Stored}]\nread this", await serve.Received());
        var post = Assert.Single(serve.Requests, r => r.Path.StartsWith("/api/upload"));
        Assert.Equal("POST", post.Method);
        Assert.Contains("synthetic file body", post.Body);
        await Expect(ui.AttachmentChips).ToHaveCountAsync(0);
        await Expect(ui.UserMessages).ToContainTextAsync(Path.GetFileName(Stored));
        await Expect(ui.UserMessages).Not.ToContainTextAsync("[file:");
    });

    [BrowserFact]
    public Task Upload_RemovedAttachmentIsNotSent() => Run(async (ui, serve) =>
    {
        serve.Api["/api/upload"] = Uploaded;
        await ui.AttachInput.SetInputFilesAsync(TextFile("notes.txt"));
        await ui.AttachmentChips.ClickAsync();
        await Expect(ui.AttachmentChips).ToHaveCountAsync(0);
        await Say(ui, "nothing attached");
        Assert.Equal("nothing attached", await serve.Received());
    });

    private const string Token = "test-token-0123456789";

    [BrowserFact]
    public Task Auth_AsksForTheToken_RejectsAWrongOne_ThenUsesItEverywhere() => Run(async (ui, serve) =>
    {
        var box = ui.LoginInput;
        await Expect(ui.LoginDialog).ToBeVisibleAsync();
        Assert.Equal(0, serve.Connections());
        await box.FillAsync("wrong");
        await box.PressAsync("Enter");
        await Expect(ui.LoginDialog).ToContainTextAsync(ui.InvalidTokenText);
        Assert.Equal(0, serve.Connections());

        await box.FillAsync(Token);
        await box.PressAsync("Enter");
        await Expect(ui.LoginDialog).ToHaveCountAsync(0);
        await Connected(ui);
        await Say(ui, "authorised");
        Assert.Equal("authorised", await serve.Received());

        // Direct resource loads cannot send a header, so the image address carries the token.
        serve.Api["/api/upload"] = Uploaded;
        await ui.AttachInput.SetInputFilesAsync(TextFile("notes.txt"));
        await Expect(ui.AttachmentChips).ToHaveCountAsync(1);
        await serve.Emit(new { type = "user_input", text = "[file: uploads/shot.png]\nlook" });
        await Expect(ui.UserMessages.Locator("img")).ToHaveAttributeAsync("src", new System.Text.RegularExpressions.Regex("[?&]token=" + Token));
        Assert.NotEmpty(serve.Requests);
        // The gate answers 401 itself, so every request that reached a route carried the token.
        Assert.All(serve.Requests, r => Assert.True(r.Auth == "Bearer " + Token || r.Path.Contains("token=" + Token), r.Path));
    }, token: Token, connect: false);

    [BrowserFact]
    public Task Auth_WithoutTheToken_NothingIsReachable() => Run(async (ui, serve) =>
    {
        await Expect(ui.LoginDialog).ToBeVisibleAsync();
        await serve.Emit(new { type = "error", message = "secret-line" });
        foreach (var path in new[] { "/api/status", "/api/sessions", "/ws" })
            Assert.Equal(401, (await ui.Page.APIRequest.GetAsync(serve.Url + path)).Status);
        await Expect(ui.Transcript).Not.ToContainTextAsync("secret-line");
        Assert.Empty(serve.Requests);
    }, token: Token, connect: false);
}
