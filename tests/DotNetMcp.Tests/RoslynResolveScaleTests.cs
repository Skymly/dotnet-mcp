using DotNetMcp.Core;
using DotNetMcp.Server;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Tests;

/// <summary>
/// Issue #550: an unscoped <c>symbol_resolve</c> must not compile every project
/// unit of a large workspace. Cold projects are classified through the source
/// declaration index first; only candidates are compiled.
/// </summary>
public class RoslynResolveScaleTests
{
    private const int ProjectCount = 15;
    private const int TargetIndex = 11;

    [Fact]
    public async Task resolve_skips_cold_projects_without_the_declared_name()
    {
        using var workspace = CreateManyProjectWorkspace();
        using var session = new CountingSession(workspace.CurrentSolution);
        var adapter = new RoslynLanguageAdapter(new GeneratorQueryService());
        var target = workspace.CurrentSolution.Projects.Single(p => p.Name == $"Lib{TargetIndex}");

        var (success, error) = await adapter.ResolveByNameAsync(session, "UniqueMarker");

        Assert.Null(error);
        Assert.NotNull(success);
        Assert.Equal(target.Id.Id.ToString("D"), success!.Summary.ProjectId);
        var compiled = Assert.Single(session.CompiledIds);
        Assert.Equal(target.Id, compiled);
    }

    [Fact]
    public async Task resolve_absent_bare_name_rules_out_everything_without_compiling()
    {
        using var workspace = CreateManyProjectWorkspace();
        using var session = new CountingSession(workspace.CurrentSolution);
        var adapter = new RoslynLanguageAdapter(new GeneratorQueryService());

        var (success, error) = await adapter.ResolveByNameAsync(session, "AbsentName");

        Assert.Null(success);
        Assert.IsType<SymbolNotFoundError>(error);
        Assert.Empty(session.CompiledIds);
    }

    [Fact]
    public async Task resolve_member_name_gates_to_the_declaring_project()
    {
        using var workspace = CreateManyProjectWorkspace();
        using var session = new CountingSession(workspace.CurrentSolution);
        var adapter = new RoslynLanguageAdapter(new GeneratorQueryService());
        var target = workspace.CurrentSolution.Projects.Single(p => p.Name == $"Lib{TargetIndex}");

        var (success, error) = await adapter.ResolveByNameAsync(session, "UniqueMarker.Reset");

        Assert.Null(error);
        Assert.NotNull(success);
        Assert.Equal("Reset", success!.Summary.DisplayName);
        Assert.Equal(target.Id.Id.ToString("D"), success.Summary.ProjectId);
        var compiled = Assert.Single(session.CompiledIds);
        Assert.Equal(target.Id, compiled);
    }

    [Fact]
    public async Task resolve_dotted_absent_name_still_scans_for_metadata_hits()
    {
        using var workspace = CreateManyProjectWorkspace();
        using var session = new CountingSession(workspace.CurrentSolution);
        var adapter = new RoslynLanguageAdapter(new GeneratorQueryService());

        var (_, error) = await adapter.ResolveByNameAsync(session, "Missing.Name");

        Assert.IsType<SymbolNotFoundError>(error);
        Assert.Equal(ProjectCount, session.CompiledIds.Count);
    }

    [Fact]
    public async Task resolve_generated_symbol_stays_candidate_in_analyzer_project()
    {
        using var workspace = CreateGeneratorWorkspace();
        using var session = new CountingSession(workspace.CurrentSolution);
        var adapter = new RoslynLanguageAdapter(new GeneratorQueryService());

        var (success, error) = await adapter.ResolveByNameAsync(session, "CustomMarker");

        Assert.Null(error);
        Assert.NotNull(success);
        Assert.Equal("CustomMarker", success!.Summary.DisplayName);
    }

    [Fact]
    public async Task resolve_budget_timeout_names_the_found_candidate_projectId()
    {
        using var workspace = CreateTwoMainWorkspace();
        var loaded = new LoadedSolution(workspace, workspace.CurrentSolution, warnings: []);
        var lru = new CompilationLru(50);
        using var session = new WorkspaceSession(loaded, epoch: 1, compilationLru: lru);
        var libA = workspace.CurrentSolution.Projects.Single(p => p.Name == "LibA");
        await session.GetCompilationAsync(libA.Id);

        var adapter = new RoslynLanguageAdapter(
            new GeneratorQueryService(),
            new SoftBudgetOptions { SingleProjectCompile = TimeSpan.Zero });

        var (success, error) = await adapter.ResolveByNameAsync(session, "Marker");

        Assert.Null(success);
        var budget = Assert.IsType<SoftBudgetExceededError>(error);
        Assert.Contains(libA.Id.Id.ToString("D"), budget.Message, StringComparison.Ordinal);
        Assert.Contains(libA.Id.Id.ToString("D"), budget.SuggestedAction, StringComparison.Ordinal);
    }

    [Fact]
    public async Task resolve_budget_timeout_without_match_names_unscanned_projects()
    {
        using var workspace = CreateManyProjectWorkspace();
        using var session = new CountingSession(workspace.CurrentSolution);
        var adapter = new RoslynLanguageAdapter(
            new GeneratorQueryService(),
            new SoftBudgetOptions { SingleProjectCompile = TimeSpan.Zero });

        var (_, error) = await adapter.ResolveByNameAsync(session, "AbsentName");

        var budget = Assert.IsType<SoftBudgetExceededError>(error);
        Assert.Contains("not scanned", budget.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Widget", "Widget")]
    [InlineData("Lib.Widget", "Widget")]
    [InlineData("Widget.M", "M")]
    [InlineData("Lib.Widget.O(int)", "O")]
    [InlineData("Lib.Widget.M()", "M")]
    [InlineData("Ns.Type`1", "Type")]
    [InlineData("Ns.Type<T>", "Type")]
    [InlineData("A.B.C", "C")]
    [InlineData("1bad", null)]
    [InlineData("Ns.Type<>", "Type")]
    [InlineData("  ", null)]
    [InlineData("", null)]
    public void simple_name_extracts_the_trailing_identifier(string query, string? expected) =>
        Assert.Equal(expected, ResolveScanGate.SimpleName(query));

    private static AdhocWorkspace CreateManyProjectWorkspace()
    {
        var workspace = new AdhocWorkspace();
        var mscorlib = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var solution = workspace.CurrentSolution;
        for (var i = 0; i < ProjectCount; i++)
        {
            var projectId = ProjectId.CreateNewId();
            solution = solution.AddProject(ProjectInfo.Create(
                projectId, VersionStamp.Create(), $"Lib{i}", $"Lib{i}", LanguageNames.CSharp));
            var source = i == TargetIndex
                ? "namespace Lib; public class UniqueMarker { public void Reset() {} }"
                : $"namespace Lib; public class Other{i} {{}}";
            solution = solution.AddDocument(
                DocumentId.CreateNewId(projectId), $"Doc{i}.cs", SourceText.From(source));
            solution = solution.AddMetadataReference(projectId, mscorlib);
            solution = solution.WithProjectCompilationOptions(
                projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        }

        Assert.True(workspace.TryApplyChanges(solution));
        return workspace;
    }

    private static AdhocWorkspace CreateTwoMainWorkspace()
    {
        var workspace = new AdhocWorkspace();
        var alphaId = ProjectId.CreateNewId();
        var betaId = ProjectId.CreateNewId();
        var mscorlib = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(alphaId, VersionStamp.Create(), "LibA", "LibA", LanguageNames.CSharp))
            .AddProject(ProjectInfo.Create(betaId, VersionStamp.Create(), "LibB", "LibB", LanguageNames.CSharp));
        solution = solution.AddDocument(DocumentId.CreateNewId(alphaId), "Marker.cs", SourceText.From("public class Marker {}"));
        solution = solution.AddDocument(DocumentId.CreateNewId(betaId), "Marker.cs", SourceText.From("public class Marker {}"));
        solution = solution.AddMetadataReference(alphaId, mscorlib);
        solution = solution.AddMetadataReference(betaId, mscorlib);
        solution = solution.WithProjectCompilationOptions(alphaId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        solution = solution.WithProjectCompilationOptions(betaId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.True(workspace.TryApplyChanges(solution));
        return workspace;
    }

    private static AdhocWorkspace CreateGeneratorWorkspace()
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var docId = DocumentId.CreateNewId(projectId);
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
            projectId,
            VersionStamp.Create(),
            "GeneratorHost",
            "GeneratorHost",
            LanguageNames.CSharp,
            filePath: @"C:\fake\GeneratorHost.csproj"));
        const string source = """
            namespace GeneratorHost;
            public static class Host { public static string Name => "host"; }
            public partial class PartialThing { public string Format() => "hw"; }
            """;
        solution = solution.AddDocument(docId, "Host.cs", SourceText.From(source), filePath: @"C:\fake\Host.cs");
        solution = solution.WithProjectCompilationOptions(
            projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        solution = solution.AddMetadataReference(
            projectId, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        solution = solution.AddAnalyzerReference(
            projectId,
            new Microsoft.CodeAnalysis.Diagnostics.AnalyzerFileReference(
                typeof(CustomGenerator.MarkerGenerator).Assembly.Location,
                new PassthroughAnalyzerLoader()));
        Assert.True(workspace.TryApplyChanges(solution));
        return workspace;
    }

    private sealed class PassthroughAnalyzerLoader : Microsoft.CodeAnalysis.IAnalyzerAssemblyLoader
    {
        public void AddDependencyLocation(string fullPath)
        {
        }

        public System.Reflection.Assembly LoadFromPath(string fullPath) =>
            System.Reflection.Assembly.LoadFrom(fullPath);
    }

    /// <summary>Session recording each GetCompilationAsync call — one entry per compiled candidate.</summary>
    private sealed class CountingSession : IWorkspaceSession
    {
        public CountingSession(Solution solution)
        {
            Solution = solution;
            Epoch = 1;
            FSharpSnapshot = new FSharpWorkspaceSnapshot(1, []);
        }

        public long Epoch { get; }

        public Solution Solution { get; }

        public FSharpWorkspaceSnapshot FSharpSnapshot { get; }

        public List<ProjectId> CompiledIds { get; } = [];

        public async Task<Compilation> GetCompilationAsync(
            ProjectId projectId, CancellationToken cancellationToken = default)
        {
            var project = Solution.GetProject(projectId)
                ?? throw new InvalidOperationException($"Project '{projectId.Id}' is not in the session solution.");
            var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Compilation was null for project '{project.Name}'.");
            CompiledIds.Add(projectId);
            return compilation;
        }

        public async Task<Compilation> GetCompilationWithoutGeneratedTreesAsync(
            ProjectId projectId, CancellationToken cancellationToken = default)
        {
            var project = Solution.GetProject(projectId)
                ?? throw new InvalidOperationException($"Project '{projectId.Id}' is not in the session solution.");
            var full = await GetCompilationAsync(projectId, cancellationToken).ConfigureAwait(false);
            return await GeneratorDriverRunner
                .StripGeneratedTreesFromProjectAsync(project, full, cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<DriverRunSnapshot> GetGeneratorRunResultAsync(
            ProjectId projectId, CancellationToken cancellationToken = default)
        {
            var project = Solution.GetProject(projectId)
                ?? throw new InvalidOperationException($"Project '{projectId.Id}' is not in the session solution.");
            var baseCompilation = await GetCompilationWithoutGeneratedTreesAsync(projectId, cancellationToken)
                .ConfigureAwait(false);
            return GeneratorDriverRunner.RunDriver(project, baseCompilation, cancellationToken);
        }

        public void Dispose()
        {
        }
    }
}
