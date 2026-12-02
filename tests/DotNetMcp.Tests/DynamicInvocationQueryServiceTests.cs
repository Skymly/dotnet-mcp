using DotNetMcp.Core;
using DotNetMcp.FSharp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Tests;

public class DynamicInvocationQueryServiceTests
{
    [Fact]
    public async Task resumed_scan_obeys_compile_budget_after_lru_eviction()
    {
        using var workspace = CreateDynamicWorkspace();
        var project = workspace.CurrentSolution.Projects.Single();
        var other = workspace.AddProject("Other", LanguageNames.CSharp);
        using var session = new BlockingCompilationSession(workspace.CurrentSolution);
        var service = new DynamicInvocationQueryService();
        var projectId = project.Id.Id.ToString("D");
        var (initial, initialError) = await service.ListAsync(session, projectId, limit: 1,
            softBudget: TimeSpan.Zero);
        Assert.Null(initialError);
        await session.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.Release.SetResult();
        var (first, firstError) = await service.ListAsync(session, projectId, limit: 1,
            cursor: initial!.NextCursor, softBudget: TimeSpan.Zero);
        Assert.Null(firstError);
        Assert.Single(first!.Items);
        Assert.NotNull(first.NextCursor);
        await session.GetCompilationAsync(other.Id);
        session.ResetBlock();
        try
        {
            var (pending, error) = await service.ListAsync(session, projectId, limit: 1,
                cursor: first.NextCursor, softBudget: TimeSpan.FromMilliseconds(5)).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Null(error);
            Assert.Empty(pending!.Items);
            Assert.True(pending.Truncated);
            Assert.NotNull(pending.NextCursor);
            Assert.NotEqual(first.NextCursor, pending.NextCursor);
            await session.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var continuation = service.ListAsync(session, projectId, limit: 1,
                cursor: pending.NextCursor, softBudget: TimeSpan.Zero);
            Assert.False(continuation.IsCompleted);
            session.Release.SetResult();
            var (last, lastError) = await continuation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(lastError);
            Assert.Single(last!.Items);
            Assert.NotEqual(first.Items[0].Kind, last.Items[0].Kind);
        }
        finally
        {
            session.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task compile_budget_yields_once_then_resumes_the_shared_inflight_compilation()
    {
        using var workspace = CreateDynamicWorkspace();
        using var session = new BlockingCompilationSession(workspace.CurrentSolution);
        var service = new DynamicInvocationQueryService();
        var projectId = ProjectIdOf(workspace);
        var (first, firstError) = await service.ListAsync(session, projectId, softBudget: TimeSpan.FromMilliseconds(5));
        Assert.Null(firstError);
        Assert.Empty(first!.Items);
        Assert.True(first.Truncated);
        Assert.NotNull(first.NextCursor);
        await session.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var continued = service.ListAsync(session, projectId, cursor: first.NextCursor,
            softBudget: TimeSpan.FromMilliseconds(5));
        Assert.False(continued.IsCompleted);
        Assert.Equal(1, session.FactoryCalls);
        session.Release.SetResult();
        var (second, secondError) = await continued.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(secondError);
        Assert.Contains(second!.Items, i => i.Kind == "Invocation");
        Assert.Equal(1, session.FactoryCalls);
    }

    [Fact]
    public async Task repeated_zero_budget_advances_across_empty_documents_and_exact_dynamic_sites()
    {
        using var workspace = CreateDynamicWorkspace();
        var project = workspace.CurrentSolution.Projects.Single();
        var original = project.Documents.Single();
        var text = (await original.GetTextAsync()).ToString();
        var solution = workspace.CurrentSolution.RemoveDocument(original.Id)
            .AddDocument(DocumentId.CreateNewId(project.Id), "Empty.cs", SourceText.From(""), filePath: @"C:\fake\Empty.cs")
            .AddDocument(DocumentId.CreateNewId(project.Id), "NoHit.cs", SourceText.From("class NoHit { }"), filePath: @"C:\fake\NoHit.cs")
            .AddDocument(original.Id, "Host.cs", SourceText.From(text), filePath: @"C:\fake\Host.cs");
        Assert.True(workspace.TryApplyChanges(solution));
        using var session = new FakeSession(workspace.CurrentSolution);
        var service = new DynamicInvocationQueryService();
        var items = new List<DynamicInvocationItem>();
        var cursors = new HashSet<string>();
        string? cursor = null;
        for (var i = 0; i < 10; i++)
        {
            var (page, error) = await service.ListAsync(session, project.Id.Id.ToString("D"),
                limit: 1, cursor: cursor, softBudget: TimeSpan.Zero);
            Assert.Null(error);
            items.AddRange(page!.Items);
            cursor = page.NextCursor;
            if (!page.Truncated) break;
            Assert.NotNull(cursor);
            Assert.True(cursors.Add(cursor), "The scanner repeated a cursor without progress.");
        }
        Assert.Null(cursor);
        var invokeStart = text.IndexOf("d.Foo(1, \"x\")", StringComparison.Ordinal);
        Assert.True(invokeStart >= 0);
        Assert.Equal(
            new[] { ("Invocation", (string?)@"C:\fake\Host.cs", (int?)invokeStart, (int?)"d.Foo(1, \"x\")".Length),
                    ("Member", (string?)@"C:\fake\Host.cs", (int?)invokeStart, (int?)"d.Foo".Length) },
            items.Select(i => (i.Kind, i.FilePath, i.Start, i.Length)));
    }

    [Fact]
    public async Task list_async_returns_page_of_dynamic_invocation_items()
    {
        using var workspace = CreateDynamicWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var projectId = ProjectIdOf(workspace);

        var (page, error) = await new DynamicInvocationQueryService().ListAsync(session, projectId);

        Assert.Null(error);
        Assert.NotNull(page);
        Assert.NotEmpty(page!.Items);
        Assert.Contains(page.Items, i => i.Kind == "Invocation");
        Assert.False(page.Truncated);
    }

    [Fact]
    public async Task list_async_unknown_project_is_project_not_found()
    {
        using var workspace = CreateDynamicWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var (_, error) = await new DynamicInvocationQueryService().ListAsync(session, "missing");
        Assert.IsType<ProjectNotFoundError>(error);
    }

    [Fact]
    public async Task list_async_existing_fsharp_project_is_not_project_not_found()
    {
        var workspace = new AdhocWorkspace();
        workspace.AddProject("FsLib", LanguageNames.FSharp);
        using var session = new FakeSession(workspace.CurrentSolution);
        var projectId = workspace.CurrentSolution.Projects.Single().Id.Id.ToString("D");
        var service = new DynamicInvocationQueryService();
        var (_, error) = await service.ListAsync(session, projectId);
        Assert.IsType<DynamicInvocationLanguageNotSupportedError>(error);
        Assert.Equal(SymbolQueryErrorCodes.DynamicInvocationLanguageNotSupported, error!.Code);
        Assert.False(string.IsNullOrWhiteSpace(error.SuggestedAction));
        Assert.DoesNotContain("ready workspace", error.Message, StringComparison.OrdinalIgnoreCase);

        var languages = new LanguageAdapters([
            new RoslynLanguageAdapter(new GeneratorQueryService()),
            new FSharpSymbolQueryService(),
        ]);
        var (_, viaAdapters) = await new DynamicInvocationQueryService(languages: languages).ListAsync(session, projectId);
        Assert.IsType<DynamicInvocationLanguageNotSupportedError>(viaAdapters);
        Assert.DoesNotContain("ready workspace", viaAdapters!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task list_async_unavailable_compilation_is_compilation_unavailable()
    {
        using var workspace = CreateDynamicWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution, compilationUnavailable: true);
        var (_, error) = await new DynamicInvocationQueryService().ListAsync(session, ProjectIdOf(workspace));
        Assert.IsType<CompilationUnavailableError>(error);
    }

    [Fact]
    public async Task list_async_zero_budget_is_truncated_not_an_empty_complete_page()
    {
        using var workspace = CreateDynamicWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var projectId = ProjectIdOf(workspace);
        var service = new DynamicInvocationQueryService();

        var (page, error) = await service.ListAsync(session, projectId, softBudget: TimeSpan.Zero);

        Assert.Null(error);
        Assert.NotNull(page);
        Assert.True(page!.Truncated);
        Assert.False(string.IsNullOrWhiteSpace(page.NextCursor));
        Assert.Empty(page.Items);
        Assert.Contains("Soft budget", page.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no dynamic invocation", page.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("complete", page.Message, StringComparison.OrdinalIgnoreCase);

        var all = new List<DynamicInvocationItem>();
        var cursor = page.NextCursor;
        for (var i = 0; i < 10 && cursor is not null; i++)
        {
            var (continued, continueError) = await service.ListAsync(
                session, projectId, cursor: cursor, softBudget: TimeSpan.Zero);
            Assert.Null(continueError);
            Assert.NotNull(continued);
            all.AddRange(continued!.Items);
            cursor = continued.NextCursor;
            if (continued.Truncated) Assert.NotNull(cursor);
            Assert.DoesNotContain("no dynamic invocation", continued.Message, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Null(cursor);
        var text = (await workspace.CurrentSolution.Projects.Single().Documents.Single().GetTextAsync()).ToString();
        var start = text.IndexOf("d.Foo(1, \"x\")", StringComparison.Ordinal);
        Assert.True(start >= 0);
        Assert.Equal(
            new[] { ("Invocation", (int?)start, (int?)"d.Foo(1, \"x\")".Length),
                    ("Member", (int?)start, (int?)"d.Foo".Length) },
            all.Select(item => (item.Kind, item.Start, item.Length)));
    }

    private static string ProjectIdOf(AdhocWorkspace workspace) =>
        workspace.CurrentSolution.Projects.Single().Id.Id.ToString("D");

    private static AdhocWorkspace CreateDynamicWorkspace()
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        const string source = """
            namespace DynLib;
            public static class Host
            {
                public static object Run(dynamic d)
                {
                    var a = d.Foo(1, "x");
                    return a;
                }
            }
            """;
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
            projectId,
            VersionStamp.Create(),
            "DynLib",
            "DynLib",
            LanguageNames.CSharp,
            filePath: @"C:\fake\DynLib.csproj"));
        solution = solution.AddDocument(
            DocumentId.CreateNewId(projectId),
            "Host.cs",
            SourceText.From(source),
            filePath: @"C:\fake\Host.cs");
        solution = solution.WithProjectCompilationOptions(
            projectId,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        solution = solution.AddMetadataReference(
            projectId,
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        var csharp = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => a.GetName().Name == "Microsoft.CSharp");
        if (csharp is { Location.Length: > 0 })
        {
            solution = solution.AddMetadataReference(projectId, MetadataReference.CreateFromFile(csharp.Location));
        }

        if (!workspace.TryApplyChanges(solution))
        {
            throw new InvalidOperationException("Failed to apply AdhocWorkspace.");
        }

        return workspace;
    }

    private sealed class FakeSession : IWorkspaceSession
    {
        private readonly bool _compilationUnavailable;

        public FakeSession(Solution solution, bool compilationUnavailable = false)
        {
            Solution = solution;
            Epoch = 1;
            FSharpSnapshot = new FSharpWorkspaceSnapshot(1, []);
            _compilationUnavailable = compilationUnavailable;
        }

        public long Epoch { get; }

        public Solution Solution { get; }

        public FSharpWorkspaceSnapshot FSharpSnapshot { get; }

        public async Task<Compilation> GetCompilationAsync(
            ProjectId projectId,
            CancellationToken cancellationToken = default)
        {
            if (_compilationUnavailable)
            {
                throw new InvalidOperationException("Compilation was null.");
            }

            var project = Solution.GetProject(projectId)
                ?? throw new InvalidOperationException($"Project '{projectId.Id}' is not in the session solution.");
            return await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Compilation was null for project '{project.Name}'.");
        }

        public Task<Compilation> GetCompilationWithoutGeneratedTreesAsync(
            ProjectId projectId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DriverRunSnapshot> GetGeneratorRunResultAsync(
            ProjectId projectId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    private sealed class BlockingCompilationSession(Solution solution) : IWorkspaceSession
    {
        private readonly CompilationLru _cache = new(1);
        public TaskCompletionSource Started { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int FactoryCalls { get; private set; }
        public long Epoch => 1;
        public Solution Solution { get; } = solution;
        public FSharpWorkspaceSnapshot FSharpSnapshot { get; } = new(1, []);

        public void ResetBlock()
        {
            Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public Task<Compilation> GetCompilationAsync(ProjectId projectId, CancellationToken cancellationToken = default) =>
            _cache.GetOrAddAsync(Solution.GetProject(projectId)!, async (project, ct) =>
            {
                FactoryCalls++;
                Started.TrySetResult();
                await Release.Task.WaitAsync(ct);
                return (await project.GetCompilationAsync(ct))!;
            }, cancellationToken);

        public Task<Compilation> GetCompilationWithoutGeneratedTreesAsync(ProjectId projectId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DriverRunSnapshot> GetGeneratorRunResultAsync(ProjectId projectId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
