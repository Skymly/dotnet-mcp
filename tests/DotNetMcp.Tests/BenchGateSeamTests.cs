using DotNetMcp.Bench;
using DotNetMcp.Server;
using ModelContextProtocol.Protocol;

namespace DotNetMcp.Tests;

public class BenchGateSeamTests
{
    [Fact]
    public async Task invalid_generator_call_fails_required_scenario_even_during_warmup()
    {
        var runner = CreateRunner();
        await using var host = new McpBenchHost([Path.GetTempPath()]);
        var workspace = new WorkspaceCase { Name = "Sample", Path = "Sample.slnx", Host = host };
        await runner.MeasureToolAsync(workspace, "missing-identity", "project_list_generated_sources",
            "project", BudgetClass.SingleProject, new Dictionary<string, object?> { ["projectId"] = "x" });
        var row = Assert.Single(runner.Report.Scenarios);
        Assert.False(string.IsNullOrWhiteSpace(row.Error));
        Assert.Equal("fail", row.BudgetStatus);
        Assert.Equal(0, row.Iterations);
        runner.EvaluateGates();
        Assert.Equal(1, runner.ExitCode());
    }

    [Fact]
    public void generator_cardinality_is_the_number_of_rows_in_the_generators_array()
    {
        var observation = ToolObservation.From(new CallToolResult
        {
            Content = [new TextContentBlock { Text = """{"generators":[{"assemblyName":"A","typeFullName":"A.G"},{"assemblyName":"B","typeFullName":"B.G"}]}""" }]
        });
        Assert.Equal(2, observation.ResultCount);
    }

    [Fact]
    public async Task measured_generator_count_matches_protocol_and_a_parallel_error_is_not_hidden_by_last_success()
    {
        var root = Directory.CreateTempSubdirectory("dnmcp-bench-gate-");
        try
        {
            var fixture = Path.Combine(root.FullName, "SampleFilter");
            FixturePaths.CopySource(Path.Combine(FixturePaths.Root, "SampleFilter"), fixture);
            await using var host = new McpBenchHost([root.FullName]);
            var runner = CreateRunner();
            MsBuildBootstrap.EnsureRegistered();
            var workspace = await runner.OpenWorkspaceAsync(host, "Sample", Path.Combine(fixture, "Sample.slnx"), restoreFixture: true);
            Assert.True(workspace is not null, string.Join("; ", runner.Report.Workspaces.Select(w => w.Error)));
            var projectId = Assert.Single(workspace.Projects, p => p.Name == "LibA").ProjectId;
            var args = new Dictionary<string, object?> { ["projectId"] = projectId };
            var response = await host.CallAsync("project_list_generators", args);
            Assert.False(response.IsError is true, McpBenchHost.TextOf(response));
            var generators = McpBenchHost.Deserialize<ProjectListGeneratorsResultDto>(response).Generators;
            Assert.NotEmpty(generators);
            await runner.MeasureToolAsync(workspace, "list", "project_list_generators", "project", BudgetClass.SingleProject, args);
            var list = Assert.Single(runner.Report.Scenarios, s => s.Id == "list");
            Assert.Null(list.Error);
            Assert.Equal(generators.Count, list.ResultCount);
            await runner.MeasureParallelAsync(workspace, "parallel", "project_list_generators", "project",
                BudgetClass.SingleProject, i => i == 0 ? new Dictionary<string, object?>() : args, parallelism: 2);
            var parallel = Assert.Single(runner.Report.Scenarios, s => s.Id == "parallel");
            Assert.Equal("fail", parallel.BudgetStatus);
            Assert.False(string.IsNullOrWhiteSpace(parallel.Error));
            runner.EvaluateGates();
            Assert.Equal(1, runner.ExitCode());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void empty_scenario_set_fails_every_gate()
    {
        var runner = CreateRunner();
        runner.EvaluateGates();

        Assert.Equal(1, runner.ExitCode());
        Assert.Equal(4, runner.Report.Gates.Count);
        Assert.All(runner.Report.Gates, gate => Assert.Equal("fail", gate.Status));
        Assert.Contains(runner.Report.Gates, gate => gate.Message.Contains("No scenarios ran", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("missing")]
    public void blocked_workspace_open_fails_gates(string phase)
    {
        var runner = CreateRunner();
        runner.Report.Workspaces.Add(new WorkspaceReport
        {
            Name = "Sample",
            Path = "missing.slnx",
            Phase = phase,
            Error = "open blocked",
        });

        runner.EvaluateGates();

        Assert.Equal(1, runner.ExitCode());
        Assert.All(runner.Report.Gates, gate => Assert.Equal("fail", gate.Status));
        Assert.Contains(runner.Report.Gates, gate => gate.Message.Contains(phase, StringComparison.Ordinal));
    }

    [Fact]
    public void required_scenario_under_budget_passes_gates()
    {
        var runner = CreateRunner();
        runner.Report.Workspaces.Add(new WorkspaceReport
        {
            Name = "Sample",
            Path = "Sample.slnx",
            Phase = "ready",
        });
        runner.Report.Scenarios.Add(new ScenarioReport
        {
            Id = "Sample.workspace.open.return",
            Tool = "workspace_open",
            Group = "workspace",
            Workspace = "Sample",
            Required = true,
            BudgetClass = "open-return",
            BudgetMs = 500,
            Iterations = 1,
            ElapsedMs = new TimingStats { Min = 1, Mean = 1, P50 = 1, P95 = 10, Max = 10 },
            BudgetStatus = "pass",
        });

        runner.EvaluateGates();

        Assert.Equal(0, runner.ExitCode());
        Assert.Equal(4, runner.Report.Gates.Count);
        Assert.DoesNotContain(runner.Report.Gates, gate => gate.Status == "fail");
    }

    [Fact]
    public void open_ready_over_60s_does_not_fail_client_timeout_gate()
    {
        var runner = RunnerWith(BudgetClass.OpenReady, p95: 90_000, budgetMs: 120_000, id: "Sample.workspace.open.ready");
        runner.EvaluateGates();

        var timeout = Assert.Single(runner.Report.Gates, gate => gate.Id == "under-client-timeout");
        Assert.Equal("pass", timeout.Status);
    }

    [Fact]
    public void single_call_over_60s_fails_client_timeout_gate()
    {
        var runner = RunnerWith(BudgetClass.SingleProject, p95: 60_000, budgetMs: 120_000, id: "Sample.symbol.resolve.warm");
        runner.EvaluateGates();

        var timeout = Assert.Single(runner.Report.Gates, gate => gate.Id == "under-client-timeout");
        Assert.Equal("fail", timeout.Status);
    }

    private static ScenarioRunner RunnerWith(string budgetClass, double p95, double budgetMs, string id)
    {
        var runner = CreateRunner();
        runner.Report.Workspaces.Add(new WorkspaceReport
        {
            Name = "Sample",
            Path = "Sample.slnx",
            Phase = "ready",
        });
        runner.Report.Scenarios.Add(new ScenarioReport
        {
            Id = "Sample.workspace.open.return",
            Tool = "workspace_open",
            Group = "workspace",
            Workspace = "Sample",
            Required = true,
            BudgetClass = BudgetClass.OpenReturn,
            BudgetMs = 500,
            Iterations = 1,
            ElapsedMs = new TimingStats { Min = 1, Mean = 1, P50 = 1, P95 = 10, Max = 10 },
            BudgetStatus = "pass",
        });
        runner.Report.Scenarios.Add(new ScenarioReport
        {
            Id = id,
            Tool = "workspace_status",
            Group = "workspace",
            Workspace = "Sample",
            Required = true,
            BudgetClass = budgetClass,
            BudgetMs = budgetMs,
            Iterations = 1,
            ElapsedMs = new TimingStats { Min = p95, Mean = p95, P50 = p95, P95 = p95, Max = p95 },
            BudgetStatus = "pass",
        });
        return runner;
    }
    private static ScenarioRunner CreateRunner()
    {
        var options = new BenchOptions { Suite = "smoke", JsonOnly = true, OutDir = Path.GetTempPath() };
        var report = new BenchReport
        {
            TimestampUtc = DateTime.UtcNow,
            Suite = options.Suite,
            Environment = new BenchEnvironment
            {
                Os = "test",
                Framework = "test",
                ProcessorCount = 1,
                MachineName = "test",
                WorkingSetMiBAtStart = 1,
            },
            Options = new BenchOptionsSnapshot
            {
                Suite = options.Suite,
                Iterations = 1,
                Warmup = 0,
                Cold = false,
            },
        };
        return new ScenarioRunner(options, report, ProcessSampler.Start());
    }
}
