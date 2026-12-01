using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Core;

public sealed class DynamicInvocationQueryService
{
    private readonly SoftBudgetOptions _softBudgets;
    private readonly LanguageAdapters? _languages;

    public DynamicInvocationQueryService(SoftBudgetOptions? softBudgets = null, LanguageAdapters? languages = null)
    {
        _softBudgets = softBudgets ?? SoftBudgetOptions.Default;
        _languages = languages;
    }

    public async Task<(PagedResult<DynamicInvocationItem>? Success, SymbolQueryError? Error)> ListAsync(
        IWorkspaceSession session,
        string projectId,
        int? limit = null,
        string? cursor = null,
        TimeSpan? softBudget = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return (null, new ProjectNotFoundError(
                "projectId is required.",
                "Call workspace_list_projects for valid projectId values, then retry project_list_dynamic_invocations."));
        }

        var project = ResolveProject(session, projectId, out var resolveError);
        if (project is null)
        {
            return (null, resolveError ?? ProjectMissing(projectId));
        }

        var epoch = session.Epoch;
        var pageLimit = limit is null or < 1
            ? LanguageAdapters.DefaultMemberPageLimit
            : Math.Min(limit.Value, LanguageAdapters.MaxMemberPageLimit);
        const string tool = "project_list_dynamic_invocations";
        if (!SoftBudgetPage.TryReadFindRefs(cursor, epoch, false, tool, projectId,
                out var docIndex, out var rowOffset, out var stage, out var cursorError))
            return (null, cursorError);
        var documents = project.Documents.ToArray();
        if (docIndex > documents.Length || (docIndex == documents.Length && rowOffset != 0) ||
            stage > 2 || (cursor is not null && stage == 0))
            return (null, SoftBudgetPage.PastEnd(tool, "the dynamic invocation scan"));
        var budget = softBudget ?? _softBudgets.SingleProjectCompile;
        var clock = Stopwatch.StartNew();
        Compilation compilation;
        try
        {
            var pending = session.GetCompilationAsync(project.Id, cancellationToken);
            if (cursor is null || stage == 2)
            {
                var remaining = budget - clock.Elapsed;
                if (remaining <= TimeSpan.Zero && (cursor is null || !pending.IsCompletedSuccessfully))
                {
                    ObserveFault(pending);
                    return (SoftBudgetPage.Finish<DynamicInvocationItem>([], true, true,
                        () => FindRefsPageCursor.Encode(epoch, false, docIndex, rowOffset, tool, projectId, stage: 1),
                        tool, ""), null);
                }
                try
                {
                    compilation = pending.IsCompletedSuccessfully
                        ? await pending.ConfigureAwait(false)
                        : await pending.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    ObserveFault(pending);
                    return (SoftBudgetPage.Finish<DynamicInvocationItem>([], true, true,
                        () => FindRefsPageCursor.Encode(epoch, false, docIndex, rowOffset, tool, projectId, stage: 1),
                        tool, ""), null);
                }
            }
            else
            {
                compilation = await pending.ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException ex)
        {
            return (null, new CompilationUnavailableError(
                ex.Message,
                "Retry project_list_dynamic_invocations; if it keeps failing, call workspace_list_projects and confirm the projectId."));
        }

        var items = new List<DynamicInvocationItem>();
        var projectIdString = project.Id.Id.ToString("D");
        var processedUnit = false;
        while (docIndex < documents.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (processedUnit && clock.Elapsed >= budget) break;

            var document = documents[docIndex];
            var tree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
            if (tree is null)
            {
                if (rowOffset != 0) return (null, SoftBudgetPage.PastEnd(tool, "the dynamic invocation document"));
                docIndex++;
                processedUnit = true;
                continue;
            }

            var model = compilation.GetSemanticModel(tree);
            var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
            var operation = model.GetOperation(root, cancellationToken);
            var ops = operation is null
                ? root.DescendantNodes().Select(n => model.GetOperation(n, cancellationToken)).Where(o => o is not null)
                : operation.DescendantsAndSelf();
            var documentItems = new List<DynamicInvocationItem>();
            foreach (var op in ops!)
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (op)
                {
                    case IDynamicInvocationOperation invoke:
                        documentItems.Add(ToItem(
                            "Invocation",
                            document.FilePath,
                            tree,
                            invoke.Syntax.Span,
                            projectIdString,
                            StaticType(invoke.Operation is IDynamicMemberReferenceOperation target
                                ? target.Instance : invoke.Operation),
                            invoke.Arguments.Select(a => StaticType(a is IArgumentOperation arg ? arg.Value : a)).ToArray()));
                        break;
                    case IDynamicMemberReferenceOperation member:
                        documentItems.Add(ToItem(
                            "Member",
                            document.FilePath,
                            tree,
                            member.Syntax.Span,
                            projectIdString,
                            StaticType(member.Instance),
                            []));
                        break;
                    case IDynamicIndexerAccessOperation indexer:
                        documentItems.Add(ToItem(
                            "Indexer",
                            document.FilePath,
                            tree,
                            indexer.Syntax.Span,
                            projectIdString,
                            StaticType(indexer.Operation),
                            indexer.Arguments.Select(a => StaticType(a is IArgumentOperation arg ? arg.Value : a)).ToArray()));
                        break;
                }
            }
            var unique = documentItems.DistinctBy(i => (i.Kind, i.Start, i.Length)).ToArray();
            if (rowOffset > unique.Length)
                return (null, SoftBudgetPage.PastEnd(tool, "the dynamic invocation document"));
            var count = Math.Min(pageLimit - items.Count, unique.Length - rowOffset);
            items.AddRange(unique.Skip(rowOffset).Take(count));
            rowOffset += count;
            processedUnit = true;
            if (rowOffset == unique.Length)
            {
                docIndex++;
                rowOffset = 0;
            }
            if (items.Count == pageLimit) break;
        }

        return (SoftBudgetPage.Finish(
            items,
            moreItems: docIndex < documents.Length,
            budgetHit: clock.Elapsed >= budget,
            () => FindRefsPageCursor.Encode(epoch, false, docIndex, rowOffset, tool, projectId, stage: 2),
            tool,
            items.Count == 0 && cursor is null
                ? "Project has no dynamic invocation sites."
                : "Dynamic invocation page complete."), null);
    }

    private static void ObserveFault(Task task) =>
        _ = task.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private Project? ResolveProject(IWorkspaceSession session, string projectId, out SymbolQueryError? error)
    {
        error = null;
        if (_languages is not null)
        {
            var adapter = _languages.ForProjectId(session, projectId);
            if (adapter is null)
            {
                error = ProjectMissing(projectId);
                return null;
            }

            if (!adapter.SupportsDynamicInvocations)
            {
                error = LanguageNotSupported();
                return null;
            }
        }

        var project = session.Solution.Projects.FirstOrDefault(p =>
            string.Equals(p.Id.Id.ToString("D"), projectId, StringComparison.OrdinalIgnoreCase));
        if (project is null)
        {
            error = session.FSharpSnapshot.FindProject(projectId) is null
                ? ProjectMissing(projectId)
                : LanguageNotSupported();
            return null;
        }

        if (!RoslynLanguageAdapter.IsSupportedRoslynLanguage(project.Language))
        {
            error = LanguageNotSupported();
            return null;
        }

        return project;
    }

    private static ProjectNotFoundError ProjectMissing(string projectId) =>
        new(
            $"No project with projectId '{projectId}' is in the ready workspace.",
            "Call workspace_list_projects for valid projectId values, then retry project_list_dynamic_invocations.");

    private static DynamicInvocationLanguageNotSupportedError LanguageNotSupported() =>
        new(
            "Dynamic invocation queries are not available for this language.",
            "Call project_list_dynamic_invocations on a C# or VB project.");
    private static DynamicInvocationItem ToItem(
        string kind,
        string? path,
        SyntaxTree tree,
        TextSpan span,
        string projectId,
        string? receiver,
        IReadOnlyList<string?> args)
    {
        var (line, column, endLine, endColumn) = SourcePositions.FromLineSpan(tree.GetLineSpan(span));
        return new(kind, path, span.Start, span.Length, line, column, endLine, endColumn, projectId, receiver, args);
    }

    private static string? StaticType(IOperation? operation)
    {
        if (operation is null)
        {
            return null;
        }

        var type = operation.Type;
        if (type is null || type.TypeKind == TypeKind.Dynamic || type.SpecialType == SpecialType.System_Object && operation.Type?.IsAnonymousType != true)
        {
            if (type is { TypeKind: TypeKind.Dynamic })
            {
                return null;
            }
        }

        if (type is null || type.TypeKind == TypeKind.Dynamic)
        {
            return null;
        }

        return type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
    }
}
