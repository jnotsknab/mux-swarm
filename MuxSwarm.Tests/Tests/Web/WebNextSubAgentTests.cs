using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace MuxSwarm.Tests.Tests.Web;

/// <summary>Sub-agents in the page: one row each from start to end, and a number that is true. The event lists follow a
/// recorded session with background delegations; the engine side is scripted.</summary>
[Collection("ConsoleState")]
public sealed class WebNextSubAgentTests(BrowserFixture browser) : IClassFixture<BrowserFixture>
{
    private sealed class Ui(IPage page, bool ids)
    {
        public IPage Page { get; } = page;
        public IWebSocketRoute? Socket;
        /// <summary>Everything sent so far, as serve keeps it for a page that loads again.</summary>
        public List<object> Kept { get; } = [];
        public void Emit(params object[] events) { foreach (var e in events) { Kept.Add(e); Socket!.Send(JsonSerializer.Serialize(e)); } }

        /// <summary>A frame of a background sub-agent. Without ids it is what servers before this change send.</summary>
        public object Sub(string run, string agent, string type, string? text = null, string? status = null)
        {
            var d = new Dictionary<string, object?> { ["type"] = type, ["origin"] = "subagent", ["lane"] = "sub:" + agent };
            if (type != "agent_turn_end") d["agent"] = agent;
            if (text is not null) d[type == "stream" ? "text" : "summary"] = text;
            if (status is not null) d["status"] = status;
            if (ids) d["run"] = run;
            return d;
        }
        public void Start(string run, string agent, string task)
        {
            if (ids) Emit(new { type = "delegation", from = "MuxAgent", to = agent, task, run });
            Emit(Sub(run, agent, "agent_turn_start"), Sub(run, agent, "stream", "Looking at the files. "));
        }
        public void End(string run, string agent, string summary, string status = "success")
        {
            Emit(Sub(run, agent, "agent_turn_end"), Sub(run, agent, "task_complete", summary, ids ? status : null));
            if (ids) Emit(new { type = "delegation_end", from = "MuxAgent", to = agent, status, run });
        }
        public void Turn(string text, string reply) => Emit(new { type = "user_input", text }, new { type = "agent_turn_start", agent = "MuxAgent" },
            new { type = "stream", text = reply }, new { type = "stream_end" }, new { type = "agent_turn_end", tokens = 1500 }, new { type = "prompt", message = "> " });

        public ILocator Panels => Page.Locator("[data-mux=sub-agents]");
        /// <summary>Each panel as "count | state", then its rows as "name:label".</summary>
        public async Task Is(params string[] panels)
        {
            string now = "";
            for (int i = 0; i < 60; i++)
            {
                var l = await Page.EvaluateAsync<string[]>("""
                    () => [...document.querySelectorAll('[data-mux=sub-agents]')].map(p => p.querySelector('.count').textContent + ' | ' + p.querySelector('.tool-row > small').textContent + ' | ' +
                        [...p.querySelectorAll('.sub')].map(s => s.querySelector('b').textContent + ':' + s.querySelector('.label').textContent).join(', '))
                    """);
                now = string.Join("\n", l);
                if (now == string.Join("\n", panels)) return;
                await Page.WaitForTimeoutAsync(50);
            }
            Assert.Equal(string.Join("\n", panels), now);
        }
    }

    private async Task Run(Func<Ui, Task> body, bool ids = true)
    {
        await using var server = await WebNextServe.StartAsync();
        await using var context = await browser.Browser.NewContextAsync(new() { ViewportSize = new() { Width = 1440, Height = 900 } });
        context.SetDefaultTimeout(10_000);
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, e) => errors.Add(e);
        var ui = new Ui(page, ids);
        await page.RouteWebSocketAsync(url => url.Contains("replay=all"), s =>
        {
            s.OnMessage(_ => { });
            s.Send("""{"type":"replay_start"}""");
            foreach (var e in ui.Kept) s.Send(JsonSerializer.Serialize(e));
            s.Send("""{"type":"replay_end"}""");
            ui.Socket = s;
        });
        await page.RouteAsync("**/api/status*", r => r.FulfillAsync(new() { ContentType = "application/json", Body = """{"mode":"agent","agent":"MuxAgent","model":"m"}""" }));
        await page.GotoAsync(server.Url + "/?ui=next");
        await Expect(page.Locator("[data-mux=connection]")).ToHaveTextAsync("connected");
        for (var i = 0; i < 100 && ui.Socket is null; i++) await page.WaitForTimeoutAsync(50);
        await body(ui);
        Assert.Empty(errors);
    }

    [BrowserTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task OneSubAgentHasOneRow_OverMessagesTurnsAndAReload(bool ids) => Run(async ui =>
    {
        ui.Emit(new { type = "user_input", text = "Start three." }, new { type = "agent_turn_start", agent = "MuxAgent" }, new { type = "stream", text = "I start them. " }, new { type = "stream_end" });
        ui.Start("bg1", "CodeAgent", "Read the server part.");
        ui.Start("bg2", "CodeAgent 2", "Read the page part.");
        ui.Start("bg3", "CodeAgent 3", "Read the tests.");
        await ui.Is("3 | 3 running | CodeAgent:writing, CodeAgent 2:writing, CodeAgent 3:writing");

        // A steering message, then the end of the turn, then another message: they work on in their own rows.
        ui.Emit(new { type = "user_input", text = "Be brief.", steer = true });
        ui.Emit(ui.Sub("bg1", "CodeAgent", "stream", "More. "), ui.Sub("bg3", "CodeAgent 3", "stream", "More. "));
        ui.Emit(new { type = "stream", text = "They are at work." }, new { type = "stream_end" }, new { type = "agent_turn_end", tokens = 1500 }, new { type = "prompt", message = "> " });
        ui.Turn("And now?", "Still at work.");
        foreach (var (run, agent) in new[] { ("bg1", "CodeAgent"), ("bg2", "CodeAgent 2"), ("bg3", "CodeAgent 3") }) ui.Emit(ui.Sub(run, agent, "stream", "More. "));
        await ui.Is("3 | 3 running | CodeAgent:writing, CodeAgent 2:writing, CodeAgent 3:writing");

        // One ends, and its name is used again by the next one: a new row, in a block below the message that asked for it.
        ui.End("bg1", "CodeAgent", "Found 14 things.");
        await ui.Is("3 | 2 running · 1 done | CodeAgent:completed, CodeAgent 2:writing, CodeAgent 3:writing");
        ui.Emit(new { type = "user_input", text = "One more." }, new { type = "agent_turn_start", agent = "MuxAgent" });
        ui.Start("bg4", "CodeAgent", "Look once more.");
        ui.Emit(new { type = "stream", text = "It is at work." }, new { type = "stream_end" }, new { type = "agent_turn_end", tokens = 1500 }, new { type = "prompt", message = "> " });
        string[] now = ["3 | 2 running · 1 done | CodeAgent:completed, CodeAgent 2:writing, CodeAgent 3:writing", "1 | 1 running | CodeAgent:writing"];
        if (!ids) { ui.Emit(ui.Sub("", "CodeAgent", "stream", "."), ui.Sub("", "CodeAgent 2", "stream", "."), ui.Sub("", "CodeAgent 3", "stream", ".")); }
        await ui.Is(now);
        await ui.Page.ReloadAsync();
        await ui.Is(now);

        ui.End("bg2", "CodeAgent 2", "Found 60 things.");
        ui.End("bg3", "CodeAgent 3", "Found 60 things.");
        ui.End("bg4", "CodeAgent", "Found 12 things.");
        await ui.Is("3 | all done | CodeAgent:completed, CodeAgent 2:completed, CodeAgent 3:completed", "1 | all done | CodeAgent:completed");
        // Nobody is at work any more, and the thread does not look busy because of a late event.
        await Expect(ui.Page.Locator(".status")).ToHaveCountAsync(0);
        await Expect(ui.Page.Locator(".thr.on .subs")).ToHaveCountAsync(0);
    }, ids);

    [BrowserFact]
    public Task TheBlockAboveTheSidebarAndTheStatusLine_AgreeOnTheNumber_AlsoWhenOneIsQuietForLong() => Run(async ui =>
    {
        ui.Emit(new { type = "user_input", text = "Two." }, new { type = "agent_turn_start", agent = "MuxAgent" });
        ui.Start("bg1", "CodeAgent", "A");
        ui.Emit(new { type = "delegation", from = "MuxAgent", to = "CodeAgent 2", task = "Waits for its turn.", run = "bg2" });
        ui.Emit(new { type = "stream", text = "Done." }, new { type = "stream_end" }, new { type = "agent_turn_end", tokens = 1500 }, new { type = "prompt", message = "> " });
        // No event of it for three more turns.
        for (int i = 0; i < 3; i++) ui.Turn("Turn " + i, "Yes.");
        await ui.Is("2 | 2 running | CodeAgent:writing, CodeAgent 2:delegated");
        await Expect(ui.Page.Locator(".status")).ToHaveTextAsync("2 sub-agents are at work");
        await Expect(ui.Page.Locator(".thr.on .subs li")).ToHaveCountAsync(2);
        await Expect(ui.Page.Locator(".thr.on .face").First).Not.ToHaveClassAsync(new Regex("is-working"));
        ui.End("bg2", "CodeAgent 2", "", "cancelled");
        await ui.Is("2 | 1 running · 1 done | CodeAgent:writing, CodeAgent 2:stopped");
        await Expect(ui.Page.Locator(".status")).ToHaveTextAsync("1 sub-agent is at work");
    });

    [BrowserFact]
    public Task ABackgroundSubAgent_LeavesTheReplyAndTheTurnAlone() => Run(async ui =>
    {
        ui.Emit(new { type = "user_input", text = "Go." }, new { type = "agent_turn_start", agent = "MuxAgent" });
        ui.Start("bg1", "CodeAgent", "A");
        ui.Emit(new { type = "stream", text = "The first half " }, ui.Sub("bg1", "CodeAgent", "stream", "Noise. "), ui.Sub("bg1", "CodeAgent", "stream_end"),
            new { type = "warning", message = "CodeAgent hit max iterations (8)", origin = "subagent", lane = "sub:CodeAgent", run = "bg1" },
            new { type = "stream", text = "and the second half." });
        await Expect(ui.Page.Locator("[data-mux=msg-agent]")).ToHaveCountAsync(1);
        await Expect(ui.Page.Locator("[data-mux=msg-agent]")).ToContainTextAsync("The first half and the second half.");
        ui.Emit(new { type = "stream_end" }, new { type = "agent_turn_end", tokens = 1500 }, new { type = "prompt", message = "> " });
        // The end of its turn has no name; it is not the end of a turn of the conversation.
        // Its question is answered while the agent itself waits: the thread does not become busy.
        ui.Emit(new { type = "input_request", prompt = "Which file?", origin = "subagent", lane = "sub:CodeAgent", run = "bg1" });
        await Expect(ui.Page.Locator("[data-mux=ask]")).ToBeVisibleAsync();
        ui.Emit(new { type = "user_input", text = "a.txt" });
        await Expect(ui.Page.Locator(".status")).ToHaveTextAsync("1 sub-agent is at work");
        int ends = await ui.Page.Locator(".turn-end").CountAsync();
        ui.Emit(ui.Sub("bg1", "CodeAgent", "stream", "More. "), new { type = "tool_call", agent = "CodeAgent", tool = "read_file", callId = "c1", args = "{}", origin = "subagent", lane = "sub:CodeAgent", run = "bg1" });
        ui.End("bg1", "CodeAgent", "Could not read it.", "failure");
        await ui.Is("1 | 1 failed | CodeAgent:failed");
        Assert.Equal(ends, await ui.Page.Locator(".turn-end").CountAsync());
        Assert.Equal(0, await ui.Page.Locator(".status").CountAsync());
        await Expect(ui.Page.Locator(".sub .mark")).ToHaveClassAsync(new Regex("bad"));
        await ui.Page.Locator(".composer textarea").FillAsync("x");
        await Expect(ui.Page.Locator(".composer .send")).ToHaveAttributeAsync("aria-label", "Send");
    });
}
