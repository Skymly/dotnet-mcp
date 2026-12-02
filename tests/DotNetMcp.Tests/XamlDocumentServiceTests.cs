using DotNetMcp.Core;
using DotNetMcp.Xaml;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Tests;

public class XamlDocumentServiceTests
{
    private const string AxamlPath = @"C:\fake-xaml-unit\MainWindow.axaml";
    private const string MauiPath = @"C:\fake-xaml-unit\MainPage.xaml";
    private const string WpfPath = @"C:\fake-xaml-unit\MainWindow.xaml";

    private static XamlDocumentService Service()
    {
        var roslyn = new RoslynLanguageAdapter(new GeneratorQueryService());
        return new XamlDocumentService(new LanguageAdapters([roslyn]), roslyn);
    }

    [Fact]
    public async Task diagnostics_reports_capacity_error_instead_of_issuing_unusable_cursor()
    {
        const string axaml = """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    x:Class="SampleApp.MainWindow">
                <UnknownControl />
            </Window>
            """;
        using var workspace = AvaloniaWorkspace(axaml);
        var project = workspace.CurrentSolution.Projects.Single();
        var source = $$"""
            [assembly: XmlnsDefinition("urn:{{new string('a', 5000)}}", "SampleApp")]
            [System.AttributeUsage(System.AttributeTargets.Assembly, AllowMultiple = true)]
            public sealed class XmlnsDefinitionAttribute : System.Attribute
            {
                public XmlnsDefinitionAttribute(string xml, string clr) { }
            }
            """;
        var solution = workspace.CurrentSolution.AddDocument(DocumentId.CreateNewId(project.Id),
            "Mappings.cs", SourceText.From(source), filePath: @"C:\fake-xaml-unit\Mappings.cs");
        Assert.True(workspace.TryApplyChanges(solution));
        using var session = new FakeSession(workspace);
        var roslyn = new RoslynLanguageAdapter(new GeneratorQueryService());
        var codec = new ScanCursorCodec(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), maxBytes: 9000);
        var service = new XamlDocumentService(new LanguageAdapters([roslyn]), roslyn, null, codec);
        var (first, firstXamlError, firstSymbolError) = await service.GetDiagnosticsAsync(
            session, AxamlPath, limit: 1, softBudget: TimeSpan.Zero);
        Assert.Null(firstXamlError);
        Assert.Null(firstSymbolError);
        Assert.NotNull(first!.NextCursor);
        var (success, xamlError, symbolError) = await service.GetDiagnosticsAsync(
            session, AxamlPath, limit: 1, cursor: first.NextCursor, softBudget: TimeSpan.Zero);
        Assert.Null(success);
        Assert.Null(xamlError);
        var capacity = Assert.IsType<SoftBudgetExceededError>(symbolError);
        Assert.Equal(SymbolQueryErrorCodes.SoftBudgetExceeded, capacity.Code);
        Assert.Contains("capacity", capacity.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("split", capacity.SuggestedAction, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("xaml_resolve_binding", capacity.SuggestedAction, StringComparison.Ordinal);
        Assert.DoesNotContain("retry", capacity.SuggestedAction, StringComparison.OrdinalIgnoreCase);

        var (complete, completeXamlError, completeSymbolError) = await service.GetDiagnosticsAsync(
            session, AxamlPath, limit: 100, softBudget: TimeSpan.FromSeconds(30));
        Assert.Null(completeXamlError);
        Assert.Null(completeSymbolError);
        Assert.False(complete!.Truncated);
        Assert.Null(complete.NextCursor);
        Assert.Equal("XAML0001", Assert.Single(complete.Items).Id);
    }

    [Fact]
    public async Task diagnostics_large_namespace_state_is_compact_and_replayable()
    {
        const string axaml = """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    x:Class="SampleApp.MainWindow">
                <UnknownControl />
            </Window>
            """;
        using var workspace = AvaloniaWorkspace(axaml);
        var project = workspace.CurrentSolution.Projects.Single();
        var attributes = string.Join("\n", Enumerable.Range(0, 120)
            .Select(i => $"[assembly: XmlnsDefinition(\"urn:test:{i:D3}\", \"Test.Namespace{i:D3}\")]"));
        var source = attributes + """

            [System.AttributeUsage(System.AttributeTargets.Assembly, AllowMultiple = true)]
            public sealed class XmlnsDefinitionAttribute : System.Attribute
            {
                public XmlnsDefinitionAttribute(string xml, string clr) { }
            }
            """;
        var solution = workspace.CurrentSolution.AddDocument(DocumentId.CreateNewId(project.Id),
            "Mappings.cs", SourceText.From(source), filePath: @"C:\fake-xaml-unit\Mappings.cs");
        Assert.True(workspace.TryApplyChanges(solution));
        using var session = new FakeSession(workspace);
        var service = Service();
        var (first, firstXamlError, firstSymbolError) = await service.GetDiagnosticsAsync(
            session, AxamlPath, limit: 1, softBudget: TimeSpan.Zero);
        Assert.Null(firstXamlError);
        Assert.Null(firstSymbolError);
        var (prepared, preparedXamlError, preparedSymbolError) = await service.GetDiagnosticsAsync(
            session, AxamlPath, limit: 1, cursor: first!.NextCursor, softBudget: TimeSpan.Zero);
        Assert.Null(preparedXamlError);
        Assert.Null(preparedSymbolError);
        var cursor = Assert.IsType<string>(prepared!.NextCursor);
        Assert.True(cursor.Length < 1000);
        Assert.True(ScanPageCursor.TryDecode(cursor, out _, out _, out _, out _, out _, out _, out _,
            out var state, out _));
        Assert.True(state!.Length > 4096);
        var (a, ax, asym) = await service.GetDiagnosticsAsync(
            session, AxamlPath, limit: 1, cursor: cursor, softBudget: TimeSpan.Zero);
        var (b, bx, bsym) = await service.GetDiagnosticsAsync(
            session, AxamlPath, limit: 1, cursor: cursor, softBudget: TimeSpan.Zero);
        Assert.Null(ax);
        Assert.Null(asym);
        Assert.Null(bx);
        Assert.Null(bsym);
        Assert.Equal(a!.Items, b!.Items);
        Assert.True(a.Truncated);
        var all = new List<DiagnosticItem>();
        cursor = a.NextCursor!;
        for (var i = 0; i < 10; i++)
        {
            var (page, xamlError, symbolError) = await service.GetDiagnosticsAsync(
                session, AxamlPath, limit: 1, cursor: cursor, softBudget: TimeSpan.Zero);
            Assert.Null(xamlError);
            Assert.Null(symbolError);
            all.AddRange(page!.Items);
            cursor = page.NextCursor!;
            if (!page.Truncated) break;
            Assert.NotNull(cursor);
        }
        Assert.Null(cursor);
        var diagnostic = Assert.Single(all);
        Assert.Equal("XAML0001", diagnostic.Id);
        Assert.Contains("UnknownControl", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task resolve_class_avalonia_succeeds()
    {
        using var workspace = AvaloniaWorkspace(AvaloniaWindow("SampleApp.MainWindow"));
        using var session = new FakeSession(workspace);
        var (success, xamlError, symbolError) = await Service().ResolveClassAsync(session, AxamlPath);

        Assert.Null(xamlError);
        Assert.Null(symbolError);
        Assert.NotNull(success);
        Assert.True(SymbolHandle.TryParse(success!.Handle, out var parsed, out _));
        Assert.Equal("csharp", parsed!.Language);
        Assert.Equal("MainWindow", success.Summary.DisplayName);
    }

    [Fact]
    public async Task resolve_class_missing_xclass()
    {
        using var workspace = AvaloniaWorkspace("""
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    Title="Sample" />
            """);
        using var session = new FakeSession(workspace);
        var (_, xamlError, _) = await Service().ResolveClassAsync(session, AxamlPath);
        Assert.IsType<MissingXamlClassError>(xamlError);
    }

    [Fact]
    public async Task resolve_class_empty_path_is_not_found()
    {
        using var workspace = AvaloniaWorkspace(AvaloniaWindow("SampleApp.MainWindow"));
        using var session = new FakeSession(workspace);
        var (_, xamlError, _) = await Service().ResolveClassAsync(session, "  ");
        Assert.IsType<XamlDocumentNotFoundError>(xamlError);
    }

    [Fact]
    public async Task resolve_class_unknown_path_is_not_found()
    {
        using var workspace = AvaloniaWorkspace(AvaloniaWindow("SampleApp.MainWindow"));
        using var session = new FakeSession(workspace);
        var (_, xamlError, _) = await Service().ResolveClassAsync(session, @"C:\fake-xaml-unit\Missing.axaml");
        Assert.IsType<XamlDocumentNotFoundError>(xamlError);
    }

    [Fact]
    public async Task resolve_class_wpf_xaml_is_unsupported()
    {
        using var workspace = WorkspaceWithXaml(WpfPath, """
            <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    x:Class="SampleApp.MainWindow" />
            """);
        using var session = new FakeSession(workspace);
        var (_, xamlError, _) = await Service().ResolveClassAsync(session, WpfPath);
        Assert.IsType<UnsupportedXamlDocumentError>(xamlError);
    }

    [Fact]
    public async Task resolve_class_maui_succeeds()
    {
        using var workspace = MauiWorkspace();
        using var session = new FakeSession(workspace);
        var (success, xamlError, symbolError) = await Service().ResolveClassAsync(session, MauiPath);
        Assert.Null(xamlError);
        Assert.Null(symbolError);
        Assert.NotNull(success);
        Assert.Equal("MainPage", success!.Summary.DisplayName);
    }

    [Fact]
    public async Task resolve_name_succeeds()
    {
        using var workspace = AvaloniaWorkspace(AvaloniaWindowWithName());
        using var session = new FakeSession(workspace);
        var (success, xamlError, symbolError) = await Service().ResolveNameAsync(session, AxamlPath, "TitleText");
        Assert.Null(xamlError);
        Assert.Null(symbolError);
        Assert.NotNull(success);
        Assert.Equal("TitleText", success!.Summary.DisplayName);
    }

    [Fact]
    public async Task resolve_name_missing_is_missing_name()
    {
        using var workspace = AvaloniaWorkspace(AvaloniaWindowWithName());
        using var session = new FakeSession(workspace);
        var (_, xamlError, _) = await Service().ResolveNameAsync(session, AxamlPath, "NoSuchName");
        Assert.IsType<MissingXamlNameError>(xamlError);
    }

    [Fact]
    public async Task resolve_name_without_field_is_generator_not_run()
    {
        using var workspace = AvaloniaWorkspace(AvaloniaWindowWithName(), includeNameField: false);
        using var session = new FakeSession(workspace);
        var (_, xamlError, _) = await Service().ResolveNameAsync(session, AxamlPath, "TitleText");
        Assert.IsType<NameGeneratorNotRunError>(xamlError);
    }

    [Fact]
    public async Task resolve_binding_walks_path()
    {
        using var workspace = AvaloniaWorkspace(AvaloniaWindowWithBinding());
        using var session = new FakeSession(workspace);
        var (segments, xamlError, symbolError) = await Service().ResolveBindingAsync(session, AxamlPath, "Home.City");
        Assert.Null(xamlError);
        Assert.Null(symbolError);
        Assert.NotNull(segments);
        Assert.Equal(2, segments!.Count);
        Assert.Equal("Home", segments[0].Name);
        Assert.Equal("City", segments[1].Name);
        Assert.True(SymbolHandle.TryParse(segments[0].Handle, out _, out _));
    }

    [Fact]
    public async Task resolve_binding_deeper_path_does_not_refetch_compilation_per_segment()
    {
        using var workspace = AvaloniaWorkspace(AvaloniaWindowWithBinding());
        var service = Service();

        using var one = new FakeSession(workspace);
        var (oneSegments, oneXaml, oneSymbol) = await service.ResolveBindingAsync(one, AxamlPath, "Home");
        Assert.Null(oneXaml);
        Assert.Null(oneSymbol);
        var home = Assert.Single(oneSegments!);
        Assert.Equal("Home", home.Summary.DisplayName);

        using var two = new FakeSession(workspace);
        var (twoSegments, twoXaml, twoSymbol) = await service.ResolveBindingAsync(two, AxamlPath, "Home.City");
        Assert.Null(twoXaml);
        Assert.Null(twoSymbol);
        Assert.Equal(2, twoSegments!.Count);
        Assert.Equal("City", twoSegments[1].Summary.DisplayName);

        Assert.Equal(one.CompilationFetches, two.CompilationFetches);
    }

    [Fact]
    public async Task constructor_comment_does_not_hijack_binding_type()
    {
        const string axaml = """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    x:Class="SampleApp.MainWindow">
                <TextBlock Text="{Binding OldName}" />
            </Window>
            """;
        const string source = """
            namespace SampleApp;

            public class OldVm
            {
                public string OldName { get; set; } = "";
            }

            public class NewVm
            {
                public string NewName { get; set; } = "";
            }

            public class MainWindow
            {
                public MainWindow()
                {
                    // DataContext = new OldVm();
                    DataContext = new NewVm();
                }

                public object DataContext { get; set; } = new();
            }
            """;
        using var workspace = AvaloniaWorkspace(axaml, source);
        using var session = new FakeSession(workspace);
        var (oldSegments, oldXaml, oldSymbol) = await Service().ResolveBindingAsync(session, AxamlPath, "OldName");
        Assert.Null(oldSymbol);
        Assert.Null(oldSegments);
        Assert.IsType<MissingDataTypeError>(oldXaml);

        var (newSegments, newXaml, newSymbol) = await Service().ResolveBindingAsync(session, AxamlPath, "NewName");
        Assert.Null(newSymbol);
        Assert.Null(newSegments);
        Assert.IsType<MissingDataTypeError>(newXaml);
    }

    [Fact]
    public async Task resolve_binding_missing_datatype()
    {
        using var workspace = AvaloniaWorkspace(AvaloniaWindow("SampleApp.MainWindow"));
        using var session = new FakeSession(workspace);
        var (_, xamlError, _) = await Service().ResolveBindingAsync(session, AxamlPath, "Home.City");
        Assert.IsType<MissingDataTypeError>(xamlError);
    }

    [Fact]
    public async Task resolve_binding_unknown_property()
    {
        using var workspace = AvaloniaWorkspace(AvaloniaWindowWithBinding());
        using var session = new FakeSession(workspace);
        var (_, xamlError, _) = await Service().ResolveBindingAsync(session, AxamlPath, "Nope");
        Assert.IsType<BindingPropertyNotFoundError>(xamlError);
    }

    [Fact]
    public async Task resolve_binding_method_is_type_mismatch()
    {
        using var workspace = AvaloniaWorkspace(AvaloniaWindowWithBinding());
        using var session = new FakeSession(workspace);
        var (_, xamlError, _) = await Service().ResolveBindingAsync(session, AxamlPath, "Save");
        Assert.IsType<BindingTypeMismatchError>(xamlError);
    }

    [Fact]
    public async Task list_xmlns_returns_mappings()
    {
        using var workspace = AvaloniaWorkspace(AvaloniaWindowWithBinding());
        using var session = new FakeSession(workspace);
        var (items, error) = await Service().ListXmlnsAsync(session, AxamlPath);
        Assert.Null(error);
        Assert.NotNull(items);
        Assert.Contains(items!, i => i.Source == XamlXmlnsSource.Using);
        Assert.Contains(items, i => i.Prefix == "x");
    }

    [Fact]
    public async Task list_xmlns_unknown_prefix()
    {
        using var workspace = AvaloniaWorkspace(AvaloniaWindowWithBinding());
        using var session = new FakeSession(workspace);
        var (_, error) = await Service().ListXmlnsAsync(session, AxamlPath, prefix: "nope");
        Assert.IsType<UnknownXmlnsPrefixError>(error);
    }

    [Fact]
    public async Task resolve_class_malformed_xml_is_parse_error()
    {
        using var workspace = AvaloniaWorkspace("<Window xmlns=broken");
        using var session = new FakeSession(workspace);
        var (_, xamlError, symbolError) = await Service().ResolveClassAsync(session, AxamlPath);
        Assert.Null(symbolError);
        Assert.IsType<XamlParseError>(xamlError);
    }

    [Fact]
    public async Task get_diagnostics_sibling_data_type_does_not_leak()
    {
        const string axaml = """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="using:SampleApp"
                    x:Class="SampleApp.MainWindow">
                <StackPanel x:DataType="local:Customer">
                    <TextBlock Text="{Binding Name}" />
                </StackPanel>
                <StackPanel x:DataType="local:Address">
                    <TextBlock Text="{Binding City}" />
                </StackPanel>
            </Window>
            """;
        using var workspace = AvaloniaWorkspace(axaml);
        using var session = new FakeSession(workspace);
        var (page, xamlError, symbolError) = await Service().GetDiagnosticsAsync(session, AxamlPath);
        Assert.Null(xamlError);
        Assert.Null(symbolError);
        Assert.NotNull(page);
        Assert.DoesNotContain(page!.Items, i => i.Id == "XAML0003");
    }

    [Fact]
    public async Task get_diagnostics_budget_hit_before_scan_completes_is_truncated_not_complete()
    {
        const string axaml = """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="using:SampleApp"
                    x:Class="SampleApp.MainWindow">
                <local:MissingA />
                <local:MissingB />
            </Window>
            """;
        using var workspace = AvaloniaWorkspace(axaml);
        using var session = new FakeSession(workspace);
        var service = Service();

        var (full, fullXamlError, fullSymbolError) = await service.GetDiagnosticsAsync(
            session, AxamlPath, softBudget: TimeSpan.FromSeconds(30));
        Assert.Null(fullXamlError);
        Assert.Null(fullSymbolError);
        Assert.NotNull(full);
        Assert.True(full!.Items.Count >= 2, full.Message);

        var (page, xamlError, symbolError) = await service.GetDiagnosticsAsync(
            session, AxamlPath, softBudget: TimeSpan.FromTicks(1));
        Assert.Null(xamlError);
        Assert.Null(symbolError);
        Assert.NotNull(page);
        Assert.True(page!.Truncated, page.Message);
        Assert.False(string.IsNullOrWhiteSpace(page.NextCursor));
        Assert.DoesNotContain("complete", page.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("No semantic", page.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Soft budget", page.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(page.Items.Count < full.Items.Count);
    }

    [Fact]
    public async Task diagnostics_two_bindings_collect_xmlns_definitions_once()
    {
        const string axaml = """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="using:SampleApp"
                    x:Class="SampleApp.MainWindow"
                    x:DataType="local:Customer">
                <TextBlock Text="{Binding Home.City}" Tag="{Binding Name}" />
            </Window>
            """;
        using var workspace = AvaloniaWorkspace(axaml);
        using var session = new FakeSession(workspace);
        var service = Service();

        var (page, xamlError, symbolError) = await service.GetDiagnosticsAsync(
            session, AxamlPath, softBudget: TimeSpan.FromSeconds(30));

        Assert.Null(xamlError);
        Assert.Null(symbolError);
        Assert.NotNull(page);
        Assert.Equal(1, service.XmlnsDefinitionCollections);
    }

    [Fact]
    public async Task diagnostics_zero_budget_preserves_multiple_errors_from_one_element_without_recollecting_xmlns()
    {
        const string axaml = """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="using:SampleApp"
                    x:Class="SampleApp.MainWindow"
                    x:DataType="local:Customer">
                <TextBlock Text="{Binding MissingFirst}" Tag="{Binding MissingSecond}" />
            </Window>
            """;
        using var workspace = AvaloniaWorkspace(axaml);
        using var session = new FakeSession(workspace);
        var baselineService = Service();
        var (baseline, baselineXamlError, baselineSymbolError) = await baselineService.GetDiagnosticsAsync(
            session, AxamlPath, limit: 100, softBudget: TimeSpan.FromSeconds(30));
        Assert.Null(baselineXamlError);
        Assert.Null(baselineSymbolError);
        Assert.Equal(3, baseline!.Items.Count);
        Assert.Contains(baseline.Items, d => d.Id == "XAML0001" && d.Message.Contains("TextBlock"));
        Assert.Contains(baseline.Items, d => d.Id == "XAML0003" && d.Message.Contains("MissingFirst"));
        Assert.Contains(baseline.Items, d => d.Id == "XAML0003" && d.Message.Contains("MissingSecond"));

        var service = Service();
        var all = new List<DiagnosticItem>();
        var positions = new HashSet<(int Stage, int Unit, int Offset)>();
        string? cursor = null;
        int? expectedFetches = null;
        var sawPending = false;
        for (var i = 0; i < 30; i++)
        {
            var (page, xamlError, symbolError) = await service.GetDiagnosticsAsync(
                session, AxamlPath, limit: 1, cursor: cursor, softBudget: TimeSpan.Zero);
            Assert.Null(xamlError);
            Assert.Null(symbolError);
            if (expectedFetches is not null)
            {
                Assert.Equal(expectedFetches.Value, session.CompilationFetches);
                expectedFetches = null;
            }
            all.AddRange(page!.Items);
            cursor = page.NextCursor;
            if (!page.Truncated) break;
            Assert.NotNull(cursor);
            Assert.True(ScanPageCursor.TryDecode(cursor, out _, out _, out _, out var stage, out var unit,
                out var offset, out _, out _, out _));
            Assert.True(positions.Add((stage, unit, offset)));
            if (stage == 3 && offset > 0)
            {
                sawPending = true;
                expectedFetches = session.CompilationFetches;
            }
        }
        Assert.Null(cursor);
        Assert.Equal(baseline.Items, all);
        Assert.Equal(1, service.XmlnsDefinitionCollections);
        Assert.True(sawPending);
    }

    [Fact]
    public async Task diagnostics_do_not_start_another_xmlns_collection_after_the_budget_expires()
    {
        const string axaml = """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="using:SampleApp"
                    x:Class="SampleApp.MainWindow"
                    x:DataType="local:Customer">
                <TextBlock Text="{Binding Home.City}" Tag="{Binding Name}" />
            </Window>
            """;
        using var workspace = AvaloniaWorkspace(axaml);
        var extra = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
            extra,
            VersionStamp.Create(),
            "Extra",
            "Extra",
            LanguageNames.CSharp,
            filePath: @"C:\fake-xaml-unit\Extra.csproj"));
        Assert.True(workspace.TryApplyChanges(solution));
        using var session = new FakeSession(workspace) { CompilationDelay = TimeSpan.FromMilliseconds(40) };
        var service = Service();

        var (page, xamlError, symbolError) = await service.GetDiagnosticsAsync(
            session, AxamlPath, softBudget: TimeSpan.FromMilliseconds(10));

        Assert.Null(xamlError);
        Assert.Null(symbolError);
        Assert.NotNull(page);
        Assert.True(page!.Truncated, page.Message);
        Assert.InRange(service.XmlnsDefinitionCollections, 0, 1);
        Assert.True(session.CompilationFetches < 4, "fetches=" + session.CompilationFetches);
    }

    [Fact]
    public void xmlns_collection_does_not_start_when_the_soft_budget_is_already_spent()
    {
        Assert.False(XamlDocumentService.ShouldStartXmlnsCollection(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)));
        Assert.False(XamlDocumentService.ShouldStartXmlnsCollection(TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(1)));
        Assert.True(XamlDocumentService.ShouldStartXmlnsCollection(TimeSpan.FromSeconds(5), TimeSpan.Zero));
        Assert.False(XamlDocumentService.ShouldStartXmlnsCollection(TimeSpan.Zero, TimeSpan.FromSeconds(1)));
        Assert.False(XamlDocumentService.ShouldStartXmlnsCollection(TimeSpan.Zero, TimeSpan.Zero));
    }

    [Fact]
    public async Task unresolved_x_datatype_is_reported_instead_of_an_empty_page()
    {
        const string axaml = """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:local="using:SampleApp"
                    x:Class="SampleApp.MainWindow"
                    x:DataType="local:NoSuchViewModel">
                <TextBlock Text="{Binding Anything}" />
            </Window>
            """;
        using var workspace = AvaloniaWorkspace(axaml);
        using var session = new FakeSession(workspace);
        var (page, xamlError, symbolError) = await Service().GetDiagnosticsAsync(session, AxamlPath);
        Assert.Null(xamlError);
        Assert.Null(symbolError);
        Assert.NotNull(page);
        Assert.Contains(page!.Items, i =>
            i.Id == "XAML0005" &&
            i.Message.Contains("NoSuchViewModel", StringComparison.Ordinal));
    }

    [Fact]
    public async Task get_diagnostics_returns_a_page()
    {
        using var workspace = AvaloniaWorkspace(AvaloniaWindowWithBinding());
        using var session = new FakeSession(workspace);
        var (page, xamlError, symbolError) = await Service().GetDiagnosticsAsync(session, AxamlPath);
        Assert.Null(xamlError);
        Assert.Null(symbolError);
        Assert.NotNull(page);
        Assert.False(page!.Truncated);
        Assert.Null(page.NextCursor);
        Assert.DoesNotContain(page.Items, i =>
            i.Message.Contains("Home.City", StringComparison.Ordinal) ||
            i.Message.Contains("Customer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task resolvable_root_window_unknown_property_is_xaml0002()
    {
        const string axaml = """
            <Window xmlns="clr-namespace:SampleControls"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    x:Class="SampleApp.MainWindow"
                    Title="ok"
                    NotAPropRoot="1">
                <TextBlock Text="hi" />
            </Window>
            """;
        using var workspace = AvaloniaControlsWorkspace(axaml);
        using var session = new FakeSession(workspace);
        var (page, xamlError, symbolError) = await Service().GetDiagnosticsAsync(session, AxamlPath);
        Assert.Null(xamlError);
        Assert.Null(symbolError);
        Assert.NotNull(page);
        var unknownProperty = Assert.Single(page!.Items, i => i.Id == "XAML0002" && i.Message.Contains("NotAPropRoot", StringComparison.Ordinal));
        Assert.NotNull(unknownProperty.Column);
        Assert.Equal(unknownProperty.Line, unknownProperty.EndLine);
        Assert.Equal(unknownProperty.Column + "NotAPropRoot".Length, unknownProperty.EndColumn);
        Assert.DoesNotContain(page.Items, i => i.Id == "XAML0001" && i.Message.Contains("Window", StringComparison.Ordinal));
        Assert.DoesNotContain(page.Items, i => i.Id == "XAML0002" && i.Message.Contains("Title", StringComparison.Ordinal));
    }

    [Fact]
    public async Task unresolved_root_window_is_not_reported_as_unknown_element()
    {
        const string axaml = """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    x:Class="SampleApp.MainWindow"
                    NotAPropRoot="1" />
            """;
        using var workspace = AvaloniaWorkspace(axaml);
        using var session = new FakeSession(workspace);
        var (page, xamlError, symbolError) = await Service().GetDiagnosticsAsync(session, AxamlPath);
        Assert.Null(xamlError);
        Assert.Null(symbolError);
        Assert.NotNull(page);
        Assert.DoesNotContain(page!.Items, i => i.Id == "XAML0001" && i.Message.Contains("Window", StringComparison.Ordinal));
    }

    [Fact]
    public async Task get_diagnostics_does_not_flag_property_elements_or_attached_properties()
    {
        const string axaml = """
            <Window xmlns="https://github.com/avaloniaui"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:c="clr-namespace:SampleControls"
                    x:Class="SampleApp.MainWindow">
                <c:Grid>
                    <c:Grid.RowDefinitions>
                        <c:RowDefinition />
                    </c:Grid.RowDefinitions>
                    <c:TextBlock c:Grid.Row="0" Text="hi" />
                    <c:TextBlock NotAProp="1" />
                    <c:NoSuchControl />
                </c:Grid>
            </Window>
            """;
        using var workspace = AvaloniaControlsWorkspace(axaml);
        using var session = new FakeSession(workspace);
        var (page, xamlError, symbolError) = await Service().GetDiagnosticsAsync(session, AxamlPath);
        Assert.Null(xamlError);
        Assert.Null(symbolError);
        Assert.NotNull(page);
        Assert.DoesNotContain(page!.Items, i => i.Message.Contains("RowDefinitions", StringComparison.Ordinal));
        Assert.DoesNotContain(page.Items, i => i.Message.Contains("Grid.Row", StringComparison.Ordinal));
        Assert.Contains(page.Items, i => i.Id == "XAML0001" && i.Message.Contains("NoSuchControl", StringComparison.Ordinal));
        Assert.Contains(page.Items, i => i.Id == "XAML0002" && i.Message.Contains("NotAProp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task resolve_class_scopes_to_xaml_owning_project()
    {
        using var workspace = TwoProjectSharedTypeWorkspace();
        using var session = new FakeSession(workspace);
        var avaloniaId = workspace.CurrentSolution.Projects.Single(p => p.Name == "AvaloniaApp").Id.Id.ToString("D");
        var otherId = workspace.CurrentSolution.Projects.Single(p => p.Name == "OtherApp").Id.Id.ToString("D");

        var (success, xamlError, symbolError) = await Service().ResolveClassAsync(session, AxamlPath);
        Assert.Null(xamlError);
        Assert.Null(symbolError);
        Assert.NotNull(success);
        Assert.Equal("MainWindow", success!.Summary.DisplayName);
        Assert.Equal(avaloniaId, success.Summary.ProjectId);
        Assert.NotEqual(otherId, success.Summary.ProjectId);
    }

    [Fact]
    public async Task resolve_class_same_path_in_two_projects_is_ambiguous()
    {
        using var workspace = LinkedXamlTwoProjectWorkspace();
        using var session = new FakeSession(workspace);
        var (_, xamlError, _) = await Service().ResolveClassAsync(session, AxamlPath);
        Assert.IsType<XamlDocumentAmbiguousError>(xamlError);
    }

    private static AdhocWorkspace AvaloniaControlsWorkspace(string axaml)
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var csId = DocumentId.CreateNewId(projectId);
        var xamlId = DocumentId.CreateNewId(projectId);
        const string source = """
            using Avalonia.Metadata;

            [assembly: XmlnsDefinition("https://github.com/avaloniaui", "SampleControls")]
            [assembly: XmlnsDefinition("https://github.com/avaloniaui", "SampleApp")]

            namespace Avalonia.Metadata
            {
                [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
                public sealed class XmlnsDefinitionAttribute : Attribute
                {
                    public XmlnsDefinitionAttribute(string xmlNamespace, string clrNamespace)
                    {
                        XmlNamespace = xmlNamespace;
                        ClrNamespace = clrNamespace;
                    }

                    public string XmlNamespace { get; }
                    public string ClrNamespace { get; }
                }
            }

            namespace SampleApp
            {
                public partial class MainWindow
                {
                    public MainWindow() { }
                }
            }

            namespace SampleControls
            {
                public class Window
                {
                    public string Title { get; set; } = "";
                }

                public class Grid
                {
                    public RowDefinitions RowDefinitions { get; } = new();
                }

                public class RowDefinitions { }

                public class RowDefinition { }

                public class TextBlock
                {
                    public string Text { get; set; } = "";
                }
            }
            """;
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
            projectId,
            VersionStamp.Create(),
            "AvaloniaApp",
            "AvaloniaApp",
            LanguageNames.CSharp,
            filePath: @"C:\fake-xaml-unit\AvaloniaApp.csproj"));
        solution = solution.AddDocument(csId, "Controls.cs", SourceText.From(source), filePath: @"C:\fake-xaml-unit\Controls.cs");
        solution = solution.AddAdditionalDocument(xamlId, "MainWindow.axaml", SourceText.From(axaml), filePath: AxamlPath);
        solution = solution.WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        solution = solution.AddMetadataReference(projectId, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        if (!workspace.TryApplyChanges(solution))
        {
            throw new InvalidOperationException("Failed to apply Avalonia controls AdhocWorkspace.");
        }

        return workspace;
    }

    private static AdhocWorkspace AvaloniaWorkspace(string axaml, string? source = null, bool includeNameField = true)
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var csId = DocumentId.CreateNewId(projectId);
        var xamlId = DocumentId.CreateNewId(projectId);
        var field = includeNameField
            ? "        private object TitleText = new();\n"
            : "";
        source ??= $$"""
            namespace SampleApp;

            public partial class MainWindow
            {
                public MainWindow()
                {
                }
            {{field}}        public string HandwrittenTitle { get; set; } = "";
            }

            public class Address
            {
                public string City { get; set; } = "";
            }

            public class Customer
            {
                public Address Home { get; set; } = new();
                public string Name { get; set; } = "";
                public void Save() { }
            }
            """;

        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
            projectId,
            VersionStamp.Create(),
            "AvaloniaApp",
            "AvaloniaApp",
            LanguageNames.CSharp,
            filePath: @"C:\fake-xaml-unit\AvaloniaApp.csproj"));
        solution = solution.AddDocument(csId, "MainWindow.axaml.cs", SourceText.From(source), filePath: @"C:\fake-xaml-unit\MainWindow.axaml.cs");
        solution = solution.AddAdditionalDocument(xamlId, "MainWindow.axaml", SourceText.From(axaml), filePath: AxamlPath);
        solution = solution.WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        solution = solution.AddMetadataReference(projectId, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        if (!workspace.TryApplyChanges(solution))
        {
            throw new InvalidOperationException("Failed to apply Avalonia AdhocWorkspace.");
        }

        return workspace;
    }

    private static AdhocWorkspace MauiWorkspace()
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var csId = DocumentId.CreateNewId(projectId);
        var xamlId = DocumentId.CreateNewId(projectId);
        const string source = """
            namespace MauiPage;

            public partial class MainPage
            {
                public MainPage()
                {
                }

                private object TitleLabel = new();
            }

            public sealed class MainViewModel
            {
                public string Title { get; set; } = "hello";
            }
            """;
        const string xaml = """
            <ContentPage xmlns="http://schemas.microsoft.com/dotnet/2021/maui"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         xmlns:local="clr-namespace:MauiPage"
                         x:Class="MauiPage.MainPage"
                         x:DataType="local:MainViewModel">
                <Label x:Name="TitleLabel" Text="{Binding Title}" />
            </ContentPage>
            """;
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
            projectId,
            VersionStamp.Create(),
            "MauiApp",
            "MauiApp",
            LanguageNames.CSharp,
            filePath: @"C:\fake-xaml-unit\MauiApp.csproj"));
        solution = solution.AddDocument(csId, "MainPage.xaml.cs", SourceText.From(source), filePath: @"C:\fake-xaml-unit\MainPage.xaml.cs");
        solution = solution.AddAdditionalDocument(xamlId, "MainPage.xaml", SourceText.From(xaml), filePath: MauiPath);
        solution = solution.WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        solution = solution.AddMetadataReference(projectId, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        if (!workspace.TryApplyChanges(solution))
        {
            throw new InvalidOperationException("Failed to apply MAUI AdhocWorkspace.");
        }

        return workspace;
    }

    private static AdhocWorkspace TwoProjectSharedTypeWorkspace()
    {
        var workspace = new AdhocWorkspace();
        var avaloniaId = ProjectId.CreateNewId();
        var otherId = ProjectId.CreateNewId();
        var avaloniaCs = DocumentId.CreateNewId(avaloniaId);
        var avaloniaXaml = DocumentId.CreateNewId(avaloniaId);
        var otherCs = DocumentId.CreateNewId(otherId);
        const string source = """
            namespace SampleApp;

            public partial class MainWindow
            {
            }
            """;

        // OtherApp is first so an unscoped first-match would bind the wrong project.
        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(
                otherId,
                VersionStamp.Create(),
                "OtherApp",
                "OtherApp",
                LanguageNames.CSharp,
                filePath: @"C:\fake-xaml-unit\OtherApp.csproj"))
            .AddProject(ProjectInfo.Create(
                avaloniaId,
                VersionStamp.Create(),
                "AvaloniaApp",
                "AvaloniaApp",
                LanguageNames.CSharp,
                filePath: @"C:\fake-xaml-unit\AvaloniaApp.csproj"));
        solution = solution.AddDocument(
            avaloniaCs, "MainWindow.axaml.cs", SourceText.From(source),
            filePath: @"C:\fake-xaml-unit\MainWindow.axaml.cs");
        solution = solution.AddAdditionalDocument(
            avaloniaXaml, "MainWindow.axaml", SourceText.From(AvaloniaWindow("SampleApp.MainWindow")),
            filePath: AxamlPath);
        solution = solution.AddDocument(
            otherCs, "MainWindow.cs", SourceText.From(source),
            filePath: @"C:\fake-xaml-unit\other\MainWindow.cs");
        solution = solution.WithProjectCompilationOptions(
            avaloniaId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        solution = solution.WithProjectCompilationOptions(
            otherId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        solution = solution.AddMetadataReference(
            avaloniaId, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        solution = solution.AddMetadataReference(
            otherId, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        if (!workspace.TryApplyChanges(solution))
        {
            throw new InvalidOperationException("Failed to apply two-project AdhocWorkspace.");
        }

        return workspace;
    }

    private static AdhocWorkspace LinkedXamlTwoProjectWorkspace()
    {
        var workspace = new AdhocWorkspace();
        var net8 = ProjectId.CreateNewId();
        var windows = ProjectId.CreateNewId();
        var net8Cs = DocumentId.CreateNewId(net8);
        var net8Xaml = DocumentId.CreateNewId(net8);
        var windowsCs = DocumentId.CreateNewId(windows);
        var windowsXaml = DocumentId.CreateNewId(windows);
        const string source = """
            namespace SampleApp;

            public partial class MainWindow
            {
            }
            """;
        var axaml = AvaloniaWindow("SampleApp.MainWindow");

        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(
                net8,
                VersionStamp.Create(),
                "AvaloniaApp",
                "AvaloniaApp",
                LanguageNames.CSharp,
                filePath: @"C:\fake-xaml-unit\AvaloniaApp.csproj"))
            .AddProject(ProjectInfo.Create(
                windows,
                VersionStamp.Create(),
                "AvaloniaApp_windows",
                "AvaloniaApp_windows",
                LanguageNames.CSharp,
                filePath: @"C:\fake-xaml-unit\AvaloniaApp_windows.csproj"));
        solution = solution.AddDocument(
            net8Cs, "MainWindow.axaml.cs", SourceText.From(source),
            filePath: @"C:\fake-xaml-unit\MainWindow.axaml.cs");
        solution = solution.AddAdditionalDocument(
            net8Xaml, "MainWindow.axaml", SourceText.From(axaml), filePath: AxamlPath);
        solution = solution.AddDocument(
            windowsCs, "MainWindow.axaml.cs", SourceText.From(source),
            filePath: @"C:\fake-xaml-unit\windows\MainWindow.axaml.cs");
        solution = solution.AddAdditionalDocument(
            windowsXaml, "MainWindow.axaml", SourceText.From(axaml), filePath: AxamlPath);
        solution = solution.WithProjectCompilationOptions(
            net8, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        solution = solution.WithProjectCompilationOptions(
            windows, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        solution = solution.AddMetadataReference(
            net8, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        solution = solution.AddMetadataReference(
            windows, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
        if (!workspace.TryApplyChanges(solution))
        {
            throw new InvalidOperationException("Failed to apply linked-XAML AdhocWorkspace.");
        }

        return workspace;
    }

    private static AdhocWorkspace WorkspaceWithXaml(string path, string xaml)
    {
        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var xamlId = DocumentId.CreateNewId(projectId);
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
            projectId,
            VersionStamp.Create(),
            "Lib",
            "Lib",
            LanguageNames.CSharp,
            filePath: @"C:\fake-xaml-unit\Lib.csproj"));
        solution = solution.AddAdditionalDocument(xamlId, Path.GetFileName(path), SourceText.From(xaml), filePath: path);
        if (!workspace.TryApplyChanges(solution))
        {
            throw new InvalidOperationException("Failed to apply XAML AdhocWorkspace.");
        }

        return workspace;
    }

    private static string AvaloniaWindow(string className) =>
        $"""
        <Window xmlns="https://github.com/avaloniaui"
                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                x:Class="{className}"
                Title="Sample" />
        """;

    private static string AvaloniaWindowWithName() =>
        """
        <Window xmlns="https://github.com/avaloniaui"
                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                x:Class="SampleApp.MainWindow">
            <TextBlock x:Name="TitleText" Text="Hi" />
        </Window>
        """;

    private static string AvaloniaWindowWithBinding() =>
        """
        <Window xmlns="https://github.com/avaloniaui"
                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                xmlns:local="using:SampleApp"
                x:Class="SampleApp.MainWindow"
                x:DataType="local:Customer">
            <TextBlock Text="{Binding Home.City}" />
        </Window>
        """;

    private sealed class FakeSession : IWorkspaceSession
    {
        private readonly AdhocWorkspace _workspace;

        public FakeSession(AdhocWorkspace workspace, long epoch = 1)
        {
            _workspace = workspace;
            Solution = workspace.CurrentSolution;
            Epoch = epoch;
            FSharpSnapshot = new FSharpWorkspaceSnapshot(epoch, []);
        }

        public long Epoch { get; }

        public Solution Solution { get; }

        public FSharpWorkspaceSnapshot FSharpSnapshot { get; }

        public int CompilationFetches { get; private set; }

        public TimeSpan CompilationDelay { get; init; }

        public async Task<Compilation> GetCompilationAsync(
            ProjectId projectId,
            CancellationToken cancellationToken = default)
        {
            CompilationFetches++;
            if (CompilationDelay > TimeSpan.Zero)
            {
                await Task.Delay(CompilationDelay, cancellationToken).ConfigureAwait(false);
            }
            var project = Solution.GetProject(projectId)
                ?? throw new InvalidOperationException($"Project '{projectId.Id}' is not in the session solution.");
            return await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Compilation was null for project '{project.Name}'.");
        }

        private readonly GeneratorRunCache _cache = new();

        public async Task<Compilation> GetCompilationWithoutGeneratedTreesAsync(
            ProjectId projectId,
            CancellationToken cancellationToken = default)
        {
            var project = Solution.GetProject(projectId)
                ?? throw new InvalidOperationException($"Project '{projectId.Id}' is not in the session solution.");
            var full = await GetCompilationAsync(projectId, cancellationToken).ConfigureAwait(false);
            return await GeneratorDriverRunner
                .StripGeneratedTreesFromProjectAsync(project, full, cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<DriverRunSnapshot> GetGeneratorRunResultAsync(
            ProjectId projectId,
            CancellationToken cancellationToken = default)
        {
            var key = projectId.Id.ToString("D");
            if (_cache.TryGet(key, Epoch, out var cached))
            {
                return cached;
            }

            var project = Solution.GetProject(projectId)
                ?? throw new InvalidOperationException($"Project '{projectId.Id}' is not in the session solution.");
            var baseCompilation = await GetCompilationWithoutGeneratedTreesAsync(projectId, cancellationToken)
                .ConfigureAwait(false);
            var snapshot = GeneratorDriverRunner.RunDriver(project, baseCompilation, cancellationToken);
            _cache.Set(key, Epoch, snapshot);
            return snapshot;
        }

        public void Dispose() => _workspace.Dispose();
    }
}
