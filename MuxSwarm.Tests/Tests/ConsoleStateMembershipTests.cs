using System.Reflection;
using System.Text.RegularExpressions;
using Xunit;

namespace MuxSwarm.Tests.Tests;

/// <summary>
/// Every test class that assigns the process-wide <c>SingleAgentOrchestrator.AgentDef</c> must run in the
/// non-parallel ConsoleState collection; a lone parallel class flakes the others (Linux CI in particular).
/// </summary>
public class ConsoleStateMembershipTests
{
    private static string TestsDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "MuxSwarm.csproj"))) return Path.Combine(d.FullName, "MuxSwarm.Tests", "Tests");
        throw new DirectoryNotFoundException("MuxSwarm.csproj not found above the test output");
    }

    [Fact]
    public void ClassesThatAssignAgentDef_AreInTheConsoleStateCollection()
    {
        var topLevel = new Regex(@"^(?:public|internal)\s+(?:sealed\s+|static\s+|partial\s+)*class\s+(\w+)", RegexOptions.Multiline);
        // A statement, not a string literal (AgentPickerTests asserts on source text that contains one).
        var assign = new Regex(@"^[^""\r\n]*SingleAgentOrchestrator\.AgentDef\s*=(?!=)", RegexOptions.Multiline);
        var writers = new List<string>();
        foreach (var file in Directory.GetFiles(TestsDir(), "*.cs"))
        {
            var src = File.ReadAllText(file);
            var classes = topLevel.Matches(src).Cast<Match>().ToList();
            foreach (Match m in assign.Matches(src))
            {
                var owner = classes.LastOrDefault(c => c.Index < m.Index);
                if (owner != null && !writers.Contains(owner.Groups[1].Value)) writers.Add(owner.Groups[1].Value);
            }
        }
        Assert.Contains("WebUiActiveAgentTests", writers);

        var asm = typeof(ConsoleStateMembershipTests).Assembly;
        var outside = writers.Where(name =>
        {
            var type = asm.GetType("MuxSwarm.Tests.Tests." + name);
            return type == null || !type.GetCustomAttributesData().Any(a =>
                a.AttributeType == typeof(CollectionAttribute) &&
                a.ConstructorArguments.Any(arg => (arg.Value as string) == "ConsoleState"));
        }).ToList();
        Assert.Empty(outside);
    }
}
