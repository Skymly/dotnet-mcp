using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.MSBuild;

namespace DotNetMcp.Server;

/// <summary>
/// Process-wide MSBuildLocator registration (ported from Spike S2).
/// </summary>
public static class MsBuildBootstrap
{
    private static readonly object Gate = new();
    private static bool _registered;

    public static void EnsureRegistered()
    {
        lock (Gate)
        {
            if (_registered)
            {
                return;
            }

            if (!MSBuildLocator.IsRegistered)
            {
                var sdkDir = TryFindNewestSdkDirectory();
                if (sdkDir is not null)
                {
                    MSBuildLocator.RegisterMSBuildPath(sdkDir);
                    if (!AppDomain.CurrentDomain.GetAssemblies().Any(
                            assembly => assembly.GetName().Name == "Microsoft.Build.Framework"))
                    {
                        var frameworkPath = Path.Combine(sdkDir, "Microsoft.Build.Framework.dll");
                        if (File.Exists(frameworkPath))
                            AssemblyLoadContext.Default.LoadFromAssemblyPath(frameworkPath);
                    }
                }
                else
                {
                    var runtimeMajor = Environment.Version.Major;
                    var chosen = ChooseFallbackInstance(
                        MSBuildLocator.QueryVisualStudioInstances()
                            .Select(i => new MSBuildCandidate(i.DiscoveryType, i.Version, i.MSBuildPath, i)),
                        runtimeMajor);
                    if (chosen?.Instance is not { } instance)
                    {
                        throw new InvalidOperationException(
                            $"No MSBuild instance that .NET {runtimeMajor} can load was found via MSBuildLocator. "
                            + $"Install a .NET {runtimeMajor} SDK, or set DOTNET_ROOT to the dotnet install that has one.");
                    }

                    MSBuildLocator.RegisterInstance(instance);
                }
            }

            _registered = true;
        }
    }

    /// <summary>
    /// Newest SDK version directory (<c>.../dotnet/sdk/x.y.z</c>) that this process can load MSBuild from, or null.
    /// </summary>
    internal static string? TryFindNewestSdkDirectory()
    {
        var roots = new List<string?>
        {
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            Environment.GetEnvironmentVariable("DOTNET_ROOT_X64"),
        };
        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(programFiles) && Path.IsPathFullyQualified(programFiles))
            {
                roots.Add(Path.Combine(programFiles, "dotnet"));
            }
        }
        else
        {
            roots.Add(ToolchainRoots.FindInstallRoot(RuntimeEnvironment.GetRuntimeDirectory()));
        }
        return TryFindNewestSdkDirectory(roots);
    }

    internal static string? TryFindNewestSdkDirectory(IEnumerable<string?> roots) =>
        TryFindNewestSdkDirectory(roots, Environment.Version.Major);

    /// <summary>
    /// Picks the SDK directory under <paramref name="roots"/> whose MSBuild this process can load.
    /// A candidate must contain MSBuild.dll and must not have a major version newer than
    /// <paramref name="runtimeMajorVersion"/>: that MSBuild targets the newer runtime and cannot load here.
    /// A stable SDK beats a preview one even when the preview is numerically higher; within each class
    /// the highest version wins. Roots are tried in order and the first root with a usable SDK wins.
    /// Does not read global.json. Production passes the install roots above.
    /// </summary>
    internal static string? TryFindNewestSdkDirectory(IEnumerable<string?> roots, int runtimeMajorVersion)
    {
        foreach (var root in roots.Where(r => !string.IsNullOrWhiteSpace(r) && Path.IsPathFullyQualified(r))
                     .Distinct(PathPolicy.Comparer))
        {
            var sdkRoot = Path.Combine(root!, "sdk");
            if (!Directory.Exists(sdkRoot))
            {
                continue;
            }

            var best = Directory.GetDirectories(sdkRoot)
                .Select(ParseSdkDirectory)
                .OfType<SdkDirectory>()
                .Where(sdk => sdk.Version.Major <= runtimeMajorVersion
                    && File.Exists(Path.Combine(sdk.FullPath, "MSBuild.dll")))
                .OrderBy(sdk => sdk.IsPreview)
                .ThenByDescending(sdk => sdk.Version)
                .FirstOrDefault();

            if (best is not null)
            {
                return best.FullPath;
            }
        }

        return null;
    }

    /// <summary>
    /// Dotnet install root (parent of <c>sdk</c>), derived from <see cref="TryFindNewestSdkDirectory"/>.
    /// </summary>
    internal static string? TryGetDotNetInstallRoot()
    {
        var sdkVersionDir = TryFindNewestSdkDirectory();
        if (sdkVersionDir is null)
        {
            return null;
        }

        return Directory.GetParent(sdkVersionDir)?.Parent?.FullName;
    }

    /// <summary>One MSBuildLocator instance reduced to what the fallback choice needs.</summary>
    internal sealed record MSBuildCandidate(
        DiscoveryType Discovery,
        Version Version,
        string? MSBuildPath,
        VisualStudioInstance? Instance = null);

    /// <summary>
    /// Fallback when no SDK folder was found under the known install roots: picks the instance to register
    /// from what MSBuildLocator discovered. A .NET SDK instance whose major version is newer than
    /// <paramref name="runtimeMajorVersion"/> is skipped, a stable SDK beats a preview one, and the highest
    /// version wins. Returns null when nothing usable remains.
    /// </summary>
    internal static MSBuildCandidate? ChooseFallbackInstance(
        IEnumerable<MSBuildCandidate> candidates,
        int runtimeMajorVersion)
    {
        var usable = candidates
            .Where(c => c.Discovery != DiscoveryType.DotNetSdk || c.Version.Major <= runtimeMajorVersion)
            .ToArray();

        return usable
                .Where(c => c.Discovery == DiscoveryType.DotNetSdk)
                .OrderBy(c => IsPreviewSdkDirectory(c.MSBuildPath))
                .ThenByDescending(c => c.Version)
                .FirstOrDefault()
            ?? usable.OrderByDescending(c => c.Version).FirstOrDefault();
    }

    private sealed record SdkDirectory(string FullPath, Version Version, bool IsPreview);

    /// <summary>
    /// Reads an <c>sdk/&lt;version&gt;</c> folder name such as <c>10.0.300</c> or <c>10.0.300-preview.1</c>.
    /// Folders that are not versions (for example <c>NuGetFallbackFolder</c>) yield null.
    /// </summary>
    private static SdkDirectory? ParseSdkDirectory(string fullPath)
    {
        var name = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var parts = name.Split('-', 2);
        return Version.TryParse(parts[0], out var version)
            ? new SdkDirectory(fullPath, version, IsPreview: parts.Length > 1)
            : null;
    }

    private static bool IsPreviewSdkDirectory(string? fullPath) =>
        fullPath is not null && ParseSdkDirectory(fullPath) is { IsPreview: true };
}

public sealed class MsBuildSolutionLoader : ISolutionLoader
{
    private readonly TrustedRoots _trustedRoots;

    public MsBuildSolutionLoader(TrustedRoots trustedRoots)
    {
        _trustedRoots = trustedRoots ?? throw new ArgumentNullException(nameof(trustedRoots));
    }

    public async Task<LoadedSolution> OpenAsync(
        string path,
        IProgress<LoadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("Workspace path not found.", fullPath);
        }

        MsBuildBootstrap.EnsureRegistered();
        var ext = Path.GetExtension(fullPath);

        // LoadedSolution.Warnings is this same list, so warnings added after the load show up in the status.
        var warnings = new List<string>();
        LoadedSolution loaded;
        if (ext.Equals(".slnf", StringComparison.OrdinalIgnoreCase))
        {
            loaded = await OpenSlnfAsync(fullPath, warnings, progress, cancellationToken).ConfigureAwait(false);
        }
        else if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase))
        {
            loaded = await OpenSolutionAsync(fullPath, warnings, progress, cancellationToken).ConfigureAwait(false);
        }
        else if (ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            loaded = await OpenSlnxAsync(fullPath, warnings, progress, cancellationToken).ConfigureAwait(false);
        }
        else if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".vbproj", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".fsproj", StringComparison.OrdinalIgnoreCase))
        {
            loaded = await OpenProjectAsync(fullPath, warnings, progress, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidDataException(
                $"Unsupported workspace path extension '{ext}'. Use .sln, .slnx, .slnf, or a project file.");
        }

        await EnsureGraphOrDisposeAsync(loaded, _trustedRoots).ConfigureAwait(false);

        try
        {
            loaded.EvaluatedReferenceInputs = EvaluatedReferenceCapture.Capture(
                loaded.Solution, (loaded.Workspace as MSBuildWorkspace)?.Properties, _trustedRoots, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            await loaded.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        // Only after the gate: the analyzer files are known to sit under trusted or toolchain roots.
        warnings.AddRange(AnalyzerCompilerSkew.Detect(loaded.Solution));

        return loaded;
    }

    internal bool ValidatesGraphFor(TrustedRoots trustedRoots) => ReferenceEquals(_trustedRoots, trustedRoots);

    internal static async Task EnsureGraphOrDisposeAsync(LoadedSolution loaded, TrustedRoots trustedRoots)
    {
        try
        {
            TrustedGraphGate.EnsureLoadedSolutionUnderRoots(loaded, trustedRoots);
        }
        catch
        {
            await loaded.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static MSBuildWorkspace CreateWorkspace(List<string> warnings)
    {
        // Keep Visual Basic language services in the default host catalog.
        _ = typeof(Microsoft.CodeAnalysis.VisualBasic.VisualBasicCompilation);
        var workspace = MSBuildWorkspace.Create();
        CollectWorkspaceWarnings(workspace, warnings);
        return workspace;
    }

    private static void CollectWorkspaceWarnings(Workspace workspace, List<string> warnings)
    {
#pragma warning disable CS0618
        workspace.WorkspaceFailed += (_, e) =>
        {
            warnings.Add($"{e.Diagnostic.Kind}: {e.Diagnostic.Message}");
        };
#pragma warning restore CS0618
    }

    private static async Task<LoadedSolution> OpenSolutionAsync(
        string solutionPath,
        List<string> warnings,
        IProgress<LoadProgress>? progress,
        CancellationToken ct)
    {
        var workspace = CreateWorkspace(warnings);
        progress?.Report(new LoadProgress(0, 1));

        try
        {
            _ = await workspace.OpenSolutionAsync(solutionPath, cancellationToken: ct)
                .ConfigureAwait(false);

            var solution = workspace.CurrentSolution;
            var count = Math.Max(1, solution.ProjectIds.Count);
            var loaded = CreateLoadedSolution(workspace, warnings);
            progress?.Report(new LoadProgress(count, count));
            return loaded;
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    private async Task<LoadedSolution> OpenSlnxAsync(
        string solutionPath,
        List<string> warnings,
        IProgress<LoadProgress>? progress,
        CancellationToken ct)
    {
        _ = typeof(Microsoft.CodeAnalysis.VisualBasic.VisualBasicCompilation);
        var workspace = new SlnxWorkspace();
        CollectWorkspaceWarnings(workspace, warnings);
        progress?.Report(new LoadProgress(0, 1));

        using var prefetchCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<IReadOnlyDictionary<string, FSharpDefineEvaluation>>? fsharpDefines = null;
        try
        {
            IReadOnlyList<string>? declaredPaths = null;
            string? declarationWarning = null;
            try
            {
                declaredPaths = SlnxProjectEnumerator.EnumerateProjectPaths(solutionPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                declarationWarning = $"Could not enumerate declared projects in solution: {ex.Message}";
            }

            var fsharpPaths = declaredPaths?
                .Where(path => path.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) &&
                    _trustedRoots.Contains(path) && File.Exists(path))
                .ToArray();
            if (fsharpPaths is { Length: > 0 })
            {
                var prefetchToken = prefetchCancellation.Token;
                fsharpDefines = Task.Run(() => EvaluateFSharpDefines(fsharpPaths, prefetchToken), prefetchToken);
            }

            await workspace.OpenSolutionFileAsync(solutionPath, ct).ConfigureAwait(false);
            // The native reader ignores XML folders nested under another folder (#545).
            if (declaredPaths is not null)
            {
                await ReconcileDeclaredSlnxProjectsAsync(workspace, declaredPaths, warnings, progress, ct)
                    .ConfigureAwait(false);
            }
            else if (declarationWarning is not null)
            {
                warnings.Add(declarationWarning);
            }

            var evaluatedDefines = fsharpDefines is null ? null : await fsharpDefines.ConfigureAwait(false);
            var count = Math.Max(1, workspace.CurrentSolution.ProjectIds.Count);
            var loaded = CreateLoadedSolution(workspace, warnings);
            loaded.InitialFSharpDefines = evaluatedDefines;
            progress?.Report(new LoadProgress(count, count));
            return loaded;
        }
        catch
        {
            prefetchCancellation.Cancel();
            if (fsharpDefines is not null)
            {
                try { await fsharpDefines.ConfigureAwait(false); }
                catch { /* Preserve the original load failure. */ }
            }

            workspace.Dispose();
            throw;
        }
    }

    private static IReadOnlyDictionary<string, FSharpDefineEvaluation> EvaluateFSharpDefines(
        IReadOnlyList<string> projectPaths,
        CancellationToken ct)
    {
        var defines = new Dictionary<string, FSharpDefineEvaluation>(PathPolicy.Comparer);
        foreach (var path in projectPaths)
        {
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                continue;
            }

            var lastWrite = file.LastWriteTimeUtc;
            var length = file.Length;
            var evaluation = new FSharpDefineEvaluation(FSharpProjectFile.ReadDefines(path, ct), lastWrite, length);
            file.Refresh();
            if (evaluation.Matches(file))
            {
                defines.Add(path, evaluation);
            }
        }

        return defines;
    }

    /// <summary>
    /// Compares the project paths declared by a .slnx against what MSBuildWorkspace loaded,
    /// opening each missing one on the same workspace. Declared paths that still are not
    /// loaded after the retry get a named warning — the drop is never silent.
    /// </summary>
    private static async Task ReconcileDeclaredSlnxProjectsAsync(
        SlnxWorkspace workspace,
        IReadOnlyList<string> declaredPaths,
        List<string> warnings,
        IProgress<LoadProgress>? progress,
        CancellationToken ct)
    {
        var loadedPaths = new LoadedProjectPaths();
        loadedPaths.AddFrom(workspace.CurrentSolution);
        var missing = declaredPaths.Where(path => !loadedPaths.ContainsCanonical(path)).ToArray();
        if (missing.Length == 0)
        {
            return;
        }

        // Honest progress: loaded (by distinct file) + one unit per retry, matching OpenSlnfAsync.
        var loadedCount = loadedPaths.Count;
        var total = loadedCount + missing.Length;
        var completed = loadedCount;
        progress?.Report(new LoadProgress(completed, total));

        if (await workspace.TryOpenBatchAsync(missing, warnings, ct).ConfigureAwait(false))
        {
            loadedPaths.AddFrom(workspace.CurrentSolution);
        }

        var warned = new HashSet<string>(PathPolicy.Comparer);
        foreach (var projectPath in missing)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!loadedPaths.ContainsCanonical(projectPath))
                {
                    try
                    {
                        await workspace.OpenProjectFileAsync(projectPath, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        loadedPaths.AddFrom(workspace.CurrentSolution);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var reason = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
                warnings.Add($"Project declared in solution but not loaded: {projectPath} ({reason})");
                warned.Add(projectPath);
            }

            completed++;
            progress?.Report(new LoadProgress(completed, total));
        }

        // A retry can also finish without throwing yet still leave the path unloaded
        // (for example an unsupported project kind swallowed by MSBuild). Never silent.
        foreach (var projectPath in missing)
        {
            if (!warned.Contains(projectPath)
                && !loadedPaths.ContainsCanonical(projectPath))
            {
                warnings.Add($"Project declared in solution but not loaded: {projectPath}");
            }
        }
    }

    // Each open adds projects to a private workspace. Keep track of newly observed files,
    // including transitive projects, without resolving the same path once per TFM or retry.
    internal sealed class LoadedProjectPaths
    {
        private readonly HashSet<string> _observedPaths = new(StringComparer.Ordinal);
        private readonly HashSet<string> _canonicalPaths = new(PathPolicy.Comparer);

        public int Count => _canonicalPaths.Count;

        public bool ContainsCanonical(string projectPath) => _canonicalPaths.Contains(projectPath);

        public void AddFrom(Solution solution)
        {
            foreach (var project in solution.Projects)
            {
                if (project.FilePath is { } path && !string.IsNullOrWhiteSpace(path) && _observedPaths.Add(path))
                {
                    _canonicalPaths.Add(SlnxProjectEnumerator.Canonicalize(path));
                }
            }
        }
    }

    /// <summary>
    /// Opens a project on an existing workspace unless a project with that FilePath is
    /// already loaded; returns true when a load actually ran. MSBuildWorkspace throws when asked to open
    /// a project path it already has, so the check must happen here.
    /// </summary>
    private static async Task<bool> OpenProjectIfMissingAsync(
        MSBuildWorkspace workspace,
        LoadedProjectPaths loadedPaths,
        string projectPath,
        string canonicalPath,
        CancellationToken ct)
    {
        if (loadedPaths.ContainsCanonical(canonicalPath))
        {
            return false;
        }

        try
        {
            _ = await workspace.OpenProjectAsync(projectPath, cancellationToken: ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            loadedPaths.AddFrom(workspace.CurrentSolution);
        }
    }

    private static async Task<LoadedSolution> OpenProjectAsync(
        string projectPath,
        List<string> warnings,
        IProgress<LoadProgress>? progress,
        CancellationToken ct)
    {
        var workspace = CreateWorkspace(warnings);
        progress?.Report(new LoadProgress(0, 1));

        try
        {
            _ = await workspace.OpenProjectAsync(projectPath, cancellationToken: ct)
                .ConfigureAwait(false);
            var count = Math.Max(1, workspace.CurrentSolution.ProjectIds.Count);
            var loaded = CreateLoadedSolution(workspace, warnings);
            progress?.Report(new LoadProgress(count, count));
            return loaded;
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    private async Task<LoadedSolution> OpenSlnfAsync(
        string slnfPath,
        List<string> warnings,
        IProgress<LoadProgress>? progress,
        CancellationToken ct)
    {
        var projectPaths = SlnfParser.ResolveProjectPaths(slnfPath);
        // Hard-fail escaping .slnf entries before MSBuild opens (and executes) them.
        TrustedGraphGate.EnsureProjectPathsUnderRoots(projectPaths, _trustedRoots, ".slnf");
        var workspace = CreateWorkspace(warnings);
        var total = Math.Max(1, projectPaths.Count);
        progress?.Report(new LoadProgress(0, total));

        try
        {
            var completed = 0;
            var loadedPaths = new LoadedProjectPaths();
            foreach (var projectPath in projectPaths)
            {
                ct.ThrowIfCancellationRequested();
                // An entry already in the workspace — a duplicate filter line, or a project an
                // earlier entry pulled in transitively — would make MSBuildWorkspace throw and
                // abort the whole open. Skip it, but name it: the skip is never silent.
                var canonicalPath = SlnxProjectEnumerator.Canonicalize(projectPath);
                if (!await OpenProjectIfMissingAsync(workspace, loadedPaths, projectPath, canonicalPath, ct)
                    .ConfigureAwait(false))
                {
                    warnings.Add($"Solution filter entry already loaded transitively: {projectPath}");
                }

                completed++;
                progress?.Report(new LoadProgress(completed, total));
            }

            return CreateLoadedSolution(workspace, warnings);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Builds the session's <see cref="LoadedSolution"/> from a freshly opened workspace.
    /// The derived snapshot omits <see cref="UnresolvedAnalyzerReference"/> stubs MSBuild
    /// leaves on a project when an &lt;Analyzer&gt; item cannot be resolved to a file — an
    /// unrestored generator package, a stale package path (issue #548). The stubs contribute
    /// no analyzers; Roslyn keeps them for error reporting only, and the workspace serializer
    /// cannot checksum any non-file reference (UnresolvedAnalyzerReference throws
    /// UnexpectedValue; AnalyzerImageReference is test-only), so SymbolFinder's dependent-type
    /// cascade (symbol_find_callers / find_references / find_implementations) threw an
    /// <see cref="InvalidOperationException"/> out of the query.
    ///
    /// The declared paths are NOT lost: they are returned keyed by project on
    /// <see cref="LoadedSolution.UnresolvedAnalyzerPaths"/> so project_list_generators can
    /// still report them as unresolvedAnalyzerReferences (issue #551), and each path is named
    /// in the load warnings — the omission is never silent. Only the session snapshot is
    /// derived: on disk and the underlying workspace's CurrentSolution are not edited.
    /// </summary>
    internal static LoadedSolution CreateLoadedSolution(
        Workspace workspace, List<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(warnings);

        var solution = workspace.CurrentSolution;
        var stripped = solution;
        Dictionary<ProjectId, IReadOnlyList<string>>? unresolvedPaths = null;
        foreach (var project in solution.Projects)
        {
            foreach (var reference in project.AnalyzerReferences)
            {
                if (reference is not UnresolvedAnalyzerReference)
                {
                    continue;
                }

                stripped = stripped.RemoveAnalyzerReference(project.Id, reference);
                if (reference.FullPath is { Length: > 0 } path)
                {
                    unresolvedPaths ??= [];
                    ((List<string>)(unresolvedPaths.TryGetValue(project.Id, out var list)
                        ? list!
                        : unresolvedPaths[project.Id] = new List<string>())).Add(path);
                    warnings.Add(
                        $"Unresolved analyzer reference removed from project {project.Name}: {path}");
                }
                else
                {
                    warnings.Add(
                        $"Unresolved analyzer reference removed from project {project.Name}.");
                }
            }
        }

        return new LoadedSolution(workspace, stripped, warnings, unresolvedPaths);
    }
}
