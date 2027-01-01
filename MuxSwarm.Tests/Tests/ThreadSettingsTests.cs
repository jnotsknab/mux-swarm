using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>A thread is a process of its own: what is changed for its agent in the main one must reach its next session.
/// Server, thread and the model's answers are real processes and requests.</summary>
public sealed class ThreadSettingsTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("mux-thread-settings-").FullName;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(90) };
    private readonly ConcurrentQueue<(string Said, string Model, string[] Tools)> _asked = new();
    private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebApplication _model = null!;
    private Process? _mux;

    public async Task InitializeAsync()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        _model = b.Build();
        _model.MapPost("/v1/chat/completions", Answer);
        await _model.StartAsync();
    }

    public async Task DisposeAsync()
    {
        _answer.TrySetResult();
        try { _mux?.Kill(entireProcessTree: true); _mux?.WaitForExit(5000); } catch (InvalidOperationException) { }
        _mux?.Dispose();
        _http.Dispose();
        await _model.DisposeAsync();
        try { Directory.Delete(_root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Takes down what it was asked and with which tools. The answer to "wait" comes when the test says so.</summary>
    private async Task Answer(HttpContext c)
    {
        using var body = await JsonDocument.ParseAsync(c.Request.Body);
        var root = body.RootElement;
        var last = root.GetProperty("messages").EnumerateArray().Last(m => m.GetProperty("role").GetString() == "user").GetProperty("content").ToString();
        var tools = root.TryGetProperty("tools", out var t) ? t.EnumerateArray().Select(f => f.GetProperty("function").GetProperty("name").GetString()!).ToArray() : [];
        _asked.Enqueue((last, root.GetProperty("model").GetString()!, tools));
        if (last.Contains("wait")) await _answer.Task;
        if (!root.TryGetProperty("stream", out var stream) || !stream.GetBoolean())
        {
            await c.Response.WriteAsJsonAsync(new { id = "x", @object = "chat.completion", created = 1, model = "m", choices = new[] { new { index = 0, message = new { role = "assistant", content = "Done." }, finish_reason = "stop" } } });
            return;
        }
        c.Response.ContentType = "text/event-stream";
        foreach (var (delta, end) in new[] { ((object)new { role = "assistant", content = "The whole answer." }, (string?)null), (new { }, "stop") })
            await c.Response.WriteAsync("data: " + JsonSerializer.Serialize(new { id = "x", @object = "chat.completion.chunk", created = 1, model = "m", choices = new[] { new { index = 0, delta, finish_reason = end } } }) + "\n\n");
        await c.Response.WriteAsync("data: [DONE]\n\n");
    }

    [Theory]
    [InlineData("Other", true)]
    [InlineData("Other", false)]
    [InlineData("Lead", false)]
    public async Task GiveItTheTools_ReachesTheNextSessionOfAnOpenThread(string agent, bool extensionsOn)
    {
        var url = await Start(extensionsOn);
        var made = await _http.PostAsync(url + "/api/threads", Json(new { agent }));
        var text = await made.Content.ReadAsStringAsync();
        Assert.True(made.IsSuccessStatusCode, text);
        var id = JsonDocument.Parse(text).RootElement.GetProperty("thread").GetProperty("id").GetString();
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"{url.Replace("http", "ws")}/ws?thread={id}&replay=0"), CancellationToken.None);
        var said = Listen(ws);
        Task Say(string line) => ws.SendAsync(Encoding.UTF8.GetBytes(line), WebSocketMessageType.Text, true, CancellationToken.None);
        async Task<(string Said, string Model, string[] Tools)> Asked(string word)
        {
            await Until(() => _asked.Any(a => a.Said.Contains(word)), () => $"the model was not asked \"{word}\":\n" + Text(said));
            return _asked.First(a => a.Said.Contains(word));
        }

        await Say("first, wait");
        var first = await Asked("first, wait");
        Assert.DoesNotContain("app_open", first.Tools);
        // The button and a new model, both in the main process, while the thread is in the middle of a turn.
        var on = await _http.PostAsync(url + "/api/extensions-on", Json(new { agent }));
        Assert.True(on.IsSuccessStatusCode, await on.Content.ReadAsStringAsync());
        var swarm = Path.Combine(_root, "Swarm.json");
        File.WriteAllText(swarm, File.ReadAllText(swarm).Replace("model-one", "model-two"));
        _answer.SetResult();
        await Until(() => Text(said).Contains("The whole answer."), () => "the running turn was lost:\n" + Text(said));

        await Say("/qc");
        await Until(async () => (await _http.GetStringAsync($"{url}/api/status?thread={id}")).Contains("\"interactive\""), () => "the session did not end:\n" + Text(said));
        await Say("/agent");
        await Say("second");
        var second = await Asked("second");
        Assert.Contains("app_open", second.Tools);
        Assert.Contains("ui_layout", second.Tools);
        Assert.Equal(("model-one", "model-two"), (first.Model, second.Model));
    }

    private async Task<string> Start(bool extensionsOn)
    {
        string config = Path.Combine(_root, "Config.json"), swarm = Path.Combine(_root, "Swarm.json");
        var model = _model.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        File.WriteAllText(config, JsonSerializer.Serialize(new
        {
            setupCompleted = true, serveAddress = "127.0.0.1", filesystem = new { sandboxPath = _root, allowedPaths = new[] { _root } }, extensions = new { enabled = extensionsOn },
            llmProviders = new[] { new { name = "none", enabled = true, endpoint = model + "/v1", apiKeyEnvVar = "MUX_TEST_KEY" } },
        }));
        // As /setup writes it: the default agent stands in both places.
        object Agent(string name) => new { name, description = name, model = "model-one", mcpServers = new[] { "Shell" } };
        File.WriteAllText(swarm, JsonSerializer.Serialize(new { singleAgent = Agent("Lead"), orchestrator = new { model = "model-one" }, agents = new[] { Agent("Lead"), Agent("Other") } }));
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["MUX_TEST_KEY"] = "none";
        foreach (var a in new[] { typeof(App).Assembly.Location, "--cfg", config, "--swarmcfg", swarm, "--serve", port.ToString() }) start.ArgumentList.Add(a);
        _mux = Process.Start(start)!;
        _mux.OutputDataReceived += (_, _) => { };
        _mux.ErrorDataReceived += (_, _) => { };
        _mux.BeginOutputReadLine();
        _mux.BeginErrorReadLine();
        var url = $"http://127.0.0.1:{port}";
        await Until(async () => (await _http.GetAsync(url + "/api/health")).IsSuccessStatusCode, () => "the server did not start");
        return url;
    }

    private static StringContent Json(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");
    private static string Text(StringBuilder said) { lock (said) return said.ToString(Math.Max(0, said.Length - 3000), Math.Min(said.Length, 3000)); }

    private static StringBuilder Listen(ClientWebSocket ws)
    {
        var said = new StringBuilder();
        _ = Task.Run(async () =>
        {
            var buffer = new byte[16 * 1024];
            try
            {
                while (ws.State == WebSocketState.Open)
                {
                    var r = await ws.ReceiveAsync(buffer, CancellationToken.None);
                    lock (said) said.Append(Encoding.UTF8.GetString(buffer, 0, r.Count));
                }
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException) { }
        });
        return said;
    }

    private static Task Until(Func<bool> done, Func<string> otherwise) => Until(() => Task.FromResult(done()), otherwise);
    private static async Task Until(Func<Task<bool>> done, Func<string> otherwise)
    {
        for (var end = DateTime.UtcNow.AddSeconds(45); DateTime.UtcNow < end; await Task.Delay(200))
            try { if (await done()) return; }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
        Assert.Fail(otherwise());
    }
}
