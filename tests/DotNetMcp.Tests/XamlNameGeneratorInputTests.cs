using System.Collections.Immutable;
using System.Text;
using Avalonia.NameGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Tests;

public class XamlNameGeneratorInputTests
{
    [Fact]
    public void xname_inputs_are_validated_sorted_and_read_without_dtd_processing()
    {
        var inputs = ImmutableArray.Create<AdditionalText>(
            new Input("Main.axaml", """
                <Window xmlns:lang="http://schemas.microsoft.com/winfx/2009/xaml" lang:Class="SampleApp.MainWindow">
                    <Item lang:Name="Zulu" />
                    <Item lang:Name="Alpha" />
                    <Item lang:Name="bad-name" />
                    <Item lang:Name="class" />
                </Window>
                """),
            new Input("Second.AXAML", """
                <Window xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" x:Class="SampleApp.MainWindow">
                    <Item x:Name="Alpha" />
                </Window>
                """),
            new Input("Wrong.axaml", """
                <Window xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" x:Class="Other.Page">
                    <Item x:Name="WrongClass" />
                </Window>
                """),
            new Input("Excluded.xaml", """
                <Window xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" x:Class="SampleApp.MainWindow">
                    <Item x:Name="WrongExtension" />
                </Window>
                """),
            new Input("Unsafe.axaml", """
                <!DOCTYPE Window [<!ENTITY injected "FromDtd">]>
                <Window xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" x:Class="SampleApp.MainWindow">
                    <Item x:Name="&injected;" />
                </Window>
                """));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new NameGenerator().AsSourceGenerator()], additionalTexts: inputs);
        driver = driver.RunGenerators(CSharpCompilation.Create("GeneratorInput"));
        var generated = Assert.Single(Assert.Single(driver.GetRunResult().Results).GeneratedSources);
        Assert.Equal(NameGenerator.HintName, generated.HintName);
        var text = generated.SourceText.ToString();
        Assert.Contains("internal object Alpha;", text, StringComparison.Ordinal);
        Assert.Contains("internal object Zulu;", text, StringComparison.Ordinal);
        Assert.True(text.IndexOf("Alpha", StringComparison.Ordinal) < text.IndexOf("Zulu", StringComparison.Ordinal));
        Assert.Equal(text.IndexOf("Alpha", StringComparison.Ordinal), text.LastIndexOf("Alpha", StringComparison.Ordinal));
        Assert.DoesNotContain("bad-name", text, StringComparison.Ordinal);
        Assert.DoesNotContain("internal object class;", text, StringComparison.Ordinal);
        Assert.DoesNotContain("WrongClass", text, StringComparison.Ordinal);
        Assert.DoesNotContain("WrongExtension", text, StringComparison.Ordinal);
        Assert.DoesNotContain("FromDtd", text, StringComparison.Ordinal);
    }

    private sealed class Input(string path, string content) : AdditionalText
    {
        public override string Path { get; } = path;
        public override SourceText GetText(CancellationToken cancellationToken = default) =>
            SourceText.From(content, Encoding.UTF8);
    }
}
