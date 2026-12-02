using System.Text.RegularExpressions;

namespace DotNetMcp.Tests;

/// <summary>
/// Conventions of the GitHub workflows and the Dependabot configuration that nothing else enforces: every action
/// is pinned to a commit SHA, every workflow starts from a read-only token, CodeQL keeps the job name that branch
/// protection will refer to, and Dependabot leaves test material alone and keeps package families together.
/// </summary>
public partial class WorkflowSeamTests
{
    [Fact]
    public void every_action_is_pinned_to_a_commit_sha_with_a_version_comment()
    {
        var uses = WorkflowFiles()
            .SelectMany(file => File.ReadAllLines(file)
                .Select((text, index) => (File: Path.GetFileName(file), Line: index + 1, Text: text))
                .Where(static l => UsesLine().IsMatch(l.Text)))
            .ToArray();
        Assert.NotEmpty(uses);

        foreach (var (file, line, text) in uses)
        {
            var match = UsesLine().Match(text);
            var action = match.Groups["action"].Value;
            if (action.StartsWith("./", StringComparison.Ordinal) || action.StartsWith("docker://", StringComparison.Ordinal))
            {
                continue;
            }

            Assert.True(
                Regex.IsMatch(match.Groups["ref"].Value, "^[0-9a-f]{40}$"),
                $"{file}:{line} pins {action} to '{match.Groups["ref"].Value}', not a 40-character commit SHA.");
            Assert.True(
                Regex.IsMatch(match.Groups["comment"].Value, @"^v\d+\.\d+(\.\d+)?\b"),
                $"{file}:{line} pins {action} to a SHA but has no '# vX.Y.Z' comment saying which release it is.");
        }
    }

    [Fact]
    public void every_workflow_declares_top_level_permissions()
    {
        foreach (var file in WorkflowFiles())
        {
            Assert.True(
                File.ReadAllLines(file).Any(static line => line.StartsWith("permissions:", StringComparison.Ordinal)),
                $"{Path.GetFileName(file)} has no top-level permissions block, so jobs get the repository default token.");
        }
    }

    [Fact]
    public void workflows_grant_only_the_expected_permissions_at_each_scope()
    {
        var ci = File.ReadAllText(Path.Combine(WorkflowsDirectory(), "ci.yml"));
        var codeql = File.ReadAllText(Path.Combine(WorkflowsDirectory(), "codeql.yml"));
        var release = File.ReadAllText(Path.Combine(WorkflowsDirectory(), "release.yml"));
        AssertPermissions(ci, ["contents=read"], "build-and-test", null);
        AssertPermissions(codeql, ["contents=read"], "analyze",
            ["contents=read", "security-events=write", "actions=read"]);
        AssertPermissions(release, ["contents=write", "id-token=write"], "publish", null);
        Assert.ThrowsAny<Exception>(() => AssertPermissions(
            ci.Replace("  contents: read", "  contents: write", StringComparison.Ordinal),
            ["contents=read"], "build-and-test", null));
        Assert.ThrowsAny<Exception>(() => AssertPermissions(
            ci.Replace("  build-and-test:", "  build-and-test:\n    permissions:\n      actions: write", StringComparison.Ordinal),
            ["contents=read"], "build-and-test", null));
        Assert.ThrowsAny<Exception>(() => AssertPermissions(
            ci.Replace("  build-and-test:", "  build-and-test:\n    permissions: write-all", StringComparison.Ordinal),
            ["contents=read"], "build-and-test", null));
        AssertPermissions(ci.Replace("  build-and-test:",
            "  build-and-test:\n    run: >-\n      permissions:\n        contents: write", StringComparison.Ordinal),
            ["contents=read"], "build-and-test", null);
    }

    private static void AssertPermissions(string text, string[] top, string job, string[]? jobPermissions)
    {
        var lines = StructuralLines(text);
        var jobs = new Dictionary<string, string[]?>(StringComparer.Ordinal);
        string[]? root = null;
        string? currentJob = null;
        var inJobs = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var (indent, content) = lines[i];
            if (indent == 0)
            {
                inJobs = content == "jobs:";
                currentJob = null;
                if (content.StartsWith("permissions:", StringComparison.Ordinal))
                {
                    Assert.Equal("permissions:", content);
                    Assert.Null(root);
                    root = ReadPermissionMap(lines, ref i, 2);
                }
            }
            else if (inJobs && indent == 2 && content.EndsWith(':'))
            {
                currentJob = content[..^1];
                jobs.Add(currentJob, null);
            }
            else if (inJobs && indent == 4 && content.StartsWith("permissions:", StringComparison.Ordinal))
            {
                Assert.Equal("permissions:", content);
                Assert.NotNull(currentJob);
                Assert.Null(jobs[currentJob]);
                jobs[currentJob] = ReadPermissionMap(lines, ref i, 6);
            }
        }
        Assert.NotNull(root);
        Assert.Equal(top.OrderBy(x => x, StringComparer.Ordinal), root.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(new[] { job }, jobs.Keys.OrderBy(x => x, StringComparer.Ordinal));
        if (jobPermissions is null)
            Assert.Null(jobs[job]);
        else
        {
            Assert.NotNull(jobs[job]);
            Assert.Equal(jobPermissions.OrderBy(x => x, StringComparer.Ordinal),
                jobs[job]!.OrderBy(x => x, StringComparer.Ordinal));
        }
    }

    private static string[] ReadPermissionMap(List<(int Indent, string Content)> lines, ref int index, int indent)
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        while (index + 1 < lines.Count && lines[index + 1].Indent >= indent)
        {
            var line = lines[++index];
            Assert.Equal(indent, line.Indent);
            var match = Regex.Match(line.Content, @"^([a-z-]+):\s*(read|write|none)\s*(?:#.*)?$");
            Assert.True(match.Success, $"Invalid permission: {line.Content}");
            entries.Add(match.Groups[1].Value, match.Groups[2].Value);
        }
        Assert.NotEmpty(entries);
        return entries.Select(entry => $"{entry.Key}={entry.Value}").ToArray();
    }

    private static List<(int Indent, string Content)> StructuralLines(string text)
    {
        var result = new List<(int, string)>();
        int? scalarIndent = null;
        foreach (var line in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var content = line.Trim();
            if (content.Length == 0 || content.StartsWith('#')) continue;
            var indent = line.Length - line.TrimStart(' ').Length;
            if (scalarIndent is not null && indent > scalarIndent.Value) continue;
            scalarIndent = null;
            result.Add((indent, content));
            if (Regex.IsMatch(content, @":\s*[|>][+-]?[0-9]?\s*(?:#.*)?$"))
                scalarIndent = indent;
        }
        return result;
    }

    [Fact]
    public void codeql_workflow_keeps_the_job_name_and_skips_test_material_without_filtering_pull_requests()
    {
        var lines = File.ReadAllLines(Path.Combine(WorkflowsDirectory(), "codeql.yml"));

        // Branch protection refers to the job name. Renaming it silently removes the required check.
        Assert.Contains("    name: CodeQL", lines);
        Assert.Contains(lines, static line => line.Trim() == "languages: csharp");
        Assert.Contains(lines, static line => line.Trim() == "build-mode: none");

        var ignored = lines
            .SkipWhile(static line => line.Trim() != "paths-ignore:")
            .Skip(1)
            .TakeWhile(static line => line.Trim().StartsWith("- ", StringComparison.Ordinal))
            .Select(static line => line.Trim()[2..])
            .ToArray();
        Assert.Contains("tests/fixtures", ignored);
        Assert.Contains("spikes", ignored);

        // A required check that is skipped for some pull requests blocks them forever.
        var triggers = TopLevelSection(lines, "on:");
        Assert.DoesNotContain(triggers, static line => line.Trim().StartsWith("paths", StringComparison.Ordinal));
        Assert.Contains(triggers, static line => line.Trim() == "pull_request:");
    }

    [Fact]
    public void dependabot_updates_nuget_and_actions_without_touching_test_material()
    {
        var text = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "dependabot.yml"));
        var lines = text.Split('\n').Select(static line => line.Trim()).ToArray();

        Assert.Contains("- package-ecosystem: nuget", lines);
        Assert.Contains("- package-ecosystem: github-actions", lines);

        // Fixtures and spikes pin their own versions on purpose.
        Assert.Contains("- \"tests/fixtures/**\"", lines);
        Assert.Contains("- \"spikes/**\"", lines);

        // Packages of one family must move together (see CentralPackageSeamTests).
        Assert.Contains("- \"Microsoft.CodeAnalysis*\"", lines);
        Assert.Contains("- \"ModelContextProtocol*\"", lines);
        Assert.Contains("- \"Microsoft.Extensions.*\"", lines);

        // Until #498 is resolved, 1.10 and later fail the build with MSBL001.
        Assert.Contains("- dependency-name: \"Microsoft.Build.Locator\"", lines);
    }

    private static string WorkflowsDirectory() => Path.Combine(FindRepoRoot(), ".github", "workflows");

    private static string[] WorkflowFiles()
    {
        var files = Directory.GetFiles(WorkflowsDirectory(), "*.yml");
        Assert.NotEmpty(files);
        return files;
    }

    /// <summary>The indented lines under a top-level key such as <c>on:</c>.</summary>
    private static string[] TopLevelSection(string[] lines, string key)
    {
        var start = Array.FindIndex(lines, line => line == key);
        Assert.True(start >= 0, $"No top-level '{key}' in the workflow.");
        return lines.Skip(start + 1).TakeWhile(static line => line.Length == 0 || char.IsWhiteSpace(line[0])).ToArray();
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DotNetMcp.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate the repository root from the test host.");
    }

    [GeneratedRegex(@"^\s*(-\s+)?uses:\s*(?<action>[^@\s]+)@(?<ref>[^\s#]+)\s*(#\s*(?<comment>.*))?$")]
    private static partial Regex UsesLine();
}
