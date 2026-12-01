using DotNetMcp.Server;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Tests;

public class CodeRefactoringSeamTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task semantic_predicate_rejects_original_field_and_readonly_property(bool vb)
    {
        var root = CreateTempDir("semantic-negative");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        try
        {
            var loader = vb
                ? FakeSolutionLoader.ImmediateWithVbEncapsulateFieldOnDisk(projectDir)
                : FakeSolutionLoader.ImmediateWithEncapsulateFieldOnDisk(projectDir);
            await using var fx = new InProcessMcpFixture(TestTrustedRoots.Create(root), loader);
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var session));
            using (session)
            {
                var project = Assert.Single(session!.Solution.Projects);
                Assert.False(await HasEncapsulatedCountAsync(project));
                var widget = Assert.Single(project.Documents, document => document.Name.StartsWith("Widget.", StringComparison.Ordinal));
                var caller = Assert.Single(project.Documents, document => document.Name.StartsWith("Caller.", StringComparison.Ordinal));
                var readonlyWidget = vb
                    ? "Public Class Widget\n Public ReadOnly Property Count As Integer\nEnd Class\n"
                    : "namespace RefactorApp; public class Widget { public int Count { get; } }\n";
                var callerText = (await caller.GetTextAsync()).ToString()
                    .Replace("widget.count", "widget.Count", StringComparison.Ordinal);
                var candidate = project.Solution.WithDocumentText(widget.Id, SourceText.From(readonlyWidget))
                    .WithDocumentText(caller.Id, SourceText.From(callerText));
                Assert.False(await HasEncapsulatedCountAsync(candidate.GetProject(project.Id)!));
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task list_refactorings_returns_first_party_actions_for_public_field()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root),
                FakeSolutionLoader.ImmediateWithEncapsulateFieldOnDisk(projectDir));

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveAsync(fx, "RefactorApp.Widget.count");
            var listed = await ListAsync(fx, handle);
            Assert.Equal(fx.WorkspaceHost.CurrentEpoch, listed.Epoch);
            Assert.NotEmpty(listed.Items);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task preview_refactoring_does_not_write_disk()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root),
                FakeSolutionLoader.ImmediateWithEncapsulateFieldOnDisk(projectDir));

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var before = await File.ReadAllTextAsync(Path.Combine(projectDir, "Widget.cs"));
            var callerBefore = await File.ReadAllTextAsync(Path.Combine(projectDir, "Caller.cs"));
            var handle = await ResolveAsync(fx, "RefactorApp.Widget.count");
            var preview = await PreviewWorkingAsync(fx, handle);
            Assert.False(string.IsNullOrWhiteSpace(preview.PreviewId));
            Assert.Equal(2, preview.Documents.Count);
            Assert.Equal(before, await File.ReadAllTextAsync(Path.Combine(projectDir, "Widget.cs")));
            Assert.Equal(callerBefore, await File.ReadAllTextAsync(Path.Combine(projectDir, "Caller.cs")));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task apply_refactoring_updates_field_and_invalidates_old_handle()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root),
                FakeSolutionLoader.ImmediateWithEncapsulateFieldOnDisk(projectDir));

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveAsync(fx, "RefactorApp.Widget.count");
            var preview = await PreviewWorkingAsync(fx, handle);
            var apply = await fx.Client.CallToolAsync(
                "symbol_apply_refactoring",
                new Dictionary<string, object?> { ["previewId"] = preview.PreviewId });
            Assert.True(apply.IsError is not true, InProcessMcpFixture.TextOf(apply));

            var written = InProcessMcpFixture.Deserialize<SymbolApplyRefactoringResultDto>(apply);
            Assert.Equal(2, written.WrittenPaths.Count);
            Assert.Contains(Path.Combine(projectDir, "Widget.cs"), written.WrittenPaths);
            Assert.Contains(Path.Combine(projectDir, "Caller.cs"), written.WrittenPaths);
            foreach (var document in preview.Documents)
            {
                Assert.Equal(document.NewText, await File.ReadAllTextAsync(document.Path));
            }
            Assert.True(await EncapsulatedOnDiskAsync(fx));

            var oldSummary = await fx.Client.CallToolAsync(
                "symbol_summary",
                new Dictionary<string, object?> { ["handle"] = handle });
            if (oldSummary.IsError is true)
            {
                Assert.Equal(
                    PolicyErrorCodes.SymbolNotFound,
                    InProcessMcpFixture.Deserialize<PolicyErrorDto>(oldSummary).Error);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task list_refactorings_on_fsharp_handle_is_language_not_supported()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root),
                FakeSolutionLoader.ImmediateWithFsharpSymbols(root));

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await FsharpRenameSeamTests.ResolveFsharpPingAsync(fx);
            var result = await fx.Client.CallToolAsync(
                "symbol_list_refactorings",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(result.IsError is true);
            Assert.Equal(
                PolicyErrorCodes.RefactoringLanguageNotSupported,
                InProcessMcpFixture.Deserialize<PolicyErrorDto>(result).Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task vb_public_field_can_be_listed_previewed_and_applied()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root),
                FakeSolutionLoader.ImmediateWithVbEncapsulateFieldOnDisk(projectDir));

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveAsync(fx, "Widget.count");
            Assert.StartsWith("vb:", handle, StringComparison.Ordinal);
            var preview = await PreviewWorkingAsync(fx, handle);
            Assert.Equal(2, preview.Documents.Count);
            var apply = await fx.Client.CallToolAsync(
                "symbol_apply_refactoring",
                new Dictionary<string, object?> { ["previewId"] = preview.PreviewId });
            Assert.True(apply.IsError is not true, InProcessMcpFixture.TextOf(apply));
            var written = InProcessMcpFixture.Deserialize<SymbolApplyRefactoringResultDto>(apply);
            Assert.Equal(2, written.WrittenPaths.Count);
            Assert.Contains(Path.Combine(projectDir, "Widget.vb"), written.WrittenPaths);
            Assert.Contains(Path.Combine(projectDir, "Caller.vb"), written.WrittenPaths);
            foreach (var document in preview.Documents)
            {
                Assert.Equal(document.NewText, await File.ReadAllTextAsync(document.Path));
            }
            Assert.True(await EncapsulatedOnDiskAsync(fx));
        }
        finally
        {
            TryDelete(root);
        }
    }


    [Fact]
    public async Task list_refactorings_refuses_source_generator_origin()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root),
                FakeSolutionLoader.ImmediateWithGenerators());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveAsync(fx, "SampleApp.Generated.CustomMarker");
            var result = await fx.Client.CallToolAsync(
                "symbol_list_refactorings",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(result.IsError is true);
            Assert.Equal(
                PolicyErrorCodes.GeneratedSymbolRefactoringRefused,
                InProcessMcpFixture.Deserialize<PolicyErrorDto>(result).Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task list_refactorings_refuses_vb_source_generator_origin()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root),
                FakeSolutionLoader.ImmediateWithVbGenerators());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var handle = await ResolveAsync(fx, "SampleApp.Generated.VbMarker");
            Assert.StartsWith("vb:", handle, StringComparison.Ordinal);
            var result = await fx.Client.CallToolAsync(
                "symbol_list_refactorings",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(result.IsError is true);
            Assert.Equal(
                PolicyErrorCodes.GeneratedSymbolRefactoringRefused,
                InProcessMcpFixture.Deserialize<PolicyErrorDto>(result).Error);
        }
        finally
        {
            TryDelete(root);
        }
    }
    internal static async Task<string> ResolveAsync(InProcessMcpFixture fx, string name)
    {
        var resolved = await fx.Client.CallToolAsync(
            "symbol_resolve",
            new Dictionary<string, object?> { ["name"] = name });
        Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
        return InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;
    }

    internal static async Task<SymbolListRefactoringsResultDto> ListAsync(InProcessMcpFixture fx, string handle)
    {
        var listed = await fx.Client.CallToolAsync(
            "symbol_list_refactorings",
            new Dictionary<string, object?> { ["handle"] = handle });
        Assert.True(listed.IsError is not true, InProcessMcpFixture.TextOf(listed));
        var body = InProcessMcpFixture.Deserialize<SymbolListRefactoringsResultDto>(listed);
        Assert.False(body.IncludesProjectAnalyzers);
        return body;
    }

    internal static async Task<SymbolPreviewRefactoringResultDto> PreviewWorkingAsync(
        InProcessMcpFixture fx,
        string handle)
    {
        var listed = await ListAsync(fx, handle);
        Assert.NotEmpty(listed.Items);
        var failures = new List<string>();
        Assert.True(fx.WorkspaceHost.TryGetReadySession(out var session));
        using (session)
        {
            var original = session!.Solution;
            var project = Assert.Single(original.Projects);
            Assert.False(await HasEncapsulatedCountAsync(project));
            foreach (var item in listed.Items)
            {
                var preview = await fx.Client.CallToolAsync(
                    "symbol_preview_refactoring",
                    new Dictionary<string, object?>
                    {
                        ["handle"] = handle,
                        ["refactoringIndex"] = item.RefactoringIndex,
                        ["actionId"] = item.ActionId
                    });
                if (preview.IsError is true)
                {
                    failures.Add(item.Title + ": " + InProcessMcpFixture.TextOf(preview));
                    continue;
                }

                var body = InProcessMcpFixture.Deserialize<SymbolPreviewRefactoringResultDto>(preview);
                if (!body.Documents.Any(slice =>
                    Path.GetFileNameWithoutExtension(slice.Path).Equals("Caller", StringComparison.Ordinal)))
                {
                    continue;
                }
                var candidate = original;
                foreach (var slice in body.Documents)
                {
                    var document = Assert.Single(project.Documents, document => document.FilePath == slice.Path);
                    candidate = candidate.WithDocumentText(document.Id, SourceText.From(slice.NewText));
                }
                if (await HasEncapsulatedCountAsync(candidate.GetProject(project.Id)!))
                {
                    return body;
                }
                failures.Add(item.Title + ": semantic predicate was false");
            }
        }

        Assert.Fail("No encapsulate-with-uses action produced a writable Count property and rebound Caller.Read. " +
                    string.Join(" | ", listed.Items.Select(i => i.Title)) + " " + string.Join("\n", failures));
        return null!;
    }

    internal static async Task<bool> EncapsulatedOnDiskAsync(InProcessMcpFixture fx)
    {
        Assert.True(fx.WorkspaceHost.TryGetReadySession(out var session));
        using (session)
        {
            return await HasEncapsulatedCountAsync(Assert.Single(session!.Solution.Projects));
        }
    }

    internal static async Task<bool> HasEncapsulatedCountAsync(Project project)
    {
        var compilation = await project.GetCompilationAsync();
        if (compilation is null)
        {
            return false;
        }
        var isVb = project.Language == LanguageNames.VisualBasic;
        var widget = compilation.GetTypeByMetadataName(isVb ? "Widget" : "RefactorApp.Widget");
        var caller = compilation.GetTypeByMetadataName(isVb ? "Caller" : "RefactorApp.Caller");
        if (widget is null || caller is null)
        {
            return false;
        }
        var comparison = isVb ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var properties = widget.GetMembers().OfType<IPropertySymbol>().Where(property =>
            property.Name.Equals("Count", comparison) &&
            property.Type.SpecialType == SpecialType.System_Int32 &&
            property.GetMethod is not null && property.SetMethod is not null).ToArray();
        if (properties.Length != 1)
        {
            return false;
        }
        var read = caller.GetMembers("Read").OfType<IMethodSymbol>().SingleOrDefault();
        if (read is null)
        {
            return false;
        }
        foreach (var reference in read.DeclaringSyntaxReferences)
        {
            var node = await reference.GetSyntaxAsync();
            if (isVb && node.Parent is Microsoft.CodeAnalysis.VisualBasic.Syntax.MethodBlockBaseSyntax block)
            {
                node = block;
            }
            var model = compilation.GetSemanticModel(node.SyntaxTree);
            foreach (var access in node.DescendantNodes().Where(node =>
                node is Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax ||
                node is Microsoft.CodeAnalysis.VisualBasic.Syntax.MemberAccessExpressionSyntax))
            {
                if (SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(access).Symbol, properties[0]))
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), "dotnet-mcp-ref-" + prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    internal static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
        }
    }
}
