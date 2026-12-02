using System.Diagnostics;
using DotNetMcp.Server;

namespace DotNetMcp.Tests;

public class FsharpQuerySemanticsTests
{
    [Fact]
    public async Task callers_report_incomplete_coverage_for_real_file_with_parse_error()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-fsharp-broken-caller-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        const string valid = """
            module Query
            let target n = n + 1
            let caller n = target n + target n
            """;
        try
        {
            var project = await CreateProjectAsync(root, valid);
            await BuildAsync(project);
            await File.WriteAllTextAsync(Path.Combine(root, "Query.fs"), valid + "\nlet broken = (\n");
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));
            await WorkspaceReady.OpenUntilReadyAsync(fx, project, WorkspaceReady.MsBuildTimeout);
            var target = await ResolveAsync(fx, "Query.target");
            var caller = await ResolveAsync(fx, "Query.caller");
            for (var i = 0; i < 2; i++)
            {
                var result = await CallersAsync(fx, target.Handle);
                Assert.Equal(2, result.Items.Count);
                Assert.All(result.Items, item => Assert.Equal(caller.Handle, item.CallerHandle));
                Assert.Contains("incomplete", result.Message, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Page complete", result.Message, StringComparison.Ordinal);
                Assert.Contains("Query.fs", result.Message, StringComparison.OrdinalIgnoreCase);
            }
            var source = await fx.Client.CallToolAsync("symbol_source",
                new Dictionary<string, object?> { ["handle"] = target.Handle });
            Assert.True(source.IsError is true, InProcessMcpFixture.TextOf(source));
            Assert.Contains("SourceUnavailable", InProcessMcpFixture.TextOf(source), StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task callers_include_recursive_binding_and_exact_overload_callers()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-fsharp-callers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var source = """
            module Query

            let earlier n = n + 1
            let rec count n =
                if n > 0 then count (n - 1) else 0
            type Worker() =
                member _.Ping(x: int) = x
                member _.Ping(x: string) = x.Length
                member this.UseInt() = this.Ping(1)
                member this.UseText() = this.Ping("x")
            """.ReplaceLineEndings("\n");
        try
        {
            var project = await CreateProjectAsync(root, source);
            await BuildAsync(project);
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));
            await WorkspaceReady.OpenUntilReadyAsync(fx, project, WorkspaceReady.MsBuildTimeout);
            var count = await ResolveAsync(fx, "Query.count");
            var countSource = await fx.Client.CallToolAsync("symbol_source",
                new Dictionary<string, object?> { ["handle"] = count.Handle });
            Assert.True(countSource.IsError is not true, InProcessMcpFixture.TextOf(countSource));
            var countDeclaration = Assert.Single(InProcessMcpFixture.Deserialize<SymbolSourceResultDto>(countSource).Declarations);
            Assert.Equal("let rec count n =\n    if n > 0 then count (n - 1) else 0", countDeclaration.Text);
            Assert.False(countDeclaration.Truncated);
            var recursive = await CallersAsync(fx, count.Handle);
            var recursiveCall = Assert.Single(recursive.Items);
            Assert.Equal(count.Handle, recursiveCall.CallerHandle);
            Assert.Equal("count", recursiveCall.CallerSummary.DisplayName);
            Assert.Equal(5, recursiveCall.Line);
            var line = source.Split('\n')[4];
            Assert.Equal(line.IndexOf("count", StringComparison.Ordinal) + 1, recursiveCall.Column);

            var worker = await ResolveAsync(fx, "Query.Worker");
            var membersResult = await fx.Client.CallToolAsync("symbol_members",
                new Dictionary<string, object?> { ["handle"] = worker.Handle, ["limit"] = 100 });
            Assert.True(membersResult.IsError is not true, InProcessMcpFixture.TextOf(membersResult));
            var members = InProcessMcpFixture.Deserialize<SymbolMembersResultDto>(membersResult).Items;
            var intPing = Assert.Single(members, m => m.Handle.Contains("Ping(System.Int32)", StringComparison.Ordinal));
            var textPing = Assert.Single(members, m => m.Handle.Contains("Ping(System.String)", StringComparison.Ordinal));
            var intSource = await fx.Client.CallToolAsync("symbol_source",
                new Dictionary<string, object?> { ["handle"] = intPing.Handle });
            var textSource = await fx.Client.CallToolAsync("symbol_source",
                new Dictionary<string, object?> { ["handle"] = textPing.Handle });
            Assert.True(intSource.IsError is not true, InProcessMcpFixture.TextOf(intSource));
            Assert.True(textSource.IsError is not true, InProcessMcpFixture.TextOf(textSource));
            Assert.Equal("member _.Ping(x: int) = x",
                Assert.Single(InProcessMcpFixture.Deserialize<SymbolSourceResultDto>(intSource).Declarations).Text);
            Assert.Equal("member _.Ping(x: string) = x.Length",
                Assert.Single(InProcessMcpFixture.Deserialize<SymbolSourceResultDto>(textSource).Declarations).Text);
            var intCaller = Assert.Single((await CallersAsync(fx, intPing.Handle)).Items);
            var textCaller = Assert.Single((await CallersAsync(fx, textPing.Handle)).Items);
            Assert.Equal("UseInt", intCaller.CallerSummary.DisplayName);
            Assert.Equal("UseText", textCaller.CallerSummary.DisplayName);
            Assert.Equal((await ResolveAsync(fx, "Query.Worker.UseInt")).Handle, intCaller.CallerHandle);
            Assert.Equal((await ResolveAsync(fx, "Query.Worker.UseText")).Handle, textCaller.CallerHandle);
            Assert.Equal(9, intCaller.Line);
            Assert.Equal(10, textCaller.Line);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task resolve_reports_checked_fsharp_accessibility_for_bindings_and_members()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-fsharp-access-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        const string source = """
            module Query

            let publicValue () = 1
            let internal internalValue () = 2
            let private privateValue () = 3
            type Worker() =
                member _.PublicMember() = 1
                member internal _.InternalMember() = 2
                member private _.PrivateMember() = 3
            """;
        try
        {
            var project = await CreateProjectAsync(root, source);
            await BuildAsync(project);
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));
            await WorkspaceReady.OpenUntilReadyAsync(fx, project, WorkspaceReady.MsBuildTimeout);
            Assert.Equal("Public", (await ResolveAsync(fx, "Query.publicValue")).Summary.Accessibility);
            Assert.Equal("Internal", (await ResolveAsync(fx, "Query.internalValue")).Summary.Accessibility);
            Assert.Equal("Private", (await ResolveAsync(fx, "Query.privateValue")).Summary.Accessibility);
            Assert.Equal("Public", (await ResolveAsync(fx, "Query.Worker.PublicMember")).Summary.Accessibility);
            Assert.Equal("Internal", (await ResolveAsync(fx, "Query.Worker.InternalMember")).Summary.Accessibility);
            Assert.Equal("Private", (await ResolveAsync(fx, "Query.Worker.PrivateMember")).Summary.Accessibility);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task record_source_contains_closing_brace_and_excludes_following_declaration(string newline)
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnet-mcp-fsharp-query-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var project = Path.Combine(root, "Query.fsproj");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="Query.fs" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Query.fs"), """
            module Query

            /// A pair.
            type Pair = {
                First: int
                Second: int
            }

            let following () = 42

            type Choice =
                | Red
                | Blue of int
            """.ReplaceLineEndings(newline));
        try
        {
            await BuildAsync(project);
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));
            await WorkspaceReady.OpenUntilReadyAsync(fx, project, WorkspaceReady.MsBuildTimeout);
            var resolved = await fx.Client.CallToolAsync("symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "Query.Pair" });
            Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;
            var full = await fx.Client.CallToolAsync("symbol_source",
                new Dictionary<string, object?> { ["handle"] = handle, ["maxChars"] = 60000 });
            Assert.True(full.IsError is not true, InProcessMcpFixture.TextOf(full));
            var source = InProcessMcpFixture.Deserialize<SymbolSourceResultDto>(full);
            var declaration = Assert.Single(source.Declarations);
            Assert.False(source.Truncated);
            Assert.False(declaration.Truncated);
            Assert.Equal("/// A pair.\ntype Pair = {\n    First: int\n    Second: int\n}".ReplaceLineEndings(newline), declaration.Text);
            Assert.DoesNotContain("following", declaration.Text, StringComparison.Ordinal);

            var shortResult = await fx.Client.CallToolAsync("symbol_source",
                new Dictionary<string, object?> { ["handle"] = handle, ["maxChars"] = 25 });
            Assert.True(shortResult.IsError is not true, InProcessMcpFixture.TextOf(shortResult));
            var shortened = InProcessMcpFixture.Deserialize<SymbolSourceResultDto>(shortResult);
            Assert.True(shortened.Truncated);
            Assert.True(Assert.Single(shortened.Declarations).Truncated);

            var field = await ResolveAsync(fx, "Query.Pair.First");
            var fieldResult = await fx.Client.CallToolAsync("symbol_source",
                new Dictionary<string, object?> { ["handle"] = field.Handle });
            Assert.True(fieldResult.IsError is not true, InProcessMcpFixture.TextOf(fieldResult));
            Assert.Equal("First: int", Assert.Single(InProcessMcpFixture.Deserialize<SymbolSourceResultDto>(fieldResult).Declarations).Text);

            var unionCase = await ResolveAsync(fx, "Query.Choice.Blue");
            var caseResult = await fx.Client.CallToolAsync("symbol_source",
                new Dictionary<string, object?> { ["handle"] = unionCase.Handle });
            Assert.True(caseResult.IsError is not true, InProcessMcpFixture.TextOf(caseResult));
            Assert.Equal("| Blue of int", Assert.Single(InProcessMcpFixture.Deserialize<SymbolSourceResultDto>(caseResult).Declarations).Text);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static async Task<string> CreateProjectAsync(string root, string source)
    {
        var project = Path.Combine(root, "Query.fsproj");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="Query.fs" /></ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Query.fs"), source);
        return project;
    }

    private static async Task<SymbolResolveResultDto> ResolveAsync(InProcessMcpFixture fx, string name)
    {
        var result = await fx.Client.CallToolAsync("symbol_resolve", new Dictionary<string, object?> { ["name"] = name });
        Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
        return InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(result);
    }

    private static async Task<SymbolFindCallersResultDto> CallersAsync(InProcessMcpFixture fx, string handle)
    {
        var result = await fx.Client.CallToolAsync("symbol_find_callers", new Dictionary<string, object?> { ["handle"] = handle });
        Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
        return InProcessMcpFixture.Deserialize<SymbolFindCallersResultDto>(result);
    }

    private static async Task BuildAsync(string project)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        foreach (var arg in new[] { "build", project, "-c", "Release", "--nologo" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
            await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        Assert.True(process.ExitCode == 0, (await stdout) + (await stderr));
    }
}
