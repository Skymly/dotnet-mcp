using System.Diagnostics;
using DotNetMcp.Server;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit.Abstractions;

namespace DotNetMcp.Tests;

public class ProjectSummaryTfmTests
{
    private readonly ITestOutputHelper _output;

    public ProjectSummaryTfmTests(ITestOutputHelper output) => _output = output;

    [Theory]
    [InlineData(false, "App")]
    [InlineData(true, "App")]
    [InlineData(false, "App (net7.0)")]
    public async Task workspace_lists_evaluated_tfm_without_generated_editorconfig_or_framework_symbols(
        bool staleConfig, string projectName)
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-tfm-no-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var project = Path.Combine(root, projectName + ".csproj");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <GenerateMSBuildEditorConfigFile>false</GenerateMSBuildEditorConfigFile>
                <DisableImplicitFrameworkDefines>true</DisableImplicitFrameworkDefines>
              </PropertyGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "App.cs"), "public class App { }");
        if (staleConfig)
        {
            await File.WriteAllTextAsync(Path.Combine(root, ".globalconfig"),
                "is_global = true\nbuild_property.TargetFramework = net7.0\n");
        }
        try
        {
            await RunDotnetAsync("restore", project);
            var tfm = (await RunDotnetAsync("msbuild", project, "-getProperty:TargetFramework")).Trim();
            Assert.Equal("net8.0", tfm);
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));
            await WorkspaceReady.OpenUntilReadyAsync(fx, project, WorkspaceReady.MsBuildTimeout);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var session));
            Assert.NotNull(session);
            using (session)
            {
                var options = Assert.Single(session.Solution.Projects).AnalyzerOptions.AnalyzerConfigOptionsProvider.GlobalOptions;
                var hasTfm = options.TryGetValue("build_property.TargetFramework", out var configTfm);
                Assert.Equal(staleConfig, hasTfm);
                if (staleConfig) Assert.Equal("net7.0", configTfm);
            }
            var result = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var row = Assert.Single(InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(result).Projects);
            _output.WriteLine($"dotnet msbuild TargetFramework: {tfm}; workspace_list_projects TargetFramework: {row.TargetFramework ?? "<null>"}");
            Assert.Equal(tfm, row.TargetFramework);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task restored_net48_workspace_summary_matches_evaluated_target_framework()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-net48-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var project = Path.Combine(root, "Legacy.csproj");
        await File.WriteAllTextAsync(project,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup></Project>");
        await File.WriteAllTextAsync(Path.Combine(root, "Legacy.cs"), "public class Legacy { }");
        try
        {
            await RunDotnetAsync("restore", project);
            var tfm = await RunDotnetAsync("msbuild", project, "-getProperty:TargetFramework");
            Assert.Equal("net48", tfm.Trim());
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));
            await WorkspaceReady.OpenUntilReadyAsync(fx, project, WorkspaceReady.MsBuildTimeout);
            var result = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var row = Assert.Single(InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(result).Projects);
            _output.WriteLine($"dotnet msbuild TargetFramework: {tfm.Trim()}; workspace_list_projects TargetFramework: {row.TargetFramework}");
            Assert.Equal(tfm.Trim(), row.TargetFramework);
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
            await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        var output = await stdout;
        Assert.True(process.ExitCode == 0, output + await stderr);
        return output;
    }

    [Fact]
    public void fallback_ignores_or_greater_symbols_and_recognizes_net_framework()
    {
        Assert.Null(ProjectSummary.ExtractTfm(CreateProject("App", ["NET8_0_OR_GREATER", "NET"])));
        Assert.Equal("net8.0", ProjectSummary.ExtractTfm(CreateProject("App", ["NET7_0_OR_GREATER", "NET8_0"])));
        Assert.Equal("net48", ProjectSummary.ExtractTfm(CreateProject("Legacy", ["NET48", "NET40_OR_GREATER"])));
    }

    [Fact]
    public void non_framework_project_name_suffix_is_not_a_tfm()
    {
        Assert.Null(ProjectSummary.ExtractTfm(CreateProject("Widget (Generated)", ["TRACE"])));
    }

    [Fact]
    public void single_tfm_without_name_suffix_uses_preprocessor_symbol()
    {
        var project = CreateProject("App", ["TRACE", "NET", "NET8_0", "NETCOREAPP", "NET8_0_OR_GREATER"]);

        Assert.Equal("net8.0", ProjectSummary.ExtractTfm(project));
    }

    [Fact]
    public void name_suffix_wins_over_preprocessor_symbols()
    {
        var project = CreateProject("MultiTfm (net9.0)", ["NET8_0"]);

        Assert.Equal("net9.0", ProjectSummary.ExtractTfm(project));
    }

    [Fact]
    public void missing_suffix_and_framework_symbol_returns_null()
    {
        var project = CreateProject("App", ["TRACE", "DEBUG", "NET"]);

        Assert.Null(ProjectSummary.ExtractTfm(project));
    }

    private static Project CreateProject(string name, string[] symbols)
    {
        using var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
            projectId,
            VersionStamp.Create(),
            name,
            "App",
            LanguageNames.CSharp,
            parseOptions: new CSharpParseOptions(preprocessorSymbols: symbols)));
        if (!workspace.TryApplyChanges(solution))
        {
            throw new InvalidOperationException("Failed to apply AdhocWorkspace.");
        }

        return workspace.CurrentSolution.GetProject(projectId)
            ?? throw new InvalidOperationException("Project was not added.");
    }
}