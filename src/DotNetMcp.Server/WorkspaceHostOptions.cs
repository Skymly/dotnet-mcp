namespace DotNetMcp.Server;

/// <summary>
/// Tunables / seams for workspace freshness (ADR-0002).
/// </summary>
public sealed class WorkspaceHostOptions
{
    public static WorkspaceHostOptions Default { get; } = new();

    /// <summary>Debounce window for coalescing FSW events. Use <see cref="TimeSpan.Zero"/> in tests.</summary>
    public TimeSpan Debounce { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Optional watcher. When null, <see cref="WorkspaceHost"/> creates a <see cref="FileSystemWorkspaceWatcher"/>.
    /// </summary>
    public IWorkspaceFileWatcher? FileWatcher { get; init; }

    public WriteSuppression WriteSuppression { get; init; } = new();

    /// <summary>
    /// Per-request compilation LRU capacity (ADR-0002 / Spike S2). Default 50; &lt;= 0 is unlimited.
    /// </summary>
    public int CompilationLruCapacity { get; init; } = WorkspaceSession.DefaultCompilationLruCapacity;

    /// <summary>TTL for stored Workspace Edit previews (ADR-0005). Default 5 minutes.</summary>
    public TimeSpan WorkspaceEditPreviewTtl { get; init; } = TimeSpan.FromMinutes(5);

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Test seam invoked after the initial trust check and immediately before the
    /// final canonical path gate. Production leaves this null.
    /// </summary>
    public Action? BeforeApplyFinalPathGate { get; init; }

    /// <summary>Test seam invoked immediately before an apply waits for the write lock.</summary>
    internal Action? BeforeWriteLockForTests { get; init; }

    /// <summary>
    /// Test seam invoked before each disk write of an apply-failure rollback.
    /// Runs outside the status gate. Production leaves this null.
    /// </summary>
    public Action? BeforeRollbackWrite { get; init; }

    /// <summary>
    /// Test seam invoked after drift has read disk text and before it applies repairs.
    /// Production leaves this null. Must not call CheckDrift or ApplyChangedPaths.
    /// </summary>
    public Action? BeforeDriftRepairForTests { get; init; }

    /// <summary>
    /// Test seam invoked after an F# snapshot is captured and before it is published.
    /// Production leaves this null. Must not call back into the host.
    /// </summary>
    public Action? BeforeFSharpSnapshotCommitForTests { get; init; }
}
