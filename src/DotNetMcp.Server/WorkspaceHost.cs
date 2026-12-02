using System.Diagnostics;
using System.Text;
using DotNetMcp.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace DotNetMcp.Server;

/// <summary>
/// Single active workspace coordinator (ADR-0003 §1/§4): open returns immediately; status polls.
/// Freshness via internal FSW + debounce + epoch (ADR-0002 §3).
/// </summary>
public sealed class WorkspaceHost : IWorkspaceEditWriter, IAsyncDisposable
{
    private readonly ISolutionLoader _loader;
    private readonly WorkspaceHostOptions _options;
    private readonly IWorkspaceFileWatcher _watcher;
    private readonly bool _ownsWatcher;
    private readonly SemaphoreSlim _loadMutex = new(1, 1);
    private readonly SemaphoreSlim _writeMutex = new(1, 1);
    private int _applyChangedPathsWaiting;

    internal bool ApplyChangedPathsWaitingForWriteLockForTests =>
        Volatile.Read(ref _applyChangedPathsWaiting) != 0;

    private int _disposeWaitingForWriteLock;
    private int _writeLockOrder;

    internal bool DisposeWaitingForWriteLockForTests =>
        Volatile.Read(ref _disposeWaitingForWriteLock) != 0;

    internal int LastWriteReleaseOrderForTests { get; private set; }

    internal int DisposeWriteAcquireOrderForTests { get; private set; }

    private readonly object _gate = new();
    private readonly object _openGate = new();
    private readonly object _debounceGate = new();

    private CancellationTokenSource? _loadCts;
    private Task? _loadTask;
    private LoadedSolution? _loaded;
    private string? _openedPath;
    private long _epoch;
    private string _phase = "idle";
    private string _watcherHealth = "off";
    private Task _watcherRecovery = Task.CompletedTask;

    internal Task WatcherRecovery => _watcherRecovery;
    private int _completedUnits;
    private int _totalUnits;
    private string? _error;
    private string? _errorCode;
    private IReadOnlyList<string> _warnings = [];
    private readonly Stopwatch _elapsed = new();
    private long _estimatedRemainingMs;

    private readonly HashSet<string> _pendingPaths = new(PathPolicy.Comparer);
    private CancellationTokenSource? _debounceCts;
    private readonly GeneratorRunCache _generatorRunCache = new();
    private readonly FindHitCache _findHitCache = new();
    private readonly XamlUsageIndexCache _xamlUsageCache = new();
    private static readonly TimeSpan BackgroundWarmIdleInterval = TimeSpan.FromMilliseconds(250);
    private CancellationTokenSource? _warmCts;
    private long _lastWorkspaceQuery;
    private long _generation;
    private CompilationLru _compilationLru;
    private readonly TrustedRoots _trustedRoots;
    private readonly GeneratorQueryService? _generators;
    private readonly IAuditLogger? _audit;
    private readonly IXamlUsageSource? _xamlUsageSource;
    private FSharpWorkspaceSnapshot? _fsharpSnapshot;
    private Solution? _publishedSolution;
    private volatile bool _disposed;

    public WorkspaceHost(
        ISolutionLoader loader,
        WorkspaceHostOptions options,
        TrustedRoots trustedRoots,
        GeneratorQueryService? generators = null,
        IAuditLogger? auditLogger = null,
        RoslynLanguageAdapter? roslynAdapter = null,
        IXamlUsageSource? xamlUsageSource = null)
    {
        _loader = loader;
        _options = options;
        _trustedRoots = trustedRoots ?? throw new ArgumentNullException(nameof(trustedRoots));
        _generators = generators;
        _audit = auditLogger;
        _xamlUsageSource = xamlUsageSource;
        // Optional ADR-0006 seam for generation triggers (issue #524): wiring it
        // here rather than in LanguageAdapters keeps the XamlUsageIndex →
        // LanguageAdapters → RoslynLanguageAdapter graph acyclic.
        if (roslynAdapter is not null)
        {
            roslynAdapter.XamlUsageSource = xamlUsageSource;
        }
        _compilationLru = new CompilationLru(_options.CompilationLruCapacity);
        if (_options.FileWatcher is not null)
        {
            _watcher = _options.FileWatcher;
            _ownsWatcher = false;
        }
        else
        {
            _watcher = new FileSystemWorkspaceWatcher();
            _ownsWatcher = true;
        }
    }

    public WriteSuppression WriteSuppression => _options.WriteSuppression;

    public long Generation
    {
        get
        {
            lock (_gate)
            {
                return _generation;
            }
        }
    }

    public bool PathExists(string path) => File.Exists(path);

    public long CurrentEpoch
    {
        get
        {
            lock (_gate)
            {
                return _epoch;
            }
        }
    }

    public WorkspaceStatusDto BeginOpen(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        lock (_openGate)
        {
            return BeginOpenCore(path);
        }
    }

    private WorkspaceStatusDto BeginOpenCore(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        StopWatcher();

        CancellationTokenSource? oldCts;
        CancellationTokenSource cts;
        string openedPath;
        long generation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            CancelWarmUnlocked();
            oldCts = _loadCts;
            _generation++;
            generation = _generation;
            _openedPath = Path.GetFullPath(path);
            _phase = "loading";
            _publishedSolution = null;
            _completedUnits = 0;
            _totalUnits = 1;
            _error = null;
            _errorCode = null;
            _warnings = [];
            _estimatedRemainingMs = 0;
            _elapsed.Restart();
            cts = new CancellationTokenSource();
            _loadCts = cts;
            openedPath = _openedPath;
            // Do not await a previous load here: StartWatcher can raise FileSystemWatcher
            // events on this thread (Windows). Awaiting that in-flight task deadlocks.
            // Loads are already serialized by _loadMutex; DisposeAsync re-joins _loadTask.
            _loadTask = Task.Run(() => RunLoadAsync(openedPath, cts, generation));
        }

        try
        {
            oldCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        return GetStatus();
    }

    private void BeginOpenIfCurrent(string path, long generation, LoadedSolution? expectedLoaded)
    {
        lock (_openGate)
        {
            lock (_gate)
            {
                if (_disposed || _generation != generation || !PathPolicy.Comparer.Equals(_openedPath, path)
                    || (expectedLoaded is not null && (_phase != "ready" || !ReferenceEquals(_loaded, expectedLoaded))))
                {
                    return;
                }
            }

            BeginOpenCore(path);
        }
    }

    public WorkspaceStatusDto GetStatus()
    {
        lock (_gate)
        {
            return BuildStatusUnlocked();
        }
    }

    public bool TryGetReadySession(out IWorkspaceSession? session)
    {
        var ready = TryGetReadyWorkspaceSession(out var snapshot);
        session = snapshot;
        return ready;
    }

    internal bool TryGetReadyWorkspaceSession(out WorkspaceSession? session)
    {
        lock (_gate)
        {
            if (_phase != "ready" || _loaded is null)
            {
                session = null;
                return false;
            }

            Volatile.Write(ref _lastWorkspaceQuery, Stopwatch.GetTimestamp());
            session = new WorkspaceSession(
                _loaded,
                _epoch,
                fsharpSnapshot: _fsharpSnapshot,
                generatorRunCache: _generatorRunCache,
                compilationLru: _compilationLru,
                findHitCache: _findHitCache,
                xamlUsageCache: _xamlUsageCache,
                xamlUsageSource: _xamlUsageSource,
                solution: _publishedSolution);
            return true;
        }
    }

    private void AdvanceEpochUnlocked()
    {
        _epoch++;
        _generatorRunCache.Clear();
        _findHitCache.AdvanceTo(_epoch);
        _xamlUsageCache.AdvanceTo(_epoch);
        _generators?.DiscardListCacheExceptEpoch(_epoch);
        CancelWarmUnlocked();
        // Replace the instance so in-flight sessions keep the previous epoch's compilations.
        _compilationLru = new CompilationLru(_options.CompilationLruCapacity);
        // In-place advances publish the new F# snapshot in the same gate section.
        // Load still captures before phase becomes ready. Disk I/O stays outside _gate.
    }

    private (bool Valid, bool Committed, long Epoch, IReadOnlyList<string> FSharpChanges) CommitSnapshot(
        LoadedSolution loaded,
        long baseEpoch,
        Solution candidate,
        FSharpWorkspaceSnapshot? previous,
        bool captureFSharp,
        bool force = false,
        CancellationToken ct = default,
        bool requireWorkspaceBase = false,
        Func<bool>? beforePublication = null)
    {
        ct.ThrowIfCancellationRequested();
        var snap = captureFSharp
            ? WorkspaceSession.CaptureFSharpSnapshot(candidate, baseEpoch + 1, _trustedRoots, ct)
            : new FSharpWorkspaceSnapshot(baseEpoch + 1, previous?.Projects ?? [], previous?.ProjectOutputs);
        var fsharpChanges = ChangedFSharpPaths(previous, snap, ct);
        if (!force && ReferenceEquals(candidate, loaded.Solution) && fsharpChanges.Count == 0)
        {
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                return (_phase == "ready" && ReferenceEquals(_loaded, loaded) && _epoch == baseEpoch,
                    false, _epoch, fsharpChanges);
            }
        }

        var analyzerPlan = loaded.PlanAnalyzerReferenceRefresh(AnalyzerReadAllowance());
        _options.BeforeFSharpSnapshotCommitForTests?.Invoke();
        if (beforePublication is not null && !beforePublication())
        {
            lock (_gate)
            {
                return (false, false, _epoch, fsharpChanges);
            }
        }
        lock (_gate)
        {
            if (_phase != "ready" || !ReferenceEquals(_loaded, loaded) || _epoch != baseEpoch
                || (requireWorkspaceBase && !loaded.IsWorkspaceBaseCurrent))
            {
                return (false, false, _epoch, fsharpChanges);
            }

            ct.ThrowIfCancellationRequested();
            loaded.PublishTextChanges(candidate);
            if (analyzerPlan is not null)
            {
                loaded.ApplyAnalyzerReferenceRefresh(analyzerPlan);
            }

            AdvanceEpochUnlocked();
            _fsharpSnapshot = snap;
            _publishedSolution = loaded.Solution;
            return (true, true, _epoch, fsharpChanges);
        }
    }

    private static IReadOnlyList<string> ChangedFSharpPaths(
        FSharpWorkspaceSnapshot? previous, FSharpWorkspaceSnapshot current, CancellationToken ct)
    {
        static Dictionary<string, Dictionary<string, string>> Index(FSharpWorkspaceSnapshot? snapshot, CancellationToken token)
        {
            var projects = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            foreach (var project in snapshot?.Projects ?? [])
            {
                token.ThrowIfCancellationRequested();
                var documents = new Dictionary<string, string>(PathPolicy.Comparer);
                foreach (var document in project.Documents)
                {
                    token.ThrowIfCancellationRequested();
                    documents[document.Path] = document.Text;
                }
                projects[project.ProjectId] = documents;
            }
            return projects;
        }

        var oldProjects = Index(previous, ct);
        var newProjects = Index(current, ct);
        var changed = new HashSet<string>(PathPolicy.Comparer);
        foreach (var projectId in oldProjects.Keys.Concat(newProjects.Keys).Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            oldProjects.TryGetValue(projectId, out var oldDocuments);
            newProjects.TryGetValue(projectId, out var newDocuments);
            foreach (var path in (oldDocuments?.Keys.AsEnumerable() ?? Enumerable.Empty<string>())
                         .Concat(newDocuments?.Keys.AsEnumerable() ?? Enumerable.Empty<string>()).Distinct(PathPolicy.Comparer))
            {
                ct.ThrowIfCancellationRequested();
                string? oldText = null;
                string? newText = null;
                var hadOld = oldDocuments is not null && oldDocuments.TryGetValue(path, out oldText);
                var hasNew = newDocuments is not null && newDocuments.TryGetValue(path, out newText);
                if (!hadOld || !hasNew || !string.Equals(oldText, newText, StringComparison.Ordinal))
                {
                    changed.Add(path);
                }
            }
        }
        return changed.ToArray();
    }

    /// <summary>
    /// Read gate for analyzer bytes (issue #549): the same trusted ∪ toolchain roots the
    /// graph gate already vetted for analyzer paths.
    /// </summary>
    private Func<string, bool> AnalyzerReadAllowance()
    {
        var toolchainRoots = ToolchainRoots.Discover();
        return path => _trustedRoots.Contains(path) || toolchainRoots.Contains(path);
    }

    private void CaptureFSharpOutsideGate(bool initialLoad = false)
    {
        LoadedSolution? loaded;
        long epoch;
        lock (_gate)
        {
            loaded = _loaded;
            epoch = _epoch;
        }

        var snap = loaded is null
            ? null
            : WorkspaceSession.CaptureFSharpSnapshot(
                loaded.Solution, epoch, _trustedRoots, initialLoad ? loaded.InitialFSharpDefines : null);

        _options.BeforeFSharpSnapshotCommitForTests?.Invoke();

        lock (_gate)
        {
            if (_epoch == epoch && ReferenceEquals(_loaded, loaded))
            {
                _fsharpSnapshot = snap;
            }
        }
    }

    public WorkspaceEditOutcome<long> WriteDeclaredPaths(
        IReadOnlyList<WorkspaceEditDocument> documents,
        long expectedEpoch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        cancellationToken.ThrowIfCancellationRequested();
        _options.BeforeWriteLockForTests?.Invoke();
        if (!TryEnterWriteLock(cancellationToken))
        {
            return WriteNotReady();
        }

        try
        {
            return WriteDeclaredPathsUnlocked(documents, expectedEpoch, cancellationToken);
        }
        finally
        {
            ReleaseWriteLock();
        }
    }

    private sealed record PreparedWrite(
        WorkspaceEditDocument Document, string FinalPath, byte[] Expected, byte[] Replacement);

    private WorkspaceEditOutcome<long> WriteDeclaredPathsUnlocked(
        IReadOnlyList<WorkspaceEditDocument> documents, long expectedEpoch, CancellationToken cancellationToken)
    {
        LoadedSolution loaded;
        Solution candidate;
        FSharpWorkspaceSnapshot? fsharp;
        lock (_gate)
        {
            if (_phase != "ready" || _loaded is null)
            {
                return FailWrite(
                    PolicyErrorCodes.WorkspaceNotReady,
                    "Workspace is not ready; apply did not write.",
                    "Call workspace_status until ready, then preview and apply again.");
            }

            if (_epoch != expectedEpoch)
            {
                return FailWrite(
                    PolicyErrorCodes.PreviewEpochMismatch,
                    "The preview is bound to a previous workspace Epoch.",
                    "Call the matching preview tool again on the current snapshot.");
            }

            loaded = _loaded;
            candidate = loaded.Solution;
            fsharp = _fsharpSnapshot;
        }

        var prepared = new List<PreparedWrite>(documents.Count);
        foreach (var document in documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_trustedRoots.Contains(document.Path))
            {
                return FailWrite(
                    PolicyErrorCodes.PathOutsideTrustedRoots,
                    "A preview document is outside trusted roots; nothing was written.",
                    "Re-open the workspace under a trusted root that contains every preview path.",
                    document.Path);
            }

            if (!TryReadSnapshotText(loaded, fsharp, document.Path, cancellationToken, out var snapshotText)
                || !File.Exists(document.Path))
            {
                return FailWrite(
                    PolicyErrorCodes.PreviewTargetMissing,
                    "A preview document is not in the ready workspace; nothing was written.",
                    "Call the matching preview tool again on the current snapshot.");
            }

            string finalPath;
            try
            {
                finalPath = PathPolicy.Normalize(document.Path);
            }
            catch (Exception ex) when (ex is PathPolicyException or ArgumentException)
            {
                return FailWrite(
                    PolicyErrorCodes.PathOutsideTrustedRoots,
                    "A preview document path could not be canonicalized; nothing was written.",
                    "Call the matching preview tool again on the current snapshot under a trusted root.",
                    document.Path);
            }

            if (!_trustedRoots.ContainsNormalized(finalPath))
            {
                return FailWrite(
                    PolicyErrorCodes.PathOutsideTrustedRoots,
                    "A preview document resolves outside trusted roots; nothing was written.",
                    "Re-open the workspace under a trusted root that contains every preview path.",
                    finalPath);
            }

            byte[] raw;
            string diskText;
            Encoding encoding;
            try
            {
                raw = File.ReadAllBytes(finalPath);
                if (!FileTextCodec.TryReadLossless(raw, out diskText, out encoding))
                {
                    return FailWrite(
                        PolicyErrorCodes.SourceEncodingRefused,
                        "A preview document has no BOM and is not valid UTF-8; nothing was written.",
                        "Save the file as UTF-8, or as UTF-8 or UTF-16 with a BOM, then preview again.");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return FailWrite(
                    PolicyErrorCodes.WorkspaceEditApplyFailed,
                    "A preview document could not be read: " + ex.Message,
                    "Retry apply with the same previewId, or preview again if the disk changed.");
            }

            if (!string.Equals(snapshotText, document.OldText, StringComparison.Ordinal)
                || !string.Equals(diskText, document.OldText, StringComparison.Ordinal))
            {
                return FailWrite(
                    PolicyErrorCodes.PreviewTextMismatch,
                    "A preview document no longer matches OldText; nothing was written.",
                    "Call the matching preview tool again on the current snapshot.");
            }

            byte[] replacement;
            try
            {
                replacement = FileTextCodec.Encode(document.NewText, encoding);
            }
            catch (EncoderFallbackException)
            {
                return FailWrite(
                    PolicyErrorCodes.SourceEncodingRefused,
                    "A preview document cannot be encoded without loss; nothing was written.",
                    "Save the file as UTF-8, or as UTF-8 or UTF-16 with a BOM, then preview again.");
            }

            candidate = loaded.WithTrackedText(candidate, document.Path, SourceText.From(document.NewText));
            prepared.Add(new PreparedWrite(document, finalPath, raw, replacement));
        }

        var paths = prepared.Select(static r => r.FinalPath).ToArray();
        var written = new List<PreparedWrite>(prepared.Count);
        var uncertain = new List<string>(prepared.Count);
        WorkspaceEditOutcome<long>? failure = null;
        string? conflict = null;
        using (_options.WriteSuppression.Suppress(paths))
        {
            try
            {
                foreach (var item in prepared)
                {
                    if (written.Count == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    _options.BeforeApplyFinalPathGate?.Invoke();
                    if (written.Count == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    var finalPath = PathPolicy.Normalize(item.Document.Path);
                    if (!_trustedRoots.ContainsNormalized(finalPath)
                        || !PathPolicy.Comparer.Equals(finalPath, item.FinalPath))
                    {
                        failure = FailWrite(
                            PolicyErrorCodes.PathOutsideTrustedRoots,
                            "A preview document resolves outside trusted roots; nothing was written.",
                            "Re-open the workspace under a trusted root that contains every preview path.",
                            finalPath);
                        break;
                    }

                    using var stream = new FileStream(finalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                    var result = FileTextCodec.CompareAndWrite(stream, item.Expected, item.Replacement,
                        written.Count == 0 ? cancellationToken : CancellationToken.None);
                    if (!result.Matched)
                    {
                        conflict = item.Document.Path;
                        failure = FailWrite(
                            PolicyErrorCodes.PreviewTextMismatch,
                            "A preview document no longer matches OldText; nothing was written.",
                            "Call the matching preview tool again on the current snapshot.");
                        break;
                    }
                    if (result.Uncertain)
                    {
                        uncertain.Add(item.FinalPath);
                    }
                    if (!result.Written)
                    {
                        failure = FailWrite(
                            PolicyErrorCodes.WorkspaceEditApplyFailed,
                            "Apply failed while writing preview documents: " + result.Error?.Message,
                            "Retry apply with the same previewId, or preview again if the disk changed.");
                        break;
                    }
                    written.Add(item);
                }
            }
            catch (OperationCanceledException) when (written.Count == 0 && uncertain.Count == 0)
            {
                throw;
            }
            catch (PathPolicyException)
            {
                failure = FailWrite(
                    PolicyErrorCodes.PathOutsideTrustedRoots,
                    "A preview document path could not be canonicalized; nothing was written.",
                    "Call the matching preview tool again on the current snapshot under a trusted root.");
            }
            catch (Exception ex)
            {
                failure = FailWrite(
                    PolicyErrorCodes.WorkspaceEditApplyFailed,
                    "Apply failed while writing preview documents: " + ex.Message,
                    "Retry apply with the same previewId, or preview again if the disk changed.");
            }

            bool VerifyWrittenPaths()
            {
                try
                {
                    foreach (var item in written)
                    {
                        var path = PathPolicy.Normalize(item.Document.Path);
                        if (!_trustedRoots.ContainsNormalized(path)
                            || !PathPolicy.Comparer.Equals(path, item.FinalPath)
                            || !File.ReadAllBytes(path).AsSpan().SequenceEqual(item.Replacement))
                        {
                            conflict = item.Document.Path;
                            failure = FailWrite(
                                PolicyErrorCodes.PreviewTextMismatch,
                                "A preview document no longer matches the applied text.",
                                "Call the matching preview tool again on the current snapshot.");
                            return false;
                        }
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    failure = FailWrite(
                        PolicyErrorCodes.WorkspaceEditApplyFailed,
                        "Apply failed while verifying preview documents: " + ex.Message,
                        "Retry apply with the same previewId, or preview again if the disk changed.");
                    return false;
                }
            }

            if (failure is null)
            {
                bool workspaceCurrent;
                bool baseCurrent;
                lock (_gate)
                {
                    workspaceCurrent = _phase == "ready" && ReferenceEquals(_loaded, loaded) && _epoch == expectedEpoch;
                    baseCurrent = workspaceCurrent && loaded.IsWorkspaceBaseCurrent;
                }
                if (!workspaceCurrent)
                {
                    failure = FailWrite(
                        PolicyErrorCodes.PreviewEpochMismatch,
                        "Workspace epoch changed before apply could commit; disk was rolled back.",
                        "Call the matching preview tool again on the current snapshot.");
                }
                else if (!baseCurrent)
                {
                    failure = FailWrite(
                        PolicyErrorCodes.PreviewTargetMissing,
                        "A preview document is not in the ready workspace; disk was rolled back.",
                        "Call the matching preview tool again on the current snapshot.");
                }
                else
                {
                    if (written.Count == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    try
                    {
                        var commit = CommitSnapshot(loaded, expectedEpoch, candidate, fsharp,
                            captureFSharp: true, force: true,
                            ct: written.Count == 0 ? cancellationToken : CancellationToken.None,
                            requireWorkspaceBase: true,
                            beforePublication: VerifyWrittenPaths);
                        if (commit.Valid && commit.Committed)
                        {
                            return new WorkspaceEditOutcome<long>(commit.Epoch, null);
                        }

                        lock (_gate)
                        {
                            workspaceCurrent = _phase == "ready" && ReferenceEquals(_loaded, loaded) && _epoch == expectedEpoch;
                            baseCurrent = workspaceCurrent && loaded.IsWorkspaceBaseCurrent;
                        }
                        failure ??= FailWrite(
                                !workspaceCurrent || baseCurrent ? PolicyErrorCodes.PreviewEpochMismatch : PolicyErrorCodes.PreviewTargetMissing,
                                !workspaceCurrent || baseCurrent
                                    ? "Workspace epoch changed before apply could commit; disk was rolled back."
                                    : "A preview document is not in the ready workspace; disk was rolled back.",
                                "Call the matching preview tool again on the current snapshot.");
                    }
                    catch (OperationCanceledException) when (written.Count == 0)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        lock (_gate)
                        {
                            workspaceCurrent = _phase == "ready" && ReferenceEquals(_loaded, loaded) && _epoch == expectedEpoch;
                        }
                        failure = workspaceCurrent
                            ? FailWrite(
                                PolicyErrorCodes.WorkspaceEditApplyFailed,
                                "Apply failed while publishing the workspace snapshot: " + ex.Message,
                                "Retry apply with the same previewId, or preview again if the disk changed.")
                            : FailWrite(
                                PolicyErrorCodes.PreviewEpochMismatch,
                                "Workspace epoch changed before apply could commit; disk was rolled back.",
                                "Call the matching preview tool again on the current snapshot.");
                    }

                }
            }

            uncertain.AddRange(RollbackWrites(written));
        }

        if (uncertain.Count > 0)
        {
            return RollbackIncomplete(loaded, expectedEpoch, uncertain);
        }

        if (conflict is not null)
        {
            var path = TryNormalize(conflict);
            if (path is not null && _trustedRoots.ContainsNormalized(path)
                && prepared.Any(item => PathPolicy.Comparer.Equals(item.FinalPath, path)))
            {
                ApplyChangedSourceTexts(loaded, expectedEpoch, fsharp, [path]);
            }
        }
        return failure!.Value;
    }

    private static WorkspaceEditOutcome<long> FailWrite(
        string error,
        string message,
        string suggested,
        string? deniedPath = null)
    {
        var outcome = new WorkspaceEditOutcome<long>(
            0,
            new PolicyErrorDto
            {
                Error = error,
                Message = message,
                SuggestedAction = suggested
            });
        return deniedPath is null ? outcome : outcome with { DeniedPath = deniedPath };
    }

    private static bool TryReadSnapshotText(
        LoadedSolution loaded,
        FSharpWorkspaceSnapshot? fsharp,
        string path,
        CancellationToken cancellationToken,
        out string text)
    {
        if (loaded.TryGetDocumentId(path, out var documentId))
        {
            // The path index covers regular and AdditionalDocuments alike
            // (registered XAML lives in the latter).
            var document = (TextDocument?)loaded.Solution.GetDocument(documentId)
                ?? loaded.Solution.GetAdditionalDocument(documentId);
            if (document is not null)
            {
                text = document.GetTextAsync(cancellationToken).GetAwaiter().GetResult().ToString();
                return true;
            }
        }

        return TryReadFSharpSnapshotText(fsharp, path, out text);
    }

    private static bool TryReadFSharpSnapshotText(FSharpWorkspaceSnapshot? fsharp, string path, out string text)
    {
        text = string.Empty;
        if (fsharp is null || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        foreach (var project in fsharp.Projects)
        {
            foreach (var document in project.Documents)
            {
                if (SameSnapshotPath(document.Path, path))
                {
                    text = document.Text;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool SameSnapshotPath(string left, string right)
    {
        if (PathPolicy.Comparer.Equals(left, right))
        {
            return true;
        }

        try
        {
            return PathPolicy.Comparer.Equals(
                PathPolicy.Normalize(left),
                PathPolicy.Normalize(right));
        }
        catch (Exception ex) when (ex is PathPolicyException or ArgumentException)
        {
            return false;
        }
    }

    private IReadOnlyList<string> RollbackWrites(IReadOnlyList<PreparedWrite> writes)
    {
        var affected = new List<string>();
        for (var i = writes.Count - 1; i >= 0; i--)
        {
            var item = writes[i];
            try
            {
                _options.BeforeRollbackWrite?.Invoke();
                var path = PathPolicy.Normalize(item.Document.Path);
                if (!_trustedRoots.ContainsNormalized(path) || !PathPolicy.Comparer.Equals(path, item.FinalPath))
                {
                    affected.Add(item.FinalPath);
                    continue;
                }
                using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                var result = FileTextCodec.CompareAndWrite(stream, item.Replacement, item.Expected);
                if (!result.Written && (result.Observed is null || !result.Observed.AsSpan().SequenceEqual(item.Expected)))
                {
                    affected.Add(item.FinalPath);
                }
            }
            catch (Exception)
            {
                affected.Add(item.FinalPath);
            }
        }
        return affected;
    }

    private WorkspaceEditOutcome<long> RollbackIncomplete(LoadedSolution loaded, long epoch, IReadOnlyList<string> affected)
    {
        const string message = "Workspace Edit rollback was incomplete; workspace must be reopened.";
        lock (_gate)
        {
            if (_phase == "ready" && ReferenceEquals(_loaded, loaded) && _epoch == epoch)
            {
                AdvanceEpochUnlocked();
                _publishedSolution = null;
                _phase = "failed";
                _errorCode = PolicyErrorCodes.WorkspaceEditRollbackIncomplete;
                _error = message;
            }
        }
        return new WorkspaceEditOutcome<long>(0, new PolicyErrorDto
        {
            Error = PolicyErrorCodes.WorkspaceEditRollbackIncomplete,
            Message = message,
            SuggestedAction = "Inspect affected files, reopen the workspace, and preview again.",
            AffectedPaths = affected.Distinct(PathPolicy.Comparer).ToArray()
        });
    }

    /// <summary>
    /// Drift fallback (ADR-0002): compare disk vs workspace; repair source mismatches; bump epoch when repaired.
    /// Disk I/O runs outside <c>_gate</c>; mutations are serialized under the gate.
    /// </summary>
    public WorkspaceCheckDriftResultDto CheckDrift(CancellationToken ct = default)
    {
        if (!TryEnterWriteLock(ct))
        {
            return DriftNotReady();
        }

        try
        {
            return CheckDriftWhileWriteLocked(ct);
        }
        finally
        {
            ReleaseWriteLock();
        }
    }

    private WorkspaceCheckDriftResultDto CheckDriftWhileWriteLocked(CancellationToken ct)
    {
        LoadedSolution loaded;
        string? openedPath;
        long baseEpoch;
        FSharpWorkspaceSnapshot? previousFs;
        lock (_gate)
        {
            if (_phase != "ready" || _loaded is null)
            {
                return new WorkspaceCheckDriftResultDto
                {
                    Epoch = _epoch,
                    Drifted = [],
                    SuggestedAction =
                        "Call workspace_status until phase is ready, then retry workspace_check_drift."
                };
            }

            loaded = _loaded;
            openedPath = _openedPath;
            baseEpoch = _epoch;
            previousFs = _fsharpSnapshot;
        }

        var extras = loaded.TrackedProjectFilePaths
            .Concat(openedPath is null ? [] : [openedPath])
            .Distinct(PathPolicy.Comparer)
            .ToArray();

        // Drift DETECTION reads the same paths the load gate admits (trusted roots ∪
        // toolchain roots — ADR-0004 Amendment 10): a toolchain-root document (e.g. a
        // package-injected _content/*.cs) is a legitimate read-only graph member, so a
        // disk divergence is reported as ContentMismatch/MissingOnDisk, not as a false
        // OutsideTrustedRoots alarm. Repair is a different category: the repair-text
        // read below stays trusted-roots-only, so toolchain documents are never
        // Repaired — the remedy is workspace_open, which re-runs MSBuild.
        var toolchainRoots = ToolchainRoots.Discover();
        // Drift indexes canonical paths and re-resolves each document's current target
        // immediately before reading it. The allowance only needs a prefix check.
        var detected = loaded.DetectDrift(
            extras,
            path => _trustedRoots.ContainsNormalized(path) || toolchainRoots.ContainsNormalized(path), ct);

        var repairTexts = new Dictionary<string, string>(PathPolicy.Comparer);
        foreach (var drift in detected)
        {
            ct.ThrowIfCancellationRequested();
            if (drift.Kind == "ContentMismatch"
                && LoadedSolution.IsSourceFile(drift.Path)
                && LoadedSolution.TryReadTrustedDiskText(drift.Path, _trustedRoots, out var diskText))
            {
                var key = TryNormalize(drift.Path);
                if (key is not null)
                {
                    repairTexts[key] = diskText;
                }
            }
        }

        _options.BeforeDriftRepairForTests?.Invoke();
        ct.ThrowIfCancellationRequested();

        var plan = loaded.PlanSourceRepairs(detected, repairTexts, ct);
        var commit = CommitSnapshot(loaded, baseEpoch, plan.Solution, previousFs,
            captureFSharp: true, ct: ct);
        if (!commit.Valid)
        {
            return new WorkspaceCheckDriftResultDto
            {
                Epoch = commit.Epoch,
                Drifted = detected.Select(ToDto).ToArray(),
                SuggestedAction =
                    "Workspace changed during drift check; call workspace_check_drift again."
            };
        }

        var drifts = plan.Drifts.ToList();
        if (commit.Committed)
        {
            foreach (var path in commit.FSharpChanges)
            {
                if (!drifts.Any(d => PathPolicy.Comparer.Equals(d.Path, path)))
                {
                    drifts.Add(new DocumentDrift(path, "ContentMismatchRepaired", Repaired: true));
                }
            }
        }

        var projectDrift = drifts.Any(d =>
            !d.Repaired && (d.Kind is "ProjectFileChanged" || LoadedSolution.IsProjectOrSolutionFile(d.Path)
                || (d.Kind == "MissingOnDisk" && LoadedSolution.IsSourceFile(d.Path))));

        var suggested = drifts.Count == 0
            ? "Workspace matches disk for tracked documents."
            : drifts.Any(static d => d.Repaired) && !projectDrift
                ? "Source drifts were repaired and the workspace epoch advanced; retry queries without stale cursors."
                : projectDrift
                    ? "Project, solution, or tracked source files drifted; call workspace_open on the same path to fully reload."
                    : "Inspect drifted paths; source mismatches that could not be repaired may need workspace_open.";

        return new WorkspaceCheckDriftResultDto
        {
            Epoch = commit.Epoch,
            Drifted = drifts.Select(ToDto).ToArray(),
            SuggestedAction = suggested
        };
    }

    /// <summary>
    /// Applies a batch of changed paths (debounce flush / tests). Disk reads happen outside the gate.
    /// </summary>
    public void ApplyChangedPaths(IEnumerable<string> paths)
    {
        if (_disposed)
        {
            return;
        }

        var filtered = paths
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Where(_trustedRoots.Contains)
            .Select(TryNormalize)
            .Where(static p => p is not null)
            .Cast<string>()
            .Where(p => LoadedSolution.IsWatchedFile(p))
            .Where(p => !_options.WriteSuppression.IsSuppressed(p))
            .Distinct(PathPolicy.Comparer)
            .ToArray();

        if (filtered.Length == 0)
        {
            return;
        }

        Interlocked.Increment(ref _applyChangedPathsWaiting);
        var acquired = false;
        try
        {
            acquired = TryEnterWriteLock();
        }
        finally
        {
            Interlocked.Decrement(ref _applyChangedPathsWaiting);
        }

        if (!acquired)
        {
            return;
        }

        string? reopen = null;
        long generation = 0;
        LoadedSolution? expectedLoaded = null;
        try
        {
            if (!_disposed)
            {
                LoadedSolution? loaded;
                long epoch;
                FSharpWorkspaceSnapshot? previous;
                lock (_gate)
                {
                    loaded = _phase == "ready" ? _loaded : null;
                    epoch = _epoch;
                    previous = _fsharpSnapshot;
                    generation = _generation;
                    reopen = _openedPath;
                }

                if (filtered.Any(LoadedSolution.IsProjectOrSolutionFile))
                {
                    expectedLoaded = null;
                }
                else if (loaded is not null && filtered.Any(path => IsCompileMembershipChange(loaded, path)))
                {
                    expectedLoaded = loaded;
                }
                else
                {
                    reopen = null;
                    if (loaded is not null)
                    {
                        ApplyChangedSourceTexts(loaded, epoch, previous, filtered);
                    }
                }
            }
        }
        finally
        {
            ReleaseWriteLock();
        }

        if (reopen is not null)
        {
            try
            {
                BeginOpenIfCurrent(reopen, generation, expectedLoaded);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static bool IsCompileMembershipChange(LoadedSolution loaded, string path)
    {
        var extension = Path.GetExtension(path);
        var language = extension.Equals(".cs", StringComparison.OrdinalIgnoreCase)
            ? LanguageNames.CSharp
            : extension.Equals(".vb", StringComparison.OrdinalIgnoreCase)
                ? LanguageNames.VisualBasic
                : null;
        if (language is null)
        {
            return false;
        }

        if (loaded.TryGetDocumentId(path, out var id))
        {
            var document = loaded.Solution.GetDocument(id);
            return document is not null && document.Project.Language == language
                && !IsBuildOutputPath(document.Project, path) && !File.Exists(path);
        }

        if (!File.Exists(path))
        {
            return false;
        }

        return loaded.Solution.Projects.Any(project =>
            project.Language == language && IsUnderProjectDirectory(project, path) && !IsBuildOutputPath(project, path));
    }

    private static bool IsUnderProjectDirectory(Project project, string path)
    {
        var directory = project.FilePath is null ? null : Path.GetDirectoryName(project.FilePath);
        var normalized = directory is null ? null : TryNormalize(directory);
        return normalized is not null && PathPolicy.IsUnderRoot(path, normalized);
    }

    private static bool IsBuildOutputPath(Project project, string path)
    {
        var directory = project.FilePath is null ? null : Path.GetDirectoryName(project.FilePath);
        var normalized = directory is null ? null : TryNormalize(directory);
        if (normalized is null || !PathPolicy.IsUnderRoot(path, normalized))
        {
            return false;
        }

        return Path.GetRelativePath(normalized, path)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || part.Equals("obj", StringComparison.OrdinalIgnoreCase));
    }

    private void ApplyChangedSourceTexts(
        LoadedSolution loaded, long epoch, FSharpWorkspaceSnapshot? previous, string[] filtered)
    {
        var candidate = loaded.Solution;
        foreach (var path in filtered)
        {
            if (LoadedSolution.TryReadTrustedDiskText(path, _trustedRoots, out var diskText))
            {
                candidate = loaded.WithTrackedText(candidate, path, SourceText.From(diskText));
            }
        }

        var fsharpPath = filtered.Any(path =>
            path.EndsWith(".fs", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".fsi", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".fsx", StringComparison.OrdinalIgnoreCase));
        if (!ReferenceEquals(candidate, loaded.Solution) || fsharpPath)
        {
            CommitSnapshot(loaded, epoch, candidate, previous, captureFSharp: true);
        }
    }

    private static DriftItemDto ToDto(DocumentDrift d) => new()
    {
        Path = d.Path,
        Kind = d.Kind,
        Repaired = d.Repaired
    };

    private void OnWatcherPathsChanged(IReadOnlyList<string> paths)
    {
        if (_disposed)
        {
            return;
        }

        string[]? syncBatch = null;

        lock (_debounceGate)
        {
            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                if (!LoadedSolution.IsWatchedFile(path))
                {
                    continue;
                }

                if (_options.WriteSuppression.IsSuppressed(path))
                {
                    continue;
                }

                var normalized = TryNormalize(path);
                if (normalized is null || !_trustedRoots.ContainsNormalized(normalized))
                {
                    continue;
                }

                _pendingPaths.Add(normalized);
            }

            if (_pendingPaths.Count == 0)
            {
                return;
            }

            // Zero debounce: apply synchronously for deterministic tests.
            if (_options.Debounce <= TimeSpan.Zero)
            {
                syncBatch = _pendingPaths.ToArray();
                _pendingPaths.Clear();
            }
            else
            {
                _debounceCts?.Cancel();
                _debounceCts?.Dispose();
                _debounceCts = new CancellationTokenSource();
                var token = _debounceCts.Token;
                var delay = _options.Debounce;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(delay, _options.TimeProvider, token).ConfigureAwait(false);

                        string[] batch;
                        lock (_debounceGate)
                        {
                            batch = _pendingPaths.ToArray();
                            _pendingPaths.Clear();
                        }

                        if (batch.Length > 0)
                        {
                            ApplyChangedPaths(batch);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // superseded by a newer debounce window
                    }
                }, CancellationToken.None);
            }
        }

        if (syncBatch is { Length: > 0 })
        {
            ApplyChangedPaths(syncBatch);
        }
    }

    private async Task RunLoadAsync(string path, CancellationTokenSource cts, long generation)
    {
        var ct = cts.Token;
        var acquired = false;
        try
        {
            await _loadMutex.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            ct.ThrowIfCancellationRequested();

            // Dispose previous loaded workspace after acquiring the mutex.
            LoadedSolution? previous;
            lock (_gate)
            {
                if (generation != _generation)
                {
                    return;
                }

                previous = _loaded;
                _loaded = null;
            }

            if (previous is not null)
            {
                await previous.DisposeAsync().ConfigureAwait(false);
            }

            var progress = new Progress<LoadProgress>(p =>
            {
                lock (_gate)
                {
                    if (_phase is not "loading" || generation != _generation)
                    {
                        return;
                    }

                    _completedUnits = p.CompletedUnits;
                    _totalUnits = Math.Max(1, p.TotalUnits);
                    UpdateEstimateUnlocked();
                }
            });

            var loaded = await _loader.OpenAsync(path, progress, ct).ConfigureAwait(false);

            // The built-in loader has already checked the graph before reading analyzer metadata.
            // Check it here when the loader did not validate it against the host's roots.
            if (_loader is not MsBuildSolutionLoader msBuildLoader || !msBuildLoader.ValidatesGraphFor(_trustedRoots))
            {
                await MsBuildSolutionLoader.EnsureGraphOrDisposeAsync(loaded, _trustedRoots).ConfigureAwait(false);
            }

            // Issue #549: MSBuildWorkspace hands out lazy AnalyzerFileReference instances
            // whose loader memory-maps (and locks) the analyzer DLL the first time
            // analyzers or generators materialize. After the graph gate has vetted every
            // analyzer path, swap them for byte-loaded references — the DLL can be
            // overwritten by a user-side build mid-session; snapshot publication refreshes
            // the bytes. Best-effort: failure keeps the original references.
            try
            {
                loaded.ConvertToNonLockingAnalyzerReferences(AnalyzerReadAllowance());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                loaded.AddWarning(
                    "Analyzer references could not be switched to non-locking byte loads: "
                    + ex.Message
                    + " Analyzer DLLs may stay locked for the session and rebuilt analyzers will not be picked up.");
            }

            var committed = false;
            lock (_gate)
            {
                if (ct.IsCancellationRequested || generation != _generation)
                {
                    if (generation == _generation)
                    {
                        _phase = "cancelled";
                        _elapsed.Stop();
                        _estimatedRemainingMs = 0;
                    }
                }
                else
                {
                    _loaded = loaded;
                    _warnings = loaded.Warnings;
                    _completedUnits = Math.Max(_completedUnits, loaded.Solution.ProjectIds.Count);
                    _totalUnits = Math.Max(1, loaded.Solution.ProjectIds.Count);
                    AdvanceEpochUnlocked();
                    _elapsed.Stop();
                    _estimatedRemainingMs = 0;
                    _error = null;
                    _errorCode = null;
                    if (_openedPath is not null)
                    {
                        loaded.RecordProjectFileSnapshots([_openedPath]);
                    }

                    committed = true;
                }
            }

            if (!committed)
            {
                await loaded.DisposeAsync().ConfigureAwait(false);
                return;
            }

            lock (_gate)
            {
                if (generation != _generation || !ReferenceEquals(_loaded, loaded))
                {
                    return;
                }
            }

            CaptureFSharpOutsideGate(initialLoad: true);
            StartWatcherForLoaded(loaded);
            lock (_gate)
            {
                if (generation == _generation && ReferenceEquals(_loaded, loaded) && _phase != "failed" && _phase != "cancelled")
                {
                    _publishedSolution = loaded.Solution;
                    _phase = "ready";
                }
            }

            StartBackgroundWarm(loaded, path);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _phase = "cancelled";
                    _elapsed.Stop();
                    _estimatedRemainingMs = 0;
                }
            }
        }
        catch (Exception ex)
        {
            string? deniedPath = null;
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _phase = "failed";
                    _error = ex.Message;
                    _errorCode = ex is LoadedGraphOutsideTrustedRootsException
                        ? PolicyErrorCodes.LoadedGraphOutsideTrustedRoots
                        : null;
                    _elapsed.Stop();
                    _estimatedRemainingMs = 0;
                    if (ex is LoadedGraphOutsideTrustedRootsException graph)
                    {
                        deniedPath = graph.Path;
                    }
                }
            }

            if (deniedPath is not null)
            {
                _audit?.PathPolicyDenied("workspace_open", deniedPath);
            }
        }
        finally
        {
            if (acquired)
            {
                try
                {
                    _loadMutex.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            lock (_gate)
            {
                if (ReferenceEquals(_loadCts, cts))
                {
                    _loadCts = null;
                }
            }

            cts.Dispose();
        }
    }

    private void StartWatcherForLoaded(LoadedSolution loaded)
    {
        var roots = loaded.TrackedDocumentPaths
            .Select(static p => Path.GetDirectoryName(p))
            .Concat(loaded.Solution.Projects.Select(static p => Path.GetDirectoryName(p.FilePath)))
            .Where(static d => !string.IsNullOrWhiteSpace(d))
            .Cast<string>()
            .Distinct(PathPolicy.Comparer)
            .Where(d => Directory.Exists(d) && _trustedRoots.Contains(d))
            .ToArray();

        // Also watch the opened solution's directory.
        lock (_gate)
        {
            if (_openedPath is not null)
            {
                var openDir = Path.GetDirectoryName(_openedPath);
                if (!string.IsNullOrWhiteSpace(openDir) && Directory.Exists(openDir))
                {
                    if (_trustedRoots.Contains(openDir))
                    {
                        roots = roots
                            .Append(openDir)
                            .Distinct(PathPolicy.Comparer)
                            .ToArray();
                    }
                }
            }
        }

        if (roots.Length == 0)
        {
            return;
        }

        try
        {
            _watcher.Start(roots, OnWatcherPathsChanged, OnWatchLost);
            lock (_gate)
            {
                _watcherHealth = "ok";
            }
        }
        catch
        {
            lock (_gate)
            {
                _watcherHealth = "lost";
            }
        }
    }

    private void StopWatcher()
    {
        try
        {
            _watcher.Stop();
        }
        catch
        {
            // ignore
        }

        lock (_gate)
        {
            _watcherHealth = "off";
        }

        lock (_debounceGate)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
            _pendingPaths.Clear();
        }
    }

    private void CancelInFlightUnlocked()
    {
        CancellationTokenSource? oldCts;
        lock (_gate)
        {
            oldCts = _loadCts;
            CancelWarmUnlocked();
        }

        try
        {
            // Cancel only. RunLoadAsync disposes the CTS after the in-flight load releases Token.
            oldCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void UpdateEstimateUnlocked()
    {
        if (_totalUnits <= 0 || _completedUnits >= _totalUnits || !_elapsed.IsRunning)
        {
            _estimatedRemainingMs = 0;
            return;
        }

        if (_completedUnits <= 0 || _elapsed.ElapsedMilliseconds <= 0)
        {
            _estimatedRemainingMs = 0;
            return;
        }

        var perUnit = (double)_elapsed.ElapsedMilliseconds / _completedUnits;
        _estimatedRemainingMs = (long)(perUnit * (_totalUnits - _completedUnits));
    }

    private WorkspaceStatusDto BuildStatusUnlocked()
    {
        var suggested = _phase switch
        {
            "idle" => "Call workspace_open with a .sln / .slnx / .slnf (or project) path under a trusted root.",
            "loading" =>
                "Call workspace_status to poll load progress; do not retry workspace_open.",
            "ready" => "Proceed with query tools such as workspace_list_projects.",
            "failed" when _errorCode == PolicyErrorCodes.LoadedGraphOutsideTrustedRoots =>
                "Documents and analyzers under toolchain roots (NuGet package cache, dotnet install) are already allowed; " +
                "add a trusted root that covers the remaining escaped project/document path, or open a .slnf that excludes it; " +
                "do not keep polling workspace_status.",
            "failed" when _errorCode == PolicyErrorCodes.WorkspaceEditRollbackIncomplete =>
                "Inspect affected files, call workspace_open again, then preview again.",
            "failed" => "Inspect error; call workspace_open again with a corrected path if needed.",
            "cancelled" => "Previous load was cancelled; call workspace_open to start a new load.",
            _ => "Call workspace_status."
        };

        return new WorkspaceStatusDto
        {
            Phase = _phase,
            CompletedUnits = _completedUnits,
            TotalUnits = _totalUnits,
            ElapsedMs = _elapsed.ElapsedMilliseconds,
            EstimatedRemainingMs = _estimatedRemainingMs,
            Warnings = _warnings.Count == 0 ? null : _warnings,
            Error = _error,
            ErrorCode = _errorCode,
            SuggestedAction = suggested,
            Watcher = _watcherHealth
        };
    }


    private void CancelWarmUnlocked()
    {
        try
        {
            _warmCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void StartBackgroundWarm(LoadedSolution loaded, string openedPath)
    {
        CancellationTokenSource cts;
        CompilationLru lru;
        long epoch;
        FSharpWorkspaceSnapshot? fsharpSnapshot;
        lock (_gate)
        {
            try
            {
                _warmCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cts = new CancellationTokenSource();
            _warmCts = cts;
            Volatile.Write(ref _lastWorkspaceQuery, Stopwatch.GetTimestamp());
            lru = _compilationLru;
            epoch = _epoch;
            fsharpSnapshot = _fsharpSnapshot;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await WarmCompilationsAsync(loaded, openedPath, lru, epoch, fsharpSnapshot, cts.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_warmCts, cts))
                    {
                        _warmCts = null;
                    }
                }

                cts.Dispose();
            }
        });
    }

    private async Task WarmCompilationsAsync(
        LoadedSolution loaded,
        string openedPath,
        CompilationLru lru,
        long epoch,
        FSharpWorkspaceSnapshot? fsharpSnapshot,
        CancellationToken cancellationToken)
    {
        try
        {
            using var session = new WorkspaceSession(
                loaded,
                epoch,
                fsharpSnapshot: fsharpSnapshot,
                compilationLru: lru,
                generatorRunCache: _generatorRunCache,
                findHitCache: _findHitCache,
                xamlUsageCache: _xamlUsageCache,
                xamlUsageSource: _xamlUsageSource);
            foreach (var project in SelectWarmProjects(loaded.Solution, openedPath, lru.Capacity ?? 50))
            {
                // Give the queries that follow workspace readiness priority over
                // background compilation, including the first project.
                await WaitForWarmIdleAsync(cancellationToken).ConfigureAwait(false);

                try
                {
                    await session.GetCompilationAsync(project.Id, cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Warm is best-effort; never flip phase to failed.
        }
    }

    private async Task WaitForWarmIdleAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var elapsed = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastWorkspaceQuery));
            var remaining = BackgroundWarmIdleInterval - elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static IReadOnlyList<Project> SelectWarmProjects(Solution solution, string openedPath, int cap)
    {
        cap = Math.Max(1, cap);
        var ext = Path.GetExtension(openedPath);
        var isProject = ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".vbproj", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".fsproj", StringComparison.OrdinalIgnoreCase);

        if (isProject)
        {
            var seed = solution.Projects.FirstOrDefault(p =>
                p.FilePath is not null &&
                string.Equals(Path.GetFullPath(p.FilePath), Path.GetFullPath(openedPath), StringComparison.OrdinalIgnoreCase));
            if (seed is null)
            {
                return [];
            }

            return FindRefsScopes.ProjectsInClosure(solution, seed).Take(cap).ToArray();
        }

        return solution.Projects
            .OrderBy(p => WarmPreference(p.Name))
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Take(cap)
            .ToArray();
    }

    private static int WarmPreference(string name)
    {
        if (name.Contains("Test", StringComparison.OrdinalIgnoreCase)) return 100;
        if (name.Contains("Bench", StringComparison.OrdinalIgnoreCase)) return 90;
        if (name.Contains("Dummy", StringComparison.OrdinalIgnoreCase)) return 80;
        return 0;
    }


    private void OnWatchLost()
    {
        lock (_gate)
        {
            _watcherHealth = "lost";
        }

        try
        {
            CheckDrift();
        }
        catch
        {
            // Drift fallback must not throw out of the watcher thread.
        }

        // Restart off the watcher callback. FileSystemWatcher must not be disposed
        // from inside its own Error handler.
        var recovery = Task.Run(RecoverWatcher);
        lock (_gate)
        {
            _watcherRecovery = recovery;
        }
    }

    private void RecoverWatcher()
    {
        if (_disposed)
        {
            return;
        }

        LoadedSolution? loaded;
        lock (_gate)
        {
            loaded = _phase == "ready" ? _loaded : null;
        }

        if (loaded is null)
        {
            return;
        }

        StartWatcherForLoaded(loaded);
    }

    private static string? TryNormalize(string path)
    {
        try
        {
            return PathPolicy.Normalize(path);
        }
        catch (Exception ex) when (ex is PathPolicyException or ArgumentException)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? loadTask;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _generation++;
            loadTask = _loadTask;
        }

        CancelInFlightUnlocked();
        StopWatcher();

        while (loadTask is not null)
        {
            try
            {
                await loadTask.ConfigureAwait(false);
            }
            catch
            {
                // ignored during shutdown
            }

            lock (_gate)
            {
                if (ReferenceEquals(_loadTask, loadTask))
                {
                    break;
                }

                loadTask = _loadTask;
            }
        }

        // Join the in-flight write holder before tearing down the solution or the mutex.
        // New callers already see _disposed and return a not-ready result instead of waiting.
        await DrainWriteLockAsync().ConfigureAwait(false);

        LoadedSolution? loaded;
        lock (_gate)
        {
            loaded = _loaded;
            _loaded = null;
            _loadTask = null;
            _loadCts = null;
            _phase = "idle";
        }

        if (loaded is not null)
        {
            await loaded.DisposeAsync().ConfigureAwait(false);
        }

        if (_ownsWatcher)
        {
            _watcher.Dispose();
        }

        _loadMutex.Dispose();
        _writeMutex.Dispose();
    }

    private bool TryEnterWriteLock(CancellationToken ct = default)
    {
        if (_disposed)
        {
            return false;
        }

        try
        {
            _writeMutex.Wait(ct);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        if (_disposed)
        {
            ReleaseWriteLock();
            return false;
        }

        return true;
    }

    private void ReleaseWriteLock()
    {
        try
        {
            _writeMutex.Release();
            LastWriteReleaseOrderForTests = Interlocked.Increment(ref _writeLockOrder);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async ValueTask DrainWriteLockAsync()
    {
        Volatile.Write(ref _disposeWaitingForWriteLock, 1);
        try
        {
            await _writeMutex.WaitAsync().ConfigureAwait(false);
            DisposeWriteAcquireOrderForTests = Interlocked.Increment(ref _writeLockOrder);
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            Volatile.Write(ref _disposeWaitingForWriteLock, 0);
        }
    }

    private WorkspaceCheckDriftResultDto DriftNotReady()
    {
        lock (_gate)
        {
            return new WorkspaceCheckDriftResultDto
            {
                Epoch = _epoch,
                Drifted = [],
                SuggestedAction =
                    "Call workspace_status until phase is ready, then retry workspace_check_drift."
            };
        }
    }

    private static WorkspaceEditOutcome<long> WriteNotReady() =>
        FailWrite(
            PolicyErrorCodes.WorkspaceNotReady,
            "Workspace is not ready; apply did not write.",
            "Call workspace_status until ready, then preview and apply again.");
}
