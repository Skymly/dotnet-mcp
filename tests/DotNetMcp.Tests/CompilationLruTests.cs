using DotNetMcp.Core;
using Microsoft.CodeAnalysis;

namespace DotNetMcp.Tests;

public class CompilationLruTests
{
    [Fact]
    public async Task sole_cancelled_waiter_does_not_prevent_completion_or_eviction()
    {
        using var workspace = CreateWorkspace(out var project);
        var other = workspace.AddProject("Other", LanguageNames.CSharp);
        var lru = new CompilationLru(1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expected = await project.GetCompilationAsync();
        Assert.NotNull(expected);
        async Task<Compilation> Factory(Project _, CancellationToken ct)
        {
            Assert.False(ct.CanBeCanceled);
            started.SetResult();
            await release.Task;
            return expected!;
        }
        using var caller = new CancellationTokenSource();
        var pending = lru.GetOrAddAsync(project, Factory, caller.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        release.SetResult();
        Assert.True(SpinWait.SpinUntil(() => lru.TryGet(project.Id, out _), TimeSpan.FromSeconds(5)));
        Assert.True(lru.TryGet(project.Id, out var cached));
        Assert.Same(expected, cached);
        var otherCompilation = await lru.GetOrAddAsync(other, async (p, ct) =>
            (await p.GetCompilationAsync(ct))!);
        Assert.NotNull(otherCompilation);
        Assert.Equal(1, lru.Evictions);
        Assert.False(lru.TryGet(project.Id, out _));
        Assert.True(lru.TryGet(other.Id, out _));
    }

    [Fact]
    public async Task failed_factory_removes_inflight_and_next_request_retries()
    {
        using var workspace = CreateWorkspace(out var project);
        var lru = new CompilationLru(1);
        var gate = new TaskCompletionSource<Compilation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<Compilation> Failing(Project _, CancellationToken __)
        {
            Interlocked.Increment(ref calls);
            return gate.Task;
        }
        var first = lru.GetOrAddAsync(project, Failing);
        var second = lru.GetOrAddAsync(project, Failing);
        gate.SetException(new InvalidOperationException("ordinary compile failure"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second);
        Assert.Equal(1, calls);
        var result = await lru.GetOrAddAsync(project, async (p, ct) =>
        {
            Interlocked.Increment(ref calls);
            return (await p.GetCompilationAsync(ct))!;
        });
        Assert.Equal(2, calls);
        Assert.True(lru.TryGet(project.Id, out var cached));
        Assert.Same(result, cached);
    }

    [Fact]
    public async Task concurrent_get_or_add_same_project_runs_one_factory()
    {
        using var workspace = CreateWorkspace(out var project);
        var lru = new CompilationLru(50);
        using var started = new CountdownEvent(1);
        var release = new TaskCompletionSource();
        var factories = 0;

        async Task<Compilation> DistinctFactory(Project p, CancellationToken ct)
        {
            Interlocked.Increment(ref factories);
            started.Signal();
            await release.Task.WaitAsync(ct);
            var compilation = await p.GetCompilationAsync(ct)
                ?? throw new InvalidOperationException("Compilation was null.");
            return compilation.WithAssemblyName(compilation.AssemblyName + factories);
        }

        var tasks = Enumerable.Range(0, 8)
            .Select(_ => lru.GetOrAddAsync(project, DistinctFactory, CancellationToken.None))
            .ToArray();

        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        release.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, factories);
        Assert.Equal(1, lru.Count);
        Assert.Equal(1, lru.Misses);
        Assert.All(results, c => Assert.Same(results[0], c));
        Assert.True(lru.TryGet(project.Id, out var cached));
        Assert.Same(results[0], cached);

        var extraFactories = 0;
        Task<Compilation> ExtraFactory(Project p, CancellationToken ct)
        {
            Interlocked.Increment(ref extraFactories);
            return p.GetCompilationAsync(ct)!;
        }

        var again = await lru.GetOrAddAsync(project, ExtraFactory, CancellationToken.None);
        Assert.Same(results[0], again);
        Assert.Equal(0, extraFactories);
        Assert.True(lru.Hits >= 1);
    }

    [Fact]
    public async Task caller_cancel_does_not_fault_shared_factory_and_result_still_caches()
    {
        using var workspace = CreateWorkspace(out var project);
        var lru = new CompilationLru(50);
        using var started = new CountdownEvent(1);
        var release = new TaskCompletionSource();
        var factories = 0;

        async Task<Compilation> Factory(Project p, CancellationToken ct)
        {
            Interlocked.Increment(ref factories);
            started.Signal();
            await release.Task.WaitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            return await p.GetCompilationAsync(CancellationToken.None)
                ?? throw new InvalidOperationException("Compilation was null.");
        }

        using var callerCts = new CancellationTokenSource();
        var cancelled = lru.GetOrAddAsync(project, Factory, callerCts.Token);
        var waiter = lru.GetOrAddAsync(project, Factory, CancellationToken.None);

        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        callerCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        release.SetResult();
        var compilation = await waiter;

        Assert.Equal(1, factories);
        Assert.True(lru.TryGet(project.Id, out var cached));
        Assert.Same(compilation, cached);
    }

    [Fact]
    public async Task second_get_or_add_same_project_counts_as_hit_not_factory()
    {
        using var workspace = CreateWorkspace(out var project);
        var lru = new CompilationLru(50);
        var factories = 0;

        Task<Compilation> Factory(Project p, CancellationToken ct)
        {
            Interlocked.Increment(ref factories);
            return p.GetCompilationAsync(ct)!;
        }

        var first = await lru.GetOrAddAsync(project, Factory, CancellationToken.None);
        Assert.True(lru.TryGet(project.Id, out var cached));
        Assert.Same(first, cached);

        var second = await lru.GetOrAddAsync(project, Factory, CancellationToken.None);

        Assert.Same(first, second);
        Assert.Equal(1, factories);
        Assert.Equal(1, lru.Misses);
        Assert.Equal(1, lru.Hits);
    }

    private static AdhocWorkspace CreateWorkspace(out Project project)
    {
        var workspace = new AdhocWorkspace();
        project = workspace.AddProject("SampleLib", LanguageNames.CSharp);
        return workspace;
    }
}
