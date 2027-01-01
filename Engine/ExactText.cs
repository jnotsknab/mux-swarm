using System.Globalization;
using System.Text;

namespace MuxSwarm.Engine;

/// <summary>Text of a program as it runs, for a question that allows it: nothing in it is hidden or drawn as markup.</summary>
internal static class ExactText
{
    /// <summary>
    /// Makes every character visible that would not be seen: line breaks as a symbol (and a real break after it), other control
    /// characters as their symbol, invisible, direction and unusual space characters as <c>&lt;U+202E&gt;</c>.
    /// </summary>
    internal static string Visible(string? text)
    {
        var sb = new StringBuilder();
        foreach (var rune in (text ?? "").EnumerateRunes())
        {
            int c = rune.Value;
            if (c == ' ') sb.Append(' ');
            else if (c == '\n') sb.Append("\u240A\n");
            else if (c < 32) sb.Append((char)(0x2400 + c));
            else if (c == 127) sb.Append('\u2421');
            else if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator)
                sb.Append($"<U+{c:X4}>");
            else sb.Append(rune.ToString());
        }
        return sb.ToString();
    }

    /// <summary>A command with its arguments. With a list each argument is passed as it is, so one with spaces or quotes is shown in quotes.</summary>
    internal static string Program(string command, IEnumerable<string>? args) => Visible(args is null ? command
        : string.Join(' ', args.Prepend(command).Select(a => a.Length > 0 && !a.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'') ? a : "\"" + a.Replace("\"", "\\\"") + "\"")));

    /// <summary>For clients that draw Markdown: each text in a code block that it cannot end itself.</summary>
    internal static string Fenced(IEnumerable<string> texts) => string.Join("\n", texts.Select(t =>
    {
        int longest = 2, run = 0;
        foreach (var c in t) { run = c == '`' ? run + 1 : 0; longest = Math.Max(longest, run); }
        var fence = new string('`', longest + 1);
        return $"{fence}\n{t}\n{fence}";
    }));
}
