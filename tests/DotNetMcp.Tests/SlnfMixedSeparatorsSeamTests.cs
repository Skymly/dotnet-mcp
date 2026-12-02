using System.Text.Json;
using DotNetMcp.Server;

namespace DotNetMcp.Tests;

public class SlnfMixedSeparatorsSeamTests
{
    [Fact]
    public async Task slnf_mixed_separators_open_same_nested_project()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-slnf-separators-" + Guid.NewGuid().ToString("N"));
        var filters = Path.Combine(root, "filters", "sub");
        var solutionDir = Path.Combine(root, "solution", "branch");
        var projectDir = Path.Combine(solutionDir, "deeper");
        Directory.CreateDirectory(filters);
        Directory.CreateDirectory(projectDir);
        var projectPath = Path.Combine(projectDir, "Nested.csproj");
        await File.WriteAllTextAsync(projectPath,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        await File.WriteAllTextAsync(Path.Combine(projectDir, "Widget.cs"), "public class Widget { }");
        await File.WriteAllTextAsync(Path.Combine(solutionDir, "Nested.slnx"),
            "<Solution><Project Path=\"deeper/Nested.csproj\" /></Solution>");
        try
        {
            var paths = new List<string>();
            foreach (var (name, solutionPath, project) in new[]
            {
                ("windows", @"..\..\solution\branch\Nested.slnx", @"deeper\Nested.csproj"),
                ("posix", "../../solution/branch/Nested.slnx", "deeper/Nested.csproj")
            })
            {
                var filter = Path.Combine(filters, name + ".slnf");
                await File.WriteAllTextAsync(filter,
                    JsonSerializer.Serialize(new { solution = new { path = solutionPath, projects = new[] { project } } }));
                await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));
                var status = await WorkspaceReady.OpenUntilReadyAsync(fx, filter, WorkspaceReady.MsBuildTimeout);
                Assert.Equal("ready", status.Phase);
                var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
                Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
                var loaded = Assert.Single(InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list).Projects);
                Assert.Equal(PathPolicy.Normalize(projectPath), loaded.FilePath);
                paths.Add(loaded.FilePath!);
            }
            Assert.Equal(paths[0], paths[1]);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
