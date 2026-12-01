using System.Diagnostics;
using DotNetMcp.Core;
using FSharp.Compiler.CodeAnalysis;
using FSharp.Compiler.Symbols;
using FSharp.Compiler.Syntax;
using Microsoft.FSharp.Core;
using FcsRange = global::FSharp.Compiler.Text.Range;

namespace DotNetMcp.FSharp;

public sealed partial class FSharpSymbolQueryService
{
    public async Task<(PagedResult<ReferenceLocationItem>? Success, SymbolQueryError? Error)> FindReferencesAsync(
        IWorkspaceSession session,
        string handle,
        bool entireSolution = false,
        int? limit = null,
        string? cursor = null,
        TimeSpan? softBudget = null,
        CancellationToken cancellationToken = default)
    {
        using var epochHold = EnterRequest(session.FSharpSnapshot.Epoch);
        var (item, project, _, error) = await TryResolveWithCheckAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        var pageLimit = limit is null or < 1
            ? LanguageAdapters.DefaultMemberPageLimit
            : Math.Min(limit.Value, LanguageAdapters.MaxMemberPageLimit);
        var budget = softBudget ?? (entireSolution
            ? _softBudgets.FindRefsEntireSolution
            : _softBudgets.FindRefsScoped);

        return await ScanProjectsAsync<ReferenceLocationItem>(
            session,
            handle,
            project!,
            entireSolution,
            pageLimit,
            cursor,
            budget,
            "symbol_find_references",
            entireSolution ? "refs-entire" : "refs-closure",
            (scannedCheck, catalog, scanned, _) => Task.FromResult<IReadOnlyList<ReferenceLocationItem>>(ReferenceHits(
                scannedCheck, catalog, scanned, item!, session.FSharpSnapshot)),
            "No references were found.",
            cancellationToken).ConfigureAwait(false);
    }

    private List<ReferenceLocationItem> ReferenceHits(
        FSharpCheckProjectResults check,
        IReadOnlyList<FSharpCatalogItem> items,
        FSharpProjectSnapshot scanned,
        FSharpCatalogItem item,
        FSharpWorkspaceSnapshot snapshot)
    {
        var local = FlattenCatalog(items).ToList();
        var hits = new List<ReferenceLocationItem>();
        foreach (var use in check.GetAllUsesOfAllSymbols(null))
        {
            if (!SameSymbolUse(use.Symbol, item, scanned, local, snapshot))
            {
                continue;
            }

            hits.Add(ToReference(
                snapshot.Epoch,
                scanned.ProjectId,
                use.FileName,
                use.Range,
                use.IsFromDefinition
                    ? ReferenceLocationKind.Definition
                    : ReferenceLocationKind.Reference,
                use.Symbol));
        }

        return hits;
    }

    public async Task<(PagedResult<ImplementationItem>? Success, SymbolQueryError? Error)> FindImplementationsAsync(
        IWorkspaceSession session,
        string handle,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var (item, project, _, error) = await TryResolveWithCheckAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        if (!item!.IsContainer && item.Symbol is not FSharpMemberOrFunctionOrValue)
        {
            return (null, new SymbolNotFoundError(
                "Handle does not refer to a named type or member that can have implementations.",
                "Call symbol_resolve for a type or member, then call symbol_find_implementations with that handle."));
        }

        var catalog = new List<FSharpCatalogItem>();
        foreach (var scanned in ScanScope(session.FSharpSnapshot, project!, entireSolution: false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (items, _, _) = await CheckProjectAsync(
                session.FSharpSnapshot, scanned, session.FSharpSnapshot.Epoch, cancellationToken)
                .ConfigureAwait(false);
            catalog.AddRange(items);
        }

        var flattened = FlattenCatalog(catalog).ToList();
        var localCatalogs = flattened
            .GroupBy(candidate => candidate.ProjectId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<FSharpCatalogItem>)group.ToList(),
                StringComparer.OrdinalIgnoreCase);
        var candidates = item.IsContainer
            ? catalog.Where(candidate => candidate.IsContainer &&
                IsImplementationOf(candidate, item, localCatalogs, session.FSharpSnapshot))
            : flattened.Where(candidate =>
                IsImplementationOfSlot(candidate, item, catalog, localCatalogs, session.FSharpSnapshot));
        var impls = candidates
            .DistinctBy(candidate => (candidate.ProjectId, candidate.SignatureQualifiedName))
            .OrderBy(candidate => candidate.ProjectId, StringComparer.Ordinal)
            .ThenBy(candidate => candidate.SignatureQualifiedName, StringComparer.Ordinal)
            .Select(candidate =>
            {
                var success = ToSuccess(candidate);
                return new ImplementationItem(success.Handle, success.Summary, candidate.Locations);
            })
            .ToList();

        var (page, pageError) = Page(impls, session.Epoch, pageLimit: limit, cursor, "symbol_find_implementations", handle,
            emptyMessage: "No implementations were found in the searched F# projects.");
        if (page is not null)
        {
            page = page with { Message = page.Message + ForeignDependentsNote(project!) };
        }

        return (page, pageError);
    }

    private static bool IsImplementationOfSlot(
        FSharpCatalogItem candidate,
        FSharpCatalogItem target,
        IReadOnlyList<FSharpCatalogItem> catalog,
        IReadOnlyDictionary<string, IReadOnlyList<FSharpCatalogItem>> localCatalogs,
        FSharpWorkspaceSnapshot snapshot)
    {
        if (candidate.Symbol is not FSharpMemberOrFunctionOrValue implementation ||
            !implementation.IsOverrideOrExplicitInterfaceImplementation ||
            target.Symbol is not FSharpMemberOrFunctionOrValue selected ||
            selected.DeclaringEntity is not { } declaringEntity ||
            SameSymbol(implementation, target))
        {
            return false;
        }

        var owner = catalog.FirstOrDefault(item =>
            item.IsContainer &&
            string.Equals(item.ProjectId, target.ProjectId, StringComparison.OrdinalIgnoreCase) &&
            SameSymbol(declaringEntity.Value, item));
        var scanned = snapshot.FindProject(candidate.ProjectId);
        if (owner is null || scanned is null || !localCatalogs.TryGetValue(scanned.ProjectId, out var local))
        {
            return false;
        }

        var selectedArguments = FormatParameterSignature(selected);
        return implementation.ImplementedAbstractSignatures.Any(slot =>
            string.Equals(slot.Name, selected.DisplayName, StringComparison.Ordinal) &&
            slot.DeclaringType.HasTypeDefinition &&
            SameSymbolUse(slot.DeclaringType.TypeDefinition, owner, scanned, local, snapshot) &&
            slot.MethodGenericParameters.Count == selected.GenericParameters.Count &&
            string.Equals(FormatAbstractArguments(slot), selectedArguments, StringComparison.Ordinal));
    }

    private static string FormatAbstractArguments(FSharpAbstractSignature slot)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var group in slot.AbstractArguments)
        {
            var arguments = group.Select(argument => FormatFSharpType(argument.Type)).ToList();
            if (arguments is ["Microsoft.FSharp.Core.Unit"])
            {
                arguments.Clear();
            }
            builder.Append('(').Append(string.Join(",", arguments)).Append(')');
        }
        return builder.ToString();
    }

    private static bool IsImplementationOf(
        FSharpCatalogItem candidate,
        FSharpCatalogItem target,
        IReadOnlyDictionary<string, IReadOnlyList<FSharpCatalogItem>> localCatalogs,
        FSharpWorkspaceSnapshot snapshot)
    {
        if (candidate.Symbol is not FSharpEntity entity || target.Symbol is not FSharpEntity ||
            SameSymbol(entity, target))
        {
            return false;
        }

        var scanned = snapshot.FindProject(candidate.ProjectId);
        if (scanned is null || !localCatalogs.TryGetValue(scanned.ProjectId, out var local))
        {
            return false;
        }

        try
        {
            if (target.IsInterface)
            {
                return entity.AllInterfaces.Any(type =>
                    type.HasTypeDefinition &&
                    SameSymbolUse(type.TypeDefinition, target, scanned, local, snapshot));
            }

            var current = entity.BaseType;
            for (var depth = 0; current is not null && depth < 64; depth++)
            {
                if (!current.Value.HasTypeDefinition)
                {
                    break;
                }
                var definition = current.Value.TypeDefinition;
                if (SameSymbolUse(definition, target, scanned, local, snapshot))
                {
                    return true;
                }
                current = definition.BaseType;
            }
        }
        catch (Exception)
        {
        }
        return false;
    }

    public async Task<(PagedResult<HierarchyItem>? Success, SymbolQueryError? Error)> GetTypeHierarchyAsync(
        IWorkspaceSession session,
        string handle,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var (item, project, _, error) = await TryResolveWithCheckAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        if (!item!.IsContainer)
        {
            return (null, new SymbolNotFoundError(
                "Handle does not refer to a named type; type hierarchy requires a type SymbolHandle.",
                "Call symbol_resolve for a type name/FQN, then call symbol_type_hierarchy with that handle."));
        }

        // Ancestors live upstream: merge the catalogs of the defining project and
        // the F# projects it transitively references so base types/interfaces in
        // another F# project keep resolving instead of reporting as external.
        var catalog = new List<FSharpCatalogItem>();
        foreach (var scanned in DependencyScope(session.FSharpSnapshot, project!))
        {
            cancellationToken.ThrowIfCancellationRequested();
            catalog.AddRange(await CatalogAsync(
                    session.FSharpSnapshot, scanned, session.FSharpSnapshot.Epoch, cancellationToken)
                .ConfigureAwait(false));
        }

        var byName = new Dictionary<string, FSharpCatalogItem>(StringComparer.Ordinal);
        foreach (var candidate in catalog.Where(c => c.IsContainer))
        {
            byName.TryAdd(candidate.SignatureQualifiedName, candidate);
        }

        var chain = new List<HierarchyItem>();

        var current = item.BaseTypeName;
        while (!string.IsNullOrWhiteSpace(current) && byName.TryGetValue(current, out var parent))
        {
            var success = ToSuccess(parent);
            chain.Add(new HierarchyItem(HierarchyRelationKind.BaseType, success.Handle, success.Summary));
            current = parent.BaseTypeName;
        }

        var stoppedAt = string.IsNullOrWhiteSpace(current) ? null : current;
        var outsideInterfaces = new List<string>();
        foreach (var ifaceName in item.InterfaceNames ?? [])
        {
            if (!byName.TryGetValue(ifaceName, out var iface))
            {
                outsideInterfaces.Add($"'{ifaceName}'");
                continue;
            }

            var success = ToSuccess(iface);
            chain.Add(new HierarchyItem(HierarchyRelationKind.Interface, success.Handle, success.Summary));
        }

        var outsideNames = stoppedAt is null
            ? outsideInterfaces
            : [$"'{stoppedAt}'", .. outsideInterfaces];

        var (page, pageError) = Page(chain, session.Epoch, pageLimit: limit, cursor, "symbol_type_hierarchy", handle,
            emptyMessage: "Type has no base types or interfaces.");
        if (page is not null && outsideNames.Count > 0)
        {
            var head = stoppedAt is not null
                ? $"Base-type chain stops at {string.Join(", ", outsideNames)}"
                : (outsideNames.Count == 1 ? "External interface " : "External interfaces ") +
                  string.Join(", ", outsideNames);
            var verb = outsideNames.Count == 1 ? "is" : "are";
            var note =
                $"{head}, which {verb} outside the searched F# projects; " +
                "external base types and interfaces are not returned.";
            page = page with { Message = page.Items.Count == 0 ? note : page.Message + " " + note };
        }

        return (page, pageError);
    }

    public async Task<(PagedResult<CallerLocationItem>? Success, SymbolQueryError? Error)> FindCallersAsync(
        IWorkspaceSession session,
        string handle,
        bool entireSolution = false,
        int? limit = null,
        string? cursor = null,
        TimeSpan? softBudget = null,
        CancellationToken cancellationToken = default)
    {
        using var epochHold = EnterRequest(session.FSharpSnapshot.Epoch);
        var (item, project, _, error) = await TryResolveWithCheckAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        if (item!.IsContainer)
        {
            return (null, new SymbolNotFoundError(
                "Handle does not refer to a method; callers require a method SymbolHandle.",
                "Call symbol_resolve for a method name/FQN, then call symbol_find_callers with that handle."));
        }

        var pageLimit = limit is null or < 1
            ? LanguageAdapters.DefaultMemberPageLimit
            : Math.Min(limit.Value, LanguageAdapters.MaxMemberPageLimit);
        var budget = softBudget ?? (entireSolution
            ? _softBudgets.FindRefsEntireSolution
            : _softBudgets.FindRefsScoped);

        var incompleteFiles = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var (page, scanError) = await ScanProjectsAsync<CallerLocationItem>(
            session,
            handle,
            project!,
            entireSolution,
            pageLimit,
            cursor,
            budget,
            "symbol_find_callers",
            entireSolution ? "callers-entire" : "callers-closure",
            (scannedCheck, catalog, scanned, ct) => CallerHitsAsync(
                scannedCheck, catalog, scanned, item!, session.FSharpSnapshot, incompleteFiles, ct),
            "No callers were found.",
            cancellationToken,
            () => incompleteFiles.Count == 0).ConfigureAwait(false);
        if (page is not null && incompleteFiles.Count > 0)
        {
            var names = string.Join(", ", incompleteFiles.Take(5));
            if (incompleteFiles.Count > 5) names += $", and {incompleteFiles.Count - 5} more";
            var message = page.Message
                .Replace("Page complete.", "Caller page returned.", StringComparison.Ordinal)
                .Replace("No callers were found.", "No reliably attributed callers were found.", StringComparison.Ordinal);
            page = page with { Message = message + $" Caller attribution incomplete in: {names}." };
        }
        return (page, scanError);
    }

    private async Task<IReadOnlyList<CallerLocationItem>> CallerHitsAsync(
        FSharpCheckProjectResults check,
        IReadOnlyList<FSharpCatalogItem> items,
        FSharpProjectSnapshot scanned,
        FSharpCatalogItem item,
        FSharpWorkspaceSnapshot snapshot,
        ISet<string> incompleteFiles,
        CancellationToken cancellationToken)
    {
        var catalog = FlattenCatalog(items).ToList();
        foreach (var diagnostic in check.Diagnostics)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (diagnostic.Severity.IsError &&
                string.Equals(diagnostic.Subcategory, "parse", StringComparison.OrdinalIgnoreCase))
                incompleteFiles.Add(string.IsNullOrWhiteSpace(diagnostic.FileName) ? scanned.Name : diagnostic.FileName);
        }
        var uses = check.GetAllUsesOfAllSymbols(cancellationToken).ToList();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var matchingByFile = new Dictionary<string, List<FSharpSymbolUse>>(comparer);
        foreach (var use in uses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (use.IsFromDefinition || !SameSymbolUse(use.Symbol, item, scanned, catalog, snapshot)) continue;
            var path = CallerPathKey(use.FileName);
            if (!matchingByFile.TryGetValue(path, out var fileUses))
                matchingByFile[path] = fileUses = [];
            fileUses.Add(use);
        }
        if (matchingByFile.Count == 0) return [];
        var definitionsByFile = matchingByFile.Keys
            .ToDictionary(path => path, _ => new List<FSharpSymbolUse>(), comparer);
        foreach (var use in uses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (use.IsFromDefinition && use.Symbol is FSharpMemberOrFunctionOrValue &&
                definitionsByFile.TryGetValue(CallerPathKey(use.FileName), out var definitions))
                definitions.Add(use);
        }
        var hits = new List<CallerLocationItem>();
        var summaries = new Dictionary<FSharpCatalogItem, SymbolResolveSuccess>();
        foreach (var (filePath, fileUses) in matchingByFile)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = scanned.Documents.FirstOrDefault(d => SameIdentityPath(d.Path, filePath));
            if (document is null)
            {
                incompleteFiles.Add(filePath);
                continue;
            }

            var text = document.Text;
            var lines = LineStarts(text);
            var parsed = await ParseSnapshotFileAsync(snapshot, scanned, document.Path, text, cancellationToken)
                .ConfigureAwait(false);
            if (parsed.ParseHadErrors) incompleteFiles.Add(document.Path);
            var diagnostics = parsed.Diagnostics.Where(d => d.Severity.IsError)
                .Select(d => RangeOffsets(d.Range, lines, text.Length)).ToArray();
            var navigation = parsed.GetNavigationItems().Declarations
                .SelectMany(d => new[] { d.Declaration }.Concat(d.Nested))
                .Where(d => d.Kind.IsMethod || d.Kind.IsProperty || d.Kind.IsField || d.Kind.IsOther)
                .ToLookup(d => CallerNameKey(d.LogicalName), StringComparer.Ordinal);
            var intervals = new List<CallerInterval>();
            if (definitionsByFile.TryGetValue(filePath, out var definitions))
            {
                foreach (var definition in definitions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var candidate = MatchCatalog(catalog, definition.Symbol);
                    var identifier = RangeOffsets(definition.Range, lines, text.Length);
                    if (candidate is null || identifier is null) continue;
                    (int Start, int End)? bounds = null;
                    foreach (var declaration in navigation[CallerNameKey(candidate.DisplayName)])
                    {
                        if (!NavigationNameMatches(declaration, candidate.DisplayName)) continue;
                        var range = RangeOffsets(declaration.Range, lines, text.Length);
                        if (range is null || range.Value.Start > identifier.Value.Start ||
                            range.Value.End <= identifier.Value.Start) continue;
                        if (bounds is null || range.Value.End - range.Value.Start < bounds.Value.End - bounds.Value.Start)
                            bounds = range;
                    }
                    if (bounds is null)
                    {
                        var position = global::FSharp.Compiler.Text.PositionModule.mkPos(
                            definition.Range.StartLine, definition.Range.StartColumn);
                        var found = ParsedInputModule.tryNode(position, parsed.ParseTree);
                        if (found is not null)
                        {
                            foreach (var node in new[] { found.Value.Item1 }.Concat(found.Value.Item2))
                            {
                                if (node is not SyntaxNode.SynBinding binding) continue;
                                var head = RangeOffsets(binding.Item.RangeOfHeadPattern, lines, text.Length);
                                var range = RangeOffsets(binding.Item.RangeOfBindingWithRhs, lines, text.Length);
                                if (head is null || range is null || head.Value.Start > identifier.Value.Start ||
                                    head.Value.End <= identifier.Value.Start) continue;
                                if (bounds is null || range.Value.End - range.Value.Start < bounds.Value.End - bounds.Value.Start)
                                    bounds = range;
                            }
                        }
                    }
                    if (bounds is null || (parsed.ParseHadErrors && diagnostics.Length == 0) ||
                        diagnostics.Any(d => d is null ||
                        (d.Value.Start < bounds.Value.End && d.Value.End >= bounds.Value.Start))) continue;
                    intervals.Add(new CallerInterval(bounds.Value.Start, bounds.Value.End, candidate));
                }
            }
            intervals.Sort((a, b) => a.Start.CompareTo(b.Start));
            var maxEnds = new int[intervals.Count];
            for (var i = 0; i < intervals.Count; i++)
                maxEnds[i] = i == 0 ? intervals[i].End : Math.Max(maxEnds[i - 1], intervals[i].End);
            foreach (var use in fileUses)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var callRange = RangeOffsets(use.Range, lines, text.Length);
                if (callRange is null)
                {
                    incompleteFiles.Add(document.Path);
                    continue;
                }
                var lo = 0;
                var hi = intervals.Count;
                while (lo < hi)
                {
                    var mid = lo + (hi - lo) / 2;
                    if (intervals[mid].Start <= callRange.Value.Start) lo = mid + 1;
                    else hi = mid;
                }
                CallerInterval? caller = null;
                for (var i = lo - 1; i >= 0 && maxEnds[i] >= callRange.Value.End; i--)
                {
                    var candidate = intervals[i];
                    if (candidate.End >= callRange.Value.End &&
                        (caller is null || candidate.End - candidate.Start < caller.End - caller.Start))
                        caller = candidate;
                }
                if (caller is null) continue;
                if (!summaries.TryGetValue(caller.Item, out var success))
                    summaries[caller.Item] = success = ToSuccess(caller.Item);
                var loc = ToUseSpan(text, use.Range, use.Symbol,
                    callRange.Value.Start, callRange.Value.End - callRange.Value.Start);
                hits.Add(new CallerLocationItem(
                    DeclarationAvailability.InSource, SymbolOrigin.Handwritten, document.Path,
                    loc.Start, loc.Length, loc.Line, loc.Column, loc.EndLine, loc.EndColumn,
                    scanned.ProjectId, success.Handle, success.Summary));
            }
        }

        return hits;
    }

    private sealed record CallerInterval(int Start, int End, FSharpCatalogItem Item);

    private static string CallerNameKey(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot < 0 ? name : name[(dot + 1)..];
    }

    private static string CallerPathKey(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private async Task<(FSharpCatalogItem? Item, FSharpProjectSnapshot? Project, FSharpCheckProjectResults? Check, SymbolQueryError? Error)>
        TryResolveWithCheckAsync(IWorkspaceSession session, string handle, CancellationToken cancellationToken)
    {
        if (!SymbolHandle.TryParse(handle, out var parsed, out var parseError) || parsed is null)
        {
            return (null, null, null, new InvalidSymbolHandleError(
                parseError ?? "Handle format or checksum is invalid.",
                "Call symbol_resolve with a name/FQN to obtain a fresh SymbolHandle; do not invent handles."));
        }

        if (!string.Equals(parsed.Language, LanguageAdapters.FSharpLanguage, StringComparison.Ordinal))
        {
            return (null, null, null, new InvalidSymbolHandleError(
                $"Unsupported language '{parsed.Language}'.",
                "Call symbol_resolve for an F# symbol to obtain a fsharp handle."));
        }

        var project = session.FSharpSnapshot.FindProject(parsed.ProjectId);
        if (project is null)
        {
            return (null, null, null, new SymbolNotFoundError(
                $"No F# project '{parsed.ProjectId}' is in the ready workspace.",
                "Call workspace_list_projects, then symbol_resolve for an F# symbol."));
        }

        var (catalog, check, _) = await CheckProjectAsync(session.FSharpSnapshot, project, session.FSharpSnapshot.Epoch, cancellationToken).ConfigureAwait(false);
        catalog = FlattenCatalog(catalog).ToList();
        var hit = catalog.FirstOrDefault(item =>
            string.Equals(item.SignatureQualifiedName, parsed.SignatureQualifiedName, StringComparison.Ordinal) ||
            string.Equals(item.DisplayName, parsed.SignatureQualifiedName, StringComparison.Ordinal) ||
            item.SignatureQualifiedName.EndsWith("." + parsed.SignatureQualifiedName, StringComparison.Ordinal));
        if (hit is null)
        {
            return (null, project, check, new SymbolNotFoundError(
                $"Symbol '{parsed.SignatureQualifiedName}' was not found in project '{parsed.ProjectId}'.",
                "Call symbol_resolve with a name/FQN to obtain a fresh SymbolHandle."));
        }

        return (hit, project, check, null);
    }

    private static bool SameSymbol(FSharpSymbol symbol, FSharpCatalogItem item)
    {
        if (item.Symbol is null)
        {
            return false;
        }

        var normalized = NormalizeAccessor(symbol);
        var definition = NormalizeAccessor(item.Symbol);
        if (definition is FSharpMemberOrFunctionOrValue { IsConstructor: true })
        {
            if (normalized is not FSharpMemberOrFunctionOrValue { IsConstructor: true } constructor ||
                constructor.DeclaringEntity is not { } owner)
            {
                return false;
            }
            var constructorName = MemberFullName(owner.Value, constructor);
            if (!string.Equals(constructorName, item.SignatureQualifiedName, StringComparison.Ordinal))
            {
                return false;
            }
        }
        if (normalized.IsEffectivelySameAs(definition))
        {
            return true;
        }

        var assembly = normalized.Assembly;
        var definingAssembly = definition.Assembly;
        if (string.IsNullOrWhiteSpace(assembly.QualifiedName) ||
            !string.Equals(assembly.QualifiedName, definingAssembly.QualifiedName, StringComparison.Ordinal) ||
            (assembly.FileName is not null && definingAssembly.FileName is not null &&
             !SameIdentityPath(assembly.FileName.Value, definingAssembly.FileName.Value)) ||
            normalized.DeclarationLocation is not { } declaration ||
            definition.DeclarationLocation is not { } definitionLocation ||
            !SameIdentityPath(declaration.Value.FileName, definitionLocation.Value.FileName))
        {
            return false;
        }

        if (normalized is FSharpMemberOrFunctionOrValue member)
        {
            if (member.DeclaringEntity is not { } declaringEntity)
            {
                return false;
            }

            var owner = declaringEntity.Value;
            var resolved = ResolveAccessor(member, owner) ?? member;
            var key = MemberFullName(owner, resolved);
            if (string.Equals(key, item.SignatureQualifiedName, StringComparison.Ordinal)
                || string.Equals(key + ":" + FormatReturnType(resolved), item.SignatureQualifiedName, StringComparison.Ordinal))
            {
                return true;
            }

            var loc = resolved.DeclarationLocation;
            return string.Equals(
                key + "@" + loc.StartLine + ":" + loc.StartColumn,
                item.SignatureQualifiedName,
                StringComparison.Ordinal);
        }

        var name = normalized is FSharpEntity entity ? EntityFullName(entity) : normalized.FullName;
        if (!string.IsNullOrWhiteSpace(name))
        {
            return string.Equals(name, item.SignatureQualifiedName, StringComparison.Ordinal);
        }

        return string.Equals(normalized.DisplayName, item.DisplayName, StringComparison.Ordinal)
            && SameDeclarationFile(normalized, item);
    }

    private static FSharpSymbol NormalizeAccessor(FSharpSymbol symbol) =>
        symbol is FSharpMemberOrFunctionOrValue member && member.DeclaringEntity is { } declaringEntity
            ? ResolveAccessor(member, declaringEntity.Value) ?? member
            : symbol;

    private static bool SameDeclarationFile(FSharpSymbol symbol, FSharpCatalogItem item)
    {
        if (symbol.DeclarationLocation is not { } declarationLocation)
        {
            return false;
        }

        var declaredFile = declarationLocation.Value.FileName;
        return item.Locations.Any(location =>
            location.FilePath is not null && SameIdentityPath(location.FilePath, declaredFile));
    }

    private static FSharpCatalogItem? MatchCatalog(IReadOnlyList<FSharpCatalogItem> catalog, FSharpSymbol symbol)
    {
        var hits = catalog.Where(item => SameSymbol(symbol, item)).ToList();
        return hits.FirstOrDefault(static item => !item.IsContainer) ?? hits.FirstOrDefault();
    }

    private static bool RangeContains(FcsRange outer, FcsRange inner)
    {
        var startsBeforeOrAt =
            outer.StartLine < inner.StartLine ||
            (outer.StartLine == inner.StartLine && outer.StartColumn <= inner.StartColumn);
        var endsAfterOrAt =
            outer.EndLine > inner.EndLine ||
            (outer.EndLine == inner.EndLine && outer.EndColumn >= inner.EndColumn);
        return startsBeforeOrAt && endsAfterOrAt;
    }

    private static bool RangeEquals(FcsRange left, FcsRange right) =>
        left.StartLine == right.StartLine &&
        left.StartColumn == right.StartColumn &&
        left.EndLine == right.EndLine &&
        left.EndColumn == right.EndColumn;

    private static int RangeSize(FcsRange range) =>
        ((range.EndLine - range.StartLine) * 1_000_000) + (range.EndColumn - range.StartColumn);

    private ReferenceLocationItem ToReference(
        long epoch, string projectId, string file, FcsRange range, string kind, FSharpSymbol symbol)
    {
        var loc = ToLocation(epoch, file, range, symbol);
        return new ReferenceLocationItem(
            loc.DeclarationAvailability,
            loc.Origin,
            loc.FilePath,
            loc.Start,
            loc.Length,
            loc.Line,
            loc.Column,
            loc.EndLine,
            loc.EndColumn,
            projectId,
            kind);
    }

    private SymbolLocation ToLocation(long epoch, string file, FcsRange range, FSharpSymbol? symbol = null)
    {
        if (TryGetSnapshot(epoch, file, out var path, out var text))
        {
            var span = ToUseSpan(text, range, symbol);
            return new SymbolLocation(
                DeclarationAvailability.InSource,
                SymbolOrigin.Handwritten,
                path,
                span.Start,
                span.Length,
                span.Line,
                span.Column,
                span.EndLine,
                span.EndColumn);
        }

        // No snapshot text: keep FilePath but leave every coordinate null — a
        // location never mixes null and non-null coordinate systems.
        return new SymbolLocation(
            DeclarationAvailability.InSource,
            SymbolOrigin.Handwritten,
            string.IsNullOrWhiteSpace(file) ? null : file,
            null,
            null,
            null,
            null,
            null,
            null);
    }

    private static (int Start, int Length, int Line, int Column, int EndLine, int EndColumn) ToUseSpan(
        string text, FcsRange range, FSharpSymbol? symbol)
    {
        var (start, length) = ToSpan(text, range);
        return ToUseSpan(text, range, symbol, start, length);
    }

    private static (int Start, int Length, int Line, int Column, int EndLine, int EndColumn) ToUseSpan(
        string text, FcsRange range, FSharpSymbol? symbol, int start, int length)
    {
        var normalized = symbol is null ? null : NormalizeAccessor(symbol);
        if (range.StartLine == range.EndLine &&
            normalized is FSharpMemberOrFunctionOrValue or FSharpField or FSharpUnionCase)
        {
            var name = normalized.DisplayName;
            var slice = text.Substring(start, length);
            if (!string.IsNullOrEmpty(name) && slice.EndsWith("." + name, StringComparison.Ordinal) &&
                slice.Split('.').All(PrettyNaming.IsIdentifierName))
            {
                return (start + length - name.Length, name.Length, range.EndLine,
                    range.EndColumn - name.Length + 1, range.EndLine, range.EndColumn + 1);
            }
        }
        return (start, length, range.StartLine, range.StartColumn + 1, range.EndLine, range.EndColumn + 1);
    }

    private static (PagedResult<T>? Success, SymbolQueryError? Error) Page<T>(
        IReadOnlyList<T> items,
        long epoch,
        int? pageLimit,
        string? cursor,
        string tool,
        string queryId,
        string emptyMessage,
        bool truncatedByBudget = false)
    {
        var limit = pageLimit is null or < 1
            ? LanguageAdapters.DefaultMemberPageLimit
            : Math.Min(pageLimit.Value, LanguageAdapters.MaxMemberPageLimit);
        return SoftBudgetPage.Page(
            items,
            epoch,
            truncatedByBudget,
            cursor,
            limit,
            tool,
            queryId,
            emptyMessage,
            "Page complete.",
            scanIncomplete: truncatedByBudget);
    }

    /// <summary>
    /// Cross-project scan with project-stage paging: the cursor's document index is
    /// the index into the ordered scope project list, its location offset pages the
    /// hits of that project. The budget is checked before scanning the next project —
    /// the project at the resumed stage always completes so the cursor advances.
    /// Completed scans are cached per (epoch, handle, scope) like the Roslyn finder.
    /// </summary>
    private async Task<(PagedResult<T>? Success, SymbolQueryError? Error)> ScanProjectsAsync<T>(
        IWorkspaceSession session,
        string handle,
        FSharpProjectSnapshot defining,
        bool entireSolution,
        int pageLimit,
        string? cursor,
        TimeSpan budget,
        string tool,
        string scopeKey,
        Func<FSharpCheckProjectResults, IReadOnlyList<FSharpCatalogItem>, FSharpProjectSnapshot, CancellationToken,
            Task<IReadOnlyList<T>>> collect,
        string emptyMessage,
        CancellationToken cancellationToken,
        Func<bool>? canCache = null)
    {
        if (!SoftBudgetPage.TryReadFindRefs(
                cursor,
                session.Epoch,
                entireSolution,
                tool,
                handle,
                out var stage,
                out var locOffset,
                out _,
                out var cursorError,
                scopeMismatchMessage: "Cursor scope does not match the entireSolution parameter for this request."))
        {
            return (null, cursorError);
        }

        var scope = ScanScope(session.FSharpSnapshot, defining, entireSolution);
        if (stage > scope.Count || (stage == scope.Count && locOffset > 0))
        {
            return (null, new StaleCursorError(
                "Cursor project index is past the end of the scoped project list.",
                $"Call {tool} again without a cursor to start a fresh page."));
        }

        var epoch = session.FSharpSnapshot.Epoch;
        var cache = session as IWorkspaceSessionCaches;
        var truncatedByBudget = false;
        var scannedThrough = scope.Count;
        if (cache?.FindHits.TryGetByDocument(session.Epoch, handle, scopeKey, out IReadOnlyList<IReadOnlyList<T>>? byProject) != true ||
            byProject is null)
        {
            var filled = new IReadOnlyList<T>[scope.Count];
            for (var i = 0; i < filled.Length; i++)
            {
                filled[i] = [];
            }

            var clock = Stopwatch.StartNew();
            var index = stage;
            for (; index < scope.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (index > stage && clock.Elapsed >= budget)
                {
                    truncatedByBudget = true;
                    break;
                }

                var scanned = scope[index];
                var (items, scannedCheck, _) = await CheckProjectAsync(
                        session.FSharpSnapshot, scanned, epoch, cancellationToken)
                    .ConfigureAwait(false);
                filled[index] = scannedCheck is null
                    ? []
                    : await collect(scannedCheck, items, scanned, cancellationToken).ConfigureAwait(false);
            }

            scannedThrough = index;
            byProject = filled;
            if (!truncatedByBudget && stage == 0 && locOffset == 0 && (canCache is null || canCache()))
            {
                cache?.FindHits.SetByDocument(session.Epoch, handle, scopeKey, byProject);
            }
        }
        else
        {
            scannedThrough = scope.Count;
        }

        if (stage < scannedThrough && locOffset > byProject![stage].Count)
        {
            return (null, new StaleCursorError(
                "Cursor location offset is past the end of hits for a project stage.",
                $"Call {tool} again without a cursor to start a fresh page."));
        }

        var (page, exhausted, nextStage, nextLoc) = FinderDocumentScan.Slice(
            byProject!, stage, locOffset, pageLimit, scannedThrough);
        var result = SoftBudgetPage.Finish(
            page,
            moreItems: !exhausted,
            budgetHit: truncatedByBudget,
            () => FindRefsPageCursor.Encode(session.Epoch, entireSolution, nextStage, nextLoc, tool, handle),
            tool,
            page.Count == 0 ? emptyMessage : "Page complete.");
        return (result with { Message = result.Message + ForeignDependentsNote(defining) }, null);
    }

    /// <summary>
    /// Ordered scan list: default scope is the defining project then its F#
    /// dependents (transitive, alphabetical); entireSolution is every F# project.
    /// Ordering is deterministic so a cursor's project index survives across calls.
    /// </summary>
    private static IReadOnlyList<FSharpProjectSnapshot> ScanScope(
        FSharpWorkspaceSnapshot snapshot,
        FSharpProjectSnapshot defining,
        bool entireSolution)
    {
        if (entireSolution)
        {
            return snapshot.Projects
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .ThenBy(p => p.ProjectId, StringComparer.Ordinal)
                .ToArray();
        }

        return
        [
            defining,
            .. FSharpDependents(snapshot, defining)
        ];
    }

    private static IEnumerable<FSharpProjectSnapshot> FSharpDependents(
        FSharpWorkspaceSnapshot snapshot,
        FSharpProjectSnapshot defining) =>
        snapshot.Projects
            .Where(project => !string.Equals(project.ProjectId, defining.ProjectId, StringComparison.OrdinalIgnoreCase))
            .Where(project =>
                defining.DependentProjects.Any(dependent =>
                    string.Equals(dependent.Language, LanguageAdapters.FSharpLanguage, StringComparison.Ordinal) &&
                    string.Equals(dependent.ProjectId, project.ProjectId, StringComparison.OrdinalIgnoreCase)) ||
                DependencyScope(snapshot, project).Any(dependency =>
                    string.Equals(dependency.ProjectId, defining.ProjectId, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ThenBy(p => p.ProjectId, StringComparer.Ordinal);

    /// <summary>The transitive F# project-reference closure of the defining project
    /// (where base types and interfaces live), defining project first.</summary>
    private static IReadOnlyList<FSharpProjectSnapshot> DependencyScope(
        FSharpWorkspaceSnapshot snapshot,
        FSharpProjectSnapshot defining)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { defining.ProjectId };
        var scope = new List<FSharpProjectSnapshot> { defining };
        var frontier = new Queue<FSharpProjectSnapshot>();
        frontier.Enqueue(defining);
        while (frontier.Count > 0)
        {
            var current = frontier.Dequeue();
            foreach (var reference in current.ProjectReferences)
            {
                if (!seen.Add(reference.ProjectId))
                {
                    continue;
                }

                var dep = snapshot.FindProject(reference.ProjectId);
                if (dep is not null)
                {
                    scope.Add(dep);
                    frontier.Enqueue(dep);
                }
            }

            foreach (var path in current.References)
            {
                var owners = snapshot.ProjectOutputs
                    .Where(output => output.Paths.Any(candidate => SameIdentityPath(candidate, path)))
                    .Select(output => snapshot.FindProject(output.ProjectId))
                    .OfType<FSharpProjectSnapshot>()
                    .Take(2).ToArray();
                if (owners.Length != 1 || !seen.Add(owners[0].ProjectId))
                {
                    continue;
                }
                scope.Add(owners[0]);
                frontier.Enqueue(owners[0]);
            }
        }

        return scope;
    }

    /// <summary>Dependent projects that are not F# can never be searched — name the gap.</summary>
    private static string ForeignDependentsNote(FSharpProjectSnapshot project)
    {
        var foreign = project.DependentProjects
            .Where(d => !string.Equals(d.Language, LanguageAdapters.FSharpLanguage, StringComparison.Ordinal))
            .ToList();
        return foreign.Count == 0
            ? string.Empty
            : $" C#/VB dependent projects were not searched: {DescribeDependents(foreign)}.";
    }

    private static bool SameSymbolUse(
        FSharpSymbol symbol,
        FSharpCatalogItem item,
        FSharpProjectSnapshot scanned,
        IReadOnlyList<FSharpCatalogItem> local,
        FSharpWorkspaceSnapshot snapshot)
    {
        if (!SameSymbol(symbol, item))
        {
            return false;
        }

        if (string.Equals(scanned.ProjectId, item.ProjectId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (local.Any(candidate =>
                string.Equals(candidate.SignatureQualifiedName, item.SignatureQualifiedName, StringComparison.Ordinal) &&
                SameSymbol(symbol, candidate)))
        {
            return false;
        }

        var defining = snapshot.FindProject(item.ProjectId);
        return defining is not null &&
            (defining.DependentProjects.Any(dependent =>
                 string.Equals(dependent.ProjectId, scanned.ProjectId, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(dependent.Language, LanguageAdapters.FSharpLanguage, StringComparison.Ordinal)) ||
             DependencyScope(snapshot, scanned).Any(dependency =>
                 string.Equals(dependency.ProjectId, item.ProjectId, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool SameIdentityPath(string left, string right)
    {
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
