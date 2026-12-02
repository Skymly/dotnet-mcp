using DotNetMcp.Core;
using DotNetMcp.FSharp;
using DotNetMcp.Server;
using Microsoft.CodeAnalysis;

namespace DotNetMcp.Tests;

/// <summary>
/// Issue #526 — F# handles reuse the cross-project finder contract: the default
/// scope is the defining project plus its transitive F# dependents, entireSolution
/// is every F# project, and C#/VB consumers are named but never searched.
/// </summary>
public class FsharpCrossProjectSeamTests
{
    [Fact]
    public async Task FsharpQuerySemantics_unscoped_ambiguous_fsharp_fallback_reports_both_projects()
    {
        var root = CreateTempDir("ambiguous-fsharp");
        try
        {
            var solution = await CreateSameNameSolutionAsync(root);
            Directory.CreateDirectory(Path.Combine(root, "Other"));
            await File.WriteAllTextAsync(Path.Combine(root, "Other", "Other.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            await File.WriteAllTextAsync(Path.Combine(root, "Other", "Other.cs"), "namespace Other; public class Marker { }");
            var slnx = await File.ReadAllTextAsync(solution);
            await File.WriteAllTextAsync(solution, slnx.Replace("</Solution>",
                "  <Project Path=\"Other/Other.csproj\" />\n</Solution>", StringComparison.Ordinal));
            await BuildAsync(solution);
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), solutionLoader: null,
                softBudgetOptions: new SoftBudgetOptions { SingleProjectCompile = TimeSpan.FromSeconds(30) });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution, WorkspaceReady.MsBuildTimeout);
            var ids = await ProjectIdsAsync(fx);
            var result = await fx.Client.CallToolAsync("symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "Shared.Api.work" });
            Assert.True(result.IsError is true, InProcessMcpFixture.TextOf(result));
            var error = InProcessMcpFixture.TextOf(result);
            Assert.Contains("SymbolAmbiguous", error, StringComparison.Ordinal);
            Assert.Contains(ids["Alpha"], error, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(ids["Beta"], error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task same_named_independent_fsharp_projects_do_not_share_references()
    {
        var root = CreateTempDir("identity");
        try
        {
            var solution = await CreateSameNameSolutionAsync(root);
            await BuildAsync(solution);
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), solutionLoader: null);
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution, WorkspaceReady.MsBuildTimeout)
                .WaitAsync(WorkspaceReady.MsBuildTimeout);
            var ids = await ProjectIdsAsync(fx).WaitAsync(WorkspaceReady.DefaultTimeout);
            var handle = await ResolveHandleAsync(fx, "Shared.Api.work", ids["Alpha"])
                .WaitAsync(WorkspaceReady.DefaultTimeout);

            var references = await fx.Client.CallToolAsync("symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = handle, ["entireSolution"] = true })
                .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
            Assert.True(references.IsError is not true, InProcessMcpFixture.TextOf(references));
            var items = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(references).Items;
            Assert.Equal(2, items.Count);
            var definition = Assert.Single(items, item => item.ProjectId == ids["Alpha"] &&
                item.Kind == ReferenceLocationKind.Definition);
            Assert.Equal(Path.Combine(root, "Alpha", "Api.fs"), definition.FilePath);
            Assert.Equal(2, definition.Line);
            Assert.Equal(5, definition.Column);
            Assert.DoesNotContain(items, item => item.ProjectId == ids["Beta"]);
            var use = Assert.Single(items, item => item.ProjectId == ids["Client"]);
            Assert.Equal(Path.Combine(root, "Client", "Use.fs"), use.FilePath);
            Assert.Equal(2, use.Line);
            Assert.Equal(25, use.Column);
            Assert.Equal(29, use.EndColumn);

            var at = await fx.Client.CallToolAsync("symbol_resolve_at",
                new Dictionary<string, object?>
                {
                    ["path"] = use.FilePath,
                    ["line"] = use.Line,
                    ["column"] = use.Column,
                    ["projectId"] = ids["Client"]
                }).AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
            Assert.True(at.IsError is not true, InProcessMcpFixture.TextOf(at));
            var resolved = InProcessMcpFixture.Deserialize<SymbolResolveAtResultDto>(at);
            Assert.Equal(handle, resolved.Handle);
            Assert.Equal(use.Line, resolved.Matched.Line);
            Assert.Equal(use.Column, resolved.Matched.Column);
            Assert.Equal(use.EndColumn, resolved.Matched.EndColumn);
            Assert.Equal("work", resolved.Matched.Text);
            Assert.Equal(SymbolResolveFrom.Reference, resolved.ResolvedFrom);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task fsharp_metadata_output_reference_resolves_definition_owner_and_default_references()
    {
        var root = CreateTempDir("metadata-owner");
        try
        {
            var solution = await CreateSameNameSolutionAsync(root);
            var alphaProject = Path.Combine(root, "Alpha", "Alpha.fsproj");
            var alphaProjectText = await File.ReadAllTextAsync(alphaProject);
            await File.WriteAllTextAsync(alphaProject, alphaProjectText.Replace(
                "<TargetFramework>net10.0</TargetFramework>",
                "<TargetFramework>net10.0</TargetFramework><AssemblyName>ActualAlpha</AssemblyName>",
                StringComparison.Ordinal));
            await File.WriteAllTextAsync(Path.Combine(root, "Client", "Client.fsproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <Compile Include="Use.fs" />
                    <Reference Include="ActualAlpha"><HintPath>../Alpha/bin/Release/net10.0/ActualAlpha.dll</HintPath></Reference>
                  </ItemGroup>
                </Project>
                """);
            await BuildAsync(alphaProject);
            await BuildAsync(solution);
            await BuildAsync(alphaProject, "Debug");
            var releaseOutput = Path.Combine(root, "Alpha", "bin", "Release", "net10.0", "ActualAlpha.dll");
            var debugOutput = Path.Combine(root, "Alpha", "bin", "Debug", "net10.0", "ActualAlpha.dll");
            File.SetLastWriteTimeUtc(releaseOutput, DateTime.UtcNow.AddMinutes(-2));
            File.SetLastWriteTimeUtc(debugOutput, DateTime.UtcNow.AddMinutes(-1));
            Assert.True(File.GetLastWriteTimeUtc(debugOutput) > File.GetLastWriteTimeUtc(releaseOutput));
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), solutionLoader: null);
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution, WorkspaceReady.MsBuildTimeout)
                .WaitAsync(WorkspaceReady.MsBuildTimeout);
            var ids = await ProjectIdsAsync(fx).WaitAsync(WorkspaceReady.DefaultTimeout);
            var handle = await ResolveHandleAsync(fx, "Shared.Api.work", ids["Alpha"])
                .WaitAsync(WorkspaceReady.DefaultTimeout);
            var references = await fx.Client.CallToolAsync("symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = handle })
                .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
            Assert.True(references.IsError is not true, InProcessMcpFixture.TextOf(references));
            var items = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(references).Items;
            Assert.DoesNotContain(items, item => item.ProjectId == ids["Beta"]);
            var use = Assert.Single(items, item => item.ProjectId == ids["Client"]);
            var at = await fx.Client.CallToolAsync("symbol_resolve_at",
                new Dictionary<string, object?>
                {
                    ["path"] = use.FilePath,
                    ["line"] = use.Line,
                    ["column"] = use.Column,
                    ["projectId"] = ids["Client"]
                }).AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
            Assert.True(at.IsError is not true, InProcessMcpFixture.TextOf(at));
            var resolved = InProcessMcpFixture.Deserialize<SymbolResolveAtResultDto>(at);
            Assert.Equal(handle, resolved.Handle);
            Assert.Equal(use.Line, resolved.Matched.Line);
            Assert.Equal(use.Column, resolved.Matched.Column);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task linked_fsharp_file_requires_project_for_incompatible_bindings()
    {
        var root = CreateTempDir("linked-views");
        try
        {
            var solution = await CreateSameNameSolutionAsync(root);
            await BuildAsync(solution);
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), solutionLoader: null);
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution, WorkspaceReady.MsBuildTimeout)
                .WaitAsync(WorkspaceReady.MsBuildTimeout);
            var ids = await ProjectIdsAsync(fx).WaitAsync(WorkspaceReady.DefaultTimeout);
            var path = Path.Combine(root, "Shared", "Linked.fs");
            async Task<SymbolResolveAtResultDto> ResolveAsync(string id)
            {
                var result = await fx.Client.CallToolAsync("symbol_resolve_at",
                    new Dictionary<string, object?> { ["path"] = path, ["line"] = 7, ["column"] = 13, ["projectId"] = id })
                    .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
                Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
                return InProcessMcpFixture.Deserialize<SymbolResolveAtResultDto>(result);
            }

            var alpha = await ResolveAsync(ids["Alpha"]);
            var beta = await ResolveAsync(ids["Beta"]);
            Assert.NotEqual(alpha.Handle, beta.Handle);
            Assert.Equal(ids["Alpha"], alpha.Summary.ProjectId);
            Assert.Equal(ids["Beta"], beta.Summary.ProjectId);

            var unscoped = await fx.Client.CallToolAsync("symbol_resolve_at",
                new Dictionary<string, object?> { ["path"] = path, ["line"] = 7, ["column"] = 13 })
                .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
            Assert.True(unscoped.IsError is true, InProcessMcpFixture.TextOf(unscoped));
            var error = InProcessMcpFixture.Deserialize<PolicyErrorDto>(unscoped);
            Assert.Equal(PolicyErrorCodes.SymbolAmbiguous, error.Error);
            Assert.Contains(ids["Alpha"], error.Message, StringComparison.Ordinal);
            Assert.Contains(ids["Beta"], error.Message, StringComparison.Ordinal);

            var references = await fx.Client.CallToolAsync("symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = alpha.Handle, ["entireSolution"] = true })
                .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
            Assert.True(references.IsError is not true, InProcessMcpFixture.TextOf(references));
            var items = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(references).Items;
            Assert.DoesNotContain(items, item => item.ProjectId == ids["Beta"]);
            var sameHandle = await ResolveHandleAsync(fx, "Shared.Linked.same", ids["Alpha"])
                .WaitAsync(WorkspaceReady.DefaultTimeout);
            var sameReferences = await fx.Client.CallToolAsync("symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = sameHandle, ["entireSolution"] = true })
                .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
            Assert.True(sameReferences.IsError is not true, InProcessMcpFixture.TextOf(sameReferences));
            var sameItems = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(sameReferences).Items;
            Assert.Contains(sameItems, item => item.ProjectId == ids["Alpha"]);
            Assert.DoesNotContain(sameItems, item => item.ProjectId == ids["Beta"]);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task linked_interface_implementations_respect_the_defining_project()
    {
        var root = CreateTempDir("linked-implementations");
        try
        {
            var solution = await CreateSameNameSolutionAsync(root);
            await File.AppendAllTextAsync(Path.Combine(root, "Shared", "Linked.fs"), """

                type IFlag = abstract Check : unit -> int
                type FlagWorker() =
                    interface IFlag with
                        member _.Check() = 1

                """);
            await File.WriteAllTextAsync(Path.Combine(root, "Client", "Client.fsproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <Compile Include="../Shared/Linked.fs" Link="Linked.fs" />
                    <Compile Include="Use.fs" />
                    <ProjectReference Include="../Alpha/Alpha.fsproj" />
                  </ItemGroup>
                </Project>
                """);
            await BuildAsync(solution);
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), solutionLoader: null);
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution, WorkspaceReady.MsBuildTimeout)
                .WaitAsync(WorkspaceReady.MsBuildTimeout);
            var ids = await ProjectIdsAsync(fx).WaitAsync(WorkspaceReady.DefaultTimeout);

            foreach (var name in new[] { "Shared.Linked.IFlag", "Shared.Linked.IFlag.Check" })
            {
                var handle = await ResolveHandleAsync(fx, name, ids["Alpha"]).WaitAsync(WorkspaceReady.DefaultTimeout);
                var result = await fx.Client.CallToolAsync("symbol_find_implementations",
                    new Dictionary<string, object?> { ["handle"] = handle })
                    .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
                Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
                var implementations = InProcessMcpFixture.Deserialize<SymbolFindImplementationsResultDto>(result).Items;
                var implementation = Assert.Single(implementations);
                Assert.Equal(ids["Alpha"], implementation.Summary.ProjectId);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task record_fields_and_union_cases_have_rebindable_handles_and_real_uses()
    {
        var root = CreateTempDir("data-members");
        try
        {
            var solution = await CreateSameNameSolutionAsync(root);
            var sourcePath = Path.Combine(root, "Alpha", "Api.fs");
            await File.AppendAllTextAsync(sourcePath, """
                type Pair = { First:int; Second:string }
                type Choice = Left of int | Right of string
                let first (pair:Pair) = pair.First
                let second (pair:Pair) = pair.Second
                let left = Left 1
                let right = Right "a"

                """);
            await BuildAsync(solution);
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), solutionLoader: null);
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution, WorkspaceReady.MsBuildTimeout)
                .WaitAsync(WorkspaceReady.MsBuildTimeout);
            var ids = await ProjectIdsAsync(fx).WaitAsync(WorkspaceReady.DefaultTimeout);
            var lines = await File.ReadAllLinesAsync(sourcePath);

            foreach (var (type, name, kind, useLine) in new[]
            {
                ("Pair", "First", "Field", "let first "),
                ("Pair", "Second", "Field", "let second "),
                ("Choice", "Left", "UnionCase", "let left "),
                ("Choice", "Right", "UnionCase", "let right ")
            })
            {
                var typeHandle = await ResolveHandleAsync(fx, $"Shared.Api.{type}", ids["Alpha"])
                    .WaitAsync(WorkspaceReady.DefaultTimeout);
                var members = await fx.Client.CallToolAsync("symbol_members",
                    new Dictionary<string, object?> { ["handle"] = typeHandle })
                    .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
                Assert.True(members.IsError is not true, InProcessMcpFixture.TextOf(members));
                var member = Assert.Single(InProcessMcpFixture.Deserialize<SymbolMembersResultDto>(members).Items,
                    item => item.Summary.DisplayName == name);
                Assert.Equal(kind, member.Summary.Kind);
                Assert.Equal(member.Handle,
                    await ResolveHandleAsync(fx, $"Shared.Api.{type}.{name}", ids["Alpha"])
                        .WaitAsync(WorkspaceReady.DefaultTimeout));

                var definition = await fx.Client.CallToolAsync("symbol_goto_definition",
                    new Dictionary<string, object?> { ["handle"] = member.Handle })
                    .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
                Assert.True(definition.IsError is not true, InProcessMcpFixture.TextOf(definition));
                var location = Assert.Single(InProcessMcpFixture.Deserialize<SymbolDefinitionResultDto>(definition).Locations);
                Assert.Equal(sourcePath, location.FilePath);
                Assert.NotNull(location.Line);
                Assert.Contains(name, lines[location.Line!.Value - 1], StringComparison.Ordinal);

                var index = Array.FindIndex(lines, line => line.StartsWith(useLine, StringComparison.Ordinal));
                Assert.True(index >= 0);
                var column = lines[index].LastIndexOf(name, StringComparison.Ordinal) + 1;
                Assert.True(column > 0);
                var at = await fx.Client.CallToolAsync("symbol_resolve_at",
                    new Dictionary<string, object?>
                    {
                        ["path"] = sourcePath,
                        ["line"] = index + 1,
                        ["column"] = column,
                        ["projectId"] = ids["Alpha"]
                    }).AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
                Assert.True(at.IsError is not true, InProcessMcpFixture.TextOf(at));
                Assert.Equal(member.Handle, InProcessMcpFixture.Deserialize<SymbolResolveAtResultDto>(at).Handle);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task fsharp_implementation_queries_match_checked_overloaded_slots_and_inherited_types()
    {
        var root = CreateTempDir("slots");
        try
        {
            var solution = await CreateSameNameSolutionAsync(root);
            var sourcePath = Path.Combine(root, "Alpha", "Api.fs");
            await File.AppendAllTextAsync(sourcePath, """
                type IWorker =
                    abstract Run : int -> int
                    abstract Run : string -> string
                type Worker() =
                    interface IWorker with
                        member _.Run(value:int) = value + 1
                        member _.Run(value:string) = value + "!"
                type Child() =
                    inherit Worker()
                type Unrelated() =
                    member _.Run(value:int) = value + 2
                [<AbstractClass>]
                type Shape() =
                    abstract Draw : int -> int
                type Circle() =
                    inherit Shape()
                    override _.Draw(value) = value + 1

                """);
            await BuildAsync(solution);
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), solutionLoader: null);
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution, WorkspaceReady.MsBuildTimeout)
                .WaitAsync(WorkspaceReady.MsBuildTimeout);
            var ids = await ProjectIdsAsync(fx).WaitAsync(WorkspaceReady.DefaultTimeout);
            var worker = await ResolveHandleAsync(fx, "Shared.Api.IWorker", ids["Alpha"])
                .WaitAsync(WorkspaceReady.DefaultTimeout);

            async Task<IReadOnlyList<ImplementationItemDto>> ImplementationsAsync(string handle)
            {
                var result = await fx.Client.CallToolAsync("symbol_find_implementations",
                    new Dictionary<string, object?> { ["handle"] = handle })
                    .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
                Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
                return InProcessMcpFixture.Deserialize<SymbolFindImplementationsResultDto>(result).Items;
            }

            var types = await ImplementationsAsync(worker);
            Assert.Equal(new[] { "Child", "Worker" },
                types.Select(item => item.Summary.DisplayName).Order(StringComparer.Ordinal).ToArray());

            var members = await fx.Client.CallToolAsync("symbol_members",
                new Dictionary<string, object?> { ["handle"] = worker })
                .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
            Assert.True(members.IsError is not true, InProcessMcpFixture.TextOf(members));
            var runs = InProcessMcpFixture.Deserialize<SymbolMembersResultDto>(members).Items
                .Where(item => item.Summary.DisplayName == "Run").ToArray();
            Assert.Equal(2, runs.Length);
            var sourceLines = await File.ReadAllLinesAsync(sourcePath);
            foreach (var type in new[] { "System.Int32", "System.String" })
            {
                var selected = Assert.Single(runs, item =>
                    SymbolHandle.TryParse(item.Handle, out var parsed, out _) &&
                    parsed!.SignatureQualifiedName.Contains(type, StringComparison.Ordinal));
                var slotDefinition = await fx.Client.CallToolAsync("symbol_goto_definition",
                    new Dictionary<string, object?> { ["handle"] = selected.Handle })
                    .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
                Assert.True(slotDefinition.IsError is not true, InProcessMcpFixture.TextOf(slotDefinition));
                var slotLocation = Assert.Single(InProcessMcpFixture.Deserialize<SymbolDefinitionResultDto>(slotDefinition).Locations);
                Assert.Equal(sourcePath, slotLocation.FilePath);
                Assert.Contains("abstract Run", sourceLines[slotLocation.Line!.Value - 1], StringComparison.Ordinal);
                var implementation = Assert.Single(await ImplementationsAsync(selected.Handle));
                Assert.Equal("Run", implementation.Summary.DisplayName);
                Assert.Contains("Worker", implementation.Summary.ContainingSymbol, StringComparison.Ordinal);
                var location = Assert.Single(implementation.Locations);
                Assert.Equal(sourcePath, location.FilePath);
                Assert.NotNull(location.Line);
                Assert.Contains(type == "System.Int32" ? "value:int" : "value:string",
                    sourceLines[location.Line!.Value - 1], StringComparison.Ordinal);
                var definition = await fx.Client.CallToolAsync("symbol_goto_definition",
                    new Dictionary<string, object?> { ["handle"] = implementation.Handle })
                    .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
                Assert.True(definition.IsError is not true, InProcessMcpFixture.TextOf(definition));
                Assert.Equal(sourcePath,
                    Assert.Single(InProcessMcpFixture.Deserialize<SymbolDefinitionResultDto>(definition).Locations).FilePath);
            }

            var draw = await ResolveHandleAsync(fx, "Shared.Api.Shape.Draw", ids["Alpha"])
                .WaitAsync(WorkspaceReady.DefaultTimeout);
            var overrideItem = Assert.Single(await ImplementationsAsync(draw));
            Assert.Equal("Draw", overrideItem.Summary.DisplayName);
            Assert.Contains("Circle", overrideItem.Summary.ContainingSymbol, StringComparison.Ordinal);
            var ordinary = await ResolveHandleAsync(fx, "Shared.Api.Unrelated.Run", ids["Alpha"])
                .WaitAsync(WorkspaceReady.DefaultTimeout);
            Assert.Empty(await ImplementationsAsync(ordinary));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task qualified_primed_identifier_rename_writes_both_projects_and_builds()
    {
        var root = CreateTempDir("primed-qualified");
        try
        {
            var solution = await CreateSameNameSolutionAsync(root);
            var alphaPath = Path.Combine(root, "Alpha", "Api.fs");
            var clientPath = Path.Combine(root, "Client", "Use.fs");
            await File.AppendAllTextAsync(alphaPath, "let count' () = 1\n");
            await File.AppendAllTextAsync(clientPath, "let countValue = Shared.Api.count'()\n");
            var alphaBefore = await File.ReadAllTextAsync(alphaPath);
            var clientBefore = await File.ReadAllTextAsync(clientPath);
            await BuildAsync(solution);
            await using (var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), solutionLoader: null))
            {
                await WorkspaceReady.OpenUntilReadyAsync(fx, solution, WorkspaceReady.MsBuildTimeout)
                    .WaitAsync(WorkspaceReady.MsBuildTimeout);
                var ids = await ProjectIdsAsync(fx).WaitAsync(WorkspaceReady.DefaultTimeout);
                var handle = await ResolveHandleAsync(fx, "Shared.Api.count'", ids["Alpha"])
                    .WaitAsync(WorkspaceReady.DefaultTimeout);
                var preview = await fx.Client.CallToolAsync("symbol_preview_rename",
                    new Dictionary<string, object?> { ["handle"] = handle, ["newName"] = "amount'" })
                    .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
                Assert.True(preview.IsError is not true, InProcessMcpFixture.TextOf(preview));
                var draft = InProcessMcpFixture.Deserialize<SymbolPreviewRenameResultDto>(preview);
                Assert.Equal(new[] { alphaPath, clientPath }, draft.Documents.Select(document => document.Path)
                    .Order(StringComparer.Ordinal).ToArray());
                var apply = await fx.Client.CallToolAsync("symbol_apply_rename",
                    new Dictionary<string, object?> { ["previewId"] = draft.PreviewId })
                    .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
                Assert.True(apply.IsError is not true, InProcessMcpFixture.TextOf(apply));
            }
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(alphaBefore.Replace("count'", "amount'", StringComparison.Ordinal)),
                await File.ReadAllBytesAsync(alphaPath));
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(clientBefore.Replace("count'", "amount'", StringComparison.Ordinal)),
                await File.ReadAllBytesAsync(clientPath));
            await BuildAsync(solution);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task operator_and_active_pattern_are_not_renamed_as_identifiers()
    {
        var root = CreateTempDir("non-identifiers");
        try
        {
            var solution = await CreateSameNameSolutionAsync(root);
            var sourcePath = Path.Combine(root, "Alpha", "Api.fs");
            await File.AppendAllTextAsync(sourcePath, """
                let (+!) a b = a + b
                let (|Positive|Negative|) value = if value > 0 then Positive else Negative
                let total = 1 +! 2

                """);
            var before = await File.ReadAllBytesAsync(sourcePath);
            await BuildAsync(solution);
            await using (var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), solutionLoader: null))
            {
                await WorkspaceReady.OpenUntilReadyAsync(fx, solution, WorkspaceReady.MsBuildTimeout)
                    .WaitAsync(WorkspaceReady.MsBuildTimeout);
                var ids = await ProjectIdsAsync(fx).WaitAsync(WorkspaceReady.DefaultTimeout);
                var lines = await File.ReadAllLinesAsync(sourcePath);
                foreach (var (prefix, token) in new[]
                {
                    ("let (+!)", "+!"), ("let (|Positive|Negative|)", "Positive")
                })
                {
                    var index = Array.FindIndex(lines, line => line.StartsWith(prefix, StringComparison.Ordinal));
                    Assert.True(index >= 0);
                    var at = await fx.Client.CallToolAsync("symbol_resolve_at",
                        new Dictionary<string, object?>
                        {
                            ["path"] = sourcePath,
                            ["line"] = index + 1,
                            ["column"] = lines[index].IndexOf(token, StringComparison.Ordinal) + 1,
                            ["projectId"] = ids["Alpha"]
                        }).AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
                    if (at.IsError is true)
                    {
                        Assert.Equal(PolicyErrorCodes.SymbolNotAddressable,
                            InProcessMcpFixture.Deserialize<PolicyErrorDto>(at).Error);
                        continue;
                    }

                    var handle = InProcessMcpFixture.Deserialize<SymbolResolveAtResultDto>(at).Handle;
                    var preview = await fx.Client.CallToolAsync("symbol_preview_rename",
                        new Dictionary<string, object?> { ["handle"] = handle, ["newName"] = "changed" })
                        .AsTask().WaitAsync(WorkspaceReady.DefaultTimeout);
                    Assert.True(preview.IsError is true, InProcessMcpFixture.TextOf(preview));
                    Assert.Equal(PolicyErrorCodes.InvalidRenameName,
                        InProcessMcpFixture.Deserialize<PolicyErrorDto>(preview).Error);
                }
            }
            Assert.Equal(before, await File.ReadAllBytesAsync(sourcePath));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task fsharp_find_references_searches_transitive_fsharp_dependents()
    {
        var root = CreateTempDir("refs");
        var solution = Path.Combine(root, "Mixed.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithFsharpCrossProject(root));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var ids = await ProjectIdsAsync(fx);
            var handle = await ResolveHandleAsync(fx, "FsLib.Core.doubleThenBump", ids["FsLib"]);

            var refs = await fx.Client.CallToolAsync(
                "symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(refs.IsError is not true, InProcessMcpFixture.TextOf(refs));
            var body = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(refs);
            Assert.False(body.Truncated);

            Assert.Contains(body.Items, i =>
                i.Kind == ReferenceLocationKind.Definition &&
                i.ProjectId == ids["FsLib"] &&
                (i.FilePath ?? string.Empty).EndsWith("Library.fs", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(body.Items, i =>
                i.ProjectId == ids["FsApp"] &&
                (i.FilePath ?? string.Empty).EndsWith("Use.fs", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(body.Items, i =>
                i.ProjectId == ids["FsTop"] &&
                (i.FilePath ?? string.Empty).EndsWith("Top.fs", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(body.Items, i => i.ProjectId == ids["CsConsumer"]);
            Assert.DoesNotContain("C#/VB dependent projects were not searched", body.Message, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task fsharp_find_references_entire_solution_scans_all_fsharp_projects()
    {
        var root = CreateTempDir("entire");
        var solution = Path.Combine(root, "Mixed.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithFsharpCrossProject(root));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var ids = await ProjectIdsAsync(fx);
            var handle = await ResolveHandleAsync(fx, "FsLib.Core.doubleThenBump", ids["FsLib"]);

            var scoped = await fx.Client.CallToolAsync(
                "symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(scoped.IsError is not true, InProcessMcpFixture.TextOf(scoped));
            var scopedBody = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(scoped);

            var entire = await fx.Client.CallToolAsync(
                "symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = handle, ["entireSolution"] = true });
            Assert.True(entire.IsError is not true, InProcessMcpFixture.TextOf(entire));
            var entireBody = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(entire);

            Assert.False(entireBody.Truncated);
            // Both scopes find every real use; the wider scope only re-orders them,
            // because entireSolution sorts the project list alphabetically
            // (FsApp before FsLib) while the default scope walks the defining
            // project first. FsOnlyCs has no use of the symbol.
            Assert.Equal(
                scopedBody.Items.Select(SignatureOf).OrderBy(s => s, StringComparer.Ordinal),
                entireBody.Items.Select(SignatureOf).OrderBy(s => s, StringComparer.Ordinal));
            Assert.Equal(ids["FsApp"], entireBody.Items[0].ProjectId);
            Assert.Equal(ids["FsLib"], scopedBody.Items[0].ProjectId);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static string SignatureOf(ReferenceLocationItemDto item) =>
        $"{item.ProjectId}|{item.FilePath}|{item.Line}|{item.Column}|{item.Kind}";

    [Fact]
    public async Task fsharp_find_callers_searches_dependents_and_survives_parameter_definitions()
    {
        var root = CreateTempDir("callers");
        var solution = Path.Combine(root, "Mixed.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithFsharpCrossProject(root));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var ids = await ProjectIdsAsync(fx);
            var handle = await ResolveHandleAsync(fx, "FsLib.Core.doubleThenBump", ids["FsLib"]);

            var callers = await fx.Client.CallToolAsync(
                "symbol_find_callers",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(callers.IsError is not true, InProcessMcpFixture.TextOf(callers));
            var body = InProcessMcpFixture.Deserialize<SymbolFindCallersResultDto>(callers);

            // FsApp.Use.doubled and FsTop.Top.run call it directly; FsApp.Use.viaParam
            // is the S10 regression case — a parameter def-use must not intercept the
            // enclosing member and drop the caller.
            var names = body.Items.Select(i => i.CallerSummary.DisplayName).ToList();
            Assert.Contains("doubled", names);
            Assert.Contains("run", names);
            Assert.Contains("viaParam", names);
            Assert.Contains(body.Items, i => i.ProjectId == ids["FsApp"]);
            Assert.Contains(body.Items, i => i.ProjectId == ids["FsTop"]);
            Assert.DoesNotContain(body.Items, i => i.ProjectId == ids["CsConsumer"]);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task fsharp_find_implementations_finds_implementations_in_dependent_projects()
    {
        var root = CreateTempDir("impls");
        var solution = Path.Combine(root, "Mixed.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithFsharpCrossProject(root));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var ids = await ProjectIdsAsync(fx);
            var handle = await ResolveHandleAsync(fx, "FsLib.Core.IShape", ids["FsLib"]);

            var impls = await fx.Client.CallToolAsync(
                "symbol_find_implementations",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(impls.IsError is not true, InProcessMcpFixture.TextOf(impls));
            var body = InProcessMcpFixture.Deserialize<SymbolFindImplementationsResultDto>(impls);

            var coin = Assert.Single(body.Items, i => i.Summary.DisplayName == "Coin");
            Assert.Equal(ids["FsApp"], coin.Summary.ProjectId);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task fsharp_type_hierarchy_resolves_interfaces_from_referenced_projects()
    {
        var root = CreateTempDir("hier");
        var solution = Path.Combine(root, "Mixed.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithFsharpCrossProject(root));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var ids = await ProjectIdsAsync(fx);
            var handle = await ResolveHandleAsync(fx, "FsApp.Use.Coin", ids["FsApp"]);

            var hierarchy = await fx.Client.CallToolAsync(
                "symbol_type_hierarchy",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(hierarchy.IsError is not true, InProcessMcpFixture.TextOf(hierarchy));
            var body = InProcessMcpFixture.Deserialize<SymbolTypeHierarchyResultDto>(hierarchy);

            var shape = Assert.Single(body.Items, i => i.Summary.DisplayName == "IShape");
            Assert.Equal(HierarchyRelationKind.Interface, shape.Kind);
            Assert.Equal(ids["FsLib"], shape.Summary.ProjectId);
            Assert.DoesNotContain("outside the searched F# projects", body.Message, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task fsharp_results_name_unsearched_csharp_consumers()
    {
        var root = CreateTempDir("gap");
        var solution = Path.Combine(root, "Mixed.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithFsharpCrossProject(root));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var ids = await ProjectIdsAsync(fx);
            var handle = await ResolveHandleAsync(fx, "FsOnlyCs.Scaling.scale", ids["FsOnlyCs"]);

            var refs = await fx.Client.CallToolAsync(
                "symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(refs.IsError is not true, InProcessMcpFixture.TextOf(refs));
            var refsBody = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(refs);
            Assert.Contains(refsBody.Items, i => i.Kind == ReferenceLocationKind.Definition);
            Assert.Contains("CsConsumer", refsBody.Message, StringComparison.Ordinal);
            Assert.Contains("csharp", refsBody.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(refsBody.Items, i => i.ProjectId == ids["CsConsumer"]);

            var callers = await fx.Client.CallToolAsync(
                "symbol_find_callers",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(callers.IsError is not true, InProcessMcpFixture.TextOf(callers));
            var callersBody = InProcessMcpFixture.Deserialize<SymbolFindCallersResultDto>(callers);
            Assert.Contains("CsConsumer", callersBody.Message, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task fsharp_rename_preview_collects_edits_in_all_dependent_fsharp_projects()
    {
        var root = CreateTempDir("rename");
        var solution = Path.Combine(root, "Mixed.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithFsharpCrossProject(root));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var ids = await ProjectIdsAsync(fx);
            var handle = await ResolveHandleAsync(fx, "FsLib.Core.doubleThenBump", ids["FsLib"]);

            var preview = await fx.Client.CallToolAsync(
                "symbol_preview_rename",
                new Dictionary<string, object?> { ["handle"] = handle, ["newName"] = "bumpedTwice" });
            Assert.True(preview.IsError is not true, InProcessMcpFixture.TextOf(preview));
            var body = InProcessMcpFixture.Deserialize<SymbolPreviewRenameResultDto>(preview);

            Assert.Contains(body.Documents, d =>
                d.Path.EndsWith("Library.fs", StringComparison.OrdinalIgnoreCase) &&
                d.NewText.Contains("bumpedTwice", StringComparison.Ordinal));
            var appDoc = Assert.Single(body.Documents, d =>
                d.Path.EndsWith("Use.fs", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("FsLib.Core.bumpedTwice", appDoc.NewText, StringComparison.Ordinal);
            Assert.DoesNotContain("doubleThenBump", appDoc.NewText, StringComparison.Ordinal);
            var topDoc = Assert.Single(body.Documents, d =>
                d.Path.EndsWith("Top.fs", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("bumpedTwice", topDoc.NewText, StringComparison.Ordinal);
            Assert.DoesNotContain(body.Documents, d =>
                d.Path.EndsWith("Use.cs", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task fsharp_rename_still_refuses_visible_symbol_with_csharp_dependents()
    {
        var root = CreateTempDir("refuse");
        var solution = Path.Combine(root, "Mixed.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithFsharpCrossProject(root));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var ids = await ProjectIdsAsync(fx);
            var handle = await ResolveHandleAsync(fx, "FsOnlyCs.Scaling.scale", ids["FsOnlyCs"]);

            var preview = await fx.Client.CallToolAsync(
                "symbol_preview_rename",
                new Dictionary<string, object?> { ["handle"] = handle, ["newName"] = "rescale" });
            Assert.True(preview.IsError is true, InProcessMcpFixture.TextOf(preview));
            var error = InProcessMcpFixture.Deserialize<PolicyErrorDto>(preview);
            Assert.Equal(PolicyErrorCodes.FSharpCrossProjectRenameUnsupported, error.Error);
            Assert.Contains("CsConsumer", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task fsharp_zero_budget_truncates_at_project_stage_and_cursor_resumes()
    {
        var root = CreateTempDir("budget");
        try
        {
            var loaded = FakeSolutionLoader.CreateFsharpCrossProjectLoaded(root);
            var fsharp = new FSharpSymbolQueryService(new SoftBudgetOptions
            {
                FindRefsScoped = TimeSpan.Zero,
                FindRefsEntireSolution = TimeSpan.Zero
            });
            var service = new LanguageAdapters([new RoslynLanguageAdapter(new GeneratorQueryService()), fsharp]);
            var snapshot = WorkspaceSession.CaptureFSharpSnapshot(loaded.Solution, epoch: 1, TrustedRoots.Create([root]));
            using var session = new WorkspaceSession(loaded, epoch: 1, fsharpSnapshot: snapshot);

            var lib = loaded.Solution.Projects.Single(p => p.Name == "FsLib");
            var (resolved, resolveError) = await service.ResolveByNameAsync(
                session,
                "FsLib.Core.doubleThenBump",
                lib.Id.Id.ToString("D"));
            Assert.Null(resolveError);
            Assert.NotNull(resolved);

            var all = new List<ReferenceLocationItem>();
            string? cursor = null;
            var pages = 0;
            do
            {
                var (page, error) = await service.FindReferencesAsync(
                    session,
                    resolved!.Handle,
                    cursor: cursor,
                    softBudget: TimeSpan.Zero);
                Assert.Null(error);
                Assert.NotNull(page);
                all.AddRange(page!.Items);
                cursor = page.NextCursor;
                pages++;
                Assert.True(pages < 10, "Paging did not converge.");
            }
            while (cursor is not null);

            // Zero budget scans exactly one project per page, so the project-stage
            // cursor emits at least one page per scope project.
            Assert.True(pages >= 3, $"Expected one page per scope project, got {pages}.");
            var libId = lib.Id.Id.ToString("D");
            var appId = loaded.Solution.Projects.Single(p => p.Name == "FsApp").Id.Id.ToString("D");
            var topId = loaded.Solution.Projects.Single(p => p.Name == "FsTop").Id.Id.ToString("D");
            Assert.Contains(all, i => i.ProjectId == libId && i.Kind == ReferenceLocationKind.Definition);
            Assert.Contains(all, i => i.ProjectId == appId);
            Assert.Contains(all, i => i.ProjectId == topId);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task fsharp_find_callers_shares_the_project_stage_cursor_path()
    {
        var root = CreateTempDir("callbudget");
        try
        {
            var loaded = FakeSolutionLoader.CreateFsharpCrossProjectLoaded(root);
            var fsharp = new FSharpSymbolQueryService(new SoftBudgetOptions
            {
                FindRefsScoped = TimeSpan.Zero,
                FindRefsEntireSolution = TimeSpan.Zero
            });
            var service = new LanguageAdapters([new RoslynLanguageAdapter(new GeneratorQueryService()), fsharp]);
            var snapshot = WorkspaceSession.CaptureFSharpSnapshot(loaded.Solution, epoch: 1, TrustedRoots.Create([root]));
            using var session = new WorkspaceSession(loaded, epoch: 1, fsharpSnapshot: snapshot);

            var lib = loaded.Solution.Projects.Single(p => p.Name == "FsLib");
            var (resolved, resolveError) = await service.ResolveByNameAsync(
                session,
                "FsLib.Core.doubleThenBump",
                lib.Id.Id.ToString("D"));
            Assert.Null(resolveError);

            var (first, firstError) = await service.FindCallersAsync(
                session,
                resolved!.Handle,
                softBudget: TimeSpan.Zero);
            Assert.Null(firstError);
            Assert.NotNull(first);
            Assert.True(first!.Truncated);
            Assert.False(string.IsNullOrWhiteSpace(first.NextCursor));

            var all = new List<CallerLocationItem>(first.Items);
            string? cursor = first.NextCursor;
            var guard = 0;
            while (cursor is not null && guard++ < 10)
            {
                var (page, error) = await service.FindCallersAsync(
                    session,
                    resolved.Handle,
                    cursor: cursor,
                    softBudget: TimeSpan.Zero);
                Assert.Null(error);
                Assert.NotNull(page);
                all.AddRange(page!.Items);
                cursor = page.NextCursor;
            }

            Assert.Null(cursor);
            var names = all.Select(i => i.CallerSummary.DisplayName).ToList();
            Assert.Contains("doubled", names);
            Assert.Contains("run", names);
            Assert.Contains("viaParam", names);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static async Task<string> CreateSameNameSolutionAsync(string root)
    {
        foreach (var name in new[] { "Alpha", "Beta", "Client", "Shared" })
        {
            Directory.CreateDirectory(Path.Combine(root, name));
        }

        foreach (var name in new[] { "Alpha", "Beta" })
        {
            await File.WriteAllTextAsync(Path.Combine(root, name, name + ".fsproj"), $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><DefineConstants>{{name.ToUpperInvariant()}}</DefineConstants></PropertyGroup>
                  <ItemGroup><Compile Include="Api.fs" /><Compile Include="../Shared/Linked.fs" Link="Linked.fs" /></ItemGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(root, name, "Api.fs"),
                "module Shared.Api\nlet work () = 1\n");
        }

        await File.WriteAllTextAsync(Path.Combine(root, "Shared", "Linked.fs"), """
            module Shared.Linked
            #if ALPHA
            let selected (x:int) = x + 1
            #else
            let selected (x:string) = x + "!"
            #endif
            let value = selected
            let same (x:int) = x + 1
            let sameUse = same 1
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Client", "Client.fsproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="Use.fs" /></ItemGroup>
              <ItemGroup><ProjectReference Include="../Alpha/Alpha.fsproj" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Client", "Use.fs"),
            "module Client.Use\nlet result = Shared.Api.work()\n");
        var solution = Path.Combine(root, "Identity.slnx");
        await File.WriteAllTextAsync(solution, """
            <Solution>
              <Project Path="Alpha/Alpha.fsproj" />
              <Project Path="Beta/Beta.fsproj" />
              <Project Path="Client/Client.fsproj" />
            </Solution>
            """);
        return solution;
    }

    private static async Task BuildAsync(string path, string configuration = "Release")
    {
        var start = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "build", path, "-c", configuration, "--nologo", "--disable-build-servers", "-m:1" }
        };
        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(WorkspaceReady.MsBuildTimeout);
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        var output = await stdout.WaitAsync(WorkspaceReady.MsBuildTimeout);
        var errors = await stderr.WaitAsync(WorkspaceReady.MsBuildTimeout);
        Assert.True(process.ExitCode == 0, output + errors);
    }

    private static async Task<Dictionary<string, string>> ProjectIdsAsync(InProcessMcpFixture fx)
    {
        var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
        Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
        return InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list)
            .Projects
            .ToDictionary(p => p.Name, p => p.ProjectId, StringComparer.Ordinal);
    }

    private static async Task<string> ResolveHandleAsync(InProcessMcpFixture fx, string name, string projectId)
    {
        var result = await fx.Client.CallToolAsync(
            "symbol_resolve",
            new Dictionary<string, object?> { ["name"] = name, ["projectId"] = projectId });
        Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
        return InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(result).Handle;
    }

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), "dotnet-mcp-fsx-" + prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return PathPolicy.Normalize(dir);
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }
}
