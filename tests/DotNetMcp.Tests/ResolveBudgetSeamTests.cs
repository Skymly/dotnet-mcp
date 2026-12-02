using DotNetMcp.Core;
using DotNetMcp.Server;

namespace DotNetMcp.Tests;

public class ResolveBudgetSeamTests
{
    [Fact]
    public async Task zero_budget_never_returns_fsharp_or_scoped_roslyn_success()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-resolve-budget-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var solution = Path.Combine(root, "Mixed.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithFsharpSymbols(root),
                softBudgetOptions: new SoftBudgetOptions { SingleProjectCompile = TimeSpan.Zero });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution, WorkspaceReady.MsBuildTimeout);
            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list).Projects;
            var fs = Assert.Single(projects, p => p.Language == "fsharp");
            var cs = Assert.Single(projects, p => p.Language == "csharp");
            foreach (var (name, id) in new[]
            {
                ("FsLib.Widget.ping", (string?)null),
                ("FsLib.Widget.ping", fs.ProjectId),
                ("CsLib.Caller", cs.ProjectId),
            })
            {
                var arguments = new Dictionary<string, object?> { ["name"] = name };
                if (id is not null) arguments["projectId"] = id;
                var result = await fx.Client.CallToolAsync("symbol_resolve", arguments);
                Assert.True(result.IsError is true, InProcessMcpFixture.TextOf(result));
                var error = InProcessMcpFixture.Deserialize<PolicyErrorDto>(result);
                Assert.Equal("SoftBudgetExceeded", error.Error);
                Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<SymbolResolveResultDto>>(error.Candidates));
                var incomplete = Assert.IsAssignableFrom<IReadOnlyList<string>>(error.IncompleteProjectIds);
                Assert.Equal(id is null ? projects.Select(p => p.ProjectId).Order().ToArray() : [id], incomplete.Order());
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
