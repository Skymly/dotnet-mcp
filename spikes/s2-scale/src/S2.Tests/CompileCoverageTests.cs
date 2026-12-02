using Microsoft.CodeAnalysis;
using Xunit;

namespace S2.Tests;

public class CompileCoverageTests
{
    [Fact]
    public async Task sample_and_remainder_together_visit_each_project_once()
    {
        using var workspace = new AdhocWorkspace();
        var graph = workspace.CurrentSolution;
        foreach (var name in new[] { "Z", "A", "B" })
        {
            graph = graph.AddProject(ProjectId.CreateNewId(), name, name, LanguageNames.CSharp);
        }

        var result = await Bench.Program.MeasureCompileAsync(graph, sampleSize: 1);
        Assert.Equal("A", Assert.Single(result.SampleProjectTimesMs).Name);
        Assert.Equal(3, result.ProjectCount);
        Assert.Equal(graph.ProjectIds.Select(id => id.Id).Order(), result.Visits.Select(v => v.ProjectId).Order());
    }
}
