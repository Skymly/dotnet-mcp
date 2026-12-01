using System.Text.Json;

namespace DotNetMcp.Core;

public sealed class DiagnosticQueryService
{
    public static readonly TimeSpan SingleProjectCompileSoftBudget =
        SoftBudgetOptions.Default.SingleProjectCompile;

    private readonly SoftBudgetOptions _softBudgets;
    private readonly LanguageAdapters _languages;
    private readonly ScanCursorCodec _cursorCodec;

    public DiagnosticQueryService(SoftBudgetOptions? softBudgets = null, LanguageAdapters? languages = null)
        : this(softBudgets, languages, ScanPageCursor.SharedCodec)
    {
    }

    internal DiagnosticQueryService(SoftBudgetOptions? softBudgets, LanguageAdapters? languages, ScanCursorCodec cursorCodec)
    {
        _softBudgets = softBudgets ?? SoftBudgetOptions.Default;
        _languages = languages ?? new LanguageAdapters([new RoslynLanguageAdapter(new GeneratorQueryService(), _softBudgets)]);
        _cursorCodec = cursorCodec;
    }

    public async Task<(ProjectDiagnosticsResult? Success, SymbolQueryError? Error)> GetProjectDiagnosticsAsync(
        IWorkspaceSession session,
        string projectId,
        int? limit = null,
        string? cursor = null,
        TimeSpan? softBudget = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return await GetBatchDiagnosticsAsync(session, limit, cursor, softBudget, cancellationToken)
                .ConfigureAwait(false);
        }

        var adapter = _languages.ForProjectId(session, projectId);
        if (adapter is null)
        {
            return (null, new ProjectNotFoundError(
                $"No project with projectId '{projectId}' is in the ready workspace.",
                "Call workspace_list_projects for valid projectId values, then retry project_diagnostics."));
        }

        return await adapter
            .GetProjectDiagnosticsAsync(session, projectId, limit, cursor, softBudget, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<(ProjectDiagnosticsResult? Success, SymbolQueryError? Error)> GetBatchDiagnosticsAsync(
        IWorkspaceSession session,
        int? limit,
        string? cursor,
        TimeSpan? softBudget,
        CancellationToken cancellationToken)
    {
        const string tool = "project_diagnostics";
        var epoch = session.Epoch;
        var pageLimit = ClampLimit(limit);
        if (!SoftBudgetPage.TryReadScan(_cursorCodec, cursor, epoch, tool, "*", out var stage, out var projectIndex,
                out var offset, out var projectCursor, out var encodedState, out var cursorError))
            return (null, cursorError);
        var projects = session.Solution.Projects.ToArray();
        if ((cursor is not null && stage != 1) || offset != 0 || projectIndex > projects.Length ||
            (projectIndex == projects.Length && projectCursor is not null))
            return (null, SoftBudgetPage.PastEnd(tool, "the batch project list"));
        BatchProgress progress;
        try
        {
            progress = cursor is null
                ? new BatchProgress(0, false, [], [], [])
                : JsonSerializer.Deserialize<BatchProgress>(encodedState ?? "") ?? throw new JsonException();
            if (progress.MissingMetadataCount < 0 || progress.Unmaterialized is null ||
                progress.UnresolvedAnalyzers is null || progress.Failures is null)
                throw new JsonException();
        }
        catch (JsonException)
        {
            return (null, new StaleCursorError("Cursor batch state is invalid.",
                "Call project_diagnostics again without a cursor."));
        }
        var budget = softBudget ?? _softBudgets.BatchDiagnostics;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var collected = new List<DiagnosticItem>();
        var unmaterialized = new HashSet<string>(progress.Unmaterialized, StringComparer.OrdinalIgnoreCase);
        var unresolvedAnalyzers = new HashSet<string>(
            progress.UnresolvedAnalyzers,
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var projectFailures = progress.Failures.ToList();
        var missingMetadata = progress.MissingMetadataCount;
        var currentCounted = progress.CurrentCounted;
        var processedUnit = false;
        var budgetHit = false;
        while (projectIndex < projects.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (processedUnit && started.Elapsed >= budget)
            {
                budgetHit = true;
                break;
            }
            var project = projects[projectIndex];
            var adapter = _languages.ForProject(project);
            if (adapter is null)
            {
                projectIndex++;
                projectCursor = null;
                currentCounted = false;
                processedUnit = true;
                continue;
            }
            var projectId = project.Id.Id.ToString("D");
            var remaining = budget - started.Elapsed;
            if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
            var (result, error) = await adapter.GetProjectDiagnosticsAsync(
                    session, projectId, limit: pageLimit - collected.Count, cursor: projectCursor,
                    softBudget: remaining, cancellationToken)
                .ConfigureAwait(false);
            processedUnit = true;
            if (error is StaleCursorError) return (null, error);
            if (error is not null)
            {
                collected.Add(new DiagnosticItem(
                    Id: string.Empty, Severity: string.Empty,
                    Message: $"Project '{project.Name}' diagnostics failed: {error.Message}",
                    FilePath: project.FilePath, Line: null, Column: null, EndLine: null, EndColumn: null,
                    ProjectId: projectId, Error: error.Code, SuggestedAction: error.SuggestedAction));
                projectFailures.Add(project.Name);
                projectIndex++;
                projectCursor = null;
                currentCounted = false;
            }
            else
            {
                var page = result!.Page;
                collected.AddRange(page.Items);
                foreach (var missing in result.UnmaterializedReferences) unmaterialized.Add(missing);
                foreach (var analyzerPath in result.UnresolvedAnalyzers) unresolvedAnalyzers.Add(analyzerPath);
                if (!currentCounted && !result.CompilationPending)
                {
                    missingMetadata += result.MissingMetadataDiagnosticCount;
                    currentCounted = true;
                }
                if (page.Truncated)
                {
                    if (string.IsNullOrWhiteSpace(page.NextCursor))
                        return (null, new CompilationUnavailableError(
                            $"Project '{project.Name}' returned an incomplete diagnostic page without a cursor.",
                            "Retry project_diagnostics."));
                    projectCursor = page.NextCursor;
                    if (page.Message.Contains("Soft budget", StringComparison.OrdinalIgnoreCase))
                    {
                        budgetHit = true;
                        break;
                    }
                }
                else
                {
                    projectIndex++;
                    projectCursor = null;
                    currentCounted = false;
                }
            }
            if (collected.Count >= pageLimit) break;
        }
        var more = projectIndex < projects.Length;
        var nextState = JsonSerializer.Serialize(new BatchProgress(
            missingMetadata, currentCounted, [.. unmaterialized], [.. unresolvedAnalyzers], [.. projectFailures]));
        PagedResult<DiagnosticItem> paged;
        try
        {
            paged = SoftBudgetPage.Finish(
                collected, more, budgetHit,
                () => _cursorCodec.Encode(epoch, tool, "*", 1, projectIndex, 0, projectCursor, nextState),
                tool, collected.Count == 0 && cursor is null
                    ? "Workspace has no error or warning diagnostics."
                    : "Batch diagnostics page complete.");
        }
        catch (ScanStateCapacityException)
        {
            return (null, new SoftBudgetExceededError(
                "Batch diagnostic continuation state exceeds the server capacity.",
                "Query project_diagnostics for individual projectId values from workspace_list_projects."));
        }
        if (more) paged = paged with { Message = paged.Message + " Degraded counts cover projects scanned so far." };
        if (projectFailures.Count > 0)
        {
            var failed = string.Join(", ", projectFailures);
            paged = paged with
            {
                Message = paged.Message +
                    $" One or more projects failed ({failed}). Those rows set error and suggestedAction and are not compile diagnostics."
            };
        }

        return (new ProjectDiagnosticsResult(
            paged, missingMetadata, unmaterialized.Count > 0 ? [.. unmaterialized] : null,
            unresolvedAnalyzers.Count > 0 ? [.. unresolvedAnalyzers] : null), null);
    }

    private sealed record BatchProgress(int MissingMetadataCount, bool CurrentCounted,
        string[] Unmaterialized, string[] UnresolvedAnalyzers, string[] Failures);

    private static int ClampLimit(int? limit)
    {
        if (limit is null or <= 0)
        {
            return LanguageAdapters.DefaultMemberPageLimit;
        }

        return Math.Min(limit.Value, LanguageAdapters.MaxMemberPageLimit);
    }
}
