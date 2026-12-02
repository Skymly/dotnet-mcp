using System.Diagnostics;
using DotNetMcp.Core;
using DotNetMcp.Server;
using Xunit.Abstractions;

namespace DotNetMcp.Tests;

public class MauiWorkloadTests
{
    private readonly ITestOutputHelper _output;

    public MauiWorkloadTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task maui_s5_template_resolves_all_four_tools_from_real_msbuild_workspace()
    {
        var root = CreateTempDir("s5");
        try
        {
            var source = FindS5Root();
            var copy = Path.Combine(root, "s5-maui-xaml");
            CopyFixture(source, copy);
            var project = Path.Combine(copy, "fixtures", "MauiPage", "MauiPage.csproj");
            var xaml = Path.Combine(copy, "fixtures", "MauiPage", "MainPage.xaml");
            await RunDotnetAsync("build", project, "-c", "Release");
            var tfm = (await RunDotnetAsync("msbuild", project, "-getProperty:TargetFramework")).Trim();
            Assert.Equal("net10.0-windows10.0.19041.0", tfm);

            var before = await File.ReadAllBytesAsync(project);
            var roots = TrustedRoots.Create([root]);
            await using var fx = new InProcessMcpFixture(roots, new MsBuildSolutionLoader(roots));
            await WorkspaceReady.OpenUntilReadyAsync(fx, project, WorkspaceReady.MsBuildTimeout);
            Assert.Equal(before, await File.ReadAllBytesAsync(project));
            var projectList = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            Assert.True(projectList.IsError is not true, InProcessMcpFixture.TextOf(projectList));
            var listedProject = Assert.Single(InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(projectList).Projects);
            _output.WriteLine($"dotnet msbuild TargetFramework: {tfm}; workspace_list_projects TargetFramework: {listedProject.TargetFramework}");
            Assert.Equal(tfm, listedProject.TargetFramework);
            var cls = await fx.Client.CallToolAsync("xaml_resolve_class",
                new Dictionary<string, object?> { ["path"] = xaml });
            Assert.True(cls.IsError is not true, InProcessMcpFixture.TextOf(cls));
            Assert.Equal("MainPage", InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(cls).Summary.DisplayName);
            var name = await fx.Client.CallToolAsync("xaml_resolve_name",
                new Dictionary<string, object?> { ["path"] = xaml, ["name"] = "TitleLabel" });
            Assert.True(name.IsError is not true, InProcessMcpFixture.TextOf(name));
            Assert.Equal("TitleLabel", InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(name).Summary.DisplayName);
            var binding = await fx.Client.CallToolAsync("xaml_resolve_binding",
                new Dictionary<string, object?> { ["path"] = xaml, ["bindingPath"] = "Title" });
            Assert.True(binding.IsError is not true, InProcessMcpFixture.TextOf(binding));
            var bindingItem = Assert.Single(InProcessMcpFixture.Deserialize<XamlResolveBindingResultDto>(binding).Items);
            Assert.Equal("Title", bindingItem.Name);
            var lines = await File.ReadAllLinesAsync(xaml);
            var line = Array.FindIndex(lines, l => l.Contains("{Binding Title}", StringComparison.Ordinal));
            Assert.True(line >= 0);
            var column = lines[line].IndexOf("Binding Title", StringComparison.Ordinal) + "Binding ".Length + 1;
            var usage = await fx.Client.CallToolAsync("symbol_resolve_at",
                new Dictionary<string, object?> { ["path"] = xaml, ["line"] = line + 1, ["column"] = column });
            Assert.True(usage.IsError is not true, InProcessMcpFixture.TextOf(usage));
            Assert.Equal(bindingItem.Handle, InProcessMcpFixture.Deserialize<SymbolResolveAtResultDto>(usage).Handle);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task maui_workspace_lists_full_tfm_without_generated_editorconfig()
    {
        var root = CreateTempDir("tfm");
        try
        {
            var copy = Path.Combine(root, "s5-maui-xaml");
            CopyFixture(FindS5Root(), copy);
            var project = Path.Combine(copy, "fixtures", "MauiPage", "MauiPage.csproj");
            var projectText = await File.ReadAllTextAsync(project);
            Assert.Contains("<PropertyGroup>", projectText, StringComparison.Ordinal);
            await File.WriteAllTextAsync(project, projectText.Replace("<PropertyGroup>",
                "<PropertyGroup>\n    <GenerateMSBuildEditorConfigFile>false</GenerateMSBuildEditorConfigFile>",
                StringComparison.Ordinal));
            await RunDotnetAsync("restore", project);
            var tfm = (await RunDotnetAsync("msbuild", project, "-getProperty:TargetFramework")).Trim();
            Assert.Equal("net10.0-windows10.0.19041.0", tfm);
            var roots = TrustedRoots.Create([root]);
            await using var fx = new InProcessMcpFixture(roots, new MsBuildSolutionLoader(roots));
            await WorkspaceReady.OpenUntilReadyAsync(fx, project, WorkspaceReady.MsBuildTimeout);
            Assert.True(fx.WorkspaceHost.TryGetReadySession(out var session));
            Assert.NotNull(session);
            using (session)
            {
                var options = Assert.Single(session.Solution.Projects).AnalyzerOptions.AnalyzerConfigOptionsProvider.GlobalOptions;
                Assert.False(options.TryGetValue("build_property.TargetFramework", out _));
            }
            var projectList = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            Assert.True(projectList.IsError is not true, InProcessMcpFixture.TextOf(projectList));
            var listedProject = Assert.Single(InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(projectList).Projects);
            _output.WriteLine($"dotnet msbuild TargetFramework: {tfm}; workspace_list_projects TargetFramework: {listedProject.TargetFramework}");
            Assert.Equal(tfm, listedProject.TargetFramework);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static async Task<string> RunDotnetAsync(params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(WorkspaceReady.MsBuildTimeout);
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

    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), "dotnet-mcp-maui-" + prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string FindS5Root()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "spikes", "s5-maui-xaml");
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException("Could not find S5 fixture.");
    }

    private static void CopyFixture(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var directory in Directory.GetDirectories(source))
        {
            var name = Path.GetFileName(directory);
            if (name is not ("bin" or "obj"))
                CopyFixture(directory, Path.Combine(destination, name));
        }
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
