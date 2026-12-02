using System.Diagnostics;
using DotNetMcp.Core;
using Microsoft.CodeAnalysis.Text;
using FSharpCheckProjectResults = global::FSharp.Compiler.CodeAnalysis.FSharpCheckProjectResults;

namespace DotNetMcp.FSharp;

public sealed partial class FSharpSymbolQueryService
{
    private readonly object _diagnosticGate = new();
    private readonly Dictionary<(long Epoch, string ProjectId), Task<FSharpCheckProjectResults?>> _diagnosticChecks = new();
    private long? _diagnosticEpoch;

    public async Task<(ProjectDiagnosticsResult? Success, SymbolQueryError? Error)> GetProjectDiagnosticsAsync(
        IWorkspaceSession session,
        string projectId,
        int? limit = null,
        string? cursor = null,
        TimeSpan? softBudget = null,
        CancellationToken cancellationToken = default)
    {
        var project = session.FSharpSnapshot.FindProject(projectId);
        if (project is null)
        {
            return (null, new ProjectNotFoundError(
                $"No F# project with projectId '{projectId}' is in the ready workspace.",
                "Call workspace_list_projects for valid projectId values, then retry project_diagnostics."));
        }

        var epoch = session.Epoch;
        var pageLimit = limit is null or < 1
            ? LanguageAdapters.DefaultMemberPageLimit
            : Math.Min(limit.Value, LanguageAdapters.MaxMemberPageLimit);
        const string tool = "project_diagnostics";
        if (!SoftBudgetPage.TryReadScan(cursor, epoch, tool, projectId, out var stage, out var unitIndex,
                out var offset, out var child, out var state, out var cursorError))
        {
            return (null, cursorError);
        }
        if (unitIndex != 0 || child is not null || state is not null ||
            (cursor is not null && stage is not (1 or 2)))
            return (null, SoftBudgetPage.PastEnd(tool, "the project diagnostics scan"));

        // Structural degraded signal (issue #566): F# projects declare
        // <Analyzer> items the same way, and the loader records unresolved
        // paths under the same project id this snapshot carries.
        var unresolvedAnalyzers = AnalyzerReferenceMaterialization.FindUnresolved(session, projectId);

        var budget = softBudget ?? _softBudgets.SingleProjectCompile;
        var clock = Stopwatch.StartNew();
        var pending = DiagnosticCheckAsync(session.FSharpSnapshot, project);
        FSharpCheckProjectResults? check;
        if (stage == 1)
        {
            check = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            try
            {
                if (budget <= TimeSpan.Zero) throw new TimeoutException();
                check = await pending.WaitAsync(budget, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return (new ProjectDiagnosticsResult(
                    SoftBudgetPage.Finish<DiagnosticItem>([], true, true,
                        () => ScanPageCursor.Encode(epoch, tool, projectId, 1, 0, offset), tool, ""),
                    MissingMetadataDiagnosticCount: 0,
                    UnmaterializedProjectReferences: project.MissingDependencyOutputs,
                    UnresolvedAnalyzerReferences: unresolvedAnalyzers,
                    CompilationPending: true), null);
            }
        }
        if (check is null)
        {
            return (null, new CompilationUnavailableError(
                $"FCS check is unavailable for project '{project.Name}'.",
                "Retry project_diagnostics; if it keeps failing, call workspace_list_projects and confirm the projectId."));
        }

        var documents = project.Documents
            .Select(document => (document.Path, Text: SourceText.From(document.Text)))
            .ToArray();
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var items = check.Diagnostics
            .Where(d => d.Severity.ToString() is "Error" or "Warning")
            .Select(d =>
            {
                var diagnosticPath = !string.IsNullOrWhiteSpace(d.FileName) && Path.IsPathFullyQualified(d.FileName)
                    ? TryFullPath(d.FileName) : null;
                var text = documents.FirstOrDefault(document =>
                    string.Equals(document.Path, d.FileName, pathComparison) ||
                    (diagnosticPath is not null && TryFullPath(document.Path) is { } documentPath &&
                     string.Equals(documentPath, diagnosticPath, pathComparison))).Text;
                var (start, length) = DiagnosticSpan(text, d.StartLine, d.StartColumn, d.EndLine, d.EndColumn);
                return new DiagnosticItem(
                    Id: d.ErrorNumber > 0 ? $"FS{d.ErrorNumber:D4}" : (d.Subcategory ?? "FS"),
                    Severity: d.Severity.ToString(),
                    Message: d.Message,
                    FilePath: string.IsNullOrWhiteSpace(d.FileName) ? null : d.FileName,
                    Line: d.StartLine,
                    Column: d.StartColumn + 1,
                    EndLine: d.EndLine,
                    EndColumn: d.EndColumn + 1,
                    ProjectId: projectId,
                    Start: start,
                    Length: length);
            })
            .OrderBy(d => d.Id, StringComparer.Ordinal)
            .ThenBy(d => d.FilePath ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(d => d.Line ?? -1)
            .ThenBy(d => d.Column ?? -1)
            .ThenBy(d => d.Message, StringComparer.Ordinal)
            .ToList();
        foreach (var name in project.MissingDependencyOutputs)
        {
            items.Add(new DiagnosticItem(
                Id: "DependencyOutputNotBuilt",
                Severity: "Warning",
                Message: $"Dependency output was not built for {name}. FS0039 diagnostics may be false until that project is built.",
                FilePath: project.FilePath,
                Line: null,
                Column: null,
                EndLine: null,
                EndColumn: null,
                ProjectId: projectId));
        }

        if (offset > items.Count) return (null, SoftBudgetPage.PastEnd(tool, "the diagnostics list"));
        var slice = items.Skip(offset).Take(pageLimit).ToList();
        var next = offset + slice.Count;
        var page = SoftBudgetPage.Finish(slice, next < items.Count, clock.Elapsed >= budget,
            () => ScanPageCursor.Encode(epoch, tool, projectId, 2, 0, next), tool,
            items.Count == 0 ? "Project has no error or warning diagnostics." : "Diagnostics page complete.");
        return (new ProjectDiagnosticsResult(
            page, MissingMetadataDiagnostics.CountIn(items),
            project.MissingDependencyOutputs.Count > 0 ? project.MissingDependencyOutputs : null,
            unresolvedAnalyzers.Count > 0 ? unresolvedAnalyzers : null), null);
    }

    private static (int? Start, int? Length) DiagnosticSpan(
        SourceText? text, int startLine, int startColumn, int endLine, int endColumn)
    {
        if (text is null || startLine < 1 || endLine < 1 ||
            startLine > text.Lines.Count || endLine > text.Lines.Count ||
            startColumn < 0 || endColumn < 0)
            return (null, null);
        var start = text.Lines[startLine - 1];
        var end = text.Lines[endLine - 1];
        if (startColumn > start.Span.Length || endColumn > end.Span.Length)
            return (null, null);
        var startOffset = start.Start + startColumn;
        var endOffset = end.Start + endColumn;
        return endOffset < startOffset ? (null, null) : (startOffset, endOffset - startOffset);
    }

    private Task<FSharpCheckProjectResults?> DiagnosticCheckAsync(
        FSharpWorkspaceSnapshot snapshot, FSharpProjectSnapshot project)
    {
        var key = (snapshot.Epoch, project.ProjectId);
        TaskCompletionSource<FSharpCheckProjectResults?>? completion = null;
        lock (_diagnosticGate)
        {
            if (_diagnosticEpoch is null || snapshot.Epoch > _diagnosticEpoch)
            {
                _diagnosticChecks.Clear();
                _diagnosticEpoch = snapshot.Epoch;
            }
            if (snapshot.Epoch == _diagnosticEpoch && _diagnosticChecks.TryGetValue(key, out var current))
                return current;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (snapshot.Epoch == _diagnosticEpoch) _diagnosticChecks[key] = completion.Task;
        }
        _ = CompleteDiagnosticCheckAsync(snapshot, project, completion);
        return completion.Task;
    }

    private async Task CompleteDiagnosticCheckAsync(FSharpWorkspaceSnapshot snapshot, FSharpProjectSnapshot project,
        TaskCompletionSource<FSharpCheckProjectResults?> completion)
    {
        try
        {
            var (_, check, _) = await CheckProjectAsync(snapshot, project, snapshot.Epoch, CancellationToken.None)
                .ConfigureAwait(false);
            completion.TrySetResult(check);
        }
        catch (Exception ex)
        {
            lock (_diagnosticGate)
            {
                var key = (snapshot.Epoch, project.ProjectId);
                if (_diagnosticChecks.TryGetValue(key, out var current) && ReferenceEquals(current, completion.Task))
                    _diagnosticChecks.Remove(key);
            }
            completion.TrySetException(ex);
            _ = completion.Task.Exception;
        }
    }
}
