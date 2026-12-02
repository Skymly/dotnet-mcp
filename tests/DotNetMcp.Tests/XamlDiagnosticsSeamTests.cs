using System.Text.Json;
using DotNetMcp.Core;
using DotNetMcp.Server;
using Xunit.Abstractions;

namespace DotNetMcp.Tests;

public class XamlDiagnosticsSeamTests
{
    private readonly ITestOutputHelper _output;

    public XamlDiagnosticsSeamTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task xaml_diagnostic_offsets_use_raw_xml_line_rules()
    {
        var root = CreateTempDir("xml-offsets");
        var solution = Path.Combine(root, "App.slnx");
        var path = Path.Combine(root, "MainWindow.axaml");
        const string source =
            "<?xml version=\"1.0\"?>\r\n" +
            "<Window xmlns=\"https://github.com/avaloniaui\" xmlns:local=\"using:SampleApp\">\r" +
            "    <!-- 😀\u2028 not an XML line break --> <local:NoSuchControl />\r\n" +
            "    <local:Customer NotAProp=\"1\" />\r" +
            "</Window>";
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        await File.WriteAllTextAsync(path, source);
        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root), FakeSolutionLoader.ImmediateWithAvalonia());
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var response = await fx.Client.CallToolAsync("xaml_diagnostics",
                new Dictionary<string, object?> { ["path"] = path });
            Assert.True(response.IsError is not true, InProcessMcpFixture.TextOf(response));
            using var json = JsonDocument.Parse(InProcessMcpFixture.TextOf(response));
            var items = json.RootElement.GetProperty("items").EnumerateArray().ToArray();
            foreach (var (id, expected, line, column) in new[]
            {
                ("XAML0001", "local:NoSuchControl", 3, 41),
                ("XAML0002", "NotAProp", 4, 21)
            })
            {
                var item = Assert.Single(items, d => d.GetProperty("id").GetString() == id);
                var start = item.GetProperty("start").GetInt32();
                var length = item.GetProperty("length").GetInt32();
                _output.WriteLine($"{id} {path} start={start} length={length}, {item.GetRawText()}");
                Assert.Equal(source.IndexOf(expected, StringComparison.Ordinal), start);
                Assert.Equal(expected, source.Substring(start, length));
                Assert.Equal((line, column), (item.GetProperty("line").GetInt32(), item.GetProperty("column").GetInt32()));
            }
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task zero_budget_preserves_binding_semantics_for_fully_qualified_datatype()
    {
        var root = CreateTempDir("zero-binding");
        var solution = Path.Combine(root, "App.slnx");
        var axaml = Path.Combine(root, "MainWindow.axaml");
        const string text = """
            <Window xmlns="urn:test-no-mapping"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    x:Class="SampleApp.MainWindow"
                    x:DataType="SampleApp.Customer">
                <TextBlock Text="{Binding MissingFirst}" />
                <TextBlock Text="{Binding Name}" />
            </Window>
            """;
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        await File.WriteAllTextAsync(axaml, text);
        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root), FakeSolutionLoader.ImmediateWithAvalonia(),
                softBudgetOptions: new SoftBudgetOptions { SingleProjectCompile = TimeSpan.Zero });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var all = new List<DiagnosticItemDto>();
            string? cursor = null;
            for (var i = 0; i < 30; i++)
            {
                var response = await fx.Client.CallToolAsync("xaml_diagnostics",
                    new Dictionary<string, object?> { ["path"] = axaml, ["limit"] = 1, ["cursor"] = cursor });
                Assert.True(response.IsError is not true, InProcessMcpFixture.TextOf(response));
                var page = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(response);
                all.AddRange(page.Items);
                cursor = page.NextCursor;
                if (!page.Truncated) break;
                Assert.NotNull(cursor);
            }
            Assert.Null(cursor);
            var binding = Assert.Single(all, item => item.Id == "XAML0003");
            Assert.Contains("MissingFirst", binding.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(all, item => item.Id == "XAML0005");
            var start = text.IndexOf("Text=", StringComparison.Ordinal);
            var line = text[..start].Count(c => c == '\n') + 1;
            var column = start - text.LastIndexOf('\n', start);
            Assert.Equal((axaml, line, column, line, column + 4),
                (binding.FilePath, binding.Line, binding.Column, binding.EndLine, binding.EndColumn));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task zero_budget_reports_missing_name_field_after_resuming_class_and_xmlns_preparation()
    {
        var root = CreateTempDir("zero-name");
        var solution = Path.Combine(root, "App.slnx");
        var axaml = Path.Combine(root, "MainWindow.axaml");
        const string text = """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    x:Class="SampleApp.MainWindow">
                <TextBlock x:Name="GhostName" />
            </Window>
            """;
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        await File.WriteAllTextAsync(axaml, text);
        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root),
                FakeSolutionLoader.ImmediateWithAvalonia(includeNameGenerator: false),
                softBudgetOptions: new SoftBudgetOptions { SingleProjectCompile = TimeSpan.Zero });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);
            var all = new List<DiagnosticItemDto>();
            string? cursor = null;
            for (var i = 0; i < 30; i++)
            {
                var response = await fx.Client.CallToolAsync("xaml_diagnostics",
                    new Dictionary<string, object?> { ["path"] = axaml, ["limit"] = 1, ["cursor"] = cursor });
                Assert.True(response.IsError is not true, InProcessMcpFixture.TextOf(response));
                var page = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(response);
                all.AddRange(page.Items);
                cursor = page.NextCursor;
                if (!page.Truncated) break;
                Assert.NotNull(cursor);
            }
            Assert.Null(cursor);
            var name = Assert.Single(all, item => item.Id == "XAML0004");
            var start = text.IndexOf("x:Name", StringComparison.Ordinal);
            var line = text[..start].Count(c => c == '\n') + 1;
            var column = start - text.LastIndexOf('\n', start);
            Assert.Equal((axaml, line, column, line, column + "x:Name".Length),
                (name.FilePath, name.Line, name.Column, name.EndLine, name.EndColumn));
            Assert.Contains("GhostName", name.Message, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task xaml_diagnostics_reports_semantic_problems_not_just_wellformed_xml()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        var axaml = Path.Combine(root, "MainWindow.axaml");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        await File.WriteAllTextAsync(axaml, """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="using:SampleApp"
                    x:Class="SampleApp.MainWindow"
                    x:DataType="local:Customer">
                <local:NoSuchControl />
                <local:Customer NotAProp="1" />
                <TextBlock Text="{Binding NoSuchPath}" />
                <TextBlock x:Name="GhostName" />
            </Window>
            """);

        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root),
                FakeSolutionLoader.ImmediateWithAvalonia(includeNameGenerator: false));
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var result = await fx.Client.CallToolAsync(
                "xaml_diagnostics",
                new Dictionary<string, object?> { ["path"] = axaml });

            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(result);
            Assert.Contains(body.Items, i => i.Id == "XAML0001" && i.Message.Contains("NoSuchControl", StringComparison.Ordinal));
            Assert.Contains(body.Items, i => i.Id == "XAML0002" && i.Message.Contains("NotAProp", StringComparison.Ordinal));
            Assert.Contains(body.Items, i => i.Id == "XAML0003" && i.Message.Contains("NoSuchPath", StringComparison.Ordinal));
            Assert.Contains(body.Items, i => i.Id == "XAML0004" && i.Message.Contains("GhostName", StringComparison.Ordinal));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task xaml_diagnostics_paginates_and_rejects_stale_epoch_cursor()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        var axaml = Path.Combine(root, "MainWindow.axaml");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        var unknowns = string.Join("\n", Enumerable.Range(0, 6).Select(i => $"    <local:Missing{i} />"));
        await File.WriteAllTextAsync(axaml, $"""
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="using:SampleApp"
                    x:Class="SampleApp.MainWindow">
            {unknowns}
            </Window>
            """);

        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root),
                FakeSolutionLoader.ImmediateWithAvalonia());
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var page = await fx.Client.CallToolAsync(
                "xaml_diagnostics",
                new Dictionary<string, object?> { ["path"] = axaml, ["limit"] = 2 });
            Assert.True(page.IsError is not true, InProcessMcpFixture.TextOf(page));
            var body = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(page);
            Assert.True(body.Truncated);
            Assert.False(string.IsNullOrWhiteSpace(body.NextCursor));
            Assert.Equal(2, body.Items.Count);

            var stale = MemberPageCursor.Encode(epoch: 999, offset: 0, tool: "xaml_diagnostics", queryId: axaml);
            var staleResult = await fx.Client.CallToolAsync(
                "xaml_diagnostics",
                new Dictionary<string, object?> { ["path"] = axaml, ["cursor"] = stale });
            Assert.True(staleResult.IsError is true);
            var staleBody = InProcessMcpFixture.Deserialize<PolicyErrorDto>(staleResult);
            Assert.Equal(PolicyErrorCodes.StaleCursor, staleBody.Error);
            Assert.Contains("do not retry", staleBody.SuggestedAction, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task xaml_diagnostics_malformed_xml_is_parse_error()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        var axaml = Path.Combine(root, "MainWindow.axaml");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        await File.WriteAllTextAsync(axaml, "<Window xmlns=broken");

        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root),
                FakeSolutionLoader.ImmediateWithAvalonia());
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var result = await fx.Client.CallToolAsync(
                "xaml_diagnostics",
                new Dictionary<string, object?> { ["path"] = axaml });
            Assert.True(result.IsError is true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<PolicyErrorDto>(result);
            Assert.Equal(PolicyErrorCodes.XamlParseError, body.Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task xaml_diagnostics_zero_budget_returns_a_truncated_page_with_next_cursor()
    {
        var root = CreateTempDir("root");
        var solution = Path.Combine(root, "App.slnx");
        var axaml = Path.Combine(root, "MainWindow.axaml");
        await File.WriteAllTextAsync(solution, "<Solution></Solution>");
        await File.WriteAllTextAsync(axaml, """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="using:SampleApp"
                    x:Class="SampleApp.MainWindow">
                <local:MissingA />
                <local:MissingB />
            </Window>
            """);

        try
        {
            await using var fx = new InProcessMcpFixture(
                TestTrustedRoots.Create(root),
                FakeSolutionLoader.ImmediateWithAvalonia(),
                softBudgetOptions: new SoftBudgetOptions { SingleProjectCompile = TimeSpan.Zero });
            await WorkspaceReady.OpenUntilReadyAsync(fx, solution);

            var result = await fx.Client.CallToolAsync(
                "xaml_diagnostics",
                new Dictionary<string, object?> { ["path"] = axaml });

            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(result);
            Assert.True(body.Truncated);
            Assert.False(string.IsNullOrWhiteSpace(body.NextCursor));
            Assert.DoesNotContain("hard", body.Message, StringComparison.OrdinalIgnoreCase);
            var all = body.Items.ToList();
            var cursor = body.NextCursor;
            var positions = new HashSet<(int Stage, int Unit, int Offset)>();
            for (var i = 0; i < 30 && cursor is not null; i++)
            {
                Assert.True(ScanPageCursor.TryDecode(cursor, out _, out _, out _, out var stage, out var unit,
                    out var offset, out _, out _, out _));
                Assert.True(positions.Add((stage, unit, offset)), "XAML diagnostic progress did not advance.");
                var response = await fx.Client.CallToolAsync("xaml_diagnostics",
                    new Dictionary<string, object?> { ["path"] = axaml, ["limit"] = 1, ["cursor"] = cursor });
                Assert.True(response.IsError is not true, InProcessMcpFixture.TextOf(response));
                var page = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(response);
                all.AddRange(page.Items);
                cursor = page.NextCursor;
                if (!page.Truncated) Assert.Null(cursor);
            }
            Assert.Null(cursor);
            var text = await File.ReadAllTextAsync(axaml);
            var expected = new[] { "local:MissingA", "local:MissingB" }.Select(name =>
            {
                var start = text.IndexOf(name, StringComparison.Ordinal);
                Assert.True(start >= 0);
                var line = text[..start].Count(c => c == '\n') + 1;
                var column = start - text.LastIndexOf('\n', start);
                return ("XAML0001", (string?)axaml, (int?)line, (int?)column,
                    (int?)line, (int?)(column + name.Length));
            });
            Assert.Equal(expected, all.Select(item =>
                (item.Id, item.FilePath, item.Line, item.Column, item.EndLine, item.EndColumn)));
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static string CreateTempDir(string label)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotnet-mcp-{label}-{Guid.NewGuid():N}");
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
        }
    }
}
