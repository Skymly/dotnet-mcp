using DotNetMcp.Core;
using DotNetMcp.Server;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Tests;

public class XamlMarkupSeamTests
{
    private const string Markup = """
        <Window xmlns="https://github.com/avaloniaui"
                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                xmlns:local="using:SampleApp"
                x:Class="SampleApp.MainWindow"
                x:DataType="{x:Type local:PageModel}">
            <TextBlock Text="{Binding Caption}" />
            <TextBlock Text="{Binding Caption, Source={StaticResource other}}" />
            <TextBlock Text="{Binding Source = {StaticResource other}, Path = Caption}" />
            <TextBlock Text="{CompiledBinding Path = Caption, Source = {StaticResource 'other,part'}}" />
            <TextBlock Text="{Binding Caption, ElementName = other}" />
            <TextBlock Text="{Binding Path='Caption', Source={StaticResource other}, FallbackValue='left,right'}" />
            <TextBlock Text="{Binding RelativeSource = {RelativeSource Mode=FindAncestor, AncestorType={x:Type local:PageModel}}, Path=Caption}" />
            <TextBlock Text="{Binding $parent[Window].Caption}" />
            <TextBlock Text="{BindingLike Caption}" />
            <TextBlock Text="{Binding Path=NoSuchProperty}" />
            <TextBlock Text="{CompiledBinding Path=AlsoMissing}" />
            <TextBlock Text="{Binding Path=NotOnPage, Source={StaticResource other}}" />
        </Window>
        """;

    [Fact]
    public async Task typed_markup_and_binding_sources_preserve_verified_spans_and_rename_only_the_page_binding()
    {
        var root = PathPolicy.Normalize(Directory.CreateTempSubdirectory("dotnet-mcp-xaml-markup-").FullName);
        try
        {
            var solution = Path.Combine(root, "App.slnx");
            var xaml = Path.Combine(root, "MainWindow.axaml");
            var projectDir = Path.Combine(root, "lib");
            await File.WriteAllTextAsync(solution, "<Solution></Solution>");
            await File.WriteAllTextAsync(xaml, Markup);
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root),
                FakeSolutionLoader.ImmediateWithAvaloniaRenameOnDisk(projectDir),
                new WorkspaceHostOptions { FileWatcher = new ManualWorkspaceFileWatcher(), Debounce = TimeSpan.Zero });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var model = await ResolveAsync(fx, "SampleApp.PageModel");
            var caption = await ResolveAsync(fx, "SampleApp.PageModel.Caption");
            var typeHit = await AtAsync(fx, xaml, "{x:Type local:PageModel}", "local:PageModel");
            Assert.Equal(model, typeHit.Handle);
            AssertMatched(typeHit, xaml, "{x:Type local:PageModel}", "local:PageModel");
            var plain = await AtAsync(fx, xaml, "{Binding Caption}", "Caption");
            Assert.Equal(caption, plain.Handle);
            AssertMatched(plain, xaml, "{Binding Caption}", "Caption");

            var query = await fx.Client.CallToolAsync("xaml_resolve_binding",
                new Dictionary<string, object?> { ["path"] = xaml, ["bindingPath"] = "Caption" });
            Assert.True(query.IsError is not true, InProcessMcpFixture.TextOf(query));
            Assert.Equal(caption, Assert.Single(InProcessMcpFixture.Deserialize<XamlResolveBindingResultDto>(query).Items).Handle);
            var references = await fx.Client.CallToolAsync("symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = caption, ["entireSolution"] = true, ["limit"] = 100 });
            Assert.True(references.IsError is not true, InProcessMcpFixture.TextOf(references));
            var reference = Assert.Single(InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(references).Items,
                item => item.XamlUsage == XamlUsageKind.BindingSegment.ToString());
            Assert.Equal(plain.Matched.Line, reference.Line);
            Assert.Equal(plain.Matched.Column, reference.Column);
            Assert.Equal(plain.Matched.EndColumn, reference.EndColumn);
            foreach (var explicitBinding in new[]
            {
                "{Binding Caption, Source={StaticResource other}}",
                "{Binding Source = {StaticResource other}, Path = Caption}",
                "{CompiledBinding Path = Caption, Source = {StaticResource 'other,part'}}",
                "{Binding Caption, ElementName = other}",
                "{Binding Path='Caption', Source={StaticResource other}, FallbackValue='left,right'}",
                "{Binding RelativeSource = {RelativeSource Mode=FindAncestor, AncestorType={x:Type local:PageModel}}, Path=Caption}",
                "{Binding $parent[Window].Caption}",
                "{BindingLike Caption}",
            })
            {
                var (line, column) = Position(xaml, explicitBinding, "Caption");
                var result = await fx.Client.CallToolAsync("symbol_resolve_at",
                    new Dictionary<string, object?> { ["path"] = xaml, ["line"] = line, ["column"] = column });
                Assert.True(result.IsError is true, InProcessMcpFixture.TextOf(result));
                Assert.Equal(PolicyErrorCodes.NoSymbolAtPosition, InProcessMcpFixture.Deserialize<PolicyErrorDto>(result).Error);
            }

            var diagnostics = await fx.Client.CallToolAsync("xaml_diagnostics",
                new Dictionary<string, object?> { ["path"] = xaml, ["limit"] = 100 });
            Assert.True(diagnostics.IsError is not true, InProcessMcpFixture.TextOf(diagnostics));
            var items = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(diagnostics).Items;
            Assert.DoesNotContain(items, item => item.Id == "XAML0005");
            var bindingErrors = items.Where(item => item.Id == "XAML0003").ToArray();
            Assert.Equal(2, bindingErrors.Length);
            Assert.Contains(bindingErrors, item => item.Message.Contains("NoSuchProperty", StringComparison.Ordinal) &&
                item.Line == Position(xaml, "{Binding Path=NoSuchProperty}", "NoSuchProperty").Line);
            Assert.Contains(bindingErrors, item => item.Message.Contains("AlsoMissing", StringComparison.Ordinal) &&
                item.Line == Position(xaml, "{CompiledBinding Path=AlsoMissing}", "AlsoMissing").Line);
            Assert.DoesNotContain(items, item => item.Message.Contains("NotOnPage", StringComparison.Ordinal));

            var source = Path.Combine(projectDir, "MainWindow.axaml.cs");
            var beforeSource = await File.ReadAllTextAsync(source);
            var preview = await fx.Client.CallToolAsync("symbol_preview_rename",
                new Dictionary<string, object?> { ["handle"] = caption, ["newName"] = "Heading" });
            Assert.True(preview.IsError is not true, InProcessMcpFixture.TextOf(preview));
            var draft = InProcessMcpFixture.Deserialize<SymbolPreviewRenameResultDto>(preview);
            Assert.True(draft.Documents.Select(d => d.Path).ToHashSet(PathPolicy.Comparer).SetEquals([source, xaml]));
            var apply = await fx.Client.CallToolAsync("symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = draft.PreviewId });
            Assert.True(apply.IsError is not true, InProcessMcpFixture.TextOf(apply));
            Assert.True(InProcessMcpFixture.Deserialize<SymbolApplyRenameResultDto>(apply).WrittenPaths
                .ToHashSet(PathPolicy.Comparer).SetEquals([source, xaml]));
            Assert.Equal(Markup.Replace("{Binding Caption}", "{Binding Heading}", StringComparison.Ordinal),
                await File.ReadAllTextAsync(xaml));
            var modelStart = beforeSource.IndexOf("class PageModel", StringComparison.Ordinal);
            var oldProperty = beforeSource.IndexOf("Caption", modelStart, StringComparison.Ordinal);
            Assert.True(modelStart >= 0 && oldProperty >= 0);
            Assert.Equal(beforeSource[..oldProperty] + "Heading" + beforeSource[(oldProperty + "Caption".Length)..],
                await File.ReadAllTextAsync(source));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData("lang:Type", true)]
    [InlineData("x:Type", false)]
    public async Task datatype_markup_extension_prefix_must_be_a_xaml_namespace(string extension, bool valid)
    {
        var root = Directory.CreateTempSubdirectory("dotnet-mcp-xaml-type-prefix-").FullName;
        try
        {
            var solution = Path.Combine(root, "App.slnx");
            var xaml = Path.Combine(root, "MainWindow.axaml");
            await File.WriteAllTextAsync(solution, "<Solution></Solution>");
            await File.WriteAllTextAsync(xaml, """
                <Window xmlns="https://github.com/avaloniaui"
                        xmlns:lang="http://schemas.microsoft.com/winfx/2006/xaml"
                        xmlns:x="using:SampleApp" xmlns:local="using:SampleApp"
                        lang:Class="SampleApp.MainWindow"
                        lang:DataType="{EXTENSION local:PageModel}">
                    <TextBlock Text="{Binding Caption}" />
                </Window>
                """.Replace("EXTENSION", extension, StringComparison.Ordinal));
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root),
                FakeSolutionLoader.ImmediateWithAvaloniaRenameOnDisk(Path.Combine(root, "lib")));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var query = await fx.Client.CallToolAsync("xaml_resolve_binding",
                new Dictionary<string, object?> { ["path"] = xaml, ["bindingPath"] = "Caption" });
            if (valid)
            {
                Assert.True(query.IsError is not true, InProcessMcpFixture.TextOf(query));
                Assert.Equal(await ResolveAsync(fx, "SampleApp.PageModel.Caption"),
                    Assert.Single(InProcessMcpFixture.Deserialize<XamlResolveBindingResultDto>(query).Items).Handle);
                var type = await AtAsync(fx, xaml, "local:PageModel}", "local:PageModel");
                Assert.Equal(await ResolveAsync(fx, "SampleApp.PageModel"), type.Handle);
            }
            else
            {
                Assert.True(query.IsError is true, InProcessMcpFixture.TextOf(query));
                var (line, column) = Position(xaml, "local:PageModel}", "local:PageModel");
                var result = await fx.Client.CallToolAsync("symbol_resolve_at",
                    new Dictionary<string, object?> { ["path"] = xaml, ["line"] = line, ["column"] = column });
                Assert.True(result.IsError is true, InProcessMcpFixture.TextOf(result));
                Assert.Equal(PolicyErrorCodes.NoSymbolAtPosition, InProcessMcpFixture.Deserialize<PolicyErrorDto>(result).Error);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static async Task<string> ResolveAsync(InProcessMcpFixture fx, string name)
    {
        var result = await fx.Client.CallToolAsync("symbol_resolve", new Dictionary<string, object?> { ["name"] = name });
        Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
        return InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(result).Handle;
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

    private static void AssertMatched(SymbolResolveAtResultDto hit, string path, string containing, string token)
    {
        var (line, column) = Position(path, containing, token);
        Assert.Equal(line, hit.Matched.Line);
        Assert.Equal(column, hit.Matched.Column);
        Assert.Equal(line, hit.Matched.EndLine);
        Assert.Equal(column + token.Length, hit.Matched.EndColumn);
        Assert.Equal(token, hit.Matched.Text);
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
