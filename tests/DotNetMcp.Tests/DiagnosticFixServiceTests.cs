using DotNetMcp.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Tests;

public class DiagnosticFixServiceTests
{
    [Fact]
    public async Task list_fixes_returns_actions_for_handwritten_missing_using()
    {
        using var workspace = CreateMissingUsingWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var projectId = ProjectIdOf(workspace);
        var (listed, error) = await new DiagnosticFixService().ListFixesAsync(
            session, projectId, "CS0246", @"C:\fake\Broken.cs", null, null, null, null);

        Assert.Null(error);
        Assert.NotNull(listed);
        Assert.NotEmpty(listed!.Items);
    }

    [Fact]
    public async Task list_fixes_unknown_project_is_not_found()
    {
        using var workspace = CreateMissingUsingWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var (_, error) = await new DiagnosticFixService().ListFixesAsync(
            session, "missing", "CS0246", null, null, null, null, null);
        Assert.IsType<ProjectNotFoundError>(error);
    }

    [Fact]
    public async Task list_fixes_unknown_diagnostic_is_not_found()
    {
        using var workspace = CreateMissingUsingWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var (_, error) = await new DiagnosticFixService().ListFixesAsync(
            session, ProjectIdOf(workspace), "CS9999", null, null, null, null, null);
        Assert.IsType<DiagnosticNotFoundError>(error);
    }

    [Fact]
    public async Task list_fixes_duplicate_id_is_ambiguous()
    {
        using var workspace = CreateTwoFileMissingUsingWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var (_, error) = await new DiagnosticFixService().ListFixesAsync(
            session, ProjectIdOf(workspace), "CS0246", null, null, null, null, null);
        Assert.IsType<DiagnosticAmbiguousError>(error);
    }

    [Fact]
    public async Task list_fixes_unsupported_language_is_fix_language_not_supported()
    {
        using var workspace = CreateMissingUsingWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var fake = new FakeAdapter(supportsFix: false);
        var service = new DiagnosticFixService(languages: new LanguageAdapters([fake]));
        var (_, error) = await service.ListFixesAsync(
            session, ProjectIdOf(workspace), "CS0246", null, null, null, null, null);
        Assert.IsType<FixLanguageNotSupportedError>(error);
    }

    [Fact]
    public async Task list_fixes_unavailable_compilation_is_compilation_unavailable()
    {
        using var workspace = CreateMissingUsingWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution, compilationUnavailable: true);
        var (_, error) = await new DiagnosticFixService().ListFixesAsync(
            session, ProjectIdOf(workspace), "CS0246", null, null, null, null, null);
        Assert.IsType<CompilationUnavailableError>(error);
    }

    [Fact]
    public async Task build_preview_occurrence_returns_handwritten_draft()
    {
        using var workspace = CreateMissingUsingWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var service = new DiagnosticFixService();
        var projectId = ProjectIdOf(workspace);
        var (listed, listError) = await service.ListFixesAsync(
            session, projectId, "CS0246", @"C:\fake\Broken.cs", null, null, null, null);
        Assert.Null(listError);
        var index = listed!.Items[0].FixIndex;

        var (draft, error) = await service.BuildPreviewAsync(
            session, projectId, "CS0246", @"C:\fake\Broken.cs", null, null, null, null, index, listed.Items[0].ActionId);
        Assert.Null(error);
        Assert.NotNull(draft);
        Assert.NotEmpty(draft!.Documents);
        Assert.Contains(draft.Documents, s => s.NewText != s.OldText);
    }

    [Fact]
    public async Task build_preview_after_epoch_advances_is_fix_list_epoch_mismatch()
    {
        using var workspace = CreateMissingUsingWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var service = new DiagnosticFixService();
        var projectId = ProjectIdOf(workspace);
        var (listed, listError) = await service.ListFixesAsync(
            session, projectId, "CS0246", @"C:\fake\Broken.cs", null, null, null, null);
        Assert.Null(listError);
        var index = listed!.Items[0].FixIndex;

        session.Epoch++;

        var (_, stale) = await service.BuildPreviewAsync(
            session, projectId, "CS0246", @"C:\fake\Broken.cs", null, null, null, null, index, listed.Items[0].ActionId);
        var mismatch = Assert.IsType<FixListEpochMismatchError>(stale);
        Assert.Equal(SymbolQueryErrorCodes.FixListEpochMismatch, mismatch.Code);
        Assert.Contains("diagnostics_list_fixes", mismatch.SuggestedAction, StringComparison.Ordinal);

        var (_, outOfRange) = await service.BuildPreviewAsync(
            session, projectId, "CS0246", @"C:\fake\Broken.cs", null, null, null, null, fixIndex: 99, actionId: listed.Items[0].ActionId);
        Assert.IsType<FixIndexOutOfRangeError>(outOfRange);

        var (relisted, relistError) = await service.ListFixesAsync(
            session, projectId, "CS0246", @"C:\fake\Broken.cs", null, null, null, null);
        Assert.Null(relistError);
        var (_, staleAfterRelist) = await service.BuildPreviewAsync(
            session, projectId, "CS0246", @"C:\fake\Broken.cs", null, null, null, null, index, listed.Items[0].ActionId);
        Assert.IsType<FixListEpochMismatchError>(staleAfterRelist);
        var (draft, error) = await service.BuildPreviewAsync(
            session, projectId, "CS0246", @"C:\fake\Broken.cs", null, null, null, null, relisted!.Items[0].FixIndex, relisted.Items[0].ActionId);
        Assert.Null(error);
        Assert.NotNull(draft);
    }

    [Fact]
    public async Task action_selection_relist_and_out_of_order_completion_keep_new_receipt_valid()
    {
        using var workspace = CreateWorkspace(
            @"C:\fake\ActionSelection.csproj",
            ("Broken.cs", @"C:\fake\Broken.cs", "namespace App; public class Broken { public Widget Value = null!; }"),
            ("Library.cs", @"C:\fake\Library.cs", "namespace LibA; public class Widget { }"));
        var project = workspace.CurrentSolution.Projects.Single();
        var library = Assert.Single(project.Documents, document => document.Name == "Library.cs");
        var changed = workspace.CurrentSolution.WithDocumentText(
            library.Id, SourceText.From("namespace LibB; public class Widget { }"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var oldSession = new FakeSession(workspace.CurrentSolution)
        {
            CompilationEntered = entered,
            CompilationRelease = release
        };
        using var newSession = new FakeSession(changed) { Epoch = 2 };
        var projectId = project.Id.Id.ToString("D");
        var diagnostic = (await project.GetCompilationAsync())!.GetDiagnostics().Single(d => d.Id == "CS0246");
        var span = diagnostic.Location.GetLineSpan();
        var line = span.StartLinePosition.Line + 1;
        var column = span.StartLinePosition.Character + 1;
        var endLine = span.EndLinePosition.Line + 1;
        var endColumn = span.EndLinePosition.Character + 1;
        var service = new DiagnosticFixService();
        var oldTask = service.ListFixesAsync(
            oldSession, projectId, "CS0246", @"C:\fake\Broken.cs", line, column, null, null);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var (newList, newError) = await service.ListFixesAsync(
            newSession, projectId, "CS0246", @"C:\fake\Broken.cs", line, column, null, null);
        Assert.Null(newError);
        release.TrySetResult();
        var (oldList, oldError) = await oldTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(oldError);
        var oldItem = oldList!.Items.First(item => item.Title.Contains("LibA", StringComparison.Ordinal));
        var newItem = newList!.Items.First(item => item.Title.Contains("LibB", StringComparison.Ordinal));
        Assert.Equal(oldItem.FixIndex, newItem.FixIndex);
        Assert.NotEqual(oldItem.ActionId, newItem.ActionId);
        var (_, stale) = await service.BuildPreviewAsync(
            newSession, projectId, "CS0246", @"C:\fake\Broken.cs", line, column, endLine, endColumn,
            oldItem.FixIndex, oldItem.ActionId);
        Assert.IsType<FixListEpochMismatchError>(stale);
        var (_, missing) = await service.BuildPreviewAsync(
            newSession, projectId, "CS0246", @"C:\fake\Broken.cs", line, column, endLine, endColumn,
            newItem.FixIndex, null);
        Assert.IsType<FixListEpochMismatchError>(missing);
        var (preview, previewError) = await service.BuildPreviewAsync(
            newSession, projectId, "CS0246", @"C:\fake\Broken.cs", line, column, endLine, endColumn,
            newItem.FixIndex, newItem.ActionId);
        Assert.Null(previewError);
        Assert.Contains(preview!.Documents, document => document.NewText.Contains("LibB", StringComparison.Ordinal));
    }

    [Fact]
    public async Task build_preview_out_of_range_index_is_fix_index_out_of_range()
    {
        using var workspace = CreateMissingUsingWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var projectId = ProjectIdOf(workspace);
        var (_, error) = await new DiagnosticFixService().BuildPreviewAsync(
            session, projectId, "CS0246", @"C:\fake\Broken.cs", null, null, null, null, fixIndex: 99, actionId: null);
        Assert.IsType<FixIndexOutOfRangeError>(error);
    }

    [Fact]
    public async Task build_preview_project_fix_all_time_budget_is_exceeded()
    {
        using var workspace = CreateTwoFileMissingUsingWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var budgets = new SoftBudgetOptions { FixAllProject = TimeSpan.Zero };
        var service = new DiagnosticFixService(budgets: budgets);
        var projectId = ProjectIdOf(workspace);
        var (listed, listError) = await service.ListFixesAsync(
            session, projectId, "CS0246", @"C:\fake\One.cs", null, null, null, null);
        Assert.Null(listError);
        var withKey = listed!.Items.First(i => !string.IsNullOrWhiteSpace(i.EquivalenceKey));

        var (_, error) = await service.BuildPreviewAsync(
            session, projectId, "CS0246", @"C:\fake\One.cs", null, null, null, null,
            withKey.FixIndex, withKey.ActionId, DiagnosticFixScopes.Project);
        Assert.IsType<FixAllBudgetExceededError>(error);
    }

    [Fact]
    public async Task build_preview_project_scope_mismatched_key_is_leftover_not_success()
    {
        using var workspace = CreateWorkspace(
            @"C:\fake\FixAllMixed.csproj",
            ("One.cs", @"C:\fake\One.cs", MissingUsing("One")),
            ("Two.cs", @"C:\fake\Two.cs", """
                namespace Lib;
                public class Two
                {
                    public DefinitelyMissingTypeFromProjectFixAll Value() => default!;
                }
                """));
        using var session = new FakeSession(workspace.CurrentSolution);
        var service = new DiagnosticFixService();
        var projectId = ProjectIdOf(workspace);
        var (listed, listError) = await service.ListFixesAsync(
            session, projectId, "CS0246", @"C:\fake\One.cs", null, null, null, null);
        Assert.Null(listError);
        var withKey = listed!.Items.First(i =>
            !string.IsNullOrWhiteSpace(i.EquivalenceKey) &&
            i.Title.Contains("System.Collections.Generic", StringComparison.Ordinal));

        var (draft, error) = await service.BuildPreviewAsync(
            session, projectId, "CS0246", @"C:\fake\One.cs", null, null, null, null,
            withKey.FixIndex, withKey.ActionId, DiagnosticFixScopes.Project);
        Assert.Null(draft);
        var exceeded = Assert.IsType<FixAllBudgetExceededError>(error);
        Assert.Contains("remaining", exceeded.SuggestedAction, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task build_preview_unknown_project_is_not_found()
    {
        using var workspace = CreateMissingUsingWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var (_, error) = await new DiagnosticFixService().BuildPreviewAsync(
            session, "missing", "CS0246", null, null, null, null, null, 0, null);
        Assert.IsType<ProjectNotFoundError>(error);
    }

    [Fact]
    public async Task build_preview_unknown_diagnostic_is_not_found()
    {
        using var workspace = CreateMissingUsingWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var (_, error) = await new DiagnosticFixService().BuildPreviewAsync(
            session, ProjectIdOf(workspace), "CS9999", null, null, null, null, null, 0, null);
        Assert.IsType<DiagnosticNotFoundError>(error);
    }

    [Fact]
    public async Task build_preview_unavailable_compilation_is_compilation_unavailable()
    {
        using var workspace = CreateMissingUsingWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution, compilationUnavailable: true);
        var (_, error) = await new DiagnosticFixService().BuildPreviewAsync(
            session, ProjectIdOf(workspace), "CS0246", @"C:\fake\Broken.cs", null, null, null, null, 0, null);
        Assert.IsType<CompilationUnavailableError>(error);
    }
    [Fact]
    public async Task build_preview_document_scope_returns_handwritten_draft()
    {
        using var workspace = CreateMissingUsingWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var service = new DiagnosticFixService();
        var projectId = ProjectIdOf(workspace);
        var (listed, listError) = await service.ListFixesAsync(
            session, projectId, "CS0246", @"C:\fake\Broken.cs", null, null, null, null);
        Assert.Null(listError);
        var withKey = listed!.Items.First(i => !string.IsNullOrWhiteSpace(i.EquivalenceKey));

        var (draft, error) = await service.BuildPreviewAsync(
            session, projectId, "CS0246", @"C:\fake\Broken.cs", null, null, null, null,
            withKey.FixIndex, withKey.ActionId, DiagnosticFixScopes.Document);
        Assert.Null(error);
        Assert.NotNull(draft);
        Assert.Equal(DiagnosticFixScopes.Document, draft!.Scope);
        Assert.NotEmpty(draft.Documents);
    }

    [Fact]
    public async Task build_preview_document_scope_fixes_matching_occurrences_and_leaves_unfixable_diagnostic()
    {
        using var workspace = CreateWorkspace(
            @"C:\fake\FixMany.csproj",
            ("Many.cs", @"C:\fake\Many.cs", """
                namespace Lib;
                public class One
                {
                    public int Count()
                    {
                        var items = new List<int>();
                        return items.Count;
                    }
                }
                public class Two
                {
                    public DefinitelyMissingTypeFromDocumentFixAll Value = null!;
                    public int Count()
                    {
                        var items = new List<int>();
                        return items.Count;
                    }
                }
                """));
        using var session = new FakeSession(workspace.CurrentSolution);
        var service = new DiagnosticFixService();
        var projectId = ProjectIdOf(workspace);
        var project = workspace.CurrentSolution.Projects.Single();
        var compilation = await project.GetCompilationAsync();
        Assert.NotNull(compilation);
        var hit = compilation.GetDiagnostics().First(d => d.Id == "CS0246" &&
            d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan).StartsWith("List", StringComparison.Ordinal));
        var span = hit.Location.GetLineSpan();
        var line = span.StartLinePosition.Line + 1;
        var column = span.StartLinePosition.Character + 1;
        var (listed, listError) = await service.ListFixesAsync(
            session, projectId, "CS0246", @"C:\fake\Many.cs", line, column, null, null);
        Assert.Null(listError);
        var withKey = listed!.Items.First(i => !string.IsNullOrWhiteSpace(i.EquivalenceKey)
            && i.Title.Contains("System.Collections.Generic", StringComparison.Ordinal));
        var (draft, error) = await service.BuildPreviewAsync(
            session, projectId, "CS0246", @"C:\fake\Many.cs", line, column, null, null,
            withKey.FixIndex, withKey.ActionId, DiagnosticFixScopes.Document);
        Assert.Null(error);
        Assert.NotNull(draft);
        var changed = Assert.Single(draft!.Documents);
        var document = Assert.Single(project.Documents);
        var updated = project.Solution.WithDocumentText(document.Id, SourceText.From(changed.NewText));
        var updatedCompilation = await updated.GetProject(project.Id)!.GetCompilationAsync();
        var remaining = Assert.Single(updatedCompilation!.GetDiagnostics().Where(d => d.Id == "CS0246"));
        Assert.Contains("DefinitelyMissingTypeFromDocumentFixAll", remaining.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(33)]
    public async Task build_preview_document_scope_caps_successful_individual_transformations(int count)
    {
        var source = "class C { void M() {\n" +
            string.Join("\n", Enumerable.Range(0, count).Select(index => $"int unused{index};")) +
            "\n} }";
        using var workspace = CreateWorkspace(
            @"C:\fake\FixCap.csproj", ("Cap.cs", @"C:\fake\Cap.cs", source));
        using var session = new FakeSession(workspace.CurrentSolution);
        var project = workspace.CurrentSolution.Projects.Single();
        var compilation = await project.GetCompilationAsync();
        var diagnostics = compilation!.GetDiagnostics().Where(diagnostic => diagnostic.Id == "CS0168").ToArray();
        Assert.Equal(count, diagnostics.Length);
        var span = diagnostics[0].Location.GetLineSpan();
        var line = span.StartLinePosition.Line + 1;
        var column = span.StartLinePosition.Character + 1;
        var service = new DiagnosticFixService();
        var (listed, listError) = await service.ListFixesAsync(
            session, ProjectIdOf(workspace), "CS0168", @"C:\fake\Cap.cs", line, column, null, null);
        Assert.Null(listError);
        var action = Assert.Single(listed!.Items, item =>
            (item.EquivalenceKey ?? string.Empty).Contains("Remove", StringComparison.OrdinalIgnoreCase));
        var (draft, error) = await service.BuildPreviewAsync(
            session, ProjectIdOf(workspace), "CS0168", @"C:\fake\Cap.cs", line, column, null, null,
            action.FixIndex, action.ActionId, DiagnosticFixScopes.Document);
        if (count == 33)
        {
            Assert.Null(draft);
            Assert.IsType<FixAllBudgetExceededError>(error);
        }
        else
        {
            Assert.Null(error);
            var document = Assert.Single(project.Documents);
            var updated = project.Solution.WithDocumentText(document.Id, SourceText.From(Assert.Single(draft!.Documents).NewText));
            var after = await updated.GetProject(project.Id)!.GetCompilationAsync();
            Assert.DoesNotContain(after!.GetDiagnostics(), diagnostic => diagnostic.Id == "CS0168");
        }
    }

    [Fact]
    public async Task build_preview_unsupported_language_is_fix_language_not_supported()
    {
        using var workspace = CreateMissingUsingWorkspace();
        using var session = new FakeSession(workspace.CurrentSolution);
        var service = new DiagnosticFixService(languages: new LanguageAdapters([new FakeAdapter(supportsFix: false)]));
        var (_, error) = await service.BuildPreviewAsync(
            session, ProjectIdOf(workspace), "CS0246", @"C:\fake\Broken.cs", null, null, null, null, 0, null);
        Assert.IsType<FixLanguageNotSupportedError>(error);
    }
    private static string ProjectIdOf(AdhocWorkspace workspace) =>
        workspace.CurrentSolution.Projects.Single().Id.Id.ToString("D");

    private static AdhocWorkspace CreateMissingUsingWorkspace() =>
        CreateWorkspace(
            @"C:\fake\FixApp.csproj",
            ("Broken.cs", @"C:\fake\Broken.cs", MissingUsing("Broken")));

    private static AdhocWorkspace CreateTwoFileMissingUsingWorkspace() =>
        CreateWorkspace(
            @"C:\fake\FixAllApp.csproj",
            ("One.cs", @"C:\fake\One.cs", MissingUsing("One")),
            ("Two.cs", @"C:\fake\Two.cs", MissingUsing("Two")));

    private static string MissingUsing(string typeName) => $$"""
        namespace Lib;
        public class {{typeName}}
        {
            public int Count()
            {
                var items = new List<int>();
                return items.Count;
            }
        }
        """;

    private static AdhocWorkspace CreateWorkspace(string projectFilePath, params (string Name, string Path, string Text)[] docs)
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
            projectId,
            VersionStamp.Create(),
            "Lib",
            "Lib",
            LanguageNames.CSharp,
            filePath: projectFilePath));
        foreach (var (name, path, text) in docs)
        {
            solution = solution.AddDocument(DocumentId.CreateNewId(projectId), name, SourceText.From(text), filePath: path);
        }

        solution = solution.WithProjectCompilationOptions(
            projectId,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        foreach (var assembly in new[] { typeof(object).Assembly, typeof(List<>).Assembly })
        {
            solution = solution.AddMetadataReference(projectId, MetadataReference.CreateFromFile(assembly.Location));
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

        public long Epoch { get; set; }

        public TaskCompletionSource? CompilationEntered { get; init; }

        public TaskCompletionSource? CompilationRelease { get; init; }

        public Solution Solution { get; }

        public FSharpWorkspaceSnapshot FSharpSnapshot { get; }

        public async Task<Compilation> GetCompilationAsync(
            ProjectId projectId,
            CancellationToken cancellationToken = default)
        {
            if (CompilationEntered is not null && CompilationRelease is not null)
            {
                CompilationEntered.TrySetResult();
                await CompilationRelease.Task.WaitAsync(cancellationToken);
            }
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

    private sealed class FakeAdapter : ILanguageAdapter
    {
        private readonly bool _supportsFix;

        public FakeAdapter(bool supportsFix) => _supportsFix = supportsFix;

        public bool OwnsLanguage(string languageToken) =>
            string.Equals(languageToken, LanguageAdapters.CSharpLanguage, StringComparison.OrdinalIgnoreCase);

        public bool OwnsProject(Project project) => project.Language == LanguageNames.CSharp;

        public bool SupportsCodeRefactoring => false;

        public bool SupportsDiagnosticFix => _supportsFix;

        public bool SupportsSourceGenerators => false;

        public bool SupportsDynamicInvocations => false;

        public Task<(SymbolResolveSuccess? Success, SymbolQueryError? Error)> ResolveByNameAsync(
            IWorkspaceSession session, string name, string? projectId = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(SymbolResolveSuccess? Success, SymbolQueryError? Error)> GetSummaryAsync(
            IWorkspaceSession session, string handle, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(SymbolResolveAtSuccess? Success, SymbolQueryError? Error)> ResolveAtPositionAsync(
            IWorkspaceSession session, string path, int line, int column, string? projectId = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(SymbolDefinitionSuccess? Success, SymbolQueryError? Error)> GetDefinitionAsync(
            IWorkspaceSession session, string handle, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(PagedResult<MemberListItem>? Success, SymbolQueryError? Error)> GetMembersAsync(
            IWorkspaceSession session, string handle, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(PagedResult<ReferenceLocationItem>? Success, SymbolQueryError? Error)> FindReferencesAsync(
            IWorkspaceSession session, string handle, bool entireSolution = false, int? limit = null, string? cursor = null, TimeSpan? softBudget = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(PagedResult<ImplementationItem>? Success, SymbolQueryError? Error)> FindImplementationsAsync(
            IWorkspaceSession session, string handle, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(PagedResult<HierarchyItem>? Success, SymbolQueryError? Error)> GetTypeHierarchyAsync(
            IWorkspaceSession session, string handle, int? limit = null, string? cursor = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(PagedResult<CallerLocationItem>? Success, SymbolQueryError? Error)> FindCallersAsync(
            IWorkspaceSession session, string handle, bool entireSolution = false, int? limit = null, string? cursor = null, TimeSpan? softBudget = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();


        public Task<(SymbolAttributionSuccess? Success, SymbolQueryError? Error)> GetAttributionAsync(
            IWorkspaceSession session,
            string handle,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(SymbolSourceSuccess? Success, SymbolQueryError? Error)> GetSourceAsync(
            IWorkspaceSession session, string handle, int maxChars, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(ProjectDiagnosticsResult? Success, SymbolQueryError? Error)> GetProjectDiagnosticsAsync(
            IWorkspaceSession session, string projectId, int? limit = null, string? cursor = null, TimeSpan? softBudget = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(RenamePreviewDraft? Draft, SymbolQueryError? Error)> BuildRenamePreviewAsync(
            IWorkspaceSession session, string handle, string newName, bool includeDocMentions = false,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
