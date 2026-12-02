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
    [Fact]
    public async Task ResolveBudget_unexpected_provider_cancellation_is_not_a_timeout()
    {
        using var workspace = CreateManyProjectWorkspace();
        using var session = new CountingSession(workspace.CurrentSolution, throwUnexpectedCancellation: true);
        var adapter = new RoslynLanguageAdapter(new GeneratorQueryService());
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await adapter.ResolveByNameAsync(session, "UniqueMarker"));
        Assert.Contains("provider cancelled", error.Message, StringComparison.Ordinal);
    }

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
    public async Task ResolveCold_compilation_reference_remains_a_candidate()
    {
        using var workspace = new AdhocWorkspace();
        var id = ProjectId.CreateNewId();
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var external = CSharpCompilation.Create("External",
            [CSharpSyntaxTree.ParseText("namespace External; public class MetadataOnlyMarker { }")],
            [core], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(id, VersionStamp.Create(), "Consumer", "Consumer", LanguageNames.CSharp))
            .AddDocument(DocumentId.CreateNewId(id), "Consumer.cs", SourceText.From("public class Consumer { }"))
            .AddMetadataReference(id, core)
            .AddMetadataReference(id, external.ToMetadataReference());
        Assert.True(workspace.TryApplyChanges(solution));
        using var session = new CountingSession(workspace.CurrentSolution);
        var adapter = new RoslynLanguageAdapter(new GeneratorQueryService());
        var (success, error) = await adapter.ResolveByNameAsync(session, "MetadataOnlyMarker");
        Assert.Null(error);
        Assert.Equal("MetadataOnlyMarker", success!.Summary.DisplayName);
        Assert.Equal(id, Assert.Single(session.CompiledIds));
    }

    [Theory]
    [InlineData(LanguageNames.CSharp, "MetadataOnlyMarker")]
    [InlineData(LanguageNames.VisualBasic, "MetadataOnlyMarker")]
    [InlineData(LanguageNames.CSharp, "get_QuerySpecificTitle")]
    [InlineData(LanguageNames.VisualBasic, "get_QuerySpecificTitle")]
    public async Task ResolveCold_metadata_and_accessor_candidates_are_compiled_from_a_cold_session(string language, string name)
    {
        using var workspace = new AdhocWorkspace();
        var id = ProjectId.CreateNewId();
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var external = CSharpCompilation.Create("External",
            [CSharpSyntaxTree.ParseText("namespace External; public class MetadataOnlyMarker { }")],
            [core], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        var emitted = external.Emit(image);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        var source = language == LanguageNames.CSharp
            ? "public class Host { public int QuerySpecificTitle { get; set; } }"
            : "Public Class Host\nPublic Property QuerySpecificTitle As Integer\nEnd Class";
        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(id, VersionStamp.Create(), "Consumer", "Consumer", language))
            .AddDocument(DocumentId.CreateNewId(id), language == LanguageNames.CSharp ? "Host.cs" : "Host.vb", SourceText.From(source))
            .AddMetadataReference(id, core)
            .AddMetadataReference(id, MetadataReference.CreateFromImage(image.ToArray()));
        Assert.True(workspace.TryApplyChanges(solution));
        using var session = new CountingSession(workspace.CurrentSolution);
        Assert.Empty(session.CompiledIds);
        var adapter = new RoslynLanguageAdapter(new GeneratorQueryService());
        var (success, error) = await adapter.ResolveByNameAsync(session, name);
        Assert.Null(error);
        Assert.NotNull(success);
        Assert.Equal(id.Id.ToString("D"), success!.Summary.ProjectId);
        Assert.Equal(name.StartsWith("get_", StringComparison.Ordinal) ? "Method" : "NamedType", success.Summary.Kind);
        Assert.Equal(id, Assert.Single(session.CompiledIds));
    }

    [Fact]
    public async Task ResolveCold_invalid_metadata_keeps_project_as_candidate()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-invalid-metadata-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "Invalid.dll");
            await File.WriteAllTextAsync(path, "ordinary non-PE text");
            using var workspace = new AdhocWorkspace();
            var id = ProjectId.CreateNewId();
            var solution = workspace.CurrentSolution
                .AddProject(ProjectInfo.Create(id, VersionStamp.Create(), "Consumer", "Consumer", LanguageNames.CSharp))
                .AddDocument(DocumentId.CreateNewId(id), "Consumer.cs", SourceText.From("public class Consumer { }"))
                .AddMetadataReference(id, MetadataReference.CreateFromFile(path));
            Assert.True(workspace.TryApplyChanges(solution));
            var candidates = await ResolveScanGate.ClassifyAsync(
                [workspace.CurrentSolution.GetProject(id)!], "MetadataOnlyMarker", CancellationToken.None);
            Assert.Contains(id, candidates);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ResolveCold_type_forwarder_name_keeps_project_as_candidate()
    {
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var target = CSharpCompilation.Create("Target",
            [CSharpSyntaxTree.ParseText("namespace External; public class ForwardedMarker { }")],
            [core], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var targetImage = new MemoryStream();
        var targetResult = target.Emit(targetImage);
        Assert.True(targetResult.Success, string.Join(Environment.NewLine, targetResult.Diagnostics));
        var forwarder = CSharpCompilation.Create("Forwarder",
            [CSharpSyntaxTree.ParseText(
                "[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(External.ForwardedMarker))]")],
            [core, MetadataReference.CreateFromImage(targetImage.ToArray())],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var forwarderImage = new MemoryStream();
        var forwarderResult = forwarder.Emit(forwarderImage);
        Assert.True(forwarderResult.Success, string.Join(Environment.NewLine, forwarderResult.Diagnostics));
        using var workspace = new AdhocWorkspace();
        var id = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(id, VersionStamp.Create(), "Consumer", "Consumer", LanguageNames.CSharp))
            .AddDocument(DocumentId.CreateNewId(id), "Consumer.cs", SourceText.From("public class Consumer { }"))
            .AddMetadataReference(id, core)
            .AddMetadataReference(id, MetadataReference.CreateFromImage(forwarderImage.ToArray()));
        Assert.True(workspace.TryApplyChanges(solution));
        var candidates = await ResolveScanGate.ClassifyAsync(
            [workspace.CurrentSolution.GetProject(id)!], "ForwardedMarker", CancellationToken.None);
        Assert.Contains(id, candidates);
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

    [Fact]
    public async Task ResolveBudget_positive_deadline_preserves_warm_candidate_and_unsearched_project()
    {
        using var workspace = CreateTwoMainWorkspace();
        var loaded = new LoadedSolution(workspace, workspace.CurrentSolution, warnings: []);
        var alpha = workspace.CurrentSolution.Projects.Single(p => p.Name == "LibA");
        var beta = workspace.CurrentSolution.Projects.Single(p => p.Name == "LibB");
        using var session = new ControlledSession(loaded, beta.Id);
        await session.WarmAsync(alpha.Id);
        var options = new SoftBudgetOptions { SingleProjectCompile = TimeSpan.FromSeconds(2) };
        var adapter = new RoslynLanguageAdapter(new GeneratorQueryService(), options);

        var scoped = await adapter.ResolveByNameAsync(session, "Marker", alpha.Id.Id.ToString("D"));
        Assert.Null(scoped.Error);
        Assert.Equal(alpha.Id.Id.ToString("D"), scoped.Success!.Summary.ProjectId);

        var query = adapter.ResolveByNameAsync(session, "Marker");
        await session.ColdStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var (success, error) = await query.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(success);
        var timeout = Assert.IsType<SoftBudgetExceededError>(error);
        Assert.Contains(alpha.Id.Id.ToString("D"), timeout.Message, StringComparison.Ordinal);
        var partial = Assert.IsType<PartialSymbolResolve>(timeout.PartialResolve);
        var candidate = Assert.Single(partial.Candidates);
        Assert.Equal(scoped.Success.Handle, candidate.Handle);
        Assert.Equal(beta.Id.Id.ToString("D"), Assert.Single(partial.IncompleteProjectIds));
        Assert.Contains("LibB", timeout.Message, StringComparison.Ordinal);
        Assert.Contains("not scanned", timeout.Message, StringComparison.OrdinalIgnoreCase);

        session.ResetGate();
        using var caller = new CancellationTokenSource();
        var cancelled = adapter.ResolveByNameAsync(session, "Marker", cancellationToken: caller.Token);
        await session.ColdStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelled);
    }

    [Fact]
    public async Task ResolveBudget_zero_deadline_applies_to_direct_warm_scoped_lookup()
    {
        using var workspace = CreateTwoMainWorkspace();
        var loaded = new LoadedSolution(workspace, workspace.CurrentSolution, warnings: []);
        using var session = new WorkspaceSession(loaded, epoch: 1);
        var alpha = workspace.CurrentSolution.Projects.Single(p => p.Name == "LibA");
        await session.GetCompilationAsync(alpha.Id);
        var adapter = new RoslynLanguageAdapter(new GeneratorQueryService(),
            new SoftBudgetOptions { SingleProjectCompile = TimeSpan.Zero });
        var (success, error) = await adapter.ResolveByNameAsync(session, "Marker", alpha.Id.Id.ToString("D"));
        Assert.Null(success);
        var timeout = Assert.IsType<SoftBudgetExceededError>(error);
        Assert.Contains(alpha.Id.Id.ToString("D"), timeout.Message, StringComparison.Ordinal);
        Assert.Contains("Unverified warm scope", timeout.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolveBudget_timeout_warm_hints_are_bounded_without_touching_all_projects()
    {
        using var workspace = CreateManyProjectWorkspace();
        var loaded = new LoadedSolution(workspace, workspace.CurrentSolution, warnings: []);
        using var session = new WorkspaceSession(loaded, epoch: 1, compilationLruCapacity: ProjectCount);
        var projects = workspace.CurrentSolution.Projects.ToArray();
        foreach (var project in projects) await session.GetCompilationAsync(project.Id);
        var adapter = new RoslynLanguageAdapter(new GeneratorQueryService(),
            new SoftBudgetOptions { SingleProjectCompile = TimeSpan.Zero });

        var (success, error) = await adapter.ResolveByNameAsync(session, "UniqueMarker");
        Assert.Null(success);
        var timeout = Assert.IsType<SoftBudgetExceededError>(error);
        Assert.Contains("Unverified warm scope", timeout.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Candidates observed", timeout.Message, StringComparison.Ordinal);
        foreach (var project in projects.Take(5))
            Assert.Contains(project.Id.Id.ToString("D"), timeout.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(projects[5].Id.Id.ToString("D"), timeout.Message, StringComparison.Ordinal);

        var extraId = ProjectId.CreateNewId();
        var extra = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(extraId, VersionStamp.Create(), "Extra", "Extra", LanguageNames.CSharp))
            .GetProject(extraId)!;
        await session.CompilationCache.GetOrAddAsync(extra,
            (_, _) => Task.FromResult<Compilation>(CSharpCompilation.Create("Extra")));
        Assert.False(session.CompilationCache.TryGet(projects[5].Id, out _));
        Assert.True(session.CompilationCache.TryGet(projects[0].Id, out _));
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

    private sealed class ControlledSession : IWorkspaceSession, IWorkspaceSessionCaches
    {
        private readonly WorkspaceSession _inner;
        private readonly ProjectId _blocked;

        public ControlledSession(LoadedSolution loaded, ProjectId blocked)
        {
            _inner = new WorkspaceSession(loaded, epoch: 1);
            _blocked = blocked;
        }

        public TaskCompletionSource ColdStarted { get; private set; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long Epoch => _inner.Epoch;
        public Solution Solution => _inner.Solution;
        public FSharpWorkspaceSnapshot FSharpSnapshot => _inner.FSharpSnapshot;
        public CompilationLru CompilationCache => ((IWorkspaceSessionCaches)_inner).CompilationCache;
        public FindHitCache FindHits => ((IWorkspaceSessionCaches)_inner).FindHits;
        public XamlUsageIndexCache XamlUsages => ((IWorkspaceSessionCaches)_inner).XamlUsages;
        public Task<Compilation> WarmAsync(ProjectId id) => _inner.GetCompilationAsync(id);
        public void ResetGate() => ColdStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Compilation> GetCompilationAsync(ProjectId projectId, CancellationToken cancellationToken = default)
        {
            if (projectId == _blocked)
            {
                ColdStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return await _inner.GetCompilationAsync(projectId, cancellationToken);
        }

        public Task<Compilation> GetCompilationWithoutGeneratedTreesAsync(ProjectId projectId, CancellationToken cancellationToken = default) =>
            _inner.GetCompilationWithoutGeneratedTreesAsync(projectId, cancellationToken);
        public Task<DriverRunSnapshot> GetGeneratorRunResultAsync(ProjectId projectId, CancellationToken cancellationToken = default) =>
            _inner.GetGeneratorRunResultAsync(projectId, cancellationToken);
        public void Dispose() => _inner.Dispose();
    }

    /// <summary>Session recording each GetCompilationAsync call — one entry per compiled candidate.</summary>
    private sealed class CountingSession : IWorkspaceSession
    {
        private readonly bool _throwUnexpectedCancellation;

        public CountingSession(Solution solution, bool throwUnexpectedCancellation = false)
        {
            Solution = solution;
            _throwUnexpectedCancellation = throwUnexpectedCancellation;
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
            if (_throwUnexpectedCancellation) throw new OperationCanceledException("provider cancelled");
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
