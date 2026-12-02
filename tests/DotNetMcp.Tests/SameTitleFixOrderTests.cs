using System.Collections.Immutable;
using DotNetMcp.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Tests;

public class SameTitleFixOrderTests
{
    [Fact]
    public async Task project_fix_all_uses_selected_provider_even_when_another_has_same_key()
    {
        using var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var documentId = DocumentId.CreateNewId(projectId);
        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(projectId, VersionStamp.Create(), "App", "App", LanguageNames.CSharp))
            .WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .AddMetadataReference(projectId, MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
            .AddDocument(documentId, "A.cs", SourceText.From("class C { void M() { int unused; } }"));
        Assert.True(workspace.TryApplyChanges(solution));
        var document = workspace.CurrentSolution.GetDocument(documentId)!;
        var providers = new CodeFixProvider[] { new AlphaSameKeyFix(), new BetaSameKeyFix() };
        var service = new DiagnosticFixService();
        var (changed, error) = await service.ApplyProjectScopeAsync(
            document, "CS0168", typeof(BetaSameKeyFix).AssemblyQualifiedName!, "shared-key", providers, CancellationToken.None);
        Assert.Null(error);
        var text = (await changed!.GetDocument(documentId)!.GetTextAsync()).ToString();
        Assert.Contains("betaFixed", text, StringComparison.Ordinal);
        Assert.DoesNotContain("alphaFixed", text, StringComparison.Ordinal);
        var (_, unavailable) = await service.ApplyProjectScopeAsync(
            document, "CS0168", typeof(BetaSameKeyFix).AssemblyQualifiedName!, "shared-key", [], CancellationToken.None);
        Assert.IsType<FixApplyFailedError>(unavailable);
        var failureProvider = new FailingFix(false);
        var (_, failure) = await service.ApplyProjectScopeAsync(
            document, "CS0168", CollectedCodeAction.ProviderId(failureProvider), "shared-key",
            [failureProvider], CancellationToken.None);
        Assert.IsType<FixApplyFailedError>(failure);
        Assert.Contains(nameof(InvalidOperationException), failure!.Message, StringComparison.Ordinal);
        var cancelledProvider = new FailingFix(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ApplyProjectScopeAsync(
            document, "CS0168", CollectedCodeAction.ProviderId(cancelledProvider), "shared-key",
            [cancelledProvider], CancellationToken.None));
    }

    private sealed class FailingFix(bool cancelled) : CodeFixProvider
    {
        public override ImmutableArray<string> FixableDiagnosticIds => ["CS0168"];
        public override FixAllProvider? GetFixAllProvider() => null;
        public override Task RegisterCodeFixesAsync(CodeFixContext context) =>
            cancelled ? throw new OperationCanceledException() : throw new InvalidOperationException();
    }

    private abstract class SameKeyFix(string marker) : CodeFixProvider
    {
        public override ImmutableArray<string> FixableDiagnosticIds => ["CS0168"];
        public override FixAllProvider? GetFixAllProvider() => null;
        public override Task RegisterCodeFixesAsync(CodeFixContext context)
        {
            context.RegisterCodeFix(CodeAction.Create("Same fix", async cancellationToken =>
            {
                var text = await context.Document.GetTextAsync(cancellationToken);
                return context.Document.WithText(SourceText.From(text.ToString().Replace(
                    "int unused;", $"int {marker} = 1; _ = {marker};", StringComparison.Ordinal)));
            }, "shared-key"), context.Diagnostics[0]);
            return Task.CompletedTask;
        }
    }

    private sealed class AlphaSameKeyFix() : SameKeyFix("alphaFixed");
    private sealed class BetaSameKeyFix() : SameKeyFix("betaFixed");

    [Fact]
    public async Task same_title_empty_key_fixes_from_two_providers_both_remain_in_stable_order()
    {
        using var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var documentId = DocumentId.CreateNewId(projectId);
        var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(
            projectId,
            VersionStamp.Create(),
            "App",
            "App",
            LanguageNames.CSharp));
        solution = solution.AddDocument(documentId, "A.cs", SourceText.From("class A {}"));
        Assert.True(workspace.TryApplyChanges(solution));
        var document = workspace.CurrentSolution.GetDocument(documentId)!;
        var diagnostic = Diagnostic.Create(
            "X0001",
            "Test",
            "msg",
            DiagnosticSeverity.Warning,
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            warningLevel: 1);

        var forward = await DiagnosticFixService.CollectActionsAsync(
            document,
            diagnostic,
            [new AlphaSameTitleFix(), new BetaSameTitleFix()],
            CancellationToken.None);
        var reversed = await DiagnosticFixService.CollectActionsAsync(
            document,
            diagnostic,
            [new BetaSameTitleFix(), new AlphaSameTitleFix()],
            CancellationToken.None);

        Assert.Equal(2, forward.Count);
        Assert.Equal(["Alpha", "Beta"], forward.Select(a => ((MarkedFix)a).Mark));
        Assert.Equal(forward.Select(a => ((MarkedFix)a).Mark), reversed.Select(a => ((MarkedFix)a).Mark));
    }

    private sealed class MarkedFix : Microsoft.CodeAnalysis.CodeActions.CodeAction
    {
        public MarkedFix(string mark) => Mark = mark;

        public string Mark { get; }

        public override string Title => "Same fix";

        public override string? EquivalenceKey => null;
    }

    private sealed class AlphaSameTitleFix : CodeFixProvider
    {
        public override ImmutableArray<string> FixableDiagnosticIds => ["X0001"];

        public override FixAllProvider? GetFixAllProvider() => null;

        public override Task RegisterCodeFixesAsync(CodeFixContext context)
        {
            context.RegisterCodeFix(new MarkedFix("Alpha"), context.Diagnostics[0]);
            return Task.CompletedTask;
        }
    }

    private sealed class BetaSameTitleFix : CodeFixProvider
    {
        public override ImmutableArray<string> FixableDiagnosticIds => ["X0001"];

        public override FixAllProvider? GetFixAllProvider() => null;

        public override Task RegisterCodeFixesAsync(CodeFixContext context)
        {
            context.RegisterCodeFix(new MarkedFix("Beta"), context.Diagnostics[0]);
            return Task.CompletedTask;
        }
    }
}