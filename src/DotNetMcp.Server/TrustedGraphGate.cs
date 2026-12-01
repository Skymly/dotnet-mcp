using Microsoft.CodeAnalysis;

namespace DotNetMcp.Server;

/// <summary>
/// Post-load / pre-open checks that every project, document, and on-disk analyzer
/// path stays under trusted roots (documents and analyzers may also sit under
/// toolchain roots — see ADR-0004 Amendment 10).
/// </summary>
public static class TrustedGraphGate
{
    /// <summary>
    /// Hard-fail any declared project path that resolves outside trusted roots.
    /// Used for <c>.slnf</c> entries before MSBuild opens them (existence optional —
    /// absolute / <c>..</c> escapes must not be attempted).
    /// </summary>
    public static void EnsureProjectPathsUnderRoots(
        IEnumerable<string> projectPaths,
        TrustedRoots trustedRoots,
        string context)
    {
        foreach (var projectPath in projectPaths)
        {
            if (string.IsNullOrWhiteSpace(projectPath))
            {
                continue;
            }

            if (!trustedRoots.Contains(projectPath))
            {
                throw new LoadedGraphOutsideTrustedRootsException(
                    $"{context}: a project path resolves outside the configured trusted roots and was rejected.",
                    projectPath);
            }
        }
    }

    /// <summary>
    /// After MSBuild / workspace load, reject any on-disk project, document, or
    /// analyzer whose final path escapes trusted roots (and, for documents and
    /// analyzers, toolchain roots). Project paths stay trusted-roots-only: a project
    /// inside the NuGet package cache is not a supported scenario.
    /// Documents under toolchain roots are admitted read-only — packages such as
    /// xunit v3 inject package-cache sources (e.g. <c>_content/*.cs</c>) into the
    /// compile, and MSBuild/analyzers already execute code from these roots on every
    /// build, so allowing READ is strictly weaker. The write set is unchanged:
    /// preview/apply still refuses paths outside trusted roots.
    /// Synthetic in-memory fixture paths that do not exist on disk are skipped
    /// so AdhocWorkspace tests keep working; real escaping files are still caught.
    /// Analyzer checks use <see cref="AnalyzerReference.FullPath"/> only — never
    /// <c>GetAnalyzers</c> / <c>GetGenerators</c>, which would load the DLL first.
    /// MetadataReferences are intentionally not checked (read-only PE metadata).
    /// </summary>
    public static void EnsureLoadedSolutionUnderRoots(LoadedSolution loaded, TrustedRoots trustedRoots)
    {
        var projectPaths = loaded.Solution.Projects
            .Select(static p => p.FilePath)
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .Where(PathExists);

        EnsureProjectPathsUnderRoots(projectPaths, trustedRoots, "workspace_open");

        var toolchainRoots = ToolchainRoots.Discover();
        foreach (var project in loaded.Solution.Projects)
        {
            foreach (var document in EnumerateOnDiskTextDocuments(project))
            {
                if (!trustedRoots.Contains(document.FilePath!) && !toolchainRoots.Contains(document.FilePath!))
                {
                    throw new LoadedGraphOutsideTrustedRootsException(
                        "workspace_open: a document path resolves outside the configured trusted roots and toolchain roots and was rejected.",
                        document.FilePath!);
                }
            }
        }

        foreach (var project in loaded.Solution.Projects)
        {
            foreach (var analyzer in project.AnalyzerReferences)
            {
                var fullPath = analyzer.FullPath;
                if (string.IsNullOrWhiteSpace(fullPath) || !PathExists(fullPath))
                {
                    continue;
                }

                if (trustedRoots.Contains(fullPath) || toolchainRoots.Contains(fullPath))
                {
                    continue;
                }

                throw new LoadedGraphOutsideTrustedRootsException(
                    "workspace_open: an analyzer reference resolves outside the configured trusted roots and toolchain roots and was rejected.",
                    fullPath);
            }
        }
    }

    private static IEnumerable<TextDocument> EnumerateOnDiskTextDocuments(Project project)
    {
        foreach (var document in project.Documents)
        {
            if (!string.IsNullOrWhiteSpace(document.FilePath) && PathExists(document.FilePath))
            {
                yield return document;
            }
        }

        foreach (var document in project.AdditionalDocuments)
        {
            if (!string.IsNullOrWhiteSpace(document.FilePath) && PathExists(document.FilePath))
            {
                yield return document;
            }
        }

        foreach (var document in project.AnalyzerConfigDocuments)
        {
            if (!string.IsNullOrWhiteSpace(document.FilePath) && PathExists(document.FilePath))
            {
                yield return document;
            }
        }
    }

    private static bool PathExists(string path)
    {
        try
        {
            return File.Exists(path) || Directory.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

public sealed class LoadedGraphOutsideTrustedRootsException : InvalidOperationException
{
    public LoadedGraphOutsideTrustedRootsException(string message, string path) : base(message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = path;
    }

    public string Path { get; }
}
