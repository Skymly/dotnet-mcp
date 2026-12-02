using DotNetMcp.Server;
using Microsoft.CodeAnalysis;

namespace DotNetMcp.Tests;

public class WatcherDriftWriteLockSeamTests
{
    [Fact]
    public async Task cancelling_drift_waiting_for_write_lock_finishes_before_holder_releases()
    {
        var dir = CreateTempDir();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            var project = Path.Combine(dir, "SampleLib.csproj");
            await File.WriteAllTextAsync(project, "<Project />");
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([dir]),
                FakeSolutionLoader.ImmediateWithSymbolsOnDisk(dir),
                new WorkspaceHostOptions
                {
                    FileWatcher = new ManualWorkspaceFileWatcher(),
                    BeforeDriftRepairForTests = () =>
                    {
                        entered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
                    }
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, project);
            var tools = fx.GetRequiredService<WorkspaceTools>();
            var first = Task.Run(() => tools.WorkspaceCheckDrift());
            try
            {
                Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
                using var cts = new CancellationTokenSource();
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var thread = new Thread(() =>
                {
                    try
                    {
                        tools.WorkspaceCheckDrift(cts.Token);
                        completion.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        completion.TrySetException(ex);
                    }
                })
                { IsBackground = true };
                thread.Start();
                Assert.True(SpinWait.SpinUntil(
                    () => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                    TimeSpan.FromSeconds(10)), "Second drift did not block on the write lock.");
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await completion.Task.WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.False(first.IsCompleted);
            }
            finally
            {
                release.Set();
                await first.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        finally
        {
            release.Set();
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task cancelling_drift_before_commit_keeps_epoch_and_session_then_retry_repairs()
    {
        var dir = CreateTempDir();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var pause = 0;
        try
        {
            var project = Path.Combine(dir, "SampleLib.csproj");
            var path = Path.Combine(dir, "Calculator.cs");
            await File.WriteAllTextAsync(project, "<Project />");
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([dir]),
                FakeSolutionLoader.ImmediateWithSymbolsOnDisk(dir),
                new WorkspaceHostOptions
                {
                    FileWatcher = new ManualWorkspaceFileWatcher(),
                    BeforeFSharpSnapshotCommitForTests = () =>
                    {
                        if (Volatile.Read(ref pause) == 0) return;
                        entered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
                    }
                });
            await WorkspaceReady.OpenUntilReadyAsync(fx, project);
            Volatile.Write(ref pause, 1);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var held));
            using var heldSession = held!;
            var id = heldSession.Solution.GetDocumentIdsWithFilePath(path).Single();
            var original = (await heldSession.Solution.GetDocument(id)!.GetTextAsync()).ToString();
            var changed = original.Replace("Mode = 0;", "Mode = 8;", StringComparison.Ordinal);
            Assert.NotEqual(original, changed);
            await File.WriteAllTextAsync(path, changed);
            var tools = fx.GetRequiredService<WorkspaceTools>();
            using var cts = new CancellationTokenSource();
            var scan = Task.Run(() => tools.WorkspaceCheckDrift(cts.Token));
            try
            {
                Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
                cts.Cancel();
            }
            finally
            {
                release.Set();
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await scan.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(heldSession.Epoch, fx.WorkspaceHost.CurrentEpoch);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var current));
            using (current!)
            {
                Assert.Equal(original, (await current!.Solution.GetDocument(id)!.GetTextAsync()).ToString());
            }
            Volatile.Write(ref pause, 0);
            var result = await fx.Client.CallToolAsync("workspace_check_drift", new Dictionary<string, object?>());
            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var drift = InProcessMcpFixture.Deserialize<WorkspaceCheckDriftResultDto>(result);
            Assert.Equal(heldSession.Epoch + 1, drift.Epoch);
            Assert.Contains(drift.Drifted, d => d.Repaired && PathPolicy.Comparer.Equals(d.Path, path));
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var repaired));
            using (repaired!)
            {
                Assert.Equal(changed, (await repaired!.Solution.GetDocument(id)!.GetTextAsync()).ToString());
            }
            Assert.Equal(original, (await heldSession.Solution.GetDocument(id)!.GetTextAsync()).ToString());
        }
        finally
        {
            release.Set();
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task watcher_apply_does_not_lose_to_a_stale_drift_repair()
    {
        var dir = CreateTempDir();
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        try
        {
            var projectPath = Path.Combine(dir, "SampleLib.csproj");
            var path = Path.Combine(dir, "Calculator.cs");
            await using var host = new WorkspaceHost(
                FakeSolutionLoader.ImmediateWithSymbolsOnDisk(dir),
                new WorkspaceHostOptions
                {
                    Debounce = TimeSpan.FromMinutes(5),
                    FileWatcher = new ManualWorkspaceFileWatcher(),
                    BeforeDriftRepairForTests = () =>
                    {
                        entered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(10)))
                        {
                            throw new TimeoutException("Drift repair stayed paused.");
                        }
                    }
                },
                TrustedRoots.Create([dir]));
            await WorkspaceReady.OpenUntilReadyAsync(host, projectPath);

            var original = await File.ReadAllTextAsync(path);
            var driftText = original.Replace("Mode = 0;", "Mode = 2;", StringComparison.Ordinal);
            var watcherText = original.Replace("Mode = 0;", "Mode = 3;", StringComparison.Ordinal);
            Assert.NotEqual(original, driftText);
            Assert.NotEqual(driftText, watcherText);
            await File.WriteAllTextAsync(path, driftText);

            var drift = Task.Run(() => host.CheckDrift());
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "Drift did not reach the repair hook.");

            await File.WriteAllTextAsync(path, watcherText);
            var apply = Task.Run(() => host.ApplyChangedPaths([path]));
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!apply.IsCompleted
                   && !host.ApplyChangedPathsWaitingForWriteLockForTests
                   && DateTime.UtcNow < deadline)
            {
                await Task.Delay(1);
            }

            Assert.True(
                apply.IsCompleted || host.ApplyChangedPathsWaitingForWriteLockForTests,
                "ApplyChangedPaths neither finished nor waited for the write lock.");
            release.Set();
            await apply.WaitAsync(TimeSpan.FromSeconds(10));
            await drift.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(host.TryGetReadySession(out var session));
            var typed = Assert.IsType<WorkspaceSession>(session);
            var documentId = typed.Solution.GetDocumentIdsWithFilePath(path).Single();
            var workspaceText = (await typed.Solution.GetDocument(documentId)!.GetTextAsync()).ToString();
            Assert.Equal(await File.ReadAllTextAsync(path), workspaceText);
            Assert.Contains("Mode = 3;", workspaceText, StringComparison.Ordinal);
        }
        finally
        {
            release.Set();
            TryDelete(dir);
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dotnet-mcp-drift-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return PathPolicy.Normalize(dir);
    }

    private static void TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
