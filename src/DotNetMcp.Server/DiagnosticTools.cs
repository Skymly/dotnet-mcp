using System.ComponentModel;
using DotNetMcp.Core;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DotNetMcp.Server;

[McpServerToolType]
public sealed class DiagnosticTools
{
    private readonly WorkspaceHost _workspaceHost;
    private readonly WorkspaceEdit _workspaceEdit;
    private readonly DiagnosticFixService _fixes;
    private readonly IAuditLogger _audit;

    public DiagnosticTools(
        WorkspaceHost workspaceHost,
        WorkspaceEdit workspaceEdit,
        DiagnosticFixService fixes,
        IAuditLogger audit)
    {
        _workspaceHost = workspaceHost;
        _workspaceEdit = workspaceEdit;
        _fixes = fixes;
        _audit = audit;
    }

    [McpServerTool(Name = "diagnostics_list_fixes", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "List built-in CodeFixes from Microsoft.CodeAnalysis C# / VB Features for one project_diagnostics occurrence. " +
        "Does not include CodeFixes from project analyzer assemblies. " +
        "Locator is projectId + diagnosticId + optional filePath/span. Positions use the unified model: 1-based lines and 1-based UTF-16 columns, end column exclusive — the line/column/endLine/endColumn from a project_diagnostics row can be passed verbatim. " +
        "Returns Epoch and an actionId for each fixIndex. Pass both values from the same row to preview; stale selections fail with FixListEpochMismatch. " +
        "Zero fixes is success with an empty list and means no built-in fix, not that project analyzers have none. " +
        "F# projects return FixLanguageNotSupported. Does not write disk.")]
    public async Task<CallToolResult> DiagnosticsListFixes(
        [Description("Roslyn projectId from workspace_list_projects / project_diagnostics.")]
        string projectId,
        [Description("Diagnostic Id from project_diagnostics (for example CS0246).")]
        string diagnosticId,
        [Description("Optional source file path from project_diagnostics.")]
        string? filePath = null,
        [Description("Optional 1-based line from project_diagnostics.")]
        int? line = null,
        [Description("Optional 1-based column (UTF-16 code units, tabs count as one column) from project_diagnostics.")]
        int? column = null,
        [Description("Optional 1-based end line from project_diagnostics.")]
        int? endLine = null,
        [Description("Optional 1-based exclusive end column from project_diagnostics.")]
        int? endColumn = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _audit.ToolInvoked("diagnostics_list_fixes");

        if (!McpToolEnvelope.TryGetReadySession(_workspaceHost, out var session, out var notReady))
        {
            return notReady!;
        }

        var (success, error) = await _fixes
            .ListFixesAsync(
                session!,
                projectId,
                diagnosticId,
                filePath,
                line,
                column,
                endLine,
                endColumn,
                cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return McpToolEnvelope.ErrorResult(McpToolEnvelope.ToPolicyError(error));
        }

        // Fixes on cascade errors from an unresolved compilation can be wrong —
        // surface the same degraded flag project_diagnostics reports (issue #560).
        var degraded = await DegradedDiagnostics.TryComputeAsync(session!, projectId, cancellationToken)
            .ConfigureAwait(false);

        return McpToolEnvelope.OkResult(new DiagnosticsListFixesResultDto
        {
            IncludesProjectAnalyzers = false,
            Epoch = session!.Epoch,
            Items = success!.Items.Select(i => new DiagnosticFixItemDto
            {
                FixIndex = i.FixIndex,
                ActionId = i.ActionId,
                Title = i.Title,
                EquivalenceKey = i.EquivalenceKey
            }).ToArray(),
            Degraded = degraded is { Degraded: true } ? true : null,
            DegradedReason = degraded is { } state
                ? DegradedDiagnostics.ComposeReason(
                    state.MissingMetadataDiagnosticCount,
                    state.UnmaterializedReferences,
                    state.UnresolvedAnalyzerReferences)
                : null
        });
    }

    [McpServerTool(Name = "diagnostics_preview_fix", ReadOnly = true, Destructive = false, Idempotent = false, OpenWorld = false), Description(
        "Preview applying one Diagnostic fix as a Workspace Edit. " +
        "Locator positions use the unified model — 1-based line/column, endColumn exclusive — so a project_diagnostics row feeds this tool verbatim. " +
        "fixIndex and actionId must come from the same diagnostics_list_fixes row for this locator on the current Epoch. " +
        "If that Epoch has advanced, fails with FixListEpochMismatch and does not select another action. " +
        "Returns previewId bound to the current Epoch + TTL. Does not write disk. " +
        "scope=occurrence (default), scope=document, or scope=project for Fix all with the same EquivalenceKey. " +
        "Generated documents are never written; the preview is refused only when the action would change generated documents and no handwritten document. " +
        "An action that would create or delete files is refused with DocumentAddOrRemoveRefused. " +
        "Not a generic apply_edit / write / shell.")]
    public async Task<CallToolResult> DiagnosticsPreviewFix(
        [Description("Roslyn projectId from workspace_list_projects / project_diagnostics.")]
        string projectId,
        [Description("Diagnostic Id from project_diagnostics.")]
        string diagnosticId,
        [Description("fixIndex from diagnostics_list_fixes on this Epoch. Stale indexes fail with FixListEpochMismatch.")]
        int fixIndex,
        [Description("actionId from the same diagnostics_list_fixes row as fixIndex.")]
        string actionId,
        [Description("Optional source file path from project_diagnostics.")]
        string? filePath = null,
        [Description("Optional 1-based line from project_diagnostics.")]
        int? line = null,
        [Description("Optional 1-based column (UTF-16 code units, tabs count as one column) from project_diagnostics.")]
        int? column = null,
        [Description("Optional 1-based end line from project_diagnostics.")]
        int? endLine = null,
        [Description("Optional 1-based exclusive end column from project_diagnostics.")]
        int? endColumn = null,
        [Description("occurrence (default), document (this file), or project (this project) for the same EquivalenceKey.")]
        string? scope = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _audit.ToolInvoked("diagnostics_preview_fix");

        if (!McpToolEnvelope.TryGetReadySession(_workspaceHost, out var session, out var notReady))
        {
            return notReady!;
        }

        var (draft, error) = await _fixes
            .BuildPreviewAsync(
                session!,
                projectId,
                diagnosticId,
                filePath,
                line,
                column,
                endLine,
                endColumn,
                fixIndex,
                actionId,
                scope,
                cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return McpToolEnvelope.ErrorResult(McpToolEnvelope.ToPolicyError(error));
        }

        var held = _workspaceEdit.Preview(new WorkspaceEditDraft(
            WorkspaceEditKind.FixPreview,
            draft!.Documents.Select(d => new WorkspaceEditDocument(d.Path, d.OldText, d.NewText)).ToArray(),
            draft.InvalidatedHandles), session!.Epoch);
        if (held.Error is not null)
        {
            return McpToolEnvelope.ErrorResult(held.Error);
        }

        // A preview built on a cascade error can be wrong — surface the same
        // degraded flag project_diagnostics reports (issue #560).
        var degraded = await DegradedDiagnostics.TryComputeAsync(session!, projectId, cancellationToken)
            .ConfigureAwait(false);

        return McpToolEnvelope.OkResult(new DiagnosticsPreviewFixResultDto
        {
            PreviewId = held.Value!.PreviewId,
            Epoch = held.Value.Epoch,
            ExpiresAt = held.Value.ExpiresAt,
            Title = draft.Title,
            EquivalenceKey = draft.EquivalenceKey,
            Scope = draft.Scope,
            Documents = ToDocumentDtos(held.Value.Documents),
            InvalidatedHandles = held.Value.InvalidatedHandles,
            Degraded = degraded is { Degraded: true } ? true : null,
            DegradedReason = degraded is { } state
                ? DegradedDiagnostics.ComposeReason(
                    state.MissingMetadataDiagnosticCount,
                    state.UnmaterializedReferences,
                    state.UnresolvedAnalyzerReferences)
                : null
        });
    }

    [McpServerTool(Name = "diagnostics_apply_fix", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false), Description(
        "Apply a still-valid Diagnostic fix preview. Writes only the documents listed in that preview, " +
        "all of which must already exist inside a trusted root. Uses WriteSuppression and advances Epoch. " +
        "There is no apply path that skips preview. Refuses with SourceEncodingRefused, and writes nothing, when a listed document has no BOM and is not valid UTF-8. Not a generic write / patch / shell tool.")]
    public Task<CallToolResult> DiagnosticsApplyFix(
        [Description("previewId from diagnostics_preview_fix (current Epoch, unexpired).")]
        string previewId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _audit.ToolInvoked("diagnostics_apply_fix");

        if (!McpToolEnvelope.TryGetReadySession(_workspaceHost, out _, out var notReady))
        {
            return Task.FromResult(notReady!);
        }

        var applied = _workspaceEdit.Apply(previewId, WorkspaceEditKind.FixPreview, cancellationToken);
        if (applied.Error is not null)
        {
            return Task.FromResult(McpToolEnvelope.ErrorResult(applied.Error));
        }

        return Task.FromResult(McpToolEnvelope.OkResult(new DiagnosticsApplyFixResultDto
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
