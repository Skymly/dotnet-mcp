using DotNetMcp.Core;
using Microsoft.CodeAnalysis;

namespace DotNetMcp.Tests;

public class LanguageAdaptersTests
{
    [Fact]
    public async Task resolve_uses_one_deadline_for_fallback_and_preserves_caller_cancellation()
    {
        using var workspace = CreateWorkspace(out _, out _);
        using var session = new FakeSession(workspace.CurrentSolution);
        var primary = new FakeAdapter(LanguageAdapters.CSharpLanguage, LanguageNames.CSharp);
        var fallback = new FakeAdapter(LanguageAdapters.FSharpLanguage, LanguageNames.FSharp);
        CancellationToken primaryToken = default;
        CancellationToken fallbackToken = default;
        var fallbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.ResolveHandler = token =>
        {
            primaryToken = token;
            return Task.FromResult<(SymbolResolveSuccess?, SymbolQueryError?)>(
                (null, new SymbolNotFoundError("not found", "retry")));
        };
        fallback.ResolveHandler = async token =>
        {
            fallbackToken = token;
            fallbackStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return (null, null);
        };
        var adapters = new LanguageAdapters([primary, fallback],
            new SoftBudgetOptions { SingleProjectCompile = TimeSpan.FromSeconds(1) });
        var result = adapters.ResolveByNameAsync(session, "Marker");
        await fallbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(primaryToken, fallbackToken);
        var (success, error) = await result.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(success);
        Assert.IsType<SoftBudgetExceededError>(error);
        Assert.True(fallbackToken.IsCancellationRequested);

        fallbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var caller = new CancellationTokenSource();
        var cancelled = adapters.ResolveByNameAsync(session, "Marker", cancellationToken: caller.Token);
        await fallbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelled);
    }

    [Fact]
    public async Task resolve_does_not_restart_deadline_after_slow_primary()
    {
        using var workspace = CreateWorkspace(out _, out _);
        using var session = new FakeSession(workspace.CurrentSolution);
        var primary = new FakeAdapter(LanguageAdapters.CSharpLanguage, LanguageNames.CSharp);
        var fallback = new FakeAdapter(LanguageAdapters.FSharpLanguage, LanguageNames.FSharp);
        var primaryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.ResolveHandler = async token =>
        {
            primaryStarted.TrySetResult();
            var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => expired.TrySetResult());
            await expired.Task;
            return (null, new SymbolNotFoundError("not found", "retry"));
        };
        var adapters = new LanguageAdapters([primary, fallback],
            new SoftBudgetOptions { SingleProjectCompile = TimeSpan.FromSeconds(1) });
        var pending = adapters.ResolveByNameAsync(session, "Marker");
        await primaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var (success, error) = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(success);
        Assert.IsType<SoftBudgetExceededError>(error);
        Assert.Equal(0, fallback.ResolveCalls);
    }

    [Fact]
    public void try_get_and_for_project_select_one_owning_fake()
    {
        using var workspace = CreateWorkspace(out var csharp, out var fsharp);
        var csharpFake = new FakeAdapter(LanguageAdapters.CSharpLanguage, LanguageNames.CSharp);
        var fsharpFake = new FakeAdapter(LanguageAdapters.FSharpLanguage, LanguageNames.FSharp);
        var adapters = new LanguageAdapters([csharpFake, fsharpFake]);

        Assert.True(adapters.TryGet(LanguageAdapters.CSharpLanguage, out var byCsharp));
        Assert.Same(csharpFake, byCsharp);
        Assert.True(adapters.TryGet(LanguageAdapters.FSharpLanguage, out var byFsharp));
        Assert.Same(fsharpFake, byFsharp);
        Assert.False(adapters.TryGet("python", out _));

        Assert.Same(csharpFake, adapters.ForProject(csharp));
        Assert.Same(fsharpFake, adapters.ForProject(fsharp));
        Assert.Null(adapters.ForProject(workspace.AddProject("VbLib", LanguageNames.VisualBasic)));
    }

    [Fact]
    public void try_get_for_handle_returns_owning_adapter()
    {
        var csharpFake = new FakeAdapter(LanguageAdapters.CSharpLanguage, LanguageNames.CSharp);
        var adapters = new LanguageAdapters([csharpFake]);
        var handle = SymbolHandle.Create(LanguageAdapters.CSharpLanguage, "proj", "Ns.Type").Format();

        Assert.True(adapters.TryGetForHandle(handle, out var adapter, out var error));
        Assert.Same(csharpFake, adapter);
        Assert.Null(error);
    }

    [Fact]
    public void try_get_for_handle_unparseable_is_invalid_symbol_handle()
    {
        var adapters = new LanguageAdapters([new FakeAdapter(LanguageAdapters.CSharpLanguage, LanguageNames.CSharp)]);

        Assert.False(adapters.TryGetForHandle("", out var adapter, out var error));
        Assert.Null(adapter);
        Assert.IsType<InvalidSymbolHandleError>(error);
    }

    [Fact]
    public void try_get_for_handle_unknown_language_is_invalid_symbol_handle()
    {
        var adapters = new LanguageAdapters([new FakeAdapter(LanguageAdapters.CSharpLanguage, LanguageNames.CSharp)]);
        var handle = SymbolHandle.Create(LanguageAdapters.FSharpLanguage, "proj", "FsLib.Widget").Format();

        Assert.False(adapters.TryGetForHandle(handle, out var adapter, out var error));
        Assert.Null(adapter);
        Assert.IsType<InvalidSymbolHandleError>(error);
    }

    [Fact]
    public async Task resolve_by_name_blank_is_symbol_not_found_without_calling_fakes()
    {
        using var workspace = CreateWorkspace(out _, out _);
        var csharpFake = new FakeAdapter(LanguageAdapters.CSharpLanguage, LanguageNames.CSharp);
        var adapters = new LanguageAdapters([csharpFake]);
        using var session = new FakeSession(workspace.CurrentSolution);

        var (_, error) = await adapters.ResolveByNameAsync(session, "  ");

        Assert.IsType<SymbolNotFoundError>(error);
        Assert.Equal(0, csharpFake.ResolveCalls);
    }

    [Fact]
    public async Task resolve_by_name_unknown_project_is_symbol_not_found_without_calling_fakes()
    {
        using var workspace = CreateWorkspace(out _, out _);
        var csharpFake = new FakeAdapter(LanguageAdapters.CSharpLanguage, LanguageNames.CSharp);
        var adapters = new LanguageAdapters([csharpFake]);
        using var session = new FakeSession(workspace.CurrentSolution);

        var (_, error) = await adapters.ResolveByNameAsync(session, "Widget", projectId: "missing");

        Assert.IsType<SymbolNotFoundError>(error);
        Assert.Equal(0, csharpFake.ResolveCalls);
    }

    [Fact]
    public async Task resolve_by_name_with_project_id_calls_only_owning_fake()
    {
        using var workspace = CreateWorkspace(out var csharp, out _);
        var csharpFake = new FakeAdapter(LanguageAdapters.CSharpLanguage, LanguageNames.CSharp);
        var fsharpFake = new FakeAdapter(LanguageAdapters.FSharpLanguage, LanguageNames.FSharp);
        var adapters = new LanguageAdapters([csharpFake, fsharpFake]);
        using var session = new FakeSession(workspace.CurrentSolution);

        var (success, error) = await adapters.ResolveByNameAsync(
            session,
            "Widget",
            projectId: csharp.Id.Id.ToString("D"));

        Assert.Null(error);
        Assert.NotNull(success);
        Assert.Equal(1, csharpFake.ResolveCalls);
        Assert.Equal(0, fsharpFake.ResolveCalls);
    }

    [Fact]
    public async Task get_attribution_dispatches_to_handle_owner()
    {
        var csharpFake = new FakeAdapter(LanguageAdapters.CSharpLanguage, LanguageNames.CSharp);
        var fsharpFake = new FakeAdapter(LanguageAdapters.FSharpLanguage, LanguageNames.FSharp);
        var adapters = new LanguageAdapters([csharpFake, fsharpFake]);
        using var workspace = CreateWorkspace(out _, out _);
        using var session = new FakeSession(workspace.CurrentSolution);
        var handle = SymbolHandle.Create(LanguageAdapters.CSharpLanguage, "proj", "Ns.Type").Format();

        var (success, error) = await adapters.GetAttributionAsync(session, handle);

        Assert.Null(error);
        Assert.NotNull(success);
        Assert.Equal(1, csharpFake.AttributionCalls);
        Assert.Equal(0, fsharpFake.AttributionCalls);
        Assert.Equal(SymbolOrigin.Handwritten, success!.Attribution.OriginKind);
    }

    [Fact]
    public async Task build_rename_preview_forwards_name_checks_to_the_owning_adapter()
    {
        var fsharpFake = new FakeAdapter(LanguageAdapters.FSharpLanguage, LanguageNames.FSharp);
        var adapters = new LanguageAdapters([fsharpFake]);
        using var workspace = CreateWorkspace(out _, out _);
        using var session = new FakeSession(workspace.CurrentSolution);
        var handle = SymbolHandle.Create(LanguageAdapters.FSharpLanguage, "proj", "Ns.Type").Format();

        var (dotted, dottedError) = await adapters.BuildRenamePreviewAsync(session, handle, "A.B");
        var (primed, primedError) = await adapters.BuildRenamePreviewAsync(session, handle, "ping'");

        Assert.Null(dottedError);
        Assert.Null(primedError);
        Assert.Equal("A.B", dotted!.NewName);
        Assert.Equal("ping'", primed!.NewName);
        Assert.Equal(2, fsharpFake.RenameCalls);
    }

    [Fact]
    public async Task build_rename_preview_bad_handle_is_invalid_symbol_handle()
    {
        var csharpFake = new FakeAdapter(LanguageAdapters.CSharpLanguage, LanguageNames.CSharp);
        var adapters = new LanguageAdapters([csharpFake]);
        using var workspace = CreateWorkspace(out _, out _);
        using var session = new FakeSession(workspace.CurrentSolution);

        var (_, error) = await adapters.BuildRenamePreviewAsync(session, "not-a-handle", "NewName");

        Assert.IsType<InvalidSymbolHandleError>(error);
        Assert.Equal(0, csharpFake.RenameCalls);
    }

    [Fact]
    public async Task build_rename_preview_forwards_new_name_to_owning_fake()
    {
        var csharpFake = new FakeAdapter(LanguageAdapters.CSharpLanguage, LanguageNames.CSharp);
        var adapters = new LanguageAdapters([csharpFake]);
        using var workspace = CreateWorkspace(out _, out _);
        using var session = new FakeSession(workspace.CurrentSolution);
        var handle = SymbolHandle.Create(LanguageAdapters.CSharpLanguage, "proj", "Ns.Type").Format();

        var (draft, error) = await adapters.BuildRenamePreviewAsync(session, handle, "NewName");

        Assert.Null(error);
        Assert.NotNull(draft);
        Assert.Equal("NewName", draft!.NewName);
        Assert.Equal(1, csharpFake.RenameCalls);
        Assert.Equal("NewName", csharpFake.LastRenameName);
    }

    private static AdhocWorkspace CreateWorkspace(out Project csharp, out Project fsharp)
    {
        var workspace = new AdhocWorkspace();
        csharp = workspace.AddProject("CsLib", LanguageNames.CSharp);
        fsharp = workspace.AddProject("FsLib", LanguageNames.FSharp);
        return workspace;
    }

    private sealed class FakeSession : IWorkspaceSession
    {
        public FakeSession(Solution solution)
        {
            Solution = solution;
            Epoch = 1;
            FSharpSnapshot = new FSharpWorkspaceSnapshot(1, []);
        }

        public long Epoch { get; }

        public Solution Solution { get; }

        public FSharpWorkspaceSnapshot FSharpSnapshot { get; }

        public async Task<Compilation> GetCompilationAsync(ProjectId projectId, CancellationToken cancellationToken = default)
        {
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
        private readonly string _language;
        private readonly string _projectLanguage;

        public FakeAdapter(string language, string projectLanguage)
        {
            _language = language;
            _projectLanguage = projectLanguage;
        }

        public int ResolveCalls { get; private set; }
        public Func<CancellationToken, Task<(SymbolResolveSuccess? Success, SymbolQueryError? Error)>>? ResolveHandler { get; set; }

        public int RenameCalls { get; private set; }

        public string? LastRenameName { get; private set; }

        public bool OwnsLanguage(string languageToken) =>
            string.Equals(languageToken, _language, StringComparison.OrdinalIgnoreCase);

        public bool OwnsProject(Project project) => project.Language == _projectLanguage;

        public bool SupportsCodeRefactoring => false;

        public bool SupportsDiagnosticFix => false;

        public bool SupportsSourceGenerators => false;

        public bool SupportsDynamicInvocations => false;

        public Task<(SymbolResolveSuccess? Success, SymbolQueryError? Error)> ResolveByNameAsync(
            IWorkspaceSession session,
            string name,
            string? projectId = null,
            CancellationToken cancellationToken = default)
        {
            ResolveCalls++;
            if (ResolveHandler is not null) return ResolveHandler(cancellationToken);
            var handle = SymbolHandle.Create(_language, projectId ?? "proj", name).Format();
            var summary = new SymbolSummary("NamedType", name, null, "Public", projectId ?? "proj", _language);
            return Task.FromResult<(SymbolResolveSuccess?, SymbolQueryError?)>(
                (new SymbolResolveSuccess(handle, summary), null));
        }

        public Task<(RenamePreviewDraft? Draft, SymbolQueryError? Error)> BuildRenamePreviewAsync(
            IWorkspaceSession session,
            string handle,
            string newName,
            bool includeDocMentions = false,
            CancellationToken cancellationToken = default)
        {
            RenameCalls++;
            LastRenameName = newName;
            return Task.FromResult<(RenamePreviewDraft?, SymbolQueryError?)>(
                (new RenamePreviewDraft(handle, newName, [], []), null));
        }

        public Task<(SymbolResolveSuccess? Success, SymbolQueryError? Error)> GetSummaryAsync(
            IWorkspaceSession session,
            string handle,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(SymbolResolveAtSuccess? Success, SymbolQueryError? Error)> ResolveAtPositionAsync(
            IWorkspaceSession session,
            string path,
            int line,
            int column,
            string? projectId = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(SymbolDefinitionSuccess? Success, SymbolQueryError? Error)> GetDefinitionAsync(
            IWorkspaceSession session,
            string handle,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(PagedResult<MemberListItem>? Success, SymbolQueryError? Error)> GetMembersAsync(
            IWorkspaceSession session,
            string handle,
            int? limit = null,
            string? cursor = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(PagedResult<ReferenceLocationItem>? Success, SymbolQueryError? Error)> FindReferencesAsync(
            IWorkspaceSession session,
            string handle,
            bool entireSolution = false,
            int? limit = null,
            string? cursor = null,
            TimeSpan? softBudget = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(PagedResult<ImplementationItem>? Success, SymbolQueryError? Error)> FindImplementationsAsync(
            IWorkspaceSession session,
            string handle,
            int? limit = null,
            string? cursor = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(PagedResult<HierarchyItem>? Success, SymbolQueryError? Error)> GetTypeHierarchyAsync(
            IWorkspaceSession session,
            string handle,
            int? limit = null,
            string? cursor = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(PagedResult<CallerLocationItem>? Success, SymbolQueryError? Error)> FindCallersAsync(
            IWorkspaceSession session,
            string handle,
            bool entireSolution = false,
            int? limit = null,
            string? cursor = null,
            TimeSpan? softBudget = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();


        public int AttributionCalls { get; private set; }

        public Task<(SymbolAttributionSuccess? Success, SymbolQueryError? Error)> GetAttributionAsync(
            IWorkspaceSession session,
            string handle,
            CancellationToken cancellationToken = default)
        {
            AttributionCalls++;
            var attribution = SymbolAttribution.WithoutTriggers(
                DeclarationAvailability.InSource,
                SymbolOrigin.Handwritten,
                generator: null);
            return Task.FromResult<(SymbolAttributionSuccess?, SymbolQueryError?)>(
                (new SymbolAttributionSuccess(attribution, new Dictionary<string, SymbolAttribution>()), null));
        }

        public Task<(SymbolSourceSuccess? Success, SymbolQueryError? Error)> GetSourceAsync(
            IWorkspaceSession session,
            string handle,
            int maxChars,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(ProjectDiagnosticsResult? Success, SymbolQueryError? Error)> GetProjectDiagnosticsAsync(
            IWorkspaceSession session,
            string projectId,
            int? limit = null,
            string? cursor = null,
            TimeSpan? softBudget = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
