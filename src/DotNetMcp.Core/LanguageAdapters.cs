using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;

namespace DotNetMcp.Core;

/// <summary>
/// DTO facade (ADR-0001 §3): selects an <see cref="ILanguageAdapter"/> once from
/// <see cref="SymbolHandle.Language"/> or project language, then dispatches.
/// Core query modules must not copy language <c>if</c>s or re-declare this hop.
/// </summary>
public sealed class LanguageAdapters
{
    public const string CSharpLanguage = "csharp";
    public const string VbLanguage = "vb";
    public const string FSharpLanguage = "fsharp";
    public const int DefaultMemberPageLimit = 50;
    public const int MaxMemberPageLimit = 100;

    private readonly IReadOnlyList<ILanguageAdapter> _adapters;
    private readonly SoftBudgetOptions _softBudgets;

    public LanguageAdapters(IEnumerable<ILanguageAdapter> adapters, SoftBudgetOptions? softBudgets = null)
    {
        _adapters = adapters.ToArray();
        _softBudgets = softBudgets ?? SoftBudgetOptions.Default;
    }

    public IReadOnlyList<ILanguageAdapter> All => _adapters;

    public bool TryGet(string languageToken, [NotNullWhen(true)] out ILanguageAdapter? adapter)
    {
        adapter = _adapters.FirstOrDefault(a => a.OwnsLanguage(languageToken));
        return adapter is not null;
    }

    public ILanguageAdapter? ForProject(Project project) =>
        _adapters.FirstOrDefault(a => a.OwnsProject(project));

    public ILanguageAdapter? ForProjectId(Solution solution, string projectId)
    {
        var project = FindProjectById(solution, projectId);
        return project is null ? null : ForProject(project);
    }

    internal static Project? FindProjectById(Solution solution, string? projectId) =>
        projectId?.Length == 36 && Guid.TryParseExact(projectId, "D", out var id) && id != Guid.Empty
            ? solution.GetProject(ProjectId.CreateFromSerialized(id))
            : null;

    public ILanguageAdapter? ForProjectId(IWorkspaceSession session, string projectId)
    {
        var fromSolution = ForProjectId(session.Solution, projectId);
        if (fromSolution is not null)
        {
            return fromSolution;
        }

        if (session.FSharpSnapshot.FindProject(projectId) is null)
        {
            return null;
        }

        return TryGet(FSharpLanguage, out var adapter) ? adapter : null;
    }

    public bool TryGetForHandle(
        string handle,
        [NotNullWhen(true)] out ILanguageAdapter? adapter,
        [NotNullWhen(false)] out SymbolQueryError? error)
    {
        adapter = null;
        if (!SymbolHandle.TryParse(handle, out var parsed, out var parseError) || parsed is null)
        {
            error = new InvalidSymbolHandleError(
                parseError ?? "Handle format or checksum is invalid.",
                "Call symbol_resolve with a name/FQN to obtain a fresh SymbolHandle; do not invent handles.");
            return false;
        }

        if (!TryGet(parsed.Language, out adapter))
        {
            error = new InvalidSymbolHandleError(
                $"Unsupported language '{parsed.Language}'.",
                "Call symbol_resolve for a supported language to obtain a fresh SymbolHandle.");
            return false;
        }

        error = null;
        return true;
    }

    public async Task<(SymbolResolveSuccess? Success, SymbolQueryError? Error)> ResolveByNameAsync(
        IWorkspaceSession session,
        string name,
        string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_softBudgets.SingleProjectCompile <= TimeSpan.Zero) deadline.Cancel();
        else deadline.CancelAfter(_softBudgets.SingleProjectCompile);
        var previousCaller = ResolveBudgetContext.CallerCancellation.Value;
        ResolveBudgetContext.CallerCancellation.Value = cancellationToken;
        try
        {
            var result = await ResolveByNameCoreAsync(session, name, projectId, deadline.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Error is SoftBudgetExceededError) return result;
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            var projects = session.Solution.Projects.Select(p => (Id: p.Id.Id.ToString("D"), p.Name))
                .Concat(session.FSharpSnapshot.Projects.Select(p => (Id: p.ProjectId, p.Name)))
                .Where(p => string.IsNullOrWhiteSpace(projectId) || string.Equals(p.Id, projectId, StringComparison.OrdinalIgnoreCase))
                .DistinctBy(p => p.Id)
                .ToArray();
            var coverage = projects.Length == 0 ? "" : $" Scope coverage unverified: {string.Join(", ", projects.Take(5).Select(p => p.Name))}.";
            return (null, new SoftBudgetExceededError(
                $"Timed out while resolving '{name}'; project scope was not fully searched.{coverage}",
                "Pass projectId from workspace_list_projects, or retry symbol_resolve.")
            {
                PartialResolve = new([], projects.Select(p => p.Id).ToArray()),
            });
        }
        finally
        {
            ResolveBudgetContext.CallerCancellation.Value = previousCaller;
        }
    }

    private async Task<(SymbolResolveSuccess? Success, SymbolQueryError? Error)> ResolveByNameCoreAsync(
        IWorkspaceSession session, string name, string? projectId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return (null, new SymbolNotFoundError(
                "Symbol name is empty.",
                "Pass a type or member name / FQN to symbol_resolve."));
        }

        if (!string.IsNullOrWhiteSpace(projectId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var adapter = ForProjectId(session, projectId);
            if (adapter is null)
            {
                return (null, new SymbolNotFoundError(
                    $"No project with projectId '{projectId}' is in the ready workspace.",
                    "Call workspace_list_projects for valid projectId values, then retry symbol_resolve."));
            }

            return await adapter
                .ResolveByNameAsync(session, name, projectId, cancellationToken)
                .ConfigureAwait(false);
        }

        ILanguageAdapter? primary = null;
        var fallbacks = new List<ILanguageAdapter>();
        foreach (var adapter in _adapters)
        {
            if (primary is null &&
                (adapter.OwnsLanguage(CSharpLanguage) || adapter.OwnsLanguage(VbLanguage)))
            {
                primary = adapter;
            }
            else
            {
                fallbacks.Add(adapter);
            }
        }

        if (primary is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var roslyn = await primary
                .ResolveByNameAsync(session, name, projectId: null, cancellationToken)
                .ConfigureAwait(false);
            if (roslyn.Error is SoftBudgetExceededError or SymbolAmbiguousError)
            {
                return roslyn;
            }

            if (roslyn.Success is not null &&
                await IsSourceDefiningAsync(primary, session, roslyn.Success.Handle, cancellationToken)
                    .ConfigureAwait(false))
            {
                return roslyn;
            }

            foreach (var fallback in fallbacks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var hit = await fallback
                    .ResolveByNameAsync(session, name, projectId: null, cancellationToken)
                    .ConfigureAwait(false);
                if (hit.Success is not null || hit.Error is not SymbolNotFoundError)
                {
                    return hit;
                }
            }

            if (roslyn.Success is not null || roslyn.Error is not null)
            {
                return roslyn;
            }
        }
        else
        {
            foreach (var fallback in fallbacks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var hit = await fallback
                    .ResolveByNameAsync(session, name, projectId: null, cancellationToken)
                    .ConfigureAwait(false);
                if (hit.Success is not null || hit.Error is not SymbolNotFoundError)
                {
                    return hit;
                }
            }
        }

        return (null, new SymbolNotFoundError(
            $"No symbol named '{name}' was found in the ready workspace.",
            name.Trim().Contains('.')
                ? "For a 'Type.Member' name, resolve the type part with symbol_resolve first and call symbol_members on its handle; otherwise confirm the FQN or pass projectId from workspace_list_projects."
                : "Confirm the name/FQN (and optional projectId), then call symbol_resolve again."));
    }

    public Task<(SymbolResolveSuccess? Success, SymbolQueryError? Error)> GetSummaryAsync(
        IWorkspaceSession session,
        string handle,
        CancellationToken cancellationToken = default) =>
        Dispatch(handle, adapter => adapter.GetSummaryAsync(session, handle, cancellationToken));

    /// <summary>
    /// Position entry (ADR-0001 Amendment 7): selects exactly one adapter by
    /// the owning document's project language — an F# document routes to the
    /// FCS adapter (its documents live in <c>session.FSharpSnapshot</c>,
    /// Amendment 5); everything else routes to the Roslyn adapter. The adapter
    /// re-enumerates its own document set, so multi-document matches
    /// (linked files / multi-TFM / generated) and DocumentNotInWorkspace stay
    /// inside the adapter.
    /// </summary>
    public async Task<(SymbolResolveAtSuccess? Success, SymbolQueryError? Error)> ResolveAtPositionAsync(
        IWorkspaceSession session,
        string path,
        int line,
        int column,
        string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        ILanguageAdapter? selected = null;
        foreach (var documentId in session.Solution.GetDocumentIdsWithFilePath(path))
        {
            var document = session.Solution.GetDocument(documentId);
            if (document is null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(projectId) &&
                !string.Equals(document.Project.Id.Id.ToString("D"), projectId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            selected = ForProject(document.Project);
            if (selected is not null)
            {
                break;
            }
        }

        if (selected is null &&
            session.FSharpSnapshot.Projects
                .Where(project => string.IsNullOrWhiteSpace(projectId) ||
                                  string.Equals(project.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                .SelectMany(project => project.Documents)
                .Any(document => PositionPaths.Equal(document.Path, path)) &&
            TryGet(FSharpLanguage, out var fsAdapter))
        {
            selected = fsAdapter;
        }

        selected ??= TryGet(CSharpLanguage, out var roslynAdapter) ? roslynAdapter : null;
        if (selected is null)
        {
            return (null, new DocumentNotInWorkspaceError(
                $"No document '{path}' is part of the ready workspace.",
                "Feed filePath from project_diagnostics / symbol_find_references / symbol_goto_definition verbatim, or check workspace_list_projects for the right projectId."));
        }

        return await selected
            .ResolveAtPositionAsync(session, path, line, column, projectId, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<(SymbolDefinitionSuccess? Success, SymbolQueryError? Error)> GetDefinitionAsync(
        IWorkspaceSession session,
        string handle,
        CancellationToken cancellationToken = default) =>
        Dispatch(handle, adapter => adapter.GetDefinitionAsync(session, handle, cancellationToken));

    public Task<(SymbolAttributionSuccess? Success, SymbolQueryError? Error)> GetAttributionAsync(
        IWorkspaceSession session,
        string handle,
        CancellationToken cancellationToken = default) =>
        Dispatch(handle, adapter => adapter.GetAttributionAsync(session, handle, cancellationToken));

    public Task<(PagedResult<MemberListItem>? Success, SymbolQueryError? Error)> GetMembersAsync(
        IWorkspaceSession session,
        string handle,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default) =>
        Dispatch(handle, adapter => adapter.GetMembersAsync(session, handle, limit, cursor, cancellationToken));

    public Task<(PagedResult<ImplementationItem>? Success, SymbolQueryError? Error)> FindImplementationsAsync(
        IWorkspaceSession session,
        string handle,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default) =>
        Dispatch(handle, adapter => adapter.FindImplementationsAsync(session, handle, limit, cursor, cancellationToken));

    public Task<(PagedResult<HierarchyItem>? Success, SymbolQueryError? Error)> GetTypeHierarchyAsync(
        IWorkspaceSession session,
        string handle,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default) =>
        Dispatch(handle, adapter => adapter.GetTypeHierarchyAsync(session, handle, limit, cursor, cancellationToken));

    public Task<(PagedResult<CallerLocationItem>? Success, SymbolQueryError? Error)> FindCallersAsync(
        IWorkspaceSession session,
        string handle,
        bool entireSolution = false,
        int? limit = null,
        string? cursor = null,
        TimeSpan? softBudget = null,
        CancellationToken cancellationToken = default) =>
        Dispatch(handle, adapter => adapter.FindCallersAsync(
            session, handle, entireSolution, limit, cursor, softBudget, cancellationToken));

    public Task<(PagedResult<ReferenceLocationItem>? Success, SymbolQueryError? Error)> FindReferencesAsync(
        IWorkspaceSession session,
        string handle,
        bool entireSolution = false,
        int? limit = null,
        string? cursor = null,
        TimeSpan? softBudget = null,
        CancellationToken cancellationToken = default) =>
        Dispatch(
            handle,
            adapter => adapter.FindReferencesAsync(
                session, handle, entireSolution, limit, cursor, softBudget, cancellationToken));

    public Task<(SymbolSourceSuccess? Success, SymbolQueryError? Error)> GetSourceAsync(
        IWorkspaceSession session,
        string handle,
        int? maxChars = null,
        CancellationToken cancellationToken = default) =>
        Dispatch(handle, adapter => adapter.GetSourceAsync(
            session, handle, NormalizeMaxChars(maxChars), cancellationToken));

    private static int NormalizeMaxChars(int? maxChars) =>
        maxChars is null or <= 0
            ? SymbolSourceText.DefaultMaxChars
            : Math.Min(maxChars.Value, SymbolSourceText.MaxCharsCap);

    public Task<(RenamePreviewDraft? Draft, SymbolQueryError? Error)> BuildRenamePreviewAsync(
        IWorkspaceSession session,
        string handle,
        string newName,
        bool includeDocMentions = false,
        CancellationToken cancellationToken = default) =>
        Dispatch(
            handle,
            adapter => adapter.BuildRenamePreviewAsync(
                session, handle, newName, includeDocMentions, cancellationToken));

    private Task<(T? Success, SymbolQueryError? Error)> Dispatch<T>(
        string handle,
        Func<ILanguageAdapter, Task<(T? Success, SymbolQueryError? Error)>> action)
        where T : class
    {
        if (!TryGetForHandle(handle, out var adapter, out var error))
        {
            return Task.FromResult<(T? Success, SymbolQueryError? Error)>((null, error));
        }

        return action(adapter);
    }

    private static async Task<bool> IsSourceDefiningAsync(
        ILanguageAdapter adapter,
        IWorkspaceSession session,
        string handle,
        CancellationToken cancellationToken)
    {
        var (definition, _) = await adapter
            .GetDefinitionAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        return definition?.Locations.Any(static l =>
            string.Equals(l.DeclarationAvailability, DeclarationAvailability.InSource, StringComparison.Ordinal))
            == true;
    }
}
