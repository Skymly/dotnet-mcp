using DotNetMcp.Core;
using DotNetMcp.Server;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;

namespace DotNetMcp.Tests;

public class ComInteropSeamTests
{
    [Fact]
    public async Task vb_type_identifier_requires_the_fully_qualified_interop_attribute()
    {
        using var workspace = new AdhocWorkspace();
        var project = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
            project, VersionStamp.Create(), "VbInterop", "VbInterop", LanguageNames.VisualBasic,
            filePath: @"C:\fake\VbInterop.vbproj"));
        solution = solution.WithProjectCompilationOptions(project, new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        solution = solution.AddMetadataReference(project, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        solution = solution.AddDocument(DocumentId.CreateNewId(project), "Interop.vb", SourceText.From("""
            Namespace VbInterop
                <Global.System.Runtime.InteropServices.TypeIdentifier>
                Public Interface IWrapper
                End Interface
            End Namespace

            Namespace ImpostorVb
                Public Class TypeIdentifierAttribute
                    Inherits Global.System.Attribute
                End Class
                <TypeIdentifier>
                Public Class Ordinary
                End Class
            End Namespace
            """), filePath: @"C:\fake\Interop.vb");
        Assert.True(workspace.TryApplyChanges(solution));
        var compilation = await workspace.CurrentSolution.GetProject(project)!.GetCompilationAsync();
        Assert.DoesNotContain(compilation!.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        var loaded = new LoadedSolution(workspace, workspace.CurrentSolution, warnings: []);
        using var session = new WorkspaceSession(loaded, epoch: 1);
        var adapter = new RoslynLanguageAdapter(new GeneratorQueryService());
        var (real, realError) = await adapter.ResolveByNameAsync(session, "VbInterop.IWrapper");
        Assert.Null(realError);
        Assert.Equal(InteropKinds.ComInteropWrapper, real!.Summary.InteropKind);
        var (fake, fakeError) = await adapter.ResolveByNameAsync(session, "ImpostorVb.Ordinary");
        Assert.Null(fakeError);
        Assert.Equal(InteropKinds.None, fake!.Summary.InteropKind);
    }

    [Fact]
    public async Task symbol_summary_flags_comimport_and_leaves_ordinary_types_alone()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithComInterop());
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var com = await Resolve(fx, "ComLib.IComThing");
            Assert.Equal("ComImport", com.Summary.InteropKind);
            Assert.StartsWith("csharp:", com.Handle, StringComparison.Ordinal);

            var ordinary = await Resolve(fx, "ComLib.Ordinary");
            Assert.Equal("None", ordinary.Summary.InteropKind);

            var impostor = await Resolve(fx, "Impostor.Plain");
            Assert.Equal("None", impostor.Summary.InteropKind);
            var impostorTypeIdentifier = await Resolve(fx, "Impostor.PlainTypeIdentifier");
            Assert.Equal("None", impostorTypeIdentifier.Summary.InteropKind);

            var meta = await Resolve(fx, "InteropLib.IMetaCom");
            Assert.Equal("ComImport", meta.Summary.InteropKind);
            var gotoDef = await fx.Client.CallToolAsync(
                "symbol_goto_definition",
                new Dictionary<string, object?> { ["handle"] = meta.Handle });
            Assert.True(gotoDef.IsError is not true, InProcessMcpFixture.TextOf(gotoDef));
            var loc = Assert.Single(InProcessMcpFixture.Deserialize<SymbolDefinitionResultDto>(gotoDef).Locations);
            Assert.Equal("InMetadata", loc.DeclarationAvailability);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static async Task<SymbolResolveResultDto> Resolve(InProcessMcpFixture fx, string name)
    {
        var result = await fx.Client.CallToolAsync(
            "symbol_resolve",
            new Dictionary<string, object?> { ["name"] = name });
        Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
        return InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(result);
    }

    private static string CreateTempDir(string label)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotnet-mcp-{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }
}
