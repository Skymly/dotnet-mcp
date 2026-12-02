using DotNetMcp.Core;
using DotNetMcp.Server;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Tests;

public class ResolveColdSeamTests
{
    [Theory]
    [InlineData("Collision")]
    [InlineData("Shared.Collision")]
    public async Task source_and_metadata_same_full_name_are_not_reported_unique(string name)
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-resolve-collision-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var solutionPath = Path.Combine(root, "Test.slnx");
        var metadataPath = Path.Combine(root, "External.dll");
        await File.WriteAllTextAsync(solutionPath, "<Solution></Solution>");
        var external = CSharpCompilation.Create("ExternalLibrary",
            [CSharpSyntaxTree.ParseText("namespace Shared; public class Collision { }")],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        await using (var stream = File.Create(metadataPath))
        {
            var emitted = external.Emit(stream);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        }
        try
        {
            LoadedSolution Factory()
            {
                var workspace = new AdhocWorkspace();
                var id = ProjectId.CreateNewId();
                var project = Path.Combine(root, "Host.csproj");
                var path = Path.Combine(root, "Host.cs");
                const string text = "namespace Shared; public class Collision { }";
                File.WriteAllText(project, "<Project />");
                File.WriteAllText(path, text);
                var solution = workspace.CurrentSolution
                    .AddProject(ProjectInfo.Create(id, VersionStamp.Create(), "Host", "Host",
                        LanguageNames.CSharp, filePath: project))
                    .AddDocument(DocumentId.CreateNewId(id), "Host.cs", SourceText.From(text), filePath: path)
                    .AddMetadataReference(id, MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
                    .AddMetadataReference(id, MetadataReference.CreateFromFile(metadataPath));
                Assert.True(workspace.TryApplyChanges(solution));
                return new LoadedSolution(workspace, workspace.CurrentSolution, warnings: []);
            }
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                new FakeSolutionLoader(TimeSpan.Zero, Factory));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solutionPath);
            for (var i = 0; i < 2; i++)
            {
                var result = await fx.Client.CallToolAsync("symbol_resolve",
                    new Dictionary<string, object?> { ["name"] = name });
                Assert.True(result.IsError is true, InProcessMcpFixture.TextOf(result));
                var error = InProcessMcpFixture.TextOf(result);
                Assert.Contains("SymbolAmbiguous", error, StringComparison.Ordinal);
                Assert.Contains("2 candidates", error, StringComparison.Ordinal);
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task source_and_external_names_are_ambiguous_both_cold_and_warm()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-resolve-mixed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var solutionPath = Path.Combine(root, "Test.slnx");
        await File.WriteAllTextAsync(solutionPath, "<Solution></Solution>");
        var metadataPath = Path.Combine(root, "External.dll");
        var compilation = CSharpCompilation.Create(
            "External",
            [CSharpSyntaxTree.ParseText("namespace External { public class SharedMarker { } }")],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        await using (var stream = File.Create(metadataPath))
        {
            var emitted = compilation.Emit(stream);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        }
        try
        {
            LoadedSolution Factory()
            {
                var workspace = new AdhocWorkspace();
                var solution = workspace.CurrentSolution;
                foreach (var name in new[] { "Source", "Consumer" })
                {
                    var id = ProjectId.CreateNewId();
                    var project = Path.Combine(root, name + ".csproj");
                    var sourcePath = Path.Combine(root, name + ".cs");
                    var source = name == "Source" ? "namespace Local; public class SharedMarker { }" : "public class Consumer { }";
                    File.WriteAllText(project, "<Project />");
                    File.WriteAllText(sourcePath, source);
                    solution = solution.AddProject(ProjectInfo.Create(id, VersionStamp.Create(), name, name,
                        LanguageNames.CSharp, filePath: project));
                    solution = solution.AddDocument(DocumentId.CreateNewId(id), name + ".cs", SourceText.From(source), filePath: sourcePath);
                    solution = solution.AddMetadataReference(id, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
                    if (name == "Consumer") solution = solution.AddMetadataReference(id, MetadataReference.CreateFromFile(metadataPath));
                }
                Assert.True(workspace.TryApplyChanges(solution));
                return new LoadedSolution(workspace, workspace.CurrentSolution, warnings: []);
            }

            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                new FakeSolutionLoader(TimeSpan.Zero, Factory));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solutionPath);
            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list).Projects;
            var sourceId = Assert.Single(projects, p => p.Name == "Source").ProjectId;
            var consumerId = Assert.Single(projects, p => p.Name == "Consumer").ProjectId;
            for (var i = 0; i < 2; i++)
            {
                var result = await fx.Client.CallToolAsync("symbol_resolve",
                    new Dictionary<string, object?> { ["name"] = "SharedMarker" });
                Assert.True(result.IsError is true, InProcessMcpFixture.TextOf(result));
                var error = InProcessMcpFixture.TextOf(result);
                Assert.Contains("SymbolAmbiguous", error, StringComparison.Ordinal);
                Assert.Contains(sourceId, error, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(consumerId, error, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(LanguageNames.CSharp, "MetadataOnlyMarker")]
    [InlineData(LanguageNames.VisualBasic, "MetadataOnlyMarker")]
    [InlineData(LanguageNames.CSharp, "get_QuerySpecificTitle")]
    [InlineData(LanguageNames.VisualBasic, "get_QuerySpecificTitle")]
    [InlineData(LanguageNames.CSharp, "UniqueMetaField")]
    [InlineData(LanguageNames.CSharp, "UniqueMetaProperty")]
    [InlineData(LanguageNames.CSharp, "UniqueMetaMethod")]
    [InlineData(LanguageNames.CSharp, "UniqueMetaEvent")]
    [InlineData(LanguageNames.CSharp, "MetadataGeneric")]
    [InlineData(LanguageNames.CSharp, "External.MetadataOnlyMarker")]
    [InlineData(LanguageNames.CSharp, "External.MetadataOnlyMarker.UniqueMetaMethod")]
    [InlineData(LanguageNames.CSharp, "External.MetadataOnlyMarker.get_UniqueMetaProperty")]
    [InlineData(LanguageNames.CSharp, "External.MetadataOnlyMarker.UniqueMetaProperty.get")]
    public async Task cold_scoped_and_warm_resolve_find_metadata_and_implicit_accessors(string language, string name)
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-resolve-cold-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var solutionPath = Path.Combine(root, "Test.slnx");
        await File.WriteAllTextAsync(solutionPath, "<Solution></Solution>");
        var metadataPath = Path.Combine(root, "External.dll");
        var metadataCompilation = CSharpCompilation.Create(
            "External",
            [CSharpSyntaxTree.ParseText("""
                namespace External {
                    public class MetadataOnlyMarker {
                        public int UniqueMetaField;
                        public int UniqueMetaProperty { get; set; }
                        public void UniqueMetaMethod() { }
                        public event System.Action UniqueMetaEvent { add { } remove { } }
                    }
                    public class MetadataGeneric<T> { }
                }
                """)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        await using (var stream = File.Create(metadataPath))
        {
            var emitted = metadataCompilation.Emit(stream);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        }
        try
        {
            LoadedSolution Factory()
            {
                var workspace = new AdhocWorkspace();
                var id = ProjectId.CreateNewId();
                var extension = language == LanguageNames.CSharp ? "cs" : "vb";
                var project = Path.Combine(root, "Host." + extension + "proj");
                var path = Path.Combine(root, "Host." + extension);
                var text = language == LanguageNames.CSharp
                    ? "public class Host { public int QuerySpecificTitle { get; set; } }"
                    : "Public Class Host\nPublic Property QuerySpecificTitle As Integer\nEnd Class";
                File.WriteAllText(project, "<Project />");
                File.WriteAllText(path, text);
                var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
                    id, VersionStamp.Create(), "Host", "Host", language, filePath: project));
                solution = solution.AddDocument(DocumentId.CreateNewId(id), Path.GetFileName(path), SourceText.From(text), filePath: path);
                solution = solution.AddMetadataReference(id, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
                solution = solution.AddMetadataReference(id, MetadataReference.CreateFromFile(metadataPath));
                Assert.True(workspace.TryApplyChanges(solution));
                return new LoadedSolution(workspace, workspace.CurrentSolution, warnings: []);
            }

            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                new FakeSolutionLoader(TimeSpan.Zero, Factory));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solutionPath);
            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projectId = Assert.Single(InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list).Projects).ProjectId;
            string? handle = null;
            foreach (var scoped in new[] { false, true, false })
            {
                var arguments = new Dictionary<string, object?> { ["name"] = name };
                if (scoped) arguments["projectId"] = projectId;
                var result = await fx.Client.CallToolAsync("symbol_resolve", arguments);
                Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
                var resolved = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(result);
                if (name.StartsWith("get_", StringComparison.Ordinal))
                {
                    Assert.Equal("Method", resolved.Summary.Kind);
                    Assert.Equal(language == LanguageNames.CSharp ? "QuerySpecificTitle.get" : "QuerySpecificTitle",
                        resolved.Summary.DisplayName);
                }
                else if (name is "External.MetadataOnlyMarker.get_UniqueMetaProperty" or "External.MetadataOnlyMarker.UniqueMetaProperty.get")
                {
                    Assert.Equal("Method", resolved.Summary.Kind);
                    Assert.Equal("UniqueMetaProperty.get", resolved.Summary.DisplayName);
                }
                else if (name == "MetadataGeneric")
                {
                    Assert.Equal("NamedType", resolved.Summary.Kind);
                    Assert.Equal("MetadataGeneric<T>", resolved.Summary.DisplayName);
                }
                else
                {
                    Assert.Equal(name.Split('.').Last(), resolved.Summary.DisplayName);
                }
                if (handle is not null) Assert.Equal(handle, resolved.Handle);
                handle = resolved.Handle;
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
