using DotNetMcp.Core;
using DotNetMcp.Server;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;

namespace DotNetMcp.Tests;

/// <summary>
/// ADR-0001 Amendment 7: the position entry — filePath + line + column from
/// other tools feed symbol_resolve_at verbatim and produce the same
/// addressable-handle set symbol_resolve returns.
/// </summary>
public class SymbolResolveAtSeamTests
{
    [Fact]
    public async Task csharp_reference_to_vb_member_uses_vb_definition_handle()
    {
        var root = CreateTempDir("cross-language");
        var solution = Path.Combine(root, "App.slnx");
        var vb = Path.Combine(root, "Widget.vb");
        var cs = Path.Combine(root, "Consumer.cs");
        const string vbText = """
            Namespace VbLib
                Public Class Widget
                    Public Function Echo(value As Integer) As Integer
                        Return value
                    End Function
                End Class
                Public Class Base(Of T)
                End Class
                Public Interface IStore(Of T)
                End Interface
                Public Interface IService
                    Function Transform(value As Integer) As Integer
                End Interface
            End Namespace
            """;
        const string csText = "using VbLib; namespace CsLib; public class Consumer : Base<int>, IStore<string>, IService { public int Call(Widget w) => w.Echo(1); public int Transform(int value) => value; }\n";
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        await File.WriteAllTextAsync(vb, vbText);
        await File.WriteAllTextAsync(cs, csText);
        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                new FakeSolutionLoader(TimeSpan.Zero, () => CreateCrossLanguageGraph(root, vb, cs, vbText, csText)),
                new WorkspaceHostOptions { FileWatcher = new ManualWorkspaceFileWatcher() });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var (declLine, declCol) = PositionOf(vb, "Function Echo(value", "Echo");
            var (usageLine, usageCol) = PositionOf(cs, "w.Echo(1)", "Echo");
            var declaration = await ResolveAtAsync(fx, vb, declLine, declCol);
            var usage = await ResolveAtAsync(fx, cs, usageLine, usageCol);
            Assert.StartsWith("vb:", declaration.Handle, StringComparison.Ordinal);
            Assert.Equal(declaration.Handle, usage.Handle);
            Assert.Equal(declaration.Summary.ProjectId, usage.Summary.ProjectId);
            Assert.Equal((usageLine, usageCol), (usage.Matched.Line, usage.Matched.Column));
            await AssertSummaryRoundTripsAsync(fx, usage.Handle);
            var projects = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            Assert.True(projects.IsError is not true, InProcessMcpFixture.TextOf(projects));
            var csProject = Assert.Single(InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(projects).Projects,
                p => p.Name == "CsLib");
            var named = await fx.Client.CallToolAsync("symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "VbLib.Widget.Echo", ["projectId"] = csProject.ProjectId });
            Assert.True(named.IsError is not true, InProcessMcpFixture.TextOf(named));
            Assert.Equal(declaration.Handle, InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(named).Handle);
            var (baseLine, baseCol) = PositionOf(vb, "Class Base(Of T)", "Base");
            var (ifaceLine, ifaceCol) = PositionOf(vb, "Interface IStore(Of T)", "IStore");
            var baseDefinition = await ResolveAtAsync(fx, vb, baseLine, baseCol);
            var interfaceDefinition = await ResolveAtAsync(fx, vb, ifaceLine, ifaceCol);
            var (consumerLine, consumerCol) = PositionOf(cs, "class Consumer :", "Consumer");
            var consumer = await ResolveAtAsync(fx, cs, consumerLine, consumerCol);
            var hierarchy = await fx.Client.CallToolAsync("symbol_type_hierarchy",
                new Dictionary<string, object?> { ["handle"] = consumer.Handle });
            Assert.True(hierarchy.IsError is not true, InProcessMcpFixture.TextOf(hierarchy));
            var items = InProcessMcpFixture.Deserialize<SymbolTypeHierarchyResultDto>(hierarchy).Items;
            var baseItem = Assert.Single(items, item => item.Summary.DisplayName == "Base<int>");
            var interfaceItem = Assert.Single(items, item => item.Summary.DisplayName == "IStore<string>");
            Assert.Equal(baseDefinition.Handle, baseItem.Handle);
            Assert.Equal(interfaceDefinition.Handle, interfaceItem.Handle);
            await AssertSummaryRoundTripsAsync(fx, baseItem.Handle);
            await AssertSummaryRoundTripsAsync(fx, interfaceItem.Handle);
            var (serviceLine, serviceCol) = PositionOf(vb, "Function Transform(value As Integer)", "Transform");
            var serviceMethod = await ResolveAtAsync(fx, vb, serviceLine, serviceCol);
            var (implLine, implCol) = PositionOf(cs, "int Transform(int value)", "Transform");
            var implementation = await ResolveAtAsync(fx, cs, implLine, implCol);
            var implementations = await fx.Client.CallToolAsync("symbol_find_implementations",
                new Dictionary<string, object?> { ["handle"] = serviceMethod.Handle });
            Assert.True(implementations.IsError is not true, InProcessMcpFixture.TextOf(implementations));
            var implementationItems = InProcessMcpFixture.Deserialize<SymbolFindImplementationsResultDto>(implementations).Items;
            Assert.Equal(implementation.Handle, Assert.Single(implementationItems).Handle);
            var (callerLine, callerCol) = PositionOf(cs, "int Call(Widget w)", "Call");
            var caller = await ResolveAtAsync(fx, cs, callerLine, callerCol);
            var callers = await fx.Client.CallToolAsync("symbol_find_callers",
                new Dictionary<string, object?> { ["handle"] = declaration.Handle });
            Assert.True(callers.IsError is not true, InProcessMcpFixture.TextOf(callers));
            Assert.Equal(caller.Handle, Assert.Single(InProcessMcpFixture.Deserialize<SymbolFindCallersResultDto>(callers).Items).CallerHandle);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static LoadedSolution CreateCrossLanguageGraph(string root, string vb, string cs, string vbText, string csText)
    {
        var workspace = new AdhocWorkspace();
        var vbId = ProjectId.CreateNewId();
        var csId = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(vbId, VersionStamp.Create(),
            "VbLib", "VbLib", LanguageNames.VisualBasic, filePath: Path.Combine(root, "VbLib.vbproj")));
        solution = solution.AddProject(ProjectInfo.Create(csId, VersionStamp.Create(),
            "CsLib", "CsLib", LanguageNames.CSharp, filePath: Path.Combine(root, "CsLib.csproj")));
        solution = solution.WithProjectCompilationOptions(vbId, new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        solution = solution.WithProjectCompilationOptions(csId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        solution = solution.AddMetadataReference(vbId, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        solution = solution.AddMetadataReference(csId, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        solution = solution.AddDocument(DocumentId.CreateNewId(vbId), Path.GetFileName(vb), SourceText.From(vbText), filePath: vb);
        solution = solution.AddDocument(DocumentId.CreateNewId(csId), Path.GetFileName(cs), SourceText.From(csText), filePath: cs);
        solution = solution.AddProjectReference(csId, new ProjectReference(vbId));
        Assert.True(workspace.TryApplyChanges(solution));
        return new LoadedSolution(workspace, workspace.CurrentSolution, warnings: []);
    }

    [Fact]
    public async Task cross_project_reference_resolves_to_definition_owner_and_finds_all_references()
    {
        var root = CreateTempDir("owner");
        var solution = Path.Combine(root, "App.slnx");
        var lib = Path.Combine(root, "Lib.cs");
        var alpha = Path.Combine(root, "Alpha.cs");
        var beta = Path.Combine(root, "Beta.cs");
        const string libText = "namespace Lib; public class Widget { public void Method() { } }\n";
        const string alphaText = "using Lib; namespace Alpha; public class Consumer { public void Call(Widget w) => w.Method(); }\n";
        const string betaText = "using Lib; namespace Beta; public class Consumer { public void Call(Widget w) => w.Method(); }\n";
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        await File.WriteAllTextAsync(lib, libText);
        await File.WriteAllTextAsync(alpha, alphaText);
        await File.WriteAllTextAsync(beta, betaText);
        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                new FakeSolutionLoader(TimeSpan.Zero, () => CreateOwnerGraph(root, lib, alpha, beta, libText, alphaText, betaText)),
                new WorkspaceHostOptions { FileWatcher = new ManualWorkspaceFileWatcher() });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var (declLine, declCol) = PositionOf(lib, "void Method()", "Method");
            var (alphaLine, alphaCol) = PositionOf(alpha, "w.Method()", "Method");
            var (betaLine, betaCol) = PositionOf(beta, "w.Method()", "Method");
            var declaration = await ResolveAtAsync(fx, lib, declLine, declCol);
            var reference = await ResolveAtAsync(fx, alpha, alphaLine, alphaCol);
            Assert.Equal(declaration.Handle, reference.Handle);
            Assert.Equal(declaration.Summary.ProjectId, reference.Summary.ProjectId);
            Assert.Equal("Reference", reference.ResolvedFrom);
            Assert.Equal("Method", reference.Matched.Text);
            Assert.Equal((alphaLine, alphaCol, alphaLine, alphaCol + "Method".Length),
                (reference.Matched.Line, reference.Matched.Column, reference.Matched.EndLine, reference.Matched.EndColumn));
            var named = await fx.Client.CallToolAsync("symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "Lib.Widget.Method" });
            Assert.True(named.IsError is not true, InProcessMcpFixture.TextOf(named));
            Assert.Equal(declaration.Handle, InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(named).Handle);
            var projects = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            Assert.True(projects.IsError is not true, InProcessMcpFixture.TextOf(projects));
            var alphaProject = Assert.Single(InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(projects).Projects,
                p => p.Name == "Alpha");
            var scopedName = await fx.Client.CallToolAsync("symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "Lib.Widget.Method", ["projectId"] = alphaProject.ProjectId });
            Assert.True(scopedName.IsError is not true, InProcessMcpFixture.TextOf(scopedName));
            Assert.Equal(declaration.Handle, InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(scopedName).Handle);
            var refs = await fx.Client.CallToolAsync("symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = reference.Handle });
            Assert.True(refs.IsError is not true, InProcessMcpFixture.TextOf(refs));
            var items = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(refs).Items;
            Assert.Equal(
                new[] { (lib, declLine, declCol), (alpha, alphaLine, alphaCol), (beta, betaLine, betaCol) }.OrderBy(x => x.Item1).ToArray(),
                items.Select(x => (x.FilePath!, x.Line!.Value, x.Column!.Value)).OrderBy(x => x.Item1).ToArray());
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static LoadedSolution CreateOwnerGraph(
        string root, string lib, string alpha, string beta, string libText, string alphaText, string betaText)
    {
        var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;
        var ids = new[] { ProjectId.CreateNewId(), ProjectId.CreateNewId(), ProjectId.CreateNewId() };
        var files = new[] { lib, alpha, beta };
        var sources = new[] { libText, alphaText, betaText };
        var names = new[] { "Lib", "Alpha", "Beta" };
        for (var i = 0; i < ids.Length; i++)
        {
            solution = solution.AddProject(ProjectInfo.Create(ids[i], VersionStamp.Create(), names[i], names[i],
                LanguageNames.CSharp, filePath: Path.Combine(root, names[i] + ".csproj")));
            solution = solution.WithProjectCompilationOptions(ids[i], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            solution = solution.AddMetadataReference(ids[i], MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
            solution = solution.AddDocument(DocumentId.CreateNewId(ids[i]), Path.GetFileName(files[i]), SourceText.From(sources[i]), filePath: files[i]);
        }
        solution = solution.AddProjectReference(ids[1], new ProjectReference(ids[0]));
        solution = solution.AddProjectReference(ids[2], new ProjectReference(ids[0]));
        Assert.True(workspace.TryApplyChanges(solution));
        return new LoadedSolution(workspace, workspace.CurrentSolution, warnings: []);
    }

    [Fact]
    public async Task file_local_members_have_distinct_rebindable_handles_and_rename_only_the_selected_file()
    {
        var root = CreateTempDir("file-local");
        var project = Path.Combine(root, "App.csproj");
        var first = Path.Combine(root, "First.cs");
        var second = Path.Combine(root, "Second.cs");
        const string source = "namespace Normal;\nfile class EntityCache { public int Marker { get; set; } public class Inner { public int Nested { get; set; } } }\n";
        await File.WriteAllTextAsync(project, "<Project />");
        await File.WriteAllTextAsync(first, source);
        await File.WriteAllTextAsync(second, source);
        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                new FakeSolutionLoader(TimeSpan.Zero, () => CreateFileLocalLoaded(project, first, second, source)),
                new WorkspaceHostOptions { FileWatcher = new ManualWorkspaceFileWatcher() });
            await WorkspaceReady.OpenUntilReadyAsync(fx, project);
            var (line, col) = PositionOf(first, "public int Marker", "Marker");
            var a = await ResolveAtAsync(fx, first, line, col);
            var b = await ResolveAtAsync(fx, second, line, col);
            Assert.NotEqual(a.Handle, b.Handle);
            Assert.DoesNotContain(root, a.Handle, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(root, b.Handle, StringComparison.OrdinalIgnoreCase);
            Assert.True(SymbolHandle.TryParse(a.Handle, out var parsedA, out _));
            Assert.StartsWith("Normal.EntityCache.Marker|file:", parsedA!.SignatureQualifiedName, StringComparison.Ordinal);
            await AssertSummaryRoundTripsAsync(fx, a.Handle);
            await AssertSummaryRoundTripsAsync(fx, b.Handle);
            var (nestedLine, nestedCol) = PositionOf(first, "public int Nested", "Nested");
            var nestedA = await ResolveAtAsync(fx, first, nestedLine, nestedCol);
            var nestedB = await ResolveAtAsync(fx, second, nestedLine, nestedCol);
            Assert.NotEqual(nestedA.Handle, nestedB.Handle);
            await AssertSummaryRoundTripsAsync(fx, nestedA.Handle);
            await AssertSummaryRoundTripsAsync(fx, nestedB.Handle);
            foreach (var (handle, expected) in new[] { (a.Handle, first), (b.Handle, second) })
            {
                var definition = await fx.Client.CallToolAsync("symbol_goto_definition",
                    new Dictionary<string, object?> { ["handle"] = handle });
                Assert.True(definition.IsError is not true, InProcessMcpFixture.TextOf(definition));
                var location = Assert.Single(InProcessMcpFixture.Deserialize<SymbolDefinitionResultDto>(definition).Locations);
                Assert.Equal(expected, location.FilePath);
            }
            var epoch = fx.WorkspaceHost.CurrentEpoch;
            await File.WriteAllTextAsync(first, "// shifted\n" + source);
            var drift = fx.WorkspaceHost.CheckDrift();
            Assert.Equal(epoch + 1, drift.Epoch);
            Assert.Contains(drift.Drifted, d => d.Path == first && d.Repaired);
            var (shiftedLine, shiftedCol) = PositionOf(first, "public int Marker", "Marker");
            Assert.Equal(line + 1, shiftedLine);
            var shifted = await ResolveAtAsync(fx, first, shiftedLine, shiftedCol);
            Assert.Equal(a.Handle, shifted.Handle);
            var (shiftedNestedLine, shiftedNestedCol) = PositionOf(first, "public int Nested", "Nested");
            var shiftedNested = await ResolveAtAsync(fx, first, shiftedNestedLine, shiftedNestedCol);
            Assert.Equal(nestedA.Handle, shiftedNested.Handle);
            await AssertSummaryRoundTripsAsync(fx, a.Handle);
            await AssertSummaryRoundTripsAsync(fx, b.Handle);
            var before = await File.ReadAllBytesAsync(first);
            var ambiguous = await fx.Client.CallToolAsync("symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "Normal.EntityCache.Marker" });
            Assert.True(ambiguous.IsError is true, InProcessMcpFixture.TextOf(ambiguous));
            Assert.Equal(PolicyErrorCodes.SymbolAmbiguous, InProcessMcpFixture.Deserialize<PolicyErrorDto>(ambiguous).Error);
            var (typeLine, typeColumn) = PositionOf(first, "class EntityCache", "EntityCache");
            var type = await ResolveAtAsync(fx, first, typeLine, typeColumn);
            var typePreview = await fx.Client.CallToolAsync("symbol_preview_rename",
                new Dictionary<string, object?> { ["handle"] = type.Handle, ["newName"] = "ItemCache" });
            Assert.True(typePreview.IsError is not true, InProcessMcpFixture.TextOf(typePreview));
            Assert.Contains(a.Handle, InProcessMcpFixture.Deserialize<SymbolPreviewRenameResultDto>(typePreview).InvalidatedHandles);
            Assert.True(SymbolHandle.TryParse(b.Handle, out var parsed, out _));
            var oldHandle = SymbolHandle.Create(parsed!.Language, parsed.ProjectId, "Normal.EntityCache.Marker").Format();
            var oldSummary = await fx.Client.CallToolAsync("symbol_summary",
                new Dictionary<string, object?> { ["handle"] = oldHandle });
            Assert.True(oldSummary.IsError is true, InProcessMcpFixture.TextOf(oldSummary));
            Assert.Equal(PolicyErrorCodes.SymbolNotFound, InProcessMcpFixture.Deserialize<PolicyErrorDto>(oldSummary).Error);
            var preview = await fx.Client.CallToolAsync("symbol_preview_rename",
                new Dictionary<string, object?> { ["handle"] = b.Handle, ["newName"] = "Tag" });
            Assert.True(preview.IsError is not true, InProcessMcpFixture.TextOf(preview));
            var body = InProcessMcpFixture.Deserialize<SymbolPreviewRenameResultDto>(preview);
            Assert.Equal(second, Assert.Single(body.Documents).Path);
            var apply = await fx.Client.CallToolAsync("symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = body.PreviewId });
            Assert.True(apply.IsError is not true, InProcessMcpFixture.TextOf(apply));
            Assert.Equal(new[] { second }, InProcessMcpFixture.Deserialize<SymbolApplyRenameResultDto>(apply).WrittenPaths);
            Assert.Equal(before, await File.ReadAllBytesAsync(first));
            Assert.Equal(source.Replace("Marker", "Tag", StringComparison.Ordinal), await File.ReadAllTextAsync(second));
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static LoadedSolution CreateFileLocalLoaded(string projectPath, string first, string second, string source)
    {
        var workspace = new AdhocWorkspace();
        var project = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
            project, VersionStamp.Create(), "App", "App", LanguageNames.CSharp, filePath: projectPath));
        solution = solution.WithProjectParseOptions(project, new CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview));
        solution = solution.WithProjectCompilationOptions(project, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        solution = solution.AddMetadataReference(project, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        solution = solution.AddDocument(DocumentId.CreateNewId(project), Path.GetFileName(first), SourceText.From(source), filePath: first);
        solution = solution.AddDocument(DocumentId.CreateNewId(project), Path.GetFileName(second), SourceText.From(source), filePath: second);
        Assert.True(workspace.TryApplyChanges(solution));
        var compilation = workspace.CurrentSolution.GetProject(project)!.GetCompilationAsync().GetAwaiter().GetResult()!;
        Assert.DoesNotContain(compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        return new LoadedSolution(workspace, workspace.CurrentSolution, warnings: []);
    }

    // ------------------------------------------------------------------
    // C#: declarations, references, normalized positions
    // ------------------------------------------------------------------

    [Fact]
    public async Task csharp_declaration_and_reference_positions_resolve()
    {
        var root = CreateTempDir("cs");
        try
        {
            await using var fx = await OpenResolveAtFixtureAsync(root);
            var widgetPath = Path.Combine(root, "ResolveApp", "Widget.cs");

            var (declLine, declCol) = PositionOf(widgetPath, "public sealed class Widget", "Widget");
            var decl = await ResolveAtAsync(fx, widgetPath, declLine, declCol);
            Assert.Equal("Declaration", decl.ResolvedFrom);
            Assert.Equal("Widget", decl.Matched.Text);
            Assert.Equal("Widget", decl.Summary.DisplayName);
            Assert.Equal("NamedType", decl.Summary.Kind);
            await AssertSummaryRoundTripsAsync(fx, decl.Handle);

            var (refLine, refCol) = PositionOf(widgetPath, "var local = widget.Ping", "Ping");
            var reference = await ResolveAtAsync(fx, widgetPath, refLine, refCol);
            Assert.Equal("Reference", reference.ResolvedFrom);
            Assert.Equal("Ping", reference.Matched.Text);
            Assert.Equal("Ping", reference.Summary.DisplayName);
            await AssertSummaryRoundTripsAsync(fx, reference.Handle);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task csharp_normalized_positions_resolve_stable_handles()
    {
        var root = CreateTempDir("csnorm");
        try
        {
            await using var fx = await OpenResolveAtFixtureAsync(root);
            var widgetPath = Path.Combine(root, "ResolveApp", "Widget.cs");

            // `var` keyword → the inferred type.
            var (varLine, varCol) = PositionOf(widgetPath, "var w = new Widget()", "var");
            var varHit = await ResolveAtAsync(fx, widgetPath, varLine, varCol);
            Assert.Equal("Widget", varHit.Summary.DisplayName);
            Assert.Equal("var", varHit.Matched.Text);
            Assert.Equal("Reference", varHit.ResolvedFrom);

            // `new Widget()` type name → the named type.
            var (ctorLine, ctorCol) = PositionOf(widgetPath, "var w = new Widget()", "Widget");
            var ctorHit = await ResolveAtAsync(fx, widgetPath, ctorLine, ctorCol);
            Assert.Equal("Widget", ctorHit.Summary.DisplayName);
            Assert.Equal("Widget", ctorHit.Matched.Text);

            // Reduced extension method → method on the declaring type.
            var (twiceLine, twiceCol) = PositionOf(widgetPath, "var twice = w.Twice()", "Twice");
            var twiceHit = await ResolveAtAsync(fx, widgetPath, twiceLine, twiceCol);
            Assert.Equal("Twice", twiceHit.Summary.DisplayName);
            Assert.Equal("ResolveApp.WidgetExtensions", twiceHit.Summary.ContainingSymbol);

            // using alias declaration position → alias target.
            var (aliasLine, aliasCol) = PositionOf(widgetPath, "using AliasedWidget", "AliasedWidget");
            var aliasHit = await ResolveAtAsync(fx, widgetPath, aliasLine, aliasCol);
            Assert.Equal("Widget", aliasHit.Summary.DisplayName);
            Assert.Equal("AliasedWidget", aliasHit.Matched.Text);
            Assert.Equal("Declaration", aliasHit.ResolvedFrom);

            // using alias usage → alias target type.
            var (aliasUseLine, aliasUseCol) = PositionOf(widgetPath, "new AliasedWidget()", "AliasedWidget");
            var aliasUseHit = await ResolveAtAsync(fx, widgetPath, aliasUseLine, aliasUseCol);
            Assert.Equal("Widget", aliasUseHit.Summary.DisplayName);

            // Constructed generic List<int> → List<T> handle.
            var (listLine, listCol) = PositionOf(widgetPath, "private List<int> items", "List");
            var listHit = await ResolveAtAsync(fx, widgetPath, listLine, listCol);
            Assert.Equal("List<T>", listHit.Summary.DisplayName);
            Assert.Equal("System.Collections.Generic", listHit.Summary.ContainingSymbol);
            Assert.Equal(ctorHit.Summary.ProjectId, listHit.Summary.ProjectId);

            foreach (var hit in new[] { varHit, ctorHit, twiceHit, aliasHit, aliasUseHit, listHit })
            {
                await AssertSummaryRoundTripsAsync(fx, hit.Handle);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task csharp_local_and_parameter_positions_are_not_addressable()
    {
        var root = CreateTempDir("csnotaddr");
        try
        {
            await using var fx = await OpenResolveAtFixtureAsync(root);
            var widgetPath = Path.Combine(root, "ResolveApp", "Widget.cs");

            var (localLine, localCol) = PositionOf(widgetPath, "widget.Ping (local)", "local");
            var localError = await ResolveAtErrorAsync(fx, widgetPath, localLine, localCol);
            Assert.Equal(PolicyErrorCodes.SymbolNotAddressable, localError.Error);
            Assert.Contains("ResolveApp.Uses.Call", localError.Message, StringComparison.Ordinal);

            var (paramLine, paramCol) = PositionOf(widgetPath, "var local = widget.Ping", "widget");
            var paramError = await ResolveAtErrorAsync(fx, widgetPath, paramLine, paramCol);
            Assert.Equal(PolicyErrorCodes.SymbolNotAddressable, paramError.Error);
            Assert.Contains("ResolveApp.Uses.Call", paramError.Message, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task csharp_position_validation_and_left_token_fallback()
    {
        var root = CreateTempDir("csloc");
        try
        {
            await using var fx = await OpenResolveAtFixtureAsync(root);
            var widgetPath = Path.Combine(root, "ResolveApp", "Widget.cs");

            // Whitespace between `Ping` and `(` hits the identifier to its left.
            var (wsLine, wsCol) = PositionOf(widgetPath, "widget.Ping (local)", "Ping");
            var wsHit = await ResolveAtAsync(fx, widgetPath, wsLine, wsCol + 4);
            Assert.Equal("Ping", wsHit.Matched.Text);
            Assert.Equal("Ping", wsHit.Summary.DisplayName);

            // Column past the line end clamps and still resolves.
            var (eolLine, _) = PositionOf(widgetPath, "public sealed class Widget", "class");
            var eolHit = await ResolveAtAsync(fx, widgetPath, eolLine, 400);
            Assert.Equal("Widget", eolHit.Summary.DisplayName);
            Assert.Equal("Widget", eolHit.Matched.Text);

            // line = 0 / column = 0 / line beyond the document → InvalidPosition.
            var lineZero = await ResolveAtErrorAsync(fx, widgetPath, 0, 1);
            Assert.Equal(PolicyErrorCodes.InvalidPosition, lineZero.Error);
            var colZero = await ResolveAtErrorAsync(fx, widgetPath, 1, 0);
            Assert.Equal(PolicyErrorCodes.InvalidPosition, colZero.Error);
            var farLine = await ResolveAtErrorAsync(fx, widgetPath, 9999, 1);
            Assert.Equal(PolicyErrorCodes.InvalidPosition, farLine.Error);

            // A non-identifier token (=>) whose left neighbour is not an identifier.
            var (arrowLine, arrowCol) = PositionOf(widgetPath, "value) => value + 1", "=>");
            var arrowError = await ResolveAtErrorAsync(fx, widgetPath, arrowLine, arrowCol);
            Assert.Equal(PolicyErrorCodes.NoSymbolAtPosition, arrowError.Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task csharp_overload_candidates()
    {
        var root = CreateTempDir("cscand");
        try
        {
            await using var fx = await OpenResolveAtFixtureAsync(root);
            var widgetPath = Path.Combine(root, "ResolveApp", "Widget.cs");

            // Single remaining candidate → success + candidateReason.
            var (singleLine, singleCol) = PositionOf(widgetPath, "widget.Ping(1, 2)", "Ping");
            var single = await ResolveAtAsync(fx, widgetPath, singleLine, singleCol);
            Assert.Equal("Ping", single.Summary.DisplayName);
            Assert.False(string.IsNullOrEmpty(single.CandidateReason));
            await AssertSummaryRoundTripsAsync(fx, single.Handle);

            // Multiple candidates → SymbolAmbiguous listing the signatures.
            var (ambLine, ambCol) = PositionOf(widgetPath, "widget.Overload(1.5)", "Overload");
            var ambiguous = await ResolveAtErrorAsync(fx, widgetPath, ambLine, ambCol);
            Assert.Equal(PolicyErrorCodes.SymbolAmbiguous, ambiguous.Error);
            Assert.Contains("Overload", ambiguous.Message, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    // ------------------------------------------------------------------
    // Path / workspace gates
    // ------------------------------------------------------------------

    [Fact]
    public async Task resolve_at_gates_blank_untrusted_xaml_and_missing_documents()
    {
        var root = CreateTempDir("csgates");
        try
        {
            await using var fx = await OpenResolveAtFixtureAsync(root);
            var widgetPath = Path.Combine(root, "ResolveApp", "Widget.cs");
            var (line, col) = PositionOf(widgetPath, "public sealed class Widget", "Widget");

            var blank = await ResolveAtErrorAsync(fx, "", 1, 1);
            Assert.Equal(PolicyErrorCodes.InvalidWorkspacePath, blank.Error);

            var outside = await ResolveAtErrorAsync(
                fx, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "Elsewhere.cs"), 1, 1);
            Assert.Equal(PolicyErrorCodes.PathOutsideTrustedRoots, outside.Error);

            // With the wired XAML usage source (ADR-0006) .axaml positions route
            // through the usage index; an unindexed document has no covering
            // usage. The unwired-session refusal lives in XamlResolveAtTests.
            var axaml = await ResolveAtErrorAsync(fx, Path.Combine(root, "View.axaml"), 1, 1);
            Assert.Equal(PolicyErrorCodes.NoSymbolAtPosition, axaml.Error);

            var missing = await ResolveAtErrorAsync(fx, Path.Combine(root, "NotHere.cs"), 1, 1);
            Assert.Equal(PolicyErrorCodes.DocumentNotInWorkspace, missing.Error);

            var wrongProject = await ResolveAtErrorAsync(
                fx, widgetPath, line, col, Guid.NewGuid().ToString("D"));
            Assert.Equal(PolicyErrorCodes.DocumentNotInWorkspace, wrongProject.Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    // ------------------------------------------------------------------
    // Round-trips: other tools' positions feed symbol_resolve_at verbatim
    // ------------------------------------------------------------------

    [Fact]
    public async Task csharp_find_references_goto_definition_find_callers_feed_back()
    {
        var root = CreateTempDir("csround");
        try
        {
            await using var fx = await OpenResolveAtFixtureAsync(root);

            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projectId = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list)
                .Projects.Single().ProjectId;

            var resolved = await fx.Client.CallToolAsync("symbol_resolve", new Dictionary<string, object?>
            {
                ["name"] = "ResolveApp.Widget.Ping",
                ["projectId"] = projectId
            });
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;

            var references = await fx.Client.CallToolAsync("symbol_find_references", new Dictionary<string, object?>
            {
                ["handle"] = handle
            });
            var refItems = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(references).Items;
            foreach (var item in refItems.Where(i => i.Kind == "Reference"))
            {
                var refHit = await ResolveAtAsync(
                    fx, item.FilePath!, item.Line!.Value, item.Column!.Value);
                Assert.Equal(handle, refHit.Handle);
            }

            var definition = await fx.Client.CallToolAsync("symbol_goto_definition", new Dictionary<string, object?>
            {
                ["handle"] = handle
            });
            var defLoc = InProcessMcpFixture.Deserialize<SymbolDefinitionResultDto>(definition).Locations[0];
            var defHit = await ResolveAtAsync(fx, defLoc.FilePath!, defLoc.Line!.Value, defLoc.Column!.Value);
            Assert.Equal(handle, defHit.Handle);
            Assert.Equal("Declaration", defHit.ResolvedFrom);

            var callers = await fx.Client.CallToolAsync("symbol_find_callers", new Dictionary<string, object?>
            {
                ["handle"] = handle
            });
            var callerItems = InProcessMcpFixture.Deserialize<SymbolFindCallersResultDto>(callers).Items;
            Assert.NotEmpty(callerItems);
            foreach (var caller in callerItems)
            {
                var callerHit = await ResolveAtAsync(
                    fx, caller.FilePath!, caller.Line!.Value, caller.Column!.Value);
                Assert.Equal(handle, callerHit.Handle);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task csharp_project_diagnostics_positions_feed_back()
    {
        var root = CreateTempDir("csdiag");
        try
        {
            await using var fx = await OpenResolveAtFixtureAsync(root);

            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projectId = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list)
                .Projects.Single().ProjectId;

            var diagnostics = await fx.Client.CallToolAsync("project_diagnostics", new Dictionary<string, object?>
            {
                ["projectId"] = projectId
            });
            var items = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(diagnostics).Items;
            Assert.NotEmpty(items);

            var resolvedHandles = new List<string>();
            foreach (var item in items)
            {
                Assert.NotNull(item.FilePath);
                Assert.NotNull(item.Line);
                Assert.NotNull(item.Column);
                var result = await fx.Client.CallToolAsync("symbol_resolve_at", new Dictionary<string, object?>
                {
                    ["path"] = item.FilePath,
                    ["line"] = item.Line.Value,
                    ["column"] = item.Column.Value
                });
                if (result.IsError is true)
                {
                    // Diagnostics that land on non-identifier text (e.g. a literal
                    // argument) deterministically fail.
                    var error = InProcessMcpFixture.Deserialize<PolicyErrorDto>(result);
                    Assert.Contains(error.Error, new[]
                    {
                        PolicyErrorCodes.NoSymbolAtPosition,
                        PolicyErrorCodes.SymbolNotAddressable,
                        PolicyErrorCodes.SymbolAmbiguous
                    });
                    continue;
                }

                var hit = InProcessMcpFixture.Deserialize<SymbolResolveAtResultDto>(result);
                resolvedHandles.Add(hit.Handle);
                await AssertSummaryRoundTripsAsync(fx, hit.Handle);
            }

            // The identifier-landing warnings/errors resolve to real symbols.
            Assert.NotEmpty(resolvedHandles);
            Assert.Contains(resolvedHandles, h => h.Contains("neverAssigned", StringComparison.Ordinal));
            Assert.Contains(resolvedHandles, h => h.Contains("assignedNotUsed", StringComparison.Ordinal));
            Assert.Contains(resolvedHandles, h => h.Contains("Widget.Ping(int)", StringComparison.Ordinal));
        }
        finally
        {
            TryDelete(root);
        }
    }

    // ------------------------------------------------------------------
    // VB
    // ------------------------------------------------------------------

    [Fact]
    public async Task vb_declaration_reference_and_diagnostics_positions_resolve()
    {
        var root = CreateTempDir("vb");
        var projectDir = Path.Combine(root, "ResolveVb");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithResolveAtVbOnDisk(projectDir));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var widgetPath = Path.Combine(projectDir, "Widget.vb");
            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projectId = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list)
                .Projects.Single().ProjectId;

            var (declLine, declCol) = PositionOf(widgetPath, "Public Function Ping()", "Ping");
            var decl = await ResolveAtAsync(fx, widgetPath, declLine, declCol);
            Assert.Equal("Declaration", decl.ResolvedFrom);
            Assert.Equal("Ping", decl.Matched.Text);
            Assert.Equal("vb", decl.Summary.Language);
            await AssertSummaryRoundTripsAsync(fx, decl.Handle);

            var (refLine, refCol) = PositionOf(widgetPath, "New Widget().Ping()", "Ping");
            var reference = await ResolveAtAsync(fx, widgetPath, refLine, refCol);
            Assert.Equal("Reference", reference.ResolvedFrom);
            Assert.Equal(decl.Handle, reference.Handle);

            var (paramLine, paramCol) = PositionOf(widgetPath, "Return text", "text");
            var paramError = await ResolveAtErrorAsync(fx, widgetPath, paramLine, paramCol);
            Assert.Equal(PolicyErrorCodes.SymbolNotAddressable, paramError.Error);
            Assert.Contains("Widget.Echo", paramError.Message, StringComparison.Ordinal);

            // Diagnostics that land on identifiers (e.g. the implicit-shadowing
            // warning on `Ping` in SpecialWidget) resolve; rows landing on
            // expressions may fail deterministically.
            var diagnostics = await fx.Client.CallToolAsync("project_diagnostics", new Dictionary<string, object?>
            {
                ["projectId"] = projectId
            });
            var items = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(diagnostics).Items;
            Assert.NotEmpty(items);
            var diagHandles = new List<SymbolResolveAtResultDto>();
            foreach (var item in items)
            {
                var result = await fx.Client.CallToolAsync("symbol_resolve_at", new Dictionary<string, object?>
                {
                    ["path"] = item.FilePath,
                    ["line"] = item.Line,
                    ["column"] = item.Column
                });
                if (result.IsError is not true)
                {
                    var hit = InProcessMcpFixture.Deserialize<SymbolResolveAtResultDto>(result);
                    diagHandles.Add(hit);
                    await AssertSummaryRoundTripsAsync(fx, hit.Handle);
                }
            }

            Assert.Contains(diagHandles, h => h.Matched.Text == "Ping" && h.ResolvedFrom == "Declaration");

            // goto_definition output feeds back verbatim.
            var resolved = await fx.Client.CallToolAsync("symbol_resolve", new Dictionary<string, object?>
            {
                ["name"] = "Widget",
                ["projectId"] = projectId
            });
            var widgetHandle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;
            var definition = await fx.Client.CallToolAsync("symbol_goto_definition", new Dictionary<string, object?>
            {
                ["handle"] = widgetHandle
            });
            var defLoc = InProcessMcpFixture.Deserialize<SymbolDefinitionResultDto>(definition).Locations[0];
            var defHit = await ResolveAtAsync(fx, defLoc.FilePath!, defLoc.Line!.Value, defLoc.Column!.Value);
            Assert.Equal(widgetHandle, defHit.Handle);
        }
        finally
        {
            TryDelete(root);
        }
    }

    // ------------------------------------------------------------------
    // F#
    // ------------------------------------------------------------------

    [Fact]
    public async Task fsharp_declaration_reference_and_locals_resolve_or_fail_cleanly()
    {
        var root = CreateTempDir("fs");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithResolveAtFsharp(root));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var widgetPath = Path.Combine(root, "ResolveFs", "Widget.fs");
            var usesPath = Path.Combine(root, "ResolveFs", "Uses.fs");

            // `let ping ...` declaration → member handle in the catalog's signature form.
            var decl = await ResolveAtAsync(fx, widgetPath, 3, 5);
            Assert.Equal("Declaration", decl.ResolvedFrom);
            Assert.Equal("ping", decl.Matched.Text);
            Assert.Equal("fsharp", decl.Summary.Language);
            Assert.StartsWith("fsharp:", decl.Handle, StringComparison.Ordinal);
            await AssertSummaryRoundTripsAsync(fx, decl.Handle);

            // `Widget.ping local` reference — position inside `ping` resolves the member.
            var pingColumn = ColumnInLine(usesPath, "Widget.ping local", "ping");
            var reference = await ResolveAtAsync(fx, usesPath, 5, pingColumn);
            Assert.Equal("Reference", reference.ResolvedFrom);
            Assert.Equal(decl.Handle, reference.Handle);

            // `Widget` position resolves the module/entity catalog item.
            var widgetColumn = ColumnInLine(usesPath, "Widget.ping local", "Widget");
            var entity = await ResolveAtAsync(fx, usesPath, 5, widgetColumn);
            Assert.Equal("fsharp", entity.Summary.Language);
            await AssertSummaryRoundTripsAsync(fx, entity.Handle);

            // Inner `let local` and parameter `seed` are not addressable.
            var local = await ResolveAtErrorAsync(fx, usesPath, 4, ColumnInLine(usesPath, "let local", "local"));
            Assert.Equal(PolicyErrorCodes.SymbolNotAddressable, local.Error);
            Assert.Contains("ResolveFs.Uses.go", local.Message, StringComparison.Ordinal);

            var seed = await ResolveAtErrorAsync(fx, usesPath, 4, ColumnInLine(usesPath, "seed + 1", "seed"));
            Assert.Equal(PolicyErrorCodes.SymbolNotAddressable, seed.Error);
            Assert.Contains("ResolveFs.Uses.go", seed.Message, StringComparison.Ordinal);

            // `let go` declaration resolves its own member handle.
            var goDecl = await ResolveAtAsync(fx, usesPath, 3, ColumnInLine(usesPath, "let go", "go"));
            Assert.Equal("Declaration", goDecl.ResolvedFrom);
            Assert.Contains("ResolveFs.Uses.go", goDecl.Handle, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task fsharp_diagnostics_position_feeds_back()
    {
        var root = CreateTempDir("fsdiag");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithResolveAtFsharp(root));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projectId = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list)
                .Projects.Single().ProjectId;

            var diagnostics = await fx.Client.CallToolAsync("project_diagnostics", new Dictionary<string, object?>
            {
                ["projectId"] = projectId
            });
            var items = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(diagnostics).Items;
            Assert.NotEmpty(items);
            foreach (var item in items)
            {
                var result = await fx.Client.CallToolAsync("symbol_resolve_at", new Dictionary<string, object?>
                {
                    ["path"] = item.FilePath,
                    ["line"] = item.Line,
                    ["column"] = item.Column
                });
                Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
                var hit = InProcessMcpFixture.Deserialize<SymbolResolveAtResultDto>(result);
                await AssertSummaryRoundTripsAsync(fx, hit.Handle);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    // ------------------------------------------------------------------
    // Source-generated documents + multi-TFM shared files
    // ------------------------------------------------------------------

    [Fact]
    public async Task generated_document_position_resolves_and_attributes_generator()
    {
        var root = CreateTempDir("gen");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root),
                FakeSolutionLoader.ImmediateWithGenerators(Path.Combine(root, "GeneratorHost.csproj")));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var resolved = await fx.Client.CallToolAsync("symbol_resolve", new Dictionary<string, object?>
            {
                ["name"] = "SampleApp.Generated.CustomMarker"
            });
            var expected = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;

            var definition = await fx.Client.CallToolAsync("symbol_goto_definition", new Dictionary<string, object?>
            {
                ["handle"] = expected
            });
            var location = InProcessMcpFixture.Deserialize<SymbolDefinitionResultDto>(definition)
                .Locations.First(l => l.FilePath is not null);
            var hit = await ResolveAtAsync(
                fx, location.FilePath!, location.Line!.Value, location.Column!.Value);
            Assert.Equal(expected, hit.Handle);
            Assert.Equal("Declaration", hit.ResolvedFrom);

            var attribution = await fx.Client.CallToolAsync("symbol_attribution", new Dictionary<string, object?>
            {
                ["handle"] = hit.Handle
            });
            var body = InProcessMcpFixture.Deserialize<SymbolAttributionResultDto>(attribution);
            Assert.Equal("SourceGenerator", body.OriginKind);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task multi_tfm_shared_file_ambiguous_then_projectid_disambiguates()
    {
        var root = CreateTempDir("tfm");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithResolveAtMultiTfmOnDisk(root));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var sharedPath = Path.Combine(root, "Shared", "Shared.cs");
            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list).Projects;
            Assert.Equal(2, projects.Count);

            // `Lib.Ping` binds to a different signature in each project.
            var (pingLine, pingCol) = PositionOf(sharedPath, "Lib.Ping(default)", "Ping");
            var ambiguous = await ResolveAtErrorAsync(fx, sharedPath, pingLine, pingCol);
            Assert.Equal(PolicyErrorCodes.SymbolAmbiguous, ambiguous.Error);
            Assert.Contains("Ping(int)", ambiguous.Message, StringComparison.Ordinal);
            Assert.Contains("Ping(string)", ambiguous.Message, StringComparison.Ordinal);

            var perProject = new List<string>();
            foreach (var project in projects)
            {
                var hit = await ResolveAtAsync(
                    fx, sharedPath, pingLine, pingCol, project.ProjectId);
                Assert.Equal("Ping", hit.Matched.Text);
                await AssertSummaryRoundTripsAsync(fx, hit.Handle);
                perProject.Add(hit.Handle);
            }

            Assert.Equal(2, perProject.Distinct(StringComparer.Ordinal).Count());

            // `Shared.Common` has an identical signature in both projects → dedupe.
            var (commonLine, commonCol) = PositionOf(sharedPath, "public static int Common()", "Common");
            var common = await ResolveAtAsync(fx, sharedPath, commonLine, commonCol);
            Assert.Equal("Common", common.Summary.DisplayName);
            await AssertSummaryRoundTripsAsync(fx, common.Handle);
        }
        finally
        {
            TryDelete(root);
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static async Task<InProcessMcpFixture> OpenResolveAtFixtureAsync(string root)
    {
        var projectDir = Path.Combine(root, "ResolveApp");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var fx = new InProcessMcpFixture(
            TrustedRoots.Create([root]),
            FakeSolutionLoader.ImmediateWithResolveAtOnDisk(projectDir));
        await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
        return fx;
    }

    private static async Task<SymbolResolveAtResultDto> ResolveAtAsync(
        InProcessMcpFixture fx,
        string path,
        int line,
        int column,
        string? projectId = null)
    {
        var args = new Dictionary<string, object?>
        {
            ["path"] = path,
            ["line"] = line,
            ["column"] = column
        };
        if (projectId is not null)
        {
            args["projectId"] = projectId;
        }

        var result = await fx.Client.CallToolAsync("symbol_resolve_at", args);
        Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
        return InProcessMcpFixture.Deserialize<SymbolResolveAtResultDto>(result);
    }

    private static async Task<PolicyErrorDto> ResolveAtErrorAsync(
        InProcessMcpFixture fx,
        string path,
        int line,
        int column,
        string? projectId = null)
    {
        var args = new Dictionary<string, object?>
        {
            ["path"] = path,
            ["line"] = line,
            ["column"] = column
        };
        if (projectId is not null)
        {
            args["projectId"] = projectId;
        }

        var result = await fx.Client.CallToolAsync("symbol_resolve_at", args);
        Assert.True(result.IsError is true, InProcessMcpFixture.TextOf(result));
        return InProcessMcpFixture.Deserialize<PolicyErrorDto>(result);
    }

    private static async Task AssertSummaryRoundTripsAsync(InProcessMcpFixture fx, string handle)
    {
        var summary = await fx.Client.CallToolAsync("symbol_summary", new Dictionary<string, object?>
        {
            ["handle"] = handle
        });
        Assert.True(summary.IsError is not true, InProcessMcpFixture.TextOf(summary));
        Assert.Equal(handle, InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(summary).Handle);
    }

    /// <summary>1-based (line, column) of <paramref name="token"/> inside the line containing <paramref name="containing"/>.</summary>
    private static (int Line, int Column) PositionOf(string path, string containing, string token)
    {
        var text = File.ReadAllText(path);
        var index = text.IndexOf(containing, StringComparison.Ordinal);
        Assert.True(index >= 0, containing);
        var tokenIndex = text.IndexOf(token, index, StringComparison.Ordinal);
        Assert.True(tokenIndex >= 0 && tokenIndex < index + containing.Length, token);
        var line = 1;
        var column = 1;
        for (var i = 0; i < tokenIndex; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                column = 1;
            }
            else
            {
                column++;
            }
        }

        return (line, column);
    }

    private static int ColumnInLine(string path, string containing, string token) =>
        PositionOf(path, containing, token).Column;

    private static string CreateTempDir(string label)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotnet-mcp-resolve-at-{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return PathPolicy.Normalize(path);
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
        }
    }
}
