namespace DotNetMcp.Server;

/// <summary>
/// Mechanical write seam for Workspace Edit (ADR-0005). Host does not see previewId.
/// Production adapter: WorkspaceHost. Test adapter: in-memory, no disk.
/// </summary>
public interface IWorkspaceEditWriter
{
    long CurrentEpoch { get; }

    /// <summary>Increments on BeginOpen. Workspace Edit drops stored previews when this changes.</summary>
    long Generation { get; }

    bool PathExists(string path);

    /// <summary>
    /// Compare and write declared paths for the expected epoch, then publish a new snapshot.
    /// </summary>
    WorkspaceEditOutcome<long> WriteDeclaredPaths(
        IReadOnlyList<WorkspaceEditDocument> documents, long expectedEpoch, CancellationToken cancellationToken = default);
}
