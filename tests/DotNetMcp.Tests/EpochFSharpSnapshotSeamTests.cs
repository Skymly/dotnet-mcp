using DotNetMcp.Server;
using Microsoft.CodeAnalysis;
using Xunit.Abstractions;

namespace DotNetMcp.Tests;

public class EpochFSharpSnapshotSeamTests
{
    private readonly ITestOutputHelper output;

    public EpochFSharpSnapshotSeamTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Fact]
    public async Task fallback_fsharp_drift_and_late_watcher_publish_one_epoch_each()
    {
        var dir = CreateTempDir();
        var path = Path.Combine(dir, "Use.fs");
        var project = Path.Combine(dir, "Fallback.fsproj");
        const string beforeText = "module Module\nlet value () = 1\n";
        const string driftText = "module Module\nlet value () = 2\n";
        const string writeText = "module Module\nlet value () = 3\n";
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="Use.fs" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(path, beforeText);
        using var watcher = new DelayingWatcher(path);
        try
        {
            var loader = new FakeSolutionLoader(TimeSpan.Zero, () =>
            {
                var workspace = new AdhocWorkspace();
                var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
                    ProjectId.CreateNewId(), VersionStamp.Create(), "Fallback", "Fallback",
                    LanguageNames.FSharp, filePath: project));
                Assert.True(workspace.TryApplyChanges(solution));
                return new LoadedSolution(workspace, workspace.CurrentSolution, []);
            });
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([dir]), loader,
                new WorkspaceHostOptions { Debounce = TimeSpan.Zero, FileWatcher = watcher });
            await WorkspaceReady.OpenUntilReadyAsync(fx, project);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var held));
            using var heldSession = held!;
            Assert.Empty(heldSession.Solution.GetDocumentIdsWithFilePath(path));
            Assert.Equal(beforeText, Assert.Single(Assert.Single(heldSession.FSharpSnapshot.Projects).Documents).Text);
            var epochBefore = heldSession.Epoch;
            var sourceBefore = await ResolveSourceAsync(fx);

            await File.WriteAllTextAsync(path, driftText);
            await watcher.WaitForSourceAsync();
            var result = await fx.Client.CallToolAsync("workspace_check_drift", new Dictionary<string, object?>());
            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var drift = InProcessMcpFixture.Deserialize<WorkspaceCheckDriftResultDto>(result);
            var sourceAfter = await ResolveSourceAsync(fx);
            output.WriteLine($"before epoch={epochBefore} source={sourceBefore}; after epoch={drift.Epoch} source={sourceAfter}; drift={InProcessMcpFixture.TextOf(result)}");
            Assert.Contains("= 1", sourceBefore, StringComparison.Ordinal);
            Assert.Contains("= 2", sourceAfter, StringComparison.Ordinal);
            Assert.Equal(epochBefore + 1, drift.Epoch);
            Assert.Contains(drift.Drifted, d => d.Repaired && PathPolicy.Comparer.Equals(d.Path, path));
            Assert.Equal(beforeText, Assert.Single(Assert.Single(heldSession.FSharpSnapshot.Projects).Documents).Text);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var fresh));
            using (fresh!)
            {
                Assert.Equal(drift.Epoch, fresh!.Epoch);
                Assert.Equal(fresh.Epoch, fresh.FSharpSnapshot.Epoch);
                Assert.Equal(driftText, Assert.Single(Assert.Single(fresh!.FSharpSnapshot.Projects).Documents).Text);
            }

            watcher.Release();
            Assert.Equal(epochBefore + 1, fx.WorkspaceHost.CurrentEpoch);
            Assert.Equal(driftText, await File.ReadAllTextAsync(path));

            watcher.Hold();
            var write = fx.WorkspaceHost.WriteDeclaredPaths([new WorkspaceEditDocument(path, driftText, writeText)], drift.Epoch);
            Assert.Null(write.Error);
            Assert.Equal(epochBefore + 2, write.Value);
            await watcher.WaitForSourceAsync();
            watcher.Release();
            Assert.Equal(epochBefore + 2, fx.WorkspaceHost.CurrentEpoch);
            Assert.Equal(writeText, await File.ReadAllTextAsync(path));
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var writtenSession));
            using (writtenSession!)
            {
                Assert.Equal(write.Value, writtenSession!.Epoch);
                Assert.Equal(writtenSession.Epoch, writtenSession.FSharpSnapshot.Epoch);
                Assert.Equal(writeText, Assert.Single(Assert.Single(writtenSession!.FSharpSnapshot.Projects).Documents).Text);
            }
            var writtenSource = await ResolveSourceAsync(fx);
            Assert.Contains("= 3", writtenSource, StringComparison.Ordinal);
            output.WriteLine($"write epoch={write.Value}; late watcher epoch={fx.WorkspaceHost.CurrentEpoch}; source={writtenSource}");
        }
        finally
        {
            TryDelete(dir);
        }
    }

    private static async Task<string> ResolveSourceAsync(InProcessMcpFixture fx)
    {
        var resolve = await fx.Client.CallToolAsync("symbol_resolve",
            new Dictionary<string, object?> { ["name"] = "Module.value" });
        Assert.True(resolve.IsError is not true, InProcessMcpFixture.TextOf(resolve));
        var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolve).Handle;
        var source = await fx.Client.CallToolAsync("symbol_source", new Dictionary<string, object?> { ["handle"] = handle });
        Assert.True(source.IsError is not true, InProcessMcpFixture.TextOf(source));
        return Assert.Single(InProcessMcpFixture.Deserialize<SymbolSourceResultDto>(source).Declarations).Text;
    }

    private sealed class DelayingWatcher(string source) : IWorkspaceFileWatcher
    {
        private readonly FileSystemWorkspaceWatcher inner = new();
        private readonly object gate = new();
        private readonly List<string> pending = [];
        private TaskCompletionSource received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Action<IReadOnlyList<string>>? callback;
        private bool holding = true;

        public void Start(IReadOnlyList<string> roots, Action<IReadOnlyList<string>> onPathsChanged, Action? onWatchLost = null)
        {
            callback = onPathsChanged;
            inner.Start(roots, OnPaths, onWatchLost);
        }

        private void OnPaths(IReadOnlyList<string> paths)
        {
            lock (gate)
            {
                if (holding)
                {
                    pending.AddRange(paths);
                    if (paths.Any(p => PathPolicy.Comparer.Equals(p, source)))
                    {
                        received.TrySetResult();
                    }
                    return;
                }
            }
            callback?.Invoke(paths);
        }

        public Task WaitForSourceAsync() => received.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void Hold()
        {
            lock (gate)
            {
                holding = true;
                received = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void Release()
        {
            string[] paths;
            lock (gate)
            {
                holding = false;
                paths = pending.ToArray();
                pending.Clear();
            }
            callback?.Invoke(paths);
        }

        public void Stop() => inner.Stop();
        public void Dispose() => inner.Dispose();
    }

    [Fact]
    public async Task ready_session_does_not_observe_a_new_epoch_before_the_snapshot_commits()
    {
        var dir = CreateTempDir();
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var pauseCommit = 0;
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
                    BeforeFSharpSnapshotCommitForTests = () =>
                    {
                        if (Volatile.Read(ref pauseCommit) == 0)
                        {
                            return;
                        }

                        entered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(10)))
                        {
                            throw new TimeoutException("F# snapshot commit stayed paused.");
                        }
                    }
                },
                TrustedRoots.Create([dir]));
            await WorkspaceReady.OpenUntilReadyAsync(host, projectPath);
            Volatile.Write(ref pauseCommit, 1);

            Assert.True(host.TryGetReadySession(out var before));
            var beforeSession = Assert.IsType<WorkspaceSession>(before);
            var epochBefore = beforeSession.Epoch;
            Assert.Equal(epochBefore, beforeSession.FSharpSnapshot.Epoch);
            var original = await ReadCalculatorAsync(beforeSession, path);

            var next = original.Replace("Mode = 0;", "Mode = 9;", StringComparison.Ordinal);
            Assert.NotEqual(original, next);
            await File.WriteAllTextAsync(path, next);
            var apply = Task.Run(() => host.ApplyChangedPaths([path]));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "Snapshot commit hook was not reached.");

            Assert.True(host.TryGetReadySession(out var during));
            var duringSession = Assert.IsType<WorkspaceSession>(during);
            Assert.Equal(epochBefore, duringSession.Epoch);
            Assert.Equal(duringSession.Epoch, duringSession.FSharpSnapshot.Epoch);
            Assert.DoesNotContain("Mode = 9;", await ReadCalculatorAsync(duringSession, path), StringComparison.Ordinal);

            release.Set();
            await apply.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(host.TryGetReadySession(out var after));
            var afterSession = Assert.IsType<WorkspaceSession>(after);
            Assert.Equal(epochBefore + 1, afterSession.Epoch);
            Assert.Equal(afterSession.Epoch, afterSession.FSharpSnapshot.Epoch);
            Assert.Contains("Mode = 9;", await ReadCalculatorAsync(afterSession, path), StringComparison.Ordinal);
        }
        finally
        {
            release.Set();
            TryDelete(dir);
        }
    }

    private static async Task<string> ReadCalculatorAsync(WorkspaceSession session, string path)
    {
        var documentId = session.Solution.GetDocumentIdsWithFilePath(path).Single();
        return (await session.Solution.GetDocument(documentId)!.GetTextAsync()).ToString();
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dotnet-mcp-epoch-fs-" + Guid.NewGuid().ToString("N"));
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
