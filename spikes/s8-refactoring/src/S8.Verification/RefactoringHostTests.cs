using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;

namespace S8.Verification;

public class RefactoringHostTests
{
    [Fact]
    public void provider_discovery_finds_parameterless_code_refactoring_providers()
    {
        var csharp = CreateProviders(LanguageNames.CSharp);
        var vb = CreateProviders(LanguageNames.VisualBasic);
        Assert.True(csharp.Count > 5, $"C# providers: {csharp.Count}");
        Assert.True(vb.Count > 3, $"VB providers: {vb.Count}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task encapsulate_with_uses_changes_property_and_caller_semantics(bool vb)
    {
        var dir = Path.Combine(Path.GetTempPath(), "s8-semantic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var extension = vb ? ".vb" : ".cs";
        var widgetPath = Path.Combine(dir, "Widget" + extension);
        var callerPath = Path.Combine(dir, "Caller" + extension);
        var widgetSource = vb
            ? "Public Class Widget\n    Public count As Integer\nEnd Class\n"
            : "namespace RefactorApp; public class Widget { public int count; }\n";
        var callerSource = vb
            ? "Public Module Caller\n    Public Function Read(widget As Widget) As Integer\n        Return widget.count\n    End Function\nEnd Module\n"
            : "namespace RefactorApp; public static class Caller { public static int Read(Widget widget) => widget.count; }\n";
        await File.WriteAllTextAsync(widgetPath, widgetSource);
        await File.WriteAllTextAsync(callerPath, callerSource);
        try
        {
            using var workspace = new AdhocWorkspace();
            var projectId = ProjectId.CreateNewId();
            var widgetId = DocumentId.CreateNewId(projectId);
            var callerId = DocumentId.CreateNewId(projectId);
            var language = vb ? LanguageNames.VisualBasic : LanguageNames.CSharp;
            var solution = workspace.CurrentSolution
                .AddProject(ProjectInfo.Create(projectId, VersionStamp.Create(), "RefactorApp", "RefactorApp",
                    language, filePath: Path.Combine(dir, "RefactorApp" + (vb ? ".vbproj" : ".csproj"))))
                .AddDocument(widgetId, "Widget" + extension, SourceText.From(widgetSource), filePath: widgetPath)
                .AddDocument(callerId, "Caller" + extension, SourceText.From(callerSource), filePath: callerPath)
                .WithProjectCompilationOptions(projectId, vb
                    ? new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                    : new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .AddMetadataReferences(projectId, PlatformRefs());
            Assert.True(workspace.TryApplyChanges(solution));
            var project = workspace.CurrentSolution.GetProject(projectId)!;
            Assert.False(await HasEncapsulatedCountAsync(project, vb));
            var readonlySource = vb
                ? "Public Class Widget\n Public ReadOnly Property Count As Integer\nEnd Class\n"
                : "namespace RefactorApp; public class Widget { public int Count { get; } }\n";
            var readonlyCaller = callerSource.Replace("widget.count", "widget.Count", StringComparison.Ordinal);
            var readonlySolution = project.Solution.WithDocumentText(widgetId, SourceText.From(readonlySource))
                .WithDocumentText(callerId, SourceText.From(readonlyCaller));
            Assert.False(await HasEncapsulatedCountAsync(readonlySolution.GetProject(projectId)!, vb));
            var compilation = await project.GetCompilationAsync();
            var field = compilation!.GetTypeByMetadataName(vb ? "Widget" : "RefactorApp.Widget")!
                .GetMembers("count").OfType<IFieldSymbol>().Single();
            var actions = await CollectActionsAsync(project.GetDocument(widgetId)!,
                field.Locations.First(location => location.IsInSource).SourceSpan, CreateProviders(language));
            Solution? changed = null;
            foreach (var action in actions)
            {
                var candidate = await ApplyAsync(action);
                if (candidate is null)
                {
                    continue;
                }
                var changes = candidate.GetChanges(project.Solution).GetProjectChanges().Single();
                if (!changes.GetChangedDocuments().Contains(callerId))
                {
                    continue;
                }
                if (await HasEncapsulatedCountAsync(candidate.GetProject(projectId)!, vb))
                {
                    changed = candidate;
                    break;
                }
            }
            Assert.True(changed is not null, "Titles: " + string.Join(" | ", actions.Select(action => action.Title)));
            Assert.Equal(widgetSource, await File.ReadAllTextAsync(widgetPath));
            Assert.Equal(callerSource, await File.ReadAllTextAsync(callerPath));
            var newWidget = (await changed!.GetDocument(widgetId)!.GetTextAsync()).ToString();
            var newCaller = (await changed.GetDocument(callerId)!.GetTextAsync()).ToString();
            await File.WriteAllTextAsync(widgetPath, newWidget);
            await File.WriteAllTextAsync(callerPath, newCaller);
            Assert.Equal(newWidget, await File.ReadAllTextAsync(widgetPath));
            Assert.Equal(newCaller, await File.ReadAllTextAsync(callerPath));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    private static async Task<bool> HasEncapsulatedCountAsync(Project project, bool vb)
    {
        var compilation = await project.GetCompilationAsync();
        var widget = compilation!.GetTypeByMetadataName(vb ? "Widget" : "RefactorApp.Widget");
        var caller = compilation.GetTypeByMetadataName(vb ? "Caller" : "RefactorApp.Caller");
        var properties = widget?.GetMembers().OfType<IPropertySymbol>().Where(property =>
            property.Name.Equals("Count", vb ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            property.Type.SpecialType == SpecialType.System_Int32 &&
            property.GetMethod is not null && property.SetMethod is not null).ToArray();
        if (properties is not { Length: 1 } || caller is null)
        {
            return false;
        }
        var method = caller.GetMembers("Read").OfType<IMethodSymbol>().SingleOrDefault();
        if (method is null)
        {
            return false;
        }
        foreach (var reference in method.DeclaringSyntaxReferences)
        {
            var node = await reference.GetSyntaxAsync();
            if (vb && node.Parent is Microsoft.CodeAnalysis.VisualBasic.Syntax.MethodBlockBaseSyntax block)
            {
                node = block;
            }
            var model = compilation.GetSemanticModel(node.SyntaxTree);
            foreach (var access in node.DescendantNodes().Where(node =>
                node is Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax ||
                node is Microsoft.CodeAnalysis.VisualBasic.Syntax.MemberAccessExpressionSyntax))
            {
                if (SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(access).Symbol, properties[0]))
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static IReadOnlyList<CodeRefactoringProvider> CreateProviders(string language)
    {
        var assemblyName = language switch
        {
            LanguageNames.CSharp => "Microsoft.CodeAnalysis.CSharp.Features",
            LanguageNames.VisualBasic => "Microsoft.CodeAnalysis.VisualBasic.Features",
            _ => null
        };
        if (assemblyName is null)
        {
            return [];
        }

        var assembly = Assembly.Load(assemblyName);
        var list = new List<CodeRefactoringProvider>();
        var shared = Assembly.Load("Microsoft.CodeAnalysis.Features")
            .GetType("Microsoft.CodeAnalysis.EncapsulateField.EncapsulateFieldRefactoringProvider");
        foreach (var type in assembly.GetTypes().Concat(shared is null ? [] : [shared]))
        {
            if (type.IsAbstract || !typeof(CodeRefactoringProvider).IsAssignableFrom(type))
            {
                continue;
            }

            if (type.GetConstructor(Type.EmptyTypes) is null)
            {
                continue;
            }

            try
            {
                if (Activator.CreateInstance(type) is CodeRefactoringProvider provider)
                {
                    list.Add(provider);
                }
            }
            catch
            {
                // Some parameterless types still throw in the ctor.
            }
        }

        return list;
    }

    internal static async Task<IReadOnlyList<CodeAction>> CollectActionsAsync(
        Document document,
        Microsoft.CodeAnalysis.Text.TextSpan span,
        IEnumerable<CodeRefactoringProvider> providers)
    {
        var actions = new List<CodeAction>();
        foreach (var provider in providers)
        {
            try
            {
                var context = new CodeRefactoringContext(
                    document,
                    span,
                    action => actions.AddRange(Flatten(action)),
                    CancellationToken.None);
                await provider.ComputeRefactoringsAsync(context);
            }
            catch
            {
                // Skip providers that require MEF / VS services at compute time.
            }
        }

        return actions;
    }

    private static IEnumerable<CodeAction> Flatten(CodeAction action)
    {
        var nested = action.NestedActions;
        return nested.Length == 0 ? [action] : nested.SelectMany(Flatten);
    }

    private static async Task<Solution?> ApplyAsync(CodeAction action)
    {
        var operations = await action.GetOperationsAsync(CancellationToken.None);
        return operations.OfType<ApplyChangesOperation>().FirstOrDefault()?.ChangedSolution;
    }

    private static IEnumerable<MetadataReference> PlatformRefs()
    {
        var tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        if (string.IsNullOrWhiteSpace(tpa))
        {
            yield return MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
            yield break;
        }

        foreach (var path in tpa.Split(Path.PathSeparator))
        {
            var name = Path.GetFileName(path);
            if (name is "System.Runtime.dll" or "System.Private.CoreLib.dll" or "System.Collections.dll"
                or "netstandard.dll" or "System.Console.dll")
            {
                yield return MetadataReference.CreateFromFile(path);
            }
        }
    }
}
