using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Core;

/// <summary>
/// First-party / parameterless CodeFix host (Spike S6). No Visual Studio MEF catalog.
/// </summary>
public sealed class DiagnosticFixService
{
    private readonly LanguageAdapters _languages;
    private readonly SoftBudgetOptions _budgets;

    public DiagnosticFixService(LanguageAdapters? languages = null, SoftBudgetOptions? budgets = null)
    {
        _languages = languages ?? new LanguageAdapters([new RoslynLanguageAdapter(new GeneratorQueryService())]);
        _budgets = budgets ?? SoftBudgetOptions.Default;
    }

    public async Task<(DiagnosticFixListSuccess? Success, SymbolQueryError? Error)> ListFixesAsync(
        IWorkspaceSession session,
        string projectId,
        string diagnosticId,
        string? filePath,
        int? line,
        int? column,
        int? endLine,
        int? endColumn,
        CancellationToken cancellationToken = default)
    {
        var (document, diagnostic, error) = await ResolveOccurrenceAsync(
                session, projectId, diagnosticId, filePath, line, column, endLine, endColumn, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        var actions = await CollectTaggedActionsAsync(document!, diagnostic!, cancellationToken).ConfigureAwait(false);
        var locator = FixLocator(document!, diagnostic!);
        var items = actions
            .Select((action, index) => new DiagnosticFixItem(
                index, ActionReceipt.Create(session.Epoch, "diagnostics", locator, index, action),
                action.Action.Title, action.Action.EquivalenceKey))
            .ToArray();
        return (new DiagnosticFixListSuccess(items), null);
    }

    public async Task<(DiagnosticFixPreviewDraft? Draft, SymbolQueryError? Error)> BuildPreviewAsync(
        IWorkspaceSession session,
        string projectId,
        string diagnosticId,
        string? filePath,
        int? line,
        int? column,
        int? endLine,
        int? endColumn,
        int fixIndex,
        string? actionId,
        string? scope = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedScope = NormalizeScope(scope, out var scopeError);
        if (scopeError is not null)
        {
            return (null, scopeError);
        }

        var (document, diagnostic, error) = await ResolveOccurrenceAsync(
                session, projectId, diagnosticId, filePath, line, column, endLine, endColumn, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        var actions = await CollectTaggedActionsAsync(document!, diagnostic!, cancellationToken).ConfigureAwait(false);
        if (fixIndex < 0 || fixIndex >= actions.Count)
        {
            return (null, new FixIndexOutOfRangeError(
                $"fixIndex {fixIndex} is out of range for {actions.Count} available fix(es).",
                "Call diagnostics_list_fixes and pass a fixIndex from that list."));
        }

        var selected = actions[fixIndex];
        var expected = ActionReceipt.Create(session.Epoch, "diagnostics", FixLocator(document!, diagnostic!), fixIndex, selected);
        if (!string.Equals(actionId, expected, StringComparison.Ordinal))
        {
            return (null, new FixListEpochMismatchError(
                "The actionId does not match this fix at the current workspace epoch.",
                "Call diagnostics_list_fixes again and pass the fixIndex and actionId from the same row."));
        }
        var chosen = selected.Action;
        Solution? changed;
        if (normalizedScope == DiagnosticFixScopes.Document || normalizedScope == DiagnosticFixScopes.Project)
        {
            if (string.IsNullOrWhiteSpace(chosen.EquivalenceKey))
            {
                return (null, new FixAllUnavailableError(
                    $"This fix has no EquivalenceKey, so {normalizedScope}-scope Fix all is unavailable.",
                    "Call diagnostics_preview_fix with scope=occurrence, or pick a fix that reports an EquivalenceKey."));
            }

            if (normalizedScope == DiagnosticFixScopes.Project)
            {
                var (projectSolution, projectError) = await ApplyProjectScopeAsync(
                        document!, diagnostic!.Id, selected.Provider, chosen.EquivalenceKey,
                        CodeActionDocuments.GetProviders<CodeFixProvider>(document!.Project.Language), cancellationToken)
                    .ConfigureAwait(false);
                if (projectError is not null)
                {
                    return (null, projectError);
                }

                changed = projectSolution;
            }
            else
            {
                var (documentSolution, documentError) = await ApplyDocumentScopeAsync(
                        document!, diagnostic!.Id, selected.Provider, chosen.EquivalenceKey, cancellationToken)
                    .ConfigureAwait(false);
                if (documentError is not null)
                {
                    return (null, documentError);
                }

                changed = documentSolution;
            }
        }
        else
        {
            var applied = await CodeActionDocuments.ApplyActionAsync(chosen, cancellationToken).ConfigureAwait(false);
            if (applied.ProviderExceptionType is not null)
            {
                return (null, ProviderThrew(chosen.Title, applied.ProviderExceptionType));
            }

            changed = applied.Solution;
        }

        var (slices, sliceError) = await CodeActionDocuments.ToHandwrittenSlicesAsync(
                session.Solution,
                changed,
                () => new FixApplyFailedError(
                    $"CodeFix '{chosen.Title}' did not produce a handwritten document change.",
                    "Pick another fixIndex from diagnostics_list_fixes, or fix the code without this tool."),
                () => new GeneratedDocumentFixRefusedError(
                    "This Diagnostic fix would change a generated document.",
                    "Change the generator input (handwritten source / attribute) instead of applying a fix to generated output."),
                () => new DocumentAddOrRemoveRefusedError(
                    "This Diagnostic fix would add or remove documents; apply only edits to existing documents.",
                    "Pick another fixIndex from diagnostics_list_fixes that does not create or delete files, or make the change without this tool."),
                cancellationToken)
            .ConfigureAwait(false);
        if (sliceError is not null)
        {
            return (null, sliceError);
        }

        return (new DiagnosticFixPreviewDraft(
            chosen.Title,
            chosen.EquivalenceKey,
            normalizedScope,
            slices!,
            InvalidatedHandles: []), null);
    }

    private static string FixLocator(Document document, Diagnostic diagnostic) =>
        string.Join('\u001f', document.Project.Id.Id.ToString("D"), document.Id.Id.ToString("D"),
            diagnostic.Id, diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length);

    private async Task<(Document? Document, Diagnostic? Diagnostic, SymbolQueryError? Error)> ResolveOccurrenceAsync(
        IWorkspaceSession session,
        string projectId,
        string diagnosticId,
        string? filePath,
        int? line,
        int? column,
        int? endLine,
        int? endColumn,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return (null, null, new ProjectNotFoundError(
                "projectId is required to locate a diagnostic occurrence.",
                "Call workspace_list_projects, then project_diagnostics, then pass that projectId."));
        }

        if (string.IsNullOrWhiteSpace(diagnosticId))
        {
            return (null, null, new DiagnosticNotFoundError(
                "diagnosticId is required.",
                "Call project_diagnostics and pass the Id of the occurrence to fix."));
        }

        var adapter = _languages.ForProjectId(session, projectId);
        if (adapter is null)
        {
            return (null, null, new ProjectNotFoundError(
                $"No project with projectId '{projectId}' is in the ready workspace.",
                "Call workspace_list_projects for valid projectId values."));
        }

        if (!adapter.SupportsDiagnosticFix)
        {
            return (null, null, new FixLanguageNotSupportedError(
                "Diagnostic fix is not available for this language.",
                "Call diagnostics_list_fixes on a C# or VB project."));
        }

        var project = session.Solution.Projects.FirstOrDefault(p =>
            string.Equals(p.Id.Id.ToString("D"), projectId, StringComparison.OrdinalIgnoreCase));
        if (project is null)
        {
            return (null, null, new ProjectNotFoundError(
                $"No project with projectId '{projectId}' is in the ready workspace.",
                "Call workspace_list_projects for valid projectId values."));
        }

        Compilation compilation;
        try
        {
            compilation = await session.GetCompilationAsync(project.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            return (null, null, new CompilationUnavailableError(
                ex.Message,
                "Retry after workspace_status is ready; confirm the projectId with workspace_list_projects."));
        }

        var matches = compilation.GetDiagnostics()
            .Where(d => string.Equals(d.Id, diagnosticId, StringComparison.Ordinal))
            .Where(d => MatchesLocator(d, filePath, line, column, endLine, endColumn))
            .ToList();

        if (matches.Count == 0)
        {
            return (null, null, new DiagnosticNotFoundError(
                $"No diagnostic '{diagnosticId}' matched the given locator in project '{projectId}'.",
                "Call project_diagnostics and pass the exact Id / filePath / span from that result."));
        }

        if (matches.Count > 1)
        {
            return (null, null, new DiagnosticAmbiguousError(
                $"Diagnostic '{diagnosticId}' matched {matches.Count} occurrences; pass a tighter filePath/span.",
                "Include filePath and line/column from project_diagnostics to disambiguate."));
        }

        var diagnostic = matches[0];
        if (!diagnostic.Location.IsInSource || diagnostic.Location.SourceTree is null)
        {
            return (null, null, new DiagnosticNotFoundError(
                $"Diagnostic '{diagnosticId}' is not in source.",
                "Pick a source diagnostic from project_diagnostics."));
        }

        var document = project.GetDocument(diagnostic.Location.SourceTree)
                       ?? project.Documents.FirstOrDefault(d =>
                           PathsEqual(d.FilePath, diagnostic.Location.GetLineSpan().Path));
        if (document is null)
        {
            return (null, null, new GeneratedDocumentFixRefusedError(
                "This diagnostic is on a generated document.",
                "Change the generator input instead of applying a Diagnostic fix to generated output."));
        }

        return (document, diagnostic, null);
    }

    private static bool MatchesLocator(
        Diagnostic diagnostic,
        string? filePath,
        int? line,
        int? column,
        int? endLine,
        int? endColumn)
    {
        if (!diagnostic.Location.IsInSource)
        {
            return false;
        }

        var span = diagnostic.Location.GetLineSpan();
        if (!string.IsNullOrWhiteSpace(filePath) && !PathsEqual(span.Path, filePath))
        {
            return false;
        }

        var (actualLine, actualColumn, actualEndLine, actualEndColumn) =
            SourcePositions.FromLineSpan(span);

        if (line is not null && line.Value != actualLine)
        {
            return false;
        }

        if (column is not null && column.Value != actualColumn)
        {
            return false;
        }

        if (endLine is not null && endLine.Value != actualEndLine)
        {
            return false;
        }

        if (endColumn is not null && endColumn.Value != actualEndColumn)
        {
            return false;
        }

        return true;
    }

    private static bool PathsEqual(string? left, string? right) => PositionPaths.Equal(left, right);

    private static string NormalizeScope(string? scope, out SymbolQueryError? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(scope))
        {
            return DiagnosticFixScopes.Occurrence;
        }

        if (string.Equals(scope, DiagnosticFixScopes.Occurrence, StringComparison.OrdinalIgnoreCase))
        {
            return DiagnosticFixScopes.Occurrence;
        }

        if (string.Equals(scope, DiagnosticFixScopes.Document, StringComparison.OrdinalIgnoreCase))
        {
            return DiagnosticFixScopes.Document;
        }

        if (string.Equals(scope, DiagnosticFixScopes.Project, StringComparison.OrdinalIgnoreCase))
        {
            return DiagnosticFixScopes.Project;
        }

        error = new FixAllUnavailableError(
            $"Unknown scope '{scope}'.",
            "Pass scope=occurrence, scope=document, or scope=project.");
        return DiagnosticFixScopes.Occurrence;
    }

    internal static async Task<IReadOnlyList<CodeAction>> CollectActionsAsync(
        Document document,
        Diagnostic diagnostic,
        IReadOnlyList<CodeFixProvider> providers,
        CancellationToken cancellationToken) =>
        (await CollectTaggedActionsAsync(document, diagnostic, providers, cancellationToken).ConfigureAwait(false))
            .Select(item => item.Action).ToArray();

    private static Task<IReadOnlyList<CollectedCodeAction>> CollectTaggedActionsAsync(
        Document document, Diagnostic diagnostic, CancellationToken cancellationToken) =>
        CollectTaggedActionsAsync(document, diagnostic,
            CodeActionDocuments.GetProviders<CodeFixProvider>(document.Project.Language), cancellationToken);

    private static async Task<IReadOnlyList<CollectedCodeAction>> CollectTaggedActionsAsync(
        Document document,
        Diagnostic diagnostic,
        IReadOnlyList<CodeFixProvider> providers,
        CancellationToken cancellationToken,
        bool throwOnProviderFailure = false)
    {
        var tagged = new List<CollectedCodeAction>();
        foreach (var provider in providers)
        {
            if (!provider.FixableDiagnosticIds.Contains(diagnostic.Id))
            {
                continue;
            }

            var providerId = CollectedCodeAction.ProviderId(provider);
            try
            {
                var context = new CodeFixContext(
                    document,
                    diagnostic,
                    (action, _) =>
                    {
                        foreach (var flat in CodeActionDocuments.Flatten(action))
                        {
                            tagged.Add(new CollectedCodeAction(providerId, flat));
                        }
                    },
                    cancellationToken);
                await provider.RegisterCodeFixesAsync(context).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception) when (!throwOnProviderFailure)
            {
                // Skip providers that require a full IDE host.
            }
        }

        return tagged
            .DistinctBy(item => (item.Provider, item.Action.Title, item.Action.EquivalenceKey))
            .OrderBy(item => item.Action.Title, StringComparer.Ordinal)
            .ThenBy(item => item.Action.EquivalenceKey ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(item => item.Provider, StringComparer.Ordinal)
            .ToArray();
    }

    internal static IReadOnlyList<CodeFixProvider> ProvidersForSelection(
        IReadOnlyList<CodeFixProvider> providers, string providerId) =>
        providers.Where(provider => CollectedCodeAction.ProviderId(provider) == providerId).ToArray();

    private static async Task<(Solution? Solution, SymbolQueryError? Error)> ApplyDocumentScopeAsync(
        Document document,
        string diagnosticId,
        string providerId,
        string equivalenceKey,
        CancellationToken cancellationToken)
    {
        var currentSolution = document.Project.Solution;
        var currentDocId = document.Id;
        const int cap = 32;
        var providers = ProvidersForSelection(
            CodeActionDocuments.GetProviders<CodeFixProvider>(document.Project.Language), providerId);
        if (providers.Count == 0)
        {
            return (null, new FixApplyFailedError(
                "The selected CodeFix provider is no longer available.",
                "Call diagnostics_list_fixes again and select a current fix."));
        }

        for (var applied = 0; ; )
        {
            var currentDoc = currentSolution.GetDocument(currentDocId);
            if (currentDoc is null)
            {
                return (null, new FixApplyFailedError(
                    "The document is unavailable during Fix all.",
                    "Call diagnostics_list_fixes again and select a current fix."));
            }

            var compilation = await currentDoc.Project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            var tree = await currentDoc.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is null || tree is null)
            {
                return (null, new FixApplyFailedError(
                    "The document compilation is unavailable during Fix all.",
                    "Restore the project compilation and retry."));
            }

            var occurrences = compilation.GetDiagnostics(cancellationToken)
                .Where(d => d.Location.SourceTree == tree &&
                            string.Equals(d.Id, diagnosticId, StringComparison.Ordinal))
                .OrderByDescending(d => d.Location.SourceSpan.Start)
                .ToArray();
            Solution? next = null;
            foreach (var occurrence in occurrences)
            {
                IReadOnlyList<CollectedCodeAction> actions;
                try
                {
                    actions = await CollectTaggedActionsAsync(
                        currentDoc, occurrence, providers, cancellationToken, throwOnProviderFailure: true)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return (null, ProviderThrew(providerId, ex.GetType().Name));
                }
                foreach (var action in actions.Where(a =>
                    string.Equals(a.Action.EquivalenceKey, equivalenceKey, StringComparison.Ordinal)))
                {
                    var result = await CodeActionDocuments.ApplyActionAsync(action.Action, cancellationToken)
                        .ConfigureAwait(false);
                    if (result.ProviderExceptionType is not null)
                    {
                        return (null, ProviderThrew(action.Action.Title, result.ProviderExceptionType));
                    }
                    if (result.Solution is not null &&
                        await HasDocumentChangesAsync(currentSolution, result.Solution, cancellationToken).ConfigureAwait(false))
                    {
                        next = result.Solution;
                        break;
                    }
                }
                if (next is not null)
                {
                    break;
                }
            }

            if (next is null)
            {
                return (applied > 0 ? currentSolution : null, null);
            }
            if (applied == cap)
            {
                return (null, new FixAllBudgetExceededError(
                    $"Document-scope Fix all stopped after its fixed cap of {cap} applications.",
                    "That cap is not configurable. Retry with scope=occurrence for the remaining diagnostics."));
            }
            currentSolution = next;
            applied++;
        }
    }

    private static async Task<bool> HasDocumentChangesAsync(
        Solution before,
        Solution after,
        CancellationToken cancellationToken)
    {
        foreach (var project in after.GetChanges(before).GetProjectChanges())
        {
            if (project.GetAddedDocuments().Any() || project.GetRemovedDocuments().Any())
            {
                return true;
            }
            foreach (var id in project.GetChangedDocuments())
            {
                var oldText = await before.GetDocument(id)!.GetTextAsync(cancellationToken).ConfigureAwait(false);
                var newText = await after.GetDocument(id)!.GetTextAsync(cancellationToken).ConfigureAwait(false);
                if (!oldText.ContentEquals(newText))
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal async Task<(Solution? Solution, SymbolQueryError? Error)> ApplyProjectScopeAsync(
        Document document,
        string diagnosticId,
        string providerId,
        string equivalenceKey,
        IReadOnlyList<CodeFixProvider> providers,
        CancellationToken cancellationToken)
    {
        var currentSolution = document.Project.Solution;
        var projectId = document.Project.Id;
        var applied = 0;
        var deadline = DateTime.UtcNow + _budgets.FixAllProject;
        var cap = Math.Max(1, _budgets.FixAllProjectMaxApplications);
        var skipped = new HashSet<(DocumentId DocumentId, int Start, int Length)>();
        var selectedProviders = ProvidersForSelection(providers, providerId);
        if (selectedProviders.Count == 0)
        {
            return (null, new FixApplyFailedError(
                "The selected CodeFix provider is no longer available.",
                "Call diagnostics_list_fixes again and select a current fix."));
        }

        while (applied < cap)
        {
            if (DateTime.UtcNow >= deadline)
            {
                return (null, new FixAllBudgetExceededError(
                    "Project-scope Fix all exceeded its time budget before every occurrence could be applied.",
                    "Retry with a longer DOTNET_MCP_BUDGET_FIXALL_PROJECT_MS, or apply scope=document per file."));
            }

            var project = currentSolution.GetProject(projectId);
            if (project is null)
            {
                break;
            }

            var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is null)
            {
                break;
            }

            Document? nextDoc = null;
            Diagnostic? nextOccurrence = null;
            foreach (var candidate in project.Documents)
            {
                var tree = await candidate.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
                if (tree is null)
                {
                    continue;
                }

                var hit = compilation.GetDiagnostics()
                    .Where(d => d.Location.SourceTree == tree &&
                                string.Equals(d.Id, diagnosticId, StringComparison.Ordinal) &&
                                !skipped.Contains((candidate.Id, d.Location.SourceSpan.Start, d.Location.SourceSpan.Length)))
                    .OrderByDescending(d => d.Location.SourceSpan.Start)
                    .FirstOrDefault();
                if (hit is null)
                {
                    continue;
                }

                nextDoc = candidate;
                nextOccurrence = hit;
                break;
            }

            if (nextDoc is null || nextOccurrence is null)
            {
                break;
            }

            IReadOnlyList<CollectedCodeAction> actions;
            try
            {
                actions = await CollectTaggedActionsAsync(
                    nextDoc, nextOccurrence, selectedProviders, cancellationToken, throwOnProviderFailure: true)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (null, ProviderThrew(providerId, ex.GetType().Name));
            }
            var match = actions.Select(action => action.Action).FirstOrDefault(action =>
                string.Equals(action.EquivalenceKey, equivalenceKey, StringComparison.Ordinal));
            if (match is null)
            {
                skipped.Add((nextDoc.Id, nextOccurrence.Location.SourceSpan.Start, nextOccurrence.Location.SourceSpan.Length));
                continue;
            }

            var actionResult = await CodeActionDocuments.ApplyActionAsync(match, cancellationToken).ConfigureAwait(false);
            if (actionResult.ProviderExceptionType is not null)
            {
                return (null, ProviderThrew(match.Title, actionResult.ProviderExceptionType));
            }

            var next = actionResult.Solution;
            if (next is null)
            {
                skipped.Add((nextDoc.Id, nextOccurrence.Location.SourceSpan.Start, nextOccurrence.Location.SourceSpan.Length));
                continue;
            }

            currentSolution = next;
            applied++;
        }

        var leftover = await ProjectHasRemainingAsync(
                currentSolution.GetProject(projectId), diagnosticId, cancellationToken)
            .ConfigureAwait(false);
        if (leftover)
        {
            if (applied >= cap)
            {
                return (null, new FixAllBudgetExceededError(
                    $"Project-scope Fix all hit its fixed application cap ({cap}) before every occurrence could be applied.",
                    "That cap is not an environment variable. Apply scope=document per file for the remainder."));
            }

            return (null, new FixAllBudgetExceededError(
                "Project-scope Fix all stopped before every matching occurrence could be applied.",
                "Retry with scope=document per file, or apply scope=occurrence for the remaining diagnostics."));
        }

        return applied > 0 ? (currentSolution, null) : (null, null);
    }

    private static async Task<bool> ProjectHasRemainingAsync(
        Project? project,
        string diagnosticId,
        CancellationToken cancellationToken)
    {
        if (project is null)
        {
            return false;
        }

        var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        if (compilation is null)
        {
            return false;
        }

        foreach (var candidate in project.Documents)
        {
            var tree = await candidate.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
            if (tree is null)
            {
                continue;
            }

            if (compilation.GetDiagnostics().Any(d =>
                    d.Location.SourceTree == tree &&
                    string.Equals(d.Id, diagnosticId, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static FixApplyFailedError ProviderThrew(string title, string exceptionType) =>
        new(
            $"CodeFix '{title}' failed because the provider threw {exceptionType}.",
            "Pick another fixIndex from diagnostics_list_fixes, or fix the code without this tool.");
}
