using DotNetMcp.Core;
using FSharp.Compiler.CodeAnalysis;
using FSharp.Compiler.EditorServices;
using FSharp.Compiler.Syntax;
using FSharp.Compiler.Text;
using Microsoft.FSharp.Control;
using FcsRange = FSharp.Compiler.Text.Range;

namespace DotNetMcp.FSharp;

/// <summary>
/// symbol_source for F#: verbatim declaration text from the epoch snapshot.
/// </summary>
public sealed partial class FSharpSymbolQueryService
{
    public async Task<(SymbolSourceSuccess? Success, SymbolQueryError? Error)> GetSourceAsync(
        IWorkspaceSession session,
        string handle,
        int maxChars,
        CancellationToken cancellationToken = default)
    {
        using var epochHold = EnterRequest(session.FSharpSnapshot.Epoch);
        var (item, error) = await TryResolveHandleAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        var project = session.FSharpSnapshot.FindProject(item!.ProjectId);
        var slices = new List<SymbolSourceSlice>();
        var incomplete = false;
        foreach (var location in item!.Locations)
        {
            if (!string.Equals(location.DeclarationAvailability, DeclarationAvailability.InSource, StringComparison.Ordinal))
            {
                continue;
            }

            if (location.Start is not { } start ||
                location.Length is not { } ||
                string.IsNullOrWhiteSpace(location.FilePath))
            {
                incomplete = true;
                continue;
            }

            if (project is null)
            {
                incomplete = true;
                continue;
            }

            var document = project.Documents.FirstOrDefault(d => SameIdentityPath(d.Path, location.FilePath));
            if (document is null)
            {
                incomplete = true;
                continue;
            }
            var path = document.Path;
            var text = document.Text;
            var parsed = await ParseSnapshotFileAsync(session.FSharpSnapshot, project, path, text, cancellationToken)
                .ConfigureAwait(false);
            var bounds = DeclarationBounds(parsed, item, text, start);
            if (bounds is null)
            {
                incomplete = true;
                continue;
            }
            var (declStart, declEnd) = bounds.Value;
            slices.Add(new SymbolSourceSlice(
                SymbolOrigin.Handwritten,
                Generator: null,
                path,
                declStart,
                declEnd,
                text));
        }

        if (slices.Count == 0 || incomplete)
        {
            return (null, new SourceUnavailableError(
                $"Complete source declarations for '{item!.SignatureQualifiedName}' are unavailable in the F# snapshot.",
                "symbol_source requires source-defined symbols with complete parsed declarations in the current snapshot."));
        }

        var ordered = slices
            .OrderBy(s => s.FilePath ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(s => s.Start)
            .ToArray();
        return (SymbolSourceText.Slice(ordered, maxChars, isTypeSymbol: item!.IsContainer), null);
    }

    private async Task<FSharpParseFileResults> ParseSnapshotFileAsync(
        FSharpWorkspaceSnapshot snapshot, FSharpProjectSnapshot project, string path, string text,
        CancellationToken cancellationToken)
    {
        var options = _checker.Value.GetParsingOptionsFromProjectOptions(OptionsFor(snapshot, project, snapshot.Epoch)).Item1;
        return await FSharpAsync.StartAsTask(
            _checker.Value.ParseFile(path, SourceText.ofString(text), options, null, null),
            taskCreationOptions: null, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static (int Start, int End)? DeclarationBounds(
        FSharpParseFileResults parsed, FSharpCatalogItem item, string text, int idStart)
    {
        if (parsed.ParseHadErrors) return null;
        var lineStarts = LineStarts(text);
        var startLine = LineIndexOf(lineStarts, idStart);
        var candidates = parsed.GetNavigationItems().Declarations
            .SelectMany(declaration => new[] { declaration.Declaration }.Concat(declaration.Nested))
            .Where(declaration => NavigationNameMatches(declaration, item.DisplayName))
            .Select(declaration => declaration.Range)
            .Select(range => RangeOffsets(range, lineStarts, text.Length))
            .Where(range => range is not null && range.Value.Start <= idStart && range.Value.End > idStart)
            .Select(range => range!.Value)
            .OrderBy(range => range.End - range.Start)
            .ToList();
        (int Start, int End)? chosen = candidates.Count > 0 ? candidates[0] : null;
        if (chosen is null)
        {
            var position = PositionModule.mkPos(startLine + 1, idStart - lineStarts[startLine]);
            var found = ParsedInputModule.tryNode(position, parsed.ParseTree);
            if (found is not null)
            {
                var nodes = new[] { found.Value.Item1 }.Concat(found.Value.Item2);
                chosen = nodes
                    .Where(node => node.IsSynBinding || node.IsSynMemberDefn || node.IsSynTypeDefn ||
                        node.IsSynModuleOrNamespace || node.IsSynValSig || node.IsSynMemberSig)
                    .Select(node => RangeOffsets(
                        node is SyntaxNode.SynBinding binding ? binding.Item.RangeOfBindingWithRhs : node.Range,
                        lineStarts, text.Length))
                    .Where(range => range is not null && range.Value.Start <= idStart && range.Value.End > idStart)
                    .Select(range => range!.Value)
                    .OrderBy(range => range.End - range.Start)
                    .Cast<(int Start, int End)?>()
                    .FirstOrDefault();
            }
        }
        if (chosen is null) return null;

        var firstLine = startLine;
        while (firstLine > 0)
        {
            var previous = TrimmedLine(text, lineStarts[firstLine - 1]);
            if (previous.StartsWith("///", StringComparison.Ordinal) ||
                previous.StartsWith("[<", StringComparison.Ordinal))
            {
                firstLine--;
            }
            else
            {
                break;
            }
        }

        var start = lineStarts[firstLine] + IndentOf(text, lineStarts[firstLine]);
        return (Math.Min(start, chosen.Value.Start), chosen.Value.End);
    }

    private static bool NavigationNameMatches(NavigationItem item, string name) =>
        string.Equals(item.LogicalName, name, StringComparison.Ordinal) ||
        item.LogicalName.EndsWith("." + name, StringComparison.Ordinal);

    private static (int Start, int End)? RangeOffsets(FcsRange range, IReadOnlyList<int> lines, int length)
    {
        if (range.StartLine < 1 || range.StartLine > lines.Count ||
            range.EndLine < 1 || range.EndLine > lines.Count) return null;
        var start = lines[range.StartLine - 1] + range.StartColumn;
        var end = lines[range.EndLine - 1] + range.EndColumn;
        return start >= 0 && end >= start && end <= length ? (start, end) : null;
    }

    private static IReadOnlyList<int> LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }

        return starts;
    }

    private static int LineIndexOf(IReadOnlyList<int> lineStarts, int offset)
    {
        var line = 0;
        while (line + 1 < lineStarts.Count && lineStarts[line + 1] <= offset)
        {
            line++;
        }

        return line;
    }

    /// <summary>Leading whitespace length (spaces and tabs each count one).</summary>
    private static int IndentOf(string text, int lineStart)
    {
        var i = lineStart;
        while (i < text.Length && (text[i] == ' ' || text[i] == '\t'))
        {
            i++;
        }

        return i - lineStart;
    }

    /// <summary>Line content without the line terminator.</summary>
    private static ReadOnlySpan<char> LineContent(string text, int lineStart) =>
        text.AsSpan(lineStart, ContentEnd(text, lineStart) - lineStart);

    /// <summary>Offset just past the last content char (before \r / \n / EOF).</summary>
    private static int ContentEnd(string text, int lineStart)
    {
        var i = lineStart;
        while (i < text.Length && text[i] is not '\r' and not '\n')
        {
            i++;
        }

        return i;
    }

    private static string TrimmedLine(string text, int lineStart) =>
        LineContent(text, lineStart).Trim().ToString();
}
