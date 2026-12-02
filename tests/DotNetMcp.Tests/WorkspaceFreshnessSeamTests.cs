using DotNetMcp.Server;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Tests;

public class WorkspaceFreshnessSeamTests
{
    [Fact]
    public async Task real_watcher_reloads_added_and_renamed_compile_items()
    {
        var root = CreateTempDir("membership");
        var dir = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        var project = Path.Combine(dir, "App.csproj");
        var original = Path.Combine(dir, "Original.cs");
        var nested = Directory.CreateDirectory(Path.Combine(dir, "nested")).FullName;
        var added = Path.Combine(nested, "Added.cs");
        var renamed = Path.Combine(dir, "Renamed.cs");
        await File.WriteAllTextAsync(project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        await File.WriteAllTextAsync(original, "namespace Fresh; public class Original { }");
        try
        {
            var feed = Directory.CreateDirectory(Path.Combine(root, "feed")).FullName;
            var start = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "restore", project, "--source", feed, "-p:NuGetAudit=false", "--nologo" }
            };
            using (var process = System.Diagnostics.Process.Start(start)!)
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(WorkspaceReady.MsBuildTimeout);
                Assert.True(process.ExitCode == 0, await stdout + await stderr);
            }

            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                workspaceHostOptions: new WorkspaceHostOptions { Debounce = TimeSpan.FromMilliseconds(100) });
            await WorkspaceReady.OpenUntilReadyAsync(fx, project, WorkspaceReady.MsBuildTimeout);
            Assert.True((await ResolveAsync(fx, "Fresh.Original")).IsError is not true);
            var generation = fx.WorkspaceHost.Generation;
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            foreach (var ignored in new[] { Path.Combine(dir, "obj", "Ignored.cs"), Path.Combine(dir, "bin", "Ignored.cs"), Path.Combine(root, "Sibling.cs") })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ignored)!);
                await File.WriteAllTextAsync(ignored, "public class Ignored { }");
                fx.WorkspaceHost.ApplyChangedPaths([ignored]);
            }
            Assert.Equal(generation, fx.WorkspaceHost.Generation);

            await File.WriteAllTextAsync(added, "namespace Fresh; public class Added { }");
            await WaitForResolvedAsync(fx, "Fresh.Added", epoch);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var afterAdd));
            using (afterAdd!)
            {
                Assert.Single(afterAdd!.Solution.GetDocumentIdsWithFilePath(added));
            }

            epoch = fx.WorkspaceHost.CurrentEpoch;
            File.Move(original, renamed);
            await File.WriteAllTextAsync(renamed, "namespace Fresh; public class Renamed { }");
            await WaitForResolvedAsync(fx, "Fresh.Renamed", epoch);
            Assert.True((await ResolveAsync(fx, "Fresh.Original")).IsError is true);
            Assert.False(File.Exists(original));
            Assert.Contains("class Renamed", await File.ReadAllTextAsync(renamed), StringComparison.Ordinal);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var afterRename));
            using (afterRename!)
            {
                Assert.Empty(afterRename!.Solution.GetDocumentIdsWithFilePath(original));
                Assert.Single(afterRename.Solution.GetDocumentIdsWithFilePath(renamed));
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static ValueTask<ModelContextProtocol.Protocol.CallToolResult> ResolveAsync(InProcessMcpFixture fx, string name) =>
        fx.Client.CallToolAsync("symbol_resolve", new Dictionary<string, object?> { ["name"] = name });

    private static async Task WaitForResolvedAsync(InProcessMcpFixture fx, string name, long previousEpoch)
    {
        var deadline = DateTime.UtcNow + WorkspaceReady.MsBuildTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (fx.WorkspaceHost.CurrentEpoch > previousEpoch && fx.WorkspaceHost.GetStatus().Phase == "ready")
            {
                var result = await ResolveAsync(fx, name);
                if (result.IsError is not true)
                {
                    return;
                }
            }
            await Task.Delay(50);
        }
        Assert.Fail($"Timed out waiting for {name} after epoch {previousEpoch}; status={fx.WorkspaceHost.GetStatus().Phase}, epoch={fx.WorkspaceHost.CurrentEpoch}");
    }

    [Fact]
    public async Task check_drift_reports_missing_tracked_source_with_reload_guidance()
    {
        var root = CreateTempDir("missing-source");
        var project = Path.Combine(root, "SampleLib.csproj");
        await File.WriteAllTextAsync(project, "<Project />");
        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithSymbolsOnDisk(root),
                new WorkspaceHostOptions { FileWatcher = new ManualWorkspaceFileWatcher() });
            await WorkspaceReady.OpenUntilReadyAsync(fx, project);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var source = Path.Combine(root, "Calculator.cs");
            File.Delete(source);
            var result = await fx.Client.CallToolAsync("workspace_check_drift", new Dictionary<string, object?>());
            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var drift = InProcessMcpFixture.Deserialize<WorkspaceCheckDriftResultDto>(result);
            Assert.Contains(drift.Drifted, d => PathPolicy.Comparer.Equals(d.Path, source)
                && d.Kind == "MissingOnDisk" && !d.Repaired);
            Assert.Contains("workspace_open", drift.SuggestedAction, StringComparison.Ordinal);
            Assert.Equal(epoch, drift.Epoch);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task real_watcher_observes_empty_project_outside_solution_directory()
    {
        var root = CreateTempDir("empty-project");
        var solutionDir = Directory.CreateDirectory(Path.Combine(root, "solution")).FullName;
        var projectDir = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        var solution = Path.Combine(solutionDir, "App.slnx");
        var project = Path.Combine(projectDir, "Empty.csproj");
        var source = Path.Combine(projectDir, "New.cs");
        await File.WriteAllTextAsync(solution, "<Solution><Project Path=\"../project/Empty.csproj\" /></Solution>");
        await File.WriteAllTextAsync(project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        try
        {
            var feed = Directory.CreateDirectory(Path.Combine(root, "feed")).FullName;
            var start = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "restore", project, "--source", feed, "-p:NuGetAudit=false", "--nologo" }
            };
            using (var process = System.Diagnostics.Process.Start(start)!)
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(WorkspaceReady.MsBuildTimeout);
                Assert.True(process.ExitCode == 0, await stdout + await stderr);
            }

            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                workspaceHostOptions: new WorkspaceHostOptions { Debounce = TimeSpan.FromMilliseconds(100) });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution, WorkspaceReady.MsBuildTimeout);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            await File.WriteAllTextAsync(source, "namespace Fresh; public class New { }");
            await WaitForResolvedAsync(fx, "Fresh.New", epoch);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var session));
            using (session!)
            {
                Assert.Single(session!.Solution.GetDocumentIdsWithFilePath(source));
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task session_snapshot_stays_frozen_after_loaded_solution_mutates()
    {
        var dir = CreateTempDir("snap");
        try
        {
            var loaded = FakeSolutionLoader.CreateSymbolsLoadedOnDisk(dir);
            var session = new WorkspaceSession(loaded, epoch: 1);
            var before = session.Solution.GetDocumentIdsWithFilePath(
                Path.Combine(dir, "Calculator.cs")).Single();
            var beforeText = (await session.Solution.GetDocument(before)!.GetTextAsync()).ToString();

            var updated = beforeText.Replace(
                "public void Reset() { Name = \"calc\"; Mode = 0; }",
                "public void Reset() { Name = \"calc\"; Mode = 0; }\n                public int Extra() => 1;",
                StringComparison.Ordinal);
            Assert.True(loaded.TryUpdateDocumentFromText(
                Path.Combine(dir, "Calculator.cs"),
                SourceText.From(updated)));

            var afterSessionText = (await session.Solution.GetDocument(before)!.GetTextAsync()).ToString();
            Assert.Equal(beforeText, afterSessionText);
            Assert.DoesNotContain("Extra()", afterSessionText, StringComparison.Ordinal);

            var fresh = new WorkspaceSession(loaded, epoch: 2);
            var freshDoc = fresh.Solution.GetDocumentIdsWithFilePath(
                Path.Combine(dir, "Calculator.cs")).Single();
            var freshText = (await fresh.Solution.GetDocument(freshDoc)!.GetTextAsync()).ToString();
            Assert.Contains("Extra()", freshText, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(dir);
        }
    }

    [Fact]
    public async Task source_save_via_watcher_makes_new_symbol_resolvable()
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
                FakeSolutionLoader.ImmediateWithSymbolsOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    Debounce = TimeSpan.Zero,
                    FileWatcher = watcher
                });

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var epochBefore = fx.WorkspaceHost.CurrentEpoch;
            var calcCs = Path.Combine(projectDir, "Calculator.cs");

            var missing = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "SampleLib.Calculator.Extra" });
            Assert.True(missing.IsError is true);

            var source = await File.ReadAllTextAsync(calcCs);
            var next = source.Replace(
                "public void Reset() { Name = \"calc\"; Mode = 0; }",
                "public void Reset() { Name = \"calc\"; Mode = 0; }\n                public int Extra() => 7;",
                StringComparison.Ordinal);
            await File.WriteAllTextAsync(calcCs, next);
            watcher.Raise(calcCs);

            Assert.True(fx.WorkspaceHost.CurrentEpoch > epochBefore);

            var found = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "SampleLib.Calculator.Extra" });
            Assert.True(found.IsError is not true, InProcessMcpFixture.TextOf(found));
            var body = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(found);
            Assert.Equal("Extra", body.Summary.DisplayName);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task watcher_epoch_bump_invalidates_member_cursor()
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
                FakeSolutionLoader.ImmediateWithSymbolsOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    Debounce = TimeSpan.Zero,
                    FileWatcher = watcher
                });

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var resolved = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "SampleLib.Calculator" });
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;

            var page1 = await fx.Client.CallToolAsync(
                "symbol_members",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["limit"] = 2
                });
            Assert.True(page1.IsError is not true);
            var pageBody = InProcessMcpFixture.Deserialize<SymbolMembersResultDto>(page1);
            Assert.False(string.IsNullOrWhiteSpace(pageBody.NextCursor));

            var calcCs = Path.Combine(projectDir, "Calculator.cs");
            var source = await File.ReadAllTextAsync(calcCs);
            await File.WriteAllTextAsync(calcCs, source + "\n");
            watcher.Raise(calcCs);

            var page2 = await fx.Client.CallToolAsync(
                "symbol_members",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["limit"] = 2,
                    ["cursor"] = pageBody.NextCursor
                });
            Assert.True(page2.IsError is true);
            var err = InProcessMcpFixture.Deserialize<PolicyErrorDto>(page2);
            Assert.Equal(PolicyErrorCodes.StaleCursor, err.Error);
            Assert.False(string.IsNullOrWhiteSpace(err.SuggestedAction));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task workspace_check_drift_repairs_missed_source_change()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        // No watcher raises — drift path only.
        var watcher = new ManualWorkspaceFileWatcher();

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithSymbolsOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    Debounce = TimeSpan.Zero,
                    FileWatcher = watcher
                });

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var epochBefore = fx.WorkspaceHost.CurrentEpoch;
            var calcCs = Path.Combine(projectDir, "Calculator.cs");

            var source = await File.ReadAllTextAsync(calcCs);
            var next = source.Replace(
                "public void Reset() { Name = \"calc\"; Mode = 0; }",
                "public void Reset() { Name = \"calc\"; Mode = 0; }\n                public int Drifted() => 3;",
                StringComparison.Ordinal);
            await File.WriteAllTextAsync(calcCs, next);

            var drift = await fx.Client.CallToolAsync(
                "workspace_check_drift",
                new Dictionary<string, object?>());
            Assert.True(drift.IsError is not true, InProcessMcpFixture.TextOf(drift));
            var body = InProcessMcpFixture.Deserialize<WorkspaceCheckDriftResultDto>(drift);
            Assert.Contains(body.Drifted, d => d.Repaired && d.Path.Contains("Calculator.cs", StringComparison.OrdinalIgnoreCase));
            Assert.True(body.Epoch > epochBefore);

            var found = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "SampleLib.Calculator.Drifted" });
            Assert.True(found.IsError is not true, InProcessMcpFixture.TextOf(found));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task write_suppression_skips_epoch_bump_until_released()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var watcher = new ManualWorkspaceFileWatcher();
        var suppression = new WriteSuppression();

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithSymbolsOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    Debounce = TimeSpan.Zero,
                    FileWatcher = watcher,
                    WriteSuppression = suppression
                });

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var calcCs = Path.Combine(projectDir, "Calculator.cs");

            using (suppression.Suppress(calcCs))
            {
                await File.WriteAllTextAsync(calcCs, await File.ReadAllTextAsync(calcCs) + "\n");
                watcher.Raise(calcCs);
                Assert.Equal(epoch, fx.WorkspaceHost.CurrentEpoch);
            }

            watcher.Raise(calcCs);
            Assert.True(fx.WorkspaceHost.CurrentEpoch > epoch);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task batched_watcher_events_advance_epoch_once()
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
                FakeSolutionLoader.ImmediateWithSymbolsOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    Debounce = TimeSpan.Zero,
                    FileWatcher = watcher
                });

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var calcCs = Path.Combine(projectDir, "Calculator.cs");
            var genCs = Path.Combine(projectDir, "Generated", "FakeGen", "Calculator.Generated.g.cs");

            await File.WriteAllTextAsync(calcCs, await File.ReadAllTextAsync(calcCs) + "\n");
            await File.WriteAllTextAsync(genCs, await File.ReadAllTextAsync(genCs) + "\n");
            watcher.Raise(calcCs, genCs);

            Assert.Equal(epoch + 1, fx.WorkspaceHost.CurrentEpoch);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task watch_lost_falls_back_to_drift_repair()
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
                FakeSolutionLoader.ImmediateWithSymbolsOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    Debounce = TimeSpan.Zero,
                    FileWatcher = watcher
                });

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var calcCs = Path.Combine(projectDir, "Calculator.cs");
            await File.WriteAllTextAsync(calcCs, await File.ReadAllTextAsync(calcCs) + "\n");
            watcher.RaiseWatchLost();
            Assert.Equal(epoch + 1, fx.WorkspaceHost.CurrentEpoch);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task watcher_event_outside_trusted_roots_does_not_advance_epoch()
    {
        var root = CreateTempDir("root");
        var outside = CreateTempDir("out");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var secret = Path.Combine(outside, "Calculator.cs");
        await File.WriteAllTextAsync(secret, "TOP_SECRET");
        var watcher = new ManualWorkspaceFileWatcher();

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithSymbolsOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    Debounce = TimeSpan.Zero,
                    FileWatcher = watcher
                });

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            watcher.Raise(secret);
            Assert.Equal(epoch, fx.WorkspaceHost.CurrentEpoch);
        }
        finally
        {
            TryDelete(root);
            TryDelete(outside);
        }
    }

    [Fact]
    public async Task filesystem_watcher_default_debounce_applies_disk_edit_without_reopen()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithSymbolsOnDisk(projectDir),
                new WorkspaceHostOptions());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var epochBefore = fx.WorkspaceHost.CurrentEpoch;
            var calcCs = Path.Combine(projectDir, "Calculator.cs");
            var source = await File.ReadAllTextAsync(calcCs);
            var next = source.Replace(
                "public void Reset() { Name = \"calc\"; Mode = 0; }",
                "public void Reset() { Name = \"calc\"; Mode = 0; }\n                public int Extra() => 7;",
                StringComparison.Ordinal);
            Assert.NotEqual(source, next);
            await File.WriteAllTextAsync(calcCs, next);

            await WaitUntilEpochAdvancesAsync(fx.WorkspaceHost, epochBefore, TimeSpan.FromSeconds(15));

            var found = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "SampleLib.Calculator.Extra" });
            Assert.True(found.IsError is not true, InProcessMcpFixture.TextOf(found));
            var body = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(found);
            Assert.Equal("Extra", body.Summary.DisplayName);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task debounce_above_zero_holds_epoch_until_delay_completes()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var watcher = new ManualWorkspaceFileWatcher();
        var clock = new GateDelayTimeProvider();

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithSymbolsOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    Debounce = TimeSpan.FromMilliseconds(300),
                    FileWatcher = watcher,
                    TimeProvider = clock
                });

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var calcCs = Path.Combine(projectDir, "Calculator.cs");
            await File.WriteAllTextAsync(calcCs, await File.ReadAllTextAsync(calcCs) + "\n");
            watcher.Raise(calcCs);

            Assert.Equal(epoch, fx.WorkspaceHost.CurrentEpoch);
            await clock.WaitForArmedAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(epoch, fx.WorkspaceHost.CurrentEpoch);
            clock.Release();
            await WaitUntilEpochAdvancesAsync(fx.WorkspaceHost, epoch, TimeSpan.FromSeconds(5));
            Assert.Equal(epoch + 1, fx.WorkspaceHost.CurrentEpoch);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task filesystem_watcher_error_falls_back_to_drift_repair()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var watcher = new FileSystemWorkspaceWatcher();

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithSymbolsOnDisk(projectDir),
                new WorkspaceHostOptions
                {
                    Debounce = TimeSpan.FromMinutes(5),
                    FileWatcher = watcher
                });

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var calcCs = Path.Combine(projectDir, "Calculator.cs");
            await File.WriteAllTextAsync(calcCs, await File.ReadAllTextAsync(calcCs) + "\n");
            watcher.RaiseErrorForTests();
            await fx.WorkspaceHost.WatcherRecovery;
            Assert.Equal(epoch + 1, fx.WorkspaceHost.CurrentEpoch);
        }
        finally
        {
            watcher.Dispose();
            TryDelete(root);
        }
    }

    private static async Task WaitUntilEpochAdvancesAsync(WorkspaceHost host, long epochBefore, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (host.CurrentEpoch > epochBefore)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25)).ConfigureAwait(false);
        }

        Assert.Fail($"epoch did not advance from {epochBefore}; still {host.CurrentEpoch}");
    }

    [Fact]
    public void temp_directory_cleanup_failure_is_signaled_and_empty_parent_is_removed()
    {
        var parentName = "dotnet-mcp-freshness-" + Guid.NewGuid().ToString("N");
        var dir = CreateTempDir("clean", parentName);
        var parent = Path.GetDirectoryName(dir)!;

        TryDelete(dir);

        Assert.False(Directory.Exists(dir));
        Assert.False(Directory.Exists(parent));

        var failed = CreateTempDir("fail", parentName);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            TryDelete(failed, _ => throw new IOException("denied")));
        Assert.Contains("cleanup failed", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(failed));

        TryDelete(failed);
        Assert.False(Directory.Exists(failed));
        Assert.False(Directory.Exists(parent));
    }

    private const string TempParentName = "dotnet-mcp-freshness";

    private static string CreateTempDir(string prefix) =>
        CreateTempDir(prefix, TempParentName);

    private static string CreateTempDir(string prefix, string parentName)
    {
        var dir = Path.Combine(Path.GetTempPath(), parentName, prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return PathPolicy.Normalize(dir);
    }

    private static void TryDelete(string dir, Action<string>? delete = null)
    {
        delete ??= DeleteDirectoryTree;
        if (Directory.Exists(dir))
        {
            Exception? last = null;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    delete(dir);
                    last = null;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    last = ex;
                    if (attempt == 4)
                    {
                        break;
                    }

                    Thread.Sleep(40);
                }
            }

            if (last is not null || Directory.Exists(dir))
            {
                throw new InvalidOperationException(
                    $"Temp directory cleanup failed ({last?.GetType().Name ?? "directory still exists"}).",
                    last);
            }
        }

        var parent = Path.GetDirectoryName(dir);
        if (parent is null || !Directory.Exists(parent))
        {
            return;
        }

        try
        {
            if (!Directory.EnumerateFileSystemEntries(parent).Any())
            {
                Directory.Delete(parent, recursive: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (Directory.Exists(parent) && Directory.EnumerateFileSystemEntries(parent).Any())
            {
                return;
            }

            throw new InvalidOperationException(
                $"Temp directory cleanup failed ({ex.GetType().Name}).",
                ex);
        }
    }

    private static void DeleteDirectoryTree(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
        }

        Directory.Delete(dir, recursive: true);
    }
}

internal sealed class GateDelayTimeProvider : TimeProvider
{
    private readonly object _sync = new();
    private readonly List<GateTimer> _pending = [];
    private readonly TaskCompletionSource _armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _released;

    public void Release()
    {
        Volatile.Write(ref _released, 1);
        GateTimer[] due;
        lock (_sync)
        {
            due = _pending.ToArray();
            _pending.Clear();
        }

        foreach (var timer in due)
        {
            timer.Fire();
        }
    }

    public async Task WaitForArmedAsync(TimeSpan timeout)
    {
        var finished = await Task.WhenAny(_armed.Task, Task.Delay(timeout)).ConfigureAwait(false);
        if (!ReferenceEquals(finished, _armed.Task))
        {
            throw new TimeoutException("Debounce delay was not armed.");
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new GateTimer(callback, state);
        if (dueTime <= TimeSpan.Zero)
        {
            callback(state);
            _armed.TrySetResult();
            return timer;
        }

        if (dueTime == Timeout.InfiniteTimeSpan)
        {
            return timer;
        }

        var fireNow = false;
        lock (_sync)
        {
            if (Volatile.Read(ref _released) == 1)
            {
                fireNow = true;
            }
            else
            {
                _pending.Add(timer);
            }
        }

        _armed.TrySetResult();
        if (fireNow)
        {
            timer.Fire();
        }

        return timer;
    }

    private sealed class GateTimer : ITimer
    {
        private TimerCallback? _callback;
        private readonly object? _state;

        public GateTimer(TimerCallback callback, object? state)
        {
            _callback = callback;
            _state = state;
        }

        public void Fire()
        {
            var callback = Interlocked.Exchange(ref _callback, null);
            callback?.Invoke(_state);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => false;

        public void Dispose() => Interlocked.Exchange(ref _callback, null);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}