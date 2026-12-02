using System.Diagnostics;
using DotNetMcp.Core;
using DotNetMcp.Server;
using Microsoft.CodeAnalysis.Text;
using ModelContextProtocol.Client;
using Xunit.Abstractions;

namespace DotNetMcp.Tests;

public class DynamicInvocationSeamTests
{
    private readonly ITestOutputHelper _output;

    public DynamicInvocationSeamTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task dynamic_argument_keeps_static_receiver_and_excludes_static_call()
    {
        var root = CreateTempDir("typed-dynamic");
        var solutionPath = Path.Combine(root, "App.slnx");
        const string source = """
            namespace DynLib;
            public class Receiver { public object Accept(object v, int n) => v; }
            public static class Host {
                public static object Run(Receiver receiver, dynamic value) {
                    receiver.Accept(1, 5);
                    return receiver.Accept(value, 5);
                }
            }
            """;
        await File.WriteAllTextAsync(solutionPath, "<Solution></Solution>");
        try
        {
            var loader = new FakeSolutionLoader(TimeSpan.Zero, () =>
            {
                var loaded = FakeSolutionLoader.CreateDynamicLoaded(Path.Combine(root, "DynLib.csproj"));
                var doc = loaded.Solution.Projects.Single().Documents.Single();
                Assert.True(loaded.Workspace.TryApplyChanges(loaded.Solution.WithDocumentText(doc.Id, SourceText.From(source))));
                return new LoadedSolution(loaded.Workspace, loaded.Workspace.CurrentSolution, warnings: []);
            });
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), loader);
            await WorkspaceReady.OpenUntilReadyAsync(fx, solutionPath);
            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var id = Assert.Single(InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list).Projects).ProjectId;
            var response = await fx.Client.CallToolAsync("project_list_dynamic_invocations",
                new Dictionary<string, object?> { ["projectId"] = id });
            Assert.True(response.IsError is not true, InProcessMcpFixture.TextOf(response));
            var items = InProcessMcpFixture.Deserialize<ProjectListDynamicInvocationsResultDto>(response).Items;
            var start = source.IndexOf("receiver.Accept(value, 5)", StringComparison.Ordinal);
            var invocation = Assert.Single(items, i => i.Kind == "Invocation" && i.Start == start);
            _output.WriteLine($"Invocation start={invocation.Start} length={invocation.Length} receiver={invocation.ReceiverStaticType}");
            Assert.Equal("receiver.Accept(value, 5)".Length, invocation.Length);
            Assert.Equal("Receiver", invocation.ReceiverStaticType);
            Assert.Equal(new string?[] { null, "int" }, invocation.ArgumentStaticTypes);
            var member = Assert.Single(items, i => i.Kind == "Member" && i.Start == start);
            _output.WriteLine($"Member start={member.Start} length={member.Length} receiver={member.ReceiverStaticType}");
            Assert.Equal("receiver.Accept".Length, member.Length);
            Assert.Equal("Receiver", member.ReceiverStaticType);
            var staticStart = source.IndexOf("receiver.Accept(1, 5)", StringComparison.Ordinal);
            _output.WriteLine($"Static call start={staticStart} length={"receiver.Accept(1, 5)".Length}");
            Assert.DoesNotContain(items, i => i.Start == staticStart);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task stdio_dynamic_pages_at_five_milliseconds_finish_with_exact_sites()
    {
        var root = CreateTempDir("dynamic-stdio");
        var project = Path.Combine(root, "App.csproj");
        var path = Path.Combine(root, "Dynamic.cs");
        const string source = "public class Test { public object Run(dynamic d) { return d.Foo(1, \"x\"); } }";
        try
        {
            await File.WriteAllTextAsync(project, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup>
                  <ItemGroup><Compile Include="Empty.cs" /><Compile Include="Prior.cs" /><Compile Include="Dynamic.cs" /></ItemGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(root, "Empty.cs"), "");
            await File.WriteAllTextAsync(Path.Combine(root, "Prior.cs"), "public class Prior {}");
            await File.WriteAllTextAsync(path, source);
            var feed = Directory.CreateDirectory(Path.Combine(root, "feed")).FullName;
            var restore = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "restore", project, "--source", feed, "-p:NuGetAudit=false", "--nologo" }
            };
            using (var process = Process.Start(restore)!)
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(WorkspaceReady.MsBuildTimeout);
                Assert.True(process.ExitCode == 0, (await stdout) + (await stderr));
            }
            using var timeout = new CancellationTokenSource(WorkspaceReady.MsBuildTimeout);
            var server = Path.Combine(AppContext.BaseDirectory, "DotNetMcp.Server.dll");
            await using var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "dynamic-budget",
                Command = "dotnet",
                Arguments = [server, "--roots", root],
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    ["DOTNET_MCP_TRUSTED_ROOTS"] = null,
                    ["DOTNET_MCP_BUDGET_SINGLE_PROJECT_MS"] = "5"
                }
            }), cancellationToken: timeout.Token);
            var open = await client.CallToolAsync("workspace_open", new Dictionary<string, object?> { ["path"] = project },
                cancellationToken: timeout.Token);
            Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
            WorkspaceStatusDto status;
            do
            {
                var poll = await client.CallToolAsync("workspace_status", new Dictionary<string, object?>(),
                    cancellationToken: timeout.Token);
                status = InProcessMcpFixture.Deserialize<WorkspaceStatusDto>(poll);
                if (status.Phase is not ("ready" or "failed" or "cancelled")) await Task.Delay(25, timeout.Token);
            } while (status.Phase is not ("ready" or "failed" or "cancelled"));
            Assert.True(status.Phase == "ready", $"workspace {status.Phase}: {status.Error} {status.Message}");
            var listed = await client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>(),
                cancellationToken: timeout.Token);
            var id = Assert.Single(InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(listed).Projects).ProjectId;
            var items = new List<DynamicInvocationItemDto>();
            var progress = new HashSet<(int Stage, int Document, int Row)>();
            string? cursor = null;
            for (var i = 0; i < 30; i++)
            {
                var result = await client.CallToolAsync("project_list_dynamic_invocations",
                    new Dictionary<string, object?> { ["projectId"] = id, ["limit"] = 1, ["cursor"] = cursor },
                    cancellationToken: timeout.Token);
                Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
                var page = InProcessMcpFixture.Deserialize<ProjectListDynamicInvocationsResultDto>(result);
                items.AddRange(page.Items);
                _output.WriteLine($"page={i + 1} count={page.Items.Count} truncated={page.Truncated} message={page.Message}");
                cursor = page.NextCursor;
                if (!page.Truncated) break;
                Assert.NotNull(cursor);
                Assert.True(FindRefsPageCursor.TryDecode(cursor, out _, out _, out var document, out var row,
                    out var stage, out _, out _, out _));
                Assert.True(progress.Add((stage, document, row)), "The scanner repeated a semantic cursor.");
            }
            Assert.Null(cursor);
            var start = source.IndexOf("d.Foo(1, \"x\")", StringComparison.Ordinal);
            Assert.Equal(
                new[] { ("Invocation", (string?)path, (int?)start, (int?)"d.Foo(1, \"x\")".Length),
                        ("Member", (string?)path, (int?)start, (int?)"d.Foo".Length) },
                items.Select(i => (i.Kind, i.FilePath, i.Start, i.Length)));
            foreach (var item in items) _output.WriteLine($"{item.Kind} {item.FilePath} {item.Start} {item.Length}");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task project_list_dynamic_invocations_lists_dynamic_calls_and_skips_static_ones()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithDynamic());
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            var projectId = Assert.Single(InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list).Projects).ProjectId;

            var result = await fx.Client.CallToolAsync(
                "project_list_dynamic_invocations",
                new Dictionary<string, object?> { ["projectId"] = projectId });
            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<ProjectListDynamicInvocationsResultDto>(result);
            Assert.NotEmpty(body.Items);
            Assert.Contains(body.Items, i => i.Kind == "Invocation" && (i.FilePath ?? "").Contains("Host.cs", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(body.Items, i => i.ArgumentStaticTypes.Any(t => t == "int") && i.ArgumentStaticTypes.Any(t => t == "string"));
            Assert.DoesNotContain(body.Items, i => (i.FilePath ?? "").Contains("Host.cs", StringComparison.OrdinalIgnoreCase) && i.Kind == "Invocation" && i.ArgumentStaticTypes.Count == 0 && i.ReceiverStaticType == "int");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task project_list_dynamic_invocations_existing_fsharp_project_is_language_not_supported()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                FakeSolutionLoader.ImmediateWithFsharpAndCSharp());
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var listed = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            Assert.True(listed.IsError is not true, InProcessMcpFixture.TextOf(listed));
            var fsharp = Assert.Single(
                InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(listed).Projects,
                p => p.Name.Contains("FsLib", StringComparison.OrdinalIgnoreCase));

            var result = await fx.Client.CallToolAsync(
                "project_list_dynamic_invocations",
                new Dictionary<string, object?> { ["projectId"] = fsharp.ProjectId });
            Assert.True(result.IsError is true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<PolicyErrorDto>(result);
            Assert.Equal(PolicyErrorCodes.DynamicInvocationLanguageNotSupported, body.Error);
            Assert.NotEqual(PolicyErrorCodes.ProjectNotFound, body.Error);
            Assert.DoesNotContain("ready workspace", body.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(string.IsNullOrWhiteSpace(body.SuggestedAction));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task tool_surface_includes_dynamic_invocations()
    {
        await using var fx = new InProcessMcpFixture(TrustedRoots.Create([Path.GetTempPath()]));
        var tools = await fx.Client.ListToolsAsync();
        Assert.Contains(tools, t => t.Name == "project_list_dynamic_invocations");
    }

    private static string CreateTempDir(string label)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotnet-mcp-{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return PathPolicy.Normalize(path);
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }
}
