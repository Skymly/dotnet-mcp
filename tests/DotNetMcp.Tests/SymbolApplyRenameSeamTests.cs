using DotNetMcp.Core;
using DotNetMcp.Server;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Tests;

public class SymbolApplyRenameSeamTests
{
    [Fact]
    public async Task partial_rollback_error_is_exposed_by_mcp_and_blocks_new_sessions()
    {
        const string writeDetail = "injected-write-detail";
        const string rollbackDetail = "injected-rollback-detail";
        var root = CreateTempDir("private-partial");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var writes = 0;
        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    FileWatcher = new ManualWorkspaceFileWatcher(),
                    Debounce = TimeSpan.Zero,
                    BeforeApplyFinalPathGate = () =>
                    {
                        if (Interlocked.Increment(ref writes) == 2) throw new IOException(writeDetail);
                    },
                    BeforeRollbackWrite = () => throw new IOException(rollbackDetail)
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var resolved = await fx.Client.CallToolAsync("symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "RenameApp.Widget.Ping" });
            Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;
            var preview = await fx.Client.CallToolAsync("symbol_preview_rename",
                new Dictionary<string, object?> { ["handle"] = handle, ["newName"] = "Pong" });
            Assert.True(preview.IsError is not true, InProcessMcpFixture.TextOf(preview));
            var held = InProcessMcpFixture.Deserialize<SymbolPreviewRenameResultDto>(preview);
            Assert.Equal(2, held.Documents.Count);
            var apply = await fx.Client.CallToolAsync("symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = held.PreviewId });
            Assert.True(apply.IsError is true, InProcessMcpFixture.TextOf(apply));
            var error = InProcessMcpFixture.Deserialize<PolicyErrorDto>(apply);
            Assert.Equal(PolicyErrorCodes.WorkspaceEditRollbackIncomplete, error.Error);
            Assert.Equal(new[] { held.Documents[0].Path }, error.AffectedPaths);
            var errorText = InProcessMcpFixture.TextOf(apply);
            Assert.DoesNotContain(writeDetail, errorText, StringComparison.Ordinal);
            Assert.DoesNotContain(rollbackDetail, errorText, StringComparison.Ordinal);
            Assert.DoesNotContain("same previewId", error.SuggestedAction, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(held.Documents[0].NewText, await File.ReadAllTextAsync(held.Documents[0].Path));
            Assert.Equal(held.Documents[1].OldText, await File.ReadAllTextAsync(held.Documents[1].Path));
            Assert.Equal(held.Epoch + 1, fx.WorkspaceHost.CurrentEpoch);
            var status = await fx.Client.CallToolAsync("workspace_status", new Dictionary<string, object?>());
            var statusDto = InProcessMcpFixture.Deserialize<WorkspaceStatusDto>(status);
            Assert.Equal("failed", statusDto.Phase);
            Assert.Equal(PolicyErrorCodes.WorkspaceEditRollbackIncomplete, statusDto.ErrorCode);
            var query = await fx.Client.CallToolAsync("symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "RenameApp.Widget.Ping" });
            Assert.Equal(PolicyErrorCodes.WorkspaceNotReady, InProcessMcpFixture.Deserialize<PolicyErrorDto>(query).Error);
            var retry = fx.WorkspaceEdit.Apply(held.PreviewId, WorkspaceEditKind.RenamePreview);
            Assert.Equal(PolicyErrorCodes.PreviewNotFound, retry.Error?.Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task affected_scope_and_snapshot_include_every_owner_of_a_linked_path()
    {
        var workspace = new AdhocWorkspace();
        var first = ProjectId.CreateNewId();
        var second = ProjectId.CreateNewId();
        var unrelated = ProjectId.CreateNewId();
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "Shared.cs");
        var firstDoc = DocumentId.CreateNewId(first);
        var secondDoc = DocumentId.CreateNewId(second);
        var oldText = SourceText.From("class Before {}");
        var solution = workspace.CurrentSolution
            .AddProject(first, "First", "First", LanguageNames.CSharp)
            .AddProject(second, "Second", "Second", LanguageNames.CSharp)
            .AddProject(unrelated, "Unrelated", "Unrelated", LanguageNames.CSharp)
            .AddDocument(firstDoc, "Shared.cs", oldText, filePath: path)
            .AddDocument(secondDoc, "Shared.cs", oldText, filePath: path);
        await using var loaded = new LoadedSolution(workspace, solution, []);
        using var before = new WorkspaceSession(loaded, epoch: 1);
        var affected = before.GetAffectedProjectIds([path]);
        Assert.Equal(new[] { first.Id.ToString("D"), second.Id.ToString("D") }.Order(StringComparer.Ordinal), affected);

        Assert.True(loaded.TryUpdateDocumentFromText(path, SourceText.From("class After {}")));
        Assert.Equal("class Before {}", (await before.Solution.GetDocument(firstDoc)!.GetTextAsync()).ToString());
        foreach (var id in new[] { firstDoc, secondDoc })
        {
            Assert.Equal("class After {}", (await loaded.Solution.GetDocument(id)!.GetTextAsync()).ToString());
        }
    }

    [Fact]
    public async Task apply_rename_writes_preview_files_and_old_handle_is_gone()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir));

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var widgetPath = Path.Combine(projectDir, "Widget.cs");
            var callerPath = Path.Combine(projectDir, "Caller.cs");
            var extraPath = Path.Combine(projectDir, "RenameApp.csproj");
            var extraBefore = await File.ReadAllTextAsync(extraPath);

            var resolved = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "RenameApp.Widget.Ping" });
            var hit = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved);
            var handle = hit.Handle;

            var preview = await fx.Client.CallToolAsync(
                "symbol_preview_rename",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["newName"] = "Pong"
                });
            var previewBody = InProcessMcpFixture.Deserialize<SymbolPreviewRenameResultDto>(preview);
            Assert.Equal(hit.Summary.ProjectId, Assert.Single(previewBody.AffectedProjectIds));
            var epochBefore = fx.WorkspaceHost.CurrentEpoch;

            var apply = await fx.Client.CallToolAsync(
                "symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = previewBody.PreviewId });
            Assert.True(apply.IsError is not true, InProcessMcpFixture.TextOf(apply));
            var applyBody = InProcessMcpFixture.Deserialize<SymbolApplyRenameResultDto>(apply);
            Assert.Equal(epochBefore + 1, applyBody.Epoch);
            Assert.Equal(2, applyBody.WrittenPaths.Count);
            var projectId = Assert.Single(applyBody.AffectedProjectIds);
            Assert.Equal(hit.Summary.ProjectId, projectId);
            var diagnostics = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?> { ["projectId"] = projectId });
            Assert.True(diagnostics.IsError is not true, InProcessMcpFixture.TextOf(diagnostics));
            Assert.DoesNotContain(InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(diagnostics).Items,
                diagnostic => diagnostic.Severity == "Error");

            var widget = await File.ReadAllTextAsync(widgetPath);
            var caller = await File.ReadAllTextAsync(callerPath);
            Assert.Contains("Pong", widget, StringComparison.Ordinal);
            Assert.DoesNotContain("Ping", widget, StringComparison.Ordinal);
            Assert.Contains("widget.Pong(2)", caller, StringComparison.Ordinal);
            Assert.Equal(extraBefore, await File.ReadAllTextAsync(extraPath));

            var old = await fx.Client.CallToolAsync(
                "symbol_summary",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(old.IsError is true);
            var oldErr = InProcessMcpFixture.Deserialize<PolicyErrorDto>(old);
            Assert.Equal(PolicyErrorCodes.SymbolNotFound, oldErr.Error);

            var fresh = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "RenameApp.Widget.Pong" });
            Assert.True(fresh.IsError is not true, InProcessMcpFixture.TextOf(fresh));
            var newHandle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(fresh).Handle;
            Assert.NotEqual(handle, newHandle);

            var twice = await fx.Client.CallToolAsync(
                "symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = previewBody.PreviewId });
            Assert.True(twice.IsError is true);
            Assert.Equal(
                PolicyErrorCodes.PreviewNotFound,
                InProcessMcpFixture.Deserialize<PolicyErrorDto>(twice).Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task apply_old_text_mismatch_keeps_disk_and_epoch()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var watcher = new ManualWorkspaceFileWatcher();

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    Debounce = TimeSpan.Zero,
                    FileWatcher = watcher
                });

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var widget = Path.Combine(projectDir, "Widget.cs");
            var resolved = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "RenameApp.Widget.Ping" });
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;
            var preview = await fx.Client.CallToolAsync(
                "symbol_preview_rename",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["newName"] = "Pong"
                });
            Assert.True(preview.IsError is not true, InProcessMcpFixture.TextOf(preview));
            var previewId = InProcessMcpFixture.Deserialize<SymbolPreviewRenameResultDto>(preview).PreviewId;
            var epochBefore = fx.WorkspaceHost.CurrentEpoch;
            var mutated = (await File.ReadAllTextAsync(widget)) + Environment.NewLine;
            await File.WriteAllTextAsync(widget, mutated);

            var apply = await fx.Client.CallToolAsync(
                "symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = previewId });
            Assert.True(apply.IsError is true);
            var error = InProcessMcpFixture.Deserialize<PolicyErrorDto>(apply);
            Assert.Equal(PolicyErrorCodes.PreviewTextMismatch, error.Error);
            Assert.DoesNotContain("Pong", error.Message, StringComparison.Ordinal);
            Assert.Equal(mutated, await File.ReadAllTextAsync(widget));
            Assert.Equal(epochBefore, fx.WorkspaceHost.CurrentEpoch);

            watcher.Raise(widget);
            Assert.True(fx.WorkspaceHost.CurrentEpoch > epochBefore);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task apply_same_preview_id_concurrently_writes_at_most_once()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir));

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var widget = Path.Combine(projectDir, "Widget.cs");
            var before = await File.ReadAllTextAsync(widget);
            var resolved = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "RenameApp.Widget.Ping" });
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;
            var preview = await fx.Client.CallToolAsync(
                "symbol_preview_rename",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["newName"] = "Pong"
                });
            Assert.True(preview.IsError is not true, InProcessMcpFixture.TextOf(preview));
            var previewId = InProcessMcpFixture.Deserialize<SymbolPreviewRenameResultDto>(preview).PreviewId;
            var epochBefore = fx.WorkspaceHost.CurrentEpoch;

            var first = fx.Client.CallToolAsync(
                "symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = previewId }).AsTask();
            var second = fx.Client.CallToolAsync(
                "symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = previewId }).AsTask();
            var results = await Task.WhenAll(first, second);
            var successes = results.Count(static r => r.IsError is not true);
            Assert.Equal(1, successes);
            var applied = InProcessMcpFixture.Deserialize<SymbolApplyRenameResultDto>(
                results.Single(static r => r.IsError is not true));
            Assert.Equal(epochBefore + 1, applied.Epoch);
            Assert.Equal(epochBefore + 1, fx.WorkspaceHost.CurrentEpoch);
            Assert.Contains("Pong", await File.ReadAllTextAsync(widget), StringComparison.Ordinal);
            Assert.Equal(
                PolicyErrorCodes.PreviewNotFound,
                InProcessMcpFixture.Deserialize<PolicyErrorDto>(
                    results.Single(static r => r.IsError is true)).Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task apply_rejects_missing_expired_and_stale_epoch_previews()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var watcher = new ManualWorkspaceFileWatcher();
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-08-19T00:00:00Z"));

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    Debounce = TimeSpan.Zero,
                    FileWatcher = watcher,
                    TimeProvider = clock,
                    WorkspaceEditPreviewTtl = TimeSpan.FromMinutes(5)
                });

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var resolved = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "RenameApp.Widget.Ping" });
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;
            var preview = await fx.Client.CallToolAsync(
                "symbol_preview_rename",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["newName"] = "Pong"
                });
            var previewId = InProcessMcpFixture.Deserialize<SymbolPreviewRenameResultDto>(preview).PreviewId;

            var missing = await fx.Client.CallToolAsync(
                "symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = "" });
            Assert.Equal(
                PolicyErrorCodes.PreviewNotFound,
                InProcessMcpFixture.Deserialize<PolicyErrorDto>(missing).Error);

            var unknown = await fx.Client.CallToolAsync(
                "symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = "deadbeefdeadbeef" });
            Assert.Equal(
                PolicyErrorCodes.PreviewNotFound,
                InProcessMcpFixture.Deserialize<PolicyErrorDto>(unknown).Error);

            clock.Advance(TimeSpan.FromMinutes(6));
            var expired = await fx.Client.CallToolAsync(
                "symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = previewId });
            Assert.Equal(
                PolicyErrorCodes.PreviewExpired,
                InProcessMcpFixture.Deserialize<PolicyErrorDto>(expired).Error);

            clock.Advance(TimeSpan.FromMinutes(-6));
            var freshPreview = await fx.Client.CallToolAsync(
                "symbol_preview_rename",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["newName"] = "Pong"
                });
            var freshPreviewId = InProcessMcpFixture.Deserialize<SymbolPreviewRenameResultDto>(freshPreview).PreviewId;
            var widget = Path.Combine(projectDir, "Widget.cs");
            await File.WriteAllTextAsync(widget, (await File.ReadAllTextAsync(widget)) + "\n");
            watcher.Raise(widget);
            var stale = await fx.Client.CallToolAsync(
                "symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = freshPreviewId });
            Assert.Equal(
                PolicyErrorCodes.PreviewEpochMismatch,
                InProcessMcpFixture.Deserialize<PolicyErrorDto>(stale).Error);

            Assert.Contains("Ping", await File.ReadAllTextAsync(widget), StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task preview_refuses_path_outside_trusted_roots_without_echoing_content()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var outside = Path.Combine(Path.GetTempPath(), "dotnet-mcp-outside-" + Guid.NewGuid().ToString("N") + ".cs");
        await File.WriteAllTextAsync(outside, "secret-source");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir));

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var planted = fx.WorkspaceEdit.Preview(new WorkspaceEditDraft(
                WorkspaceEditKind.RenamePreview,
                [new WorkspaceEditDocument(outside, "secret-source", "leaked")],
                []), fx.WorkspaceHost.CurrentEpoch);
            Assert.True(planted.Failed);
            Assert.Equal(PolicyErrorCodes.PreviewPathOutsideTrustedRoots, planted.Error!.Error);
            Assert.DoesNotContain("secret-source", planted.Error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("leaked", planted.Error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-source", planted.Error.SuggestedAction, StringComparison.Ordinal);
            Assert.Equal("secret-source", await File.ReadAllTextAsync(outside));
        }
        finally
        {
            TryDelete(root);
            try { File.Delete(outside); } catch { }
        }
    }

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), "dotnet-mcp-apply-" + prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return PathPolicy.Normalize(dir);
    }

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
        }
    }
}
