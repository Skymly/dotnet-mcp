using System.Collections.Immutable;
using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Rename;

namespace DotNetMcp.Core;

public sealed partial class RoslynLanguageAdapter
{
    public async Task<(ProjectDiagnosticsResult? Success, SymbolQueryError? Error)> GetProjectDiagnosticsAsync(
        IWorkspaceSession session,
        string projectId,
        int? limit = null,
        string? cursor = null,
        TimeSpan? softBudget = null,
        CancellationToken cancellationToken = default)
    {
        var project = session.Solution.Projects
            .Where(p => OwnsProject(p))
            .FirstOrDefault(p =>
                string.Equals(p.Id.Id.ToString("D"), projectId, StringComparison.OrdinalIgnoreCase));

        if (project is null)
        {
            return (null, new ProjectNotFoundError(
                $"No project with projectId '{projectId}' is in the ready workspace.",
                "Call workspace_list_projects for valid projectId values, then retry project_diagnostics."));
        }

        var epoch = session.Epoch;
        var pageLimit = ClampLimit(limit);
        const string tool = "project_diagnostics";
        if (!SoftBudgetPage.TryReadScan(cursor, epoch, tool, projectId, out var stage,
                out var unitIndex, out var offset, out var child, out var state, out var cursorError))
        {
            return (null, cursorError);
        }
        if (unitIndex != 0 || child is not null || state is not null ||
            (cursor is not null && stage is not (1 or 2)))
            return (null, SoftBudgetPage.PastEnd(tool, "the project diagnostics scan"));

        // Structural degraded signals (issues #560 / #566): computed before the
        // compile budget so a budget-hit page still carries them.
        var unmaterializedReferences = ProjectReferenceMaterialization.FindUnmaterialized(project);
        var unresolvedAnalyzers = AnalyzerReferenceMaterialization.FindUnresolved(session, project);

        var budget = softBudget ?? _softBudgets.SingleProjectCompile;
        Compilation? compilation;
        using (var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            if (stage != 1 && budget <= TimeSpan.Zero)
            {
                budgetCts.Cancel();
            }
            else if (stage != 1)
            {
                budgetCts.CancelAfter(budget);
            }

            try
            {
                compilation = await session.GetCompilationAsync(project.Id, stage == 1 ? cancellationToken : budgetCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budgetCts.IsCancellationRequested)
            {
                return (new ProjectDiagnosticsResult(
                    SoftBudgetPage.Finish(
                        Array.Empty<DiagnosticItem>(),
                        moreItems: true,
                        budgetHit: true,
                        () => ScanPageCursor.Encode(epoch, tool, projectId, 1, 0, offset),
                        "project_diagnostics",
                        "Project has no error or warning diagnostics."),
                    MissingMetadataDiagnosticCount: 0,
                    UnmaterializedProjectReferences: unmaterializedReferences,
                    UnresolvedAnalyzerReferences: unresolvedAnalyzers,
                    CompilationPending: true), null);
            }
            catch (InvalidOperationException ex)
            {
                return (null, new CompilationUnavailableError(
                    ex.Message,
                    "Retry project_diagnostics; if it keeps failing, call workspace_list_projects and confirm the projectId."));
            }
        }

        if (compilation is null)
        {
            return (null, new CompilationUnavailableError(
                $"Compilation is unavailable for project '{project.Name}'.",
                "Retry project_diagnostics; if it keeps failing, call workspace_list_projects and confirm the projectId."));
        }

        var projectIdString = project.Id.Id.ToString("D");
        var diagnostics = compilation.GetDiagnostics(cancellationToken)
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .Select(d => ToDiagnosticItem(d, projectIdString))
            .OrderBy(d => d.Id, StringComparer.Ordinal)
            .ThenBy(d => d.FilePath ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(d => d.Line ?? -1)
            .ThenBy(d => d.Column ?? -1)
            .ThenBy(d => d.Message, StringComparer.Ordinal)
            .ToList();

        if (offset > diagnostics.Count)
            return (null, SoftBudgetPage.PastEnd(tool, "the diagnostics list"));
        var slice = diagnostics.Skip(offset).Take(pageLimit).ToList();
        var next = offset + slice.Count;
        var page = SoftBudgetPage.Finish(slice, next < diagnostics.Count, false,
            () => ScanPageCursor.Encode(epoch, tool, projectId, 2, 0, next), tool,
            diagnostics.Count == 0 ? "Project has no error or warning diagnostics." : "Diagnostics page complete.");
        return (new ProjectDiagnosticsResult(
            page, MissingMetadataDiagnostics.CountIn(diagnostics),
            unmaterializedReferences, unresolvedAnalyzers), null);
    }

    private static DiagnosticItem ToDiagnosticItem(Diagnostic diagnostic, string projectId)
    {
        string? filePath = null;
        int? line = null;
        int? column = null;
        int? endLine = null;
        int? endColumn = null;

        var location = diagnostic.Location;
        if (location.IsInSource)
        {
            var span = location.GetLineSpan();
            filePath = span.Path;
            (line, column, endLine, endColumn) = SourcePositions.FromLineSpan(span);
        }

        return new DiagnosticItem(
            Id: diagnostic.Id,
            Severity: diagnostic.Severity.ToString(),
            Message: diagnostic.GetMessage(),
            FilePath: filePath,
            Line: line,
            Column: column,
            EndLine: endLine,
            EndColumn: endColumn,
            ProjectId: projectId,
            Start: location.IsInSource ? location.SourceSpan.Start : null,
            Length: location.IsInSource ? location.SourceSpan.Length : null);
    }

}
