using System.Text.RegularExpressions;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// HTML escaping in the web UI: esc() escapes both quotes, so every attr="' + esc(x) + '" site (tool rows,
/// Live Diffs file names and tool names, model ids, catalog names, node graph runs) keeps the value inside the
/// attribute; a source guard stops new attribute sites built from an unescaped value.
/// </summary>
public class WebUiEscapeTests
{
    private static readonly string Html = File.ReadAllText(Path.Combine(RepoRoot(), "Runtime", "mux-web-app", "index.html")).Replace("\r\n", "\n");

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    [Fact]
    public void Esc_EscapesBothQuotes_ForAttributeSites()
    {
        Assert.Contains("function esc(s) { const el = document.createElement('span'); el.textContent = s; return el.innerHTML.replace(/\"/g, '&quot;').replace(/'/g, '&#39;'); }", Html);
        Assert.Contains("const escAttr = esc;", Html);
        // The sites that carried model- or extension-controlled text all go through esc().
        Assert.Contains("'<span class=\"diff-fname\" title=\"' + esc(fileName) + '\">'", Html);
        Assert.Contains("'role=\"option\" data-m=\"' + esc(m) + '\">'", Html);
        Assert.Contains("'<div class=\"mux-cat-item\" data-name=\"' + esc(", Html);
        // The node graph list built its title from a raw URL and its text from a raw label.
        Assert.Contains("'<span class=\"mng-li-name\" title=\"' + window.escHtml(n.url || '') + '\">' + window.escHtml(n.label || n.url || 'Node') + '</span>'", Html);
    }

    [Fact]
    public void JsonHighlighter_AndAutolinks_FollowTheEncodedQuotes()
    {
        // esc() now encodes quotes, so JSON strings arrive delimited by &quot; and links stop before an encoded quote.
        Assert.Contains(".replace(/(&quot;(\\\\u[a-zA-Z0-9]{4}|\\\\[^u]|(?!&quot;)[^\\\\])*?&quot;(\\s*:)?", Html);
        Assert.Contains("if (/^&quot;/.test(match)) cls = /:$/.test(match) ? 'json-key' : 'json-string';", Html);
        // <https://...> (encoded &lt; ... &gt;) still links, without the closing &gt;.
        Assert.Contains("s = s.replace(/(^|&lt;|[^\"';])(https?:\\/\\/(?:(?!&quot;|&#39;|&gt;)[^\\s<])+)/g,", Html);
    }

    [Fact]
    public void NoAttributeIsBuiltFromAnUnescapedDynamicValue()
    {
        // attr="' + X + '" where X is not escaped. Allowed: escapers, CSS.escape (selectors), numbers/indexes,
        // and fixed internal values (class names, setting keys, command constants). New sites must use esc().
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "cls", "style", "i", "o.cmd", "m.cmd", "currentTab", "goalCls", "f", "a.k", "a.d", "d[0]", "a.min", "a.max", "pct",
            "cssq(runId)", "cssq(taskId)", "(t.enabled?'1':'0')", "baseHref.replace(/\"/g, '&quot;')",
        };
        var site = new Regex(@"([\w-]+)=\\?""' *\+ *(.+?) *\+ *'\\?""");
        var bad = new List<string>();
        foreach (var (line, n) in Html.Split('\n').Select((l, i) => (l, i + 1)))
            foreach (Match m in site.Matches(line))
            {
                var x = m.Groups[2].Value.Trim();
                if (Regex.IsMatch(x, @"^(esc|escAttr|escapeHtml|window\.escHtml|encodeURIComponent|CSS\.escape)\(") || allowed.Contains(x)) continue;
                bad.Add($"L{n}: {m.Groups[1].Value}=\"' + {x} + '\"");
            }
        Assert.True(bad.Count == 0, "unescaped attribute values:\n" + string.Join("\n", bad));
    }

    [Fact]
    public void File_EndsWithANewline()
    {
        Assert.EndsWith("<!-- test comment for live diffs -->\n", Html);
    }
}
