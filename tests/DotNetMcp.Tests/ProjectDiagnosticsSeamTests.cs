using DotNetMcp.Core;
using DotNetMcp.Server;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Tests;

public class ProjectDiagnosticsSeamTests
{
    [Fact]
    public async Task batch_zero_budget_resumes_multistage_child_cursor_to_completion()
    {
        var loaded = FakeSolutionLoader.CreateDiagnosticsLoaded(@"C:\fake\BrokenLib.csproj");
        using var session = new BlockingDiagnosticsSession(loaded.Solution);
        var service = new DiagnosticQueryService();
        var projectId = loaded.Solution.Projects.Single().Id.Id.ToString("D");
        try
        {
            var (first, firstError) = await service.GetProjectDiagnosticsAsync(
                session, "", limit: 1, softBudget: TimeSpan.Zero);
            Assert.Null(firstError);
            Assert.Empty(first!.Page.Items);
            Assert.True(first.Page.Truncated);
            Assert.True(ScanPageCursor.TryDecode(first.Page.NextCursor, out _, out _, out _, out _, out var projectIndex,
                out _, out var child, out _, out _));
            Assert.Equal(0, projectIndex);
            Assert.True(ScanPageCursor.TryDecode(child, out _, out _, out var childQuery, out var childStage,
                out _, out var childOffset, out _, out _, out _));
            Assert.Equal((projectId, 1, 0), (childQuery, childStage, childOffset));
            await session.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var waiting = service.GetProjectDiagnosticsAsync(
                session, "", limit: 1, cursor: first.Page.NextCursor, softBudget: TimeSpan.Zero);
            Assert.False(waiting.IsCompleted);
            session.Release.SetResult();
            var (second, secondError) = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(secondError);
            Assert.Single(second!.Page.Items);
            Assert.True(ScanPageCursor.TryDecode(second.Page.NextCursor, out _, out _, out _, out _, out projectIndex,
                out _, out child, out _, out _));
            Assert.Equal(0, projectIndex);
            Assert.True(ScanPageCursor.TryDecode(child, out _, out _, out childQuery, out childStage,
                out _, out childOffset, out _, out _, out _));
            Assert.Equal((projectId, 2, 1), (childQuery, childStage, childOffset));
            var (baseline, baselineError) = await service.GetProjectDiagnosticsAsync(session, projectId, limit: 100);
            Assert.Null(baselineError);
            var actual = new List<DiagnosticItem>(second.Page.Items);
            var cursor = second.Page.NextCursor;
            for (var i = 0; i < 20 && cursor is not null; i++)
            {
                var (page, error) = await service.GetProjectDiagnosticsAsync(
                    session, "", limit: 1, cursor: cursor, softBudget: TimeSpan.Zero);
                Assert.Null(error);
                actual.AddRange(page!.Page.Items);
                cursor = page.Page.NextCursor;
                if (page.Page.Truncated) Assert.NotNull(cursor);
            }
            Assert.Null(cursor);
            Assert.Equal(baseline!.Page.Items, actual);
            Assert.Equal(1, session.FactoryCalls);
        }
        finally
        {
            session.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task project_diagnostics_batch_with_zero_budget_finishes_fsharp_project()
    {
        var root = CreateTempDir("batch-fsharp");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]), FakeSolutionLoader.ImmediateWithFsharpDiagnostics(),
                softBudgetOptions: new SoftBudgetOptions
                {
                    SingleProjectCompile = TimeSpan.Zero,
                    BatchDiagnostics = TimeSpan.Zero
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var projectsResult = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projectId = Assert.Single(InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(projectsResult).Projects).ProjectId;
            var all = new List<DiagnosticItemDto>();
            string? cursor = null;
            var cursors = new HashSet<string>();
            for (var i = 0; i < 30; i++)
            {
                var result = await fx.Client.CallToolAsync("project_diagnostics",
                    new Dictionary<string, object?> { ["limit"] = 1, ["cursor"] = cursor });
                Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
                var page = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(result);
                all.AddRange(page.Items);
                cursor = page.NextCursor;
                if (!page.Truncated) break;
                Assert.NotNull(cursor);
                Assert.True(cursors.Add(cursor));
            }
            Assert.Null(cursor);
            Assert.True(all.Count >= 3);
            Assert.All(all, item => Assert.Equal(projectId, item.ProjectId));
            Assert.Equal(all.Count, all.DistinctBy(item =>
                (item.Id, item.Message, item.FilePath, item.Line, item.Column, item.EndLine, item.EndColumn)).Count());
            Assert.Contains(all, item => item.Id == "FS0001");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task scoped_diagnostics_resume_inflight_compile_with_same_zero_budget()
    {
        var loaded = FakeSolutionLoader.CreateDiagnosticsLoaded(@"C:\fake\BrokenLib.csproj");
        using var session = new BlockingDiagnosticsSession(loaded.Solution);
        var projectId = loaded.Solution.Projects.Single().Id.Id.ToString("D");
        var service = new DiagnosticQueryService();
        var (first, error) = await service.GetProjectDiagnosticsAsync(session, projectId, softBudget: TimeSpan.Zero);
        Assert.Null(error);
        Assert.True(first!.Page.Truncated);
        Assert.Empty(first.Page.Items);
        await session.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var continuation = service.GetProjectDiagnosticsAsync(session, projectId,
            cursor: first.Page.NextCursor, softBudget: TimeSpan.Zero);
        Assert.False(continuation.IsCompleted);
        Assert.Equal(1, session.FactoryCalls);
        session.Release.SetResult();
        var (second, secondError) = await continuation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(secondError);
        Assert.NotEmpty(second!.Page.Items);
        Assert.Equal(1, session.FactoryCalls);
    }

    [Fact]
    public async Task scoped_roslyn_zero_budget_eventually_reports_all_diagnostics_once()
    {
        var loaded = FakeSolutionLoader.CreateDiagnosticsLoaded(@"C:\fake\BrokenLib.csproj");
        using var session = new WorkspaceSession(loaded, epoch: 1);
        var projectId = loaded.Solution.Projects.Single().Id.Id.ToString("D");
        var service = new DiagnosticQueryService();
        var (baseline, baselineError) = await service.GetProjectDiagnosticsAsync(session, projectId, limit: 100);
        Assert.Null(baselineError);
        var expected = baseline!.Page.Items;
        var actual = new List<DiagnosticItem>();
        var cursors = new HashSet<string>();
        string? cursor = null;
        for (var i = 0; i < 20; i++)
        {
            var (result, error) = await service.GetProjectDiagnosticsAsync(session, projectId, limit: 1,
                cursor: cursor, softBudget: TimeSpan.Zero);
            Assert.Null(error);
            actual.AddRange(result!.Page.Items);
            cursor = result.Page.NextCursor;
            if (!result.Page.Truncated) break;
            Assert.NotNull(cursor);
            Assert.True(cursors.Add(cursor), "The scoped diagnostics cursor did not advance.");
        }
        Assert.Null(cursor);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task project_diagnostics_errors_with_workspace_not_ready_while_loading()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.DelayedWithDiagnostics(TimeSpan.FromMilliseconds(1000)));

            var open = await fx.Client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = solution });
            Assert.True(open.IsError is not true);

            var result = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?> { ["projectId"] = Guid.NewGuid().ToString("D") });

            Assert.True(result.IsError is true);
            var body = InProcessMcpFixture.Deserialize<PolicyErrorDto>(result);
            Assert.Equal(PolicyErrorCodes.WorkspaceNotReady, body.Error);
            Assert.Contains("workspace_status", body.SuggestedAction, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task project_diagnostics_rejects_unknown_project_id()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithDiagnostics());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var result = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?> { ["projectId"] = Guid.NewGuid().ToString("D") });

            Assert.True(result.IsError is true);
            var body = InProcessMcpFixture.Deserialize<PolicyErrorDto>(result);
            Assert.Equal(PolicyErrorCodes.ProjectNotFound, body.Error);
            Assert.Contains("workspace_list_projects", body.SuggestedAction, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task project_diagnostics_pages_with_epoch_cursor_and_continues()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithDiagnostics());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);
            var projectId = Assert.Single(projects.Projects).ProjectId;

            var page1 = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?>
                {
                    ["projectId"] = projectId,
                    ["limit"] = 2
                });

            Assert.True(page1.IsError is not true);
            var first = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(page1);
            Assert.Equal(2, first.Items.Count);
            Assert.True(first.Truncated);
            Assert.False(string.IsNullOrWhiteSpace(first.NextCursor));
            Assert.Contains("nextCursor", first.Message, StringComparison.OrdinalIgnoreCase);
            Assert.All(first.Items, d =>
            {
                Assert.False(string.IsNullOrWhiteSpace(d.Id));
                Assert.True(
                    d.Severity is "Error" or "Warning",
                    $"Unexpected severity: {d.Severity}");
                Assert.Equal(projectId, d.ProjectId);
            });

            var all = first.Items.ToList();
            var cursor = first.NextCursor;
            for (var guard = 0; guard < 20 && cursor is not null; guard++)
            {
                var page = await fx.Client.CallToolAsync(
                    "project_diagnostics",
                    new Dictionary<string, object?>
                    {
                        ["projectId"] = projectId,
                        ["limit"] = 2,
                        ["cursor"] = cursor
                    });

                Assert.True(page.IsError is not true);
                var body = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(page);
                Assert.NotEmpty(body.Items);
                Assert.DoesNotContain(
                    body.Items,
                    d => all.Any(f =>
                        f.Id == d.Id &&
                        f.Message == d.Message &&
                        f.Line == d.Line &&
                        f.Column == d.Column));
                all.AddRange(body.Items);
                cursor = body.NextCursor;
                if (!body.Truncated)
                {
                    Assert.Null(body.NextCursor);
                    break;
                }
            }

            Assert.Null(cursor);
            Assert.True(all.Count > 2);
            Assert.Contains(all, d => d.Severity == "Warning" && d.Message.Contains("DiagWarnA", StringComparison.Ordinal));
            Assert.Contains(all, d => d.Severity == "Error");
            Assert.Equal(all.Count, all.DistinctBy(d => (d.Id, d.Message, d.Line, d.Column)).Count());
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task batch_project_diagnostics_pages_through_all_roslyn_diagnostics()
    {
        await using var loaded = FakeSolutionLoader.CreateDiagnosticsLoaded(@"C:\fake\BrokenLib.csproj");
        var project = loaded.Solution.Projects.Single();
        var source = string.Join("\n", Enumerable.Range(1, 120).Select(i => $"#warning Diagnostic {i}"));
        var solution = loaded.Solution.WithDocumentText(project.Documents.Single().Id, SourceText.From(source));
        using var session = new WorkspaceSession(loaded, epoch: 1, solution: solution);
        var service = new DiagnosticQueryService();

        var (first, firstError) = await service.GetProjectDiagnosticsAsync(session, projectId: "", limit: 100);
        Assert.Null(firstError);
        Assert.Equal(100, first!.Page.Items.Count);
        Assert.True(first.Page.Truncated);
        Assert.NotNull(first.Page.NextCursor);

        var (second, secondError) = await service.GetProjectDiagnosticsAsync(
            session, projectId: "", limit: 100, cursor: first.Page.NextCursor);
        Assert.Null(secondError);
        Assert.False(second!.Page.Truncated);
        Assert.Equal(Enumerable.Range(1, 120), first.Page.Items.Concat(second.Page.Items).Select(item => item.Line!.Value));
    }

    [Fact]
    public async Task GetProjectDiagnosticsAsync_soft_budget_zero_truncates_with_continuation_message()
    {
        var loaded = FakeSolutionLoader.CreateDiagnosticsLoaded(@"C:\fake\BrokenLib.csproj");
        var service = new DiagnosticQueryService();
        using var session = new WorkspaceSession(loaded, epoch: 1);
        var projectId = loaded.Solution.Projects.Single().Id.Id.ToString("D");

        var (result, error) = await service.GetProjectDiagnosticsAsync(
            session,
            projectId,
            softBudget: TimeSpan.Zero);

        Assert.Null(error);
        Assert.NotNull(result);
        var page = result!.Page;
        Assert.True(page.Truncated);
        Assert.False(string.IsNullOrWhiteSpace(page.NextCursor));
        Assert.Empty(page.Items);
        Assert.Contains("Soft budget", page.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("do not retry from scratch", page.Message, StringComparison.OrdinalIgnoreCase);

        var (continued, continueError) = await service.GetProjectDiagnosticsAsync(
            session,
            projectId,
            cursor: page.NextCursor,
            softBudget: TimeSpan.FromSeconds(30));

        Assert.Null(continueError);
        Assert.NotNull(continued);
        Assert.NotEmpty(continued!.Page.Items);
        Assert.DoesNotContain("SoftBudgetExceeded", continued.Page.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetProjectDiagnosticsAsync_omitted_project_id_budget_hit_before_scan_completes_is_truncated_not_complete()
    {
        var loaded = FakeSolutionLoader.CreateDiagnosticsLoaded(@"C:\fake\BrokenLib.csproj");
        var service = new DiagnosticQueryService();
        using var session = new WorkspaceSession(loaded, epoch: 1);

        var (result, error) = await service.GetProjectDiagnosticsAsync(
            session,
            projectId: string.Empty,
            softBudget: TimeSpan.Zero);

        Assert.Null(error);
        Assert.NotNull(result);
        var page = result!.Page;
        Assert.True(page.Truncated);
        Assert.False(string.IsNullOrWhiteSpace(page.NextCursor));
        Assert.DoesNotContain("complete", page.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no error or warning", page.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Soft budget", page.Message, StringComparison.OrdinalIgnoreCase);

        var (continued, continueError) = await service.GetProjectDiagnosticsAsync(
            session,
            projectId: string.Empty,
            cursor: page.NextCursor,
            softBudget: TimeSpan.FromSeconds(30));

        Assert.Null(continueError);
        Assert.NotNull(continued);
        Assert.NotEmpty(continued!.Page.Items);
        Assert.DoesNotContain("no error or warning", continued.Page.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task project_diagnostics_rejects_stale_cursor()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithDiagnostics());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);
            var projectId = Assert.Single(projects.Projects).ProjectId;

            var stale = MemberPageCursor.Encode(epoch: 999, offset: 0, tool: "project_diagnostics", queryId: projectId);

            var result = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?>
                {
                    ["projectId"] = projectId,
                    ["cursor"] = stale
                });

            Assert.True(result.IsError is true);
            var body = InProcessMcpFixture.Deserialize<PolicyErrorDto>(result);
            Assert.Equal(PolicyErrorCodes.StaleCursor, body.Error);
            Assert.Contains("project_diagnostics", body.SuggestedAction, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("without", body.SuggestedAction, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDelete(root);
        }
    }


    [Fact]
    public async Task project_diagnostics_accepts_vb_project_and_pages()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithVbDiagnostics());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);
            var vb = Assert.Single(projects.Projects);
            Assert.Equal("vb", vb.Language);

            var page1 = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?>
                {
                    ["projectId"] = vb.ProjectId,
                    ["limit"] = 2
                });
            Assert.True(page1.IsError is not true, InProcessMcpFixture.TextOf(page1));
            var first = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(page1);
            Assert.Equal(2, first.Items.Count);
            Assert.True(first.Truncated);
            Assert.False(string.IsNullOrWhiteSpace(first.NextCursor));
            Assert.All(first.Items, d =>
            {
                Assert.False(string.IsNullOrWhiteSpace(d.Id));
                Assert.True(d.Severity is "Error" or "Warning");
                Assert.Equal(vb.ProjectId, d.ProjectId);
            });

            var page2 = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?>
                {
                    ["projectId"] = vb.ProjectId,
                    ["limit"] = 2,
                    ["cursor"] = first.NextCursor
                });
            Assert.True(page2.IsError is not true, InProcessMcpFixture.TextOf(page2));
            var second = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(page2);
            Assert.NotEmpty(second.Items);
            Assert.Empty(first.Items.Select(i => (i.Id, i.FilePath, i.Line)).Intersect(
                second.Items.Select(i => (i.Id, i.FilePath, i.Line))));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task project_diagnostics_unknown_id_is_not_phrased_as_no_csharp_when_vb_is_present()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "Mixed.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithVbAndCSharp());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var result = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?> { ["projectId"] = Guid.NewGuid().ToString("D") });

            Assert.True(result.IsError is true);
            var body = InProcessMcpFixture.Deserialize<PolicyErrorDto>(result);
            Assert.Equal(PolicyErrorCodes.ProjectNotFound, body.Error);
            Assert.DoesNotContain("No C# project", InProcessMcpFixture.TextOf(result), StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }


    [Fact]
    public async Task project_diagnostics_accepts_fsharp_project_and_pages()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithFsharpDiagnostics());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);
            var fs = Assert.Single(projects.Projects);
            Assert.Equal("fsharp", fs.Language);

            var page1 = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?>
                {
                    ["projectId"] = fs.ProjectId,
                    ["limit"] = 2
                });
            Assert.True(page1.IsError is not true, InProcessMcpFixture.TextOf(page1));
            var first = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(page1);
            Assert.Equal(2, first.Items.Count);
            Assert.True(first.Truncated);
            Assert.False(string.IsNullOrWhiteSpace(first.NextCursor));
            Assert.All(first.Items, d =>
            {
                Assert.False(string.IsNullOrWhiteSpace(d.Id));
                Assert.True(d.Severity is "Error" or "Warning");
                Assert.Equal(fs.ProjectId, d.ProjectId);
            });

            var page2 = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?>
                {
                    ["projectId"] = fs.ProjectId,
                    ["limit"] = 2,
                    ["cursor"] = first.NextCursor
                });
            Assert.True(page2.IsError is not true, InProcessMcpFixture.TextOf(page2));
            var second = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(page2);
            Assert.NotEmpty(second.Items);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task project_diagnostics_flags_missing_metadata_references_as_degraded()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithMissingMetadataReferences());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);
            var projectId = Assert.Single(projects.Projects).ProjectId;

            var result = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?> { ["projectId"] = projectId });

            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(result);
            Assert.True(body.Degraded);
            Assert.NotNull(body.DegradedReason);
            Assert.Contains("metadata references", body.DegradedReason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("dotnet build", body.DegradedReason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(body.Items, d => d.Id == "CS0012");
            // Ambiguous typo diagnostics stay listed — the flag does not filter them.
            Assert.Contains(body.Items, d => d.Id is "CS0234" or "CS0246");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task project_diagnostics_omits_degraded_for_a_clean_compilation()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithDiagnostics());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);
            var projectId = Assert.Single(projects.Projects).ProjectId;

            var result = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?> { ["projectId"] = projectId });

            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(result);
            Assert.NotEmpty(body.Items);
            Assert.Null(body.Degraded);
            Assert.Null(body.DegradedReason);
            Assert.DoesNotContain("\"degraded\"", InProcessMcpFixture.TextOf(result), StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task GetProjectDiagnosticsAsync_missing_metadata_references_report_degraded_with_count()
    {
        var loaded = FakeSolutionLoader.CreateMissingMetadataReferencesLoaded(@"C:\fake\DegradedLib.csproj");
        var service = new DiagnosticQueryService();
        using var session = new WorkspaceSession(loaded, epoch: 1);
        var projectId = loaded.Solution.Projects.Single().Id.Id.ToString("D");

        var (result, error) = await service.GetProjectDiagnosticsAsync(session, projectId);

        Assert.Null(error);
        Assert.NotNull(result);
        Assert.True(
            result!.Degraded,
            "diagnostics: " + string.Join(" | ", result.Page.Items.Select(d => $"{d.Id}:{d.Message}")));
        Assert.Equal(
            result.Page.Items.Count(d => MissingMetadataDiagnostics.IsMissingMetadataDiagnostic(d.Id)),
            result.MissingMetadataDiagnosticCount);
        Assert.True(result.MissingMetadataDiagnosticCount >= 1);
        Assert.Contains(result.Page.Items, d => d.Id == "CS0012");
    }

    [Fact]
    public async Task project_diagnostics_flags_unmaterialized_project_reference_as_degraded()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithUnmaterializedProjectReference());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);
            var projectId = projects.Projects.Single(p => p.Name == "GhostConsumer").ProjectId;

            var result = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?> { ["projectId"] = projectId });

            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(result);
            Assert.True(body.Degraded);
            Assert.NotNull(body.DegradedReason);
            Assert.Contains("project reference", body.DegradedReason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("GhostDep", body.DegradedReason, StringComparison.Ordinal);
            Assert.Contains("dotnet build", body.DegradedReason, StringComparison.OrdinalIgnoreCase);
            // Cascade errors from the missing reference stay listed — the flag does not filter them.
            Assert.Contains(body.Items, d => d.Id is "CS0234" or "CS0246" or "CS1061");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task project_diagnostics_omits_degraded_for_typo_ids_with_resolved_references()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithUnmaterializedProjectReference());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);
            var projectId = projects.Projects.Single(p => p.Name == "PlainLib").ProjectId;

            var result = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?> { ["projectId"] = projectId });

            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(result);
            Assert.Contains(body.Items, d => d.Id is "CS0234" or "CS1061");
            Assert.Null(body.Degraded);
            Assert.Null(body.DegradedReason);
            Assert.DoesNotContain("\"degraded\"", InProcessMcpFixture.TextOf(result), StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task GetProjectDiagnosticsAsync_unmaterialized_project_reference_reports_degraded()
    {
        var loaded = FakeSolutionLoader.CreateUnmaterializedProjectReferenceLoaded(@"C:\fake");
        var service = new DiagnosticQueryService();
        using var session = new WorkspaceSession(loaded, epoch: 1);
        var projectId = loaded.Solution.Projects.Single(p => p.Name == "GhostConsumer").Id.Id.ToString("D");

        var (result, error) = await service.GetProjectDiagnosticsAsync(session, projectId);

        Assert.Null(error);
        Assert.NotNull(result);
        Assert.True(
            result!.Degraded,
            "diagnostics: " + string.Join(" | ", result.Page.Items.Select(d => $"{d.Id}:{d.Message}")));
        Assert.Equal(0, result.MissingMetadataDiagnosticCount);
        var missing = Assert.Single(result.UnmaterializedReferences);
        Assert.Contains("GhostDep", missing, StringComparison.Ordinal);
        Assert.Contains(result.Page.Items, d => d.Id is "CS0234" or "CS0246" or "CS1061");
    }

    [Fact]
    public async Task GetProjectDiagnosticsAsync_typo_ids_with_resolved_references_is_not_degraded()
    {
        var loaded = FakeSolutionLoader.CreateUnmaterializedProjectReferenceLoaded(@"C:\fake");
        var service = new DiagnosticQueryService();
        using var session = new WorkspaceSession(loaded, epoch: 1);
        var projectId = loaded.Solution.Projects.Single(p => p.Name == "PlainLib").Id.Id.ToString("D");

        var (result, error) = await service.GetProjectDiagnosticsAsync(session, projectId);

        Assert.Null(error);
        Assert.NotNull(result);
        Assert.False(result!.Degraded);
        Assert.Empty(result.UnmaterializedReferences);
        Assert.Contains(result.Page.Items, d => d.Id is "CS0234" or "CS1061");
    }

    [Fact]
    public async Task project_diagnostics_flags_unresolved_analyzer_reference_as_degraded()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithUnresolvedAnalyzerDegraded());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);
            var projectId = projects.Projects.Single(p => p.Name == "GenConsumer").ProjectId;

            var result = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?> { ["projectId"] = projectId });

            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(result);
            Assert.True(body.Degraded);
            Assert.NotNull(body.DegradedReason);
            Assert.Contains("analyzer", body.DegradedReason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("SourceGen.Generators.dll", body.DegradedReason, StringComparison.Ordinal);
            Assert.Contains("source generator", body.DegradedReason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("CS0103", body.DegradedReason, StringComparison.Ordinal);
            Assert.Contains("dotnet build", body.DegradedReason, StringComparison.OrdinalIgnoreCase);
            // Cascade errors from the missing generator stay listed — the flag does not filter them.
            Assert.Contains(body.Items, d => d.Id is "CS0246" or "CS0103" or "CS1061");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task project_diagnostics_omits_degraded_when_analyzer_references_resolve()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithUnresolvedAnalyzerDegraded());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);
            var projectId = projects.Projects.Single(p => p.Name == "CleanLib").ProjectId;

            var result = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?> { ["projectId"] = projectId });

            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(result);
            Assert.Contains(body.Items, d => d.Id is "CS1061");
            Assert.Null(body.Degraded);
            Assert.Null(body.DegradedReason);
            Assert.DoesNotContain("\"degraded\"", InProcessMcpFixture.TextOf(result), StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task project_diagnostics_flags_unresolved_analyzer_on_fsharp_project()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithFsharpUnresolvedAnalyzer());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);
            var projectId = Assert.Single(projects.Projects).ProjectId;

            var result = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?> { ["projectId"] = projectId });

            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(result);
            Assert.True(body.Degraded);
            Assert.NotNull(body.DegradedReason);
            Assert.Contains("analyzer", body.DegradedReason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Fs.Generators.dll", body.DegradedReason, StringComparison.Ordinal);
            Assert.Contains("dotnet build", body.DegradedReason, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task GetProjectDiagnosticsAsync_unresolved_analyzer_reports_degraded()
    {
        var loaded = FakeSolutionLoader.CreateUnresolvedAnalyzerDegradedLoaded(@"C:\fake");
        var service = new DiagnosticQueryService();
        using var session = new WorkspaceSession(loaded, epoch: 1);
        var projectId = loaded.Solution.Projects.Single(p => p.Name == "GenConsumer").Id.Id.ToString("D");

        var (result, error) = await service.GetProjectDiagnosticsAsync(session, projectId);

        Assert.Null(error);
        Assert.NotNull(result);
        Assert.True(
            result!.Degraded,
            "diagnostics: " + string.Join(" | ", result.Page.Items.Select(d => $"{d.Id}:{d.Message}")));
        Assert.Equal(0, result.MissingMetadataDiagnosticCount);
        Assert.Empty(result.UnmaterializedReferences);
        var analyzer = Assert.Single(result.UnresolvedAnalyzers);
        Assert.Contains("SourceGen.Generators.dll", analyzer, StringComparison.Ordinal);
        Assert.Contains(result.Page.Items, d => d.Id is "CS0246" or "CS0103" or "CS1061");
    }

    [Fact]
    public async Task GetProjectDiagnosticsAsync_attached_unresolved_analyzer_stub_reports_degraded()
    {
        // No loader provenance — the UnresolvedAnalyzerReference stub itself is
        // the structural evidence, the same criterion project_list_generators
        // applies before any stub stripping ran (issue #566).
        var loaded = FakeSolutionLoader.CreateUnresolvedAnalyzerDegradedLoaded(@"C:\fake", keepStubAttached: true);
        var service = new DiagnosticQueryService();
        using var session = new WorkspaceSession(loaded, epoch: 1);
        var projectId = loaded.Solution.Projects.Single(p => p.Name == "GenConsumer").Id.Id.ToString("D");

        var (result, error) = await service.GetProjectDiagnosticsAsync(session, projectId);

        Assert.Null(error);
        Assert.NotNull(result);
        Assert.True(result!.Degraded);
        var analyzer = Assert.Single(result.UnresolvedAnalyzers);
        Assert.Contains("SourceGen.Generators.dll", analyzer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetProjectDiagnosticsAsync_soft_budget_hit_still_carries_unresolved_analyzers()
    {
        var loaded = FakeSolutionLoader.CreateUnresolvedAnalyzerDegradedLoaded(@"C:\fake");
        var service = new DiagnosticQueryService();
        using var session = new WorkspaceSession(loaded, epoch: 1);
        var projectId = loaded.Solution.Projects.Single(p => p.Name == "GenConsumer").Id.Id.ToString("D");

        var (result, error) = await service.GetProjectDiagnosticsAsync(
            session,
            projectId,
            softBudget: TimeSpan.Zero);

        Assert.Null(error);
        Assert.NotNull(result);
        Assert.True(result!.Page.Truncated);
        Assert.True(result.Degraded);
        var analyzer = Assert.Single(result.UnresolvedAnalyzers);
        Assert.Contains("SourceGen.Generators.dll", analyzer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetProjectDiagnosticsAsync_batch_collects_unresolved_analyzers()
    {
        var loaded = FakeSolutionLoader.CreateUnresolvedAnalyzerDegradedLoaded(@"C:\fake");
        var service = new DiagnosticQueryService();
        using var session = new WorkspaceSession(loaded, epoch: 1);

        var (result, error) = await service.GetProjectDiagnosticsAsync(session, projectId: string.Empty);

        Assert.Null(error);
        Assert.NotNull(result);
        Assert.True(result!.Degraded);
        var analyzer = Assert.Single(result.UnresolvedAnalyzers);
        Assert.Contains("SourceGen.Generators.dll", analyzer, StringComparison.Ordinal);
        Assert.Contains(result.Page.Items, d => d.ProjectId ==
            loaded.Solution.Projects.Single(p => p.Name == "CleanLib").Id.Id.ToString("D"));
    }

    private sealed class BlockingDiagnosticsSession(Solution solution) : IWorkspaceSession
    {
        private readonly CompilationLru _cache = new(1);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int FactoryCalls { get; private set; }
        public long Epoch => 1;
        public Solution Solution { get; } = solution;
        public FSharpWorkspaceSnapshot FSharpSnapshot { get; } = new(1, []);
        public Task<Compilation> GetCompilationAsync(ProjectId id, CancellationToken cancellationToken = default) =>
            _cache.GetOrAddAsync(Solution.GetProject(id)!, async (project, ct) =>
            {
                FactoryCalls++;
                Started.TrySetResult();
                await Release.Task.WaitAsync(ct);
                return (await project.GetCompilationAsync(ct))!;
            }, cancellationToken);
        public Task<Compilation> GetCompilationWithoutGeneratedTreesAsync(ProjectId id, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<DriverRunSnapshot> GetGeneratorRunResultAsync(ProjectId id, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }

    private static string CreateTempDir(string label)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotnet-mcp-{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // best-effort cleanup
        }
    }
}
