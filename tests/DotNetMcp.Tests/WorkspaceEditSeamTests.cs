using System.Text;
using DotNetMcp.Core;
using Microsoft.CodeAnalysis;
using DotNetMcp.Server;

namespace DotNetMcp.Tests;

public class WorkspaceEditSeamTests
{
    [Fact]
    public async Task rename_draft_from_old_session_is_refused_after_other_file_changes()
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var watcher = new ManualWorkspaceFileWatcher();
        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir),
                new WorkspaceHostOptions { FileWatcher = watcher, Debounce = TimeSpan.Zero });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var widget = Path.Combine(projectDir, "Widget.cs");
            var caller = Path.Combine(projectDir, "Caller.cs");
            var widgetText = await File.ReadAllTextAsync(widget);
            var callerText = await File.ReadAllTextAsync(caller);
            var resolved = await fx.Client.CallToolAsync("symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "RenameApp.Widget.Ping" });
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var held));
            using (held!)
            {
                var (draft, error) = await fx.GetRequiredService<LanguageAdapters>()
                    .BuildRenamePreviewAsync(held!, handle, "Pong");
                Assert.Null(error);
                Assert.NotNull(draft);
                Assert.Equal(2, draft!.Documents.Count);
                var updatedCaller = callerText.Replace("widget.Ping(2)", "widget.Ping(2) + widget.Ping(3)", StringComparison.Ordinal);
                await File.WriteAllTextAsync(caller, updatedCaller);
                watcher.Raise(caller);
                Assert.Equal(held!.Epoch + 1, fx.WorkspaceHost.CurrentEpoch);
                var stored = fx.WorkspaceEdit.Preview(new WorkspaceEditDraft(
                    WorkspaceEditKind.RenamePreview,
                    draft.Documents.Select(d => new WorkspaceEditDocument(d.Path, d.OldText, d.NewText)).ToArray(),
                    draft.InvalidatedHandles), held.Epoch);
                Assert.Equal(PolicyErrorCodes.PreviewEpochMismatch, stored.Error?.Error);
                Assert.Null(stored.Value);
                Assert.Equal(widgetText, await File.ReadAllTextAsync(widget));
                Assert.Equal(updatedCaller, await File.ReadAllTextAsync(caller));
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task disjoint_previews_competing_for_writer_lock_only_first_commits()
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        using var firstInside = new ManualResetEventSlim();
        using var secondWaiting = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var gateCalls = 0;
        var lockCalls = 0;
        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    FileWatcher = new ManualWorkspaceFileWatcher(),
                    Debounce = TimeSpan.Zero,
                    BeforeWriteLockForTests = () =>
                    {
                        if (Interlocked.Increment(ref lockCalls) == 2) secondWaiting.Set();
                    },
                    BeforeApplyFinalPathGate = () =>
                    {
                        if (Interlocked.Increment(ref gateCalls) == 1)
                        {
                            firstInside.Set();
                            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
                        }
                    }
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var widget = Path.Combine(projectDir, "Widget.cs");
            var caller = Path.Combine(projectDir, "Caller.cs");
            var oldWidget = await File.ReadAllTextAsync(widget);
            var oldCaller = await File.ReadAllTextAsync(caller);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var first = fx.WorkspaceEdit.Preview(new WorkspaceEditDraft(WorkspaceEditKind.RenamePreview,
                [new WorkspaceEditDocument(widget, oldWidget, oldWidget + "//first")], []), epoch);
            var second = fx.WorkspaceEdit.Preview(new WorkspaceEditDraft(WorkspaceEditKind.RenamePreview,
                [new WorkspaceEditDocument(caller, oldCaller, oldCaller + "//second")], []), epoch);
            Assert.False(first.Failed, first.Error?.Message);
            Assert.False(second.Failed, second.Error?.Message);
            var firstApply = Task.Run(() => fx.WorkspaceEdit.Apply(first.Value!.PreviewId, WorkspaceEditKind.RenamePreview));
            Task<WorkspaceEditOutcome<WorkspaceEditApplied>>? secondApply = null;
            try
            {
                Assert.True(firstInside.Wait(TimeSpan.FromSeconds(10)));
                secondApply = Task.Run(() => fx.WorkspaceEdit.Apply(second.Value!.PreviewId, WorkspaceEditKind.RenamePreview));
                Assert.True(secondWaiting.Wait(TimeSpan.FromSeconds(10)));
                Assert.False(secondApply.IsCompleted);
            }
            finally
            {
                release.Set();
            }
            var won = await firstApply.WaitAsync(TimeSpan.FromSeconds(15));
            var lost = await secondApply!.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(won.Failed, won.Error?.Message);
            Assert.Equal(PolicyErrorCodes.PreviewEpochMismatch, lost.Error?.Error);
            Assert.Equal(epoch + 1, won.Value!.Epoch);
            Assert.Equal(epoch + 1, fx.WorkspaceHost.CurrentEpoch);
            Assert.Equal(oldWidget + "//first", await File.ReadAllTextAsync(widget));
            Assert.Equal(oldCaller, await File.ReadAllTextAsync(caller));
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var session));
            using (session!)
            {
                Assert.Equal(epoch + 1, session!.Epoch);
                var id = session.Solution.GetDocumentIdsWithFilePath(widget).Single();
                Assert.Equal(oldWidget + "//first", (await session.Solution.GetDocument(id)!.GetTextAsync()).ToString());
                id = session.Solution.GetDocumentIdsWithFilePath(caller).Single();
                Assert.Equal(oldCaller, (await session.Solution.GetDocument(id)!.GetTextAsync()).ToString());
            }
        }
        finally
        {
            release.Set();
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task incomplete_rollback_invalidates_workspace_and_consumes_preview(bool externalSave)
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var widget = Path.Combine(projectDir, "Widget.cs");
        const string sentinel = "// editor retained\n";
        var gateCalls = 0;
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
                        if (Interlocked.Increment(ref gateCalls) == 2) throw new IOException("private error detail");
                    },
                    BeforeRollbackWrite = () =>
                    {
                        if (externalSave) File.WriteAllText(widget, sentinel);
                        else throw new InvalidOperationException("private rollback detail");
                    }
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var caller = Path.Combine(projectDir, "Caller.cs");
            var oldWidget = await File.ReadAllTextAsync(widget);
            var oldCaller = await File.ReadAllTextAsync(caller);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var held = fx.WorkspaceEdit.Preview(new WorkspaceEditDraft(WorkspaceEditKind.RenamePreview,
                [new WorkspaceEditDocument(widget, oldWidget, oldWidget + "//tool"),
                 new WorkspaceEditDocument(caller, oldCaller, oldCaller + "//tool")], []), epoch);
            Assert.False(held.Failed, held.Error?.Message);
            var result = fx.WorkspaceEdit.Apply(held.Value!.PreviewId, WorkspaceEditKind.RenamePreview);
            Assert.Equal(PolicyErrorCodes.WorkspaceEditRollbackIncomplete, result.Error?.Error);
            Assert.Equal(new[] { widget }, result.Error!.AffectedPaths);
            Assert.DoesNotContain("private", result.Error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("same previewId", result.Error.SuggestedAction, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(externalSave ? sentinel : oldWidget + "//tool", await File.ReadAllTextAsync(widget));
            Assert.Equal(oldCaller, await File.ReadAllTextAsync(caller));
            Assert.Equal(epoch + 1, fx.WorkspaceHost.CurrentEpoch);
            Assert.Equal("failed", fx.WorkspaceHost.GetStatus().Phase);
            Assert.Equal(PolicyErrorCodes.WorkspaceEditRollbackIncomplete, fx.WorkspaceHost.GetStatus().ErrorCode);
            Assert.Contains("workspace_open", fx.WorkspaceHost.GetStatus().SuggestedAction, StringComparison.Ordinal);
            Assert.False(fx.WorkspaceHost.TryGetReadySession(out _));
            var retry = fx.WorkspaceEdit.Apply(held.Value.PreviewId, WorkspaceEditKind.RenamePreview);
            Assert.Equal(PolicyErrorCodes.PreviewNotFound, retry.Error?.Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task atomic_replacement_before_publication_is_preserved_and_not_published_as_success()
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        var widget = Path.Combine(projectDir, "Widget.cs");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        const string sentinel = "// replaced by editor\n";
        var replace = false;
        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    FileWatcher = new ManualWorkspaceFileWatcher(),
                    Debounce = TimeSpan.Zero,
                    BeforeFSharpSnapshotCommitForTests = () =>
                    {
                        if (!replace) return;
                        var temporary = Path.Combine(projectDir, "editor.tmp");
                        File.WriteAllText(temporary, sentinel);
                        File.Move(temporary, widget, overwrite: true);
                    }
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var old = await File.ReadAllTextAsync(widget);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var held = fx.WorkspaceEdit.Preview(new WorkspaceEditDraft(WorkspaceEditKind.RenamePreview,
                [new WorkspaceEditDocument(widget, old, old + "//tool")], []), epoch);
            replace = true;
            var applied = fx.WorkspaceEdit.Apply(held.Value!.PreviewId, WorkspaceEditKind.RenamePreview);
            Assert.Equal(PolicyErrorCodes.WorkspaceEditRollbackIncomplete, applied.Error?.Error);
            Assert.Equal(new[] { widget }, applied.Error!.AffectedPaths);
            Assert.Equal(sentinel, await File.ReadAllTextAsync(widget));
            Assert.Equal(epoch + 1, fx.WorkspaceHost.CurrentEpoch);
            Assert.Equal("failed", fx.WorkspaceHost.GetStatus().Phase);
            Assert.False(fx.WorkspaceHost.TryGetReadySession(out _));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task apply_keeps_old_session_visible_until_snapshot_publication()
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var pause = false;
        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    FileWatcher = new ManualWorkspaceFileWatcher(),
                    Debounce = TimeSpan.Zero,
                    BeforeFSharpSnapshotCommitForTests = () =>
                    {
                        if (!pause) return;
                        entered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
                    }
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var widget = Path.Combine(projectDir, "Widget.cs");
            var old = await File.ReadAllTextAsync(widget);
            var updated = old + "//tool";
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var held = fx.WorkspaceEdit.Preview(new WorkspaceEditDraft(WorkspaceEditKind.RenamePreview,
                [new WorkspaceEditDocument(widget, old, updated)], []), epoch);
            pause = true;
            var apply = Task.Run(() => fx.WorkspaceEdit.Apply(held.Value!.PreviewId, WorkspaceEditKind.RenamePreview));
            try
            {
                Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
                Assert.Equal(updated, await File.ReadAllTextAsync(widget));
                Assert.True(fx.WorkspaceHost.TryGetReadySession(out var session));
                using (session!)
                {
                    Assert.Equal(epoch, session!.Epoch);
                    var id = session.Solution.GetDocumentIdsWithFilePath(widget).Single();
                    Assert.Equal(old, (await session.Solution.GetDocument(id)!.GetTextAsync()).ToString());
                }
            }
            finally
            {
                release.Set();
            }
            var result = await apply.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(result.Failed, result.Error?.Message);
            Assert.Equal(epoch + 1, result.Value!.Epoch);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var fresh));
            using (fresh!)
            {
                Assert.Equal(epoch + 1, fresh!.Epoch);
                var id = fresh.Solution.GetDocumentIdsWithFilePath(widget).Single();
                Assert.Equal(updated, (await fresh.Solution.GetDocument(id)!.GetTextAsync()).ToString());
            }
        }
        finally
        {
            release.Set();
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task reopen_during_old_apply_preserves_new_workspace(bool incompleteRollback)
    {
        var root = CreateTempDir();
        var oldDir = Path.Combine(root, "old");
        var newDir = Path.Combine(root, "new");
        var oldSolution = Path.Combine(root, "Old.slnx");
        var newSolution = Path.Combine(root, "New.slnx");
        await File.WriteAllTextAsync(oldSolution, "<Solution></Solution>");
        await File.WriteAllTextAsync(newSolution, "<Solution></Solution>");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var loadCount = 0;
        var writeCount = 0;
        var commitCount = 0;
        var enabled = 0;
        try
        {
            var loader = new FakeSolutionLoader(TimeSpan.Zero, () =>
                FakeSolutionLoader.CreateRenameLoadedOnDisk(Interlocked.Increment(ref loadCount) == 1 ? oldDir : newDir));
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), loader,
                new WorkspaceHostOptions
                {
                    FileWatcher = new ManualWorkspaceFileWatcher(),
                    Debounce = TimeSpan.Zero,
                    BeforeApplyFinalPathGate = () =>
                    {
                        if (incompleteRollback && Interlocked.Increment(ref writeCount) == 2)
                            throw new IOException("controlled write failure");
                    },
                    BeforeRollbackWrite = () =>
                    {
                        if (!incompleteRollback) return;
                        entered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
                        throw new IOException("controlled rollback failure");
                    },
                    BeforeFSharpSnapshotCommitForTests = () =>
                    {
                        if (incompleteRollback || Volatile.Read(ref enabled) == 0
                            || Interlocked.Increment(ref commitCount) != 1) return;
                        entered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
                    }
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, oldSolution);
            var widget = Path.Combine(oldDir, "Widget.cs");
            var caller = Path.Combine(oldDir, "Caller.cs");
            var oldWidget = await File.ReadAllTextAsync(widget);
            var oldCaller = await File.ReadAllTextAsync(caller);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var docs = incompleteRollback
                ? new[] { new WorkspaceEditDocument(widget, oldWidget, oldWidget + "//tool"), new WorkspaceEditDocument(caller, oldCaller, oldCaller + "//tool") }
                : [new WorkspaceEditDocument(widget, oldWidget, oldWidget + "//tool")];
            var held = fx.WorkspaceEdit.Preview(new WorkspaceEditDraft(WorkspaceEditKind.RenamePreview, docs, []), epoch);
            Assert.False(held.Failed, held.Error?.Message);
            Volatile.Write(ref enabled, 1);
            var apply = Task.Run(() => fx.WorkspaceEdit.Apply(held.Value!.PreviewId, WorkspaceEditKind.RenamePreview));
            try
            {
                Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
                await WorkspaceReady.OpenUntilReadyAsync(fx, newSolution);
                Assert.Equal(epoch + 1, fx.WorkspaceHost.CurrentEpoch);
            }
            finally
            {
                release.Set();
            }
            var result = await apply.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(incompleteRollback ? PolicyErrorCodes.WorkspaceEditRollbackIncomplete : PolicyErrorCodes.PreviewEpochMismatch,
                result.Error?.Error);
            if (incompleteRollback)
            {
                Assert.Equal(new[] { widget }, result.Error!.AffectedPaths);
            }
            Assert.Equal(incompleteRollback ? oldWidget + "//tool" : oldWidget, await File.ReadAllTextAsync(widget));
            Assert.Equal(oldCaller, await File.ReadAllTextAsync(caller));
            Assert.Equal(epoch + 1, fx.WorkspaceHost.CurrentEpoch);
            Assert.Equal("ready", fx.WorkspaceHost.GetStatus().Phase);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var session));
            using (session!)
            {
                Assert.Equal(epoch + 1, session!.Epoch);
                Assert.Equal(Path.Combine(newDir, "RenameApp.csproj"), Assert.Single(session.Solution.Projects).FilePath);
            }
        }
        finally
        {
            release.Set();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task same_text_bom_change_after_preflight_is_a_byte_conflict()
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var widget = Path.Combine(projectDir, "Widget.cs");
        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    FileWatcher = new ManualWorkspaceFileWatcher(),
                    Debounce = TimeSpan.Zero,
                    BeforeApplyFinalPathGate = () => File.WriteAllText(widget, File.ReadAllText(widget), new UTF8Encoding(true))
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var text = await File.ReadAllTextAsync(widget);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var held = fx.WorkspaceEdit.Preview(new WorkspaceEditDraft(WorkspaceEditKind.RenamePreview,
                [new WorkspaceEditDocument(widget, text, text + "//tool")], []), epoch);
            var applied = fx.WorkspaceEdit.Apply(held.Value!.PreviewId, WorkspaceEditKind.RenamePreview);
            Assert.Equal(PolicyErrorCodes.PreviewTextMismatch, applied.Error?.Error);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, (await File.ReadAllBytesAsync(widget))[..3]);
            Assert.Equal(text, await File.ReadAllTextAsync(widget));
            Assert.Equal(epoch, fx.WorkspaceHost.CurrentEpoch);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task apply_preserves_utf16_byte_order_and_preamble(bool bigEndian)
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir),
                new WorkspaceHostOptions { FileWatcher = new ManualWorkspaceFileWatcher(), Debounce = TimeSpan.Zero });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var widget = Path.Combine(projectDir, "Widget.cs");
            var old = await File.ReadAllTextAsync(widget);
            var updated = old + "// 中文";
            var encoding = new UnicodeEncoding(bigEndian, byteOrderMark: true, throwOnInvalidBytes: true);
            await File.WriteAllTextAsync(widget, old, encoding);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var held = fx.WorkspaceEdit.Preview(new WorkspaceEditDraft(WorkspaceEditKind.RenamePreview,
                [new WorkspaceEditDocument(widget, old, updated)], []), epoch);
            var applied = fx.WorkspaceEdit.Apply(held.Value!.PreviewId, WorkspaceEditKind.RenamePreview);
            Assert.False(applied.Failed, applied.Error?.Message);
            Assert.Equal(epoch + 1, applied.Value!.Epoch);
            Assert.Equal(encoding.GetPreamble().Concat(encoding.GetBytes(updated)), await File.ReadAllBytesAsync(widget));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task cancelled_apply_waiting_for_writer_keeps_preview_for_retry()
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        using var driftEntered = new ManualResetEventSlim();
        using var applyEntered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    FileWatcher = new ManualWorkspaceFileWatcher(),
                    Debounce = TimeSpan.Zero,
                    BeforeDriftRepairForTests = () =>
                    {
                        driftEntered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
                    },
                    BeforeWriteLockForTests = () => applyEntered.Set()
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var widget = Path.Combine(projectDir, "Widget.cs");
            var old = await File.ReadAllTextAsync(widget);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var held = fx.WorkspaceEdit.Preview(new WorkspaceEditDraft(WorkspaceEditKind.RenamePreview,
                [new WorkspaceEditDocument(widget, old, old + "//tool")], []), epoch);
            var drift = Task.Run(() => fx.WorkspaceHost.CheckDrift());
            try
            {
                Assert.True(driftEntered.Wait(TimeSpan.FromSeconds(10)));
                using var cts = new CancellationTokenSource();
                var apply = Task.Run(() => fx.WorkspaceEdit.Apply(held.Value!.PreviewId, WorkspaceEditKind.RenamePreview, cts.Token));
                Assert.True(applyEntered.Wait(TimeSpan.FromSeconds(10)));
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await apply.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.False(drift.IsCompleted);
                Assert.Equal(old, await File.ReadAllTextAsync(widget));
            }
            finally
            {
                release.Set();
                await drift.WaitAsync(TimeSpan.FromSeconds(10));
            }
            var retry = fx.WorkspaceEdit.Apply(held.Value!.PreviewId, WorkspaceEditKind.RenamePreview);
            Assert.False(retry.Failed, retry.Error?.Message);
            Assert.Equal(epoch + 1, retry.Value!.Epoch);
            Assert.Equal(old + "//tool", await File.ReadAllTextAsync(widget));
        }
        finally
        {
            release.Set();
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task apply_cancellation_is_honored_only_before_first_mutation(bool afterFirstWrite)
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var enabled = true;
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
                        if (enabled && ++calls == (afterFirstWrite ? 2 : 1)) cts.Cancel();
                    }
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var widget = Path.Combine(projectDir, "Widget.cs");
            var caller = Path.Combine(projectDir, "Caller.cs");
            var oldWidget = await File.ReadAllTextAsync(widget);
            var oldCaller = await File.ReadAllTextAsync(caller);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var held = fx.WorkspaceEdit.Preview(new WorkspaceEditDraft(WorkspaceEditKind.RenamePreview,
                [new WorkspaceEditDocument(widget, oldWidget, oldWidget + "//tool"),
                 new WorkspaceEditDocument(caller, oldCaller, oldCaller + "//tool")], []), epoch);
            if (!afterFirstWrite)
            {
                Assert.ThrowsAny<OperationCanceledException>(() =>
                    fx.WorkspaceEdit.Apply(held.Value!.PreviewId, WorkspaceEditKind.RenamePreview, cts.Token));
                Assert.Equal(epoch, fx.WorkspaceHost.CurrentEpoch);
                Assert.Equal(oldWidget, await File.ReadAllTextAsync(widget));
                Assert.Equal(oldCaller, await File.ReadAllTextAsync(caller));
                enabled = false;
                var retry = fx.WorkspaceEdit.Apply(held.Value!.PreviewId, WorkspaceEditKind.RenamePreview);
                Assert.False(retry.Failed, retry.Error?.Message);
            }
            else
            {
                var applied = fx.WorkspaceEdit.Apply(held.Value!.PreviewId, WorkspaceEditKind.RenamePreview, cts.Token);
                Assert.False(applied.Failed, applied.Error?.Message);
            }
            Assert.True(cts.IsCancellationRequested);
            Assert.Equal(epoch + 1, fx.WorkspaceHost.CurrentEpoch);
            Assert.Equal(oldWidget + "//tool", await File.ReadAllTextAsync(widget));
            Assert.Equal(oldCaller + "//tool", await File.ReadAllTextAsync(caller));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task editor_save_after_preflight_is_preserved_and_published(bool secondFile)
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var gateCalls = 0;
        var conflict = Path.Combine(projectDir, secondFile ? "Caller.cs" : "Widget.cs");
        const string sentinel = "// external editor sentinel\n";
        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    Debounce = TimeSpan.Zero,
                    FileWatcher = new ManualWorkspaceFileWatcher(),
                    BeforeApplyFinalPathGate = () =>
                    {
                        if (Interlocked.Increment(ref gateCalls) == (secondFile ? 2 : 1))
                        {
                            File.WriteAllText(conflict, sentinel);
                        }
                    }
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var widget = Path.Combine(projectDir, "Widget.cs");
            var caller = Path.Combine(projectDir, "Caller.cs");
            var oldWidget = await File.ReadAllTextAsync(widget);
            var oldCaller = await File.ReadAllTextAsync(caller);
            var docs = secondFile
                ? new[] { new WorkspaceEditDocument(widget, oldWidget, oldWidget + "//tool"), new WorkspaceEditDocument(caller, oldCaller, oldCaller + "//tool") }
                : [new WorkspaceEditDocument(widget, oldWidget, oldWidget + "//tool")];
            var preview = fx.WorkspaceEdit.Preview(new WorkspaceEditDraft(WorkspaceEditKind.RenamePreview, docs, []), fx.WorkspaceHost.CurrentEpoch);
            Assert.False(preview.Failed, preview.Error?.Message);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var applied = fx.WorkspaceEdit.Apply(preview.Value!.PreviewId, WorkspaceEditKind.RenamePreview);
            Assert.Equal(PolicyErrorCodes.PreviewTextMismatch, applied.Error?.Error);
            Assert.Equal(sentinel, await File.ReadAllTextAsync(conflict));
            if (secondFile)
            {
                Assert.Equal(oldWidget, await File.ReadAllTextAsync(widget));
            }
            Assert.Equal(epoch + 1, fx.WorkspaceHost.CurrentEpoch);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var session));
            using (session!)
            {
                var id = session!.Solution.GetDocumentIdsWithFilePath(conflict).Single();
                Assert.Equal(sentinel, (await session.Solution.GetDocument(id)!.GetTextAsync()).ToString());
                Assert.Equal(epoch + 1, session.Epoch);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void preview_refuses_outside_root_without_storing()
    {
        var root = CreateTempDir();
        var outside = Path.Combine(Path.GetTempPath(), "dotnet-mcp-we-out-" + Guid.NewGuid().ToString("N") + ".cs");
        var writer = new FakeWorkspaceEditWriter();
        var edits = new WorkspaceEdit(writer, TrustedRoots.Create([root]), TimeProvider.System, TimeSpan.FromMinutes(5));

        try
        {
            var outcome = edits.Preview(new WorkspaceEditDraft(
                WorkspaceEditKind.RenamePreview,
                [new WorkspaceEditDocument(outside, "secret-source", "leaked")],
                []), writer.CurrentEpoch);

            Assert.True(outcome.Failed, outcome.Error?.Error);
            Assert.Equal(PolicyErrorCodes.PreviewPathOutsideTrustedRoots, outcome.Error!.Error);
            Assert.DoesNotContain("secret-source", outcome.Error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("leaked", outcome.Error.SuggestedAction, StringComparison.Ordinal);
            Assert.Empty(writer.Writes);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void apply_rejects_cross_kind_without_writing()
    {
        var root = CreateTempDir();
        var path = Path.Combine(root, "Widget.cs");
        var writer = new FakeWorkspaceEditWriter { CurrentEpoch = 3 };
        writer.Existing.Add(path);
        var edits = new WorkspaceEdit(writer, TrustedRoots.Create([root]), TimeProvider.System, TimeSpan.FromMinutes(5));

        try
        {
            var held = edits.Preview(new WorkspaceEditDraft(
                WorkspaceEditKind.RenamePreview,
                [new WorkspaceEditDocument(path, "old", "new")],
                ["csharp:old"]), writer.CurrentEpoch);
            Assert.False(held.Failed, held.Error?.Message);

            var crossed = edits.Apply(held.Value!.PreviewId, WorkspaceEditKind.FixPreview);
            Assert.True(crossed.Failed);
            Assert.Equal(PolicyErrorCodes.PreviewKindMismatch, crossed.Error!.Error);
            Assert.DoesNotContain("old", crossed.Error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("new", crossed.Error.SuggestedAction, StringComparison.Ordinal);
            Assert.Empty(writer.Writes);

            var applied = edits.Apply(held.Value.PreviewId, WorkspaceEditKind.RenamePreview);
            Assert.False(applied.Failed, applied.Error?.Message);
            Assert.Equal(4, applied.Value!.Epoch);
            Assert.Single(writer.Writes);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void apply_expired_is_distinct_from_unknown_id()
    {
        var root = CreateTempDir();
        var path = Path.Combine(root, "Widget.cs");
        var writer = new FakeWorkspaceEditWriter();
        writer.Existing.Add(path);
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-08-20T00:00:00Z"));
        var edits = new WorkspaceEdit(writer, TrustedRoots.Create([root]), clock, TimeSpan.FromMinutes(5));

        try
        {
            var held = edits.Preview(new WorkspaceEditDraft(
                WorkspaceEditKind.FixPreview,
                [new WorkspaceEditDocument(path, "old", "new")],
                []), writer.CurrentEpoch);
            Assert.False(held.Failed, held.Error?.Message);

            var unknown = edits.Apply("deadbeefdeadbeef", WorkspaceEditKind.FixPreview);
            Assert.Equal(PolicyErrorCodes.PreviewNotFound, unknown.Error!.Error);

            clock.Advance(TimeSpan.FromMinutes(6));
            var expired = edits.Apply(held.Value!.PreviewId, WorkspaceEditKind.FixPreview);
            Assert.Equal(PolicyErrorCodes.PreviewExpired, expired.Error!.Error);
            Assert.Empty(writer.Writes);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void generation_change_makes_preview_not_found()
    {
        var root = CreateTempDir();
        var path = Path.Combine(root, "Widget.cs");
        var writer = new FakeWorkspaceEditWriter();
        writer.Existing.Add(path);
        var edits = new WorkspaceEdit(
            writer,
            TrustedRoots.Create([root]),
            TimeProvider.System,
            TimeSpan.FromMinutes(5));

        try
        {
            var held = edits.Preview(new WorkspaceEditDraft(
                WorkspaceEditKind.RefactoringPreview,
                [new WorkspaceEditDocument(path, "old", "new")],
                []), writer.CurrentEpoch);
            Assert.False(held.Failed, held.Error?.Message);
            writer.Generation++;

            var missing = edits.Apply(held.Value!.PreviewId, WorkspaceEditKind.RefactoringPreview);
            Assert.Equal(PolicyErrorCodes.PreviewNotFound, missing.Error!.Error);
            Assert.Empty(writer.Writes);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void apply_old_text_mismatch_writes_nothing()
    {
        var root = CreateTempDir();
        var path = Path.Combine(root, "Widget.cs");
        var writer = new FakeWorkspaceEditWriter { CurrentEpoch = 3 };
        writer.Existing.Add(path);
        writer.Texts[path] = "old";
        var edits = new WorkspaceEdit(writer, TrustedRoots.Create([root]), TimeProvider.System, TimeSpan.FromMinutes(5));

        try
        {
            var held = edits.Preview(new WorkspaceEditDraft(
                WorkspaceEditKind.RenamePreview,
                [new WorkspaceEditDocument(path, "old", "new")],
                []), writer.CurrentEpoch);
            Assert.False(held.Failed, held.Error?.Message);
            writer.Texts[path] = "mutated";

            var applied = edits.Apply(held.Value!.PreviewId, WorkspaceEditKind.RenamePreview);
            Assert.True(applied.Failed);
            Assert.Equal(PolicyErrorCodes.PreviewTextMismatch, applied.Error!.Error);
            Assert.DoesNotContain("old", applied.Error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("mutated", applied.Error.SuggestedAction, StringComparison.Ordinal);
            Assert.Empty(writer.Writes);
            Assert.Equal(3, writer.CurrentEpoch);
            Assert.Equal("mutated", writer.Texts[path]);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void apply_not_ready_writes_nothing()
    {
        var root = CreateTempDir();
        var path = Path.Combine(root, "Widget.cs");
        var writer = new FakeWorkspaceEditWriter { CurrentEpoch = 2 };
        writer.Existing.Add(path);
        writer.FailWith = new PolicyErrorDto
        {
            Error = PolicyErrorCodes.WorkspaceNotReady,
            Message = "Workspace is not ready; apply did not write.",
            SuggestedAction = "unused"
        };
        var edits = new WorkspaceEdit(writer, TrustedRoots.Create([root]), TimeProvider.System, TimeSpan.FromMinutes(5));

        try
        {
            var held = edits.Preview(new WorkspaceEditDraft(
                WorkspaceEditKind.FixPreview,
                [new WorkspaceEditDocument(path, "old", "new")],
                []), writer.CurrentEpoch);
            Assert.False(held.Failed, held.Error?.Message);

            var applied = edits.Apply(held.Value!.PreviewId, WorkspaceEditKind.FixPreview);
            Assert.True(applied.Failed);
            Assert.Equal(PolicyErrorCodes.WorkspaceNotReady, applied.Error!.Error);
            Assert.Equal(
                "Call workspace_status until ready, then preview and apply again.",
                applied.Error.SuggestedAction);
            Assert.Empty(writer.Writes);
            Assert.Equal(2, writer.CurrentEpoch);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task apply_same_preview_id_is_single_flight()
    {
        var root = CreateTempDir();
        var path = Path.Combine(root, "Widget.cs");
        var writer = new FakeWorkspaceEditWriter
        {
            CurrentEpoch = 1,
            WriteDelay = TimeSpan.FromMilliseconds(40)
        };
        writer.Existing.Add(path);
        writer.Texts[path] = "old";
        var edits = new WorkspaceEdit(writer, TrustedRoots.Create([root]), TimeProvider.System, TimeSpan.FromMinutes(5));

        try
        {
            var held = edits.Preview(new WorkspaceEditDraft(
                WorkspaceEditKind.RefactoringPreview,
                [new WorkspaceEditDocument(path, "old", "new")],
                []), writer.CurrentEpoch);
            Assert.False(held.Failed, held.Error?.Message);
            var previewId = held.Value!.PreviewId;

            var first = Task.Run(() => edits.Apply(previewId, WorkspaceEditKind.RefactoringPreview));
            var second = Task.Run(() => edits.Apply(previewId, WorkspaceEditKind.RefactoringPreview));
            var outcomes = await Task.WhenAll(first, second);
            var successes = outcomes.Count(static o => !o.Failed);
            Assert.Equal(1, successes);
            Assert.Single(writer.Writes);
            Assert.Equal(1, writer.WriteCalls);
            Assert.Equal(2, outcomes.Single(static o => !o.Failed).Value!.Epoch);
            Assert.Equal(
                PolicyErrorCodes.PreviewNotFound,
                outcomes.Single(static o => o.Failed).Error!.Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task write_declared_paths_not_ready_leaves_disk_and_epoch()
    {
        var root = CreateTempDir();
        var path = Path.Combine(root, "Widget.cs");
        await File.WriteAllTextAsync(path, "old");
        await using var host = new WorkspaceHost(
            FakeSolutionLoader.ImmediateWithRenameOnDisk(Path.Combine(root, "lib")),
            WorkspaceHostOptions.Default,
            TrustedRoots.Create([root]));

        try
        {
            var epoch = host.CurrentEpoch;
            var outcome = host.WriteDeclaredPaths(
                [new WorkspaceEditDocument(path, "old", "new")], epoch);
            Assert.True(outcome.Failed);
            Assert.Equal(PolicyErrorCodes.WorkspaceNotReady, outcome.Error!.Error);
            Assert.Equal("old", await File.ReadAllTextAsync(path));
            Assert.Equal(epoch, host.CurrentEpoch);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task concurrent_write_declared_paths_do_not_rollback_the_winner()
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var path = Path.Combine(projectDir, "Widget.cs");
            var old = await File.ReadAllTextAsync(path);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var first = Task.Run(() => fx.WorkspaceHost.WriteDeclaredPaths(
                [new WorkspaceEditDocument(path, old, old + "//A")], epoch));
            var second = Task.Run(() => fx.WorkspaceHost.WriteDeclaredPaths(
                [new WorkspaceEditDocument(path, old, old + "//B")], epoch));
            var outcomes = await Task.WhenAll(first, second);
            var successes = outcomes.Where(static o => !o.Failed).ToArray();
            Assert.Single(successes);
            var disk = await File.ReadAllTextAsync(path);
            Assert.True(
                disk.Contains("//A", StringComparison.Ordinal) ||
                disk.Contains("//B", StringComparison.Ordinal),
                disk);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task check_drift_cannot_rollback_in_flight_apply_new_text()
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        using var driftEntered = new ManualResetEventSlim();
        using var applyEntered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    FileWatcher = new ManualWorkspaceFileWatcher(),
                    BeforeDriftRepairForTests = () =>
                    {
                        driftEntered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
                    },
                    BeforeWriteLockForTests = () => applyEntered.Set()
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var path = Path.Combine(projectDir, "Widget.cs");
            var old = await File.ReadAllTextAsync(path);
            var applied = old + "//NEW";
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var driftTask = Task.Run(() => fx.WorkspaceHost.CheckDrift());
            Task<WorkspaceEditOutcome<long>>? applyTask = null;
            try
            {
                Assert.True(driftEntered.Wait(TimeSpan.FromSeconds(10)));
                applyTask = Task.Run(() => fx.WorkspaceHost.WriteDeclaredPaths(
                    [new WorkspaceEditDocument(path, old, applied)], epoch));
                Assert.True(applyEntered.Wait(TimeSpan.FromSeconds(10)));
                Assert.False(applyTask.IsCompleted);
            }
            finally
            {
                release.Set();
            }
            var drift = await driftTask.WaitAsync(TimeSpan.FromSeconds(10));
            var apply = await applyTask!.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(apply.Failed, apply.Error?.Message);
            var disk = (await File.ReadAllTextAsync(path)).Replace("\r\n", "\n");
            Assert.Contains("//NEW", disk, StringComparison.Ordinal);
            Assert.Equal(epoch, drift.Epoch);
            Assert.Equal(epoch + 1, apply.Value);
            Assert.Equal(epoch + 1, fx.WorkspaceHost.CurrentEpoch);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var session));
            using (session!)
            {
                var id = session!.Solution.GetDocumentIdsWithFilePath(path).Single();
                Assert.Equal(applied, (await session.Solution.GetDocument(id)!.GetTextAsync()).ToString());
                Assert.Equal(epoch + 1, session.Epoch);
            }
        }
        finally
        {
            release.Set();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task repaired_drift_rejects_waiting_stale_apply_and_fresh_preview_preserves_both_files()
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        using var driftEntered = new ManualResetEventSlim();
        using var applyEntered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    FileWatcher = new ManualWorkspaceFileWatcher(),
                    BeforeDriftRepairForTests = () =>
                    {
                        driftEntered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
                    },
                    BeforeWriteLockForTests = () => applyEntered.Set()
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var held));
            using var oldSession = held!;
            var widget = Path.Combine(projectDir, "Widget.cs");
            var caller = Path.Combine(projectDir, "Caller.cs");
            var widgetId = oldSession.Solution.GetDocumentIdsWithFilePath(widget).Single();
            var callerId = oldSession.Solution.GetDocumentIdsWithFilePath(caller).Single();
            static async Task<string> TextOf(IWorkspaceSession session, DocumentId id) =>
                (await session.Solution.GetDocument(id)!.GetTextAsync()).ToString();
            var oldWidget = await TextOf(oldSession, widgetId);
            var oldCaller = await TextOf(oldSession, callerId);
            Assert.Equal(oldWidget, await File.ReadAllTextAsync(widget));
            Assert.Equal(oldCaller, await File.ReadAllTextAsync(caller));
            var epoch = oldSession.Epoch;
            var newWidget = oldWidget + "\n// applied widget\n";
            var sentinel = oldCaller + "\n// external caller sentinel\n";
            var sentinelBytes = Encoding.UTF8.GetBytes(sentinel);
            var draft = new WorkspaceEditDraft(WorkspaceEditKind.RenamePreview,
                [new WorkspaceEditDocument(widget, oldWidget, newWidget)], []);
            var oldPreview = fx.WorkspaceEdit.Preview(draft, epoch);
            Assert.False(oldPreview.Failed, oldPreview.Error?.Message);
            await File.WriteAllBytesAsync(caller, sentinelBytes);

            var driftTask = Task.Run(() => fx.WorkspaceHost.CheckDrift());
            Task<WorkspaceEditOutcome<WorkspaceEditApplied>>? applyTask = null;
            try
            {
                Assert.True(driftEntered.Wait(TimeSpan.FromSeconds(10)));
                applyTask = Task.Run(() => fx.WorkspaceEdit.Apply(
                    oldPreview.Value!.PreviewId, WorkspaceEditKind.RenamePreview));
                Assert.True(applyEntered.Wait(TimeSpan.FromSeconds(10)));
                Assert.False(applyTask.IsCompleted);
            }
            finally
            {
                release.Set();
            }
            var drift = await driftTask.WaitAsync(TimeSpan.FromSeconds(10));
            var stale = await applyTask!.WaitAsync(TimeSpan.FromSeconds(10));
            var repaired = Assert.Single(drift.Drifted, d => PathPolicy.Comparer.Equals(d.Path, caller));
            Assert.Equal("ContentMismatchRepaired", repaired.Kind);
            Assert.True(repaired.Repaired);
            Assert.Equal(epoch + 1, drift.Epoch);
            Assert.Equal(PolicyErrorCodes.PreviewEpochMismatch, stale.Error?.Error);
            Assert.Equal(epoch + 1, fx.WorkspaceHost.CurrentEpoch);
            Assert.Equal(oldWidget, await File.ReadAllTextAsync(widget));
            Assert.Equal(sentinelBytes, await File.ReadAllBytesAsync(caller));
            Assert.Equal(sentinel, await File.ReadAllTextAsync(caller));

            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var repairedSession));
            using (repairedSession!)
            {
                Assert.Equal(epoch + 1, repairedSession!.Epoch);
                var repairedWidget = await TextOf(repairedSession, widgetId);
                Assert.Equal(oldWidget, repairedWidget);
                Assert.Equal(sentinel, await TextOf(repairedSession, callerId));
                var freshDraft = new WorkspaceEditDraft(WorkspaceEditKind.RenamePreview,
                    [new WorkspaceEditDocument(widget, repairedWidget, repairedWidget + "\n// applied widget\n")], []);
                var freshPreview = fx.WorkspaceEdit.Preview(freshDraft, repairedSession.Epoch);
                Assert.False(freshPreview.Failed, freshPreview.Error?.Message);
                var applied = fx.WorkspaceEdit.Apply(freshPreview.Value!.PreviewId, WorkspaceEditKind.RenamePreview);
                Assert.False(applied.Failed, applied.Error?.Message);
                Assert.Equal(epoch + 2, applied.Value!.Epoch);
            }

            Assert.Equal(epoch + 2, fx.WorkspaceHost.CurrentEpoch);
            Assert.Equal(newWidget, await File.ReadAllTextAsync(widget));
            Assert.Equal(sentinelBytes, await File.ReadAllBytesAsync(caller));
            Assert.Equal(sentinel, await File.ReadAllTextAsync(caller));
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var finalSession));
            using (finalSession!)
            {
                Assert.Equal(epoch + 2, finalSession!.Epoch);
                Assert.Equal(newWidget, await TextOf(finalSession, widgetId));
                Assert.Equal(sentinel, await TextOf(finalSession, callerId));
            }
            Assert.Equal(epoch, oldSession.Epoch);
            Assert.Equal(oldWidget, await TextOf(oldSession, widgetId));
            Assert.Equal(oldCaller, await TextOf(oldSession, callerId));
        }
        finally
        {
            release.Set();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task apply_missing_workspace_document_writes_nothing()
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var orphan = Path.Combine(root, "Orphan.cs");
        await File.WriteAllTextAsync(orphan, "old-orphan");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var held = fx.WorkspaceEdit.Preview(new WorkspaceEditDraft(
                WorkspaceEditKind.RenamePreview,
                [new WorkspaceEditDocument(orphan, "old-orphan", "new-orphan")],
                []), epoch);
            Assert.False(held.Failed, held.Error?.Message);

            var applied = fx.WorkspaceEdit.Apply(held.Value!.PreviewId, WorkspaceEditKind.RenamePreview);
            Assert.True(applied.Failed);
            Assert.Equal(PolicyErrorCodes.PreviewTargetMissing, applied.Error!.Error);
            Assert.Equal("old-orphan", await File.ReadAllTextAsync(orphan));
            Assert.Equal(epoch, fx.WorkspaceHost.CurrentEpoch);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task write_declared_paths_success_backfills_and_advances_epoch_once()
    {
        var root = CreateTempDir();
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
            var oldText = await File.ReadAllTextAsync(widget);
            var newText = oldText.Replace("Ping", "Pong", StringComparison.Ordinal);
            var epoch = fx.WorkspaceHost.CurrentEpoch;

            var outcome = fx.WorkspaceHost.WriteDeclaredPaths(
                [new WorkspaceEditDocument(widget, oldText, newText)], epoch);
            Assert.False(outcome.Failed, outcome.Error?.Message);
            Assert.Equal(epoch + 1, outcome.Value);
            Assert.Equal(epoch + 1, fx.WorkspaceHost.CurrentEpoch);
            Assert.Equal(newText, await File.ReadAllTextAsync(widget));
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var session));
            using (session!)
            {
                var documentId = session!.Solution.GetDocumentIdsWithFilePath(widget).Single();
                var snapshot = (await session.Solution.GetDocument(documentId)!.GetTextAsync()).ToString();
                Assert.Equal(newText, snapshot);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task mcp_cross_kind_apply_is_preview_kind_mismatch()
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir));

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
            Assert.True(preview.IsError is not true, InProcessMcpFixture.TextOf(preview));
            var previewId = InProcessMcpFixture.Deserialize<SymbolPreviewRenameResultDto>(preview).PreviewId;

            var crossed = await fx.Client.CallToolAsync(
                "diagnostics_apply_fix",
                new Dictionary<string, object?> { ["previewId"] = previewId });
            Assert.True(crossed.IsError is true);
            Assert.Equal(
                PolicyErrorCodes.PreviewKindMismatch,
                InProcessMcpFixture.Deserialize<PolicyErrorDto>(crossed).Error);

            var stillRename = await fx.Client.CallToolAsync(
                "symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = previewId });
            Assert.True(stillRename.IsError is not true, InProcessMcpFixture.TextOf(stillRename));
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task mid_apply_io_failure_rolls_first_file_back_including_bom_and_preview_retries()
    {
        var root = CreateTempDir();
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithRenameOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    Debounce = TimeSpan.Zero,
                    FileWatcher = new ManualWorkspaceFileWatcher()
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var widget = Path.Combine(projectDir, "Widget.cs");
            var caller = Path.Combine(projectDir, "Caller.cs");
            var widgetText = await File.ReadAllTextAsync(widget);
            var callerText = await File.ReadAllTextAsync(caller);
            await File.WriteAllTextAsync(widget, widgetText, encoding);
            await File.WriteAllTextAsync(caller, callerText, encoding);
            var widgetBytes = await File.ReadAllBytesAsync(widget);
            var callerBytes = await File.ReadAllBytesAsync(caller);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, widgetBytes[..3]);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, callerBytes[..3]);

            var edits = new WorkspaceEdit(
                fx.WorkspaceHost,
                TrustedRoots.Create([root]),
                TimeProvider.System,
                TimeSpan.FromMinutes(5));
            var preview = edits.Preview(new WorkspaceEditDraft(
                WorkspaceEditKind.RefactoringPreview,
                [
                    new WorkspaceEditDocument(widget, widgetText, widgetText + "//A"),
                    new WorkspaceEditDocument(caller, callerText, callerText + "//B")
                ],
                []), fx.WorkspaceHost.CurrentEpoch);
            Assert.False(preview.Failed, preview.Error?.Message);
            var previewId = preview.Value!.PreviewId;

            File.SetAttributes(caller, File.GetAttributes(caller) | FileAttributes.ReadOnly);
            try
            {
                var failed = edits.Apply(previewId, WorkspaceEditKind.RefactoringPreview);
                Assert.True(failed.Failed);
                Assert.Equal(PolicyErrorCodes.RefactoringApplyFailed, failed.Error!.Error);
                Assert.Equal(widgetBytes, await File.ReadAllBytesAsync(widget));
                Assert.Equal(callerBytes, await File.ReadAllBytesAsync(caller));
            }
            finally
            {
                File.SetAttributes(caller, File.GetAttributes(caller) & ~FileAttributes.ReadOnly);
            }

            var retried = edits.Apply(previewId, WorkspaceEditKind.RefactoringPreview);
            Assert.False(retried.Failed, retried.Error?.Message);
            var widgetAfter = await File.ReadAllBytesAsync(widget);
            var callerAfter = await File.ReadAllBytesAsync(caller);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, widgetAfter[..3]);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, callerAfter[..3]);
            Assert.Contains("//A", encoding.GetString(widgetAfter), StringComparison.Ordinal);
            Assert.Contains("//B", encoding.GetString(callerAfter), StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dotnet-mcp-we-" + Guid.NewGuid().ToString("N"));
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

    private sealed class FakeWorkspaceEditWriter : IWorkspaceEditWriter
    {
        public long CurrentEpoch { get; set; }

        public long Generation { get; set; }

        public HashSet<string> Existing { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> Texts { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<IReadOnlyList<WorkspaceEditDocument>> Writes { get; } = [];

        public PolicyErrorDto? FailWith { get; set; }

        public TimeSpan WriteDelay { get; set; }

        public int WriteCalls { get; private set; }

        public bool PathExists(string path) => Existing.Contains(path);

        public WorkspaceEditOutcome<long> WriteDeclaredPaths(
            IReadOnlyList<WorkspaceEditDocument> documents, long expectedEpoch, CancellationToken cancellationToken = default)
        {
            WriteCalls++;
            if (WriteDelay > TimeSpan.Zero)
            {
                Thread.Sleep(WriteDelay);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (expectedEpoch != CurrentEpoch)
            {
                return new WorkspaceEditOutcome<long>(0, new PolicyErrorDto
                {
                    Error = PolicyErrorCodes.PreviewEpochMismatch,
                    Message = "The preview is bound to a previous workspace Epoch.",
                    SuggestedAction = "Preview again."
                });
            }

            if (FailWith is not null)
            {
                return new WorkspaceEditOutcome<long>(0, FailWith);
            }

            foreach (var document in documents)
            {
                if (Texts.TryGetValue(document.Path, out var current)
                    && !string.Equals(current, document.OldText, StringComparison.Ordinal))
                {
                    return new WorkspaceEditOutcome<long>(
                        0,
                        new PolicyErrorDto
                        {
                            Error = PolicyErrorCodes.PreviewTextMismatch,
                            Message = "A preview document no longer matches OldText; nothing was written.",
                            SuggestedAction = "Call the matching preview tool again on the current snapshot."
                        });
                }
            }

            Writes.Add(documents);
            foreach (var document in documents)
            {
                Texts[document.Path] = document.NewText;
            }

            CurrentEpoch++;
            return new WorkspaceEditOutcome<long>(CurrentEpoch, null);
        }
    }
}
