using System.Text.RegularExpressions;
using DotNetMcp.Core;
using Microsoft.CodeAnalysis;

namespace DotNetMcp.Server;

public static partial class ProjectSummary
{
    [GeneratedRegex(@"\((net(?:standard|coreapp)?\d+(?:\.\d+)?(?:-[a-z][a-z0-9.]*)?)\)\s*$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex TfmSuffixRegex();

    [GeneratedRegex(@"^NET(?<major>(?:[5-9]|[1-9]\d+))_(?<minor>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ModernTfmSymbolRegex();

    [GeneratedRegex(@"^NET4\d{1,2}$", RegexOptions.CultureInvariant)]
    private static partial Regex FrameworkTfmSymbolRegex();

    public static IReadOnlyList<ProjectSummaryDto> FromSolution(
        Solution solution, Func<ProjectId, EvaluatedReferenceInputs?>? evaluated = null)
    {
        return solution.Projects
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Id.Id)
            .Select(p => new ProjectSummaryDto
            {
                ProjectId = p.Id.Id.ToString("D"),
                Name = p.Name,
                Language = RoslynLanguageAdapter.LanguageToken(p.Language),
                TargetFramework = evaluated?.Invoke(p.Id)?.TargetFramework ?? ExtractTfm(p),
                FilePath = p.FilePath
            })
            .ToArray();
    }

    public static string? ExtractTfm(Project project)
    {
        if (TargetFrameworkHint(project) is { } hint)
        {
            return hint;
        }

        // Fallback: some hosts omit the Name suffix when a single TFM is forced.
        if (project.ParseOptions is { } parseOptions)
        {
            foreach (var symbol in parseOptions.PreprocessorSymbolNames)
            {
                var modern = ModernTfmSymbolRegex().Match(symbol);
                if (modern.Success)
                {
                    return $"net{modern.Groups["major"].Value}.{modern.Groups["minor"].Value}";
                }
                if (FrameworkTfmSymbolRegex().IsMatch(symbol))
                {
                    return symbol.ToLowerInvariant();
                }
            }
        }

        return null;
    }

    internal static string? TargetFrameworkHint(Project project)
    {
        if (project.AnalyzerOptions.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue(
            "build_property.TargetFramework", out var evaluated) && !string.IsNullOrWhiteSpace(evaluated))
        {
            return evaluated.Trim();
        }

        return TargetFrameworkNameHint(project);
    }

    internal static string? TargetFrameworkNameHint(Project project)
    {
        var match = TfmSuffixRegex().Match(project.Name);
        if (match.Success)
        {
            return match.Groups[1].Value;
        }

        return null;
    }
}
