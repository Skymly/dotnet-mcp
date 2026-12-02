using DotNetMcp.Core;
using Microsoft.CodeAnalysis;

namespace DotNetMcp.Server;

/// <summary>
/// Request-scoped workspace snapshot implementing ADR-0002 compilation / generator APIs.
/// </summary>
public sealed class WorkspaceSession : IWorkspaceSession, IWorkspaceSessionCaches, IXamlUsageSourceProvider
{
    public const int DefaultCompilationLruCapacity = 50;

    private readonly CompilationLru _compilationLru;
    private readonly GeneratorRunCache _generatorRunCache;
    private readonly FindHitCache _findHits;
    private readonly XamlUsageIndexCache _xamlUsages;
    private readonly IReadOnlyDictionary<ProjectId, IReadOnlyList<string>> _unresolvedAnalyzerPaths;
    private readonly IReadOnlyDictionary<ProjectId, EvaluatedReferenceInputs> _evaluatedReferences;
    private readonly LoadedSolution _loaded;
    private bool _disposed;

    public WorkspaceSession(
        LoadedSolution loaded,
        long epoch,
        int compilationLruCapacity = DefaultCompilationLruCapacity,
        GeneratorRunCache? generatorRunCache = null,
        CompilationLru? compilationLru = null,
        FindHitCache? findHitCache = null,
        FSharpWorkspaceSnapshot? fsharpSnapshot = null,
        Solution? solution = null,
        XamlUsageIndexCache? xamlUsageCache = null,
        IXamlUsageSource? xamlUsageSource = null)
    {
        // Prefer the host-frozen F# snapshot (captured when Epoch advances). Tests that need F#
        // sources must pass a snapshot captured with trusted roots — never walk disk without roots.
        Solution = solution ?? loaded.Solution;
        _loaded = loaded;
        _unresolvedAnalyzerPaths = loaded.UnresolvedAnalyzerPaths;
        _evaluatedReferences = loaded.EvaluatedReferenceInputs;
        Epoch = epoch;
        FSharpSnapshot = fsharpSnapshot ?? new FSharpWorkspaceSnapshot(epoch, []);
        _compilationLru = compilationLru ?? new CompilationLru(compilationLruCapacity);
        _generatorRunCache = generatorRunCache ?? new GeneratorRunCache();
        _findHits = findHitCache ?? new FindHitCache();
        _xamlUsages = xamlUsageCache ?? new XamlUsageIndexCache();
        XamlUsageSource = xamlUsageSource;
    }

    public long Epoch { get; }

    public Solution Solution { get; }

    public FSharpWorkspaceSnapshot FSharpSnapshot { get; }

    internal IReadOnlyList<string> GetAffectedProjectIds(IEnumerable<string> changedPaths)
    {
        var paths = changedPaths.ToHashSet(PathPolicy.Comparer);
        var projectIds = paths.SelectMany(_loaded.GetDocumentIds)
            .Select(static id => id.ProjectId.Id.ToString("D"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var project in FSharpSnapshot.Projects)
        {
            if (project.Documents.Any(document => paths.Contains(document.Path)))
            {
                projectIds.Add(project.ProjectId);
            }
        }

        return projectIds.Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Test/observability hook for the compilation LRU (host-shared when injected).</summary>
    public CompilationLru CompilationCache => _compilationLru;

    public FindHitCache FindHits => _findHits;

    public XamlUsageIndexCache XamlUsages => _xamlUsages;

    /// <summary>Wired XAML usage source (ADR-0006); null when the host was built without one.</summary>
    public IXamlUsageSource? XamlUsageSource { get; }

    /// <inheritdoc cref="IWorkspaceSession.DeclaredUnresolvedAnalyzerPaths"/>
    public IReadOnlyList<string> DeclaredUnresolvedAnalyzerPaths(ProjectId projectId) =>
        _unresolvedAnalyzerPaths.TryGetValue(projectId, out var paths) ? paths : [];

    public EvaluatedReferenceInputs? EvaluatedReferences(ProjectId projectId) =>
        _evaluatedReferences.TryGetValue(projectId, out var inputs) ? inputs : null;

    public IReadOnlyList<ProjectSummaryDto> ListProjects() =>
        ProjectSummary.FromSolution(Solution, EvaluatedReferences);

    public async Task<Compilation> GetCompilationAsync(
        ProjectId projectId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var project = RequireProject(projectId);
        return await _compilationLru
            .GetOrAddAsync(project, CompileAsync, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<Compilation> GetCompilationWithoutGeneratedTreesAsync(
        ProjectId projectId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var project = RequireProject(projectId);
        var full = await GetCompilationAsync(projectId, cancellationToken).ConfigureAwait(false);
        return await GeneratorDriverRunner
            .StripGeneratedTreesFromProjectAsync(project, full, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<DriverRunSnapshot> GetGeneratorRunResultAsync(
        ProjectId projectId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var project = RequireProject(projectId);
        var key = project.Id.Id.ToString("D");

        if (_generatorRunCache.TryGet(key, Epoch, out var cached))
        {
            return cached;
        }

        var baseCompilation = await GetCompilationWithoutGeneratedTreesAsync(projectId, cancellationToken)
            .ConfigureAwait(false);
        var snapshot = GeneratorDriverRunner.RunDriver(project, baseCompilation, cancellationToken);
        _generatorRunCache.Set(key, Epoch, snapshot);
        return snapshot;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        // LoadedSolution lifetime is owned by WorkspaceHost, not per-request Dispose.
    }

    private Project RequireProject(ProjectId projectId)
    {
        var project = Solution.GetProject(projectId)
            ?? throw new InvalidOperationException($"Project '{projectId.Id}' is not in the session solution.");
        return project;
    }

    private static async Task<Compilation> CompileAsync(Project project, CancellationToken cancellationToken)
    {
        var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Compilation was null for project '{project.Name}'.");
        return compilation;
    }


    /// <summary>
    /// Capture F# sources once per Epoch. Skips symlink directories and paths outside trusted roots.
    /// </summary>
    public static FSharpWorkspaceSnapshot CaptureFSharpSnapshot(
        Solution solution,
        long epoch,
        TrustedRoots? trustedRoots,
        CancellationToken cancellationToken = default) => CaptureFSharpSnapshot(solution, epoch, trustedRoots, null, cancellationToken);

    internal static FSharpWorkspaceSnapshot CaptureFSharpSnapshot(
        Solution solution,
        long epoch,
        TrustedRoots? trustedRoots,
        IReadOnlyDictionary<string, FSharpDefineEvaluation>? initialDefines,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var projects = new List<FSharpProjectSnapshot>();
        var dependencyGraph = solution.GetProjectDependencyGraph();
        var outputs = new List<FSharpProjectOutput>();
        if (!solution.Projects.Any(IsFSharpProject))
        {
            return new FSharpWorkspaceSnapshot(epoch, projects);
        }
        var referencesByName = solution.Projects.Where(IsFSharpProject)
            .SelectMany(project => project.MetadataReferences.OfType<PortableExecutableReference>())
            .Select(reference => reference.FilePath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .Distinct(PathPolicy.Comparer)
            .ToLookup(Path.GetFileName, PathPolicy.Comparer);
        var projectDirectories = solution.Projects
            .Where(project => !string.IsNullOrWhiteSpace(project.FilePath))
            .Select(project => (project.Id, Directory: CanonicalOutputPath(Path.GetDirectoryName(project.FilePath!))))
            .Where(project => project.Directory is not null)
            .ToArray();
        foreach (var project in solution.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var paths = new HashSet<string>(PathPolicy.Comparer);
            var output = CanonicalOutputPath(project.OutputFilePath);
            var outputRef = CanonicalOutputPath(project.OutputRefFilePath);
            if (output is not null)
            {
                paths.Add(output);
                paths.Add(Path.GetFullPath(project.OutputFilePath!));
            }
            if (outputRef is not null)
            {
                paths.Add(outputRef);
                paths.Add(Path.GetFullPath(project.OutputRefFilePath!));
            }

            var directory = CanonicalOutputPath(Path.GetDirectoryName(project.FilePath ?? string.Empty));
            if (directory is not null)
            {
                var bin = CanonicalOutputPath(Path.Combine(directory, "bin"));
                var obj = CanonicalOutputPath(Path.Combine(directory, "obj"));
                var assemblyFiles = new[]
                {
                    (project.AssemblyName ?? project.Name) + ".dll",
                    Path.GetFileName(project.OutputFilePath),
                    Path.GetFileName(project.OutputRefFilePath)
                }.Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(PathPolicy.Comparer);
                foreach (var assemblyFile in assemblyFiles)
                {
                    foreach (var reference in referencesByName[assemblyFile!])
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var path = CanonicalOutputPath(reference);
                        if (path is null ||
                            !((bin is not null && PathPolicy.IsUnderRoot(path, bin)) ||
                              (obj is not null && PathPolicy.IsUnderRoot(path, obj))) ||
                            projectDirectories.Any(other =>
                                other.Id != project.Id &&
                                !PathPolicy.Comparer.Equals(other.Directory, directory) &&
                                PathPolicy.IsUnderRoot(other.Directory!, directory) &&
                                PathPolicy.IsUnderRoot(path, other.Directory!)))
                        {
                            continue;
                        }
                        paths.Add(path);
                        paths.Add(Path.GetFullPath(reference));
                    }
                }
            }
            outputs.Add(new FSharpProjectOutput(project.Id.Id.ToString("D"), paths.ToArray()));
        }
        foreach (var project in solution.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsFSharpProject(project))
            {
                continue;
            }

            var documents = ReadFSharpDocuments(project, trustedRoots, cancellationToken);
            var defines = ReadFSharpDefines(project.FilePath, initialDefines);
            cancellationToken.ThrowIfCancellationRequested();
            var references = ReadCompilerReferences(project, cancellationToken);
            var dependents = dependencyGraph
                .GetProjectsThatTransitivelyDependOnThisProject(project.Id)
                .Select(id => solution.GetProject(id))
                .Where(dependent => dependent is not null)
                .Select(dependent => new FSharpDependentProject(
                    dependent!.Id.Id.ToString("D"),
                    dependent.Name,
                    RoslynLanguageAdapter.LanguageToken(dependent.Language)))
                .ToArray();
            var projectReferences = project.ProjectReferences
                .Select(reference => solution.GetProject(reference.ProjectId))
                .Where(other => other is not null && IsFSharpProject(other))
                .Select(other => new FSharpProjectReference(
                    other!.Id.Id.ToString("D"),
                    FSharpReferenceOutputKey(other, cancellationToken)))
                .ToArray();
            projects.Add(new FSharpProjectSnapshot(
                project.Id.Id.ToString("D"),
                project.Name,
                project.FilePath,
                documents,
                defines,
                references.Paths,
                references.MissingOutputs,
                dependents,
                projectReferences));
        }

        return new FSharpWorkspaceSnapshot(epoch, projects, outputs);
    }

    private static string? CanonicalOutputPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }
        try
        {
            return PathPolicy.Normalize(path);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static IReadOnlyList<string> ReadFSharpDefines(
        string? projectPath,
        IReadOnlyDictionary<string, FSharpDefineEvaluation>? initialDefines)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            return [];
        }

        if (initialDefines is not null &&
            initialDefines.TryGetValue(Path.GetFullPath(projectPath), out var evaluated) &&
            evaluated.Matches(new FileInfo(projectPath)))
        {
            return evaluated.Defines;
        }

        return FSharpProjectFile.ReadDefines(projectPath);
    }

    private readonly record struct CompilerReferenceSet(IReadOnlyList<string> Paths, IReadOnlyList<string> MissingOutputs);

    private static CompilerReferenceSet ReadCompilerReferences(Project project, CancellationToken cancellationToken)
    {
        var paths = new List<string>();
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                path = Path.GetFullPath(path);
            }
            catch (Exception)
            {
                return;
            }

            if (!File.Exists(path) || !seen.Add(path))
            {
                return;
            }

            paths.Add(path);
        }

        foreach (var metadata in project.MetadataReferences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (metadata is PortableExecutableReference pe)
            {
                Add(pe.FilePath);
            }
        }

        foreach (var reference in project.ProjectReferences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var other = project.Solution.GetProject(reference.ProjectId);
            if (other is not null && IsFSharpProject(other))
            {
                // F# project references resolve through the in-memory
                // FSharpReferencedProject map (ProjectReferences), not a -r: file.
                continue;
            }

            var before = paths.Count;
            Add(other?.OutputFilePath);
            Add(FindBuiltOutput(other, cancellationToken));
            if (paths.Count == before)
            {
                var name = string.IsNullOrWhiteSpace(other?.Name)
                    ? reference.ProjectId.Id.ToString("D")
                    : other!.Name;
                if (!missing.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    missing.Add(name);
                }
            }
        }

        foreach (var other in project.Solution.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (other.Id == project.Id || IsFSharpProject(other))
            {
                continue;
            }

            Add(other.OutputFilePath);
            Add(FindBuiltOutput(other, cancellationToken));
        }

        return new CompilerReferenceSet(paths, missing);
    }

    /// <summary>The `-r:` / FSharpReferencedProject key for a referenced F# project. The
    /// file need not exist — route A replaces the path with in-memory project options.</summary>
    private static string FSharpReferenceOutputKey(Project project, CancellationToken cancellationToken)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(project.OutputFilePath))
            {
                return Path.GetFullPath(project.OutputFilePath);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }

        var built = FindBuiltOutput(project, cancellationToken);
        if (built is not null)
        {
            return built;
        }

        try
        {
            return string.IsNullOrWhiteSpace(project.FilePath)
                ? project.Name + ".dll"
                : Path.ChangeExtension(Path.GetFullPath(project.FilePath), ".dll");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return project.Name + ".dll";
        }
    }

    private static string? FindBuiltOutput(Project? project, CancellationToken cancellationToken)
    {
        if (project?.FilePath is null)
        {
            return null;
        }

        var bin = Path.Combine(Path.GetDirectoryName(project.FilePath)!, "bin");
        if (!Directory.Exists(bin))
        {
            return null;
        }

        var name = Path.GetFileNameWithoutExtension(project.FilePath) + ".dll";
        try
        {
            return Directory.EnumerateFiles(bin, name, SearchOption.AllDirectories)
                .Where(p =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) is false &&
                        p.Contains($"{Path.DirectorySeparatorChar}ref{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) is false;
                })
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool IsFSharpProject(Project project) =>
        project.Language == LanguageNames.FSharp ||
        (project.FilePath?.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) ?? false);

    private static IReadOnlyList<FSharpDocumentSnapshot> ReadFSharpDocuments(
        Project project,
        TrustedRoots? trustedRoots,
        CancellationToken cancellationToken)
    {
        var documents = new List<FSharpDocumentSnapshot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string path, string text, bool requireTrusted)
        {
            string full;
            try
            {
                full = PathPolicy.Normalize(path);
            }
            catch (PathPolicyException)
            {
                return;
            }

            // Disk enumeration must stay inside trusted roots. Roslyn documents already
            // admitted to the loaded graph are frozen from in-memory text (graph gate
            // rejects on-disk escapes at open); synthetic fixture paths are allowed.
            if (requireTrusted && trustedRoots is not null && !trustedRoots.ContainsNormalized(full))
            {
                return;
            }

            if (seen.Add(full))
            {
                documents.Add(new FSharpDocumentSnapshot(full, text));
            }
        }

        foreach (var document in project.Documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (document.FilePath is null ||
                IsGeneratedCompilePath(document.FilePath) ||
                IsDeletedFromExistingDirectory(document.FilePath) ||
                (!document.FilePath.EndsWith(".fs", StringComparison.OrdinalIgnoreCase) &&
                 !document.FilePath.EndsWith(".fsi", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (!document.TryGetText(out var sourceText))
            {
                sourceText = document.GetTextAsync(cancellationToken).GetAwaiter().GetResult();
            }

            Add(document.FilePath, sourceText.ToString(), requireTrusted: false);
        }

        // Handwritten expanded documents are the compile set. Raw Compile Include and
        // directory enumeration must not replace them. Generated obj/bin files are not
        // that set; SDK projects often have only those in project.Documents.
        if (documents.Count > 0)
        {
            return documents;
        }

        if (!string.IsNullOrWhiteSpace(project.FilePath))
        {
            foreach (var compilePath in FSharpProjectFile.ReadCompilePaths(project.FilePath, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReadTrustedFsFile(compilePath, trustedRoots, out var full, out var text))
                {
                    continue;
                }

                Add(full, text, requireTrusted: false);
            }

            if (documents.Count > 0)
            {
                return documents;
            }
        }

        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(project.FilePath))
        {
            string projectFull;
            try
            {
                projectFull = PathPolicy.Normalize(project.FilePath);
            }
            catch (PathPolicyException)
            {
                projectFull = Path.GetFullPath(project.FilePath);
            }

            var dir = Path.GetDirectoryName(projectFull);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                roots.Add(dir);
            }
        }

        foreach (var existing in documents.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dir = Path.GetDirectoryName(existing.Path);
            while (!string.IsNullOrWhiteSpace(dir))
            {
                if (Path.GetFileName(dir) is "obj" or "bin")
                {
                    var parent = Path.GetDirectoryName(dir);
                    if (!string.IsNullOrWhiteSpace(parent))
                    {
                        roots.Add(parent);
                    }

                    break;
                }

                dir = Path.GetDirectoryName(dir);
            }
        }

        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(root) || IsReparsePoint(root))
            {
                continue;
            }

            EnumerateFsFilesSkippingSymlinkDirs(
                root,
                trustedRoots,
                (path, text) => Add(path, text, requireTrusted: false),
                cancellationToken);
        }

        return documents
            .OrderBy(document => Path.ChangeExtension(document.Path, null), PathPolicy.Comparer)
            .ThenBy(document => Path.GetExtension(document.Path).Equals(".fsi", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToArray();
    }

    private static void EnumerateFsFilesSkippingSymlinkDirs(
        string root,
        TrustedRoots? trustedRoots,
        Action<string, string> add,
        CancellationToken cancellationToken)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            if (IsReparsePoint(dir))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.fs").Concat(Directory.EnumerateFiles(dir, "*.fsi"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var path in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, path);
                if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        .Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                                     part.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!TryReadTrustedFsFile(path, trustedRoots, out var full, out var text))
                {
                    continue;
                }

                add(full, text);
            }

            IEnumerable<string> subdirs;
            try
            {
                subdirs = Directory.EnumerateDirectories(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var sub in subdirs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(sub);
                if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("obj", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Fail closed: unreadable or reparse directories are not walked.
                if (IsReparsePoint(sub))
                {
                    continue;
                }

                stack.Push(sub);
            }
        }
    }

    private static bool TryReadTrustedFsFile(
        string path,
        TrustedRoots? trustedRoots,
        out string full,
        out string text)
    {
        full = string.Empty;
        text = string.Empty;

        // Symlink / junction files are skipped before any follow-and-read.
        if (IsReparsePoint(path))
        {
            return false;
        }

        try
        {
            full = PathPolicy.Normalize(path);
        }
        catch (PathPolicyException)
        {
            return false;
        }

        if (trustedRoots is not null && !trustedRoots.ContainsNormalized(full))
        {
            return false;
        }

        try
        {
            if (!File.Exists(full))
            {
                return false;
            }

            text = File.ReadAllText(full);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when the node is a reparse point, or when attributes cannot be read (fail closed).
    /// </summary>
    private static bool IsDeletedFromExistingDirectory(string path)
    {
        var parent = Path.GetDirectoryName(path);
        return !string.IsNullOrEmpty(parent) && Directory.Exists(parent) && !File.Exists(path);
    }

    private static bool IsGeneratedCompilePath(string path)
    {
        var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(part =>
            part.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
            part.Equals("bin", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }
}
