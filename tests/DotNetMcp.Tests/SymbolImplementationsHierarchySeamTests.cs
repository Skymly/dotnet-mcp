using DotNetMcp.Core;
using DotNetMcp.Server;

namespace DotNetMcp.Tests;

public class SymbolImplementationsHierarchySeamTests
{
    [Theory]
    [InlineData("SampleLib.Shape.Draw", "Draw", "Circle,Square")]
    [InlineData("SampleLib.Shape.Size", "Size", "Circle,Square")]
    [InlineData("SampleLib.Shape.Label", "Label", "Circle")]
    public async Task class_member_implementations_are_exact_overrides(string name, string member, string owners)
    {
        var root = CreateTempDir("overrides");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]), FakeSolutionLoader.ImmediateWithHierarchy());
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveHandleAsync(fx, name);
            var result = await fx.Client.CallToolAsync("symbol_find_implementations",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var items = InProcessMcpFixture.Deserialize<SymbolFindImplementationsResultDto>(result).Items;
            var expected = owners.Split(',').Select(owner => "SampleLib." + owner).Order().ToArray();
            Assert.Equal(expected, items.Select(item => item.Summary.ContainingSymbol).Order().ToArray());
            foreach (var item in items)
            {
                Assert.Equal(await ResolveHandleAsync(fx, item.Summary.ContainingSymbol + "." + member), item.Handle);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task generic_hierarchy_displays_constructed_types_with_rebindable_definition_handles()
    {
        var root = CreateTempDir("generic-hierarchy");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]), FakeSolutionLoader.ImmediateWithHierarchy());
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveHandleAsync(fx, "SampleLib.StringDerived");
            var hierarchy = await fx.Client.CallToolAsync("symbol_type_hierarchy",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(hierarchy.IsError is not true, InProcessMcpFixture.TextOf(hierarchy));
            var items = InProcessMcpFixture.Deserialize<SymbolTypeHierarchyResultDto>(hierarchy).Items;
            foreach (var (display, signature) in new[] { ("Base<int>", "SampleLib.Base<T>"), ("IStore<string>", "SampleLib.IStore<T>") })
            {
                var item = Assert.Single(items, value => value.Summary.DisplayName == display);
                Assert.True(SymbolHandle.TryParse(item.Handle, out var parsed, out _));
                Assert.Equal(signature, parsed!.SignatureQualifiedName);
                var summary = await fx.Client.CallToolAsync("symbol_summary",
                    new Dictionary<string, object?> { ["handle"] = item.Handle });
                Assert.True(summary.IsError is not true, InProcessMcpFixture.TextOf(summary));
                Assert.Equal(item.Handle, InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(summary).Handle);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task interface_method_still_finds_implementing_members()
    {
        var root = CreateTempDir("interface-method");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]), FakeSolutionLoader.ImmediateWithHierarchy());
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveHandleAsync(fx, "SampleLib.IDrawable.Draw");
            var result = await fx.Client.CallToolAsync("symbol_find_implementations",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var items = InProcessMcpFixture.Deserialize<SymbolFindImplementationsResultDto>(result).Items;
            var implementation = Assert.Single(items);
            Assert.Equal("SampleLib.Shape", implementation.Summary.ContainingSymbol);
            Assert.Equal(await ResolveHandleAsync(fx, "SampleLib.Shape.Draw"), implementation.Handle);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task symbol_find_implementations_returns_interface_implementers_with_locations()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithHierarchy());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveHandleAsync(fx, "SampleLib.IDrawable");

            var result = await fx.Client.CallToolAsync(
                "symbol_find_implementations",
                new Dictionary<string, object?> { ["handle"] = handle });

            Assert.True(result.IsError is not true);
            var body = InProcessMcpFixture.Deserialize<SymbolFindImplementationsResultDto>(result);
            var names = body.Items.Select(i => i.Summary.DisplayName).ToArray();
            Assert.Contains("Shape", names);
            Assert.Contains("Circle", names);
            Assert.Contains("Square", names);
            Assert.Contains("SpecialCircle", names);
            Assert.All(body.Items, i =>
            {
                Assert.False(string.IsNullOrWhiteSpace(i.Handle));
                Assert.NotEmpty(i.Locations);
                Assert.All(i.Locations, loc =>
                {
                    Assert.Equal("InSource", loc.DeclarationAvailability);
                    Assert.Equal("Handwritten", loc.Origin);
                    Assert.Contains("Shapes.cs", loc.FilePath!, StringComparison.OrdinalIgnoreCase);
                });
            });
            Assert.False(body.Truncated);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task symbol_find_implementations_returns_derived_classes_for_class_handle()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithHierarchy());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveHandleAsync(fx, "SampleLib.Shape");

            var result = await fx.Client.CallToolAsync(
                "symbol_find_implementations",
                new Dictionary<string, object?> { ["handle"] = handle });

            Assert.True(result.IsError is not true);
            var body = InProcessMcpFixture.Deserialize<SymbolFindImplementationsResultDto>(result);
            var names = body.Items.Select(i => i.Summary.DisplayName).ToArray();
            Assert.Contains("Circle", names);
            Assert.Contains("Square", names);
            Assert.Contains("SpecialCircle", names);
            Assert.DoesNotContain("Shape", names);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task symbol_find_implementations_pages_with_limit_and_continues_without_duplicates()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithHierarchy());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveHandleAsync(fx, "SampleLib.IDrawable");

            var page1 = await fx.Client.CallToolAsync(
                "symbol_find_implementations",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["limit"] = 2
                });

            Assert.True(page1.IsError is not true);
            var first = InProcessMcpFixture.Deserialize<SymbolFindImplementationsResultDto>(page1);
            Assert.Equal(2, first.Items.Count);
            Assert.True(first.Truncated);
            Assert.False(string.IsNullOrWhiteSpace(first.NextCursor));
            Assert.Contains("nextCursor", first.Message, StringComparison.OrdinalIgnoreCase);

            var page2 = await fx.Client.CallToolAsync(
                "symbol_find_implementations",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["limit"] = 2,
                    ["cursor"] = first.NextCursor
                });

            Assert.True(page2.IsError is not true);
            var second = InProcessMcpFixture.Deserialize<SymbolFindImplementationsResultDto>(page2);
            Assert.NotEmpty(second.Items);
            Assert.DoesNotContain(second.Items, m => first.Items.Any(f => f.Handle == m.Handle));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task symbol_find_implementations_rejects_stale_cursor()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithHierarchy());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveHandleAsync(fx, "SampleLib.IDrawable");
            var stale = MemberPageCursor.Encode(epoch: 999, offset: 0, tool: "symbol_find_implementations", queryId: handle);

            var result = await fx.Client.CallToolAsync(
                "symbol_find_implementations",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["cursor"] = stale
                });

            Assert.True(result.IsError is true);
            var body = InProcessMcpFixture.Deserialize<PolicyErrorDto>(result);
            Assert.Equal(PolicyErrorCodes.StaleCursor, body.Error);
            Assert.Contains("symbol_find_implementations", body.SuggestedAction, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("without", body.SuggestedAction, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task symbol_find_implementations_errors_with_workspace_not_ready_while_loading()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.DelayedWithHierarchy(TimeSpan.FromMilliseconds(1000)));

            var open = await fx.Client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = solution });
            Assert.True(open.IsError is not true);

            var ghost = SymbolHandle.Create(
                LanguageAdapters.CSharpLanguage,
                Guid.NewGuid().ToString("D"),
                "SampleLib.IDrawable");

            var result = await fx.Client.CallToolAsync(
                "symbol_find_implementations",
                new Dictionary<string, object?> { ["handle"] = ghost.Format() });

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
    public async Task symbol_type_hierarchy_returns_base_types_then_interfaces()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithHierarchy());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveHandleAsync(fx, "SampleLib.SpecialCircle");

            var result = await fx.Client.CallToolAsync(
                "symbol_type_hierarchy",
                new Dictionary<string, object?> { ["handle"] = handle });

            Assert.True(result.IsError is not true);
            var body = InProcessMcpFixture.Deserialize<SymbolTypeHierarchyResultDto>(result);
            Assert.False(body.Truncated);

            var bases = body.Items.Where(i => i.Kind == "BaseType").Select(i => i.Summary.DisplayName).ToArray();
            Assert.Equal(["Circle", "Shape", "object"], bases);

            var ifaces = body.Items.Where(i => i.Kind == "Interface").Select(i => i.Summary.DisplayName).ToArray();
            Assert.Contains("IDrawable", ifaces);
            Assert.Contains("IWidget", ifaces);
            Assert.Equal(
                body.Items.TakeWhile(i => i.Kind == "BaseType").Count(),
                bases.Length);
            Assert.All(body.Items, i => Assert.False(string.IsNullOrWhiteSpace(i.Handle)));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task symbol_type_hierarchy_pages_with_epoch_cursor()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithHierarchy());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveHandleAsync(fx, "SampleLib.SpecialCircle");

            var page1 = await fx.Client.CallToolAsync(
                "symbol_type_hierarchy",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["limit"] = 2
                });

            Assert.True(page1.IsError is not true);
            var first = InProcessMcpFixture.Deserialize<SymbolTypeHierarchyResultDto>(page1);
            Assert.Equal(2, first.Items.Count);
            Assert.True(first.Truncated);
            Assert.False(string.IsNullOrWhiteSpace(first.NextCursor));

            var page2 = await fx.Client.CallToolAsync(
                "symbol_type_hierarchy",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["limit"] = 2,
                    ["cursor"] = first.NextCursor
                });

            Assert.True(page2.IsError is not true);
            var second = InProcessMcpFixture.Deserialize<SymbolTypeHierarchyResultDto>(page2);
            Assert.NotEmpty(second.Items);
            Assert.DoesNotContain(second.Items, m => first.Items.Any(f => f.Handle == m.Handle && f.Kind == m.Kind));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task symbol_type_hierarchy_rejects_stale_cursor_and_non_type_handle()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithHierarchy());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var typeHandle = await ResolveHandleAsync(fx, "SampleLib.Circle");
            var stale = MemberPageCursor.Encode(epoch: 999, offset: 0, tool: "symbol_type_hierarchy", queryId: typeHandle);

            var staleResult = await fx.Client.CallToolAsync(
                "symbol_type_hierarchy",
                new Dictionary<string, object?>
                {
                    ["handle"] = typeHandle,
                    ["cursor"] = stale
                });

            Assert.True(staleResult.IsError is true);
            var staleBody = InProcessMcpFixture.Deserialize<PolicyErrorDto>(staleResult);
            Assert.Equal(PolicyErrorCodes.StaleCursor, staleBody.Error);
            Assert.Contains("symbol_type_hierarchy", staleBody.SuggestedAction, StringComparison.OrdinalIgnoreCase);

            var memberHandle = await ResolveHandleAsync(fx, "SampleLib.IDrawable.Draw");
            var nonType = await fx.Client.CallToolAsync(
                "symbol_type_hierarchy",
                new Dictionary<string, object?> { ["handle"] = memberHandle });

            Assert.True(nonType.IsError is true);
            var nonTypeBody = InProcessMcpFixture.Deserialize<PolicyErrorDto>(nonType);
            Assert.Equal(PolicyErrorCodes.SymbolNotFound, nonTypeBody.Error);
            Assert.Contains("type", nonTypeBody.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task symbol_type_hierarchy_errors_with_workspace_not_ready_while_loading()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.DelayedWithHierarchy(TimeSpan.FromMilliseconds(1000)));

            var open = await fx.Client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = solution });
            Assert.True(open.IsError is not true);

            var ghost = SymbolHandle.Create(
                LanguageAdapters.CSharpLanguage,
                Guid.NewGuid().ToString("D"),
                "SampleLib.Circle");

            var result = await fx.Client.CallToolAsync(
                "symbol_type_hierarchy",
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
