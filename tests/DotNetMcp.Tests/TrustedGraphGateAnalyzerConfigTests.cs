using DotNetMcp.Server;
using Microsoft.CodeAnalysis.MSBuild;

namespace DotNetMcp.Tests;

public class TrustedGraphGateAnalyzerConfigTests
{
    [Fact]
    public async Task inherited_analyzer_config_outside_project_root_is_rejected()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-config-parent-" + Guid.NewGuid().ToString("N"));
        var projectDir = Path.Combine(root, "Project");
        Directory.CreateDirectory(projectDir);
        var parentConfig = Path.Combine(root, ".editorconfig");
        var localConfig = Path.Combine(projectDir, ".globalconfig");
        var projectPath = Path.Combine(projectDir, "App.csproj");
        await File.WriteAllTextAsync(parentConfig, "root = true\n[*.cs]\nindent_size = 4\n");
        await File.WriteAllTextAsync(localConfig, "is_global = true\ndotnet_diagnostic.CA1000.severity = none\n");
        await File.WriteAllTextAsync(projectPath,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        await File.WriteAllTextAsync(Path.Combine(projectDir, "Class1.cs"), "public class Class1 { }");
        try
        {
            MsBuildBootstrap.EnsureRegistered();
            var workspace = MSBuildWorkspace.Create();
            await using var loaded = new LoadedSolution(workspace, (await workspace.OpenProjectAsync(projectPath)).Solution, []);
            var paths = Assert.Single(loaded.Solution.Projects).AnalyzerConfigDocuments.Select(document => document.FilePath).ToArray();
            Assert.Contains(parentConfig, paths);
            Assert.Contains(localConfig, paths);
            var error = Assert.Throws<LoadedGraphOutsideTrustedRootsException>(() =>
                TrustedGraphGate.EnsureLoadedSolutionUnderRoots(loaded, TrustedRoots.Create([projectDir])));
            Assert.Equal(parentConfig, error.Path);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task analyzer_configs_inside_project_root_are_accepted()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-config-inside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var editorConfig = Path.Combine(root, ".editorconfig");
        var globalConfig = Path.Combine(root, ".globalconfig");
        var projectPath = Path.Combine(root, "App.csproj");
        await File.WriteAllTextAsync(editorConfig, "root = true\n[*.cs]\nindent_size = 4\n");
        await File.WriteAllTextAsync(globalConfig, "is_global = true\ndotnet_diagnostic.CA1000.severity = none\n");
        await File.WriteAllTextAsync(projectPath,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        await File.WriteAllTextAsync(Path.Combine(root, "Class1.cs"), "public class Class1 { }");
        try
        {
            await using var loaded = await new MsBuildSolutionLoader(TrustedRoots.Create([root])).OpenAsync(projectPath);
            var paths = Assert.Single(loaded.Solution.Projects).AnalyzerConfigDocuments.Select(document => document.FilePath).ToArray();
            Assert.Contains(editorConfig, paths);
            Assert.Contains(globalConfig, paths);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
