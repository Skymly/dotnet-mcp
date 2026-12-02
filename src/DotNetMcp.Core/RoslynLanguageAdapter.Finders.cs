using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Rename;

namespace DotNetMcp.Core;

public sealed partial class RoslynLanguageAdapter
{
    // Find-references paging lanes: stage 0 walks scoped documents, stage 1
    // walks the Exact XAML usage list once source hits are exhausted.
    private const int XamlReferencesStage = 1;
    private readonly object _xamlReferenceGate = new();
    private readonly Dictionary<(string Handle, bool Entire), XamlReferenceProgress> _xamlReferenceProgress = new();
    private long? _xamlReferenceEpoch;
    private const int MaxCachedFinderScopes = 16;
    private static readonly ConditionalWeakTable<
        Solution, ConcurrentDictionary<(ProjectId? DefiningProject, bool EntireSolution), IReadOnlyList<Document>>>
        OrderedFinderScopes = new();
    private static readonly ConditionalWeakTable<IReadOnlyList<Document>, string[]> XamlFinderProjects = new();
    private static readonly ConditionalWeakTable<
        Solution, ConcurrentDictionary<(long Epoch, string Handle), IReadOnlyList<(ISymbol Symbol, Project Project)>>>
        ImplementationTargets = new();

    public async Task<(PagedResult<ImplementationItem>? Success, SymbolQueryError? Error)> FindImplementationsAsync(
        IWorkspaceSession session,
        string handle,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {

        var epoch = session.Epoch;
        var (project, symbol, error) = await TryResolveHandleAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        var pageLimit = ClampLimit(limit);
        if (!SoftBudgetPage.TryReadOffset(
                cursor,
                epoch,
                "symbol_find_implementations",
                handle,
                out var offset,
                out var cursorError))
        {
            return (null, cursorError);
        }

        var ordered = await FindImplementationTargetsAsync(session, project!, symbol!, handle, cancellationToken)
            .ConfigureAwait(false);

        if (offset > ordered.Count)
        {
            return (null, SoftBudgetPage.PastEnd("symbol_find_implementations", "the implementation list"));
        }

        var slice = ordered.Skip(offset).Take(pageLimit).ToList();
        var items = new List<ImplementationItem>(slice.Count);
        foreach (var (impl, owner) in slice)
        {
            var (item, mapError) = await ToImplementationItemAsync(session, owner, impl, cancellationToken)
                .ConfigureAwait(false);
            if (mapError is not null)
            {
                return (null, mapError);
            }

            items.Add(item!);
        }

        var nextOffset = offset + items.Count;
        return (SoftBudgetPage.Finish(
            items,
            moreItems: nextOffset < ordered.Count,
            budgetHit: false,
            () => MemberPageCursor.Encode(epoch, nextOffset, "symbol_find_implementations", handle),
            "symbol_find_implementations",
            ordered.Count == 0
                ? "No implementations or derived types found."
                : "Implementation page complete."), null);
    }

    private static async Task<IReadOnlyList<(ISymbol Symbol, Project Project)>> FindImplementationTargetsAsync(
        IWorkspaceSession session, Project project, ISymbol symbol, string handle, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var solution = session.Solution;
        var targets = ImplementationTargets.GetOrCreateValue(solution);
        var key = (session.Epoch, handle);
        if (targets.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var found = new List<ISymbol>();
        var implementations = await SymbolFinder
            .FindImplementationsAsync(symbol, solution, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        found.AddRange(implementations);
        if (symbol is IMethodSymbol or IPropertySymbol or IEventSymbol
            && symbol.ContainingType?.TypeKind == TypeKind.Class
            && (symbol.IsVirtual || symbol.IsAbstract || symbol.IsOverride))
        {
            var overrides = await SymbolFinder
                .FindOverridesAsync(symbol, session.Solution, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            found.AddRange(overrides);
        }

        if (symbol is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } type)
        {
            var derived = await SymbolFinder.FindDerivedClassesAsync(type, solution, transitive: true,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            found.AddRange(derived);
        }
        else if (symbol is INamedTypeSymbol { TypeKind: TypeKind.Interface } iface)
        {
            var derived = await SymbolFinder.FindDerivedInterfacesAsync(iface, solution, transitive: true,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            found.AddRange(derived);
        }

        var ordered = found
            .Where(s => !SymbolEqualityComparer.Default.Equals(s, symbol))
            .Select(s => (Symbol: s, Project: ProjectForSymbol(solution, s, project, cancellationToken), Signature: HandleSignature(s)))
            .DistinctBy(m => (m.Project.Id.Id, m.Signature))
            .OrderBy(m => m.Signature, StringComparer.Ordinal)
            .ThenBy(m => m.Project.Id.Id.ToString("D"), StringComparer.Ordinal)
            .Select(static m => (m.Symbol, m.Project))
            .ToArray();

        // Retain small finished searches for repeated queries and continuation pages.
        if (ordered.Length <= MaxMemberPageLimit)
        {
            if (targets.Count >= MaxCachedFinderScopes)
            {
                targets.Clear();
            }

            targets.TryAdd(key, ordered);
        }

        return ordered;
    }

    public async Task<(PagedResult<HierarchyItem>? Success, SymbolQueryError? Error)> GetTypeHierarchyAsync(
        IWorkspaceSession session,
        string handle,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {

        var epoch = session.Epoch;
        var (project, symbol, error) = await TryResolveHandleAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        if (symbol is not INamedTypeSymbol type)
        {
            return (null, new SymbolNotFoundError(
                "Handle does not refer to a named type; type hierarchy requires a type SymbolHandle.",
                "Call symbol_resolve for a type name/FQN, then call symbol_type_hierarchy with that handle."));
        }

        var pageLimit = ClampLimit(limit);
        var chain = new List<HierarchyItem>();
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            var (owner, source) = await SourceOwnerAsync(session.Solution, project!, current, cancellationToken)
                .ConfigureAwait(false);
            var success = ToSuccess(owner, current, source);
            chain.Add(new HierarchyItem(HierarchyRelationKind.BaseType, success.Handle, success.Summary));
        }

        foreach (var iface in type.AllInterfaces.OrderBy(SymbolKey, StringComparer.Ordinal))
        {
            var (owner, source) = await SourceOwnerAsync(session.Solution, project!, iface, cancellationToken)
                .ConfigureAwait(false);
            var success = ToSuccess(owner, iface, source);
            chain.Add(new HierarchyItem(HierarchyRelationKind.Interface, success.Handle, success.Summary));
        }

        return SoftBudgetPage.Page(
            chain,
            epoch,
            budgetHit: false,
            cursor,
            pageLimit,
            "symbol_type_hierarchy",
            handle,
            "Type has no base types or interfaces.",
            "Type hierarchy page complete.",
            "the type hierarchy");
    }

    public async Task<(PagedResult<CallerLocationItem>? Success, SymbolQueryError? Error)> FindCallersAsync(
        IWorkspaceSession session,
        string handle,
        bool entireSolution = false,
        int? limit = null,
        string? cursor = null,
        TimeSpan? softBudget = null,
        CancellationToken cancellationToken = default)
    {
        var solution = session.Solution;
        var (project, symbol, error) = await TryResolveHandleAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        if (symbol is not IMethodSymbol)
        {
            return (null, new SymbolNotFoundError(
                "Handle does not refer to a method; callers require a method SymbolHandle.",
                "Call symbol_resolve for a method name/FQN, then call symbol_find_callers with that handle."));
        }

        var pageLimit = ClampLimit(limit);
        var requested = softBudget ?? (entireSolution
            ? _softBudgets.FindRefsEntireSolution
            : _softBudgets.FindRefsScoped);
        var budget = FinderDocumentScan.ResolveBudget(
            requested,
            entireSolution
                ? SoftBudgetOptions.Default.FindRefsEntireSolution
                : SoftBudgetOptions.Default.FindRefsScoped);
        if (!SoftBudgetPage.TryReadFindRefs(
                cursor,
                session.Epoch,
                entireSolution,
                "symbol_find_callers",
                handle,
                out var docIndex,
                out var locOffset,
                out _,
                out var cursorError,
                scopeMismatchMessage: "Cursor scope does not match the entireSolution parameter for this request."))
        {
            return (null, cursorError);
        }

        var documents = await OrderedScopedDocumentsAsync(solution, project!, entireSolution, cancellationToken)
            .ConfigureAwait(false);
        var coverageDescription = await FinderScopeCoverage
            .DescribeScopeAsync(solution, symbol!, documents, handle, cancellationToken, session.EvaluatedReferences)
            .ConfigureAwait(false);

        return await PageFinderHitsAsync<CallerLocationItem>(
                session,
                handle,
                scopeKey: entireSolution ? "callers-entire" : "callers-closure",
                entireSolution,
                tool: "symbol_find_callers",
                documents,
                budget,
                pageLimit,
                docIndex,
                locOffset,
                coverageDescription,
                noun: "Caller",
                async (scan, ct) =>
                {
                    var callers = await SymbolFinder
                        .FindCallersAsync(symbol!, solution, scan.ToImmutableHashSet(), ct)
                        .ConfigureAwait(false);
                    var aligned = new List<IReadOnlyList<CallerLocationItem>>(scan.Count);
                    foreach (var doc in scan)
                    {
                        aligned.Add(await FlattenCallerHitsForDocumentAsync(session, doc, callers, ct)
                            .ConfigureAwait(false));
                    }

                    return aligned;
                },
                emptyMessage: "No direct callers found.",
                completeMessage: "Caller page complete.",
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<(PagedResult<ReferenceLocationItem>? Success, SymbolQueryError? Error)> FindReferencesAsync(
        IWorkspaceSession session,
        string handle,
        bool entireSolution = false,
        int? limit = null,
        string? cursor = null,
        TimeSpan? softBudget = null,
        CancellationToken cancellationToken = default)
    {
        const string emptyMessage = "No references found in the selected scope.";
        const string completeMessage = "Reference page complete.";
        var solution = session.Solution;
        var (project, symbol, error) = await TryResolveHandleAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        var pageLimit = ClampLimit(limit);
        var requested = softBudget ?? (entireSolution
            ? _softBudgets.FindRefsEntireSolution
            : _softBudgets.FindRefsScoped);
        var budget = FinderDocumentScan.ResolveBudget(
            requested,
            entireSolution
                ? SoftBudgetOptions.Default.FindRefsEntireSolution
                : SoftBudgetOptions.Default.FindRefsScoped);
        if (!SoftBudgetPage.TryReadFindRefs(
                cursor,
                session.Epoch,
                entireSolution,
                "symbol_find_references",
                handle,
                out var docIndex,
                out var locOffset,
                out var stage,
                out var cursorError,
                scopeMismatchMessage: "Cursor scope does not match the entireSolution parameter for this request."))
        {
            return (null, cursorError);
        }

        var xamlSource = (session as IXamlUsageSourceProvider)?.XamlUsageSource;
        if (stage != 0)
        {
            // Stage-1 cursors are only issued while a XAML source is wired;
            // anything else is stale for this session.
            if (stage != XamlReferencesStage || xamlSource is null)
            {
                return (null, SoftBudgetPage.PastEnd("symbol_find_references", "the XAML usage list"));
            }

            var scoped = await OrderedScopedDocumentsAsync(solution, project!, entireSolution, cancellationToken)
                .ConfigureAwait(false);
            var scopedCoverageDescription = await FinderScopeCoverage
                .DescribeScopeAsync(solution, symbol!, scoped, handle, cancellationToken, session.EvaluatedReferences)
                .ConfigureAwait(false);
            return await PageXamlReferenceHitsAsync(
                    session,
                    symbol!,
                    handle,
                    entireSolution,
                    xamlSource,
                    scoped,
                    budget,
                    pageLimit,
                    docIndex,
                    locOffset,
                    scopedCoverageDescription,
                    [],
                    Stopwatch.StartNew(),
                    sourceWork: false,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        // One wall-clock shared by the source scan and the XAML lane: whatever
        // the document walk already spent does not reset for stage 1.
        var clock = Stopwatch.StartNew();
        var documents = await OrderedScopedDocumentsAsync(solution, project!, entireSolution, cancellationToken)
            .ConfigureAwait(false);
        var coverageDescription = await FinderScopeCoverage
            .DescribeScopeAsync(solution, symbol!, documents, handle, cancellationToken, session.EvaluatedReferences)
            .ConfigureAwait(false);

        var (slice, scanError) = await ScanFinderHitsAsync<ReferenceLocationItem>(
                session,
                handle,
                scopeKey: entireSolution ? "refs-entire" : "refs-closure",
                documents,
                budget,
                pageLimit,
                docIndex,
                locOffset,
                async (scan, ct) =>
                {
                    var referenced = await FindRefsScopes
                        .FindReferencesInDocumentsAsync(symbol!, solution, scan.ToImmutableHashSet(), ct)
                        .ConfigureAwait(false);
                    var aligned = new List<IReadOnlyList<ReferenceLocationItem>>(scan.Count);
                    foreach (var doc in scan)
                    {
                        aligned.Add(await FlattenReferenceHitsForDocumentAsync(session, doc, referenced, ct)
                            .ConfigureAwait(false));
                    }

                    return aligned;
                },
                tool: "symbol_find_references",
                cancellationToken)
            .ConfigureAwait(false);
        if (scanError is not null)
        {
            return (null, scanError);
        }

        if (!slice!.Exhausted)
        {
            return (ApplyScopeCoverage(
                SoftBudgetPage.Finish(
                    slice.Items,
                    moreItems: true,
                    budgetHit: slice.TruncatedByBudget,
                    () => FindRefsPageCursor.Encode(
                        session.Epoch, entireSolution, slice.NextDoc, slice.NextLoc,
                        "symbol_find_references", handle),
                    "symbol_find_references",
                    slice.Items.Count == 0 ? emptyMessage : completeMessage),
                finished: false,
                coverageDescription,
                noun: "Reference"), null);
        }

        if (xamlSource is null)
        {
            return (ApplyScopeCoverage(
                SoftBudgetPage.Finish(
                    slice.Items,
                    moreItems: false,
                    budgetHit: false,
                    static () => string.Empty,
                    "symbol_find_references",
                    slice.Items.Count == 0 ? emptyMessage : completeMessage),
                finished: true,
                coverageDescription,
                noun: "Reference"), null);
        }

        var progress = GetXamlReferenceProgress(session.Epoch, handle, entireSolution, create: true);
        if (progress is null)
            return (null, new StaleCursorError("XAML reference progress belongs to an older workspace epoch.",
                "Call symbol_find_references again without a cursor."));
        return await PageXamlReferenceHitsAsync(
                session, symbol!, handle, entireSolution, xamlSource, documents, budget, pageLimit,
                0, 0, coverageDescription, slice.Items, clock, sourceWork: documents.Count > 0, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<(PagedResult<ReferenceLocationItem>? Success, SymbolQueryError? Error)> PageXamlReferenceHitsAsync(
        IWorkspaceSession session,
        ISymbol symbol,
        string handle,
        bool entireSolution,
        IXamlUsageSource xamlSource,
        IReadOnlyList<Document> documents,
        TimeSpan budget,
        int pageLimit,
        int projectIndex,
        int locOffset,
        string? coverageDescription,
        List<ReferenceLocationItem> page,
        Stopwatch clock,
        bool sourceWork,
        CancellationToken cancellationToken)
    {
        var progress = GetXamlReferenceProgress(
            session.Epoch, handle, entireSolution, create: projectIndex == 0 && locOffset == 0);
        if (progress is null)
        {
            return (null, new StaleCursorError("XAML reference progress is no longer available.",
                "Call symbol_find_references again without a cursor."));
        }
        var projectIds = XamlFinderProjects.GetValue(documents, static scope => scope
            .Select(static d => d.Project.Id.Id)
            .Distinct()
            .Select(static id => id.ToString("D"))
            .Order(StringComparer.Ordinal)
            .ToArray());
        if (projectIndex > projectIds.Length || (projectIndex == projectIds.Length && locOffset != 0))
            return (null, SoftBudgetPage.PastEnd("symbol_find_references", "the XAML project list"));
        var target = XamlTargetFor(session, handle, symbol, cancellationToken);
        var processed = false;
        var budgetHit = false;
        await progress.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (projectIndex < projectIds.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((processed || sourceWork) && clock.Elapsed >= budget)
                {
                    budgetHit = true;
                    break;
                }
                if (projectIndex > progress.Projects.Count)
                    return (null, SoftBudgetPage.PastEnd("symbol_find_references", "the XAML project list"));
                if (projectIndex == progress.Projects.Count)
                {
                    var usages = await xamlSource.GetUsagesAsync(
                        session, projectIds[projectIndex], cancellationToken).ConfigureAwait(false);
                    var found = new List<ReferenceLocationItem>();
                    foreach (var usage in usages)
                    {
                        if (usage.Confidence != XamlUsageConfidence.Exact || !target.Matches(usage)) continue;
                        var key = (PositionPaths.Key(usage.FilePath), usage.Start, usage.Length, usage.Kind, usage.SymbolKey);
                        if (progress.Seen.Add(key)) found.Add(ToXamlReferenceItem(usage));
                    }
                    progress.Projects.Add(found);
                }
                processed = true;
                var items = progress.Projects[projectIndex];
                if (locOffset > items.Count)
                    return (null, SoftBudgetPage.PastEnd("symbol_find_references", "the XAML usage list"));
                if (page.Count >= pageLimit && locOffset < items.Count) break;
                var count = Math.Min(pageLimit - page.Count, items.Count - locOffset);
                page.AddRange(items.Skip(locOffset).Take(count));
                locOffset += count;
                if (locOffset == items.Count)
                {
                    projectIndex++;
                    locOffset = 0;
                }
                else break;
            }
        }
        finally
        {
            progress.Gate.Release();
        }
        var moreItems = projectIndex < projectIds.Length;
        return (ApplyScopeCoverage(
            SoftBudgetPage.Finish(
                page,
                moreItems: moreItems,
                budgetHit: budgetHit,
                () => FindRefsPageCursor.Encode(
                    session.Epoch, entireSolution, projectIndex, locOffset,
                    "symbol_find_references", handle, stage: XamlReferencesStage),
                "symbol_find_references",
                page.Count == 0
                    ? "No references found in the selected scope."
                    : "Reference page complete."),
            finished: !moreItems,
            coverageDescription,
            noun: "Reference"), null);
    }

    private XamlReferenceProgress? GetXamlReferenceProgress(long epoch, string handle, bool entire, bool create)
    {
        lock (_xamlReferenceGate)
        {
            if (_xamlReferenceEpoch is not null && epoch < _xamlReferenceEpoch) return null;
            if (_xamlReferenceEpoch is null || epoch > _xamlReferenceEpoch)
            {
                _xamlReferenceProgress.Clear();
                _xamlReferenceEpoch = epoch;
            }
            var key = (handle, entire);
            if (_xamlReferenceProgress.TryGetValue(key, out var progress)) return progress;
            if (!create) return null;
            if (_xamlReferenceProgress.Count >= 128)
            {
                _xamlReferenceProgress.Clear();
            }
            progress = new XamlReferenceProgress();
            _xamlReferenceProgress.Add(key, progress);
            return progress;
        }
    }

    private sealed class XamlReferenceProgress
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public List<IReadOnlyList<ReferenceLocationItem>> Projects { get; } = [];
        public HashSet<(string Path, int Start, int Length, XamlUsageKind Kind, string SymbolKey)> Seen { get; } = [];
    }

    private readonly record struct XamlTarget(string Handle, string? Assembly, string Signature)
    {
        internal bool Matches(XamlUsagePoint usage) =>
            Assembly is null
                ? usage.TargetAssembly is null && string.Equals(usage.Handle, Handle, StringComparison.Ordinal)
                : string.Equals(usage.TargetAssembly, Assembly, StringComparison.Ordinal) &&
                    string.Equals(usage.SymbolKey, Signature, StringComparison.Ordinal);
    }

    private static XamlTarget XamlTargetFor(
        IWorkspaceSession session, string handle, ISymbol symbol,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizePositionSymbol(symbol);
        var assembly = normalized.ContainingAssembly;
        var external = assembly is not null &&
            session.Solution.GetProject(assembly, cancellationToken) is null &&
            !normalized.Locations.Any(l => l.IsInSource && l.SourceTree is not null &&
                session.Solution.GetDocument(l.SourceTree) is not null);
        var canonicalHandle = SymbolHandle.TryParse(handle, out var parsed, out _)
            ? parsed!.Format()
            : handle;
        return new XamlTarget(
            canonicalHandle,
            external ? assembly!.Identity.ToString() : null,
            SymbolKey(normalized));
    }

    private static ReferenceLocationItem ToXamlReferenceItem(XamlUsagePoint usage) =>
        new(
            DeclarationAvailability.InSource,
            SymbolOrigin.Handwritten,
            usage.FilePath,
            usage.Start,
            usage.Length,
            usage.Line,
            usage.Column,
            usage.EndLine,
            usage.EndColumn,
            usage.ProjectId,
            ReferenceLocationKind.Reference,
            usage.Kind);

    private static async Task<IReadOnlyList<Document>> OrderedScopedDocumentsAsync(
        Solution solution,
        Project project,
        bool entireSolution,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var scopes = OrderedFinderScopes.GetOrCreateValue(solution);
        var key = (entireSolution ? null : project.Id, entireSolution);
        if (scopes.TryGetValue(key, out var ordered))
        {
            return ordered;
        }

        var scope = entireSolution
            ? FindRefsScopeKind.EntireSolution
            : FindRefsScopeKind.DependencyClosure;
        var documents = await FindRefsScopes
            .DocumentsForScopeAsync(solution, project, scope, cancellationToken)
            .ConfigureAwait(false);
        ordered = documents
            .OrderBy(d => d.Project.Name, StringComparer.Ordinal)
            .ThenBy(d => d.Name, StringComparer.Ordinal)
            .ThenBy(d => d.Id.Id)
            .ToArray();

        // Keep the canonical cursor order for the immutable solution. Bound
        // retained closure lists since many projects can share the same dependents.
        if (scopes.Count >= MaxCachedFinderScopes)
        {
            scopes.Clear();
        }

        return scopes.GetOrAdd(key, ordered);
    }

    private async Task<(PagedResult<T>? Success, SymbolQueryError? Error)> PageFinderHitsAsync<T>(
        IWorkspaceSession session,
        string handle,
        string scopeKey,
        bool entireSolution,
        string tool,
        IReadOnlyList<Document> documents,
        TimeSpan budget,
        int pageLimit,
        int docIndex,
        int locOffset,
        string? coverageDescription,
        string noun,
        Func<IReadOnlyList<Document>, CancellationToken, Task<IReadOnlyList<IReadOnlyList<T>>>> findAligned,
        string emptyMessage,
        string completeMessage,
        CancellationToken cancellationToken)
    {
        var (slice, error) = await ScanFinderHitsAsync<T>(
                session,
                handle,
                scopeKey,
                documents,
                budget,
                pageLimit,
                docIndex,
                locOffset,
                findAligned,
                tool,
                cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        return (ApplyScopeCoverage(
            SoftBudgetPage.Finish(
                slice!.Items,
                moreItems: !slice.Exhausted,
                budgetHit: slice.TruncatedByBudget,
                () => FindRefsPageCursor.Encode(session.Epoch, entireSolution, slice.NextDoc, slice.NextLoc, tool, handle),
                tool,
                slice.Items.Count == 0 ? emptyMessage : completeMessage),
            finished: slice!.Exhausted,
            coverageDescription,
            noun), null);
    }

    /// <summary>
    /// Issue #559: when declared-scope projects could not be searched at all,
    /// a finished page reports the coverage gap instead of the complete/empty
    /// message, and a truncated page appends it — the message never claims a
    /// completeness the engine could not deliver.
    /// </summary>
    private static PagedResult<T> ApplyScopeCoverage<T>(
        PagedResult<T> page,
        bool finished,
        string? coverageDescription,
        string noun)
    {
        if (coverageDescription is null)
        {
            return page;
        }

        return page with
        {
            Message = finished
                ? $"{noun} page coverage is incomplete: {coverageDescription}."
                : $"{page.Message} Scope coverage is incomplete: {coverageDescription}."
        };
    }

    private async Task<(FinderSlice<T>? Slice, SymbolQueryError? Error)> ScanFinderHitsAsync<T>(
        IWorkspaceSession session,
        string handle,
        string scopeKey,
        IReadOnlyList<Document> documents,
        TimeSpan budget,
        int pageLimit,
        int docIndex,
        int locOffset,
        Func<IReadOnlyList<Document>, CancellationToken, Task<IReadOnlyList<IReadOnlyList<T>>>> findAligned,
        string tool,
        CancellationToken cancellationToken)
    {
        if (docIndex > documents.Count || (docIndex == documents.Count && locOffset > 0))
        {
            return (null, new StaleCursorError(
                "Cursor document index is past the end of the scoped document list.",
                $"Call {tool} again without a cursor to start a fresh page."));
        }

        var cache = session as IWorkspaceSessionCaches;
        IReadOnlyList<IReadOnlyList<T>>? byDocument = null;
        var fromCache = cache?.FindHits.TryGetByDocument(session.Epoch, handle, scopeKey, out byDocument) == true;
        var truncatedByBudget = false;
        var scannedThrough = documents.Count;

        if (!fromCache)
        {
            try
            {
                var scan = await FinderDocumentScan.ScanAsync(
                        documents,
                        docIndex,
                        budget,
                        findAligned,
                        cancellationToken)
                    .ConfigureAwait(false);
                byDocument = scan.ByDocument;
                truncatedByBudget = scan.TruncatedByBudget;
                scannedThrough = scan.ScannedThrough;
                if (!truncatedByBudget && docIndex == 0 && locOffset == 0)
                {
                    cache?.FindHits.SetByDocument(session.Epoch, handle, scopeKey, scan.ByDocument);
                }
            }
            catch (UnreconciledGeneratedLocationException ex)
            {
                return (null, ex.Error);
            }
        }

        if (docIndex < scannedThrough && locOffset > byDocument![docIndex].Count)
        {
            return (null, new StaleCursorError(
                "Cursor location offset is past the end of hits for a document.",
                $"Call {tool} again without a cursor to start a fresh page."));
        }

        var (page, exhausted, nextDoc, nextLoc) = FinderDocumentScan.Slice(
            byDocument!, docIndex, locOffset, pageLimit, scannedThrough);
        return (new FinderSlice<T>(page, exhausted, nextDoc, nextLoc, truncatedByBudget), null);
    }

    private sealed record FinderSlice<T>(
        List<T> Items,
        bool Exhausted,
        int NextDoc,
        int NextLoc,
        bool TruncatedByBudget);

    private async Task<(ImplementationItem? Item, SymbolQueryError? Error)> ToImplementationItemAsync(
        IWorkspaceSession session,
        Project project,
        ISymbol symbol,
        CancellationToken cancellationToken)
    {
        var success = ToSuccess(project, symbol);
        var locations = new List<SymbolLocation>();
        foreach (var location in symbol.Locations)
        {
            var (mapped, mapError) = await ToSymbolLocationAsync(
                    session, project, location, cancellationToken)
                .ConfigureAwait(false);
            if (mapError is not null)
            {
                return (null, mapError);
            }

            locations.Add(mapped!);
        }

        return (new ImplementationItem(success.Handle, success.Summary, locations), null);
    }

    internal static Project ProjectForSymbol(
        Solution solution, ISymbol symbol, Project fallback, CancellationToken cancellationToken = default)
    {
        var source = symbol.Locations.FirstOrDefault(l => l.IsInSource && l.SourceTree is not null);
        if (source?.SourceTree is { } tree)
        {
            var document = solution.GetDocument(tree);
            if (document is not null)
            {
                return document.Project;
            }
        }

        return symbol.ContainingAssembly is { } assembly
            ? solution.GetProject(assembly, cancellationToken) ?? fallback
            : fallback;
    }

    private async Task<IReadOnlyList<CallerLocationItem>> FlattenCallerHitsForDocumentAsync(
        IWorkspaceSession session,
        Document document,
        IEnumerable<SymbolCallerInfo> callers,
        CancellationToken cancellationToken)
    {
        var items = new List<CallerLocationItem>();
        foreach (var caller in callers)
        {
            if (!caller.IsDirect)
            {
                continue;
            }

            var owner = ProjectForSymbol(session.Solution, caller.CallingSymbol, document.Project, cancellationToken);
            var success = ToSuccess(owner, caller.CallingSymbol);

            foreach (var location in caller.Locations)
            {
                if (!IsLocationInDocument(session.Solution, location, document))
                {
                    continue;
                }

                var (mapped, error) = await ToSymbolLocationAsync(
                        session, document.Project, location, cancellationToken)
                    .ConfigureAwait(false);
                if (error is not null)
                {
                    throw new UnreconciledGeneratedLocationException(error);
                }

                if (mapped is null ||
                    (mapped.DeclarationAvailability == DeclarationAvailability.None && mapped.FilePath is null))
                {
                    continue;
                }

                items.Add(new CallerLocationItem(
                    mapped.DeclarationAvailability,
                    mapped.Origin,
                    mapped.FilePath,
                    mapped.Start,
                    mapped.Length,
                    mapped.Line,
                    mapped.Column,
                    mapped.EndLine,
                    mapped.EndColumn,
                    document.Project.Id.Id.ToString("D"),
                    success.Handle,
                    success.Summary));
            }
        }

        return items;
    }

    private async Task<IReadOnlyList<ReferenceLocationItem>> FlattenReferenceHitsForDocumentAsync(
        IWorkspaceSession session,
        Document document,
        IEnumerable<Microsoft.CodeAnalysis.FindSymbols.ReferencedSymbol> referencedSymbols,
        CancellationToken cancellationToken)
    {
        var solution = session.Solution;
        var items = new List<ReferenceLocationItem>();
        foreach (var referenced in referencedSymbols)
        {
            foreach (var defLocation in referenced.Definition.Locations)
            {
                if (!IsLocationInDocument(solution, defLocation, document))
                {
                    continue;
                }

                var item = await ToReferenceLocationItemAsync(
                        session,
                        document,
                        defLocation,
                        ReferenceLocationKind.Definition,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (item is not null)
                {
                    items.Add(item);
                }
            }

            foreach (var referenceLocation in referenced.Locations)
            {
                if (referenceLocation.Document.Id != document.Id)
                {
                    continue;
                }

                var item = await ToReferenceLocationItemAsync(
                        session,
                        document,
                        referenceLocation.Location,
                        ReferenceLocationKind.Reference,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (item is not null)
                {
                    items.Add(item);
                }
            }
        }

        return items.DistinctBy(item => (
            item.ProjectId,
            item.FilePath is null ? string.Empty : PositionPaths.Key(item.FilePath),
            item.Start,
            item.Length,
            item.Kind)).ToList();
    }

    private static bool IsLocationInDocument(Solution solution, Location location, Document document)
    {
        if (!location.IsInSource || location.SourceTree is null)
        {
            return false;
        }

        var doc = solution.GetDocument(location.SourceTree);
        return doc is not null && doc.Id == document.Id;
    }

    private async Task<ReferenceLocationItem?> ToReferenceLocationItemAsync(
        IWorkspaceSession session,
        Document document,
        Location location,
        string kind,
        CancellationToken cancellationToken)
    {
        var (mapped, error) = await ToSymbolLocationAsync(
                session, document.Project, location, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            // Generated locations that cannot be reconciled must not be reported as Handwritten.
            throw new UnreconciledGeneratedLocationException(error);
        }

        if (mapped is null ||
            (mapped.DeclarationAvailability == DeclarationAvailability.None && mapped.FilePath is null))
        {
            return null;
        }

        return new ReferenceLocationItem(
            mapped.DeclarationAvailability,
            mapped.Origin,
            mapped.FilePath,
            mapped.Start,
            mapped.Length,
            mapped.Line,
            mapped.Column,
            mapped.EndLine,
            mapped.EndColumn,
            document.Project.Id.Id.ToString("D"),
            kind);
    }

    private sealed class UnreconciledGeneratedLocationException : Exception
    {
        public UnreconciledGeneratedLocationException(SymbolQueryError error)
        {
            Error = error;
        }

        public SymbolQueryError Error { get; }
    }

}
