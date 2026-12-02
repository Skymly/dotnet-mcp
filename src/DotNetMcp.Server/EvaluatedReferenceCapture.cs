using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using DotNetMcp.Core;
using Microsoft.CodeAnalysis;

namespace DotNetMcp.Server;

internal static class EvaluatedReferenceCapture
{
    internal static IReadOnlyDictionary<ProjectId, EvaluatedReferenceInputs> Capture(
        Solution solution, IReadOnlyDictionary<string, string>? workspaceProperties,
        TrustedRoots trustedRoots, CancellationToken cancellationToken)
    {
        var result = new Dictionary<ProjectId, EvaluatedReferenceInputs>();
        var sdk = MsBuildBootstrap.TryFindNewestSdkDirectory();
        if (sdk is null)
        {
            foreach (var project in solution.Projects.Where(project => project.SupportsCompilation))
            {
                cancellationToken.ThrowIfCancellationRequested();
                result[project.Id] = EvaluatedReferenceInputs.Unknown;
            }
            return result.ToImmutableDictionary();
        }
        foreach (var project in solution.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!project.SupportsCompilation)
            {
                continue;
            }

            result[project.Id] = string.IsNullOrWhiteSpace(project.FilePath)
                ? EvaluatedReferenceInputs.Unknown
                : CaptureProject(project, sdk, workspaceProperties, trustedRoots, cancellationToken);
        }
        return result.ToImmutableDictionary();
    }

    private static EvaluatedReferenceInputs CaptureProject(
        Project project, string sdk, IReadOnlyDictionary<string, string>? workspaceProperties,
        TrustedRoots trustedRoots, CancellationToken cancellationToken)
    {
        try
        {
            MsBuildBootstrap.EnsureRegistered();
            var assembly = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(candidate => candidate.GetName().Name == "Microsoft.Build")
                ?? Assembly.LoadFrom(Path.Combine(sdk, "Microsoft.Build.dll"));

            var collectionType = assembly.GetType("Microsoft.Build.Evaluation.ProjectCollection");
            var projectType = assembly.GetType("Microsoft.Build.Evaluation.Project");
            if (collectionType is null || projectType is null) return EvaluatedReferenceInputs.Unknown;
            var collection = Activator.CreateInstance(collectionType);
            if (collection is null) return EvaluatedReferenceInputs.Unknown;
            try
            {
                var options = project.AnalyzerOptions.AnalyzerConfigOptionsProvider.GlobalOptions;
                var globals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["DesignTimeBuild"] = "true",
                    ["BuildProjectReferences"] = "false",
                    ["BuildingProject"] = "false",
                    ["ProvideCommandLineArgs"] = "true",
                    ["SkipCompilerExecution"] = "true",
                    ["ContinueOnError"] = "ErrorAndContinue",
                    ["ShouldUnsetParentConfigurationAndPlatform"] = "false",
                    ["NonExistentFile"] = "__NonExistentSubDir__\\__NonExistentFile__",
                };
                if (workspaceProperties is not null)
                {
                    foreach (var property in workspaceProperties)
                        globals[property.Key] = property.Value;
                }
                var hint = PathPolicy.Comparer.Equals(project.Name, Path.GetFileNameWithoutExtension(project.FilePath))
                    ? null
                    : ProjectSummary.TargetFrameworkNameHint(project);
                if (!string.IsNullOrWhiteSpace(hint)) globals["TargetFramework"] = hint;
                foreach (var property in new[] { "Configuration", "Platform" })
                {
                    if (options.TryGetValue("build_property." + property, out var value) &&
                        !string.IsNullOrWhiteSpace(value))
                    {
                        globals[property] = value;
                    }
                }

                var constructor = projectType.GetConstructors().FirstOrDefault(candidate =>
                {
                    var parameters = candidate.GetParameters();
                    return parameters.Length == 4 && parameters[0].ParameterType == typeof(string);
                });
                var getProperty = projectType.GetMethod("GetPropertyValue", [typeof(string)]);
                var getItems = projectType.GetMethod("GetItems", [typeof(string)]);
                if (constructor is null || getProperty is null || getItems is null)
                    return EvaluatedReferenceInputs.Unknown;
                var evaluated = constructor.Invoke([project.FilePath!, globals, null, collection]);
                string Property(string name) => (string?)getProperty.Invoke(evaluated, [name]) ?? "";
                var tfm = Property("TargetFramework");
                if (hint is not null && !string.Equals(hint, tfm, StringComparison.OrdinalIgnoreCase))
                    return EvaluatedReferenceInputs.Unknown;

                var references = (IEnumerable?)getItems.Invoke(evaluated, ["Reference"]);
                var packages = (IEnumerable?)getItems.Invoke(evaluated, ["PackageReference"]);
                if (references is null || packages is null) return EvaluatedReferenceInputs.Unknown;
                var projectDirectory = Path.GetDirectoryName(project.FilePath!)!;
                var hints = new List<string>();
                var hasReferences = false;
                foreach (var item in references)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (item is null) return EvaluatedReferenceInputs.Unknown;
                    hasReferences = true;
                    var include = (string?)item.GetType().GetProperty("EvaluatedInclude")?.GetValue(item);
                    var path = Metadata(item, "HintPath");
                    if (string.IsNullOrWhiteSpace(path) && include is not null && LooksLikePath(include))
                        path = include;
                    if (!string.IsNullOrWhiteSpace(path))
                        hints.Add(FullPath(projectDirectory, path));
                }

                var hasPackages = false;
                var expectsPackageCompile = false;
                foreach (var item in packages)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (item is null) return EvaluatedReferenceInputs.Unknown;
                    hasPackages = true;
                    if (AllowsCompile(Metadata(item, "IncludeAssets"), Metadata(item, "ExcludeAssets")))
                        expectsPackageCompile = true;
                }

                var assetsValue = Property("ProjectAssetsFile");
                var assetsPath = string.IsNullOrWhiteSpace(assetsValue) ? null : FullPath(projectDirectory, assetsValue);
                var assets = hasPackages
                    ? ReadAssets(assetsPath, tfm, trustedRoots, cancellationToken)
                    : (Known: true, Missing: false, Assets: (IReadOnlyList<EvaluatedPackageCompileAsset>)[]);
                return new EvaluatedReferenceInputs(
                    string.IsNullOrWhiteSpace(tfm) ? null : tfm, hints.ToImmutableArray(), hasReferences,
                    hasPackages, expectsPackageCompile, assetsPath, assets.Assets, true, assets.Known, assets.Missing);
            }
            finally
            {
                (collection as IDisposable)?.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is OperationCanceledException cancelled)
        {
            throw cancelled;
        }
        catch (Exception)
        {
            return EvaluatedReferenceInputs.Unknown;
        }
    }

    private static string Metadata(object item, string name)
    {
        var method = item.GetType().GetMethod("GetMetadataValue", [typeof(string)])
            ?? throw new InvalidOperationException("MSBuild item metadata is unavailable.");
        return (string?)method.Invoke(item, [name]) ?? "";
    }

    private static bool AllowsCompile(string include, string exclude)
    {
        static HashSet<string> Tokens(string text) =>
            text.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var included = Tokens(include);
        var excluded = Tokens(exclude);
        return (included.Count == 0 || included.Contains("all") || included.Contains("compile")) &&
            !excluded.Contains("all") && !excluded.Contains("compile");
    }

    private static bool LooksLikePath(string value) =>
        value.Contains('/') || value.Contains('\\') || value.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    private static string FullPath(string directory, string value) =>
        Path.GetFullPath(Path.Combine(directory,
            value.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));

    private static (bool Known, bool Missing, IReadOnlyList<EvaluatedPackageCompileAsset> Assets) ReadAssets(
        string? path, string tfm, TrustedRoots trustedRoots, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path)) return (false, true, []);
        if (!trustedRoots.Contains(path)) return (false, false, []);
        if (!File.Exists(path)) return (false, true, []);
        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            cancellationToken.ThrowIfCancellationRequested();
            var root = document.RootElement;
            if (string.IsNullOrWhiteSpace(tfm) ||
                !root.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("packageFolders", out var folders) || folders.ValueKind != JsonValueKind.Object)
                return (false, false, []);

            var target = targets.EnumerateObject()
                .FirstOrDefault(entry => string.Equals(entry.Name, tfm, StringComparison.OrdinalIgnoreCase));
            if (target.Value.ValueKind != JsonValueKind.Object) return (false, false, []);
            var packageRoots = folders.EnumerateObject().Select(folder => folder.Name).ToArray();
            var assets = new List<EvaluatedPackageCompileAsset>();
            foreach (var entry in target.Value.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!libraries.TryGetProperty(entry.Name, out var library) ||
                    !library.TryGetProperty("type", out var kind) || kind.ValueKind != JsonValueKind.String)
                    return (false, false, []);
                if (string.Equals(kind.GetString(), "project", StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(kind.GetString(), "package", StringComparison.OrdinalIgnoreCase))
                    return (false, false, []);
                if (!entry.Value.TryGetProperty("compile", out var compile)) continue;
                if (compile.ValueKind != JsonValueKind.Object ||
                    !library.TryGetProperty("path", out var packagePath) || packagePath.ValueKind != JsonValueKind.String)
                    return (false, false, []);
                var relativePackage = packagePath.GetString();
                if (string.IsNullOrWhiteSpace(relativePackage)) return (false, false, []);
                foreach (var asset in compile.EnumerateObject())
                {
                    if (asset.Name == "_._" || asset.Name.EndsWith("/_._", StringComparison.Ordinal)) continue;
                    if (packageRoots.Length == 0) return (false, false, []);
                    var paths = packageRoots.Select(folder =>
                        FullPath(FullPath(folder, relativePackage), asset.Name)).ToImmutableArray();
                    assets.Add(new EvaluatedPackageCompileAsset(entry.Name + "/" + asset.Name, paths));
                }
            }
            return (true, false, assets.ToImmutableArray());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return (false, false, []);
        }
    }
}
