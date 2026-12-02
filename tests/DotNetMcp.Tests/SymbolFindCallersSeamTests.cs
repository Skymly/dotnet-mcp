using DotNetMcp.Core;
using DotNetMcp.Server;

namespace DotNetMcp.Tests;

public class SymbolFindCallersSeamTests
{
    [Fact]
    public async Task symbol_find_callers_pages_match_exact_four_sites_and_caller_handles()
    {
        var root = CreateTempDir("callers-exact");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        const string uses = """
            namespace SampleLib;

            public static class Uses
            {
                public static int Twice(int x) => MathOps.Add(x, x);
                public static int Triple(int x) => MathOps.Add(x, x) + x;
            }
            """;
        const string more = """
            namespace SampleLib;

            public static class MoreUses
            {
                public static int One() => MathOps.Add(1, 0);
                public static int Two() => MathOps.Add(1, 1);
            }
            """;
        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root), FakeSolutionLoader.ImmediateWithCallers(Path.Combine(root, "CallerLib.csproj")));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var target = await ResolveHandleAsync(fx, "SampleLib.MathOps.Add");
            var twice = await ResolveHandleAsync(fx, "SampleLib.Uses.Twice");
            var triple = await ResolveHandleAsync(fx, "SampleLib.Uses.Triple");
            var one = await ResolveHandleAsync(fx, "SampleLib.MoreUses.One");
            var two = await ResolveHandleAsync(fx, "SampleLib.MoreUses.Two");
            var expected = new[]
            {
                (Path.Combine(root, "Uses.cs"), uses.IndexOf("Add(x, x)", StringComparison.Ordinal), 3, "Method", "Twice", twice),
                (Path.Combine(root, "Uses.cs"), uses.LastIndexOf("Add(x, x)", StringComparison.Ordinal), 3, "Method", "Triple", triple),
                (Path.Combine(root, "MoreUses.cs"), more.IndexOf("Add(1, 0)", StringComparison.Ordinal), 3, "Method", "One", one),
                (Path.Combine(root, "MoreUses.cs"), more.IndexOf("Add(1, 1)", StringComparison.Ordinal), 3, "Method", "Two", two),
            }.OrderBy(x => x.Item1, StringComparer.Ordinal).ThenBy(x => x.Item2).ToArray();
            var all = new List<CallerLocationItemDto>();
            string? cursor = null;
            for (var i = 0; i < 20; i++)
            {
                var result = await fx.Client.CallToolAsync("symbol_find_callers", new Dictionary<string, object?>
                {
                    ["handle"] = target,
                    ["limit"] = 1,
                    ["cursor"] = cursor
                });
                Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
                var page = InProcessMcpFixture.Deserialize<SymbolFindCallersResultDto>(result);
                all.AddRange(page.Items);
                cursor = page.NextCursor;
                if (!page.Truncated) break;
                Assert.NotNull(cursor);
            }
            Assert.Null(cursor);
            var actual = all.Select(x => (x.FilePath!, x.Start!.Value, x.Length!.Value,
                    x.CallerSummary.Kind, x.CallerSummary.DisplayName, x.CallerHandle))
                .OrderBy(x => x.Item1, StringComparer.Ordinal).ThenBy(x => x.Item2).ToArray();
            Assert.Equal(expected, actual);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task symbol_find_callers_returns_direct_call_sites_for_method_handle()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithCallers());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveHandleAsync(fx, "SampleLib.MathOps.Add");

            var result = await fx.Client.CallToolAsync(
                "symbol_find_callers",
                new Dictionary<string, object?> { ["handle"] = handle });

            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<SymbolFindCallersResultDto>(result);
            Assert.True(body.Items.Count >= 4);
            Assert.Contains(body.Items, i => (i.FilePath ?? string.Empty).Contains("Uses.cs", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(body.Items, i => (i.FilePath ?? string.Empty).Contains("MoreUses.cs", StringComparison.OrdinalIgnoreCase));
            Assert.All(body.Items, i =>
            {
                Assert.Equal("InSource", i.DeclarationAvailability);
                Assert.Equal("Handwritten", i.Origin);
                Assert.False(string.IsNullOrWhiteSpace(i.CallerHandle));
                Assert.True(i.Start >= 0);
                Assert.True(i.Length > 0);
            });
            var callerNames = body.Items.Select(i => i.CallerSummary.DisplayName).Distinct().ToArray();
            Assert.Contains("Twice", callerNames);
            Assert.Contains("Triple", callerNames);
            Assert.Contains("One", callerNames);
            Assert.Contains("Two", callerNames);
            Assert.False(body.Truncated);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task symbol_find_callers_default_scope_includes_dependents()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithCallersGraph());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var projects = await fx.Client.CallToolAsync(
                "workspace_list_projects",
                new Dictionary<string, object?>());
            var list = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(projects);
            var libA = Assert.Single(list.Projects, p => p.Name == "LibA");
            var resolved = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "LibA.MathOps.Add", ["projectId"] = libA.ProjectId });
            Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;

            var result = await fx.Client.CallToolAsync(
                "symbol_find_callers",
                new Dictionary<string, object?> { ["handle"] = handle });

            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<SymbolFindCallersResultDto>(result);
            Assert.Contains(body.Items, i => (i.FilePath ?? string.Empty).Contains("LocalUses.cs", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(body.Items, i =>
                (i.FilePath ?? string.Empty).Contains("OutsideUses.cs", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task symbol_find_callers_pages_with_limit_and_continues_without_duplicates()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithCallers());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveHandleAsync(fx, "SampleLib.MathOps.Add");

            var page1 = await fx.Client.CallToolAsync(
                "symbol_find_callers",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["limit"] = 1
                });

            Assert.True(page1.IsError is not true);
            var first = InProcessMcpFixture.Deserialize<SymbolFindCallersResultDto>(page1);
            Assert.Single(first.Items);
            Assert.True(first.Truncated);
            Assert.False(string.IsNullOrWhiteSpace(first.NextCursor));
            Assert.Contains("nextCursor", first.Message, StringComparison.OrdinalIgnoreCase);

            var page2 = await fx.Client.CallToolAsync(
                "symbol_find_callers",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["limit"] = 1,
                    ["cursor"] = first.NextCursor
                });

            Assert.True(page2.IsError is not true);
            var second = InProcessMcpFixture.Deserialize<SymbolFindCallersResultDto>(page2);
            Assert.Single(second.Items);
            Assert.NotEqual(KeyOf(first.Items[0]), KeyOf(second.Items[0]));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task symbol_find_callers_rejects_stale_cursor_and_non_method_handle()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithCallers());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveHandleAsync(fx, "SampleLib.MathOps.Add");
            var stale = FindRefsPageCursor.Encode(
                epoch: 999,
                entireSolution: false,
                docIndex: 0,
                locOffset: 0,
                tool: "symbol_find_callers",
                queryId: handle);

            var staleResult = await fx.Client.CallToolAsync(
                "symbol_find_callers",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["cursor"] = stale
                });

            Assert.True(staleResult.IsError is true);
            var staleBody = InProcessMcpFixture.Deserialize<PolicyErrorDto>(staleResult);
            Assert.Equal(PolicyErrorCodes.StaleCursor, staleBody.Error);
            Assert.Contains("symbol_find_callers", staleBody.SuggestedAction, StringComparison.OrdinalIgnoreCase);

            var typeHandle = await ResolveHandleAsync(fx, "SampleLib.MathOps");
            var nonMethod = await fx.Client.CallToolAsync(
                "symbol_find_callers",
                new Dictionary<string, object?> { ["handle"] = typeHandle });

            Assert.True(nonMethod.IsError is true);
            var nonMethodBody = InProcessMcpFixture.Deserialize<PolicyErrorDto>(nonMethod);
            Assert.Equal(PolicyErrorCodes.SymbolNotFound, nonMethodBody.Error);
            Assert.Contains("method", nonMethodBody.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task symbol_find_callers_errors_with_workspace_not_ready_while_loading()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.DelayedWithCallers(TimeSpan.FromMilliseconds(1000)));

            var open = await fx.Client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = solution });
            Assert.True(open.IsError is not true);

            var ghost = SymbolHandle.Create(
                LanguageAdapters.CSharpLanguage,
                Guid.NewGuid().ToString("D"),
                "SampleLib.MathOps.Add(int, int)");

            var result = await fx.Client.CallToolAsync(
                "symbol_find_callers",
                new Dictionary<string, object?> { ["handle"] = ghost.Format() });

            Assert.True(result.IsError is true);
            var body = InProcessMcpFixture.Deserialize<PolicyErrorDto>(result);
            Assert.Equal(PolicyErrorCodes.WorkspaceNotReady, body.Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task FindCallersAsync_soft_budget_zero_is_spent_and_truncates()
    {
        var loaded = FakeSolutionLoader.CreateCallersLoaded(@"C:\fake\CallerLib.csproj");
        var service = new LanguageAdapters([new RoslynLanguageAdapter(new GeneratorQueryService())]);
        using var session = new WorkspaceSession(loaded, epoch: 1);

        var (resolved, resolveError) = await service.ResolveByNameAsync(session, "SampleLib.MathOps.Add");
        Assert.Null(resolveError);
        Assert.NotNull(resolved);

        var (page, error) = await service.FindCallersAsync(
            session,
            resolved!.Handle,
            limit: 50,
            cursor: null,
            softBudget: TimeSpan.Zero);

        Assert.Null(error);
        Assert.NotNull(page);
        Assert.True(page!.Truncated);
        Assert.False(string.IsNullOrWhiteSpace(page.NextCursor));
    }

    /// <summary>
    /// Issue #559: scope projects the Roslyn engine cannot search must be named
    /// instead of reported behind "Caller page complete". CallerBroken's only
    /// declared edge lands on Mid (the transitive LibA reference never
    /// materialized); CallerMeta references the LibA image as metadata only —
    /// both silently produce zero callers under the dependent-projects gate.
    /// </summary>
    [Fact]
    public async Task FindCallersAsync_entire_solution_names_unsearched_scope_projects()
    {
        var loaded = FakeSolutionLoader.CreateCallersCoverageGapLoaded();
        var service = new LanguageAdapters([new RoslynLanguageAdapter(new GeneratorQueryService())]);
        var libA = loaded.Solution.Projects.Single(p => p.Name == "LibA");
        using var session = new WorkspaceSession(loaded, epoch: 1);

        var (resolved, resolveError) = await service.ResolveByNameAsync(
            session,
            "LibA.MathOps.Add",
            libA.Id.Id.ToString("D"));
        Assert.Null(resolveError);
        Assert.NotNull(resolved);

        var (page, error) = await service.FindCallersAsync(
            session, resolved!.Handle, entireSolution: true);

        Assert.Null(error);
        Assert.NotNull(page);
        Assert.False(page!.Truncated);
        var paths = page.Items.Select(i => i.FilePath ?? string.Empty).ToArray();
        Assert.Contains(paths, p => p.Contains("HealthyUses.cs", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(paths, p => p.Contains("BrokenUses.cs", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(paths, p => p.Contains("MetaUses.cs", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("Caller page complete", page.Message, StringComparison.Ordinal);
        Assert.Contains("coverage is incomplete", page.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CallerBroken", page.Message, StringComparison.Ordinal);
        Assert.Contains("CallerMeta", page.Message, StringComparison.Ordinal);
        Assert.Contains("metadata", page.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Issue #559: the default dependency-closure scope declares CallerBroken
    /// (Mid → LibA), so it is named there too; CallerMeta is outside the
    /// declared scope and stays unmentioned.
    /// </summary>
    [Fact]
    public async Task FindCallersAsync_default_scope_names_unsearchable_dependent()
    {
        var loaded = FakeSolutionLoader.CreateCallersCoverageGapLoaded();
        var service = new LanguageAdapters([new RoslynLanguageAdapter(new GeneratorQueryService())]);
        var libA = loaded.Solution.Projects.Single(p => p.Name == "LibA");
        using var session = new WorkspaceSession(loaded, epoch: 1);

        var (resolved, resolveError) = await service.ResolveByNameAsync(
            session,
            "LibA.MathOps.Add",
            libA.Id.Id.ToString("D"));
        Assert.Null(resolveError);
        Assert.NotNull(resolved);

        var (page, error) = await service.FindCallersAsync(
            session, resolved!.Handle, entireSolution: false);

        Assert.Null(error);
        Assert.NotNull(page);
        Assert.False(page!.Truncated);
        Assert.DoesNotContain("Caller page complete", page.Message, StringComparison.Ordinal);
        Assert.Contains("CallerBroken", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("CallerMeta", page.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #565: CallerDecl declares a ProjectReference to LibMod, but the
    /// edge produced no usable reference (LibMod emits a netmodule —
    /// AdhocWorkspace's stand-in for the missing output dll MSBuildWorkspace
    /// leaves behind), so the declared edge is named with the
    /// materialization-failure reason instead of counting as searched, while
    /// ZeroRefA and ZeroRefB — no reference of any kind — collapse to a count.
    /// </summary>
    [Fact]
    public async Task FindCallersAsync_entire_solution_names_unmaterialized_edge_and_collapses_unrelated()
    {
        var loaded = FakeSolutionLoader.CreateMaterializationGapLoaded();
        var service = new LanguageAdapters([new RoslynLanguageAdapter(new GeneratorQueryService())]);
        var libMod = loaded.Solution.Projects.Single(p => p.Name == "LibMod");
        using var session = new WorkspaceSession(loaded, epoch: 1);

        var (resolved, resolveError) = await service.ResolveByNameAsync(
            session,
            "LibMod.ModOps.Sub",
            libMod.Id.Id.ToString("D"));
        Assert.Null(resolveError);
        Assert.NotNull(resolved);

        var (page, error) = await service.FindCallersAsync(
            session, resolved!.Handle, entireSolution: true);

        Assert.Null(error);
        Assert.NotNull(page);
        Assert.False(page!.Truncated);
        var paths = page.Items.Select(i => i.FilePath ?? string.Empty).ToArray();
        Assert.Contains(paths, p => p.Contains("LocalSub.cs", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(paths, p => p.Contains("DeclUses.cs", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("coverage is incomplete", page.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CallerDecl", page.Message, StringComparison.Ordinal);
        Assert.Contains("did not materialize", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ZeroRefA", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ZeroRefB", page.Message, StringComparison.Ordinal);
        Assert.Contains(
            "2 other scoped projects with no usable reference to 'LibMod'",
            page.Message,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #565: the default dependency-closure scope declares CallerDecl
    /// (ProjectReference → LibMod), so it is named there too; the unrelated
    /// projects sit outside the declared scope and contribute no count.
    /// </summary>
    [Fact]
    public async Task FindCallersAsync_default_scope_names_unmaterialized_edge()
    {
        var loaded = FakeSolutionLoader.CreateMaterializationGapLoaded();
        var service = new LanguageAdapters([new RoslynLanguageAdapter(new GeneratorQueryService())]);
        var libMod = loaded.Solution.Projects.Single(p => p.Name == "LibMod");
        using var session = new WorkspaceSession(loaded, epoch: 1);

        var (resolved, resolveError) = await service.ResolveByNameAsync(
            session,
            "LibMod.ModOps.Sub",
            libMod.Id.Id.ToString("D"));
        Assert.Null(resolveError);
        Assert.NotNull(resolved);

        var (page, error) = await service.FindCallersAsync(
            session, resolved!.Handle, entireSolution: false);

        Assert.Null(error);
        Assert.NotNull(page);
        Assert.False(page!.Truncated);
        Assert.Contains("CallerDecl", page.Message, StringComparison.Ordinal);
        Assert.Contains("did not materialize", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ZeroRef", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("other scoped", page.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #570: multi-TFM origination — DepMissing declares its edge to
    /// Lib.csproj only in the project file (the load produced no graph edge)
    /// and DepOrphan's declared edge resolves to no loaded project, so the
    /// coverage message must name both with the declared-not-materialized
    /// reason instead of folding them into the collapsed count. DepAlt's edge
    /// materialized to a non-origination TFM unit of the same project file,
    /// which stays a "different load" naming; DepNet9's materialized edge is
    /// searched and returns hits; LibNetStd and ZeroRef hold no reference and
    /// collapse to the count.
    /// </summary>
    [Fact]
    public async Task FindCallersAsync_entire_solution_names_declared_but_dropped_edges()
    {
        var root = CreateTempDir("edge-gap");
        var loaded = FakeSolutionLoader.CreateDeclaredEdgeGapLoaded(root);
        var service = new LanguageAdapters([new RoslynLanguageAdapter(new GeneratorQueryService())]);
        var libNet8 = loaded.Solution.Projects.Single(p => p.Name == "LibNet8");
        using var session = new WorkspaceSession(loaded, epoch: 1);

        var (resolved, resolveError) = await service.ResolveByNameAsync(
            session,
            "Lib.LibOps.Jump",
            libNet8.Id.Id.ToString("D"));
        Assert.Null(resolveError);
        Assert.NotNull(resolved);

        var (page, error) = await service.FindCallersAsync(
            session, resolved!.Handle, entireSolution: true);

        Assert.Null(error);
        Assert.NotNull(page);
        Assert.False(page!.Truncated);
        var paths = page.Items.Select(i => i.FilePath ?? string.Empty).ToArray();
        Assert.Contains(paths, p => p.Contains("DepNet9Uses.cs", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(paths, p => p.Contains("DepMissingUses.cs", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(paths, p => p.Contains("DepOrphanUses.cs", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("coverage is incomplete", page.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DepMissing", page.Message, StringComparison.Ordinal);
        Assert.Contains("DepOrphan", page.Message, StringComparison.Ordinal);
        Assert.Contains(
            "declared project reference to 'Lib' did not materialize in the loaded workspace",
            page.Message,
            StringComparison.Ordinal);
        Assert.Contains("DepAlt", page.Message, StringComparison.Ordinal);
        Assert.Contains("a different load of the assembly", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("DepNet9", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ZeroRef", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("'LibNetStd' (", page.Message, StringComparison.Ordinal);
        Assert.Contains(
            "2 other scoped projects with no usable reference to 'Lib'",
            page.Message,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #570: the verdicts must not vary with which TFM unit originated
    /// the handle — resolving through the net9 unit names the same
    /// declared-but-dropped dependents.
    /// </summary>
    [Fact]
    public async Task FindCallersAsync_declared_edge_gap_is_consistent_across_tfm_originations()
    {
        var root = CreateTempDir("edge-gap-net9");
        var loaded = FakeSolutionLoader.CreateDeclaredEdgeGapLoaded(root);
        var service = new LanguageAdapters([new RoslynLanguageAdapter(new GeneratorQueryService())]);
        var libNet9 = loaded.Solution.Projects.Single(p => p.Name == "LibNet9");
        using var session = new WorkspaceSession(loaded, epoch: 1);

        var (resolved, resolveError) = await service.ResolveByNameAsync(
            session,
            "Lib.LibOps.Jump",
            libNet9.Id.Id.ToString("D"));
        Assert.Null(resolveError);
        Assert.NotNull(resolved);

        var (page, error) = await service.FindCallersAsync(
            session, resolved!.Handle, entireSolution: true);

        Assert.Null(error);
        Assert.NotNull(page);
        Assert.Contains("DepMissing", page!.Message, StringComparison.Ordinal);
        Assert.Contains("DepOrphan", page.Message, StringComparison.Ordinal);
        Assert.Contains("did not materialize in the loaded workspace", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("DepNet9", page.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issues #572/#577: a project the gate counts as searched can still be
    /// unable to produce hits — the fidelity check now reads the compilation
    /// snapshot, not the live file system. DepUnrestored declares a
    /// PackageReference with no package-cache reference materialized and no
    /// obj/project.assets.json (the unrestored shape); DepStale has the
    /// assets file written yet a snapshot holding only framework references —
    /// the restore-in-flight shape the file-system check used to pass;
    /// DepNoFramework holds zero PortableExecutableReferences; DepVendorRef
    /// declares a HintPath file that does not exist. All four are named
    /// searched-degraded. DepRestored (package-cache reference materialized),
    /// DepBareRef (bare assembly-name Reference — no path to check), and
    /// DepPlain (project-reference only — skipped) keep producing hits and
    /// stay unmentioned.
    /// </summary>
    [Fact]
    public async Task FindCallersAsync_entire_solution_names_searched_degraded_projects()
    {
        var root = CreateTempDir("degraded");
        var loaded = FakeSolutionLoader.CreateSearchedDegradedGapLoaded(root);
        var service = new LanguageAdapters([new RoslynLanguageAdapter(new GeneratorQueryService())]);
        var lib = loaded.Solution.Projects.Single(p => p.Name == "Lib");
        using var session = new WorkspaceSession(loaded, epoch: 1);

        var (resolved, resolveError) = await service.ResolveByNameAsync(
            session,
            "Lib.LibOps.Jump",
            lib.Id.Id.ToString("D"));
        Assert.Null(resolveError);
        Assert.NotNull(resolved);

        var (page, error) = await service.FindCallersAsync(
            session, resolved!.Handle, entireSolution: true);

        Assert.Null(error);
        Assert.NotNull(page);
        Assert.False(page!.Truncated);
        var paths = page.Items.Select(i => i.FilePath ?? string.Empty).ToArray();
        Assert.Contains(paths, p => p.Contains("DepRestoredUses.cs", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(paths, p => p.Contains("DepPlainUses.cs", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("Caller page complete", page.Message, StringComparison.Ordinal);
        Assert.Contains("coverage is incomplete", page.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DepUnrestored", page.Message, StringComparison.Ordinal);
        Assert.Contains(
            "was searched but its declared package references are absent from the loaded compilation " +
            "(obj/project.assets.json missing)",
            page.Message,
            StringComparison.Ordinal);
        Assert.Contains("DepStale", page.Message, StringComparison.Ordinal);
        Assert.Contains("stale snapshot", page.Message, StringComparison.Ordinal);
        Assert.Contains("DepNoFramework", page.Message, StringComparison.Ordinal);
        Assert.Contains("no assembly references resolved", page.Message, StringComparison.Ordinal);
        Assert.Contains("DepVendorRef", page.Message, StringComparison.Ordinal);
        Assert.Contains(
            "a declared <Reference> did not materialize ('..\\lib\\Vendor.dll' not found)",
            page.Message,
            StringComparison.Ordinal);
        Assert.Contains("may be incomplete", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("DepRestored", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("DepBareRef", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("DepPlain", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("other scoped projects", page.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issues #572/#577: the default dependency-closure scope declares the
    /// same dependents (each holds a materialized edge to Lib), so the
    /// searched-degraded naming appears there too.
    /// </summary>
    [Fact]
    public async Task FindCallersAsync_default_scope_names_searched_degraded_projects()
    {
        var root = CreateTempDir("degraded-closure");
        var loaded = FakeSolutionLoader.CreateSearchedDegradedGapLoaded(root);
        var service = new LanguageAdapters([new RoslynLanguageAdapter(new GeneratorQueryService())]);
        var lib = loaded.Solution.Projects.Single(p => p.Name == "Lib");
        using var session = new WorkspaceSession(loaded, epoch: 1);

        var (resolved, resolveError) = await service.ResolveByNameAsync(
            session,
            "Lib.LibOps.Jump",
            lib.Id.Id.ToString("D"));
        Assert.Null(resolveError);
        Assert.NotNull(resolved);

        var (page, error) = await service.FindCallersAsync(
            session, resolved!.Handle, entireSolution: false);

        Assert.Null(error);
        Assert.NotNull(page);
        Assert.False(page!.Truncated);
        Assert.Contains("DepUnrestored", page.Message, StringComparison.Ordinal);
        Assert.Contains("DepStale", page.Message, StringComparison.Ordinal);
        Assert.Contains("DepNoFramework", page.Message, StringComparison.Ordinal);
        Assert.Contains("DepVendorRef", page.Message, StringComparison.Ordinal);
        Assert.Contains("may be incomplete", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("DepRestored", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("DepBareRef", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("DepPlain", page.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("other scoped projects", page.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #559 no-regression: a scope whose projects are all searchable keeps
    /// the complete message and no coverage note.
    /// </summary>
    [Fact]
    public async Task FindCallersAsync_fully_searchable_scope_still_reports_complete()
    {
        var loaded = FakeSolutionLoader.CreateCallersGraphLoaded();
        var service = new LanguageAdapters([new RoslynLanguageAdapter(new GeneratorQueryService())]);
        var libA = loaded.Solution.Projects.Single(p => p.Name == "LibA");
        using var session = new WorkspaceSession(loaded, epoch: 1);

        var (resolved, resolveError) = await service.ResolveByNameAsync(
            session,
            "LibA.MathOps.Add",
            libA.Id.Id.ToString("D"));
        Assert.Null(resolveError);
        Assert.NotNull(resolved);

        var (page, error) = await service.FindCallersAsync(
            session, resolved!.Handle, entireSolution: false);

        Assert.Null(error);
        Assert.NotNull(page);
        Assert.False(page!.Truncated);
        Assert.Equal("Caller page complete.", page.Message);
        Assert.DoesNotContain("not searched", page.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static string KeyOf(CallerLocationItemDto item) =>
        $"{item.FilePath}|{item.Start}|{item.Length}|{item.CallerHandle}";

    private static async Task<string> ResolveHandleAsync(InProcessMcpFixture fx, string name)
    {
        var resolved = await fx.Client.CallToolAsync(
            "symbol_resolve",
            new Dictionary<string, object?> { ["name"] = name });
        Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
        return InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;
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
