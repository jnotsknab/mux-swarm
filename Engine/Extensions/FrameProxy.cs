using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MuxSwarm.Engine.Extensions;

/// <summary>
/// <c>frame/open</c>: show a local program that has its own web page inside a panel. The program listens on 127.0.0.1;
/// this puts it behind a second port on serve's own address, which is another origin, so the framed page cannot read
/// Mux's page. Every request needs a ticket that only signed-in pages receive (it becomes a cookie for that port);
/// the framed page never sees serve's token, and the program's own secret stays here.
/// </summary>
internal static partial class FrameProxy
{
    private sealed class Frame
    {
        internal required string Upstream, Ticket;
        internal required IReadOnlyDictionary<string, string> Headers;
        internal required WebApplication App;
        internal int Port;
    }

    private const int FirstOffset = 10, Slots = 8;   // serve port + 10 to 17: predictable, for tunnels and firewalls
    private static readonly ConcurrentDictionary<string, Frame> Frames = new(StringComparer.Ordinal);
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };

    [GeneratedRegex(@"^http://127\.0\.0\.1:\d{1,5}$")]
    private static partial Regex Local();

    /// <summary>Start (or replace) the frame of <paramref name="extension"/>: its port and ticket.</summary>
    internal static async Task<(int Port, string Ticket)> OpenAsync(string extension, string upstream, IReadOnlyDictionary<string, string> headers,
        string bind, int servePort)
    {
        if (!Local().IsMatch(upstream)) throw new ArgumentException("a framed program must listen on http://127.0.0.1:<port>");
        // One at a time per extension: two at once would each open a port, and only the last one is ever closed.
        var turn = Turns.GetOrAdd(extension, _ => new SemaphoreSlim(1));
        await turn.WaitAsync();
        try
        {
            await CloseNowAsync(extension);
            var ticket = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            string host = bind is "localhost" ? "127.0.0.1" : bind;
            for (int slot = 0; ; slot++)
            {
                int port = slot < Slots && servePort > 0 ? servePort + FirstOffset + slot : 0;
                if (port != 0 && Frames.Values.Any(f => f.Port == port)) continue;
                var builder = WebApplication.CreateSlimBuilder();
                builder.WebHost.UseUrls($"http://{host}:{port}");
                builder.Logging.ClearProviders();
                var app = builder.Build();
                var frame = new Frame { Upstream = upstream, Ticket = ticket, Headers = headers, App = app, Port = port };
                app.UseWebSockets();
                app.Run(context => HandleAsync(context, frame));
                try { await app.StartAsync(); }
                catch (Exception ex) when (port != 0 && ex is (IOException or System.Net.Sockets.SocketException)) { await app.DisposeAsync(); continue; }    // taken or not allowed: try the next one
                frame.Port = new Uri(app.Urls.First()).Port;
                Frames[extension] = frame;
                return (frame.Port, ticket);
            }
        }
        finally { turn.Release(); }
    }

    internal static async Task CloseAsync(string extension)
    {
        var turn = Turns.GetOrAdd(extension, _ => new SemaphoreSlim(1));
        await turn.WaitAsync();
        try { await CloseNowAsync(extension); }
        finally { turn.Release(); }
    }

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Turns = new(StringComparer.Ordinal);

    private static async Task CloseNowAsync(string extension)
    {
        if (!Frames.TryRemove(extension, out var frame)) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await frame.App.StopAsync(limit.Token); } catch (OperationCanceledException) { }
        await frame.App.DisposeAsync();
    }

    private static string CookieName(Frame f) => "mux_frame_" + f.Port;

    private static bool Same(string? given, string want) => given is not null
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(want));

    private static async Task HandleAsync(HttpContext context, Frame f)
    {
        const string enter = "/~mux/";
        var request = context.Request;
        var path = request.Path.Value ?? "/";
        if (path.StartsWith(enter, StringComparison.Ordinal))
        {
            if (!Same(path[enter.Length..], f.Ticket)) { context.Response.StatusCode = 403; return; }
            context.Response.Cookies.Append(CookieName(f), f.Ticket, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/" });
            var to = request.Query["to"].ToString();
            context.Response.Redirect(to.StartsWith('/') && !to.StartsWith("//", StringComparison.Ordinal) && !to.Contains('\\') && !to.Any(char.IsControl) ? to : "/");
            return;
        }
        if (!Same(request.Cookies[CookieName(f)], f.Ticket))
        {
            context.Response.StatusCode = 401;
            await context.Response.WriteAsync("Open this from its panel in Mux.");
            return;
        }
        var url = f.Upstream + (request.PathBase + request.Path).ToUriComponent() + request.QueryString.ToUriComponent();
        // The program gets its own cookies, not the ticket, plus what the extension set for it.
        var cookies = request.Cookies.Where(c => !c.Key.StartsWith("mux_", StringComparison.Ordinal)).Select(c => $"{c.Key}={c.Value}").ToList();
        if (f.Headers.TryGetValue("Cookie", out var own)) cookies.Add(own);
        try
        {
            if (context.WebSockets.IsWebSocketRequest) await SocketAsync(context, f, "ws" + url[4..], cookies);
            else await PageAsync(context, f, url, cookies);
        }
        catch (Exception ex) when (ex is HttpRequestException or WebSocketException && !context.Response.HasStarted) { context.Response.StatusCode = 502; }
        catch (OperationCanceledException) { }
    }

    private static async Task PageAsync(HttpContext context, Frame f, string url, List<string> cookies)
    {
        using var message = new HttpRequestMessage(new HttpMethod(context.Request.Method), url);
        if (context.Request.ContentLength is > 0 || context.Request.Headers.TransferEncoding.Count > 0) message.Content = new StreamContent(context.Request.Body);
        foreach (var h in context.Request.Headers)
            if (!ServeThreads.HopHeaders.Contains(h.Key) && !h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                && !message.Headers.TryAddWithoutValidation(h.Key, h.Value.ToArray()))
                message.Content?.Headers.TryAddWithoutValidation(h.Key, h.Value.ToArray());
        message.Headers.Host = context.Request.Host.Value;
        foreach (var (k, v) in f.Headers) if (k != "Cookie") message.Headers.TryAddWithoutValidation(k, v);
        if (cookies.Count > 0) message.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies));
        using var answer = await Http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        context.Response.StatusCode = (int)answer.StatusCode;
        foreach (var h in answer.Headers.Concat(answer.Content.Headers))
            if (!ServeThreads.HopHeaders.Contains(h.Key)) context.Response.Headers[h.Key] = h.Value.ToArray();
        await answer.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
    }

    private static async Task SocketAsync(HttpContext context, Frame f, string url, List<string> cookies)
    {
        using var up = new ClientWebSocket();
        up.Options.Proxy = null;
        foreach (var p in context.WebSockets.WebSocketRequestedProtocols) up.Options.AddSubProtocol(p);
        up.Options.SetRequestHeader("Host", context.Request.Host.Value);
        if (context.Request.Headers.Origin.ToString() is { Length: > 0 } origin) up.Options.SetRequestHeader("Origin", origin);
        foreach (var (k, v) in f.Headers) if (k != "Cookie") up.Options.SetRequestHeader(k, v);
        if (cookies.Count > 0) up.Options.SetRequestHeader("Cookie", string.Join("; ", cookies));
        await up.ConnectAsync(new Uri(url), context.RequestAborted);
        using var down = await context.WebSockets.AcceptWebSocketAsync(up.SubProtocol);
        await ServeThreads.BridgeAsync(down, up, context.RequestAborted);
    }
}
