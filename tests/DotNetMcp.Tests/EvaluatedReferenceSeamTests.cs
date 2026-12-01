using System.Diagnostics;
using System.Text.Json;
using DotNetMcp.Core;
using DotNetMcp.Server;
using Microsoft.CodeAnalysis;
using Xunit.Abstractions;

namespace DotNetMcp.Tests;

public class EvaluatedReferenceSeamTests
{
    private readonly ITestOutputHelper _output;

    public EvaluatedReferenceSeamTests(ITestOutputHelper output) => _output = output;

    [Theory]
    [InlineData("inactive", false)]
    [InlineData("analyzer", false)]
    [InlineData("excluded", false)]
    [InlineData("missing", true)]
    [InlineData("designtime", true)]
    public async Task evaluated_reference_coverage_uses_active_items_and_real_compile_assets(string scenario, bool degraded)
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-evaluated-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var project = Path.Combine(root, "App.csproj");
        var item = scenario switch
        {
            "inactive" => """<Reference Include="Absent" Condition="'$(TargetFramework)' == 'net8.0'"><HintPath>missing.dll</HintPath></Reference>""",
            "missing" => """<Reference Include="Absent"><HintPath>missing.dll</HintPath></Reference>""",
            "designtime" => """<Reference Include="Absent" Condition="'$(DesignTimeBuild)' == 'true'"><HintPath>missing.dll</HintPath></Reference>""",
            "analyzer" => """<PackageReference Include="xunit.analyzers" Version="1.27.0" />""",
            "excluded" => """<PackageReference Include="Newtonsoft.Json" Version="13.0.3" ExcludeAssets="compile" />""",
            _ => throw new InvalidOperationException(),
        };
        await File.WriteAllTextAsync(project, $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>{{item}}</ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Widget.cs"),
            "namespace Target; public class Widget { public static void Run() { } public void Caller() { Run(); } }");
        try
        {
            var build = await RunDotnetAsync("build", project, "-c", "Debug", "--nologo");
            _output.WriteLine("dotnet build:\n" + build);
            var evaluation = scenario == "designtime"
                ? await RunDotnetAsync("msbuild", project, "-property:DesignTimeBuild=true",
                    "-getProperty:TargetFramework", "-getItem:Reference,PackageReference")
                : await RunDotnetAsync("msbuild", project,
                    "-getProperty:TargetFramework", "-getItem:Reference,PackageReference");
            _output.WriteLine("dotnet msbuild evaluated inputs:\n" + evaluation);
            Assert.Contains("net10.0", evaluation, StringComparison.Ordinal);
            if (scenario == "inactive") Assert.DoesNotContain("missing.dll", evaluation, StringComparison.Ordinal);
            if (scenario == "analyzer") Assert.Contains("xunit.analyzers", evaluation, StringComparison.OrdinalIgnoreCase);
            if (scenario == "excluded") Assert.Contains("ExcludeAssets", evaluation, StringComparison.Ordinal);
            if (scenario is "missing" or "designtime") Assert.Contains("missing.dll", evaluation, StringComparison.Ordinal);

            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));
            await WorkspaceReady.OpenUntilReadyAsync(fx, project, WorkspaceReady.MsBuildTimeout);
            var resolved = await fx.Client.CallToolAsync("symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "Target.Widget.Run" });
            Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;
            var arguments = new Dictionary<string, object?> { ["handle"] = handle, ["entireSolution"] = true };
            var references = await fx.Client.CallToolAsync("symbol_find_references", arguments);
            var callers = await fx.Client.CallToolAsync("symbol_find_callers", arguments);
            Assert.True(references.IsError is not true, InProcessMcpFixture.TextOf(references));
            Assert.True(callers.IsError is not true, InProcessMcpFixture.TextOf(callers));
            _output.WriteLine("symbol_find_references:\n" + InProcessMcpFixture.TextOf(references));
            _output.WriteLine("symbol_find_callers:\n" + InProcessMcpFixture.TextOf(callers));
            var referencePage = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(references);
            var callerPage = InProcessMcpFixture.Deserialize<SymbolFindCallersResultDto>(callers);
            Assert.NotEmpty(referencePage.Items);
            Assert.NotEmpty(callerPage.Items);
            if (degraded)
            {
                Assert.Contains("missing.dll", referencePage.Message ?? "", StringComparison.OrdinalIgnoreCase);
                Assert.Contains("missing.dll", callerPage.Message ?? "", StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                Assert.DoesNotContain("may be incomplete", referencePage.Message ?? "", StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("may be incomplete", callerPage.Message ?? "", StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task evaluated_reference_coverage_reports_unknown_without_falling_back_to_inactive_xml()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-evaluated-unknown-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var project = Path.Combine(root, "App.csproj");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Reference Include="Absent" Condition="'$(TargetFramework)' == 'net8.0'"><HintPath>missing.dll</HintPath></Reference></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Widget.cs"),
            "namespace Target; public class Widget { public static void Run() { } public void Caller() { Run(); } }");
        try
        {
            _output.WriteLine("dotnet build:\n" + await RunDotnetAsync("build", project, "-c", "Debug", "--nologo"));
            var roots = TrustedRoots.Create([root]);
            await using var fx = new InProcessMcpFixture(roots, new UnknownReferenceLoader(roots));
            await WorkspaceReady.OpenUntilReadyAsync(fx, project, WorkspaceReady.MsBuildTimeout);
            var resolve = await fx.Client.CallToolAsync("symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "Target.Widget.Run" });
            Assert.True(resolve.IsError is not true, InProcessMcpFixture.TextOf(resolve));
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolve).Handle;
            var references = await fx.Client.CallToolAsync("symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(references.IsError is not true, InProcessMcpFixture.TextOf(references));
            var page = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(references);
            _output.WriteLine("unknown coverage: " + page.Message);
            Assert.Contains("evaluated reference inputs could not be determined", page.Message ?? "", StringComparison.Ordinal);
            Assert.DoesNotContain("missing.dll", page.Message ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task evaluated_reference_coverage_reports_unreadable_assets_as_unknown()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-evaluated-bad-assets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var project = Path.Combine(root, "App.csproj");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="xunit.analyzers" Version="1.27.0" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Widget.cs"),
            "namespace Target; public class Widget { public static void Run() { } public void Caller() { Run(); } }");
        try
        {
            _output.WriteLine("dotnet build:\n" + await RunDotnetAsync("build", project, "-c", "Debug", "--nologo"));
            await File.WriteAllTextAsync(Path.Combine(root, "obj", "project.assets.json"), "{");
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));
            await WorkspaceReady.OpenUntilReadyAsync(fx, project, WorkspaceReady.MsBuildTimeout);
            var resolve = await fx.Client.CallToolAsync("symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "Target.Widget.Run" });
            Assert.True(resolve.IsError is not true, InProcessMcpFixture.TextOf(resolve));
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolve).Handle;
            var result = await fx.Client.CallToolAsync("symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var page = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(result);
            _output.WriteLine("invalid assets coverage: " + page.Message);
            Assert.Contains("package compile assets could not be determined", page.Message ?? "", StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task evaluated_reference_coverage_does_not_read_assets_outside_trusted_roots()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-evaluated-external-assets-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        var external = Path.Combine(root, "external");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(external);
        var project = Path.Combine(workspace, "App.csproj");
        const string plainProject = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="xunit.analyzers" Version="1.27.0" /></ItemGroup>
            </Project>
            """;
        await File.WriteAllTextAsync(project, plainProject);
        await File.WriteAllTextAsync(Path.Combine(workspace, "Widget.cs"),
            "namespace Target; public class Widget { public static void Run() { } public void Caller() { Run(); } }");
        try
        {
            _output.WriteLine("dotnet build:\n" + await RunDotnetAsync("build", project, "-c", "Debug", "--nologo"));
            var externalAssets = Path.Combine(external, "project.assets.json");
            File.Copy(Path.Combine(workspace, "obj", "project.assets.json"), externalAssets);
            await File.WriteAllTextAsync(project, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ProjectAssetsFile>$(MSBuildThisFileDirectory)../external/project.assets.json</ProjectAssetsFile>
                  </PropertyGroup>
                  <ItemGroup><PackageReference Include="xunit.analyzers" Version="1.27.0" /></ItemGroup>
                </Project>
                """);
            _output.WriteLine("dotnet msbuild evaluated assets:\n" +
                await RunDotnetAsync("msbuild", project, "-getProperty:ProjectAssetsFile"));
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([workspace]));
            await WorkspaceReady.OpenUntilReadyAsync(fx, project, WorkspaceReady.MsBuildTimeout);
            var resolve = await fx.Client.CallToolAsync("symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "Target.Widget.Run" });
            Assert.True(resolve.IsError is not true, InProcessMcpFixture.TextOf(resolve));
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolve).Handle;
            var result = await fx.Client.CallToolAsync("symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var page = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(result);
            _output.WriteLine("external assets coverage: " + page.Message);
            Assert.Contains("package compile assets could not be determined", page.Message ?? "", StringComparison.Ordinal);
            Assert.DoesNotContain(externalAssets, page.Message ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private sealed class UnknownReferenceLoader(TrustedRoots roots) : ISolutionLoader
    {
        public async Task<LoadedSolution> OpenAsync(
            string path, IProgress<LoadProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            var loaded = await new MsBuildSolutionLoader(roots).OpenAsync(path, progress, cancellationToken);
            loaded.EvaluatedReferenceInputs = loaded.Solution.Projects.Where(project => project.SupportsCompilation)
                .ToDictionary(project => project.Id, _ => EvaluatedReferenceInputs.Unknown);
            return loaded;
        }
    }

    [Fact]
    public async Task evaluated_reference_coverage_names_missing_real_package_compile_asset()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-evaluated-package-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var projectPath = Path.Combine(root, "App.csproj");
        await File.WriteAllTextAsync(projectPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Widget.cs"),
            "namespace Target; public class Widget { public static void Run() { } public void Caller() { Run(); } }");
        try
        {
            _output.WriteLine("dotnet build:\n" + await RunDotnetAsync("build", projectPath, "-c", "Debug", "--nologo"));
            _output.WriteLine("dotnet msbuild evaluated inputs:\n" + await RunDotnetAsync("msbuild", projectPath,
                "-getProperty:TargetFramework", "-getItem:Reference,PackageReference"));
            await using var loaded = await new MsBuildSolutionLoader(TrustedRoots.Create([root])).OpenAsync(projectPath);
            var project = Assert.Single(loaded.Solution.Projects);
            var packageReference = Assert.Single(project.MetadataReferences.OfType<PortableExecutableReference>(),
                reference => string.Equals(Path.GetFileName(reference.FilePath), "Newtonsoft.Json.dll", StringComparison.OrdinalIgnoreCase));
            _output.WriteLine("removed loaded compile reference: " + packageReference.FilePath);
            var stripped = loaded.Solution.RemoveMetadataReference(project.Id, packageReference);
            using var session = new WorkspaceSession(loaded, epoch: 1, solution: stripped);
            var service = new LanguageAdapters([new RoslynLanguageAdapter(new GeneratorQueryService())]);
            var (resolved, resolveError) = await service.ResolveByNameAsync(session, "Target.Widget.Run", project.Id.Id.ToString("D"));
            Assert.Null(resolveError);
            Assert.NotNull(resolved);
            var (page, error) = await service.FindReferencesAsync(session, resolved.Handle, entireSolution: true, limit: 50, cursor: null);
            Assert.Null(error);
            Assert.NotNull(page);
            _output.WriteLine("reference coverage: " + page.Message);
            Assert.Contains("newtonsoft.json", page.Message ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Contains("stale snapshot", page.Message ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task evaluated_reference_coverage_names_package_compile_file_missing_on_disk()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-evaluated-missing-asset-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var package = Path.Combine(root, "packages", "newtonsoft.json", "13.0.3");
        var project = Path.Combine(root, "App.csproj");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <RestorePackagesPath>$(MSBuildThisFileDirectory)packages</RestorePackagesPath>
              </PropertyGroup>
              <ItemGroup><PackageReference Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Widget.cs"),
            "namespace Target; public class Widget { public static void Run() { } public void Caller() { Run(); } }");
        try
        {
            _output.WriteLine("dotnet build:\n" + await RunDotnetAsync("build", project, "-c", "Debug", "--nologo"));
            _output.WriteLine("dotnet msbuild evaluated inputs:\n" + await RunDotnetAsync("msbuild", project,
                "-getProperty:TargetFramework", "-getItem:Reference,PackageReference"));
            using var assets = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "obj", "project.assets.json")));
            var compile = assets.RootElement.GetProperty("targets").GetProperty("net10.0")
                .GetProperty("Newtonsoft.Json/13.0.3").GetProperty("compile");
            var relativeAsset = Assert.Single(compile.EnumerateObject()).Name.Replace('/', Path.DirectorySeparatorChar);
            var file = Path.Combine(package, relativeAsset);
            Assert.True(File.Exists(file), file);
            File.Delete(file);
            Assert.False(File.Exists(file));
            _output.WriteLine("deleted test-owned package compile asset: " + file);

            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));
            await WorkspaceReady.OpenUntilReadyAsync(fx, project, WorkspaceReady.MsBuildTimeout);
            var resolve = await fx.Client.CallToolAsync("symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "Target.Widget.Run" });
            Assert.True(resolve.IsError is not true, InProcessMcpFixture.TextOf(resolve));
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolve).Handle;
            var result = await fx.Client.CallToolAsync("symbol_find_references",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var page = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(result);
            _output.WriteLine("reference coverage: " + page.Message);
            Assert.NotEmpty(page.Items);
            Assert.Contains("newtonsoft.json", page.Message ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Contains("missing package asset", page.Message ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task evaluated_reference_coverage_uses_each_inner_target_framework()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-evaluated-multi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var projectPath = Path.Combine(root, "Multi.csproj");
        await File.WriteAllTextAsync(projectPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFrameworks>net8.0;net10.0</TargetFrameworks></PropertyGroup>
              <ItemGroup><Reference Include="Absent" Condition="'$(TargetFramework)' == 'net8.0'"><HintPath>missing.dll</HintPath></Reference></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Widget.cs"),
            "namespace Target; public class Widget { public static void Run() { } public void Caller() { Run(); } }");
        try
        {
            _output.WriteLine("dotnet build:\n" + await RunDotnetAsync("build", projectPath, "-c", "Debug", "--nologo"));
            foreach (var tfm in new[] { "net8.0", "net10.0" })
            {
                var evaluated = await RunDotnetAsync("msbuild", projectPath, "-property:TargetFramework=" + tfm,
                    "-getProperty:TargetFramework", "-getItem:Reference,PackageReference");
                _output.WriteLine("dotnet msbuild " + tfm + ":\n" + evaluated);
                if (tfm == "net8.0") Assert.Contains("missing.dll", evaluated, StringComparison.Ordinal);
                else Assert.DoesNotContain("missing.dll", evaluated, StringComparison.Ordinal);
            }

            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));
            await WorkspaceReady.OpenUntilReadyAsync(fx, projectPath, WorkspaceReady.MsBuildTimeout);
            var listing = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(listing).Projects;
            Assert.Equal(2, projects.Count);
            foreach (var tfm in new[] { "net8.0", "net10.0" })
            {
                var project = Assert.Single(projects, candidate => candidate.TargetFramework == tfm);
                var resolve = await fx.Client.CallToolAsync("symbol_resolve",
                    new Dictionary<string, object?> { ["name"] = "Target.Widget.Run", ["projectId"] = project.ProjectId });
                Assert.True(resolve.IsError is not true, InProcessMcpFixture.TextOf(resolve));
                var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolve).Handle;
                var references = await fx.Client.CallToolAsync("symbol_find_references",
                    new Dictionary<string, object?> { ["handle"] = handle });
                Assert.True(references.IsError is not true, InProcessMcpFixture.TextOf(references));
                _output.WriteLine("references " + tfm + ":\n" + InProcessMcpFixture.TextOf(references));
                var page = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(references);
                Assert.NotEmpty(page.Items);
                if (tfm == "net8.0") Assert.Contains("missing.dll", page.Message ?? "", StringComparison.OrdinalIgnoreCase);
                else Assert.DoesNotContain("may be incomplete", page.Message ?? "", StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static async Task<string> RunDotnetAsync(params string[] args)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(30));
        var output = await stdout;
        Assert.True(process.ExitCode == 0, output + await stderr);
        return output;
    }
}
