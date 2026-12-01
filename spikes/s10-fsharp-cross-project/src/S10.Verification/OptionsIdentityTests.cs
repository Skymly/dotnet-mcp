using FSharp.Compiler.CodeAnalysis;
using FSharp.Compiler.Text;
using Microsoft.FSharp.Control;
using Microsoft.FSharp.Core;
using Xunit.Abstractions;

namespace S10.Verification;

public sealed class OptionsIdentityTests(ITestOutputHelper output)
{
    [Fact]
    public async Task recent_file_results_compare_original_clone_and_other_project()
    {
        var (project, _) = Fixtures.Two.Value;
        var file = Assert.Single(project.Files);
        var host = new FcsHost();
        host.Publish(file.Path, file.Text);
        var original = host.OptionsFor(project);
        var clone = FcsHost.WithReferencedProjects(original, original.ReferencedProjects);
        var other = new FSharpProjectOptions(
            original.ProjectFileName + ".other",
            original.ProjectId,
            original.SourceFiles,
            original.OtherOptions,
            original.ReferencedProjects,
            original.IsIncompleteTypeCheckEnvironment,
            original.UseScriptResolutionRules,
            original.LoadTime,
            original.UnresolvedReferences,
            original.OriginalLoadReferences,
            original.Stamp);
        Assert.NotSame(original, clone);
        Assert.NotSame(original, other);
        var source = SourceText.ofString(file.Text);
        var result = await FSharpAsync.StartAsTask(
            host.Checker.ParseAndCheckFileInProject(file.Path, 1, source, original, null),
            taskCreationOptions: null, cancellationToken: null);
        Assert.True(result.Item2.IsSucceeded);

        bool Recent(FSharpProjectOptions options) =>
            host.Checker.TryGetRecentCheckResultsForFile(
                file.Path, options, FSharpOption<ISourceText>.Some(source), null) is not null;
        var same = Recent(original);
        var structuralClone = Recent(clone);
        var differentProject = Recent(other);
        output.WriteLine($"recent file cache: original={same}, clone={structuralClone}, differentProject={differentProject}");
        Assert.True(same);
        Assert.True(structuralClone);
        Assert.False(differentProject);
    }
}
