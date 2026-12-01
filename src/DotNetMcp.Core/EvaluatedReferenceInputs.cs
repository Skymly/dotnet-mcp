namespace DotNetMcp.Core;

public sealed record EvaluatedPackageCompileAsset(string Name, IReadOnlyList<string> CandidatePaths);

public sealed record EvaluatedReferenceInputs(
    string? TargetFramework,
    IReadOnlyList<string> HintPaths,
    bool HasActiveReferences,
    bool HasActivePackageReferences,
    bool ExpectsPackageCompileReferences,
    string? AssetsPath,
    IReadOnlyList<EvaluatedPackageCompileAsset> PackageCompileAssets,
    bool EvaluationSucceeded,
    bool AssetsKnown,
    bool AssetsMissing)
{
    public static EvaluatedReferenceInputs Unknown { get; } = new(
        null, [], false, false, false, null, [], false, false, false);
}
