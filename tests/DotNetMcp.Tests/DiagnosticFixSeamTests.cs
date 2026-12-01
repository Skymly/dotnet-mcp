using DotNetMcp.Server;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DotNetMcp.Tests;

public class DiagnosticFixSeamTests
{
    [Fact]
    public async Task document_fix_all_preview_and_apply_resolve_list_and_leave_unrelated_diagnostic()
    {
        var root = CreateTempDir("document-fix-all");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        var path = Path.Combine(projectDir, "Broken.cs");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]), FakeSolutionLoader.ImmediateWithDocumentFixAllRemainderOnDisk(projectDir));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var before = await File.ReadAllBytesAsync(path);
            var projectId = await FirstProjectIdAsync(fx);
            var diagnostics = (await ProjectDiagnosticsAsync(fx, projectId)).Items;
            Assert.Equal(3, diagnostics.Count(item => item.Id == "CS0246"));
            var occurrence = diagnostics.First(item =>
                item.Id == "CS0246" && item.Message.Contains("List", StringComparison.Ordinal));
            var preview = await PreviewWorkingFixAsync(fx, occurrence, scope: "document");
            Assert.Equal(before, await File.ReadAllBytesAsync(path));
            var slice = Assert.Single(preview.Documents);
            Assert.Equal(path, slice.Path);
            var apply = await fx.Client.CallToolAsync(
                "diagnostics_apply_fix", new Dictionary<string, object?> { ["previewId"] = preview.PreviewId });
            Assert.True(apply.IsError is not true, InProcessMcpFixture.TextOf(apply));
            var written = InProcessMcpFixture.Deserialize<DiagnosticsApplyFixResultDto>(apply);
            Assert.Equal(path, Assert.Single(written.WrittenPaths));
            Assert.Equal(slice.NewText, await File.ReadAllTextAsync(path));
            var remaining = (await ProjectDiagnosticsAsync(fx, projectId)).Items.Where(item => item.Id == "CS0246").ToArray();
            Assert.Contains("MissingWidget", Assert.Single(remaining).Message, StringComparison.Ordinal);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var session));
            using (session)
            {
                var project = Assert.Single(session!.Solution.Projects);
                var document = Assert.Single(project.Documents);
                var tree = await document.GetSyntaxTreeAsync();
                var compilation = await project.GetCompilationAsync();
                var model = compilation!.GetSemanticModel(tree!);
                var uses = (await tree!.GetRootAsync()).DescendantNodes().OfType<GenericNameSyntax>()
                    .Where(name => name.Identifier.ValueText == "List").ToArray();
                Assert.Equal(2, uses.Length);
                foreach (var use in uses)
                {
                    var type = Assert.IsAssignableFrom<INamedTypeSymbol>(model.GetTypeInfo(use).Type);
                    Assert.Equal("System.Collections.Generic.List<T>", type.OriginalDefinition.ToDisplayString());
                }
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [LinuxFact]
    public async Task case_sensitive_fix_locator_keeps_distinct_files_at_same_coordinates()
    {
        var root = Path.Combine("/tmp", "dotnet-mcp-case-fix-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithCaseSensitiveFixPathsOnDisk(projectDir));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var lower = Path.Combine(projectDir, "case.cs");
            var upper = Path.Combine(projectDir, "Case.cs");
            Assert.NotEqual(await File.ReadAllBytesAsync(lower), await File.ReadAllBytesAsync(upper));
            Assert.NotEqual(await InodeAsync(lower), await InodeAsync(upper));
            var projectId = await FirstProjectIdAsync(fx);
            var diagnostics = (await ProjectDiagnosticsAsync(fx, projectId)).Items;
            var lowerDiagnostic = Assert.Single(diagnostics, d => d.Id == "CS0246" && d.FilePath == lower);
            var upperDiagnostic = Assert.Single(diagnostics, d => d.Id == "CS0246" && d.FilePath == upper);
            Assert.Equal(lowerDiagnostic.Line, upperDiagnostic.Line);
            Assert.Equal(lowerDiagnostic.Column, upperDiagnostic.Column);
            var lowerArgs = Locator(lowerDiagnostic);
            lowerArgs.Remove("endLine");
            lowerArgs.Remove("endColumn");
            var lowerResult = await fx.Client.CallToolAsync("diagnostics_list_fixes", lowerArgs);
            Assert.True(lowerResult.IsError is not true, InProcessMcpFixture.TextOf(lowerResult));
            var lowerItems = InProcessMcpFixture.Deserialize<DiagnosticsListFixesResultDto>(lowerResult).Items;
            var fix = Assert.Single(lowerItems, i => i.Title.Contains("using System.Collections.Generic", StringComparison.Ordinal));
            var upperArgs = Locator(upperDiagnostic);
            upperArgs.Remove("endLine");
            upperArgs.Remove("endColumn");
            var upperResult = await fx.Client.CallToolAsync("diagnostics_list_fixes", upperArgs);
            Assert.True(upperResult.IsError is not true, InProcessMcpFixture.TextOf(upperResult));
            var upperItems = InProcessMcpFixture.Deserialize<DiagnosticsListFixesResultDto>(upperResult).Items;
            Assert.DoesNotContain(upperItems, i => i.Title.Contains("System.Collections.Generic", StringComparison.Ordinal));
            lowerArgs["fixIndex"] = fix.FixIndex;
            lowerArgs["actionId"] = fix.ActionId;
            var preview = await fx.Client.CallToolAsync("diagnostics_preview_fix", lowerArgs);
            Assert.True(preview.IsError is not true, InProcessMcpFixture.TextOf(preview));
            var document = Assert.Single(InProcessMcpFixture.Deserialize<DiagnosticsPreviewFixResultDto>(preview).Documents);
            Assert.Equal(lower, document.Path);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static async Task<string> InodeAsync(string path)
    {
        var start = new System.Diagnostics.ProcessStartInfo("stat")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            ArgumentList = { "-c", "%d:%i", path }
        };
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, error);
        return output.Trim();
    }

    [Fact]
    public async Task list_fixes_returns_first_party_actions_for_missing_using()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithMissingUsingOnDisk(projectDir));

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var occurrence = await FirstCs0246Async(fx);
            var listed = await ListFixesAsync(fx, occurrence);
            Assert.Equal(fx.WorkspaceHost.CurrentEpoch, listed.Epoch);
            Assert.NotEmpty(listed.Items);
            Assert.Contains(listed.Items, i =>
                i.Title.Contains("System.Collections.Generic", StringComparison.Ordinal) ||
                i.Title.Contains("using", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task list_fixes_unknown_locator_is_diagnostic_not_found()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithMissingUsingOnDisk(projectDir));

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var projectId = await FirstProjectIdAsync(fx);
            var result = await fx.Client.CallToolAsync(
                "diagnostics_list_fixes",
                new Dictionary<string, object?>
                {
                    ["projectId"] = projectId,
                    ["diagnosticId"] = "CS0000"
                });
            Assert.True(result.IsError is true);
            Assert.Equal(
                PolicyErrorCodes.DiagnosticNotFound,
                InProcessMcpFixture.Deserialize<PolicyErrorDto>(result).Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task preview_fix_does_not_write_disk()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithMissingUsingOnDisk(projectDir));

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var before = await File.ReadAllTextAsync(Path.Combine(projectDir, "Broken.cs"));
            var occurrence = await FirstCs0246Async(fx);
            var preview = await PreviewWorkingFixAsync(fx, occurrence);
            Assert.False(string.IsNullOrWhiteSpace(preview.PreviewId));
            Assert.NotEmpty(preview.Documents);
            Assert.Contains(preview.Documents, d =>
                d.NewText.Contains("System.Collections.Generic", StringComparison.Ordinal));
            Assert.Equal(before, await File.ReadAllTextAsync(Path.Combine(projectDir, "Broken.cs")));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task apply_fix_clears_csharp_missing_using()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithMissingUsingOnDisk(projectDir));

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var occurrence = await FirstCs0246Async(fx);
            var preview = await PreviewWorkingFixAsync(fx, occurrence);
            var apply = await fx.Client.CallToolAsync(
                "diagnostics_apply_fix",
                new Dictionary<string, object?> { ["previewId"] = preview.PreviewId });
            Assert.True(apply.IsError is not true, InProcessMcpFixture.TextOf(apply));

            var after = await File.ReadAllTextAsync(Path.Combine(projectDir, "Broken.cs"));
            Assert.Contains("System.Collections.Generic", after, StringComparison.Ordinal);

            var remaining = await ProjectDiagnosticsAsync(fx, occurrence.ProjectId);
            Assert.DoesNotContain(remaining.Items, d =>
                d.Id == "CS0246" &&
                d.FilePath is not null &&
                d.FilePath.EndsWith("Broken.cs", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task apply_fix_expired_preview_is_distinguishable()
    {
        var root = CreateTempDir("root");
        var projectDir = Path.Combine(root, "lib");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-08-19T00:00:00Z"));

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithMissingUsingOnDisk(projectDir),
                new WorkspaceHostOptions { TimeProvider = clock, WorkspaceEditPreviewTtl = TimeSpan.FromMinutes(5) });

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var occurrence = await FirstCs0246Async(fx);
            var preview = await PreviewWorkingFixAsync(fx, occurrence);
            clock.Advance(TimeSpan.FromMinutes(6));

            var apply = await fx.Client.CallToolAsync(
                "diagnostics_apply_fix",
                new Dictionary<string, object?> { ["previewId"] = preview.PreviewId });
            Assert.True(apply.IsError is true);
            Assert.Equal(
                PolicyErrorCodes.PreviewExpired,
                InProcessMcpFixture.Deserialize<PolicyErrorDto>(apply).Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task list_fixes_on_fsharp_project_is_language_not_supported()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "Mixed.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithFsharpSymbols(root));

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(
                await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>()));
            var fs = Assert.Single(projects.Projects, p => p.Language == "fsharp");
            var result = await fx.Client.CallToolAsync(
                "diagnostics_list_fixes",
                new Dictionary<string, object?>
                {
                    ["projectId"] = fs.ProjectId,
                    ["diagnosticId"] = "FS0039"
                });
            Assert.True(result.IsError is true);
            Assert.Equal(
                PolicyErrorCodes.FixLanguageNotSupported,
                InProcessMcpFixture.Deserialize<PolicyErrorDto>(result).Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task list_fixes_reports_degraded_when_analyzer_reference_is_unresolved()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithUnresolvedAnalyzerDegraded());

            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var listed = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(listed);
            var consumer = Assert.Single(projects.Projects, p => p.Name == "GenConsumer");
            var page = await ProjectDiagnosticsAsync(fx, consumer.ProjectId);
            var occurrence = page.Items.FirstOrDefault(d => d.Id is "CS0103" or "CS0246");
            Assert.NotNull(occurrence);

            var fixes = await ListFixesAsync(fx, occurrence!);

            Assert.True(fixes.Degraded);
            Assert.NotNull(fixes.DegradedReason);
            Assert.Contains("SourceGen.Generators.dll", fixes.DegradedReason, StringComparison.Ordinal);
            Assert.Contains("source generator", fixes.DegradedReason, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("dotnet build", fixes.DegradedReason, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDelete(root);
        }
    }

    internal static async Task<DiagnosticItemDto> FirstCs0246Async(InProcessMcpFixture fx)
    {
        var projectId = await FirstProjectIdAsync(fx);
        var page = await ProjectDiagnosticsAsync(fx, projectId);
        var hit = page.Items.FirstOrDefault(d => d.Id is "CS0246" or "CS0103" or "BC30002" or "BC30451");
        Assert.NotNull(hit);
        return hit!;
    }

    internal static async Task<string> FirstProjectIdAsync(InProcessMcpFixture fx)
    {
        var listed = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
        Assert.True(listed.IsError is not true, InProcessMcpFixture.TextOf(listed));
        var body = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(listed);
        return Assert.Single(body.Projects).ProjectId;
    }

    internal static async Task<ProjectDiagnosticsResultDto> ProjectDiagnosticsAsync(
        InProcessMcpFixture fx,
        string projectId)
    {
        var result = await fx.Client.CallToolAsync(
            "project_diagnostics",
            new Dictionary<string, object?> { ["projectId"] = projectId, ["limit"] = 100 });
        Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
        return InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(result);
    }

    internal static async Task<DiagnosticsListFixesResultDto> ListFixesAsync(
        InProcessMcpFixture fx,
        DiagnosticItemDto occurrence)
    {
        var result = await fx.Client.CallToolAsync(
            "diagnostics_list_fixes",
            Locator(occurrence));
        Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
        var listed = InProcessMcpFixture.Deserialize<DiagnosticsListFixesResultDto>(result);
        Assert.False(listed.IncludesProjectAnalyzers);
        return listed;
    }

    internal static async Task<DiagnosticsPreviewFixResultDto> PreviewWorkingFixAsync(
        InProcessMcpFixture fx,
        DiagnosticItemDto occurrence,
        string scope = "occurrence")
    {
        var listed = await ListFixesAsync(fx, occurrence);
        Assert.NotEmpty(listed.Items);
        foreach (var item in listed.Items)
        {
            var args = Locator(occurrence);
            args["fixIndex"] = item.FixIndex;
            args["actionId"] = item.ActionId;
            args["scope"] = scope;
            var preview = await fx.Client.CallToolAsync("diagnostics_preview_fix", args);
            if (preview.IsError is true)
            {
                continue;
            }

            var body = InProcessMcpFixture.Deserialize<DiagnosticsPreviewFixResultDto>(preview);
            if (body.Documents.Any(d => d.NewText.Contains("System.Collections.Generic", StringComparison.Ordinal)))
            {
                return body;
            }
        }

        Assert.Fail("No Diagnostic fix preview mentioned System.Collections.Generic. " +
                    string.Join(" | ", listed.Items.Select(i => i.Title)));
        return null!;
    }

    internal static Dictionary<string, object?> Locator(DiagnosticItemDto occurrence) => new()
    {
        ["projectId"] = occurrence.ProjectId,
        ["diagnosticId"] = occurrence.Id,
        ["filePath"] = occurrence.FilePath,
        ["line"] = occurrence.Line,
        ["column"] = occurrence.Column,
        ["endLine"] = occurrence.EndLine,
        ["endColumn"] = occurrence.EndColumn
    };

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), "dotnet-mcp-fix-" + prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string dir)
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
