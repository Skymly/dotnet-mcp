using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Rename;

namespace DotNetMcp.Core;

public sealed partial class RoslynLanguageAdapter
{
    public async Task<(RenamePreviewDraft? Draft, SymbolQueryError? Error)> BuildRenamePreviewAsync(
        IWorkspaceSession session,
        string handle,
        string newName,
        bool includeDocMentions = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(newName))
        {
            return (null, new InvalidRenameNameError(
                "New name must be a single identifier.",
                "Pass a C# identifier (no qualification) as newName."));
        }

        if (!SymbolHandle.TryParse(handle, out var parsed, out var parseError) || parsed is null)
        {
            return (null, new InvalidSymbolHandleError(
                parseError ?? "Handle format or checksum is invalid.",
                "Call symbol_resolve with a name/FQN to obtain a fresh SymbolHandle; do not invent handles."));
        }

        if (!OwnsLanguage(parsed.Language))
        {
            return (null, new InvalidSymbolHandleError(
                $"Unsupported language '{parsed.Language}'.",
                "Call symbol_resolve for a C# or VB symbol to obtain a csharp or vb handle."));
        }

        if (!IsValidIdentifier(parsed.Language, newName))
        {
            return (null, new InvalidRenameNameError(
                "New name must be a single identifier.",
                string.Equals(parsed.Language, VbLanguage, StringComparison.Ordinal)
                    ? "Pass a VB identifier (no qualification) as newName."
                    : "Pass a C# identifier (no qualification) as newName."));
        }

        var (project, symbol, resolveError) = await TryResolveHandleAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (resolveError is not null)
        {
            return (null, resolveError);
        }

        var fsharpDependents = await FSharpRenameDependentsAsync(session, project!, symbol!, cancellationToken)
            .ConfigureAwait(false);
        if (fsharpDependents.Count > 0)
        {
            return (null, new FSharpCrossProjectRenameUnsupportedError(
                $"Symbol '{symbol!.Name}' may be visible to F# projects: {string.Join(", ", fsharpDependents)}; those uses cannot be renamed safely.",
                "Rename only private symbols or symbols without F# dependents; cross-language rename is not supported."));
        }

        var (attribution, attrError) = await GetAttributionAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (attrError is not null)
        {
            return (null, attrError);
        }

        var xamlSource = (session as IXamlUsageSourceProvider)?.XamlUsageSource;

        if (attribution!.Attribution.OriginKind == SymbolOrigin.SourceGenerator)
        {
            // Escape hatch (ADR-0006): a generated field that an x:Name usage in
            // its defining project points at is renamed through the XAML value
            // plus handwritten references — the generated declaration
            // regenerates. Every other generated declaration stays refused.
            if (xamlSource is not null &&
                symbol is IFieldSymbol &&
                await HasMatchingXNameUsageAsync(
                        session, project!, handle, xamlSource, cancellationToken)
                    .ConfigureAwait(false))
            {
                return await BuildXNameFieldRenameDraftAsync(
                        session, handle, symbol, newName, includeDocMentions, xamlSource, cancellationToken)
                    .ConfigureAwait(false);
            }

            return (null, new GeneratedSymbolRenameRefusedError(
                "SourceGenerator declarations cannot be renamed.",
                "Change the generator input (handwritten partial / attribute) and call symbol_preview_rename on that symbol."));
        }

        if (string.Equals(symbol!.Name, newName, StringComparison.Ordinal))
        {
            return (null, new InvalidRenameNameError(
                $"New name '{newName}' is identical to the current symbol name.",
                "Pass a different identifier as newName."));
        }

        var renamed = await Renamer.RenameSymbolAsync(
            session.Solution,
            symbol,
            DefaultRenameOptions,
            newName,
            cancellationToken).ConfigureAwait(false);

        var diff = await HandwrittenDocumentDiff
            .FromSolutionsAsync(session.Solution, renamed, cancellationToken)
            .ConfigureAwait(false);
        if (diff.AddsOrRemovesDocuments)
        {
            return (null, new DocumentAddOrRemoveRefusedError(
                "This rename would add or remove documents; rename only edits existing documents.",
                "Rename the symbol by hand, or revert the added / removed files and preview again."));
        }

        var (slices, generated) = (diff.Slices, diff.TouchedGenerated);
        if (generated && slices.Count == 0)
        {
            return (null, new GeneratedSymbolRenameRefusedError(
                "This rename would only change generated documents.",
                "Change the generator input (handwritten partial / attribute) and call symbol_preview_rename on that symbol."));
        }

        var invalidated = new List<string> { handle };
        if (symbol is INamedTypeSymbol type)
        {
            foreach (var member in type.GetMembers().Where(static m => !m.IsImplicitlyDeclared))
            {
                if (member.Kind is SymbolKind.NamedType or SymbolKind.Namespace)
                {
                    continue;
                }

                var memberHandle = ToSuccess(project!, member).Handle;
                if (!invalidated.Contains(memberHandle, StringComparer.Ordinal))
                {
                    invalidated.Add(memberHandle);
                }
            }
        }

        // Registered XAML documents join the preview as ordinary slices
        // (ADR-0005 Amendment 1); Unverified name matches are reported only.
        // Unwired sessions collect nothing and the draft is unchanged.
        var xaml = await CollectXamlRenameAsync(
                session, handle, symbol!, newName, xamlSource, cancellationToken)
            .ConfigureAwait(false);
        var documents = xaml.Slices.Count == 0
            ? slices
            : slices.Concat(xaml.Slices).ToArray();

        var mentions = await CollectUnverifiedMentionsAsync(
                session, symbol!, newName, includeDocMentions, xamlSource, cancellationToken)
            .ConfigureAwait(false);

        return (new RenamePreviewDraft(handle, newName, documents, invalidated, xaml.Mentions, mentions), null);
    }

    private static async Task<IReadOnlyList<string>> FSharpRenameDependentsAsync(
        IWorkspaceSession session, Project project, ISymbol symbol, CancellationToken cancellationToken)
    {
        if (session.FSharpSnapshot.Projects.Count == 0)
        {
            return [];
        }

        for (ISymbol? current = symbol; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility == Accessibility.Private ||
                current is INamedTypeSymbol { IsFileLocal: true })
            {
                return [];
            }
        }

        var solution = session.Solution;
        var graph = solution.GetProjectDependencyGraph();
        var dependents = graph.GetProjectsThatTransitivelyDependOnThisProject(project.Id).ToHashSet();
        var outputProjects = dependents.Append(project.Id)
            .Select(solution.GetProject)
            .Where(candidate => candidate is not null && candidate.Language != LanguageNames.FSharp)
            .Select(candidate => candidate!)
            .ToArray();
        var outputProjectIds = outputProjects
            .Select(candidate => candidate.Id.Id.ToString("D"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var outputNames = outputProjects
            .SelectMany(candidate => new[] { candidate.Name, candidate.AssemblyName })
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var outputs = session.FSharpSnapshot.ProjectOutputs
            .Where(candidate => outputProjectIds.Contains(candidate.ProjectId))
            .SelectMany(candidate => candidate.Paths)
            .Select(PositionPaths.Key)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var outputProject in outputProjects)
        {
            if (!string.IsNullOrWhiteSpace(outputProject.OutputFilePath))
            {
                outputs.Add(PositionPaths.Key(outputProject.OutputFilePath));
            }
        }

        var identities = new Dictionary<ProjectId, AssemblyIdentity>();
        if (symbol.ContainingAssembly is { } containingAssembly)
        {
            identities[project.Id] = containingAssembly.Identity;
        }
        var names = new List<string>();
        foreach (var fsharp in session.FSharpSnapshot.Projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fsProject = solution.Projects.FirstOrDefault(candidate =>
                string.Equals(candidate.Id.Id.ToString("D"), fsharp.ProjectId, StringComparison.OrdinalIgnoreCase));
            var graphMatch = fsProject is not null && dependents.Contains(fsProject.Id);
            var metadataMatch = fsProject is not null && fsProject.MetadataReferences
                .OfType<PortableExecutableReference>()
                .Where(reference => !string.IsNullOrWhiteSpace(reference.FilePath))
                .Any(reference => outputs.Contains(PositionPaths.Key(reference.FilePath!)));
            var missingMatch = fsharp.MissingDependencyOutputs.Any(name =>
                outputNames.Contains(name) || outputProjectIds.Contains(name) || outputs.Contains(PositionPaths.Key(name)));
            var identityMatch = false;
            if (!graphMatch && !metadataMatch && !missingMatch && fsProject is not null)
            {
                foreach (var reference in fsProject.MetadataReferences.OfType<PortableExecutableReference>())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (reference.Properties.Kind != MetadataImageKind.Assembly)
                    {
                        continue;
                    }
                    var identity = ReferenceAssemblyIdentity(reference);
                    if (identity is null)
                    {
                        identityMatch = true;
                        break;
                    }
                    foreach (var outputProject in outputProjects)
                    {
                        if (!string.Equals(outputProject.AssemblyName ?? outputProject.Name,
                            identity.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        if (!identities.TryGetValue(outputProject.Id, out var outputIdentity))
                        {
                            try
                            {
                                outputIdentity = (await session.GetCompilationAsync(outputProject.Id, cancellationToken)
                                    .ConfigureAwait(false)).Assembly.Identity;
                                identities[outputProject.Id] = outputIdentity;
                            }
                            catch (Exception ex) when (ex is InvalidOperationException or IOException or NotSupportedException or BadImageFormatException or UnauthorizedAccessException)
                            {
                                identityMatch = true;
                                break;
                            }
                        }
                        if (identity.Equals(outputIdentity))
                        {
                            identityMatch = true;
                            break;
                        }
                    }
                    if (identityMatch)
                    {
                        break;
                    }
                }
            }
            if (graphMatch || metadataMatch || missingMatch || identityMatch)
            {
                names.Add(fsharp.Name);
            }
        }
        return names.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static AssemblyIdentity? ReferenceAssemblyIdentity(PortableExecutableReference reference)
    {
        try
        {
            if (reference.GetMetadata() is not AssemblyMetadata assembly)
            {
                return null;
            }
            var module = assembly.GetModules().FirstOrDefault();
            if (module is null)
            {
                return null;
            }
            var reader = module.GetMetadataReader();
            if (!reader.IsAssembly)
            {
                return null;
            }
            var definition = reader.GetAssemblyDefinition();
            var key = definition.PublicKey.IsNil
                ? ImmutableArray<byte>.Empty
                : reader.GetBlobBytes(definition.PublicKey).ToImmutableArray();
            return new AssemblyIdentity(
                reader.GetString(definition.Name),
                definition.Version,
                reader.GetString(definition.Culture),
                key,
                hasPublicKey: (definition.Flags & AssemblyFlags.PublicKey) != 0,
                isRetargetable: (definition.Flags & AssemblyFlags.Retargetable) != 0,
                contentType: (definition.Flags & AssemblyFlags.WindowsRuntime) != 0
                    ? AssemblyContentType.WindowsRuntime
                    : AssemblyContentType.Default);
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsValidIdentifier(string language, string newName)
    {
        if (string.Equals(language, VbLanguage, StringComparison.Ordinal))
        {
            var kind = Microsoft.CodeAnalysis.VisualBasic.SyntaxFacts.GetKeywordKind(newName);
            return Microsoft.CodeAnalysis.VisualBasic.SyntaxFacts.IsValidIdentifier(newName)
                && !Microsoft.CodeAnalysis.VisualBasic.SyntaxFacts.IsReservedKeyword(kind);
        }

        var csharpKind = Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(newName);
        return Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(newName)
            && !Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsReservedKeyword(csharpKind);
    }
}
