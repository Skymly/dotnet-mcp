using System.Text;
using DotNetMcp.Core;
using DotNetMcp.Server;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Tests;

public class XamlAssemblyIdentitySeamTests
{
    private const string Source = """
        namespace Shared;
        public partial class Page
        {
            public string Caption { get; set; } = "";
        }
        """;

    [Fact]
    public async Task independent_same_name_types_do_not_share_xaml_references_or_rename_edits()
    {
        var root = Directory.CreateTempSubdirectory("dotnet-mcp-xaml-identity-").FullName;
        try
        {
            var a = Path.Combine(root, "A");
            var b = Path.Combine(root, "B");
            Directory.CreateDirectory(a);
            Directory.CreateDirectory(b);
            var aSource = Path.Combine(a, "Page.cs");
            var bSource = Path.Combine(b, "Page.cs");
            var aXaml = Path.Combine(a, "Page.axaml");
            var bXaml = Path.Combine(b, "Page.axaml");
            var solution = Path.Combine(root, "App.slnx");
            await File.WriteAllTextAsync(solution, "<Solution></Solution>");
            await File.WriteAllTextAsync(aSource, Source);
            await File.WriteAllTextAsync(bSource, Source);
            await File.WriteAllTextAsync(aXaml, PageMarkup("AssemblyA"));
            await File.WriteAllTextAsync(bXaml, PageMarkup("AssemblyB"));
            foreach (var directory in new[] { a, b })
                await File.WriteAllTextAsync(Path.Combine(directory, "App.csproj"), "<Project />");

            var paths = new[] { aSource, aXaml, bSource, bXaml };
            var before = await Task.WhenAll(paths.Select(path => File.ReadAllBytesAsync(path)));
            await using var fx = OpenFixture(root, referenceAFromB: false);
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var aHandle = (await AtAsync(fx, aSource, "class Page", "Page")).Handle;
            var bHandle = (await AtAsync(fx, bSource, "class Page", "Page")).Handle;
            Assert.NotEqual(aHandle, bHandle);
            var bClass = await AtAsync(fx, bXaml, "x:Class=\"Shared.Page\"", "Shared.Page");
            var bElement = await AtAsync(fx, bXaml, "<local:Page", "local:Page");
            Assert.Equal(bHandle, bClass.Handle);
            Assert.Equal(bHandle, bElement.Handle);

            var references = await fx.Client.CallToolAsync("symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = aHandle, ["entireSolution"] = true, ["limit"] = 100 });
            Assert.True(references.IsError is not true, InProcessMcpFixture.TextOf(references));
            var hits = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(references).Items
                .Where(item => item.XamlUsage is not null).ToArray();
            Assert.Equal(4, hits.Length);
            Assert.All(hits, hit => Assert.True(PathPolicy.Comparer.Equals(aXaml, hit.FilePath), hit.FilePath));
            Assert.Equal(4, hits.Select(hit => hit.Start).Distinct().Count());

            var preview = await fx.Client.CallToolAsync("symbol_preview_rename",
                new Dictionary<string, object?> { ["handle"] = aHandle, ["newName"] = "RenamedPage" });
            Assert.True(preview.IsError is not true, InProcessMcpFixture.TextOf(preview));
            var draft = InProcessMcpFixture.Deserialize<SymbolPreviewRenameResultDto>(preview);
            Assert.True(draft.Documents.Select(d => d.Path).ToHashSet(PathPolicy.Comparer)
                .SetEquals([aSource, aXaml]));
            var apply = await fx.Client.CallToolAsync("symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = draft.PreviewId });
            Assert.True(apply.IsError is not true, InProcessMcpFixture.TextOf(apply));
            var written = InProcessMcpFixture.Deserialize<SymbolApplyRenameResultDto>(apply).WrittenPaths;
            Assert.True(written.ToHashSet(PathPolicy.Comparer).SetEquals([aSource, aXaml]));
            var after = await Task.WhenAll(paths.Select(path => File.ReadAllBytesAsync(path)));
            Assert.Equal(Encoding.UTF8.GetBytes(Source.Replace("Page", "RenamedPage", StringComparison.Ordinal)), after[0]);
            Assert.Equal(Encoding.UTF8.GetBytes(PageMarkup("AssemblyA").Replace("Page", "RenamedPage", StringComparison.Ordinal)), after[1]);
            Assert.Equal(before[2], after[2]);
            Assert.Equal(before[3], after[3]);
            Assert.NotEqual(before[0], after[0]);
            Assert.NotEqual(before[1], after[1]);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task explicit_assembly_maps_type_and_binding_to_referenced_owner_not_same_name_local_type()
    {
        var root = Directory.CreateTempSubdirectory("dotnet-mcp-xaml-assembly-").FullName;
        try
        {
            var a = Path.Combine(root, "A");
            var b = Path.Combine(root, "B");
            Directory.CreateDirectory(a);
            Directory.CreateDirectory(b);
            var solution = Path.Combine(root, "App.slnx");
            await File.WriteAllTextAsync(solution, "<Solution></Solution>");
            foreach (var directory in new[] { a, b })
            {
                await File.WriteAllTextAsync(Path.Combine(directory, "App.csproj"), "<Project />");
                await File.WriteAllTextAsync(Path.Combine(directory, "Page.cs"), Source);
            }
            await File.WriteAllTextAsync(Path.Combine(a, "Page.axaml"), PageMarkup("AssemblyA"));
            var bXaml = Path.Combine(b, "Page.axaml");
            await File.WriteAllTextAsync(bXaml, """
                <target:Page xmlns="https://github.com/avaloniaui"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                             xmlns:target="clr-namespace:Shared;assembly=AssemblyA"
                             xmlns:missing="clr-namespace:Shared;assembly=NotReferenced"
                             x:Class="Shared.Page"
                             x:DataType="target:Page">
                    <missing:Page />
                    <target:Page Text="{Binding Caption}" />
                </target:Page>
                """);

            await using var fx = OpenFixture(root, referenceAFromB: true);
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var aType = await AtAsync(fx, Path.Combine(a, "Page.cs"), "class Page", "Page");
            var aCaption = await AtAsync(fx, Path.Combine(a, "Page.cs"), "string Caption", "Caption");
            var bType = await AtAsync(fx, Path.Combine(b, "Page.cs"), "class Page", "Page");
            Assert.NotEqual(aType.Handle, bType.Handle);
            Assert.Equal(aType.Handle, (await AtAsync(fx, bXaml, "<target:Page", "target:Page")).Handle);
            Assert.Equal(aCaption.Handle, (await AtAsync(fx, bXaml, "{Binding Caption}", "Caption")).Handle);
            var binding = await fx.Client.CallToolAsync("xaml_resolve_binding",
                new Dictionary<string, object?> { ["path"] = bXaml, ["bindingPath"] = "Caption" });
            Assert.True(binding.IsError is not true, InProcessMcpFixture.TextOf(binding));
            Assert.Equal(aCaption.Handle,
                Assert.Single(InProcessMcpFixture.Deserialize<XamlResolveBindingResultDto>(binding).Items).Handle);
            var (line, column) = Position(bXaml, "<missing:Page", "missing:Page");
            var missing = await fx.Client.CallToolAsync("symbol_resolve_at",
                new Dictionary<string, object?> { ["path"] = bXaml, ["line"] = line, ["column"] = column });
            Assert.True(missing.IsError is true, InProcessMcpFixture.TextOf(missing));
            Assert.Equal(PolicyErrorCodes.NoSymbolAtPosition, InProcessMcpFixture.Deserialize<PolicyErrorDto>(missing).Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task same_external_metadata_symbol_matches_across_usage_projects()
    {
        var root = Directory.CreateTempSubdirectory("dotnet-mcp-xaml-metadata-").FullName;
        try
        {
            var a = Path.Combine(root, "A");
            var b = Path.Combine(root, "B");
            Directory.CreateDirectory(a);
            Directory.CreateDirectory(b);
            var solution = Path.Combine(root, "App.slnx");
            await File.WriteAllTextAsync(solution, "<Solution></Solution>");
            foreach (var directory in new[] { a, b })
            {
                await File.WriteAllTextAsync(Path.Combine(directory, "App.csproj"), "<Project />");
                await File.WriteAllTextAsync(Path.Combine(directory, "Page.cs"), Source);
            }
            var aSource = Path.Combine(a, "Page.cs");
            await File.AppendAllTextAsync(aSource,
                "\npublic static class Uses { public static int Count(string value) => value.Length; }");
            await File.WriteAllTextAsync(Path.Combine(a, "Page.axaml"), PageMarkup("AssemblyA"));
            var bXaml = Path.Combine(b, "Page.axaml");
            await File.WriteAllTextAsync(bXaml, """
                <local:Page xmlns="https://github.com/avaloniaui"
                            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                            xmlns:local="clr-namespace:Shared;assembly=AssemblyB"
                            xmlns:sys="clr-namespace:System;assembly=System.Private.CoreLib"
                            x:Class="Shared.Page" x:DataType="sys:String">
                    <local:Page Text="{Binding Length}" />
                </local:Page>
                """);
            await using var fx = OpenFixture(root, referenceAFromB: false);
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var sourceHit = await AtAsync(fx, aSource, "value.Length", "Length");
            var xamlHit = await AtAsync(fx, bXaml, "{Binding Length}", "Length");
            Assert.NotEqual(sourceHit.Handle, xamlHit.Handle);
            var references = await fx.Client.CallToolAsync("symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = sourceHit.Handle, ["entireSolution"] = true, ["limit"] = 100 });
            Assert.True(references.IsError is not true, InProcessMcpFixture.TextOf(references));
            var hits = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(references).Items;
            var xaml = Assert.Single(hits, hit => hit.XamlUsage == XamlUsageKind.BindingSegment.ToString());
            Assert.True(PathPolicy.Comparer.Equals(bXaml, xaml.FilePath));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task same_named_external_types_from_different_assemblies_do_not_match()
    {
        var root = Directory.CreateTempSubdirectory("dotnet-mcp-xaml-metadata-different-").FullName;
        try
        {
            var a = Path.Combine(root, "A");
            var b = Path.Combine(root, "B");
            Directory.CreateDirectory(a);
            Directory.CreateDirectory(b);
            var solution = Path.Combine(root, "App.slnx");
            await File.WriteAllTextAsync(solution, "<Solution></Solution>");
            foreach (var (directory, projectAssembly, externalAssembly) in new[]
            {
                (a, "AssemblyA", "ExternalA"), (b, "AssemblyB", "ExternalB")
            })
            {
                await File.WriteAllTextAsync(Path.Combine(directory, "App.csproj"), "<Project />");
                await File.WriteAllTextAsync(Path.Combine(directory, "Page.cs"),
                    Source + "\npublic class UseExternal { public External.Widget Value = new(); }");
                await File.WriteAllTextAsync(Path.Combine(directory, "Page.axaml"), $$"""
                    <local:Page xmlns="https://github.com/avaloniaui"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                                xmlns:local="clr-namespace:Shared;assembly={{projectAssembly}}"
                                xmlns:external="clr-namespace:External;assembly={{externalAssembly}}"
                                x:Class="Shared.Page">
                        <external:Widget />
                    </local:Page>
                    """);
            }
            var externalReferences = new[] { ExternalReference(root, "ExternalA"), ExternalReference(root, "ExternalB") };
            await using var fx = OpenFixture(root, referenceAFromB: false, externalReferences: externalReferences);
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var sourceHit = await AtAsync(fx, Path.Combine(a, "Page.cs"), "External.Widget", "Widget");
            var references = await fx.Client.CallToolAsync("symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = sourceHit.Handle, ["entireSolution"] = true, ["limit"] = 100 });
            Assert.True(references.IsError is not true, InProcessMcpFixture.TextOf(references));
            var hits = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(references).Items;
            var xaml = Assert.Single(hits, hit => hit.XamlUsage == XamlUsageKind.ElementType.ToString());
            Assert.True(PathPolicy.Comparer.Equals(Path.Combine(a, "Page.axaml"), xaml.FilePath));
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static MetadataReference ExternalReference(string root, string assemblyName)
    {
        var path = Path.Combine(root, assemblyName + ".dll");
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText("namespace External; public class Widget { }")],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using (var stream = File.Create(path))
        {
            var result = compilation.Emit(stream);
            Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        }
        return MetadataReference.CreateFromFile(path);
    }

    private static string PageMarkup(string assembly) => $$"""
        <local:Page xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="clr-namespace:Shared;assembly={{assembly}}"
                    x:Class="Shared.Page">
            <local:Page />
        </local:Page>
        """;

    private static InProcessMcpFixture OpenFixture(
        string root, bool referenceAFromB, IReadOnlyList<MetadataReference>? externalReferences = null)
    {
        var loader = new FakeSolutionLoader(TimeSpan.Zero, () =>
        {
            var workspace = new AdhocWorkspace();
            var solution = workspace.CurrentSolution;
            var a = ProjectId.CreateNewId();
            var b = ProjectId.CreateNewId();
            foreach (var (id, name, folder) in new[] { (a, "AssemblyA", "A"), (b, "AssemblyB", "B") })
            {
                var directory = Path.Combine(root, folder);
                solution = solution.AddProject(ProjectInfo.Create(
                    id, VersionStamp.Create(), name, name, LanguageNames.CSharp,
                    filePath: Path.Combine(directory, "App.csproj")));
                solution = solution.AddDocument(DocumentId.CreateNewId(id), "Page.cs",
                    SourceText.From(File.ReadAllText(Path.Combine(directory, "Page.cs"))),
                    filePath: Path.Combine(directory, "Page.cs"));
                solution = solution.AddAdditionalDocument(DocumentId.CreateNewId(id), "Page.axaml",
                    SourceText.From(File.ReadAllText(Path.Combine(directory, "Page.axaml"))),
                    filePath: Path.Combine(directory, "Page.axaml"));
                solution = solution.WithProjectCompilationOptions(id, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
                solution = solution.AddMetadataReference(id, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
                if (externalReferences is not null)
                    solution = solution.AddMetadataReference(id, externalReferences[folder == "A" ? 0 : 1]);
            }
            if (referenceAFromB) solution = solution.AddProjectReference(b, new ProjectReference(a));
            Assert.True(workspace.TryApplyChanges(solution));
            return new LoadedSolution(workspace, workspace.CurrentSolution, warnings: []);
        });
        return new InProcessMcpFixture(TestTrustedRoots.Create(root), loader,
            new WorkspaceHostOptions { FileWatcher = new ManualWorkspaceFileWatcher(), Debounce = TimeSpan.Zero });
    }

    private static async Task<SymbolResolveAtResultDto> AtAsync(
        InProcessMcpFixture fx, string path, string containing, string token)
    {
        var (line, column) = Position(path, containing, token);
        var result = await fx.Client.CallToolAsync("symbol_resolve_at",
            new Dictionary<string, object?> { ["path"] = path, ["line"] = line, ["column"] = column });
        Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
        return InProcessMcpFixture.Deserialize<SymbolResolveAtResultDto>(result);
    }

    private static (int Line, int Column) Position(string path, string containing, string token)
    {
        var text = File.ReadAllText(path);
        var start = text.IndexOf(containing, StringComparison.Ordinal);
        Assert.True(start >= 0, containing);
        var offset = text.IndexOf(token, start, StringComparison.Ordinal);
        Assert.True(offset >= start && offset < start + containing.Length, token);
        var position = SourceText.From(text).Lines.GetLinePosition(offset);
        return (position.Line + 1, position.Character + 1);
    }

    private static void TryDelete(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
