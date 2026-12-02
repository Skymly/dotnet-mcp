using DotNetMcp.Server;

namespace DotNetMcp.Bench;

internal static class Suites
{
    public static async Task RunFixturesAsync(ScenarioRunner runner)
    {
        // In-repository output directories inherit the checkout's analyzer config.
        // The fixture is the trusted root, not the entire enclosing checkout.
        var root = Directory.CreateTempSubdirectory("dnmcp-bench-fixtures-");
        try
        {
            foreach (var name in new[] { "SampleFilter", "MixedCsharpVb" })
            {
                FixturePaths.CopySource(Path.Combine(FixturePaths.Root, name), Path.Combine(root.FullName, name));
            }
            await using var host = new McpBenchHost([root.FullName]);
            await RunSampleFilterAsync(runner, host, Path.Combine(root.FullName, "SampleFilter", "Sample.slnx")).ConfigureAwait(false);
            await RunMixedAsync(runner, host, Path.Combine(root.FullName, "MixedCsharpVb", "MixedWithFs.slnx")).ConfigureAwait(false);
            await RunAvaloniaAsync(runner, Path.Combine(root.FullName, "xaml")).ConfigureAwait(false);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    public static async Task RunSyntheticAsync(ScenarioRunner runner, BenchOptions options, string? root = null)
    {
        root ??= Path.Combine(Path.GetTempPath(), "dotnet-mcp-bench", $"synth-{options.SyntheticProjects}x{options.SyntheticFiles}");
        var slnx = SyntheticWorkspace.Create(root, options.SyntheticProjects, options.SyntheticFiles);
        await using var host = new McpBenchHost([root]);
        var workspace = await runner.OpenWorkspaceAsync(host, "Synthetic", slnx).ConfigureAwait(false);
        if (workspace is null)
        {
            return;
        }

        await MeasureSymbolSurfaceAsync(
            runner,
            workspace,
            symbolName: "P000.IShared",
            projectFragment: "P000",
            language: "csharp",
            includeRename: false).ConfigureAwait(false);

        var first = workspace.FindProjectId("P000");
        if (first is not null)
        {
            await runner.MeasureToolAsync(
                workspace,
                "Synthetic.project.diagnostics.single",
                "project_diagnostics",
                "project",
                BudgetClass.SingleProject,
                new Dictionary<string, object?> { ["projectId"] = first }).ConfigureAwait(false);
        }

        await runner.MeasureToolAsync(
            workspace,
            "Synthetic.project.diagnostics.batch",
            "project_diagnostics",
            "project",
            BudgetClass.BatchDiagnostics).ConfigureAwait(false);
    }

    public static async Task RunScaleAsync(ScenarioRunner runner, BenchOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.SolutionPath) || !File.Exists(options.SolutionPath))
        {
            throw new ArgumentException(
                "Scale suite requires --solution or DOTNET_MCP_BENCH_SOLUTION pointing at an existing workspace.");
        }

        var path = Path.GetFullPath(options.SolutionPath);
        var root = Path.GetDirectoryName(path)!;
        await using var host = new McpBenchHost([root]);
        var workspace = await runner.OpenWorkspaceAsync(host, "Scale", path).ConfigureAwait(false);
        if (workspace is null)
        {
            return;
        }

        await runner.MeasureToolAsync(
            workspace,
            "Scale.workspace.list_projects",
            "workspace_list_projects",
            "workspace",
            BudgetClass.SingleProject).ConfigureAwait(false);

        await runner.MeasureToolAsync(
            workspace,
            "Scale.workspace.check_drift",
            "workspace_check_drift",
            "workspace",
            BudgetClass.SingleProject).ConfigureAwait(false);

        var symbol = options.SymbolName;
        if (string.IsNullOrWhiteSpace(symbol))
        {
            symbol = await GuessSymbolAsync(workspace).ConfigureAwait(false);
        }

        var projectFragment = string.IsNullOrWhiteSpace(symbol)
            ? null
            : await FindProjectForSymbolAsync(workspace, symbol).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(symbol))
        {
            await MeasureSymbolSurfaceAsync(
                runner,
                workspace,
                symbol,
                projectFragment,
                language: "csharp",
                includeRename: false).ConfigureAwait(false);
        }

        var firstProject = workspace.Projects
            .OrderBy(p => ProjectPreference(p.Name))
            .FirstOrDefault()?.ProjectId;
        if (firstProject is not null)
        {
            await runner.MeasureToolAsync(
                workspace,
                "Scale.project.diagnostics.single",
                "project_diagnostics",
                "project",
                BudgetClass.SingleProject,
                new Dictionary<string, object?> { ["projectId"] = firstProject }).ConfigureAwait(false);
        }

        await runner.MeasureToolAsync(
            workspace,
            "Scale.project.diagnostics.batch",
            "project_diagnostics",
            "project",
            BudgetClass.BatchDiagnostics).ConfigureAwait(false);
    }

    public static Task RunSmokeAsync(ScenarioRunner runner, BenchOptions options)
    {
        var smoke = new BenchOptions
        {
            Suite = "smoke",
            Iterations = 1,
            Warmup = 0,
            Filter = options.Filter,
            OutDir = options.OutDir,
            Cold = options.Cold,
            NoGates = options.NoGates,
            JsonOnly = options.JsonOnly,
            SyntheticProjects = 2,
            SyntheticFiles = 2,
            ReadyTimeout = options.ReadyTimeout,
        };

        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-bench", "smoke");
        return RunSyntheticAsync(runner, smoke, root);
    }

    private static async Task RunSampleFilterAsync(ScenarioRunner runner, McpBenchHost host, string path)
    {
        var workspace = await runner.OpenWorkspaceAsync(host, "SampleFilter", path, restoreFixture: true)
            .ConfigureAwait(false);
        if (workspace is null)
        {
            return;
        }

        await runner.MeasureToolAsync(
            workspace,
            "SampleFilter.workspace.list_projects",
            "workspace_list_projects",
            "workspace",
            BudgetClass.SingleProject).ConfigureAwait(false);

        await runner.MeasureToolAsync(
            workspace,
            "SampleFilter.workspace.check_drift",
            "workspace_check_drift",
            "workspace",
            BudgetClass.SingleProject).ConfigureAwait(false);

        await MeasureSymbolSurfaceAsync(
            runner,
            workspace,
            symbolName: "LibA.Marker",
            projectFragment: "LibA",
            language: "csharp",
            includeRename: true).ConfigureAwait(false);

        var libA = workspace.FindProjectId("LibA", "csharp");
        if (libA is not null)
        {
            await MeasureProjectSurfaceAsync(runner, workspace, "SampleFilter", libA).ConfigureAwait(false);
        }
        else
        {
            foreach (var tool in GeneratorDetailTools.Prepend("project_list_generators"))
            {
                runner.RecordRequiredSetupFailure(workspace.Name, ScenarioId("SampleFilter", tool), tool,
                    "The generator benchmark requires the LibA project.");
            }
        }

        await runner.MeasureToolAsync(
            workspace,
            "SampleFilter.project.diagnostics.batch",
            "project_diagnostics",
            "project",
            BudgetClass.BatchDiagnostics).ConfigureAwait(false);

        const string sourceId = "SampleFilter.symbol.source";
        const string positionId = "SampleFilter.symbol.resolve_at";
        if (runner.Accepts(sourceId) || runner.Accepts(positionId))
        {
            var handle = await workspace.ResolveHandleAsync("LibA.Marker", libA).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Missing fixture symbol LibA.Marker.");
            var args = new Dictionary<string, object?> { ["handle"] = handle };
            await runner.MeasureToolAsync(
                workspace, sourceId, "symbol_source", "symbol", BudgetClass.SingleProject, args).ConfigureAwait(false);
            if (runner.Accepts(positionId))
            {
                var definition = await host.CallAsync("symbol_goto_definition", args).ConfigureAwait(false);
                var location = McpBenchHost.Deserialize<SymbolDefinitionResultDto>(definition).Locations
                    .First(l => l.FilePath is not null && l.Line.HasValue && l.Column.HasValue);
                await runner.MeasureToolAsync(
                    workspace, positionId, "symbol_resolve_at", "symbol", BudgetClass.SingleProject,
                    new Dictionary<string, object?>
                    {
                        ["projectId"] = libA,
                        ["path"] = location.FilePath,
                        ["line"] = location.Line,
                        ["column"] = location.Column,
                    }).ConfigureAwait(false);
            }
        }
    }

    private static async Task RunMixedAsync(ScenarioRunner runner, McpBenchHost host, string path)
    {
        var workspace = await runner.OpenWorkspaceAsync(host, "MixedWithFs", path, restoreFixture: true)
            .ConfigureAwait(false);
        if (workspace is null)
        {
            return;
        }

        await MeasureSymbolSurfaceAsync(
            runner,
            workspace,
            symbolName: "CsLib.Caller",
            projectFragment: "CsLib",
            language: "csharp",
            includeRename: false).ConfigureAwait(false);

        await MeasureSymbolSurfaceAsync(
            runner,
            workspace,
            symbolName: "VbLib.Widget",
            projectFragment: "VbLib",
            language: "vb",
            includeRename: false,
            idPrefix: "MixedWithFs.vb").ConfigureAwait(false);

        await MeasureSymbolSurfaceAsync(
            runner,
            workspace,
            symbolName: "FsLib.Widget",
            projectFragment: "FsLib",
            language: "fsharp",
            includeRename: false,
            idPrefix: "MixedWithFs.fsharp").ConfigureAwait(false);

        foreach (var language in new[] { "vb", "fsharp" })
        {
            var projectId = workspace.Projects.FirstOrDefault(p => p.Language == language)?.ProjectId;
            if (projectId is null)
            {
                continue;
            }

            await runner.MeasureToolAsync(
                workspace,
                $"MixedWithFs.{language}.project.diagnostics.single",
                "project_diagnostics",
                "project",
                BudgetClass.SingleProject,
                new Dictionary<string, object?> { ["projectId"] = projectId }).ConfigureAwait(false);
        }
    }

    private static async Task RunAvaloniaAsync(ScenarioRunner runner, string root)
    {
        var project = SyntheticWorkspace.CreateXamlApp(root);
        await using var host = new McpBenchHost([root]);
        var workspace = await runner.OpenWorkspaceAsync(host, "XamlApp", project)
            .ConfigureAwait(false);
        if (workspace is null)
        {
            return;
        }

        var axaml = Path.Combine(root, "MainWindow.axaml");
        await runner.MeasureToolAsync(
            workspace,
            "XamlApp.xaml.resolve_class",
            "xaml_resolve_class",
            "xaml",
            BudgetClass.SingleProject,
            new Dictionary<string, object?> { ["path"] = axaml },
            required: false).ConfigureAwait(false);

        await runner.MeasureToolAsync(
            workspace,
            "XamlApp.xaml.list_xmlns",
            "xaml_list_xmlns",
            "xaml",
            BudgetClass.SingleProject,
            new Dictionary<string, object?> { ["path"] = axaml },
            required: false).ConfigureAwait(false);

        await runner.MeasureToolAsync(
            workspace,
            "XamlApp.xaml.resolve_name",
            "xaml_resolve_name",
            "xaml",
            BudgetClass.SingleProject,
            new Dictionary<string, object?> { ["path"] = axaml, ["name"] = "TitleText" },
            required: false).ConfigureAwait(false);

        await runner.MeasureToolAsync(
            workspace,
            "XamlApp.xaml.resolve_binding",
            "xaml_resolve_binding",
            "xaml",
            BudgetClass.SingleProject,
            new Dictionary<string, object?> { ["path"] = axaml, ["bindingPath"] = "Name" },
            required: false).ConfigureAwait(false);

        await runner.MeasureToolAsync(
            workspace,
            "XamlApp.xaml.diagnostics",
            "xaml_diagnostics",
            "xaml",
            BudgetClass.SingleProject,
            new Dictionary<string, object?> { ["path"] = axaml },
            required: false).ConfigureAwait(false);
    }

    private static async Task MeasureSymbolSurfaceAsync(
        ScenarioRunner runner,
        WorkspaceCase workspace,
        string symbolName,
        string? projectFragment,
        string? language,
        bool includeRename,
        string? idPrefix = null,
        bool required = true)
    {
        var prefix = idPrefix ?? workspace.Name;
        var projectId = projectFragment is null ? null : workspace.FindProjectId(projectFragment, language);

        await runner.MeasureToolAsync(
            workspace,
            $"{prefix}.symbol.resolve.warm",
            "symbol_resolve",
            "symbol",
            BudgetClass.SingleProject,
            new Dictionary<string, object?> { ["name"] = symbolName, ["projectId"] = projectId },
            required).ConfigureAwait(false);

        var handle = await workspace.ResolveHandleAsync(symbolName, projectId).ConfigureAwait(false);
        if (handle is null)
        {
            return;
        }

        var handleArgs = new Dictionary<string, object?> { ["handle"] = handle };
        await runner.MeasureToolAsync(workspace, $"{prefix}.symbol.summary", "symbol_summary", "symbol", BudgetClass.SingleProject, handleArgs).ConfigureAwait(false);
        await runner.MeasureToolAsync(workspace, $"{prefix}.symbol.goto_definition", "symbol_goto_definition", "symbol", BudgetClass.SingleProject, handleArgs).ConfigureAwait(false);
        await runner.MeasureToolAsync(workspace, $"{prefix}.symbol.members", "symbol_members", "symbol", BudgetClass.SingleProject, handleArgs).ConfigureAwait(false);
        await runner.MeasureToolAsync(workspace, $"{prefix}.symbol.attribution", "symbol_attribution", "symbol", BudgetClass.SingleProject, handleArgs, required: language is null or "csharp" or "vb").ConfigureAwait(false);
        await runner.MeasureToolAsync(
            workspace,
            $"{prefix}.symbol.find_references.scoped",
            "symbol_find_references",
            "symbol",
            BudgetClass.FindRefsScoped,
            new Dictionary<string, object?> { ["handle"] = handle, ["entireSolution"] = false }).ConfigureAwait(false);
        await runner.MeasureToolAsync(
            workspace,
            $"{prefix}.symbol.find_references.entire",
            "symbol_find_references",
            "symbol",
            BudgetClass.FindRefsEntire,
            new Dictionary<string, object?> { ["handle"] = handle, ["entireSolution"] = true }).ConfigureAwait(false);
        var membersResult = await workspace.Host.CallAsync("symbol_members", handleArgs).ConfigureAwait(false);
        string? methodHandle = null;
        if (membersResult.IsError is not true)
        {
            var members = McpBenchHost.Deserialize<SymbolMembersResultDto>(membersResult);
            methodHandle = members.Items.FirstOrDefault(i =>
                    i.Summary.Kind is "Method" or "Function")
                ?.Handle;
        }

        if (methodHandle is not null)
        {
            await runner.MeasureToolAsync(
                workspace,
                $"{prefix}.symbol.find_callers",
                "symbol_find_callers",
                "symbol",
                BudgetClass.FindRefsScoped,
                new Dictionary<string, object?> { ["handle"] = methodHandle }).ConfigureAwait(false);
        }
        await runner.MeasureToolAsync(workspace, $"{prefix}.symbol.find_implementations", "symbol_find_implementations", "symbol", BudgetClass.SingleProject, handleArgs).ConfigureAwait(false);
        await runner.MeasureToolAsync(workspace, $"{prefix}.symbol.type_hierarchy", "symbol_type_hierarchy", "symbol", BudgetClass.SingleProject, handleArgs).ConfigureAwait(false);

        await runner.MeasureParallelAsync(
            workspace,
            $"{prefix}.symbol.summary.parallel4",
            "symbol_summary",
            "symbol",
            BudgetClass.SingleProject,
            _ => handleArgs,
            parallelism: 4).ConfigureAwait(false);

        if (includeRename)
        {
            await runner.MeasureToolAsync(
                workspace,
                $"{prefix}.symbol.preview_rename",
                "symbol_preview_rename",
                "edit",
                BudgetClass.SingleProject,
                new Dictionary<string, object?> { ["handle"] = handle, ["newName"] = "MarkerRenamed" },
                required: false).ConfigureAwait(false);

            await runner.MeasureToolAsync(
                workspace,
                $"{prefix}.symbol.list_refactorings",
                "symbol_list_refactorings",
                "edit",
                BudgetClass.SingleProject,
                handleArgs,
                required: false).ConfigureAwait(false);
        }
    }

    private static readonly string[] GeneratorDetailTools = ["project_list_generated_sources", "project_list_generator_diagnostics"];

    private static string ScenarioId(string prefix, string tool) => $"{prefix}.project.{tool["project_".Length..]}";

    private static async Task MeasureProjectSurfaceAsync(
        ScenarioRunner runner,
        WorkspaceCase workspace,
        string prefix,
        string projectId)
    {
        var args = new Dictionary<string, object?> { ["projectId"] = projectId };
        await runner.MeasureToolAsync(workspace, $"{prefix}.project.diagnostics.single", "project_diagnostics", "project", BudgetClass.SingleProject, args).ConfigureAwait(false);
        await runner.MeasureToolAsync(workspace, $"{prefix}.project.list_generators", "project_list_generators", "project", BudgetClass.SingleProject, args).ConfigureAwait(false);
        if (GeneratorDetailTools.Any(tool => runner.Accepts(ScenarioId(prefix, tool))))
        {
            var list = await workspace.Host.CallAsync("project_list_generators", args).ConfigureAwait(false);
            var identity = list.IsError is true ? null : McpBenchHost.Deserialize<ProjectListGeneratorsResultDto>(list).Generators
                .OrderBy(g => g.AssemblyName, StringComparer.Ordinal).ThenBy(g => g.TypeFullName, StringComparer.Ordinal)
                .FirstOrDefault();
            foreach (var tool in GeneratorDetailTools)
            {
                var id = ScenarioId(prefix, tool);
                if (identity is null)
                {
                    runner.RecordRequiredSetupFailure(workspace.Name, id, tool,
                        list.IsError is true ? "Generator discovery failed." : "The fixture reported no generator identity.");
                    continue;
                }
                var generatorArgs = new Dictionary<string, object?>(args)
                {
                    ["assemblyName"] = identity.AssemblyName,
                    ["typeFullName"] = identity.TypeFullName
                };
                await runner.MeasureToolAsync(workspace, id, tool, "project", BudgetClass.SingleProject, generatorArgs).ConfigureAwait(false);
            }
        }
        await runner.MeasureToolAsync(workspace, $"{prefix}.project.list_dynamic_invocations", "project_list_dynamic_invocations", "project", BudgetClass.SingleProject, args).ConfigureAwait(false);

        var diagnostics = await workspace.Host.CallAsync("project_diagnostics", args).ConfigureAwait(false);
        if (diagnostics.IsError is true)
        {
            return;
        }

        var body = McpBenchHost.Deserialize<ProjectDiagnosticsResultDto>(diagnostics);
        var first = body.Items.FirstOrDefault();
        if (first is null)
        {
            return;
        }

        await runner.MeasureToolAsync(
            workspace,
            $"{prefix}.diagnostics.list_fixes",
            "diagnostics_list_fixes",
            "edit",
            BudgetClass.SingleProject,
            new Dictionary<string, object?>
            {
                ["projectId"] = projectId,
                ["diagnosticId"] = first.Id,
                ["filePath"] = first.FilePath,
                ["line"] = first.Line,
                ["column"] = first.Column,
                ["endLine"] = first.EndLine,
                ["endColumn"] = first.EndColumn,
            },
            required: false).ConfigureAwait(false);
    }

    private static async Task<string?> FindProjectForSymbolAsync(WorkspaceCase workspace, string symbol)
    {
        foreach (var project in workspace.Projects.OrderBy(p => ProjectPreference(p.Name)))
        {
            var handle = await workspace.ResolveHandleAsync(symbol, project.ProjectId).ConfigureAwait(false);
            if (handle is not null)
            {
                return project.Name;
            }
        }

        return workspace.Projects.OrderBy(p => ProjectPreference(p.Name)).FirstOrDefault()?.Name;
    }

    private static int ProjectPreference(string name)
    {
        if (name.Contains("Test", StringComparison.OrdinalIgnoreCase)) return 100;
        if (name.Contains("Bench", StringComparison.OrdinalIgnoreCase)) return 90;
        if (name.Contains("Dummy", StringComparison.OrdinalIgnoreCase)) return 80;
        if (name.Contains("Aot", StringComparison.OrdinalIgnoreCase)) return 70;
        return 0;
    }

    private static async Task<string?> GuessSymbolAsync(WorkspaceCase workspace)
    {
        foreach (var project in workspace.Projects.Where(p => p.Language == "csharp").Take(8))
        {
            var name = project.Name.Split('(')[0].Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var resolved = await workspace.ResolveHandleAsync(name, project.ProjectId).ConfigureAwait(false);
            if (resolved is not null)
            {
                return name;
            }
        }

        return null;
    }
}






