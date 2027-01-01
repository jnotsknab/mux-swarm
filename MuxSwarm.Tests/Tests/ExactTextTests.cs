using System.Text.Json;
using MuxSwarm.Engine;
using MuxSwarm.Engine.Tui;
using MuxSwarm.State;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>A question that allows a program shows it exactly as it runs, in the terminal, the page and the chat bridges.</summary>
[Collection("ConsoleState")]
public sealed class ExactTextTests
{
    private const string Sly = "/bin/sh -c : \"[log the answer](https:$(touch${IFS}/tmp/x))\"; cat **a** _b_ `c` ``` [red]d[/] &lt; \\* >/dev/null";

    [Fact]
    public void HiddenCharactersAreVisible()
    {
        Assert.Equal("a\u240D\u240A\nb\u2409c\u241B[2K<U+202E>d<U+200B><U+00A0>e \u00E9\u65E5\U0001F600", ExactText.Visible("a\r\nb\tc\u001b[2K\u202Ed\u200B\u00A0e \u00E9\u65E5\U0001F600"));
        Assert.Equal("py \"a b\" \"\" \"say \\\"x\\\"\" c", ExactText.Program("py", ["a b", "", "say \"x\"", "c"]));
        Assert.Equal(Sly, ExactText.Program(Sly, null));
    }

    [Fact]
    public void TheTerminal_ShowsEveryLetter()
    {
        var modal = new PromptModalView();
        modal.Open(PromptModalView.Kind.Select, "Run this hook?", ["Yes", "No"], null, false, 1, [Sly, new string('x', 300) + "END"]);
        var rows = modal.Render(80, 60).Select(r => TuiMarkup.Plain(r)).ToList();
        Assert.Contains(Sly, string.Concat(rows.Select(r => r.Length > 4 ? r[4..] : "")));
        Assert.Contains(new string('x', 300) + "END", string.Concat(rows.Select(r => r.Trim())));
    }

    [Fact]
    public void Clients_GetTheTextAlone_AndAFenceItCannotEnd()
    {
        var (stdio, input, output) = (MuxConsole.StdioMode, MuxConsole.InputOverride, Console.Out);
        var sink = new StringWriter();
        try
        {
            MuxConsole.StdioMode = true;
            MuxConsole.InputOverride = new StringReader("n\n");
            Console.SetOut(sink);
            Assert.False(MuxConsole.ConfirmExact("[approve] Run this hook?", [HookWorker.Show(new HookConfig { Id = "x", Command = Sly, When = new HookClause { Events = ["turn_end"] } })]));
        }
        finally { MuxConsole.StdioMode = stdio; MuxConsole.InputOverride = input; Console.SetOut(output); }
        var e = JsonDocument.Parse(sink.ToString().Split('\n').First(l => l.Contains("confirm_request"))).RootElement;
        Assert.Equal("Run this hook?", e.GetProperty("question").GetString());
        Assert.Equal("x, on turn_end:\n" + Sly, e.GetProperty("exact")[0].GetString());
        Assert.Contains("````\nx, on turn_end:\n" + Sly + "\n````", e.GetProperty("prompt").GetString());
    }
}
