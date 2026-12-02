using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using DotNetMcp.Server;
using ModelContextProtocol.Client;

namespace DotNetMcp.Tests;

/// <summary>
/// Runs the packed <c>Skymly.DotNetMcp</c> tool the way the README tells users to, then talks MCP to it.
/// The other stdio tests start the server from the build output, so a problem that only exists in the
/// package (a missing BuildHost folder, a dll left out of <c>tools/</c>) would reach users first.
/// </summary>
public class PackedToolSmokeTests
{
    public const string SourceEnvironmentVariable = "DOTNET_MCP_PACKED_TOOL_SOURCE";

    private const string PackageId = "Skymly.DotNetMcp";

    [PackedToolFact]
    public async Task registry_manifest_requires_roots_for_isolated_installed_tool()
    {
        var source = Environment.GetEnvironmentVariable(SourceEnvironmentVariable)!;
        var version = NewestPackedVersion(source);
        var package = Path.Combine(source, $"{PackageId}.{version}.nupkg");
        string id;
        string packageVersion;
        string inputName;
        using (var archive = ZipFile.OpenRead(package))
        {
            var entry = archive.GetEntry(".mcp/server.json");
            Assert.NotNull(entry);
            using var stream = entry.Open();
            using var manifest = await JsonDocument.ParseAsync(stream);
            var packageMetadata = Assert.Single(manifest.RootElement.GetProperty("packages").EnumerateArray());
            id = packageMetadata.GetProperty("identifier").GetString()!;
            packageVersion = packageMetadata.GetProperty("version").GetString()!;
            Assert.Equal(PackageId, id);
            Assert.Equal(version, packageVersion);
            var input = Assert.Single(packageMetadata.GetProperty("environmentVariables").EnumerateArray());
            inputName = input.GetProperty("name").GetString()!;
            Assert.Equal("DOTNET_MCP_TRUSTED_ROOTS", inputName);
            Assert.True(input.GetProperty("isRequired").GetBoolean());
            Assert.Equal("string", input.GetProperty("format").GetString());
            Assert.False(string.IsNullOrWhiteSpace(input.GetProperty("description").GetString()));
        }

        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-registry-smoke-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "workspace");
        var tools = Path.Combine(root, "tools");
        var cache = Path.Combine(root, "packages");
        var home = Path.Combine(root, "home");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(home);
        var config = Path.Combine(root, "NuGet.Config");
        await File.WriteAllTextAsync(config,
            $"<configuration><packageSources><clear /><add key=\"local\" value=\"{System.Security.SecurityElement.Escape(Path.GetFullPath(source))}\" /></packageSources></configuration>");
        var project = Path.Combine(workspace, "App.csproj");
        await File.WriteAllTextAsync(project,
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework>" +
            "<GenerateMSBuildEditorConfigFile>false</GenerateMSBuildEditorConfigFile>" +
            "<DisableImplicitFrameworkDefines>true</DisableImplicitFrameworkDefines></PropertyGroup></Project>");
        await File.WriteAllTextAsync(Path.Combine(workspace, "Class1.cs"), "public class Class1 { }");
        try
        {
            var install = await RunIsolatedAsync("dotnet",
                ["tool", "install", id, "--version", packageVersion, "--tool-path", tools, "--configfile", config],
                cache, home);
            Assert.True(install.ExitCode == 0, install.Output);
            var command = Path.Combine(tools, OperatingSystem.IsWindows() ? "dnmcp.exe" : "dnmcp");
            var noRoots = await RunIsolatedAsync(command, [], cache, home);
            Assert.Equal(1, noRoots.ExitCode);
            Assert.Contains("TrustedRootsConfigurationFailed", noRoots.Output, StringComparison.Ordinal);

            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var environment = new Dictionary<string, string?>
            {
                ["NUGET_PACKAGES"] = cache,
                ["DOTNET_CLI_HOME"] = home,
                ["DOTNET_MCP_TRUSTED_ROOTS"] = null,
            };
            environment[inputName] = workspace;
            await using var client = await McpClient.CreateAsync(
                new StdioClientTransport(new StdioClientTransportOptions
                {
                    Name = "dotnet-mcp-registry",
                    Command = command,
                    Arguments = [],
                    EnvironmentVariables = environment,
                }), cancellationToken: timeout.Token);
            var listedTools = await client.ListToolsAsync(cancellationToken: timeout.Token);
            Assert.Contains(listedTools, tool => tool.Name == "workspace_open");
            var open = await client.CallToolAsync("workspace_open",
                new Dictionary<string, object?> { ["path"] = project }, cancellationToken: timeout.Token);
            Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
            await WaitUntilReadyAsync(client, timeout.Token);
            var list = await client.CallToolAsync("workspace_list_projects",
                new Dictionary<string, object?>(), cancellationToken: timeout.Token);
            Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
            var listedProject = Assert.Single(InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list).Projects);
            Assert.Equal(PathPolicy.Normalize(project), listedProject.FilePath);
            Assert.Equal("net10.0", listedProject.TargetFramework);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static async Task<(int ExitCode, string Output)> RunIsolatedAsync(
        string command, string[] arguments, string cache, string home)
    {
        var start = new ProcessStartInfo(command) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["NUGET_PACKAGES"] = cache;
        start.Environment["DOTNET_CLI_HOME"] = home;
        start.Environment.Remove("DOTNET_MCP_TRUSTED_ROOTS");
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(4));
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        return (process.ExitCode, (await stdout) + (await stderr));
    }

    [PackedToolFact]
    public async Task packed_tool_opens_a_workspace_and_resolves_a_symbol()
    {
        var source = Environment.GetEnvironmentVariable(SourceEnvironmentVariable)!;
        var version = NewestPackedVersion(source);
        using (var package = ZipFile.OpenRead(Path.Combine(source, $"{PackageId}.{version}.nupkg")))
        {
            // The application must use the registered SDK's Framework and StringTools. Roslyn's separate
            // BuildHost processes can still carry their own dependencies in subdirectories.
            Assert.Null(package.GetEntry("tools/net10.0/any/Microsoft.Build.Framework.dll"));
            Assert.Null(package.GetEntry("tools/net10.0/any/Microsoft.NET.StringTools.dll"));
        }

        var freshPackageCache = Path.Combine(Path.GetTempPath(), "dotnet-mcp-packed-" + Guid.NewGuid().ToString("N"));

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            await using var client = await McpClient.CreateAsync(
                new StdioClientTransport(new StdioClientTransportOptions
                {
                    Name = "dotnet-mcp-packed",
                    Command = "dotnet",
                    // The README form: dotnet tool exec --source <folder> --yes Skymly.DotNetMcp -- --roots <path>.
                    // --version pins the package that was just packed when the folder holds older ones too.
                    Arguments =
                    [
                        "tool", "exec", "--source", source, "--yes", "--version", version, PackageId,
                        "--", "--roots", Path.GetDirectoryName(MsBuildWorkspaceIntegrationTests.SampleSlnf)!,
                    ],
                    EnvironmentVariables = new Dictionary<string, string?>
                    {
                        // A cache that cannot already hold this version, so the package really is unpacked from the source.
                        ["NUGET_PACKAGES"] = freshPackageCache,
                        ["DOTNET_MCP_TRUSTED_ROOTS"] = null,
                    },
                }),
                cancellationToken: timeout.Token);

            var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
            Assert.Contains(tools, static tool => tool.Name == "workspace_open");

            var open = await client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = MsBuildWorkspaceIntegrationTests.SampleSlnf },
                cancellationToken: timeout.Token);
            Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));

            await WaitUntilReadyAsync(client, timeout.Token);

            // App references LibA, so the bare name matches in both projects. Name the declaring one.
            var list = await client.CallToolAsync(
                "workspace_list_projects",
                new Dictionary<string, object?>(),
                cancellationToken: timeout.Token);
            Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
            var libA = Assert.Single(
                InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list).Projects,
                static project => project.Name.StartsWith("LibA", StringComparison.OrdinalIgnoreCase));

            var resolved = await client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "LibA.Marker", ["projectId"] = libA.ProjectId },
                cancellationToken: timeout.Token);
            Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
            var body = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved);
            Assert.Equal("Marker", body.Summary.DisplayName);
            Assert.Equal("csharp", body.Summary.Language);
        }
        finally
        {
            try
            {
                Directory.Delete(freshPackageCache, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static async Task WaitUntilReadyAsync(McpClient client, CancellationToken cancellationToken)
    {
        WorkspaceStatusDto? last = null;
        while (true)
        {
            var poll = await client.CallToolAsync(
                "workspace_status",
                new Dictionary<string, object?>(),
                cancellationToken: cancellationToken);
            Assert.True(poll.IsError is not true, InProcessMcpFixture.TextOf(poll));
            last = InProcessMcpFixture.Deserialize<WorkspaceStatusDto>(poll);
            if (last.Phase == "ready")
            {
                return;
            }

            Assert.False(
                last.Phase is "failed" or "cancelled",
                $"The packed tool's workspace {last.Phase}: error={last.Error} message={last.Message}");
            await Task.Delay(250, cancellationToken);
        }
    }

    /// <summary>The highest version among the Skymly.DotNetMcp packages in <paramref name="source"/>.</summary>
    private static string NewestPackedVersion(string source)
    {
        Assert.True(Directory.Exists(source), $"{SourceEnvironmentVariable} points at a folder that does not exist: {source}");

        var versions = Directory.GetFiles(source, PackageId + ".*.nupkg")
            .Select(static path => Path.GetFileNameWithoutExtension(path)[(PackageId.Length + 1)..])
            .Select(static text => (Text: text, Number: Version.TryParse(text.Split('-')[0], out var number) ? number : null))
            .Where(static v => v.Number is not null)
            .OrderByDescending(static v => v.Number)
            .ThenBy(static v => v.Text.Contains('-', StringComparison.Ordinal))
            .ToArray();

        Assert.True(versions.Length > 0, $"No {PackageId}.*.nupkg was found in {source}. Pack the server into it first.");
        return versions[0].Text;
    }
}

/// <summary>
/// Skipped, with the reason shown, unless <c>DOTNET_MCP_PACKED_TOOL_SOURCE</c> names the folder that holds the
/// packed tool. CI sets it after its Pack step and then checks that the test really ran.
/// </summary>
public sealed class PackedToolFactAttribute : FactAttribute
{
    public PackedToolFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PackedToolSmokeTests.SourceEnvironmentVariable)))
        {
            Skip = $"Set {PackedToolSmokeTests.SourceEnvironmentVariable} to the folder holding the packed "
                + "Skymly.DotNetMcp nupkg. CI sets it after the Pack step.";
        }
    }
}
