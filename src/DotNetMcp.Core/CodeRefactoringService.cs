using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Core;

/// <summary>
/// First-party / parameterless CodeRefactoring host (Spike S8). No Visual Studio MEF catalog.
/// </summary>
public sealed class CodeRefactoringService
{
    private readonly LanguageAdapters _languages;
    private readonly RoslynLanguageAdapter _roslyn;

    public CodeRefactoringService(LanguageAdapters languages, RoslynLanguageAdapter roslyn)
    {
        _languages = languages;
        _roslyn = roslyn;
    }

    public async Task<(CodeRefactoringListSuccess? Success, SymbolQueryError? Error)> ListAsync(
        IWorkspaceSession session,
        string handle,
        CancellationToken cancellationToken = default)
    {
        var (document, span, error) = await ResolveAnchorAsync(session, handle, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        var actions = await CollectActionsAsync(document!, span, cancellationToken).ConfigureAwait(false);
        var items = actions
            .Select((action, index) => new CodeRefactoringItem(
                index, ActionReceipt.Create(session.Epoch, "refactoring", handle, index, action),
                action.Action.Title, action.Action.EquivalenceKey))
            .ToArray();
        return (new CodeRefactoringListSuccess(items), null);
    }

    public async Task<(CodeRefactoringPreviewDraft? Draft, SymbolQueryError? Error)> BuildPreviewAsync(
        IWorkspaceSession session,
        string handle,
        int refactoringIndex,
        string? actionId,
        CancellationToken cancellationToken = default)
    {
        var (document, span, error) = await ResolveAnchorAsync(session, handle, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        var actions = await CollectActionsAsync(document!, span, cancellationToken).ConfigureAwait(false);
        if (refactoringIndex < 0 || refactoringIndex >= actions.Count)
        {
            return (null, new RefactoringIndexOutOfRangeError(
                $"refactoringIndex {refactoringIndex} is out of range for {actions.Count} available refactoring(s).",
                "Call symbol_list_refactorings and pass a refactoringIndex from that list."));
        }

        var selected = actions[refactoringIndex];
        var expected = ActionReceipt.Create(session.Epoch, "refactoring", handle, refactoringIndex, selected);
        if (!string.Equals(actionId, expected, StringComparison.Ordinal))
        {
            return (null, new RefactoringListEpochMismatchError(
                "The actionId does not match this refactoring at the current workspace epoch.",
                "Call symbol_list_refactorings again and pass the refactoringIndex and actionId from the same row."));
        }
        var chosen = selected.Action;
        var applied = await CodeActionDocuments.ApplyActionAsync(chosen, cancellationToken).ConfigureAwait(false);
        if (applied.ProviderExceptionType is not null)
        {
            return (null, new RefactoringApplyFailedError(
                $"Code Refactoring '{chosen.Title}' failed because the provider threw {applied.ProviderExceptionType}.",
                "Pick another refactoringIndex from symbol_list_refactorings, or change the code without this tool."));
        }

        var changed = applied.Solution;
        var (slices, sliceError) = await CodeActionDocuments.ToHandwrittenSlicesAsync(
                session.Solution,
                changed,
                () => new RefactoringApplyFailedError(
                    $"Code Refactoring '{chosen.Title}' did not produce a handwritten document change.",
                    "Pick another refactoringIndex from symbol_list_refactorings, or change the code without this tool."),
                () => new GeneratedDocumentRefactoringRefusedError(
                    "This Code Refactoring would change a generated document.",
                    "Change the generator input (handwritten source / attribute) instead of applying a refactoring to generated output."),
                () => new DocumentAddOrRemoveRefusedError(
                    "This Code Refactoring would add or remove documents; apply only edits to existing documents.",
                    "Pick another refactoringIndex from symbol_list_refactorings that does not create or delete files, or make the change without this tool."),
                cancellationToken)
            .ConfigureAwait(false);
        if (sliceError is not null)
        {
            return (null, sliceError);
        }

        return (new CodeRefactoringPreviewDraft(
            chosen.Title,
            chosen.EquivalenceKey,
            handle,
            slices!,
            InvalidatedHandles: [handle]), null);
    }

    private async Task<(Document? Document, TextSpan Span, SymbolQueryError? Error)> ResolveAnchorAsync(
        IWorkspaceSession session,
        string handle,
        CancellationToken cancellationToken)
    {
        if (!SymbolHandle.TryParse(handle, out var parsed, out var parseError) || parsed is null)
        {
            return (null, default, new InvalidSymbolHandleError(
                parseError ?? "Handle format or checksum is invalid.",
                "Call symbol_resolve with a name/FQN to obtain a fresh SymbolHandle; do not invent handles."));
        }

        if (_languages.TryGet(parsed.Language, out var adapter) && !adapter.SupportsCodeRefactoring)
        {
            return (null, default, new RefactoringLanguageNotSupportedError(
                "Code Refactoring is not available for this language.",
                "Call symbol_list_refactorings on a handwritten csharp or vb SymbolHandle."));
        }

        var (project, symbol, resolveError) = await _roslyn
            .ResolveHandleAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (resolveError is not null)
        {
            return (null, default, resolveError);
        }

        var (attribution, attrError) = await _roslyn
            .GetAttributionAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (attrError is not null)
        {
            return (null, default, attrError);
        }

        if (attribution!.Attribution.OriginKind == SymbolOrigin.SourceGenerator)
        {
            return (null, default, new GeneratedSymbolRefactoringRefusedError(
                "SourceGenerator declarations cannot be refactored.",
                "Change the generator input (handwritten partial / attribute) and call symbol_list_refactorings on that symbol."));
        }

        var location = symbol!.Locations.FirstOrDefault(static l => l.IsInSource && l.SourceTree is not null);
        if (location is null)
        {
            return (null, default, new SymbolNotFoundError(
                "Symbol has no in-source identifier span.",
                "Call symbol_list_refactorings on a handwritten source symbol."));
        }

        var document = project!.GetDocument(location.SourceTree!)
                       ?? project.Documents.FirstOrDefault(d =>
                           PathsEqual(d.FilePath, location.GetLineSpan().Path));
        if (document is null)
        {
            return (null, default, new GeneratedDocumentRefactoringRefusedError(
                "This symbol is declared in a generated document.",
                "Change the generator input instead of applying a Code Refactoring to generated output."));
        }

        return (document, location.SourceSpan, null);
    }

    private static async Task<IReadOnlyList<CollectedCodeAction>> CollectActionsAsync(
        Document document,
        TextSpan span,
        CancellationToken cancellationToken)
    {
        var providers = CodeActionDocuments.GetProviders<CodeRefactoringProvider>(document.Project.Language);
        var actions = new List<CollectedCodeAction>();
        foreach (var provider in providers)
        {
            try
            {
                var context = new CodeRefactoringContext(
                    document,
                    span,
                    action => actions.AddRange(CodeActionDocuments.Flatten(action).Select(flat =>
                        new CollectedCodeAction(CollectedCodeAction.ProviderId(provider), flat))),
                    cancellationToken);
                await provider.ComputeRefactoringsAsync(context).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Skip providers that require MEF / VS services at compute time.
            }
        }

        return actions
            .OrderBy(static a => a.Action.Title, StringComparer.Ordinal)
            .ThenBy(static a => a.Action.EquivalenceKey ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(static a => a.Provider, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool PathsEqual(string? left, string? right) => PositionPaths.Equal(left, right);
}
