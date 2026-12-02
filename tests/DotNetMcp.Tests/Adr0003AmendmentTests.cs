namespace DotNetMcp.Tests;

public class Adr0003AmendmentTests
{
    [Fact]
    public void amendment_3_narrows_the_budget_tool_list_after_the_accepted_section()
    {
        var root = FindRepoRoot();
        var adr = File.ReadAllText(Path.Combine(root, "docs", "adr", "0003-long-running-operations-session-concurrency.md"));
        var decision = adr.IndexOf("## 决策", StringComparison.Ordinal);
        var amendment = adr.IndexOf("## Amendment 3", StringComparison.Ordinal);
        Assert.True(decision >= 0 && amendment > decision);
        var accepted = adr[decision..amendment];
        Assert.Contains("所有工具遵守软性时间预算", accepted, StringComparison.Ordinal);
        Assert.Contains("所有列表型工具必须实现部分结果 + 游标", accepted, StringComparison.Ordinal);
        var added = adr[amendment..];
        Assert.Contains("2026-10-11", added, StringComparison.Ordinal);
        Assert.Contains("project_list_generated_sources", added, StringComparison.Ordinal);
        Assert.Contains("symbol_find_implementations", added, StringComparison.Ordinal);
        Assert.Contains("symbol_find_references", added, StringComparison.Ordinal);
        Assert.Contains("xaml_diagnostics", added, StringComparison.Ordinal);
    }

    [Fact]
    public void readme_soft_budget_paragraph_names_the_unbudgeted_tools()
    {
        var root = FindRepoRoot();
        var readme = File.ReadAllText(Path.Combine(root, "README.md"));
        AssertBudgetSection(readme);
        AssertBudgetSection(readme.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\n", "\r\n", StringComparison.Ordinal));
        Assert.ThrowsAny<Exception>(() => AssertBudgetSection(readme.Replace(
            "## Soft budgets and long-running load", "## Removed section", StringComparison.Ordinal)));
        Assert.ThrowsAny<Exception>(() => AssertBudgetSection(readme.Replace(
            "These run to completion", "`symbol_members` These run to completion", StringComparison.Ordinal)));
    }

    private static void AssertBudgetSection(string readme)
    {
        readme = readme.Replace("\r\n", "\n", StringComparison.Ordinal);
        const string heading = "## Soft budgets and long-running load";
        var start = readme.IndexOf(heading, StringComparison.Ordinal);
        Assert.True(start >= 0, heading);
        var end = readme.IndexOf("\n## ", start + heading.Length, StringComparison.Ordinal);
        Assert.True(end > start);
        var section = readme[start..end];
        Assert.DoesNotContain("List/scan tools honor a soft time budget", section, StringComparison.Ordinal);
        var paragraph = section.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Single(p => p.Contains("These tools stop at the soft budget", StringComparison.Ordinal));
        var unbudgeted = paragraph.IndexOf("These run to completion", StringComparison.Ordinal);
        var resolve = paragraph.IndexOf("`symbol_resolve` uses", StringComparison.Ordinal);
        Assert.True(unbudgeted > 0 && resolve > unbudgeted);
        var limited = paragraph[..unbudgeted];
        var unlimited = paragraph[unbudgeted..resolve];
        foreach (var name in new[] { "project_diagnostics", "xaml_diagnostics", "project_list_dynamic_invocations", "symbol_find_references", "symbol_find_callers" })
        {
            Assert.Contains($"`{name}`", limited, StringComparison.Ordinal);
            Assert.DoesNotContain($"`{name}`", unlimited, StringComparison.Ordinal);
        }
        foreach (var name in new[] { "symbol_members", "symbol_type_hierarchy", "symbol_find_implementations", "project_list_generated_sources", "project_list_generator_diagnostics" })
        {
            Assert.Contains($"`{name}`", unlimited, StringComparison.Ordinal);
            Assert.DoesNotContain($"`{name}`", limited, StringComparison.Ordinal);
        }
        Assert.Contains("nextCursor", limited, StringComparison.Ordinal);
        Assert.Contains("resumes", limited, StringComparison.Ordinal);
        Assert.Contains("SoftBudgetExceeded", paragraph, StringComparison.Ordinal);
        Assert.Contains("not** a keepalive", paragraph, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var candidates = new[]
        {
            Environment.CurrentDirectory,
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..")),
        };
        foreach (var candidate in candidates)
        {
            if (File.Exists(Path.Combine(candidate, "DotNetMcp.slnx")))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("Could not locate the repository root from the test host.");
    }
}
