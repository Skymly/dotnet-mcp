using DotNetMcp.Server;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Tests;

public class P3ReadSideSeamTests
{
    [Fact]
    public async Task binding_uses_static_datacontext_type_without_xdatatype()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        var axaml = Path.Combine(root, "MainWindow.axaml");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        await File.WriteAllTextAsync(axaml, """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    x:Class="SampleApp.MainWindow">
                <TextBlock Text="{Binding Name}" />
            </Window>
            """);
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithDataContext());
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var binding = await fx.Client.CallToolAsync(
                "xaml_resolve_binding",
                new Dictionary<string, object?>
                {
                    ["path"] = axaml,
                    ["bindingPath"] = "Name"
                });
            Assert.True(binding.IsError is not true, InProcessMcpFixture.TextOf(binding));
            var body = InProcessMcpFixture.Deserialize<XamlResolveBindingResultDto>(binding);
            Assert.Contains(body.Items, i => i.Name == "Name");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task xaml_resolve_class_returns_vb_handle()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        var axaml = Path.Combine(root, "MainWindow.axaml");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        await File.WriteAllTextAsync(axaml, """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    x:Class="MainWindow" />
            """);
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithVbXaml());
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var result = await fx.Client.CallToolAsync(
                "xaml_resolve_class",
                new Dictionary<string, object?> { ["path"] = axaml });
            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(result).Handle;
            Assert.StartsWith("vb:", handle, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task xaml_diagnostics_resolves_vb_element_types()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        var axaml = Path.Combine(root, "MainWindow.axaml");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        await File.WriteAllTextAsync(axaml, """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="using:SampleControls"
                    x:Class="MainWindow">
                <local:FancyPanel />
                <local:MissingPanel />
            </Window>
            """);
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithVbXaml());
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var cls = await fx.Client.CallToolAsync(
                "xaml_resolve_class",
                new Dictionary<string, object?> { ["path"] = axaml });
            Assert.True(cls.IsError is not true, InProcessMcpFixture.TextOf(cls));
            Assert.StartsWith("vb:", InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(cls).Handle, StringComparison.Ordinal);

            var diagnostics = await fx.Client.CallToolAsync(
                "xaml_diagnostics",
                new Dictionary<string, object?> { ["path"] = axaml });
            Assert.True(diagnostics.IsError is not true, InProcessMcpFixture.TextOf(diagnostics));
            var body = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(diagnostics);
            Assert.Contains(body.Items, i => i.Id == "XAML0001" && i.Message.Contains("MissingPanel", StringComparison.Ordinal));
            Assert.DoesNotContain(body.Items, i => i.Message.Contains("FancyPanel", StringComparison.Ordinal));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task project_diagnostics_without_project_id_pages_across_projects()
    {
        var root = CreateTempDir("batch-diagnostics");
        var solutionPath = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solutionPath, "<Solution></Solution>");
        const string leftText = "public class Left { public MissingLeft Value; }";
        const string rightText = "public class Right { public MissingRight Value; }";
        var leftPath = Path.Combine(root, "Left.cs");
        var rightPath = Path.Combine(root, "Right.cs");
        await File.WriteAllTextAsync(leftPath, leftText);
        await File.WriteAllTextAsync(rightPath, rightText);
        try
        {
            var loader = new FakeSolutionLoader(TimeSpan.Zero, () =>
            {
                var workspace = new AdhocWorkspace();
                var solution = workspace.CurrentSolution;
                foreach (var (name, text, path) in new[] { ("Left", leftText, leftPath), ("Right", rightText, rightPath) })
                {
                    var id = ProjectId.CreateNewId();
                    solution = solution.AddProject(ProjectInfo.Create(id, VersionStamp.Create(), name, name,
                            LanguageNames.CSharp, filePath: Path.Combine(root, name + ".csproj")))
                        .WithProjectCompilationOptions(id, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                        .AddMetadataReference(id, MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
                        .AddDocument(DocumentId.CreateNewId(id), name + ".cs", SourceText.From(text), filePath: path);
                }
                Assert.True(workspace.TryApplyChanges(solution));
                return new LoadedSolution(workspace, workspace.CurrentSolution, warnings: []);
            });
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), loader);
            await WorkspaceReady.OpenUntilReadyAsync(fx, solutionPath);
            var listed = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(listed).Projects;
            var ids = projects.ToDictionary(p => p.Name, p => p.ProjectId);
            var actual = new List<DiagnosticItemDto>();
            string? cursor = null;
            for (var i = 0; i < 10; i++)
            {
                var response = await fx.Client.CallToolAsync("project_diagnostics",
                    new Dictionary<string, object?> { ["limit"] = 1, ["cursor"] = cursor });
                Assert.True(response.IsError is not true, InProcessMcpFixture.TextOf(response));
                var page = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(response);
                actual.AddRange(page.Items);
                cursor = page.NextCursor;
                if (!page.Truncated) break;
                Assert.NotNull(cursor);
            }
            Assert.Null(cursor);
            var leftColumn = leftText.IndexOf("MissingLeft", StringComparison.Ordinal) + 1;
            var rightColumn = rightText.IndexOf("MissingRight", StringComparison.Ordinal) + 1;
            Assert.Equal(
                new[] { ("CS0246", ids["Left"], (string?)leftPath, (int?)1, (int?)leftColumn, (int?)1, (int?)(leftColumn + "MissingLeft".Length)),
                        ("CS0246", ids["Right"], (string?)rightPath, (int?)1, (int?)rightColumn, (int?)1, (int?)(rightColumn + "MissingRight".Length)) },
                actual.Select(d => (d.Id, d.ProjectId, d.FilePath, d.Line, d.Column, d.EndLine, d.EndColumn)));
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), "dotnet-mcp-p3-" + prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}
