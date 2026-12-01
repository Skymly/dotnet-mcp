using System.ComponentModel;
using DotNetMcp.Core;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DotNetMcp.Server;

[McpServerToolType]
public sealed class SymbolRefactoringTools
{
    private readonly WorkspaceHost _workspaceHost;
    private readonly WorkspaceEdit _workspaceEdit;
    private readonly CodeRefactoringService _refactorings;
    private readonly IAuditLogger _audit;

    public SymbolRefactoringTools(
        WorkspaceHost workspaceHost,
        WorkspaceEdit workspaceEdit,
        CodeRefactoringService refactorings,
        IAuditLogger audit)
    {
        _workspaceHost = workspaceHost;
        _workspaceEdit = workspaceEdit;
        _refactorings = refactorings;
        _audit = audit;
    }

    [McpServerTool(Name = "symbol_list_refactorings", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "List built-in Code Refactorings from Microsoft.CodeAnalysis C# / VB Features at a handwritten SymbolHandle identifier. " +
        "Does not include refactorings from project analyzer assemblies. " +
        "Returns Epoch and an actionId for each refactoringIndex. Pass both values from the same row to preview; stale selections fail with RefactoringListEpochMismatch. " +
        "Zero refactorings is success with an empty list and means no built-in refactoring, not that project analyzers have none. " +
        "F# handles return RefactoringLanguageNotSupported. " +
        "SourceGenerator Origin is refused. Does not write disk.")]
    public async Task<CallToolResult> SymbolListRefactorings(
        [Description("Handwritten C# / VB SymbolHandle from symbol_resolve.")]
        string handle,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _audit.ToolInvoked("symbol_list_refactorings");

        if (!McpToolEnvelope.TryGetReadySession(_workspaceHost, out var session, out var notReady))
        {
            return notReady!;
        }

        var (success, error) = await _refactorings
            .ListAsync(session!, handle, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return McpToolEnvelope.ErrorResult(McpToolEnvelope.ToPolicyError(error));
        }

        return McpToolEnvelope.OkResult(new SymbolListRefactoringsResultDto
        {
            IncludesProjectAnalyzers = false,
            Epoch = session!.Epoch,
            Items = success!.Items.Select(i => new CodeRefactoringItemDto
            {
                RefactoringIndex = i.RefactoringIndex,
                ActionId = i.ActionId,
                Title = i.Title,
                EquivalenceKey = i.EquivalenceKey
            }).ToArray()
        });
    }

    [McpServerTool(Name = "symbol_preview_refactoring", ReadOnly = true, Destructive = false, Idempotent = false, OpenWorld = false), Description(
        "Preview applying one Code Refactoring as a Workspace Edit. " +
        "refactoringIndex and actionId must come from the same symbol_list_refactorings row for this handle on the current Epoch. " +
        "If that Epoch has advanced, fails with RefactoringListEpochMismatch and does not select another action. " +
        "Returns previewId bound to the current Epoch + TTL. Does not write disk. " +
        "Generated documents are never written; the preview is refused only when the action would change generated documents and no handwritten document. " +
        "An action that would create or delete files is refused with DocumentAddOrRemoveRefused. " +
        "Not a generic apply_edit / write / shell.")]
    public async Task<CallToolResult> SymbolPreviewRefactoring(
        [Description("Handwritten C# / VB SymbolHandle from symbol_resolve.")]
        string handle,
        [Description("refactoringIndex from symbol_list_refactorings on this Epoch. Stale indexes fail with RefactoringListEpochMismatch.")]
        int refactoringIndex,
        [Description("actionId from the same symbol_list_refactorings row as refactoringIndex.")]
        string actionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _audit.ToolInvoked("symbol_preview_refactoring");

        if (!McpToolEnvelope.TryGetReadySession(_workspaceHost, out var session, out var notReady))
        {
            return notReady!;
        }

        var (draft, error) = await _refactorings
            .BuildPreviewAsync(session!, handle, refactoringIndex, actionId, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return McpToolEnvelope.ErrorResult(McpToolEnvelope.ToPolicyError(error));
        }

        var held = _workspaceEdit.Preview(new WorkspaceEditDraft(
            WorkspaceEditKind.RefactoringPreview,
            draft!.Documents.Select(d => new WorkspaceEditDocument(d.Path, d.OldText, d.NewText)).ToArray(),
            draft.InvalidatedHandles), session!.Epoch);
        if (held.Error is not null)
        {
            return McpToolEnvelope.ErrorResult(held.Error);
        }

        return McpToolEnvelope.OkResult(new SymbolPreviewRefactoringResultDto
        {
            PreviewId = held.Value!.PreviewId,
            Epoch = held.Value.Epoch,
            ExpiresAt = held.Value.ExpiresAt,
            Title = draft.Title,
            EquivalenceKey = draft.EquivalenceKey,
            Handle = draft.Handle,
            Documents = ToDocumentDtos(held.Value.Documents),
            InvalidatedHandles = held.Value.InvalidatedHandles
        });
    }

    [McpServerTool(Name = "symbol_apply_refactoring", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false), Description(
        "Apply a still-valid Code Refactoring preview. Writes only the documents listed in that preview, " +
        "all of which must already exist inside a trusted root. Uses WriteSuppression and advances Epoch. " +
        "There is no apply path that skips preview. Refuses with SourceEncodingRefused, and writes nothing, when a listed document has no BOM and is not valid UTF-8. Not a generic write / patch / shell tool.")]
    public Task<CallToolResult> SymbolApplyRefactoring(
        [Description("previewId from symbol_preview_refactoring (current Epoch, unexpired).")]
        string previewId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _audit.ToolInvoked("symbol_apply_refactoring");

        if (!McpToolEnvelope.TryGetReadySession(_workspaceHost, out _, out var notReady))
        {
            return Task.FromResult(notReady!);
        }

        var applied = _workspaceEdit.Apply(previewId, WorkspaceEditKind.RefactoringPreview, cancellationToken);
        if (applied.Error is not null)
        {
            return Task.FromResult(McpToolEnvelope.ErrorResult(applied.Error));
        }

        return Task.FromResult(McpToolEnvelope.OkResult(new SymbolApplyRefactoringResultDto
        {
            PreviewId = applied.Value!.PreviewId,
            Epoch = applied.Value.Epoch,
            WrittenPaths = applied.Value.WrittenPaths,
            InvalidatedHandles = applied.Value.InvalidatedHandles
        }));
    }

    private static IReadOnlyList<RenameDocumentSliceDto> ToDocumentDtos(
        IReadOnlyList<WorkspaceEditDocument> documents) =>
        documents.Select(d => new RenameDocumentSliceDto
        {
            Path = d.Path,
            OldText = d.OldText,
            NewText = d.NewText
        }).ToArray();
}
