using System.Text.Json;
using Microsoft.Extensions.AI;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Puppet;
using MuxSwarm.Engine.Speech;

namespace MuxSwarm.Tests.Tests;

/// <summary>Puppet Live (experimental) against a loopback realtime server and a fake desktop: session setup, frames
/// on change with old frames deleted, act -> session -> function output, done, provider error. No real desktop.</summary>
[Collection("ConsoleState")]
public sealed class PuppetLiveTests
{
    private static async Task<(FakeRealtimeServer Srv, RealtimeSession Rt)> Connect()
    {
        var srv = await FakeRealtimeServer.StartAsync();
        var rt = await RealtimeSession.ConnectAsync(
            new RealtimeTarget("Fake", RealtimeProtocol.BuildSocketUri(srv.Endpoint, "gpt-realtime-2.1"), "k", new Dictionary<string, string>()),
            CancellationToken.None);
        return (srv, rt);
    }

    private static PuppetSession Session(FakePuppetHost host) =>
        new(host, new PuppetConfig { MaxEdge = 1280 }, new PuppetGate(0, () => [], _ => false), null) { Sleep = _ => { } };

    [Fact]
    public void SessionUpdate_IsTextOnly_WithActAndDone_AndTheFrameSize()
    {
        var f = PuppetFrame.For(new ScreenRect(0, 0, 2560, 1440), 1280);
        using var d = JsonDocument.Parse(PuppetLive.SessionUpdate(f));
        var s = d.RootElement.GetProperty("session");
        Assert.Equal("text", s.GetProperty("output_modalities")[0].GetString());
        Assert.Equal(JsonValueKind.Null, s.GetProperty("audio").GetProperty("input").GetProperty("turn_detection").ValueKind);
        Assert.Equal(["act", "done"], s.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray());
        Assert.Contains("1280x720", s.GetProperty("instructions").GetString());
    }

    [Fact]
    public void Peek_DoesNotMoveTheStaleGuardBaseline_UntilTheFrameIsSent()
    {
        // The live watcher peeks every 1/fps s; a frame it does not send must not become "what the model saw".
        var host = new FakePuppetHost();
        using var session = Session(host);
        session.Capture();                                            // the model saw Notepad
        host.Front = new PuppetWindow(2, 200, "Save As");             // a dialog takes focus
        var (shot, front) = session.Peek();                           // background frame, not sent (yet)
        var refused = session.ActBatch([new PuppetAction(PuppetActionKind.Type) { Text = "secret plan" }]);
        Assert.False(refused.Steps[0].Done);
        Assert.Contains("window in front changed", refused.Steps[0].Message);
        Assert.Empty(host.Performed);

        session.Saw(shot, front);                                     // now a reply is planned on it: the model has the dialog
        var ok = session.ActBatch([new PuppetAction(PuppetActionKind.Type) { Text = "name" }]);
        Assert.True(ok.Steps[0].Done);
    }

    [Fact]
    public void FrameItem_AndDelete_Shapes()
    {
        using var d = JsonDocument.Parse(PuppetLive.FrameItem("puppet_frame_3", [1, 2], "hello"));
        var item = d.RootElement.GetProperty("item");
        Assert.Equal("puppet_frame_3", item.GetProperty("id").GetString());
        Assert.Equal("input_text", item.GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Equal("data:image/png;base64,AQI=", item.GetProperty("content")[1].GetProperty("image_url").GetString());
        Assert.Contains("\"conversation.item.delete\"", PuppetLive.DeleteItem("x"));
    }

    [Fact]
    public async Task Run_ActsThroughTheSession_SendsFrames_DeletesOld_EndsOnDone()
    {
        var (srv, rt) = await Connect();
        await using var _s = srv;
        await using var _r = rt;
        var host = new FakePuppetHost();
        host.OnPerform = (a, x, y) => { lock (host.Boxes) host.Boxes.Add((x / 2 - 5, y / 2 - 5, 10, 10, 0, 0, 255)); };
        using var session = Session(host);
        var live = new PuppetLive(rt, session, _ => { });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // fps 0.2: the background watcher waits 5 s, so only the frames this test drives are sent.
        var run = live.RunAsync("click the button", fps: 0.2, TimeSpan.FromSeconds(30), cts.Token);

        Assert.Contains("\"act\"", srv.Expect("session.update"));
        var first = srv.Expect("conversation.item.create");
        Assert.Contains("Task: click the button", first);
        Assert.Contains("input_image", first);
        srv.Expect("response.create");

        for (int i = 1; i <= 3; i++)
        {
            await srv.SendAsync(JsonSerializer.Serialize(new
            {
                type = "response.function_call_arguments.done", call_id = "c" + i, name = "act",
                arguments = JsonSerializer.Serialize(new { actions = new object[] { new { type = "click", x = 100 * i, y = 100 } } }),
            }));
            var output = srv.Expect("conversation.item.create");     // function_call_output
            Assert.Contains($"\"call_id\":\"c{i}\"", output);
            Assert.Contains("Done: click", output);
            Assert.Contains("After the actions", srv.Expect("conversation.item.create"));
            if (i >= 2) Assert.Contains($"puppet_frame_{i - 1}", srv.Expect("conversation.item.delete"));   // keep the latest 2
            srv.Expect("response.create");
        }
        Assert.Equal(3, host.Performed.Count);
        await srv.SendAsync("""{"type":"response.function_call_arguments.done","call_id":"d","name":"done","arguments":"{\"summary\":\"Clicked it.\"}"}""");
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(live.Completed);
        Assert.Equal("Clicked it.", live.Outcome);
    }

    [Fact]
    public async Task Run_ABackgroundFrame_DoesNotLetAnOlderReplyActOnANewWindow()
    {
        // The reply was requested on the Notepad frame. A dialog then takes focus and the watcher sends a background
        // frame of it; that reply cannot see it, so its act must be refused as stale (not typed into the dialog).
        var (srv, rt) = await Connect();
        await using var _s = srv;
        await using var _r = rt;
        var host = new FakePuppetHost();
        using var session = Session(host);
        var live = new PuppetLive(rt, session, _ => { });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = live.RunAsync("type the note", fps: 10, TimeSpan.FromSeconds(30), cts.Token);
        srv.Expect("response.create");

        host.Front = new PuppetWindow(2, 200, "Save As");
        lock (host.Boxes) host.Boxes.Add((0, 0, 50, 50, 0, 0, 255));   // the screen changed: a background frame goes out
        var bg = srv.Expect("conversation.item.create");
        Assert.Contains("input_image", bg);

        await srv.SendAsync(JsonSerializer.Serialize(new
        {
            type = "response.function_call_arguments.done", call_id = "c1", name = "act",
            arguments = JsonSerializer.Serialize(new { actions = new object[] { new { type = "type", text = "secret" } } }),
        }));
        string output;
        do output = srv.Expect("conversation.item.create"); while (!output.Contains("\"call_id\":\"c1\""));
        Assert.Contains("window in front changed", output);
        Assert.Empty(host.Performed);
        cts.Cancel();
        try { await run.WaitAsync(TimeSpan.FromSeconds(10)); } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task Run_DeletesOldFrames()
    {
        var (srv, rt) = await Connect();
        await using var _s = srv;
        await using var _r = rt;
        var host = new FakePuppetHost();
        using var session = Session(host);
        var live = new PuppetLive(rt, session, _ => { });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = live.RunAsync("t", fps: 10, TimeSpan.FromSeconds(30), cts.Token);
        srv.Expect("response.create");
        // Make the screen change a few times: the watcher sends a frame each time and deletes beyond KeepFrames.
        var seen = new List<string>();
        var until = DateTime.UtcNow.AddSeconds(15);
        int box = 0;
        while (seen.Count(m => m.Contains("conversation.item.delete")) < 2 && DateTime.UtcNow < until)
        {
            lock (host.Boxes) host.Boxes.Add((box++ * 20 % 1200, 0, 10, 10, 0, 0, 255));
            if (srv.Received.TryTake(out var m, 1000)) seen.Add(m);
            while (srv.Received.TryTake(out var more)) seen.Add(more);
        }
        var deletes = seen.Where(m => m.Contains("conversation.item.delete")).ToList();
        Assert.True(deletes.Count >= 2, "expected old frames to be deleted");
        Assert.Contains("puppet_frame_1", deletes[0]);
        Assert.Contains("puppet_frame_2", deletes[1]);
        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(live.Completed);
        Assert.Equal("cancelled", live.Outcome);
    }

    [Fact]
    public async Task Run_ProviderError_Ends()
    {
        var (srv, rt) = await Connect();
        await using var _s = srv;
        await using var _r = rt;
        using var session = Session(new FakePuppetHost());
        var live = new PuppetLive(rt, session, _ => { });
        var run = live.RunAsync("t", fps: 1, TimeSpan.FromSeconds(30), CancellationToken.None);
        srv.Expect("response.create");
        await srv.SendAsync("""{"type":"error","error":{"code":"invalid_model","message":"image input not supported"}}""");
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(live.Completed);
        Assert.Contains("image input not supported", live.Outcome);
    }

    [Fact]
    public async Task LiveTool_OnlyActsInLiveMode_UnavailableProviderTellsTheAgentToUseStepTools()
    {
        var host = new FakePuppetHost();
        var prior = (PuppetHosts.Override, PuppetCommand.ConnectLive);
        PuppetHosts.Override = _ => host;
        int connects = 0;
        PuppetCommand.ConnectLive = (_, _, _) => { connects++; throw new RealtimeConnectException("Realtime voice is not available from provider 'X'."); };
        try
        {
            var cfg = new AppConfig { Puppet = { Consented = true } };
            Assert.Contains("Puppet is off", await PuppetCommand.RunLiveAsync(cfg, "open the settings", CancellationToken.None));
            PuppetCommand.Run("/puppet", cfg);
            Assert.Contains("live mode is off", await PuppetCommand.RunLiveAsync(cfg, "open the settings", CancellationToken.None));
            Assert.Equal(0, connects);
            PuppetCommand.Run("/puppet live", cfg);
            var live = (AIFunction)Assert.Single(PuppetCommand.Tools(), t => t.Name == "puppet_live");
            var r = (await live.InvokeAsync(new AIFunctionArguments { ["task"] = "open the settings" }))?.ToString();
            Assert.Contains("Puppet live unavailable", r);
            Assert.Contains("puppet_screenshot and puppet_act", r);
            Assert.Equal(1, connects);
            Assert.True(PuppetCommand.IsLive);                       // a failed run leaves Puppet on for the step tools
        }
        finally
        {
            PuppetCommand.Stop("test end");
            (PuppetHosts.Override, PuppetCommand.ConnectLive) = prior;
        }
    }

    [Fact]
    public async Task LiveTool_RunsTheRealtimeLoopOnTheSession_AndReturnsTheOutcome()
    {
        var (srv, rt) = await Connect();
        await using var _s = srv;
        var host = new FakePuppetHost();
        var prior = (PuppetHosts.Override, PuppetCommand.ConnectLive);
        PuppetHosts.Override = _ => host;
        PuppetCommand.ConnectLive = (_, _, _) => Task.FromResult(rt);
        try
        {
            var cfg = new AppConfig { Puppet = { Consented = true, Fps = 0.2 } };
            PuppetCommand.Run("/puppet live", cfg);
            var run = PuppetCommand.RunLiveAsync(cfg, "click the button", CancellationToken.None);
            srv.Expect("session.update");
            Assert.Contains("Task: click the button", srv.Expect("conversation.item.create"));
            srv.Expect("response.create");
            await srv.SendAsync("""{"type":"response.function_call_arguments.done","call_id":"c1","name":"act","arguments":"{\"actions\":[{\"type\":\"keypress\",\"keys\":\"enter\"}]}"}""");
            Assert.Contains("Done: keypress enter", srv.Expect("conversation.item.create"));
            await srv.SendAsync("""{"type":"response.function_call_arguments.done","call_id":"d","name":"done","arguments":"{\"summary\":\"Pressed it.\"}"}""");
            Assert.Equal("Puppet live finished: Pressed it.", await run.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Single(host.Performed);                              // Enter ran with no prompt
        }
        finally
        {
            PuppetCommand.Stop("test end");
            (PuppetHosts.Override, PuppetCommand.ConnectLive) = prior;
        }
    }
}
