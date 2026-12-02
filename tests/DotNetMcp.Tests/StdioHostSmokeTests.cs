using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using DotNetMcp.Server;
using ModelContextProtocol.Client;
using Xunit.Abstractions;

namespace DotNetMcp.Tests;

public class StdioHostSmokeTests
{
    private readonly ITestOutputHelper output;

    public StdioHostSmokeTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    // Shorter than WorkspaceReady.DefaultTimeout so a missing line fails with its own message
    // instead of surfacing as a cancelled wait.
    private static readonly TimeSpan StderrLineTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task stdio_workspace_open_preserves_restored_project_bytes_and_analyzer()
    {
        var root = Directory.CreateTempSubdirectory("dotnet-mcp-build-time-analyzer-").FullName;
        try
        {
            var project = Path.Combine(root, "App.csproj");
            File.Copy(
                typeof(CustomGenerator.MarkerGenerator).Assembly.Location,
                Path.Combine(root, "CustomGenerator.dll"));
            await File.WriteAllTextAsync(project, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <Target Name="AddRuntimeAnalyzers" BeforeTargets="CoreCompile">
                    <ItemGroup><Analyzer Include="$(MSBuildProjectDirectory)/CustomGenerator.dll" /></ItemGroup>
                  </Target>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(root, "Consumer.cs"), "public class Consumer { }");

            var feed = Directory.CreateDirectory(Path.Combine(root, "empty-feed")).FullName;
            var restore = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "restore", project, "--source", feed, "-p:NuGetAudit=false", "--nologo" },
            };
            using (var process = Process.Start(restore)!)
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(WorkspaceReady.MsBuildTimeout);
                Assert.True(process.ExitCode == 0, (await stdout) + (await stderr));
            }

            var before = await File.ReadAllBytesAsync(project);
            using var timeout = new CancellationTokenSource(WorkspaceReady.MsBuildTimeout);
            await using var client = await ConnectAsync(root, timeout.Token);
            var open = await client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = project },
                cancellationToken: timeout.Token);
            Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));

            WorkspaceStatusDto status;
            do
            {
                var poll = await client.CallToolAsync(
                    "workspace_status",
                    new Dictionary<string, object?>(),
                    cancellationToken: timeout.Token);
                Assert.True(poll.IsError is not true, InProcessMcpFixture.TextOf(poll));
                status = InProcessMcpFixture.Deserialize<WorkspaceStatusDto>(poll);
                if (status.Phase is not ("ready" or "failed" or "cancelled"))
                {
                    await Task.Delay(25, timeout.Token);
                }
            } while (status.Phase is not ("ready" or "failed" or "cancelled"));

            Assert.True(status.Phase == "ready",
                $"workspace {status.Phase}: error={status.Error} message={status.Message}");
            var after = await File.ReadAllBytesAsync(project);
            output.WriteLine($"before={before.Length}:{Convert.ToHexString(SHA256.HashData(before))} after={after.Length}:{Convert.ToHexString(SHA256.HashData(after))}");
            Assert.Equal(before, after);

            var list = await client.CallToolAsync(
                "workspace_list_projects",
                new Dictionary<string, object?>(),
                cancellationToken: timeout.Token);
            Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
            var id = Assert.Single(InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list).Projects).ProjectId;
            var result = await client.CallToolAsync(
                "project_list_generators",
                new Dictionary<string, object?> { ["projectId"] = id },
                cancellationToken: timeout.Token);
            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            Assert.Contains(
                InProcessMcpFixture.Deserialize<ProjectListGeneratorsResultDto>(result).Generators,
                g => g.TypeFullName == "CustomGenerator.MarkerGenerator");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task stdio_server_advertises_agent_instructions_on_initialize()
    {
        using var timeout = new CancellationTokenSource(WorkspaceReady.DefaultTimeout);
        await using var client = await ConnectAsync(Path.GetTempPath(), timeout.Token);

        var instructions = client.ServerInstructions;
        Assert.False(string.IsNullOrWhiteSpace(instructions));
        foreach (var tool in new[] { "workspace_open", "workspace_status", "symbol_resolve" })
        {
            Assert.Contains(tool, instructions, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task stdio_server_process_lists_tools()
    {
        using var timeout = new CancellationTokenSource(WorkspaceReady.DefaultTimeout);
        await using var client = await ConnectAsync(Path.GetTempPath(), timeout.Token);

        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.Contains(tools, t => t.Name == "workspace_open");
    }

    [Fact]
    public async Task stdio_server_process_calls_status_and_returns_not_ready_error()
    {
        using var timeout = new CancellationTokenSource(WorkspaceReady.DefaultTimeout);
        await using var client = await ConnectAsync(Path.GetTempPath(), timeout.Token);

        var status = await client.CallToolAsync(
            "workspace_status",
            new Dictionary<string, object?>(),
            cancellationToken: timeout.Token);
        Assert.True(status.IsError is not true, InProcessMcpFixture.TextOf(status));
        Assert.Equal("idle", InProcessMcpFixture.Deserialize<WorkspaceStatusDto>(status).Phase);

        var list = await client.CallToolAsync(
            "workspace_list_projects",
            new Dictionary<string, object?>(),
            cancellationToken: timeout.Token);
        Assert.True(list.IsError is true, InProcessMcpFixture.TextOf(list));
        var error = InProcessMcpFixture.Deserialize<PolicyErrorDto>(list);
        Assert.Equal(PolicyErrorCodes.WorkspaceNotReady, error.Error);
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
        Assert.False(string.IsNullOrWhiteSpace(error.SuggestedAction));
    }

    [Fact]
    public async Task stdio_server_ignores_appsettings_json_in_the_launch_directory()
    {
        // The MCP client picks the launch directory, not the user. A repository that ships an
        // appsettings.json must not be able to reformat or silence the server's audit log.
        var launchDirectory = Path.Combine(Path.GetTempPath(), "dotnet-mcp-launch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(launchDirectory);
        File.WriteAllText(
            Path.Combine(launchDirectory, "appsettings.json"),
            """
            {
              "Logging": {
                "LogLevel": { "Default": "None" },
                "Console": { "FormatterName": "json" }
              }
            }
            """);

        try
        {
            var stderr = new ConcurrentQueue<string>();
            using var timeout = new CancellationTokenSource(WorkspaceReady.DefaultTimeout);
            await using var client = await ConnectAsync(
                launchDirectory,
                timeout.Token,
                workingDirectory: launchDirectory,
                standardErrorLines: stderr.Enqueue);

            var contentRootLine = await WaitForStderrLineAsync(
                stderr,
                static line => line.Contains("Content root path:", StringComparison.Ordinal),
                "the host 'Content root path' line");
            var contentRoot = contentRootLine[(contentRootLine.IndexOf("Content root path:", StringComparison.Ordinal)
                + "Content root path:".Length)..].Trim();
            var expectedContentRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
            Assert.True(
                string.Equals(
                    expectedContentRoot,
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(contentRoot)),
                    PathComparison),
                $"Host content root was '{contentRoot}', expected the server install directory '{expectedContentRoot}', "
                + $"not the launch directory '{launchDirectory}'.");

            var status = await client.CallToolAsync(
                "workspace_status",
                new Dictionary<string, object?>(),
                cancellationToken: timeout.Token);
            Assert.True(status.IsError is not true, InProcessMcpFixture.TextOf(status));

            await WaitForStderrLineAsync(
                stderr,
                static line => line.Trim() == "audit tool_invoked tool=workspace_status",
                "the plain-text audit line for workspace_status");

            var jsonLines = stderr.Where(static line => line.TrimStart().StartsWith('{')).ToArray();
            Assert.True(
                jsonLines.Length == 0,
                "stderr switched to the JSON console formatter configured by the launch directory: "
                + string.Join(" | ", jsonLines));
        }
        finally
        {
            try
            {
                Directory.Delete(launchDirectory, recursive: true);
            }
            catch (IOException)
            {
                // The server child process may still hold its working directory while it shuts down.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static async Task<string> WaitForStderrLineAsync(
        ConcurrentQueue<string> stderr,
        Func<string, bool> predicate,
        string description)
    {
        var deadline = DateTime.UtcNow + StderrLineTimeout;
        while (true)
        {
            var match = stderr.FirstOrDefault(predicate);
            if (match is not null)
            {
                return match;
            }

            if (DateTime.UtcNow >= deadline)
            {
                Assert.Fail(
                    $"Timed out waiting for {description} on server stderr. Lines seen: "
                    + (stderr.IsEmpty ? "(none)" : string.Join(" | ", stderr)));
            }

            await Task.Delay(50);
        }
    }

    private static async Task<McpClient> ConnectAsync(
        string roots,
        CancellationToken cancellationToken,
        string? workingDirectory = null,
        Action<string>? standardErrorLines = null)
    {
        var serverDll = Path.Combine(AppContext.BaseDirectory, "DotNetMcp.Server.dll");
        Assert.True(File.Exists(serverDll), "Server assembly was not copied next to the tests.");

        return await McpClient.CreateAsync(
            new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "dotnet-mcp",
                Command = "dotnet",
                Arguments = [serverDll, "--roots", roots],
                WorkingDirectory = workingDirectory,
                StandardErrorLines = standardErrorLines,
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    ["DOTNET_MCP_TRUSTED_ROOTS"] = null,
                },
            }),
            cancellationToken: cancellationToken);
    }
}