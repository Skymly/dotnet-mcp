using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Rename;

namespace DotNetMcp.Core;

public sealed partial class RoslynLanguageAdapter : ILanguageAdapter
{
    public const string CSharpLanguage = "csharp";
    public const string VbLanguage = "vb";
    public const string FSharpLanguage = "fsharp";
    public const int DefaultMemberPageLimit = 50;
    public const int MaxMemberPageLimit = 100;
    private const int MaxCachedSymbols = 256;
    private static readonly ConditionalWeakTable<Compilation, CompilationSymbols> ResolvedSymbols = new();
    private static readonly ConditionalWeakTable<Project, ConditionalWeakTable<ISymbol, SymbolResolveSuccess>>
        SymbolProjections = new();
    public static readonly TimeSpan DependencyClosureSoftBudget =
        SoftBudgetOptions.Default.FindRefsScoped;
    public static readonly TimeSpan EntireSolutionSoftBudget =
        SoftBudgetOptions.Default.FindRefsEntireSolution;
    public static readonly SymbolRenameOptions DefaultRenameOptions = new(
        RenameOverloads: false,
        RenameInStrings: false,
        RenameInComments: false,
        RenameFile: false);

    private readonly GeneratorQueryService _generators;
    private readonly SoftBudgetOptions _softBudgets;
    public RoslynLanguageAdapter(
        GeneratorQueryService generators,
        SoftBudgetOptions? softBudgets = null)
    {
        _generators = generators;
        _softBudgets = softBudgets ?? SoftBudgetOptions.Default;
    }

    public bool OwnsLanguage(string languageToken) =>
        IsSupportedLanguageToken(languageToken);

    public bool OwnsProject(Project project) =>
        IsSupportedRoslynLanguage(project.Language);

    public bool SupportsCodeRefactoring => true;

    public bool SupportsDiagnosticFix => true;

    public bool SupportsSourceGenerators => true;

    public bool SupportsDynamicInvocations => true;

    public async Task<(SymbolResolveSuccess? Success, SymbolQueryError? Error)> ResolveByNameAsync(
        IWorkspaceSession session,
        string name,
        string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        var callerCancellation = ResolveBudgetContext.CallerCancellation.Value ?? cancellationToken;
        callerCancellation.ThrowIfCancellationRequested();
        using var deadline = ResolveBudgetContext.CallerCancellation.Value is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        if (deadline is not null)
        {
            if (_softBudgets.SingleProjectCompile <= TimeSpan.Zero) deadline.Cancel();
            else deadline.CancelAfter(_softBudgets.SingleProjectCompile);
        }
        var budgetToken = deadline?.Token ?? cancellationToken;
        var matches = new List<(Project Project, ISymbol Symbol)>();
        try
        {
            var result = await ResolveByNameCoreAsync(session, name, projectId, matches, budgetToken)
                .ConfigureAwait(false);
            callerCancellation.ThrowIfCancellationRequested();
            if (result.Error is SoftBudgetExceededError) return result;
            budgetToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!callerCancellation.IsCancellationRequested && budgetToken.IsCancellationRequested)
        {
            var projects = session.Solution.Projects
                .Where(p => IsSupportedRoslynLanguage(p.Language))
                .Where(p => string.IsNullOrWhiteSpace(projectId) ||
                    string.Equals(p.Id.Id.ToString("D"), projectId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var candidates = matches.Select(m => m.Project.Id.Id.ToString("D")).Distinct().Take(5).ToArray();
            var warm = session is IWorkspaceSessionCaches cache
                ? projects.Take(5).Where(p => cache.CompilationCache.TryGet(p.Id, out _))
                    .Select(p => p.Id.Id.ToString("D")).ToArray()
                : [];
            var candidateText = candidates.Length == 0 ? "" : $" Candidates observed in projectId(s): {string.Join(", ", candidates)}.";
            var hintText = warm.Length == 0 ? "" : $" Unverified warm scope projectId(s): {string.Join(", ", warm)}.";
            var coverage = projects.Length == 0 ? "" : $" Not scanned or coverage unverified in sampled scope: {DescribeUnscanned(projects.Take(5).Select(p => p.Name).ToArray())}.";
            var suggestion = warm.Length == 0
                ? "Pass projectId from workspace_list_projects, or retry symbol_resolve."
                : $"Unverified scope hint: retry symbol_resolve with projectId '{warm[0]}'.";
            return (null, new SoftBudgetExceededError(
                $"Timed out while resolving '{name}'.{candidateText}{hintText}{coverage}", suggestion)
            {
                PartialResolve = PartialMatches(matches, projects),
            });
        }
    }

    private async Task<(SymbolResolveSuccess? Success, SymbolQueryError? Error)> ResolveByNameCoreAsync(
        IWorkspaceSession session, string name, string? projectId,
        List<(Project Project, ISymbol Symbol)> matches, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return (null, new SymbolNotFoundError(
                "Symbol name is empty.",
                "Pass a type or member name / FQN to symbol_resolve."));
        }

        var solution = session.Solution;
        var projects = FilterProjects(solution, projectId, out var projectFilterError, cancellationToken);
        if (projectFilterError is not null)
        {
            return (null, projectFilterError);
        }

        var query = name.Trim();
        ResolveScanOutcome outcome;
        if (string.IsNullOrWhiteSpace(projectId))
        {
            outcome = await CollectResolveMatchesAsync(session, projects, query, matches, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            foreach (var project in projects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await AddResolveMatchesAsync(session, project, query, matches, cancellationToken)
                    .ConfigureAwait(false);
            }

            outcome = ResolveScanOutcome.Complete;
        }

        var memberHint = query.Contains('.')
            ? " For a 'Type.Member' name, resolve the type part with symbol_resolve first, then call symbol_members on its handle."
            : string.Empty;

        if (outcome.TimedOut && matches.Count > 0)
        {
            var ids = matches.Select(m => m.Project.Id.Id.ToString("D")).Distinct().Take(5).ToArray();
            return (null, new SoftBudgetExceededError(
                $"Timed out while resolving '{name}' after finding a candidate in projectId(s): {string.Join(", ", ids)}{outcome.DescribeCoverage()}.",
                $"Call symbol_resolve with projectId '{ids[0]}' to use the found candidate, or pick another listed projectId." + memberHint)
            {
                PartialResolve = PartialMatches(matches, outcome.UnscannedProjects),
            });
        }

        if (matches.Count == 0)
        {
            if (outcome.TimedOut)
            {
                return (null, new SoftBudgetExceededError(
                    $"Timed out while resolving '{name}' before any match was found{outcome.DescribeCoverage()}.",
                    "Pass projectId from workspace_list_projects, or retry symbol_resolve." + memberHint)
                {
                    PartialResolve = PartialMatches(matches, outcome.UnscannedProjects),
                });
            }

            return (null, new SymbolNotFoundError(
                $"No symbol named '{name}' was found in the ready workspace.",
                "Confirm the name/FQN, or pass projectId from workspace_list_projects, then call symbol_resolve again." + memberHint));
        }

        for (var i = 0; i < matches.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (usageProject, candidate) = matches[i];
            matches[i] = await SourceOwnerAsync(solution, usageProject, candidate, cancellationToken)
                .ConfigureAwait(false);
        }
        matches = matches
            .DistinctBy(m => (m.Project.Id.Id, HandleSignature(m.Symbol), m.Symbol.ContainingAssembly?.Identity))
            .ToList();

        if (matches.Count > 1)
        {
            var projectIds = matches.Select(m => m.Project.Id.Id.ToString("D")).Distinct().ToList();
            if (projectIds.Count > 1)
            {
                var ids = string.Join(", ", projectIds);
                return (null, new SymbolAmbiguousError(
                    $"Symbol '{name}' matched {matches.Count} candidates across projectId(s): {ids}.",
                    "Pass projectId (and a more specific FQN if needed) to symbol_resolve to disambiguate."));
            }

            var signatures = matches
                .Select(m => m.Symbol.ToDisplayString(SymbolDisplayFormats.SignatureQualified))
                .Distinct()
                .ToList();
            var listed = string.Join("; ", signatures.Take(5)) + (signatures.Count > 5 ? "; …" : string.Empty);
            return (null, new SymbolAmbiguousError(
                $"Symbol '{name}' matched {matches.Count} candidates in projectId {projectIds[0]}: {listed}.",
                "Pass a signature-qualified name to symbol_resolve, or resolve the containing type first and call symbol_members on its handle."));
        }

        var (projectHit, symbolHit) = matches[0];
        return (ToSuccess(projectHit, symbolHit), null);
    }

    public async Task<(SymbolResolveSuccess? Success, SymbolQueryError? Error)> GetSummaryAsync(
        IWorkspaceSession session,
        string handle,
        CancellationToken cancellationToken = default)
    {

        var (project, symbol, error) = await TryResolveHandleAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        return (ToSuccess(project!, symbol!), null);
    }

    /// <summary>
    /// Resolve a type SymbolHandle and look up an instance property or field by name.
    /// Returns the member and its type so callers can walk a Binding path in-process.
    /// </summary>
    internal async Task<(TypeMemberLookup? Success, SymbolQueryError? Error)> LookupTypeMemberAsync(
        IWorkspaceSession session,
        string typeHandle,
        string memberName,
        CancellationToken cancellationToken = default)
    {
        var (project, symbol, error) = await TryResolveHandleAsync(session, typeHandle, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        if (symbol is not ITypeSymbol type)
        {
            return (null, new SymbolNotFoundError(
                "Handle does not refer to a type; member lookup requires a type SymbolHandle.",
                "Call symbol_resolve for a type name/FQN, then look up members on that handle."));
        }

        return LookupTypeMember(project!, type, memberName, publicOnly: true);
    }

    internal async Task<(TypeMemberLookup? Success, SymbolQueryError? Error)> LookupTypeMemberAsync(
        IWorkspaceSession session,
        string typeHandle,
        string memberName,
        bool publicOnly,
        CancellationToken cancellationToken = default)
    {
        var (project, symbol, error) = await TryResolveHandleAsync(session, typeHandle, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        if (symbol is not ITypeSymbol type)
        {
            return (null, new SymbolNotFoundError(
                "Handle does not refer to a type; member lookup requires a type SymbolHandle.",
                "Call symbol_resolve for a type name/FQN, then look up members on that handle."));
        }

        return LookupTypeMember(project!, type, memberName, publicOnly);
    }

    /// <summary>
    /// Continue a Binding-path walk from an already-resolved type without a handle round-trip.
    /// </summary>
    internal (TypeMemberLookup? Success, SymbolQueryError? Error) LookupTypeMember(
        Project project,
        ITypeSymbol type,
        string memberName,
        bool publicOnly = true)
    {
        if (string.IsNullOrWhiteSpace(memberName))
        {
            return (null, new MemberNotFoundError(
                "Member name is empty.",
                "Pass a property or field name from the Binding path."));
        }

        var name = memberName.Trim();
        ISymbol? found = null;
        for (var current = type; current is not null; current = current.BaseType)
        {
            found = FindInstancePropertyOrField(current, name, publicOnly);
            if (found is not null)
            {
                break;
            }
        }

        if (found is null)
        {
            foreach (var iface in type.AllInterfaces)
            {
                found = FindInstancePropertyOrField(iface, name, publicOnly);
                if (found is not null)
                {
                    break;
                }
            }
        }

        if (found is null)
        {
            return (null, new MemberNotFoundError(
                $"Type '{type.ToDisplayString(SymbolDisplayFormats.SignatureQualified)}' has no public instance property or field named '{name}'.",
                "Check the Binding path segment against the type's public instance properties and fields."));
        }

        var memberType = found switch
        {
            IPropertySymbol property => property.Type,
            IFieldSymbol field => field.Type,
            _ => null
        };

        if (memberType is null)
        {
            return (null, new MemberNotFoundError(
                $"Member '{name}' on '{type.ToDisplayString(SymbolDisplayFormats.SignatureQualified)}' has no resolvable type.",
                "Check the Binding path segment against the type's public instance properties and fields."));
        }

        return (new TypeMemberLookup(found, memberType, project), null);
    }

    internal SymbolResolveSuccess DescribeSymbol(Project project, ISymbol symbol) =>
        ToSuccess(project, symbol);

    internal string FormatHandle(Project project, ISymbol symbol) =>
        DescribeSymbol(project, symbol).Handle;

    internal Task<(Project? Project, ISymbol? Symbol, SymbolQueryError? Error)> ResolveHandleSymbolAsync(
        IWorkspaceSession session,
        string handle,
        CancellationToken cancellationToken = default) =>
        TryResolveHandleAsync(session, handle, cancellationToken);

    public async Task<(SymbolDefinitionSuccess? Success, SymbolQueryError? Error)> GetDefinitionAsync(
        IWorkspaceSession session,
        string handle,
        CancellationToken cancellationToken = default)
    {

        var (project, symbol, error) = await TryResolveHandleAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        var locations = new List<SymbolLocation>();
        foreach (var location in symbol!.Locations)
        {
            var (mapped, mapError) = await ToSymbolLocationAsync(
                    session, project!, location, cancellationToken)
                .ConfigureAwait(false);
            if (mapError is not null)
            {
                return (null, mapError);
            }

            locations.Add(mapped!);
        }

        if (locations.Count == 0)
        {
            return (null, new DefinitionNotFoundError(
                $"No definition locations were found for '{symbol.ToDisplayString(SymbolDisplayFormats.SignatureQualified)}'.",
                "Confirm the handle with symbol_summary, or call symbol_resolve for a source symbol."));
        }

        return (new SymbolDefinitionSuccess(locations), null);
    }

    public async Task<(PagedResult<MemberListItem>? Success, SymbolQueryError? Error)> GetMembersAsync(
        IWorkspaceSession session,
        string handle,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {

        var epoch = session.Epoch;
        var (project, symbol, error) = await TryResolveHandleAsync(session, handle, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        if (symbol is not INamedTypeSymbol type)
        {
            return (null, new SymbolNotFoundError(
                "Handle does not refer to a named type; member lists require a type SymbolHandle.",
                "Call symbol_resolve for a type name/FQN, then call symbol_members with that handle."));
        }

        var pageLimit = ClampLimit(limit);
        var ordered = type.GetMembers()
            .Where(m => m.Kind is not SymbolKind.NamedType and not SymbolKind.Namespace)
            .Where(m => !m.IsImplicitlyDeclared)
            .Select(static m => (Symbol: m, Signature: SymbolKey(m)))
            .OrderBy(static m => m.Signature, StringComparer.Ordinal)
            .ToArray();

        var (page, pageError) = SoftBudgetPage.Page(
            ordered,
            epoch,
            budgetHit: false,
            cursor,
            pageLimit,
            "symbol_members",
            handle,
            "Type has no listable members.",
            "Member page complete.",
            "the member list");
        if (page is null)
        {
            return (null, pageError);
        }

        var items = new MemberListItem[page.Items.Count];
        for (var i = 0; i < items.Length; i++)
        {
            var success = ToSuccess(project!, page.Items[i].Symbol);
            items[i] = new MemberListItem(success.Handle, success.Summary);
        }

        return (new PagedResult<MemberListItem>(items, page.Truncated, page.NextCursor, page.Message), null);
    }

    private async Task<(SymbolLocation? Location, SymbolQueryError? Error)> ToSymbolLocationAsync(
        IWorkspaceSession session,
        Project project,
        Location location,
        CancellationToken cancellationToken)
    {
        if (location.IsInMetadata)
        {
            return (new SymbolLocation(
                DeclarationAvailability.InMetadata,
                Origin: null,
                FilePath: null,
                Start: null,
                Length: null,
                Line: null,
                Column: null,
                EndLine: null,
                EndColumn: null), null);
        }

        if (!location.IsInSource)
        {
            return (new SymbolLocation(
                DeclarationAvailability.None,
                Origin: null,
                FilePath: null,
                Start: null,
                Length: null,
                Line: null,
                Column: null,
                EndLine: null,
                EndColumn: null), null);
        }

        var tree = location.SourceTree;
        var span = location.SourceSpan;
        var path = tree?.FilePath;
        var (origin, originError) = await ResolveOriginAsync(session, project, tree, cancellationToken)
            .ConfigureAwait(false);
        if (originError is not null)
        {
            return (null, originError);
        }

        // GetLineSpan is the unmapped span: no #line mapping; generated-document
        // trees produce positions inside the generated text, which is the contract.
        var (line, column, endLine, endColumn) = SourcePositions.FromLineSpan(location.GetLineSpan());
        return (new SymbolLocation(
            DeclarationAvailability.InSource,
            origin,
            path,
            span.Start,
            span.Length,
            line,
            column,
            endLine,
            endColumn), null);
    }

    private async Task<(string? Origin, SymbolQueryError? Error)> ResolveOriginAsync(
        IWorkspaceSession session,
        Project project,
        SyntaxTree? tree,
        CancellationToken cancellationToken)
    {
        if (tree is null)
        {
            return (SymbolOrigin.Handwritten, null);
        }

        var generatedDocument = session.Solution.GetDocument(tree) is SourceGeneratedDocument;
        var projectId = project.Id.Id.ToString("D");
        var (identity, matchError) = await _generators
            .MatchSyntaxTreeAsync(session, projectId, tree, cancellationToken)
            .ConfigureAwait(false);

        if (generatedDocument)
        {
            if (identity is not null)
            {
                return (SymbolOrigin.FormatSourceGenerator(identity), null);
            }

            if (matchError is not null)
            {
                return (null, matchError);
            }

            return (null, new CompilationUnavailableError(
                "A source-generated document could not be reconciled to a generator identity via GeneratorDriver.",
                "Retry after workspace_status is ready; if this persists, check analyzer/generator references."));
        }

        if (identity is not null)
        {
            return (SymbolOrigin.FormatSourceGenerator(identity), null);
        }

        // Handwritten trees stay Handwritten even when the generator driver fails.
        return (SymbolOrigin.Handwritten, null);
    }

    public Task<(Project? Project, ISymbol? Symbol, SymbolQueryError? Error)> ResolveHandleAsync(
        IWorkspaceSession session,
        string handle,
        CancellationToken cancellationToken = default) =>
        TryResolveHandleAsync(session, handle, cancellationToken);

    private async Task<(Project? Project, ISymbol? Symbol, SymbolQueryError? Error)> TryResolveHandleAsync(
        IWorkspaceSession session,
        string handle,
        CancellationToken cancellationToken)
    {
        if (!SymbolHandle.TryParse(handle, out var parsed, out var parseError) || parsed is null)
        {
            return (null, null, new InvalidSymbolHandleError(
                parseError ?? "Handle format or checksum is invalid.",
                "Call symbol_resolve with a name/FQN to obtain a fresh SymbolHandle; do not invent handles."));
        }

        if (!IsSupportedLanguageToken(parsed.Language))
        {
            return (null, null, new InvalidSymbolHandleError(
                $"Unsupported language '{parsed.Language}'.",
                "Call symbol_resolve for a C# or VB symbol to obtain a csharp or vb handle."));
        }

        var project = LanguageAdapters.FindProjectById(session.Solution, parsed.ProjectId);
        if (project is null)
        {
            return (null, null, new SymbolNotFoundError(
                $"Project '{parsed.ProjectId}' from the handle is not in the ready workspace.",
                "Confirm the workspace/project, then call symbol_resolve to obtain a new handle."));
        }

        cancellationToken.ThrowIfCancellationRequested();
        Compilation compilation;
        try
        {
            compilation = await session.GetCompilationAsync(project.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return (null, null, new SymbolNotFoundError(
                $"Compilation for project '{parsed.ProjectId}' is unavailable.",
                "Call workspace_status; when ready, call symbol_resolve again."));
        }

        var symbol = FindBySignature(compilation, parsed.SignatureQualifiedName);
        if (symbol is null)
        {
            return (null, null, new SymbolNotFoundError(
                $"Symbol '{parsed.SignatureQualifiedName}' no longer exists in project '{parsed.ProjectId}'.",
                "The code may have changed; call symbol_resolve with the current name/FQN."));
        }

        return (project, symbol, null);
    }

    private static int ClampLimit(int? limit)
    {
        if (limit is null or <= 0)
        {
            return DefaultMemberPageLimit;
        }

        return Math.Min(limit.Value, MaxMemberPageLimit);
    }

    private static string SymbolKey(ISymbol symbol) =>
        symbol.ToDisplayString(SymbolDisplayFormats.SignatureQualified);

    internal static async Task<(Project Project, ISymbol Symbol)> SourceOwnerAsync(
        Solution solution, Project usageProject, ISymbol candidate, CancellationToken cancellationToken)
    {
        var symbol = NormalizePositionSymbol(candidate);
        var owner = ProjectForSymbol(solution, symbol, usageProject, cancellationToken);
        if (owner.Id != usageProject.Id && owner.Language != usageProject.Language)
        {
            var source = await SymbolFinder.FindSourceDefinitionAsync(symbol, solution, cancellationToken)
                .ConfigureAwait(false);
            if (source is not null)
            {
                symbol = NormalizePositionSymbol(source);
                owner = ProjectForSymbol(solution, symbol, owner, cancellationToken);
            }
        }
        return (owner, symbol);
    }

    private static string HandleSignature(ISymbol symbol)
    {
        var definition = NormalizePositionSymbol(symbol);
        var signature = definition.ToDisplayString(SymbolDisplayFormats.SignatureQualified);
        for (var type = definition as INamedTypeSymbol ?? definition.ContainingType;
             type is not null; type = type.ContainingType)
        {
            if (type.IsFileLocal)
            {
                return signature + "|file:" + type.MetadataName;
            }
        }
        return signature;
    }

    private static SymbolResolveSuccess ToSuccess(Project project, ISymbol symbol, ISymbol? handleSymbol = null)
    {
        var projections = SymbolProjections.GetOrCreateValue(project);
        if (handleSymbol is null && projections.TryGetValue(symbol, out var cached))
        {
            return cached;
        }

        var projectId = project.Id.Id.ToString("D");
        var language = LanguageToken(project.Language);
        var signature = HandleSignature(handleSymbol ?? symbol);
        var handle = SymbolHandle.Create(language, projectId, signature);
        var summary = new SymbolSummary(
            Kind: symbol.Kind.ToString(),
            DisplayName: symbol.ToDisplayString(SymbolDisplayFormats.ShortName),
            ContainingSymbol: symbol.ContainingSymbol is null ||
                              symbol.ContainingSymbol is INamespaceSymbol { IsGlobalNamespace: true }
                ? null
                : symbol.ContainingSymbol.ToDisplayString(SymbolDisplayFormats.SignatureQualified),
            Accessibility: symbol.DeclaredAccessibility.ToString(),
            ProjectId: projectId,
            Language: language,
            InteropKind: DetectInteropKind(symbol));

        var projected = new SymbolResolveSuccess(handle.Format(), summary);
        if (handleSymbol is null) projections.TryAdd(symbol, projected);
        return projected;
    }

    internal static string DetectInteropKind(ISymbol symbol)
    {
        if (symbol is not INamedTypeSymbol type)
        {
            return InteropKinds.None;
        }

        if (type.IsComImport)
        {
            return InteropKinds.ComImport;
        }

        if (HasInteropAttribute(type, "System.Runtime.InteropServices.TypeIdentifierAttribute"))
        {
            return InteropKinds.ComInteropWrapper;
        }

        var assembly = type.ContainingAssembly;
        if (assembly is not null)
        {
            foreach (var attr in assembly.GetAttributes())
            {
                var name = attr.AttributeClass?.ToDisplayString(SymbolDisplayFormats.SignatureQualified);
                if (name is "System.Runtime.InteropServices.ImportedFromTypeLibAttribute"
                    or "System.Runtime.InteropServices.PrimaryInteropAssemblyAttribute")
                {
                    return InteropKinds.ComInteropWrapper;
                }
            }
        }

        return InteropKinds.None;
    }

    private static bool HasInteropAttribute(ISymbol symbol, string metadataName) =>
        symbol.GetAttributes().Any(a =>
            string.Equals(a.AttributeClass?.ToDisplayString(SymbolDisplayFormats.SignatureQualified), metadataName, StringComparison.Ordinal));

    public static string LanguageToken(string roslynLanguage) => roslynLanguage switch
    {
        LanguageNames.CSharp => CSharpLanguage,
        LanguageNames.VisualBasic => VbLanguage,
        LanguageNames.FSharp => FSharpLanguage,
        var other => other.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant()
    };

    public static bool IsSupportedLanguageToken(string token) =>
        string.Equals(token, CSharpLanguage, StringComparison.Ordinal) ||
        string.Equals(token, VbLanguage, StringComparison.Ordinal);


    private static ISymbol? FindInstancePropertyOrField(ITypeSymbol type, string name, bool publicOnly)
    {
        var candidates = type.GetMembers(name)
            .Where(m => !m.IsStatic && !m.IsImplicitlyDeclared)
            .Where(m => !publicOnly || m.DeclaredAccessibility == Accessibility.Public)
            .ToArray();

        return candidates.OfType<IPropertySymbol>().FirstOrDefault(p => p.Parameters.Length == 0)
            ?? (ISymbol?)candidates.OfType<IFieldSymbol>().FirstOrDefault();
    }

    public static bool IsSupportedRoslynLanguage(string roslynLanguage) =>
        roslynLanguage is LanguageNames.CSharp or LanguageNames.VisualBasic;


    private async Task<ResolveScanOutcome> CollectResolveMatchesAsync(
        IWorkspaceSession session,
        IReadOnlyList<Project> projects,
        string query,
        List<(Project Project, ISymbol Symbol)> matches,
        CancellationToken cancellationToken)
    {
        var cache = session as IWorkspaceSessionCaches;
        var warmMain = new List<Project>();
        var warmTestLike = new List<Project>();
        var remainingMain = new List<Project>();
        var remainingTestLike = new List<Project>();
        foreach (var project in projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var testLike = IsTestLikeProject(project.Name);
            if (cache is not null && cache.CompilationCache.TryGet(project.Id, out _))
            {
                (testLike ? warmTestLike : warmMain).Add(project);
            }
            else
            {
                (testLike ? remainingTestLike : remainingMain).Add(project);
            }
        }

        AddWarmResolveMatches(cache, warmMain, query, matches, cancellationToken);
        AddWarmResolveMatches(cache, warmTestLike, query, matches, cancellationToken);

        var segment = query.Split('.', 2)[0];
        var named = remainingMain.Where(p => ProjectNameLooksLike(p, segment)).ToList();
        var rest = remainingMain.Except(named).ToList();
        var fileStems = query.Split('(', 2)[0].Split('.').TakeLast(2)
            .Select(static part => part.Split(['`', '<'], 2)[0])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ordered = named.Concat(rest).Concat(remainingTestLike)
            .OrderByDescending(p => p.Documents.Any(d => fileStems.Contains(Path.GetFileNameWithoutExtension(d.Name))))
            .ToArray();

        var scannedIds = new HashSet<ProjectId>();
        var ruledOutIds = new HashSet<ProjectId>();
        var timedOut = false;
        try
        {
            // Cold projects pay a compilation each; classify them through the
            // source-declaration index first so only plausible candidates are
            // compiled (issue #550). The check itself rides the same budget.
            var candidates = await ResolveScanGate
                .ClassifyAsync(ordered, query, cancellationToken)
                .ConfigureAwait(false);

            foreach (var project in ordered)
            {
                if (!candidates.Contains(project.Id))
                {
                    ruledOutIds.Add(project.Id);
                }
            }

            foreach (var project in ordered)
            {
                if (ruledOutIds.Contains(project.Id))
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                await AddResolveMatchesAsync(session, project, query, matches, cancellationToken)
                    .ConfigureAwait(false);
                scannedIds.Add(project.Id);
            }

            // A dotted query can still resolve a metadata symbol (e.g. a BCL type)
            // in a project that declares no such source name. Pay the fallback only
            // when nothing matched — bare names only ever found metadata members
            // there, which were ambiguity noise rather than answers.
            if (matches.Count == 0 && query.Contains('.'))
            {
                foreach (var project in ordered)
                {
                    if (!ruledOutIds.Contains(project.Id))
                    {
                        continue;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    await AddResolveMatchesAsync(session, project, query, matches, cancellationToken)
                        .ConfigureAwait(false);
                    scannedIds.Add(project.Id);
                    ruledOutIds.Remove(project.Id);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
        }

        var unscanned = ordered
            .Where(p => !scannedIds.Contains(p.Id) && !ruledOutIds.Contains(p.Id))
            .ToArray();
        return new ResolveScanOutcome(timedOut, scannedIds.Count, ruledOutIds.Count, unscanned);
    }

    private static PartialSymbolResolve PartialMatches(
        List<(Project Project, ISymbol Symbol)> matches, IReadOnlyList<Project> unscanned) =>
        new(matches.Select(m => ToSuccess(m.Project, m.Symbol)).DistinctBy(m => m.Handle).ToArray(),
            unscanned.Select(p => p.Id.Id.ToString("D")).ToArray());

    private static string DescribeUnscanned(IReadOnlyList<string> names)
    {
        var listed = string.Join(", ", names.Take(5).Select(n => $"'{n}'"));
        return names.Count > 5 ? $"{listed}, and {names.Count - 5} more" : listed;
    }

    private static void AddWarmResolveMatches(
        IWorkspaceSessionCaches? cache,
        IEnumerable<Project> projects,
        string query,
        List<(Project Project, ISymbol Symbol)> matches,
        CancellationToken cancellationToken)
    {
        if (cache is null)
        {
            return;
        }

        foreach (var project in projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!cache.CompilationCache.TryGet(project.Id, out var warm))
            {
                continue;
            }

            AddCompilationMatches(warm, project, query, matches, cancellationToken);
        }
    }

    private static async Task AddResolveMatchesAsync(
        IWorkspaceSession session,
        Project project,
        string query,
        List<(Project Project, ISymbol Symbol)> matches,
        CancellationToken cancellationToken)
    {
        Compilation compilation;
        try
        {
            compilation = await session.GetCompilationAsync(project.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        AddCompilationMatches(compilation, project, query, matches, cancellationToken);
    }

    private static void AddCompilationMatches(
        Compilation compilation,
        Project project,
        string query,
        List<(Project Project, ISymbol Symbol)> matches,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var names = ResolvedSymbols.GetValue(compilation, static _ => new CompilationSymbols()).Names;
        if (names.TryGetValue(query, out var cached))
        {
            matches.Add((project, cached));
            return;
        }

        var previousCount = matches.Count;
        foreach (var symbol in FindSymbols(compilation, query, cancellationToken))
        {
            matches.Add((project, symbol));
        }

        if (matches.Count == previousCount + 1)
        {
            RememberSymbol(names, query, matches[previousCount].Symbol);
        }
    }

    private static bool ProjectNameLooksLike(Project project, string segment) =>
        project.Name.Contains(segment, StringComparison.OrdinalIgnoreCase) ||
        (project.DefaultNamespace?.Contains(segment, StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// Identifies test and bench projects for unscoped resolve's tie-breaking order.
    /// Match whole name segments such as <c>Foo.Tests</c> and <c>Foo.Benches</c>.
    /// </summary>
    internal static bool IsTestLikeProject(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        foreach (var segment in name.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (segment.Equals("Test", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("Tests", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("Bench", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("Benches", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("Dummy", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<Project> FilterProjects(
        Solution solution,
        string? projectId,
        out SymbolQueryError? error,
        CancellationToken cancellationToken = default)
    {
        error = null;
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(projectId))
        {
            var supported = new List<Project>();
            foreach (var candidate in solution.Projects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsSupportedRoslynLanguage(candidate.Language)) supported.Add(candidate);
            }
            return supported;
        }

        var project = LanguageAdapters.FindProjectById(solution, projectId);
        if (project is not null && IsSupportedRoslynLanguage(project.Language))
        {
            return [project];
        }

        error = new SymbolNotFoundError(
            $"No project with projectId '{projectId}' is in the ready workspace.",
            "Call workspace_list_projects for valid projectId values, then retry symbol_resolve.");
        return [];
    }

    private static IEnumerable<ISymbol> FindSymbols(Compilation compilation, string query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var byMetadata = compilation.GetTypesByMetadataName(query);
        if (!byMetadata.IsEmpty)
        {
            foreach (var match in byMetadata)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return match;
            }
            yield break;
        }

        var lastDot = query.LastIndexOf('.');
        var queryHasDot = lastDot >= 0;
        var memberName = queryHasDot ? query[(lastDot + 1)..] : string.Empty;
        // A plain C# member name is present in the metadata name table, including
        // the suffix of an explicit interface implementation. Accessor keywords,
        // escaped identifiers and signature queries keep the full display-name search.
        var filterMetadataMembers = compilation.Language == LanguageNames.CSharp &&
            queryHasDot && SyntaxFacts.IsValidIdentifier(memberName) &&
            !memberName.StartsWith('@') && SyntaxFacts.GetKeywordKind(memberName) == SyntaxKind.None &&
            SyntaxFacts.GetContextualKeywordKind(memberName) == SyntaxKind.None;
        var memberSuffix = "." + memberName;
        foreach (var type in EnumerateAllTypes(compilation.GlobalNamespace, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var typePath = ResolvePath(type);
            if (MatchesResolvePath(typePath, query) ||
                MatchesResolvePath(type.ToDisplayString(SymbolDisplayFormats.SignatureQualified), query))
            {
                yield return type;
                continue;
            }

            if (filterMetadataMembers && type.Locations.All(static location => location.IsInMetadata) &&
                !type.MemberNames.Any(name => name == memberName || name.EndsWith(memberSuffix, StringComparison.Ordinal)))
            {
                continue;
            }

            // For a bare name the only member match is an exact Name comparison.
            foreach (var member in queryHasDot ? type.GetMembers() : type.GetMembers(query))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (member.Kind is SymbolKind.NamedType or SymbolKind.Namespace)
                {
                    continue;
                }

                if (string.Equals(member.Name, query, StringComparison.Ordinal))
                {
                    yield return member;
                    continue;
                }

                // A member path needs at least one '.': "Type.Member" through
                // "Ns.Outer.Inner.Member" resolve, as do signature-qualified forms.
                if (queryHasDot &&
                    (MatchesResolvePath(typePath + "." + member.Name, query) ||
                     MatchesResolvePath(member.ToDisplayString(SymbolDisplayFormats.SignatureQualified), query)))
                {
                    yield return member;
                }
            }
        }
    }

    /// <summary>
    /// Dotted namespace + containing-type path for a symbol ("Ns.Outer.Inner"), built from
    /// <see cref="ISymbol.Name"/> segments so generic arity never leaks into resolve queries.
    /// </summary>
    private static string ResolvePath(ISymbol symbol)
    {
        var segments = new List<string> { symbol.Name };
        for (var parent = symbol.ContainingType; parent is not null; parent = parent.ContainingType)
        {
            segments.Add(parent.Name);
        }

        if (symbol.ContainingNamespace is { IsGlobalNamespace: false } ns)
        {
            segments.Add(ns.ToDisplayString());
        }

        segments.Reverse();
        return string.Join(".", segments);
    }

    /// <summary>
    /// A resolve query matches a candidate path on full equality or a trailing run of whole
    /// segments: "Ns.Type.Member", "Type.Member", and "Outer.Inner.Member" all match
    /// "Ns.Outer.Inner.Member"; the leading '.' anchors the match on a segment boundary so
    /// "Service.For" cannot match "GrpcService.For". Mirrors the F# catalog matcher so all
    /// languages resolve the same query forms.
    /// </summary>
    private static bool MatchesResolvePath(string path, string query) =>
        string.Equals(path, query, StringComparison.Ordinal) ||
        path.EndsWith("." + query, StringComparison.Ordinal);

    private static ISymbol? FindBySignature(Compilation compilation, string signatureQualifiedName)
    {
        var signatures = ResolvedSymbols.GetValue(compilation, static _ => new CompilationSymbols()).Signatures;
        if (signatures.TryGetValue(signatureQualifiedName, out var cached))
        {
            return cached;
        }

        var symbol = ScanForSignature(compilation, signatureQualifiedName);
        if (symbol is null)
        {
            return null;
        }

        // A handle can survive an Epoch change. The resolved symbol belongs to
        // its immutable compilation and is eligible for collection with it.
        return RememberSymbol(signatures, signatureQualifiedName, symbol);
    }

    private static ISymbol RememberSymbol(ConcurrentDictionary<string, ISymbol> symbols, string key, ISymbol symbol)
    {
        if (symbols.Count >= MaxCachedSymbols)
        {
            symbols.Clear();
        }

        return symbols.GetOrAdd(key, symbol);
    }

    private sealed class CompilationSymbols
    {
        public ConcurrentDictionary<string, ISymbol> Names { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, ISymbol> Signatures { get; } = new(StringComparer.Ordinal);
    }

    private static ISymbol? ScanForSignature(Compilation compilation, string signatureQualifiedName)
    {
        var fileSuffix = signatureQualifiedName.LastIndexOf("|file:", StringComparison.Ordinal);
        var displaySignature = fileSuffix < 0 ? signatureQualifiedName : signatureQualifiedName[..fileSuffix];
        foreach (var type in EnumerateAllTypes(compilation.GlobalNamespace))
        {
            if (string.Equals(
                    type.ToDisplayString(SymbolDisplayFormats.SignatureQualified),
                    displaySignature,
                    StringComparison.Ordinal)
                && string.Equals(HandleSignature(type), signatureQualifiedName, StringComparison.Ordinal))
            {
                return type;
            }

            foreach (var member in type.GetMembers())
            {
                if (member.Kind is SymbolKind.NamedType or SymbolKind.Namespace)
                {
                    continue;
                }

                if (string.Equals(
                        member.ToDisplayString(SymbolDisplayFormats.SignatureQualified),
                        displaySignature,
                        StringComparison.Ordinal)
                    && string.Equals(HandleSignature(member), signatureQualifiedName, StringComparison.Ordinal))
                {
                    return member;
                }
            }
        }

        return null;
    }

    private static IEnumerable<INamedTypeSymbol> EnumerateAllTypes(INamespaceSymbol ns, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var type in ns.GetTypeMembers())
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var t in EnumerateTypeAndNested(type, cancellationToken))
            {
                yield return t;
            }
        }

        foreach (var child in ns.GetNamespaceMembers())
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var t in EnumerateAllTypes(child, cancellationToken))
            {
                yield return t;
            }
        }
    }

    private static IEnumerable<INamedTypeSymbol> EnumerateTypeAndNested(INamedTypeSymbol type, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        yield return type;
        foreach (var nested in type.GetTypeMembers())
        {
            foreach (var t in EnumerateTypeAndNested(nested, cancellationToken))
            {
                yield return t;
            }
        }
    }
}
