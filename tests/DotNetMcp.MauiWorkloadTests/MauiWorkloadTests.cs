using System.Diagnostics;
using DotNetMcp.Core;
using DotNetMcp.Server;

namespace DotNetMcp.Tests;

public class MauiWorkloadTests
{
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
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "build", project, "-c", "Release" },
            };
            using (var process = Process.Start(start)!)
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                try
                {
                    await process.WaitForExitAsync().WaitAsync(WorkspaceReady.MsBuildTimeout);
                }
                catch
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    throw;
                }
                Assert.True(process.ExitCode == 0, (await stdout) + (await stderr));
            }

            var before = await File.ReadAllBytesAsync(project);
            var roots = TrustedRoots.Create([root]);
            await using var fx = new InProcessMcpFixture(roots, new MsBuildSolutionLoader(roots));
            await WorkspaceReady.OpenUntilReadyAsync(fx, project, WorkspaceReady.MsBuildTimeout);
            Assert.Equal(before, await File.ReadAllBytesAsync(project));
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
