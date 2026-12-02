#pragma warning disable MCPEXP001

using System.Text.Json;
using System.Diagnostics;
using DotNetMcp.Server;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace DotNetMcp.Tests;

public class TasksExtensionSeamTests
{
    [Fact]
    public async Task non_tasks_client_still_uses_workspace_open_and_status()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");

        var loader = new FixtureShapeSeamTests.PacedLoader();
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                loader);

            var open = await fx.Client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = solution });
            Assert.True(open.IsError is not true);

            await loader.ReportedZero.Task.WaitAsync(WorkspaceReady.DefaultTimeout);
            var initial = await fx.Client.CallToolAsync("workspace_status", new Dictionary<string, object?>());
            Assert.Equal("loading", InProcessMcpFixture.Deserialize<WorkspaceStatusDto>(initial).Phase);
            loader.ContinueToPartial.TrySetResult();
            loader.Release.TrySetResult();
            var clock = Stopwatch.StartNew();
            while (true)
            {
                var poll = await fx.Client.CallToolAsync("workspace_status", new Dictionary<string, object?>());
                Assert.True(poll.IsError is not true, InProcessMcpFixture.TextOf(poll));
                var latest = InProcessMcpFixture.Deserialize<WorkspaceStatusDto>(poll);
                if (latest.Phase == "ready")
                    break;
                Assert.True(latest.Phase == "loading",
                    $"Unexpected workspace phase {latest.Phase}: error={latest.Error}, message={latest.Message}");
                Assert.True(clock.Elapsed < WorkspaceReady.DefaultTimeout,
                    $"workspace timed out: {latest.Phase}, {latest.Error}, {latest.Message}");
                await Task.Delay(50);
            }
        }
        finally
        {
            loader.ContinueToPartial.TrySetResult();
            loader.Release.TrySetResult();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task tasks_call_workspace_status_completes_via_tasks_get()
    {
        await using var fx = new InProcessMcpFixture(TrustedRoots.Create([Path.GetTempPath()]));
        var raw = await fx.Client.CallToolAsTaskAsync(new CallToolRequestParams
        {
            Name = "workspace_status",
            Arguments = new Dictionary<string, JsonElement>()
        });

        Assert.True(raw.IsTask, "Client opt-in should create a task when server has WithTasks");
        var created = raw.TaskCreated!;
        Assert.False(string.IsNullOrWhiteSpace(created.TaskId));

        Assert.IsType<CompletedTaskResult>(await WaitForTaskAsync(fx, created.TaskId, expectCancellation: false));
    }

    [Fact]
    public async Task tasks_cancel_reaches_tool_cancellation_token()
    {
        await using var fx = InProcessMcpFixture.CreateWithCancelProbe();
        var observation = fx.GetRequiredService<TasksCancelProbeObservation>();
        var raw = await fx.Client.CallToolAsTaskAsync(new CallToolRequestParams
        {
            Name = "tasks_cancel_probe",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["seconds"] = JsonSerializer.SerializeToElement(30)
            }
        });
        Assert.True(raw.IsTask);
        var taskId = raw.TaskCreated!.TaskId;
        await observation.Started.WaitAsync(WorkspaceReady.DefaultTimeout);
        await fx.Client.CancelTaskAsync(taskId);

        Assert.IsType<CancelledTaskResult>(await WaitForTaskAsync(fx, taskId, expectCancellation: true));
        await observation.Cancelled.WaitAsync(WorkspaceReady.DefaultTimeout);
        Assert.True(observation.SawCancelled, "tasks/cancel must cancel the tool CancellationToken");
    }

    private static async Task<GetTaskResult> WaitForTaskAsync(
        InProcessMcpFixture fx, string taskId, bool expectCancellation)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var state = await fx.Client.GetTaskAsync(taskId);
            if (state is CompletedTaskResult or CancelledTaskResult or FailedTaskResult)
            {
                Assert.True(expectCancellation ? state is CancelledTaskResult : state is CompletedTaskResult,
                    $"Unexpected task terminal state: {state}");
                return state;
            }
            Assert.True(clock.Elapsed < WorkspaceReady.DefaultTimeout, $"Task did not finish: {state}");
            await Task.Delay(50);
        }
    }

    private static string CreateTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotnet-mcp-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // best-effort cleanup
        }
    }
}
