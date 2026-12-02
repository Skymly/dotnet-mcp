using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using DotNetMcp.Core;
using DotNetMcp.Server;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit.Abstractions;

namespace DotNetMcp.Tests;

/// <summary>
/// Agent guidance seam (#527): the initialize-result instructions, the two
/// workflow prompts, the docs snippet, and the 1-based wording locked onto every
/// position-named tool parameter.
/// </summary>
public class AgentGuidanceSeamTests
{
    private readonly ITestOutputHelper _output;

    public AgentGuidanceSeamTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task initialize_result_carries_the_standard_loop_instructions()
    {
        await using var fx = new InProcessMcpFixture(TrustedRoots.Create([Path.GetTempPath()]));

        var instructions = fx.Client.ServerInstructions;
        Assert.False(string.IsNullOrWhiteSpace(instructions));
        Assert.True(
            instructions.Length <= 1500,
            $"instructions land in every client's context; keep them under ~1500 chars, was {instructions.Length}.");

        foreach (var tool in new[]
        {
            "workspace_open",
            "workspace_status",
            "symbol_resolve",
            "symbol_resolve_at",
        })
        {
            Assert.Contains(tool, instructions, StringComparison.Ordinal);
        }

        Assert.Contains("1-based", instructions, StringComparison.Ordinal);
        Assert.Contains("preview", instructions, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MSBuild", instructions, StringComparison.Ordinal);
        Assert.Contains("poll workspace_status only while loading", instructions, StringComparison.Ordinal);
        Assert.Contains("On failed, read error, errorCode and suggestedAction; on cancelled or idle stop.", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task prompts_list_is_exactly_the_two_workflow_prompts()
    {
        await using var fx = new InProcessMcpFixture(TrustedRoots.Create([Path.GetTempPath()]));

        var prompts = await fx.Client.ListPromptsAsync();
        var names = prompts.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "safe_rename", "trace_symbol" }, names);

        var trace = Assert.Single(prompts, p => p.Name == "trace_symbol");
        Assert.False(string.IsNullOrWhiteSpace(trace.Description));
        var traceArgs = trace.ProtocolPrompt.Arguments ?? [];
        Assert.Equal(
            new[] { "column", "line", "name", "path" },
            traceArgs.Select(a => a.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.All(traceArgs, a => Assert.True(a.Required is not true, $"{a.Name} must be optional"));
        Assert.All(traceArgs, a => Assert.False(string.IsNullOrWhiteSpace(a.Description), $"{a.Name} needs a description"));
        Assert.Equal("1-based", PositionMark(traceArgs, "line"));
        Assert.Equal("1-based", PositionMark(traceArgs, "column"));

        var rename = Assert.Single(prompts, p => p.Name == "safe_rename");
        Assert.False(string.IsNullOrWhiteSpace(rename.Description));
        var renameArgs = rename.ProtocolPrompt.Arguments ?? [];
        Assert.Equal(
            new[] { "newName", "symbol" },
            renameArgs.Select(a => a.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.All(renameArgs, a => Assert.True(a.Required is true, $"{a.Name} must be required"));

        static string? PositionMark(IList<PromptArgument> args, string name) =>
            args.Single(a => a.Name == name).Description is { } d && d.Contains("1-based", StringComparison.Ordinal)
                ? "1-based"
                : null;
    }

    [Fact]
    public async Task trace_symbol_renders_the_name_entry()
    {
        await using var fx = new InProcessMcpFixture(TrustedRoots.Create([Path.GetTempPath()]));

        var result = await fx.Client.GetPromptAsync(
            "trace_symbol",
            new Dictionary<string, object?> { ["name"] = "SampleLib.Calculator" });
        var text = RenderedText(result);

        Assert.Contains("symbol_resolve", text, StringComparison.Ordinal);
        Assert.Contains("SampleLib.Calculator", text, StringComparison.Ordinal);
        Assert.Contains("symbol_summary", text, StringComparison.Ordinal);
        Assert.Contains("symbol_attribution", text, StringComparison.Ordinal);
        Assert.Contains("triggers[]", text, StringComparison.Ordinal);
        Assert.Contains("symbol_find_references", text, StringComparison.Ordinal);
        Assert.Contains("xamlUsage", text, StringComparison.Ordinal);
        Assert.Contains("C# / VB handles only: symbol_attribution", text, StringComparison.Ordinal);
        Assert.Contains("For an fsharp: handle, skip attribution and continue directly to definition and references.", text, StringComparison.Ordinal);
        Assert.Contains("For C# / VB, also report origin, generator and trigger locations.", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task trace_prompt_guides_real_fsharp_symbol_through_definition_and_reference()
    {
        var root = CreateTempDir("trace-fsharp");
        var projectPath = Path.Combine(root, "Trace.fsproj");
        var sourcePath = Path.Combine(root, "Api.fs");
        const string source = "namespace Trace\ntype Widget = { Value: int }\nmodule Usage =\n    let useIt (item: Widget) = item.Value\n";
        try
        {
            await File.WriteAllTextAsync(projectPath,
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><Compile Include=\"Api.fs\" /></ItemGroup></Project>");
            await File.WriteAllTextAsync(sourcePath, source);
            await RestoreAsync(projectPath, root);
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]),
                solutionLoader: null, softBudgetOptions: new SoftBudgetOptions
                {
                    SingleProjectCompile = TimeSpan.FromSeconds(30),
                    FindRefsScoped = TimeSpan.FromSeconds(30)
                });
            var prompt = RenderedText(await fx.Client.GetPromptAsync("trace_symbol",
                new Dictionary<string, object?> { ["name"] = "Trace.Widget" }));
            Assert.Contains("For an fsharp: handle, skip attribution", prompt, StringComparison.Ordinal);
            Assert.Contains("C# / VB handles only: symbol_attribution", prompt, StringComparison.Ordinal);
            await WorkspaceReady.OpenUntilReadyAsync(fx, projectPath, WorkspaceReady.MsBuildTimeout);
            var projects = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
            Assert.True(projects.IsError is not true, InProcessMcpFixture.TextOf(projects));
            var projectId = Assert.Single(InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(projects).Projects).ProjectId;
            var resolved = await fx.Client.CallToolAsync("symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "Trace.Widget", ["projectId"] = projectId });
            Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
            var symbol = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved);
            Assert.StartsWith("fsharp:", symbol.Handle, StringComparison.Ordinal);
            var args = new Dictionary<string, object?> { ["handle"] = symbol.Handle };
            var summary = await fx.Client.CallToolAsync("symbol_summary", args);
            Assert.True(summary.IsError is not true, InProcessMcpFixture.TextOf(summary));
            var summaryBody = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(summary);
            Assert.Equal(symbol.Handle, summaryBody.Handle);
            Assert.Equal(symbol.Summary.Kind, summaryBody.Summary.Kind);
            var definition = await fx.Client.CallToolAsync("symbol_goto_definition", args);
            Assert.True(definition.IsError is not true, InProcessMcpFixture.TextOf(definition));
            var definitionBody = InProcessMcpFixture.Deserialize<SymbolDefinitionResultDto>(definition);
            Assert.Contains(definitionBody.Locations, location =>
                location.FilePath == sourcePath && location.Line == 2 && location.Column == 6);
            var references = await fx.Client.CallToolAsync("symbol_find_references", args);
            Assert.True(references.IsError is not true, InProcessMcpFixture.TextOf(references));
            var page = InProcessMcpFixture.Deserialize<SymbolFindReferencesResultDto>(references);
            Assert.False(page.Truncated);
            var useStart = source.IndexOf("item: Widget", StringComparison.Ordinal) + "item: ".Length;
            var use = Assert.Single(page.Items, item => item.Kind == "Reference" && item.FilePath == sourcePath &&
                item.Start == useStart && item.Length == "Widget".Length);
            _output.WriteLine($"prompt trace: handle={symbol.Handle}, kind={summaryBody.Summary.Kind}, definition=2:6, reference={use.Start}+{use.Length}");
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task missing_nested_filter_project_reports_failed_status_without_error_envelope()
    {
        var root = CreateTempDir("failed-filter");
        var solution = Path.Combine(root, "App.slnx");
        var filter = Path.Combine(root, "Missing.slnf");
        Directory.CreateDirectory(Path.Combine(root, "Nested"));
        try
        {
            await File.WriteAllTextAsync(solution, "<Solution></Solution>");
            await File.WriteAllTextAsync(filter,
                """{"solution":{"path":"App.slnx","projects":["Nested/Ghost.csproj"]}}""");
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), solutionLoader: null);
            var open = await fx.Client.CallToolAsync("workspace_open", new Dictionary<string, object?> { ["path"] = filter });
            Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
            var clock = Stopwatch.StartNew();
            while (true)
            {
                var response = await fx.Client.CallToolAsync("workspace_status", new Dictionary<string, object?>());
                Assert.True(response.IsError is not true, InProcessMcpFixture.TextOf(response));
                var status = InProcessMcpFixture.Deserialize<WorkspaceStatusDto>(response);
                if (status.Phase == "failed")
                {
                    Assert.Contains("Ghost.csproj", status.Error, StringComparison.OrdinalIgnoreCase);
                    Assert.Null(status.ErrorCode);
                    Assert.Contains("Inspect error", status.SuggestedAction, StringComparison.Ordinal);
                    _output.WriteLine($"phase={status.Phase}, error={status.Error}, errorCode={status.ErrorCode ?? "(omitted)"}, action={status.SuggestedAction}");
                    break;
                }
                Assert.Equal("loading", status.Phase);
                Assert.True(clock.Elapsed < WorkspaceReady.MsBuildTimeout, $"workspace still {status.Phase}");
                await Task.Delay(50);
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static async Task RestoreAsync(string project, string root)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "restore", project, "--disable-parallel", "-p:NuGetAudit=false" }
        };
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(WorkspaceReady.MsBuildTimeout); }
        catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        Assert.True(process.ExitCode == 0, (await stdout) + (await stderr));
    }

    private static string CreateTempDir(string name)
    {
        var root = Path.Combine(Path.GetTempPath(), $"dotnet-mcp-guidance-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return PathPolicy.Normalize(root);
    }

    private static void TryDelete(string root)
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    [Fact]
    public async Task trace_symbol_renders_the_position_entry()
    {
        await using var fx = new InProcessMcpFixture(TrustedRoots.Create([Path.GetTempPath()]));

        var result = await fx.Client.GetPromptAsync(
            "trace_symbol",
            new Dictionary<string, object?>
            {
                ["path"] = "C:/repo/src/Widget.cs",
                ["line"] = 12,
                ["column"] = 34,
            });
        var text = RenderedText(result);

        Assert.Contains("symbol_resolve_at", text, StringComparison.Ordinal);
        Assert.Contains("C:/repo/src/Widget.cs", text, StringComparison.Ordinal);
        Assert.Contains("line = 12", text, StringComparison.Ordinal);
        Assert.Contains("column = 34", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task safe_rename_renders_preview_review_apply_recheck()
    {
        await using var fx = new InProcessMcpFixture(TrustedRoots.Create([Path.GetTempPath()]));

        var result = await fx.Client.GetPromptAsync(
            "safe_rename",
            new Dictionary<string, object?>
            {
                ["symbol"] = "SampleLib.Calculator",
                ["newName"] = "Arithmetic",
            });
        var text = RenderedText(result);

        Assert.Contains("SampleLib.Calculator", text, StringComparison.Ordinal);
        Assert.Contains("Arithmetic", text, StringComparison.Ordinal);
        Assert.Contains("symbol_preview_rename", text, StringComparison.Ordinal);
        Assert.Contains("unverifiedXamlMentions", text, StringComparison.Ordinal);
        Assert.Contains("symbol_apply_rename", text, StringComparison.Ordinal);
        Assert.Contains("project_diagnostics", text, StringComparison.Ordinal);
        Assert.Contains("each affectedProjectIds entry", text, StringComparison.Ordinal);
    }

    [Fact]
    public void every_position_named_tool_parameter_says_1_based()
    {
        var positionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "line", "column", "startline", "startcolumn", "endline", "endcolumn",
        };

        var checkedParameters = 0;
        var toolTypes = typeof(ServerHost).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null);
        foreach (var method in toolTypes.SelectMany(t => t.GetMethods(
                     BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)))
        {
            var tool = method.GetCustomAttribute<McpServerToolAttribute>();
            if (tool is null)
            {
                continue;
            }

            var parameters = method.GetParameters()
                .Where(p => p.Name is not null && positionNames.Contains(p.Name))
                .ToArray();
            if (parameters.Length == 0)
            {
                continue;
            }

            var toolDescription = method.GetCustomAttribute<DescriptionAttribute>()?.Description ?? string.Empty;
            Assert.True(
                toolDescription.Contains("1-based", StringComparison.OrdinalIgnoreCase),
                $"tool '{tool.Name}' takes positions but its description never says 1-based.");

            foreach (var parameter in parameters)
            {
                var description = parameter.GetCustomAttribute<DescriptionAttribute>()?.Description ?? string.Empty;
                Assert.True(
                    description.Contains("1-based", StringComparison.OrdinalIgnoreCase),
                    $"tool '{tool.Name}' parameter '{parameter.Name}' description never says 1-based.");
                checkedParameters++;
            }
        }

        Assert.True(
            checkedParameters >= 10,
            $"guard must bite — expected at least the resolve_at + fix-locator position parameters, saw {checkedParameters}.");
    }

    [Fact]
    public void agent_guidance_snippet_exists_and_is_linked_from_the_readme()
    {
        var root = FindRepoRoot();
        var snippetPath = Path.Combine(root, "docs", "agent-guidance.md");
        Assert.True(File.Exists(snippetPath), "docs/agent-guidance.md is missing.");

        var readme = File.ReadAllText(Path.Combine(root, "README.md"));
        Assert.Contains("docs/agent-guidance.md", readme, StringComparison.Ordinal);

        var snippet = File.ReadAllText(snippetPath);
        Assert.Contains("```markdown", snippet, StringComparison.Ordinal);
        foreach (var term in new[]
        {
            "workspace_open",
            "workspace_status",
            "symbol_resolve",
            "symbol_resolve_at",
            "1-based",
            "symbol_preview_rename",
            "symbol_apply_rename",
            "unverifiedXamlMentions",
            "unverifiedMentions",
        })
        {
            Assert.Contains(term, snippet, StringComparison.Ordinal);
        }
        foreach (var term in new[] { "loading", "ready", "failed", "cancelled", "idle", "errorCode", "suggestedAction", "fsharp:" })
        {
            Assert.Contains(term, snippet, StringComparison.Ordinal);
            Assert.Contains(term, readme, StringComparison.Ordinal);
        }
        foreach (var file in new[] { "README.md", "README.zh-CN.md", "README.zh-TW.md", "README.ja.md" })
        {
            var loop = Assert.Single(File.ReadLines(Path.Combine(root, file)), line =>
                line.Contains("workspace_open", StringComparison.Ordinal) &&
                line.Contains("workspace_status", StringComparison.Ordinal) &&
                line.Contains("symbol_resolve", StringComparison.Ordinal));
            foreach (var term in new[] { "loading", "ready", "failed", "cancelled", "idle", "errorCode", "suggestedAction" })
            {
                Assert.Contains(term, loop, StringComparison.Ordinal);
            }
        }
    }

    private static string RenderedText(GetPromptResult result)
    {
        var message = Assert.Single(result.Messages);
        var content = Assert.IsType<TextContentBlock>(message.Content);
        Assert.Equal(Role.User, message.Role);
        Assert.False(string.IsNullOrWhiteSpace(content.Text));
        return content.Text!;
    }

    private static string FindRepoRoot()
    {
        var candidates = new[]
        {
            Environment.CurrentDirectory,
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..")),
        };
        foreach (var candidate in candidates)
        {
            if (File.Exists(Path.Combine(candidate, "README.md")))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("Could not locate README.md from the test host.");
    }
}
