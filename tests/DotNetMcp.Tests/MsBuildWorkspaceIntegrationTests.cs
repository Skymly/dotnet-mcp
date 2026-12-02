using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using DotNetMcp.Core;
using DotNetMcp.Server;

namespace DotNetMcp.Tests;

public class MsBuildWorkspaceIntegrationTests
{
    private static readonly Lazy<string> AllFixtures = new(() => CreateFixtureSnapshot(null));
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<string>> IsolatedFixtures = new();

    public static string FixturesRoot => AllFixtures.Value;
    public static string IsolatedFixtureRoot(string name) =>
        IsolatedFixtures.GetOrAdd(name, key => new Lazy<string>(() => CreateFixtureSnapshot(key))).Value;

    public static string SampleSlnx => Path.Combine(IsolatedFixtureRoot("SampleFilter"), "Sample.slnx");
    public static string SampleSlnf => Path.Combine(IsolatedFixtureRoot("SampleFilter"), "Sample.slnf");
    public static string MultiTfmProject => Path.Combine(IsolatedFixtureRoot("MultiTfm"), "MultiTfm.csproj");
    public static string VbProject => Path.Combine(IsolatedFixtureRoot("MixedCsharpVb"), "VbLib", "VbLib.vbproj");
    public static string MixedSlnx => Path.Combine(IsolatedFixtureRoot("MixedCsharpVb"), "Mixed.slnx");
    public static string FsProject => Path.Combine(IsolatedFixtureRoot("MixedCsharpVb"), "FsLib", "FsLib.fsproj");
    public static string MixedWithFsSlnx => Path.Combine(IsolatedFixtureRoot("MixedCsharpVb"), "MixedWithFs.slnx");
    public static string AvaloniaProject => Path.Combine(IsolatedFixtureRoot("AvaloniaApp"), "AvaloniaApp.csproj");
    public static string AvaloniaMainWindow => Path.Combine(IsolatedFixtureRoot("AvaloniaApp"), "MainWindow.axaml");

    private static string CreateFixtureSnapshot(string? name)
    {
        var sourceRoot = Path.Combine(AppContext.BaseDirectory, "fixtures");
        var destination = Path.Combine(Path.GetTempPath(), "dotnet-mcp-fixture-" + Guid.NewGuid().ToString("N"));
        CopyFixtureDirectory(name is null ? sourceRoot : Path.Combine(sourceRoot, name), destination);
        if (name is not null)
        {
            foreach (var file in new[] { ".editorconfig", "Directory.Build.props", "Directory.Packages.props" })
            {
                var source = Path.Combine(sourceRoot, file);
                var target = Path.Combine(destination, file);
                if (File.Exists(source) && !File.Exists(target))
                {
                    File.Copy(source, target);
                }
            }
        }
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(destination, recursive: true); } catch { }
        };
        return destination;
    }


    [Fact]
    public async Task workspace_open_slnx_status_ready_lists_sample_projects()
    {
        Assert.True(File.Exists(SampleSlnx), $"Missing fixture: {SampleSlnx}");
        var root = Path.GetDirectoryName(SampleSlnx)!;

        await using var fx = new InProcessMcpFixture(
            TrustedRoots.Create([root]),
            solutionLoader: null);

        var open = await fx.Client.CallToolAsync(
            "workspace_open",
            new Dictionary<string, object?> { ["path"] = SampleSlnx });
        Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));

        var status = await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);
        Assert.Equal("ready", status.Phase);

        var list = await fx.Client.CallToolAsync(
            "workspace_list_projects",
            new Dictionary<string, object?>());
        Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
        var body = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);

        Assert.Contains(body.Projects, p => p.Name.Contains("LibA", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(body.Projects, p => p.Name.Contains("LibB", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(body.Projects, p => p.Name.Contains("App", StringComparison.OrdinalIgnoreCase));
        Assert.True(body.Projects.Count >= 3);
        Assert.All(body.Projects, p => Assert.Equal("net8.0", p.TargetFramework));
    }

    [Fact]
    public async Task workspace_open_slnf_loads_filtered_projects()
    {
        Assert.True(File.Exists(SampleSlnf), $"Missing fixture: {SampleSlnf}");
        var root = Path.GetDirectoryName(SampleSlnf)!;

        await using var fx = new InProcessMcpFixture(
            TrustedRoots.Create([root]),
            solutionLoader: null);

        var open = await fx.Client.CallToolAsync(
            "workspace_open",
            new Dictionary<string, object?> { ["path"] = SampleSlnf });
        Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));

        var status = await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);
        Assert.Equal("ready", status.Phase);

        var list = await fx.Client.CallToolAsync(
            "workspace_list_projects",
            new Dictionary<string, object?>());
        Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
        var body = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);

        Assert.Contains(body.Projects, p => p.Name.Contains("LibA", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(body.Projects, p => p.Name.Contains("App", StringComparison.OrdinalIgnoreCase));
        Assert.True(body.Projects.Count >= 2);
    }

    [Fact]
    public async Task workspace_open_multi_tfm_project_lists_separate_rows()
    {
        Assert.True(File.Exists(MultiTfmProject), $"Missing fixture: {MultiTfmProject}");
        var root = Path.GetDirectoryName(MultiTfmProject)!;

        await using var fx = new InProcessMcpFixture(
            TrustedRoots.Create([root]),
            solutionLoader: null);

        var open = await fx.Client.CallToolAsync(
            "workspace_open",
            new Dictionary<string, object?> { ["path"] = MultiTfmProject });
        Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));

        var status = await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);
        Assert.Equal("ready", status.Phase);

        var list = await fx.Client.CallToolAsync(
            "workspace_list_projects",
            new Dictionary<string, object?>());
        Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
        var body = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);

        Assert.True(body.Projects.Count >= 2, $"Expected >=2 TFM rows, got {body.Projects.Count}: {string.Join(", ", body.Projects.Select(p => p.Name))}");
        Assert.Contains(body.Projects, p => p.TargetFramework == "net8.0");
        Assert.Contains(body.Projects, p => p.TargetFramework == "net9.0");
    }


    [Fact]
    public async Task workspace_open_vbproj_reaches_ready_and_lists_vb_language()
    {
        Assert.True(File.Exists(VbProject), $"Missing fixture: {VbProject}");
        var root = Path.GetDirectoryName(Path.GetDirectoryName(VbProject))!;

        await using var fx = new InProcessMcpFixture(
            TrustedRoots.Create([root]),
            solutionLoader: null);

        var open = await fx.Client.CallToolAsync(
            "workspace_open",
            new Dictionary<string, object?> { ["path"] = VbProject });
        Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));

        var status = await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);
        Assert.Equal("ready", status.Phase);

        var list = await fx.Client.CallToolAsync(
            "workspace_list_projects",
            new Dictionary<string, object?>());
        Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
        var body = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);

        Assert.Contains(body.Projects, p =>
            p.Name.Contains("VbLib", StringComparison.OrdinalIgnoreCase) && p.Language == "vb");
        Assert.All(body.Projects, p => Assert.Equal("vb", p.Language));
    }

    [Fact]
    public async Task workspace_open_mixed_solution_lists_csharp_and_vb_languages()
    {
        Assert.True(File.Exists(MixedSlnx), $"Missing fixture: {MixedSlnx}");
        var root = Path.GetDirectoryName(MixedSlnx)!;

        await using var fx = new InProcessMcpFixture(
            TrustedRoots.Create([root]),
            solutionLoader: null);

        var open = await fx.Client.CallToolAsync(
            "workspace_open",
            new Dictionary<string, object?> { ["path"] = MixedSlnx });
        Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));

        var status = await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);
        Assert.Equal("ready", status.Phase);

        var list = await fx.Client.CallToolAsync(
            "workspace_list_projects",
            new Dictionary<string, object?>());
        Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
        var body = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);

        Assert.Contains(body.Projects, p =>
            p.Name.Contains("CsLib", StringComparison.OrdinalIgnoreCase) && p.Language == "csharp");
        Assert.Contains(body.Projects, p =>
            p.Name.Contains("VbLib", StringComparison.OrdinalIgnoreCase) && p.Language == "vb");
    }


    [Fact]
    public async Task workspace_open_fsproj_reaches_ready_and_lists_fsharp_language()
    {
        Assert.True(File.Exists(FsProject), $"Missing fixture: {FsProject}");
        var root = Path.GetDirectoryName(Path.GetDirectoryName(FsProject))!;

        await using var fx = new InProcessMcpFixture(
            TrustedRoots.Create([root]),
            solutionLoader: null);

        var open = await fx.Client.CallToolAsync(
            "workspace_open",
            new Dictionary<string, object?> { ["path"] = FsProject });
        Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));

        var status = await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);
        Assert.Equal("ready", status.Phase);

        var list = await fx.Client.CallToolAsync(
            "workspace_list_projects",
            new Dictionary<string, object?>());
        Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
        var body = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);

        Assert.Contains(body.Projects, p =>
            p.Name.Contains("FsLib", StringComparison.OrdinalIgnoreCase) && p.Language == "fsharp");
        Assert.All(body.Projects, p => Assert.Equal("fsharp", p.Language));
        Assert.True(fx.WorkspaceHost.TryGetReadySession(out var session));
        Assert.Equal(fx.WorkspaceHost.CurrentEpoch, session!.Epoch);
        Assert.Equal(session.Epoch, session.FSharpSnapshot.Epoch);
        Assert.NotEmpty(session.FSharpSnapshot.Projects);
    }

    [Fact]
    public async Task workspace_open_mixed_solution_lists_csharp_vb_and_fsharp_languages()
    {
        Assert.True(File.Exists(MixedWithFsSlnx), $"Missing fixture: {MixedWithFsSlnx}");
        var root = Path.GetDirectoryName(MixedWithFsSlnx)!;

        await using var fx = new InProcessMcpFixture(
            TrustedRoots.Create([root]),
            solutionLoader: null);

        var open = await fx.Client.CallToolAsync(
            "workspace_open",
            new Dictionary<string, object?> { ["path"] = MixedWithFsSlnx });
        Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));

        var status = await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);
        Assert.Equal("ready", status.Phase);

        var list = await fx.Client.CallToolAsync(
            "workspace_list_projects",
            new Dictionary<string, object?>());
        Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
        var body = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);

        Assert.Contains(body.Projects, p =>
            p.Name.Contains("CsLib", StringComparison.OrdinalIgnoreCase) && p.Language == "csharp");
        Assert.Contains(body.Projects, p =>
            p.Name.Contains("VbLib", StringComparison.OrdinalIgnoreCase) && p.Language == "vb");
        Assert.Contains(body.Projects, p =>
            p.Name.Contains("FsLib", StringComparison.OrdinalIgnoreCase) && p.Language == "fsharp");
    }
    [Fact]
    public async Task workspace_open_mixed_solution_resolves_fsharp_widget()
    {
        Assert.True(File.Exists(MixedWithFsSlnx), $"Missing fixture: {MixedWithFsSlnx}");
        var root = Path.GetDirectoryName(MixedWithFsSlnx)!;

        await using var fx = new InProcessMcpFixture(
            TrustedRoots.Create([root]),
            solutionLoader: null);

        var open = await fx.Client.CallToolAsync(
            "workspace_open",
            new Dictionary<string, object?> { ["path"] = MixedWithFsSlnx });
        Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));

        var status = await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);
        Assert.Equal("ready", status.Phase);

        var resolved = await fx.Client.CallToolAsync(
            "symbol_resolve",
            new Dictionary<string, object?> { ["name"] = "FsLib.Widget" });
        Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
        var body = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved);
        Assert.StartsWith("fsharp:", body.Handle, StringComparison.Ordinal);
        Assert.Equal("Widget", body.Summary.DisplayName);
        Assert.Equal("fsharp", body.Summary.Language);
    }

    [Fact]
    public async Task workspace_open_fsproj_find_callers_returns_enclosing_member_not_callee()
    {
        Assert.True(File.Exists(MixedWithFsSlnx), $"Missing fixture: {MixedWithFsSlnx}");
        var root = Path.GetDirectoryName(MixedWithFsSlnx)!;

        await using var fx = new InProcessMcpFixture(
            TrustedRoots.Create([root]),
            solutionLoader: null);

        var open = await fx.Client.CallToolAsync(
            "workspace_open",
            new Dictionary<string, object?> { ["path"] = MixedWithFsSlnx });
        Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));

        var status = await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);
        Assert.Equal("ready", status.Phase);

        var pingResolved = await fx.Client.CallToolAsync(
            "symbol_resolve",
            new Dictionary<string, object?> { ["name"] = "FsLib.Widget.ping" });
        Assert.True(pingResolved.IsError is not true, InProcessMcpFixture.TextOf(pingResolved));
        var ping = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(pingResolved);

        var callerResolved = await fx.Client.CallToolAsync(
            "symbol_resolve",
            new Dictionary<string, object?> { ["name"] = "FsLib.Widget.pingCaller" });
        Assert.True(callerResolved.IsError is not true, InProcessMcpFixture.TextOf(callerResolved));
        var caller = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(callerResolved);

        var callers = await fx.Client.CallToolAsync(
            "symbol_find_callers",
            new Dictionary<string, object?> { ["handle"] = ping.Handle });
        Assert.True(callers.IsError is not true, InProcessMcpFixture.TextOf(callers));
        var body = InProcessMcpFixture.Deserialize<SymbolFindCallersResultDto>(callers);

        Assert.Contains(body.Items, item => item.CallerHandle == caller.Handle);
        Assert.DoesNotContain(body.Items, item => item.CallerHandle == ping.Handle);
        Assert.Contains(body.Items, item =>
            string.Equals(item.CallerSummary.DisplayName, "pingCaller", StringComparison.Ordinal));
    }

    [Fact]
    public async Task workspace_open_mixed_solution_resolves_vb_widget()
    {
        Assert.True(File.Exists(MixedWithFsSlnx), $"Missing fixture: {MixedWithFsSlnx}");
        var root = Path.GetDirectoryName(MixedWithFsSlnx)!;

        await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));

        var open = await fx.Client.CallToolAsync(
            "workspace_open",
            new Dictionary<string, object?> { ["path"] = MixedWithFsSlnx });
        Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
        var status = await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);
        Assert.Equal("ready", status.Phase);

        var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
        var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);
        var vb = Assert.Single(projects.Projects, p => p.Language == "vb");

        var resolved = await fx.Client.CallToolAsync(
            "symbol_resolve",
            new Dictionary<string, object?> { ["name"] = "Widget", ["projectId"] = vb.ProjectId });
        Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
        var body = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved);
        Assert.StartsWith("vb:", body.Handle, StringComparison.Ordinal);
        Assert.Equal("vb", body.Summary.Language);

        var gotoDef = await fx.Client.CallToolAsync(
            "symbol_goto_definition",
            new Dictionary<string, object?> { ["handle"] = body.Handle });
        Assert.True(gotoDef.IsError is not true, InProcessMcpFixture.TextOf(gotoDef));
    }

    [Fact]
    public async Task workspace_open_mixed_solution_fsharp_attribution_is_not_supported()
    {
        Assert.True(File.Exists(MixedWithFsSlnx), $"Missing fixture: {MixedWithFsSlnx}");
        var root = Path.GetDirectoryName(MixedWithFsSlnx)!;

        await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));

        var open = await fx.Client.CallToolAsync(
            "workspace_open",
            new Dictionary<string, object?> { ["path"] = MixedWithFsSlnx });
        Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
        await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);

        var resolved = await fx.Client.CallToolAsync(
            "symbol_resolve",
            new Dictionary<string, object?> { ["name"] = "FsLib.Widget" });
        Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
        var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;

        var attr = await fx.Client.CallToolAsync(
            "symbol_attribution",
            new Dictionary<string, object?> { ["handle"] = handle });
        Assert.True(attr.IsError is true, InProcessMcpFixture.TextOf(attr));
        var body = InProcessMcpFixture.Deserialize<PolicyErrorDto>(attr);
        Assert.Equal(PolicyErrorCodes.GeneratorLanguageNotSupported, body.Error);
        Assert.DoesNotContain("Handwritten", body.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ready workspace", body.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task workspace_open_avalonia_resolves_xaml_class()
    {
        Assert.True(File.Exists(AvaloniaProject), $"Missing fixture: {AvaloniaProject}");
        Assert.True(File.Exists(AvaloniaMainWindow), $"Missing fixture: {AvaloniaMainWindow}");
        var root = Path.GetDirectoryName(AvaloniaProject)!;

        await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));

        var open = await fx.Client.CallToolAsync(
            "workspace_open",
            new Dictionary<string, object?> { ["path"] = AvaloniaProject });
        Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
        await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);

        var resolved = await fx.Client.CallToolAsync(
            "xaml_resolve_class",
            new Dictionary<string, object?> { ["path"] = AvaloniaMainWindow });
        Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
        var body = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved);
        Assert.Equal("MainWindow", body.Summary.DisplayName);
        Assert.Contains("SampleApp", body.Handle, StringComparison.Ordinal);
    }

    [Fact]
    public async Task workspace_open_msbuild_analyzer_project_attributes_custom_marker()
    {
        var root = CreateTempDir("genhost");
        var dllSrc = Path.Combine(AppContext.BaseDirectory, "CustomGenerator.dll");
        Assert.True(File.Exists(dllSrc), $"Missing CustomGenerator.dll next to tests: {dllSrc}");
        File.Copy(dllSrc, Path.Combine(root, "CustomGenerator.dll"));

        var project = Path.Combine(root, "Host.csproj");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <ItemGroup>
                <Analyzer Include="CustomGenerator.dll" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Placeholder.cs"), """
            namespace Host;
            public static class Placeholder
            {
            }
            """);

        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));

            var open = await fx.Client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = project });
            Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
            await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);

            var resolved = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "SampleApp.Generated.CustomMarker" });
            Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;

            var attr = await fx.Client.CallToolAsync(
                "symbol_attribution",
                new Dictionary<string, object?> { ["handle"] = handle });
            Assert.True(attr.IsError is not true, InProcessMcpFixture.TextOf(attr));
            var body = InProcessMcpFixture.Deserialize<SymbolAttributionResultDto>(attr);
            Assert.Equal("SourceGenerator", body.OriginKind);
            Assert.NotNull(body.Generator);
            Assert.Equal("CustomGenerator.MarkerGenerator", body.Generator!.TypeFullName);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task workspace_open_msbuild_analyzer_outside_roots_is_loaded_graph_error()
    {
        var root = CreateTempDir("genhost-in");
        var outside = CreateTempDir("genhost-out");
        var dllSrc = Path.Combine(AppContext.BaseDirectory, "CustomGenerator.dll");
        Assert.True(File.Exists(dllSrc), $"Missing CustomGenerator.dll next to tests: {dllSrc}");
        var outsideDll = Path.Combine(outside, "CustomGenerator.dll");
        File.Copy(dllSrc, outsideDll);

        var project = Path.Combine(root, "Host.csproj");
        var include = outsideDll.Replace("&", "&amp;", StringComparison.Ordinal);
        await File.WriteAllTextAsync(project, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <ItemGroup>
                <Analyzer Include="{include}" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Placeholder.cs"), """
            namespace Host;
            public static class Placeholder
            {
            }
            """);

        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));

            var open = await fx.Client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = project });
            Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));

            var status = await WaitUntilFailedAsync(fx, WorkspaceReady.MsBuildTimeout);
            Assert.Equal(PolicyErrorCodes.LoadedGraphOutsideTrustedRoots, status.ErrorCode);
            Assert.DoesNotContain(outsideDll, status.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDelete(root);
            TryDelete(outside);
        }
    }

    [Fact]
    public async Task workspace_open_checks_host_roots_when_loader_roots_differ()
    {
        var filterDirectory = Path.Combine(FixturesRoot, "SampleFilter");
        var filter = Path.Combine(filterDirectory, "SampleMultiTfm.slnf");
        var loader = new MsBuildSolutionLoader(TrustedRoots.Create([FixturesRoot]));
        await using var fx = new InProcessMcpFixture(TrustedRoots.Create([filterDirectory]), loader);

        var open = await fx.Client.CallToolAsync(
            "workspace_open",
            new Dictionary<string, object?> { ["path"] = filter });
        Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));

        var status = await WaitUntilFailedAsync(fx, WorkspaceReady.MsBuildTimeout);
        Assert.Equal(PolicyErrorCodes.LoadedGraphOutsideTrustedRoots, status.ErrorCode);
    }

    [Fact]
    public async Task workspace_open_generator_host_unbuilt_analyzer_reference_surfaces_declared_path()
    {
        var root = CreateTempDir("unbuilt-generator");
        try
        {
            CopyFixtureDirectory(Path.Combine(FixturesRoot, "GeneratorHost"), Path.Combine(root, "GeneratorHost"));
            CopyFixtureDirectory(Path.Combine(FixturesRoot, "CustomGenerator"), Path.Combine(root, "CustomGenerator"));
            var project = Path.Combine(root, "GeneratorHost", "GeneratorHost.csproj");
            var generatorProject = Path.Combine(root, "CustomGenerator", "CustomGenerator.csproj");
            var projectBytes = await File.ReadAllBytesAsync(project);
            var generatorProjectBytes = await File.ReadAllBytesAsync(generatorProject);

            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));

            var open = await fx.Client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = project });
            Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
            await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);
            Assert.Equal(projectBytes, await File.ReadAllBytesAsync(project));
            Assert.Equal(generatorProjectBytes, await File.ReadAllBytesAsync(generatorProject));

            var list = await fx.Client.CallToolAsync(
                "workspace_list_projects",
                new Dictionary<string, object?>());
            Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);
            var hostId = Assert.Single(projects.Projects, p =>
                p.Name.Contains("GeneratorHost", StringComparison.OrdinalIgnoreCase)).ProjectId;

            var result = await fx.Client.CallToolAsync(
                "project_list_generators",
                new Dictionary<string, object?> { ["projectId"] = hostId });
            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<ProjectListGeneratorsResultDto>(result);

            var unresolved = Assert.Single(body.UnresolvedAnalyzerReferences!);
            Assert.EndsWith("CustomGenerator.dll", unresolved, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(
                Path.Combine("CustomGenerator", "bin"),
                unresolved,
                StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(unresolved), $"Expected an unbuilt analyzer path, found: {unresolved}");
            Assert.DoesNotContain(body.Generators, g =>
                string.Equals(g.AssemblyName, "CustomGenerator", StringComparison.Ordinal));
            Assert.False(string.IsNullOrWhiteSpace(body.Message));
            Assert.Contains("unresolvedAnalyzerReferences", body.Message, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task workspace_open_msbuild_analyzer_lists_real_generator_identities()
    {
        var root = CreateTempDir("genhost-list");
        var dllSrc = Path.Combine(AppContext.BaseDirectory, "CustomGenerator.dll");
        Assert.True(File.Exists(dllSrc), $"Missing CustomGenerator.dll next to tests: {dllSrc}");
        File.Copy(dllSrc, Path.Combine(root, "CustomGenerator.dll"));

        var project = Path.Combine(root, "Host.csproj");
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
              <ItemGroup>
                <Analyzer Include="CustomGenerator.dll" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(root, "Placeholder.cs"), """
            namespace Host;
            public static class Placeholder
            {
            }
            """);

        try
        {
            await using var fx = new InProcessMcpFixture(TrustedRoots.Create([root]));

            var open = await fx.Client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = project });
            Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
            await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);

            var list = await fx.Client.CallToolAsync(
                "workspace_list_projects",
                new Dictionary<string, object?>());
            Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
            var projectId = Assert.Single(
                InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list).Projects).ProjectId;

            var result = await fx.Client.CallToolAsync(
                "project_list_generators",
                new Dictionary<string, object?> { ["projectId"] = projectId });
            Assert.True(result.IsError is not true, InProcessMcpFixture.TextOf(result));
            var body = InProcessMcpFixture.Deserialize<ProjectListGeneratorsResultDto>(result);

            Assert.Contains(body.Generators, g =>
                g.AssemblyName == "CustomGenerator"
                && g.TypeFullName == "CustomGenerator.MarkerGenerator");
            Assert.Null(body.UnresolvedAnalyzerReferences);
            Assert.DoesNotContain(
                "unresolvedAnalyzerReferences",
                InProcessMcpFixture.TextOf(result),
                StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task workspace_open_fsproj_rename_rejects_illegal_identifiers()
    {
        var source = Path.Combine(FixturesRoot, "MixedCsharpVb", "FsLib");
        Assert.True(Directory.Exists(source), $"Missing fixture: {source}");
        var root = CreateTempDir("fs-ident");
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(root, Path.GetFileName(file)));
        }

        var project = Path.Combine(root, "FsLib.fsproj");
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                solutionLoader: null);

            var open = await fx.Client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = project });
            Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
            await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);

            var pingResolved = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "FsLib.Widget.ping" });
            Assert.True(pingResolved.IsError is not true, InProcessMcpFixture.TextOf(pingResolved));
            var handle = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(pingResolved).Handle;

            foreach (var bad in new[] { "1bad", "a-b", "Foo.Bar", "let", " " })
            {
                var preview = await fx.Client.CallToolAsync(
                    "symbol_preview_rename",
                    new Dictionary<string, object?>
                    {
                        ["handle"] = handle,
                        ["newName"] = bad
                    });
                Assert.True(preview.IsError is true, "accepted " + bad + " " + InProcessMcpFixture.TextOf(preview));
                Assert.Equal(
                    PolicyErrorCodes.InvalidRenameName,
                    InProcessMcpFixture.Deserialize<PolicyErrorDto>(preview).Error);
            }

            var ok = await fx.Client.CallToolAsync(
                "symbol_preview_rename",
                new Dictionary<string, object?>
                {
                    ["handle"] = handle,
                    ["newName"] = "pong"
                });
            Assert.True(ok.IsError is not true, InProcessMcpFixture.TextOf(ok));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task workspace_open_fsproj_overload_members_have_distinct_handles()
    {
        var source = Path.Combine(FixturesRoot, "MixedCsharpVb", "FsLib");
        Assert.True(Directory.Exists(source), $"Missing fixture: {source}");
        var root = CreateTempDir("fs-overloads");
        File.Copy(Path.Combine(source, "FsLib.fsproj"), Path.Combine(root, "FsLib.fsproj"));
        await File.WriteAllTextAsync(
            Path.Combine(root, "Widget.fs"),
            """
            module FsLib.Widget

            type Gadget() =
                member _.Ping(x: int) = 1
                member _.Ping(x: string) = 0
            """);
        var project = Path.Combine(root, "FsLib.fsproj");
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                solutionLoader: null);

            var open = await fx.Client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = project });
            Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
            await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);

            var resolved = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "Gadget" });
            Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
            var gadget = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved);

            var attribution = await fx.Client.CallToolAsync(
                "symbol_attribution",
                new Dictionary<string, object?> { ["handle"] = gadget.Handle });
            Assert.True(attribution.IsError is true, InProcessMcpFixture.TextOf(attribution));
            Assert.Equal(
                PolicyErrorCodes.GeneratorLanguageNotSupported,
                InProcessMcpFixture.Deserialize<PolicyErrorDto>(attribution).Error);

            var members = await fx.Client.CallToolAsync(
                "symbol_members",
                new Dictionary<string, object?> { ["handle"] = gadget.Handle, ["limit"] = 50 });
            Assert.True(members.IsError is not true, InProcessMcpFixture.TextOf(members));
            var page = InProcessMcpFixture.Deserialize<SymbolMembersResultDto>(members);
            var pings = page.Items.Where(m => m.Summary.DisplayName == "Ping").ToList();
            Assert.True(pings.Count >= 2, "items=" + string.Join(",", page.Items.Select(i => i.Summary.DisplayName + ":" + i.Handle)));
            Assert.Equal(pings.Count, pings.Select(p => p.Handle).Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task workspace_open_fsproj_deleted_file_is_not_queryable_after_reopen()
    {
        var source = Path.Combine(FixturesRoot, "MixedCsharpVb", "FsLib");
        Assert.True(Directory.Exists(source), $"Missing fixture: {source}");
        var root = CreateTempDir("fs-stale-text");
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(root, Path.GetFileName(file)));
        }

        var extra = Path.Combine(root, "Ghost.fs");
        await File.WriteAllTextAsync(extra, "module FsLib.Ghost\n\nlet hidden () = 1\n");
        var project = Path.Combine(root, "FsLib.fsproj");
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                solutionLoader: null);

            async Task OpenReadyAsync()
            {
                var open = await fx.Client.CallToolAsync(
                    "workspace_open",
                    new Dictionary<string, object?> { ["path"] = project });
                Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
                await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);
            }

            await OpenReadyAsync();
            var found = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "FsLib.Ghost.hidden" });
            Assert.True(found.IsError is not true, InProcessMcpFixture.TextOf(found));

            File.Delete(extra);
            await OpenReadyAsync();
            var gone = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "FsLib.Ghost.hidden" });
            Assert.True(gone.IsError is true, InProcessMcpFixture.TextOf(gone));
            Assert.Equal(
                PolicyErrorCodes.SymbolNotFound,
                InProcessMcpFixture.Deserialize<PolicyErrorDto>(gone).Error);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task workspace_open_fsproj_source_edit_is_visible_after_reopen()
    {
        var source = Path.Combine(FixturesRoot, "MixedCsharpVb", "FsLib");
        Assert.True(Directory.Exists(source), $"Missing fixture: {source}");
        var root = CreateTempDir("fs-notify");
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(root, Path.GetFileName(file)));
        }

        var project = Path.Combine(root, "FsLib.fsproj");
        var widget = Path.Combine(root, "Widget.fs");
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                solutionLoader: null);

            async Task OpenReadyAsync()
            {
                var open = await fx.Client.CallToolAsync(
                    "workspace_open",
                    new Dictionary<string, object?> { ["path"] = project });
                Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
                await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);
            }

            await OpenReadyAsync();
            var ping = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "FsLib.Widget.ping" });
            Assert.True(ping.IsError is not true, InProcessMcpFixture.TextOf(ping));
            var again = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "FsLib.Widget.ping" });
            Assert.True(again.IsError is not true, InProcessMcpFixture.TextOf(again));

            await File.AppendAllTextAsync(widget, "\nlet zoom () = 3\n");
            await OpenReadyAsync();
            var zoom = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "FsLib.Widget.zoom" });
            Assert.True(zoom.IsError is not true, InProcessMcpFixture.TextOf(zoom));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task workspace_open_fsproj_preview_apply_rename_writes_disk_and_advances_epoch()
    {
        var source = Path.Combine(FixturesRoot, "MixedCsharpVb", "FsLib");
        Assert.True(Directory.Exists(source), $"Missing fixture: {source}");
        var root = CreateTempDir("fs-rename");
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(root, Path.GetFileName(file)));
        }

        var project = Path.Combine(root, "FsLib.fsproj");
        var widget = Path.Combine(root, "Widget.fs");
        try
        {
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                solutionLoader: null);

            var open = await fx.Client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = project });
            Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
            await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);

            var epoch = fx.WorkspaceHost.CurrentEpoch;
            var pingResolved = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "FsLib.Widget.ping" });
            Assert.True(pingResolved.IsError is not true, InProcessMcpFixture.TextOf(pingResolved));
            var ping = InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(pingResolved);

            var before = await File.ReadAllTextAsync(widget);
            var preview = await fx.Client.CallToolAsync(
                "symbol_preview_rename",
                new Dictionary<string, object?>
                {
                    ["handle"] = ping.Handle,
                    ["newName"] = "pong"
                });
            Assert.True(preview.IsError is not true, InProcessMcpFixture.TextOf(preview));
            var previewBody = InProcessMcpFixture.Deserialize<SymbolPreviewRenameResultDto>(preview);
            Assert.Contains(previewBody.Documents, d =>
                d.Path.EndsWith("Widget.fs", StringComparison.OrdinalIgnoreCase) &&
                d.NewText.Contains("pong", StringComparison.Ordinal));
            Assert.Equal(before, await File.ReadAllTextAsync(widget));

            var apply = await fx.Client.CallToolAsync(
                "symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = previewBody.PreviewId });
            Assert.True(apply.IsError is not true, InProcessMcpFixture.TextOf(apply));
            var applyBody = InProcessMcpFixture.Deserialize<SymbolApplyRenameResultDto>(apply);
            Assert.True(applyBody.Epoch > epoch, $"epoch {epoch} -> {applyBody.Epoch}");
            Assert.Contains("pong", await File.ReadAllTextAsync(widget), StringComparison.Ordinal);
            Assert.DoesNotContain("let ping ", await File.ReadAllTextAsync(widget), StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task workspace_open_fsproj_with_project_reference_resolves_without_fs0039()
    {
        var source = Path.Combine(FixturesRoot, "FsharpProjectRef");
        Assert.True(Directory.Exists(source), $"Missing fixture: {source}");
        var root = CreateTempDir("fs-refs");
        CopyDirectory(source, root);
        var csproj = Path.Combine(root, "CsDep", "CsDep.csproj");
        var fsproj = Path.Combine(root, "FsApp", "FsApp.fsproj");
        try
        {
            RunDotnetBuild(fsproj);
            var assemblyPath = Path.Combine(root, "FsApp", "bin", "Release", "net8.0", "FsApp.dll");
            using (var stream = File.OpenRead(assemblyPath))
            using (var pe = new PEReader(stream))
            {
                var metadata = pe.GetMetadataReader();
                var module = Assert.Single(metadata.TypeDefinitions.Select(metadata.GetTypeDefinition), type =>
                    metadata.GetString(type.Namespace) == "FsApp" &&
                    metadata.GetString(type.Name) == "Use");
                Assert.Contains(module.GetMethods().Select(metadata.GetMethodDefinition), method =>
                    metadata.GetString(method.Name) == "take" &&
                    (method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public);
            }
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                solutionLoader: null);

            var open = await fx.Client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = fsproj });
            Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
            await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);

            var list = await fx.Client.CallToolAsync(
                "workspace_list_projects",
                new Dictionary<string, object?>());
            Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);
            var fsId = Assert.Single(projects.Projects, p =>
                p.Name.Contains("FsApp", StringComparison.OrdinalIgnoreCase)).ProjectId;

            var diags = await fx.Client.CallToolAsync(
                "project_diagnostics",
                new Dictionary<string, object?> { ["projectId"] = fsId });
            Assert.True(diags.IsError is not true, InProcessMcpFixture.TextOf(diags));
            var page = InProcessMcpFixture.Deserialize<ProjectDiagnosticsResultDto>(diags);
            Assert.DoesNotContain(page.Items, d =>
                d.Id.Contains("FS0039", StringComparison.OrdinalIgnoreCase) ||
                d.Message.Contains("CsDep", StringComparison.Ordinal));

            var resolved = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?> { ["name"] = "FsApp.Use.take" });
            Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task workspace_open_fsharp_cross_project_refuses_csharp_rename_but_allows_unrelated_and_private()
    {
        var root = CreateTempDir("cs-to-fs");
        CopyDirectory(Path.Combine(FixturesRoot, "FsharpProjectRef"), root);
        try
        {
            var csPath = Path.Combine(root, "CsDep", "Marker.cs");
            var fsPath = Path.Combine(root, "FsApp", "Use.fs");
            var original = await File.ReadAllTextAsync(csPath);
            await File.WriteAllTextAsync(csPath,
                "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"FsApp\")]\n" +
                original.Replace(
                "public static int Value", "private static int Hidden => 2;\n    public static int Value",
                StringComparison.Ordinal) + """

                internal static class InternalMarker { internal static int Value => 3; }
                public class BaseMarker { protected int ProtectedValue => 4; }
                file class LocalOnly { public int Value => 5; }

                """);
            await File.AppendAllTextAsync(fsPath, """

                let internalValue = CsDep.InternalMarker.Value
                type Derived() =
                    inherit CsDep.BaseMarker()
                    member this.Read() = this.ProtectedValue

                """);
            Directory.CreateDirectory(Path.Combine(root, "Independent"));
            await File.WriteAllTextAsync(Path.Combine(root, "Independent", "Independent.fsproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
                  <ItemGroup><Compile Include="Alone.fs" /></ItemGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(root, "Independent", "Alone.fs"), "module Independent\nlet value = 1\n");
            Directory.CreateDirectory(Path.Combine(root, "Unused"));
            await File.WriteAllTextAsync(Path.Combine(root, "Unused", "Unused.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(root, "Unused", "Lonely.cs"), "namespace Unused; public class Lonely { }\n");
            var slnx = Path.Combine(root, "Mixed.slnx");
            await File.WriteAllTextAsync(slnx, """
                <Solution>
                  <Project Path="CsDep/CsDep.csproj" />
                  <Project Path="FsApp/FsApp.fsproj" />
                  <Project Path="Independent/Independent.fsproj" />
                  <Project Path="Unused/Unused.csproj" />
                </Solution>
                """);
            RunDotnetBuild(slnx);
            var csBefore = await File.ReadAllBytesAsync(csPath);
            var fsBefore = await File.ReadAllBytesAsync(fsPath);
            await using (var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), solutionLoader: null))
            {
                await WorkspaceReady.OpenUntilReadyAsync(fx, slnx, WorkspaceReady.MsBuildTimeout);
                var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
                Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
                var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list).Projects;
                var csId = Assert.Single(projects, project => project.Name == "CsDep").ProjectId;
                var unusedId = Assert.Single(projects, project => project.Name == "Unused").ProjectId;
                var marker = await ResolveHandleAsync(fx, "CsDep.Marker", csId);
                var preview = await fx.Client.CallToolAsync("symbol_preview_rename",
                    new Dictionary<string, object?> { ["handle"] = marker, ["newName"] = "RenamedMarker" });
                Assert.True(preview.IsError is true, InProcessMcpFixture.TextOf(preview));
                var error = InProcessMcpFixture.Deserialize<PolicyErrorDto>(preview);
                Assert.Equal(PolicyErrorCodes.FSharpCrossProjectRenameUnsupported, error.Error);
                Assert.Contains("FsApp", error.Message, StringComparison.Ordinal);
                Assert.DoesNotContain("Independent", error.Message, StringComparison.Ordinal);

                foreach (var name in new[]
                {
                    "CsDep.InternalMarker", "CsDep.InternalMarker.Value", "CsDep.BaseMarker.ProtectedValue"
                })
                {
                    var visible = await ResolveHandleAsync(fx, name, csId);
                    var refused = await fx.Client.CallToolAsync("symbol_preview_rename",
                        new Dictionary<string, object?> { ["handle"] = visible, ["newName"] = "Changed" });
                    Assert.True(refused.IsError is true, InProcessMcpFixture.TextOf(refused));
                    Assert.Equal(PolicyErrorCodes.FSharpCrossProjectRenameUnsupported,
                        InProcessMcpFixture.Deserialize<PolicyErrorDto>(refused).Error);
                }

                var hidden = await ResolveHandleAsync(fx, "CsDep.Marker.Hidden", csId);
                var privatePreview = await fx.Client.CallToolAsync("symbol_preview_rename",
                    new Dictionary<string, object?> { ["handle"] = hidden, ["newName"] = "Secret" });
                Assert.True(privatePreview.IsError is not true, InProcessMcpFixture.TextOf(privatePreview));
                var lonely = await ResolveHandleAsync(fx, "Unused.Lonely", unusedId);
                var independentPreview = await fx.Client.CallToolAsync("symbol_preview_rename",
                    new Dictionary<string, object?> { ["handle"] = lonely, ["newName"] = "Alone" });
                Assert.True(independentPreview.IsError is not true, InProcessMcpFixture.TextOf(independentPreview));
                var fileLocal = await ResolveHandleAsync(fx, "CsDep.LocalOnly.Value", csId);
                var fileLocalPreview = await fx.Client.CallToolAsync("symbol_preview_rename",
                    new Dictionary<string, object?> { ["handle"] = fileLocal, ["newName"] = "Entry" });
                Assert.True(fileLocalPreview.IsError is not true, InProcessMcpFixture.TextOf(fileLocalPreview));
            }
            Assert.Equal(csBefore, await File.ReadAllBytesAsync(csPath));
            Assert.Equal(fsBefore, await File.ReadAllBytesAsync(fsPath));
            RunDotnetBuild(slnx);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task workspace_open_fsharp_cross_project_refuses_csharp_metadata_output_rename(bool copiedReference)
    {
        var root = CreateTempDir("cs-metadata-to-fs");
        CopyDirectory(Path.Combine(FixturesRoot, "FsharpProjectRef"), root);
        try
        {
            var csPath = Path.Combine(root, "CsDep", "Marker.cs");
            var fsPath = Path.Combine(root, "FsApp", "Use.fs");
            var csProject = Path.Combine(root, "CsDep", "CsDep.csproj");
            var fsProject = Path.Combine(root, "FsApp", "FsApp.fsproj");
            var csProjectText = await File.ReadAllTextAsync(csProject);
            await File.WriteAllTextAsync(csProject, csProjectText.Replace(
                "<TargetFramework>net8.0</TargetFramework>",
                "<TargetFramework>net8.0</TargetFramework><AssemblyName>ActualContract</AssemblyName>",
                StringComparison.Ordinal));
            var hintPath = copiedReference
                ? "../Copied/Unused.dll"
                : "../CsDep/bin/Release/net8.0/ActualContract.dll";
            await File.WriteAllTextAsync(fsProject, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <Compile Include="Use.fs" />
                    <Reference Include="ActualContract"><HintPath>REFERENCE_HINT</HintPath></Reference>
                  </ItemGroup>
                </Project>
                """.Replace("REFERENCE_HINT", hintPath, StringComparison.Ordinal));
            RunDotnetBuild(csProject);
            var releaseOutput = Path.Combine(root, "CsDep", "bin", "Release", "net8.0", "ActualContract.dll");
            if (copiedReference)
            {
                Directory.CreateDirectory(Path.Combine(root, "Copied"));
                File.Copy(releaseOutput, Path.Combine(root, "Copied", "Unused.dll"));
            }
            Directory.CreateDirectory(Path.Combine(root, "Unused"));
            await File.WriteAllTextAsync(Path.Combine(root, "Unused", "Unused.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>
                """);
            await File.WriteAllTextAsync(Path.Combine(root, "Unused", "Lonely.cs"), "namespace Unused; public class Lonely { }\n");
            var slnx = Path.Combine(root, "Mixed.slnx");
            await File.WriteAllTextAsync(slnx, """
                <Solution><Project Path="CsDep/CsDep.csproj" /><Project Path="FsApp/FsApp.fsproj" /><Project Path="Unused/Unused.csproj" /></Solution>
                """);
            RunDotnetBuild(slnx);
            RunDotnetBuild(csProject, "Debug");
            var debugOutput = Path.Combine(root, "CsDep", "bin", "Debug", "net8.0", "ActualContract.dll");
            File.SetLastWriteTimeUtc(releaseOutput, DateTime.UtcNow.AddMinutes(-2));
            File.SetLastWriteTimeUtc(debugOutput, DateTime.UtcNow.AddMinutes(-1));
            Assert.True(File.GetLastWriteTimeUtc(debugOutput) > File.GetLastWriteTimeUtc(releaseOutput));
            var csBefore = await File.ReadAllBytesAsync(csPath);
            var fsBefore = await File.ReadAllBytesAsync(fsPath);
            await using (var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), solutionLoader: null))
            {
                await WorkspaceReady.OpenUntilReadyAsync(fx, slnx, WorkspaceReady.MsBuildTimeout);
                var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
                var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list).Projects;
                var csId = Assert.Single(projects, project => project.Name == "CsDep").ProjectId;
                var marker = await ResolveHandleAsync(fx, "CsDep.Marker", csId);
                var preview = await fx.Client.CallToolAsync("symbol_preview_rename",
                    new Dictionary<string, object?> { ["handle"] = marker, ["newName"] = "RenamedMarker" });
                Assert.True(preview.IsError is true, InProcessMcpFixture.TextOf(preview));
                var error = InProcessMcpFixture.Deserialize<PolicyErrorDto>(preview);
                Assert.Equal(PolicyErrorCodes.FSharpCrossProjectRenameUnsupported, error.Error);
                Assert.Contains("FsApp", error.Message, StringComparison.Ordinal);
                var unusedId = Assert.Single(projects, project => project.Name == "Unused").ProjectId;
                var lonely = await ResolveHandleAsync(fx, "Unused.Lonely", unusedId);
                var unrelated = await fx.Client.CallToolAsync("symbol_preview_rename",
                    new Dictionary<string, object?> { ["handle"] = lonely, ["newName"] = "Alone" });
                Assert.True(unrelated.IsError is not true, InProcessMcpFixture.TextOf(unrelated));
            }
            Assert.Equal(csBefore, await File.ReadAllBytesAsync(csPath));
            Assert.Equal(fsBefore, await File.ReadAllBytesAsync(fsPath));
            RunDotnetBuild(slnx);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task workspace_open_fsharp_cross_project_refuses_csharp_only_for_nested_output_owner(bool sameIdentity)
    {
        var root = CreateTempDir("nested-metadata-owner");
        try
        {
            var parentDir = Path.Combine(root, "Parent");
            var nestedDir = Path.Combine(parentDir, "bin", "Nested");
            var fsDir = Path.Combine(root, "FsApp");
            Directory.CreateDirectory(nestedDir);
            Directory.CreateDirectory(fsDir);
            var parentSource = Path.Combine(parentDir, "Parent.cs");
            var nestedSource = Path.Combine(nestedDir, "Nested.cs");
            var fsSource = Path.Combine(fsDir, "Use.fs");
            const string project = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net8.0</TargetFramework><AssemblyName>SharedContract</AssemblyName></PropertyGroup>
                </Project>
                """;
            await File.WriteAllTextAsync(Path.Combine(parentDir, "Parent.csproj"), project);
            await File.WriteAllTextAsync(parentSource, "namespace Parent; public class Target { }\n");
            var nestedProject = Path.Combine(nestedDir, "Nested.csproj");
            await File.WriteAllTextAsync(nestedProject, sameIdentity ? project : project.Replace(
                "<AssemblyName>SharedContract</AssemblyName>",
                "<AssemblyName>SharedContract</AssemblyName><AssemblyVersion>2.0.0.0</AssemblyVersion>",
                StringComparison.Ordinal));
            await File.WriteAllTextAsync(nestedSource, "namespace Nested; public static class Marker { public static int Value => 1; }\n");
            await File.WriteAllTextAsync(Path.Combine(fsDir, "FsApp.fsproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <Compile Include="Use.fs" />
                    <Reference Include="SharedContract"><HintPath>../Parent/bin/Nested/bin/Release/net8.0/SharedContract.dll</HintPath></Reference>
                  </ItemGroup>
                </Project>
                """);
            await File.WriteAllTextAsync(fsSource, "module FsApp.Use\nlet value = Nested.Marker.Value\n");
            RunDotnetBuild(nestedProject);
            var slnx = Path.Combine(root, "Mixed.slnx");
            await File.WriteAllTextAsync(slnx, """
                <Solution>
                  <Project Path="Parent/Parent.csproj" />
                  <Project Path="Parent/bin/Nested/Nested.csproj" />
                  <Project Path="FsApp/FsApp.fsproj" />
                </Solution>
                """);
            RunDotnetBuild(slnx);
            var parentBefore = await File.ReadAllBytesAsync(parentSource);
            var nestedBefore = await File.ReadAllBytesAsync(nestedSource);
            var fsBefore = await File.ReadAllBytesAsync(fsSource);
            await using (var fx = new InProcessMcpFixture(TrustedRoots.Create([root]), solutionLoader: null))
            {
                await WorkspaceReady.OpenUntilReadyAsync(fx, slnx, WorkspaceReady.MsBuildTimeout);
                var list = await fx.Client.CallToolAsync("workspace_list_projects", new Dictionary<string, object?>());
                var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list).Projects;
                var parentId = Assert.Single(projects, project => project.Name == "Parent").ProjectId;
                var nestedId = Assert.Single(projects, project => project.Name == "Nested").ProjectId;
                var parent = await ResolveHandleAsync(fx, "Parent.Target", parentId);
                var allowed = await fx.Client.CallToolAsync("symbol_preview_rename",
                    new Dictionary<string, object?> { ["handle"] = parent, ["newName"] = "RenamedTarget" });
                if (sameIdentity)
                {
                    Assert.True(allowed.IsError is true, InProcessMcpFixture.TextOf(allowed));
                    Assert.Equal(PolicyErrorCodes.FSharpCrossProjectRenameUnsupported,
                        InProcessMcpFixture.Deserialize<PolicyErrorDto>(allowed).Error);
                }
                else
                {
                    Assert.True(allowed.IsError is not true, InProcessMcpFixture.TextOf(allowed));
                }
                var nested = await ResolveHandleAsync(fx, "Nested.Marker", nestedId);
                var refused = await fx.Client.CallToolAsync("symbol_preview_rename",
                    new Dictionary<string, object?> { ["handle"] = nested, ["newName"] = "RenamedMarker" });
                Assert.True(refused.IsError is true, InProcessMcpFixture.TextOf(refused));
                Assert.Equal(PolicyErrorCodes.FSharpCrossProjectRenameUnsupported,
                    InProcessMcpFixture.Deserialize<PolicyErrorDto>(refused).Error);
            }
            Assert.Equal(parentBefore, await File.ReadAllBytesAsync(parentSource));
            Assert.Equal(nestedBefore, await File.ReadAllBytesAsync(nestedSource));
            Assert.Equal(fsBefore, await File.ReadAllBytesAsync(fsSource));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task workspace_open_fsharp_cross_project_rename_edits_fsharp_dependents_but_refuses_csharp()
    {
        var source = Path.Combine(FixturesRoot, "FsharpCrossProject");
        Assert.True(Directory.Exists(source), $"Missing fixture: {source}");
        var root = CreateTempDir("fs-cross");
        CopyDirectory(source, root);
        var slnx = Path.Combine(root, "FsharpCrossProject.slnx");
        try
        {
            RunDotnetBuild(slnx);
            await using var fx = new InProcessMcpFixture(
                TrustedRoots.Create([root]),
                solutionLoader: null);

            var open = await fx.Client.CallToolAsync(
                "workspace_open",
                new Dictionary<string, object?> { ["path"] = slnx });
            Assert.True(open.IsError is not true, InProcessMcpFixture.TextOf(open));
            await WorkspaceReady.WaitUntilReadyAsync(fx, WorkspaceReady.MsBuildTimeout);

            var list = await fx.Client.CallToolAsync(
                "workspace_list_projects",
                new Dictionary<string, object?>());
            Assert.True(list.IsError is not true, InProcessMcpFixture.TextOf(list));
            var projects = InProcessMcpFixture.Deserialize<WorkspaceListProjectsResultDto>(list);
            var libId = Assert.Single(projects.Projects, p =>
                p.Name.Contains("FsLib", StringComparison.OrdinalIgnoreCase)).ProjectId;
            var appId = Assert.Single(projects.Projects, p =>
                p.Name.Contains("FsApp", StringComparison.OrdinalIgnoreCase)).ProjectId;
            var onlyCsId = Assert.Single(projects.Projects, p =>
                p.Name.Contains("FsOnlyCs", StringComparison.OrdinalIgnoreCase)).ProjectId;

            // FsLib's dependents are all F# (FsApp, and FsTop transitively): the
            // preview collects edits across the whole chain, including qualified uses.
            var functionHandle = await ResolveHandleAsync(fx, "FsLib.Core.doubleThenBump", libId);
            var preview = await fx.Client.CallToolAsync(
                "symbol_preview_rename",
                new Dictionary<string, object?>
                {
                    ["handle"] = functionHandle,
                    ["newName"] = "bumpedTwice"
                });
            Assert.True(preview.IsError is not true, InProcessMcpFixture.TextOf(preview));
            var previewBody = InProcessMcpFixture.Deserialize<SymbolPreviewRenameResultDto>(preview);
            Assert.Contains(previewBody.Documents, d =>
                d.Path.EndsWith("Library.fs", StringComparison.OrdinalIgnoreCase) &&
                d.NewText.Contains("bumpedTwice", StringComparison.Ordinal));
            Assert.Contains(previewBody.Documents, d =>
                d.Path.EndsWith("Use.fs", StringComparison.OrdinalIgnoreCase) &&
                d.NewText.Contains("FsLib.Core.bumpedTwice", StringComparison.Ordinal));
            Assert.Contains(previewBody.Documents, d =>
                d.Path.EndsWith("Top.fs", StringComparison.OrdinalIgnoreCase) &&
                d.NewText.Contains("bumpedTwice", StringComparison.Ordinal));

            var apply = await fx.Client.CallToolAsync(
                "symbol_apply_rename",
                new Dictionary<string, object?> { ["previewId"] = previewBody.PreviewId });
            Assert.True(apply.IsError is not true, InProcessMcpFixture.TextOf(apply));
            RunDotnetBuild(slnx);

            var renamed = await fx.Client.CallToolAsync(
                "symbol_resolve",
                new Dictionary<string, object?>
                {
                    ["name"] = "FsLib.Core.bumpedTwice",
                    ["projectId"] = libId
                });
            Assert.True(renamed.IsError is not true, InProcessMcpFixture.TextOf(renamed));

            var onlyCsHandle = await ResolveHandleAsync(fx, "FsOnlyCs.Scaling.scale", onlyCsId);
            var onlyCsPreview = await fx.Client.CallToolAsync(
                "symbol_preview_rename",
                new Dictionary<string, object?>
                {
                    ["handle"] = onlyCsHandle,
                    ["newName"] = "renamedThing"
                });
            Assert.True(onlyCsPreview.IsError is true, InProcessMcpFixture.TextOf(onlyCsPreview));
            var onlyCsError = InProcessMcpFixture.Deserialize<PolicyErrorDto>(onlyCsPreview);
            Assert.Equal(PolicyErrorCodes.FSharpCrossProjectRenameUnsupported, onlyCsError.Error);
            Assert.Contains("CsConsumer", onlyCsError.Message, StringComparison.Ordinal);

            var privateHandle = await ResolveHandleAsync(fx, "FsLib.Core.bump", libId);
            var privatePreview = await fx.Client.CallToolAsync(
                "symbol_preview_rename",
                new Dictionary<string, object?>
                {
                    ["handle"] = privateHandle,
                    ["newName"] = "nudge"
                });
            Assert.True(privatePreview.IsError is not true, InProcessMcpFixture.TextOf(privatePreview));

            var appHandle = await ResolveHandleAsync(fx, "FsApp.Use.own", appId);
            var appPreview = await fx.Client.CallToolAsync(
                "symbol_preview_rename",
                new Dictionary<string, object?>
                {
                    ["handle"] = appHandle,
                    ["newName"] = "mine"
                });
            Assert.True(appPreview.IsError is not true, InProcessMcpFixture.TextOf(appPreview));
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static async Task<string> ResolveHandleAsync(InProcessMcpFixture fx, string name, string projectId)
    {
        var resolved = await fx.Client.CallToolAsync(
            "symbol_resolve",
            new Dictionary<string, object?>
            {
                ["name"] = name,
                ["projectId"] = projectId
            });
        Assert.True(resolved.IsError is not true, InProcessMcpFixture.TextOf(resolved));
        return InProcessMcpFixture.Deserialize<SymbolResolveResultDto>(resolved).Handle;
    }

    private static void CopyFixtureDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)));
        }

        foreach (var dir in Directory.GetDirectories(source))
        {
            var name = Path.GetFileName(dir);
            if (name is not ("bin" or "obj"))
            {
                CopyFixtureDirectory(dir, Path.Combine(dest, name));
            }
        }
    }

    private static void CopyDirectory(string source, string dest)
    {
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(dir.Replace(source, dest, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = file.Replace(source, dest, StringComparison.OrdinalIgnoreCase);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static void RunDotnetBuild(string project, string configuration = "Release")
    {
        var start = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"build \"{project}\" -c {configuration} --nologo --disable-build-servers -m:1",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var process = System.Diagnostics.Process.Start(start);
        Assert.NotNull(process);
        var stdout = process!.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, stdout + stderr);
    }

    private static async Task<WorkspaceStatusDto> WaitUntilFailedAsync(
        InProcessMcpFixture fx,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        WorkspaceStatusDto? last = null;
        while (DateTime.UtcNow < deadline)
        {
            var poll = await fx.Client.CallToolAsync("workspace_status", new Dictionary<string, object?>());
            Assert.True(poll.IsError is not true, InProcessMcpFixture.TextOf(poll));
            last = InProcessMcpFixture.Deserialize<WorkspaceStatusDto>(poll);
            if (last.Phase == "failed")
            {
                return last;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"workspace did not fail: phase={last?.Phase} error={last?.Error} code={last?.ErrorCode}");
    }

    private static string CreateTempDir(string label)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dotnet-mcp-{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        // macOS keeps /var as a symlink to /private/var: dotnet restore treats the
        // two spellings as distinct projects and fails on duplicate nuget.g.props.
        return PathCanonical.Of(path);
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
