namespace DotNetMcp.Core;

/// <summary>
/// F# project/source snapshot frozen with a workspace Epoch.
/// Sits beside the Roslyn compilation graph; FCS reads this, not Roslyn types.
/// </summary>
public sealed class FSharpWorkspaceSnapshot
{
    public FSharpWorkspaceSnapshot(
        long epoch,
        IReadOnlyList<FSharpProjectSnapshot> projects,
        IReadOnlyList<FSharpProjectOutput>? projectOutputs = null)
    {
        Epoch = epoch;
        Projects = projects;
        ProjectOutputs = projectOutputs ?? [];
    }

    public long Epoch { get; }

    public IReadOnlyList<FSharpProjectSnapshot> Projects { get; }

    public IReadOnlyList<FSharpProjectOutput> ProjectOutputs { get; }

    public FSharpProjectSnapshot? FindProject(string projectId) =>
        Projects.FirstOrDefault(p =>
            string.Equals(p.ProjectId, projectId, StringComparison.OrdinalIgnoreCase));
}

public sealed class FSharpProjectSnapshot
{
    public FSharpProjectSnapshot(
        string projectId,
        string name,
        string? filePath,
        IReadOnlyList<FSharpDocumentSnapshot> documents,
        IReadOnlyList<string>? defines = null,
        IReadOnlyList<string>? references = null,
        IReadOnlyList<string>? missingDependencyOutputs = null,
        IReadOnlyList<FSharpDependentProject>? dependentProjects = null,
        IReadOnlyList<FSharpProjectReference>? projectReferences = null)
    {
        ProjectId = projectId;
        Name = name;
        FilePath = filePath;
        Documents = documents;
        Defines = defines ?? [];
        References = references ?? [];
        MissingDependencyOutputs = missingDependencyOutputs ?? [];
        DependentProjects = dependentProjects ?? [];
        ProjectReferences = projectReferences ?? [];
    }

    public string ProjectId { get; }

    public string Name { get; }

    public string? FilePath { get; }

    public IReadOnlyList<FSharpDocumentSnapshot> Documents { get; }

    public IReadOnlyList<string> Defines { get; }

    public IReadOnlyList<string> References { get; }

    public IReadOnlyList<string> MissingDependencyOutputs { get; }

    /// <summary>Projects that directly or transitively reference this project.</summary>
    public IReadOnlyList<FSharpDependentProject> DependentProjects { get; }

    /// <summary>
    /// F# projects this project references directly. <see cref="FSharpProjectReference.OutputFile"/>
    /// is the stable `-r:` / FSharpReferencedProject map key; the file need not exist.
    /// </summary>
    public IReadOnlyList<FSharpProjectReference> ProjectReferences { get; }
}

public sealed record FSharpDependentProject(string ProjectId, string Name, string Language);

public sealed record FSharpProjectReference(string ProjectId, string OutputFile);

public sealed record FSharpProjectOutput(string ProjectId, IReadOnlyList<string> Paths);

public sealed class FSharpDocumentSnapshot
{
    public FSharpDocumentSnapshot(string path, string text)
    {
        Path = path;
        Text = text;
    }

    public string Path { get; }

    public string Text { get; }
}
