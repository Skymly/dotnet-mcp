using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml;
using DotNetMcp.Core;
using Microsoft.CodeAnalysis;

namespace DotNetMcp.Xaml;

/// <summary>
/// Registered-framework XAML queries: Avalonia (.axaml) and MAUI (.xaml + MAUI xmlns).
/// </summary>
public sealed class XamlDocumentService
{
    public const string AvaloniaDocumentExtension = ".axaml";
    public const string MauiDocumentExtension = ".xaml";

    private static readonly ConditionalWeakTable<Compilation, IReadOnlyList<XmlnsDefinition>> CompilationXmlns = new();

    private readonly LanguageAdapters _languages;
    private readonly RoslynLanguageAdapter _roslyn;
    private readonly SoftBudgetOptions _softBudgets;
    private readonly ScanCursorCodec _cursorCodec;

    internal int XmlnsDefinitionCollections { get; private set; }

    public XamlDocumentService(
        LanguageAdapters languages,
        RoslynLanguageAdapter roslyn,
        SoftBudgetOptions? softBudgets = null)
        : this(languages, roslyn, softBudgets, ScanPageCursor.SharedCodec)
    {
    }

    internal XamlDocumentService(
        LanguageAdapters languages,
        RoslynLanguageAdapter roslyn,
        SoftBudgetOptions? softBudgets,
        ScanCursorCodec cursorCodec)
    {
        _languages = languages;
        _roslyn = roslyn;
        _softBudgets = softBudgets ?? SoftBudgetOptions.Default;
        _cursorCodec = cursorCodec;
    }

    public async Task<(SymbolResolveSuccess? Success, XamlQueryError? XamlError, SymbolQueryError? SymbolError)>
        ResolveClassAsync(
            IWorkspaceSession session,
            string path,
            CancellationToken cancellationToken = default)
    {
        var (root, xamlError) = await ReadDocumentAsync(session, path, cancellationToken).ConfigureAwait(false);
        if (xamlError is not null)
        {
            return (null, xamlError, null);
        }

        if (string.IsNullOrWhiteSpace(root!.ClassName))
        {
            return (null, MissingClassError(), null);
        }

        var (success, symbolError) = await ResolveNameInDocumentProjectAsync(
                session, root!, root.ClassName, cancellationToken)
            .ConfigureAwait(false);
        return (success, null, symbolError);
    }

    public async Task<(SymbolResolveSuccess? Success, XamlQueryError? XamlError, SymbolQueryError? SymbolError)>
        ResolveNameAsync(
            IWorkspaceSession session,
            string path,
            string name,
            CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return (null, new MissingXamlNameError(
                "x:Name is empty.",
                "Pass an x:Name from the XAML document to xaml_resolve_name."), null);
        }

        var (root, docError) = await ReadDocumentAsync(session, path, cancellationToken).ConfigureAwait(false);
        if (docError is not null)
        {
            return (null, docError, null);
        }

        var names = CollectXNames(root!.Text);
        if (!names.Contains(name.Trim()))
        {
            return (null, new MissingXamlNameError(
                $"No x:Name '{name}' is declared in the XAML document.",
                "Inspect the XAML document for x:Name values, then retry xaml_resolve_name."), null);
        }

        if (string.IsNullOrWhiteSpace(root!.ClassName))
        {
            return (null, MissingClassError(), null);
        }

        var (resolved, symbolError) = await ResolveNameInDocumentProjectAsync(
                session, root!, root.ClassName, cancellationToken)
            .ConfigureAwait(false);
        if (symbolError is not null)
        {
            return (null, null, symbolError);
        }

        var (lookup, lookupError) = await _roslyn
            .LookupTypeMemberAsync(session, resolved!.Handle, name.Trim(), publicOnly: false, cancellationToken)
            .ConfigureAwait(false);
        if (lookupError is not null)
        {
            return (null, new NameGeneratorNotRunError(
                $"x:Name '{name}' was found in the document but no matching field exists on '{root.ClassName}'.",
                "Ensure the XAML name generator has run (build the project), then retry xaml_resolve_name."), null);
        }

        if (lookup!.Member.Kind != Microsoft.CodeAnalysis.SymbolKind.Field)
        {
            return (null, new NameGeneratorNotRunError(
                $"x:Name '{name}' resolved to a non-field member; NameGenerator fields were not found.",
                "Ensure the XAML name generator has run (build the project), then retry xaml_resolve_name."), null);
        }

        var described = _roslyn.DescribeSymbol(lookup.Project, lookup.Member);
        return (described, null, null);
    }

    public async Task<(IReadOnlyList<XamlBindingSegment>? Success, XamlQueryError? XamlError, SymbolQueryError? SymbolError)>
        ResolveBindingAsync(
            IWorkspaceSession session,
            string path,
            string bindingPath,
            string? dataType = null,
            CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(bindingPath))
        {
            return (null, new BindingPropertyNotFoundError(
                "Binding path is empty.",
                "Pass a Binding Path such as Name or Home.City."), null);
        }

        var (root, docError) = await ReadDocumentAsync(session, path, cancellationToken).ConfigureAwait(false);
        if (docError is not null)
        {
            return (null, docError, null);
        }

        var (xmlns, xmlnsError) = await ListXmlnsAsync(session, path, prefix: null, cancellationToken)
            .ConfigureAwait(false);
        if (xmlnsError is not null)
        {
            return (null, xmlnsError, null);
        }

        return await ResolveBindingWithXmlnsAsync(
                session, root!, path, bindingPath, dataType, xmlns!, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<(IReadOnlyList<XamlBindingSegment>? Success, XamlQueryError? XamlError, SymbolQueryError? SymbolError)>
        ResolveBindingWithXmlnsAsync(
            IWorkspaceSession session,
            XamlDocumentRoot root,
            string path,
            string bindingPath,
            string? dataType,
            IReadOnlyList<XamlXmlnsMapping> xmlns,
            CancellationToken cancellationToken,
            bool usePreparedCompilation = false)
    {
        var typeName = dataType;
        if (string.IsNullOrWhiteSpace(typeName))
        {
            typeName = FindFirstDataType(root.Text);
        }

        if (string.IsNullOrWhiteSpace(typeName))
        {
            var (fromContext, contextError) = await TryResolveStaticDataContextTypeAsync(
                session, root, cancellationToken).ConfigureAwait(false);
            if (contextError is not null)
            {
                return (null, null, contextError);
            }

            if (fromContext is null)
            {
                return (null, new MissingDataTypeError(
                    "No x:DataType was found, and code-behind has no static DataContext type.",
                    "Set x:DataType, or declare DataContext as a typed field or property. Constructor assignments are not used."), null);
            }

            typeName = fromContext;
        }

        if (!XamlMarkup.TryReadTypeToken(typeName, prefix =>
                xmlns.FirstOrDefault(mapping => string.Equals(mapping.Prefix, prefix, StringComparison.Ordinal))?.XmlNamespace,
                out var typeToken))
        {
            return (null, null, new SymbolNotFoundError(
                $"x:DataType '{typeName}' is not a valid XAML type token.",
                "Use a type name or a Type markup extension in the XAML namespace."));
        }
        typeName = typeToken.Value;
        var resolvedTypeName = ResolveTypeName(typeName, xmlns!);
        var (mappedType, matchedMapping) = await ResolveMappedTypeAsync(
            session, typeName.Trim(), xmlns, root.ProjectId, cancellationToken).ConfigureAwait(false);
        Project? startProject;
        ISymbol? startSymbol;
        if (matchedMapping)
        {
            if (mappedType is null)
            {
                return (null, null, new SymbolNotFoundError(
                    $"No type '{typeName}' was found in its mapped assembly.",
                    "Check the XAML namespace and assembly reference, then retry."));
            }

            var fallback = FindRoslynProject(session, root.ProjectId) ??
                session.Solution.Projects.First(IsRoslynProject);
            (startProject, startSymbol) = await RoslynLanguageAdapter.SourceOwnerAsync(
                session.Solution, fallback, mappedType, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var owner = usePreparedCompilation && resolvedTypeName.Contains('.', StringComparison.Ordinal)
                ? FindRoslynProject(session, root.ProjectId)
                : null;
            if (owner is not null)
            {
                var compilation = await session.GetCompilationAsync(owner.Id, cancellationToken).ConfigureAwait(false);
                var type = FindClassType(compilation, resolvedTypeName);
                if (type is null)
                    return (null, null, new SymbolNotFoundError(
                        $"No type '{resolvedTypeName}' was found in the document project.",
                        "Check x:DataType and the project's references, then retry."));
                (startProject, startSymbol) = await RoslynLanguageAdapter.SourceOwnerAsync(
                    session.Solution, owner, type, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var (resolved, symbolError) = await ResolveNameInDocumentProjectAsync(
                        session, root, resolvedTypeName, cancellationToken)
                    .ConfigureAwait(false);
                if (symbolError is not null)
                {
                    return (null, null, symbolError);
                }

                var (project, symbol, startError) = await _roslyn
                    .ResolveHandleSymbolAsync(session, resolved!.Handle, cancellationToken)
                    .ConfigureAwait(false);
                if (startError is not null)
                {
                    return (null, null, startError);
                }
                startProject = project;
                startSymbol = symbol;
            }
        }

        if (startSymbol is not ITypeSymbol currentType)
        {
            return (null, new BindingTypeMismatchError(
                $"x:DataType '{resolvedTypeName}' is not a type.",
                "Point x:DataType at a ViewModel/type, then retry xaml_resolve_binding."), null);
        }

        var segments = new List<XamlBindingSegment>();
        ITypeSymbol walkType = currentType;
        Project walkProject = startProject!;
        foreach (var segment in bindingPath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var (lookup, lookupError) = _roslyn.LookupTypeMember(walkProject, walkType, segment, publicOnly: true);
            if (lookupError is not null)
            {
                if (HasOrdinaryMethod(walkType, segment))
                {
                    return (null, new BindingTypeMismatchError(
                        $"Binding path segment '{segment}' on '{walkType.ToDisplayString()}' is a method, not a property or field.",
                        "Bind to a public instance property or field, not a method."), null);
                }

                return (null, new BindingPropertyNotFoundError(
                    $"Binding path segment '{segment}' was not found on '{walkType.ToDisplayString()}'.",
                    "Check the Binding Path against the x:DataType public instance properties."), null);
            }

            if (lookup!.Member.Kind is not SymbolKind.Property and not SymbolKind.Field)
            {
                return (null, new BindingTypeMismatchError(
                    $"Binding path segment '{segment}' is not a property or field.",
                    "Bind to a public instance property or field."), null);
            }

            var (memberProject, member) = await RoslynLanguageAdapter.SourceOwnerAsync(
                session.Solution, lookup.Project, lookup.Member, cancellationToken).ConfigureAwait(false);
            var described = _roslyn.DescribeSymbol(memberProject, member);
            segments.Add(new XamlBindingSegment(segment, described.Handle, described.Summary));
            walkType = lookup.MemberType;
            walkProject = memberProject;
        }

        return (segments, null, null);
    }

    public async Task<(PagedResult<DiagnosticItem>? Success, XamlQueryError? Error, SymbolQueryError? SymbolError)>
        GetDiagnosticsAsync(
            IWorkspaceSession session,
            string path,
            int? limit = null,
            string? cursor = null,
            TimeSpan? softBudget = null,
            CancellationToken cancellationToken = default)
    {
        var (root, docError) = await ReadDocumentAsync(session, path, cancellationToken).ConfigureAwait(false);
        if (docError is not null)
        {
            return (null, docError, null);
        }

        var epoch = session.Epoch;
        var pageLimit = limit is null or <= 0 ? 50 : Math.Min(limit.Value, 100);
        const string tool = "xaml_diagnostics";
        if (!SoftBudgetPage.TryReadScan(_cursorCodec, cursor, epoch, tool, path, out var stage, out var unitIndex,
                out var itemOffset, out var child, out var encodedState, out var cursorError))
            return (null, null, cursorError);
        DiagnosticScanState state;
        try
        {
            state = cursor is null ? new([], null, []) :
                JsonSerializer.Deserialize<DiagnosticScanState>(encodedState ?? "") ?? throw new JsonException();
            if (state.Definitions is null || state.Pending is null || child is not null ||
                (cursor is not null && stage is not (1 or 2 or 3)))
                throw new JsonException();
        }
        catch (JsonException)
        {
            return (null, null, new StaleCursorError("Cursor XAML diagnostic state is invalid.",
                "Call xaml_diagnostics again without a cursor."));
        }
        if (cursor is null) stage = 1;
        var budget = softBudget ?? _softBudgets.SingleProjectCompile;
        var clock = Stopwatch.StartNew();
        var projects = session.Solution.Projects.Where(IsRoslynProject).ToArray();
        var page = new List<DiagnosticItem>();
        (PagedResult<DiagnosticItem>? Success, XamlQueryError? Error, SymbolQueryError? SymbolError)
            Finish(bool more, bool budgetHit)
        {
            try
            {
                return (SoftBudgetPage.Finish(page, more, budgetHit,
                    () => _cursorCodec.Encode(epoch, tool, path, stage, unitIndex, itemOffset,
                        state: JsonSerializer.Serialize(state)),
                    tool, page.Count == 0 && cursor is null
                        ? "No semantic XAML diagnostics."
                        : "XAML diagnostic page complete."), null, null);
            }
            catch (ScanStateCapacityException)
            {
                return (null, null, new SoftBudgetExceededError(
                    "XAML diagnostic continuation state exceeds the server capacity.",
                    "Narrow or split the XAML document, or use targeted XAML resolution tools such as xaml_resolve_binding."));
            }
        }
        if (stage == 1 && (unitIndex > projects.Length || itemOffset != 0 || state.Pending.Length != 0) ||
            stage == 2 && (unitIndex != 0 || itemOffset != 0 || state.Pending.Length != 0) ||
            stage == 3 && (itemOffset > state.Pending.Length || (state.Pending.Length == 0 && itemOffset != 0)))
            return (null, null, SoftBudgetPage.PastEnd(tool, "the XAML diagnostic scan"));

        if (cursor is null && !ShouldStartXmlnsCollection(budget, clock.Elapsed))
            return Finish(true, true);

        var processed = false;
        if (stage == 1)
        {
            var definitions = state.Definitions.ToList();
            var seen = definitions.ToHashSet();
            while (unitIndex < projects.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (processed && clock.Elapsed >= budget) return Finish(true, true);
                if (unitIndex == 0) XmlnsDefinitionCollections++;
                try
                {
                    var project = projects[unitIndex];
                    var compilation = await session.GetCompilationAsync(project.Id, cancellationToken)
                        .ConfigureAwait(false);
                    foreach (var definition in CompilationXmlns.GetValue(compilation, ReadXmlnsDefinitions))
                    {
                        if (seen.Add(definition)) definitions.Add(definition);
                    }
                    var isOwner = string.Equals(project.Id.Id.ToString("D"), root!.ProjectId,
                        StringComparison.OrdinalIgnoreCase);
                    var classType = FindClassType(compilation, root.ClassName);
                    var assemblyName = compilation.AssemblyName ?? project.Name;
                    if (isOwner && (string.IsNullOrWhiteSpace(root.ClassName) || classType is not null))
                        state = state with { OwnerAssembly = assemblyName };
                    if (classType is not null)
                    {
                        state = state with { MatchingAssembly = state.MatchingAssembly ?? assemblyName };
                        var owner = session.Solution.GetProject(classType.ContainingAssembly, cancellationToken) ?? project;
                        var ownerId = owner.Id.Id.ToString("D");
                        if (isOwner)
                            state = state with { ClassProjectId = ownerId };
                        else if (root.ProjectId is null && !state.ClassAmbiguous)
                        {
                            var identity = classType.ContainingAssembly.Identity.ToString();
                            if (state.ClassIdentity is null)
                                state = state with { ClassProjectId = ownerId, ClassIdentity = identity };
                            else if (!string.Equals(state.ClassIdentity, identity, StringComparison.Ordinal))
                                state = state with { ClassProjectId = null, ClassAmbiguous = true };
                        }
                    }
                }
                catch (InvalidOperationException)
                {
                }
                unitIndex++;
                state = state with { Definitions = [.. definitions] };
                processed = true;
            }
            stage = 2;
            unitIndex = 0;
        }
        if (stage == 2)
        {
            if (processed && clock.Elapsed >= budget) return Finish(true, true);
            var first = projects.FirstOrDefault();
            var defaultAssembly = state.OwnerAssembly ?? state.MatchingAssembly ?? first?.AssemblyName ?? first?.Name;
            state = state with { DefaultAssembly = defaultAssembly };
            stage = 3;
            processed = true;
        }
        if (processed && clock.Elapsed >= budget) return Finish(true, true);
        if (state.Pending.Length > 0)
        {
            var count = Math.Min(pageLimit, state.Pending.Length - itemOffset);
            page.AddRange(state.Pending.Skip(itemOffset).Take(count));
            itemOffset += count;
            if (itemOffset < state.Pending.Length) return Finish(true, false);
            state = state with { Pending = [] };
            itemOffset = 0;
            unitIndex++;
            if (page.Count == pageLimit || clock.Elapsed >= budget)
                return Finish(true, clock.Elapsed >= budget);
        }
        var xmlns = root!.XmlnsDeclarations.SelectMany(d =>
            ResolveDeclaration(d.Prefix, d.XmlNamespace, state.DefaultAssembly, state.Definitions)).ToArray();
        var (items, stoppedEarly, nextUnit, nextOffset, pending, pastEnd) = await CollectSemanticDiagnosticsAsync(
                session, path, root, xmlns, state.ClassProjectId, clock, budget,
                unitIndex, pageLimit - page.Count, cancellationToken)
            .ConfigureAwait(false);
        if (pastEnd) return (null, null, SoftBudgetPage.PastEnd(tool, "the XAML element list"));
        page.AddRange(items);
        unitIndex = nextUnit;
        itemOffset = nextOffset;
        state = state with { Pending = pending };
        return Finish(stoppedEarly, stoppedEarly && clock.Elapsed >= budget);
    }

    public async Task<(IReadOnlyList<XamlXmlnsMapping>? Success, XamlQueryError? Error)> ListXmlnsAsync(
        IWorkspaceSession session,
        string path,
        string? prefix = null,
        CancellationToken cancellationToken = default)
    {
        var (root, error) = await ReadDocumentAsync(session, path, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        var declarations = root!.XmlnsDeclarations;
        if (prefix is not null)
        {
            declarations = declarations
                .Where(d => string.Equals(d.Prefix, prefix, StringComparison.Ordinal))
                .ToArray();
            if (declarations.Count == 0)
            {
                return (null, new UnknownXmlnsPrefixError(
                    $"No xmlns prefix '{prefix}' is declared on the XAML document.",
                    "Call xaml_list_xmlns without prefix to list declared prefixes, then retry with one of those."));
            }
        }

        var (mappings, mapError, _) = await MapDeclaredXmlnsAsync(
                session, root, declarations, stopCollection: null, cancellationToken)
            .ConfigureAwait(false);
        return (mappings, mapError);
    }

    internal async Task<(IReadOnlyList<XamlXmlnsMapping>? Success, XamlQueryError? Error, bool Stopped)> MapDeclaredXmlnsAsync(
        IWorkspaceSession session,
        XamlDocumentRoot root,
        IReadOnlyList<(string Prefix, string XmlNamespace)> declarations,
        Func<bool>? stopCollection,
        CancellationToken cancellationToken)
    {
        var defaultAssembly = await ResolveDefaultAssemblyNameAsync(
                session, root.ClassName, root.ProjectId, cancellationToken)
            .ConfigureAwait(false);
        var (definitions, stopped) = await CollectXmlnsDefinitionsAsync(
                session, cancellationToken, stopCollection)
            .ConfigureAwait(false);
        if (stopped && definitions.Count == 0)
        {
            return (null, null, true);
        }

        var mappings = new List<XamlXmlnsMapping>();
        foreach (var declaration in declarations)
        {
            mappings.AddRange(ResolveDeclaration(declaration.Prefix, declaration.XmlNamespace, defaultAssembly, definitions));
        }

        return (mappings, null, stopped);
    }

    internal static bool ShouldStartXmlnsCollection(TimeSpan budget, TimeSpan elapsed) =>
        elapsed < budget;

    public async Task<(string? ClassName, XamlQueryError? Error)> ReadClassName(
        IWorkspaceSession session,
        string path,
        CancellationToken cancellationToken = default)
    {
        var (root, error) = await ReadDocumentAsync(session, path, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        if (string.IsNullOrWhiteSpace(root!.ClassName))
        {
            return (null, MissingClassError());
        }

        return (root.ClassName, null);
    }

    internal async Task<(XamlDocumentRoot? Root, XamlQueryError? Error)> ReadDocumentAsync(
        IWorkspaceSession session,
        string path,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (null, new XamlDocumentNotFoundError(
                "XAML document path is empty.",
                "Pass the path of an Avalonia .axaml or MAUI .xaml document under a trusted root."));
        }

        var extension = Path.GetExtension(path);
        var avalonia = string.Equals(extension, AvaloniaDocumentExtension, StringComparison.OrdinalIgnoreCase);
        var maybeMaui = string.Equals(extension, MauiDocumentExtension, StringComparison.OrdinalIgnoreCase);
        if (!avalonia && !maybeMaui)
        {
            return (null, new UnsupportedXamlDocumentError(
                "Only Avalonia .axaml and MAUI .xaml documents are supported.",
                "Pass an Avalonia .axaml path or a MAUI .xaml path (MAUI xmlns). WPF/WinUI .xaml is not registered."));
        }

        var (text, projectId, snapshotError) = await TryGetSnapshotTextAsync(session, path, cancellationToken)
            .ConfigureAwait(false);
        if (snapshotError is not null)
        {
            return (null, snapshotError);
        }

        if (text is null)
        {
            return (null, new XamlDocumentNotFoundError(
                "The XAML document was not found in the workspace snapshot.",
                "Confirm the document path is a workspace XAML document under a trusted root, then retry."));
        }

        return ParseDocumentRoot(path, text, projectId);
    }

    /// <summary>
    /// Root-element parse shared with the usage index (ADR-0006): extension
    /// gate has already run — .axaml is Avalonia, .xaml must declare the MAUI
    /// default xmlns or the document is not a registered XAML document.
    /// </summary>
    internal static (XamlDocumentRoot? Root, XamlQueryError? Error) ParseDocumentRoot(
        string path,
        string text,
        string? projectId)
    {
        var maybeMaui = string.Equals(
            Path.GetExtension(path), MauiDocumentExtension, StringComparison.OrdinalIgnoreCase);
        try
        {
            using var reader = CreateReader(text, ignoreWhitespace: true);

            if (!reader.Read())
            {
                return maybeMaui
                    ? (null, new UnsupportedXamlDocumentError(
                        "This .xaml document is not a registered MAUI document.",
                        "Pass a MAUI .xaml whose default xmlns is http://schemas.microsoft.com/dotnet/2021/maui."))
                    : (new XamlDocumentRoot(path, ClassName: null, XmlnsDeclarations: [], Text: text, ProjectId: projectId), null);
            }

            reader.MoveToContent();
            if (reader.NodeType != XmlNodeType.Element)
            {
                return maybeMaui
                    ? (null, new UnsupportedXamlDocumentError(
                        "This .xaml document is not a registered MAUI document.",
                        "Pass a MAUI .xaml whose default xmlns is http://schemas.microsoft.com/dotnet/2021/maui."))
                    : (new XamlDocumentRoot(path, ClassName: null, XmlnsDeclarations: [], Text: text, ProjectId: projectId), null);
            }

            var className = GetXamlDirective(reader, "Class");
            var xmlns = new List<(string Prefix, string XmlNamespace)>();
            if (reader.MoveToFirstAttribute())
            {
                do
                {
                    if (reader.Prefix == "xmlns")
                    {
                        xmlns.Add((reader.LocalName, reader.Value));
                    }
                    else if (reader.Name == "xmlns")
                    {
                        xmlns.Add(("", reader.Value));
                    }
                } while (reader.MoveToNextAttribute());
            }

            if (maybeMaui &&
                !xmlns.Any(x => x.Prefix == "" &&
                                string.Equals(x.XmlNamespace, XamlXmlns.Maui, StringComparison.Ordinal)))
            {
                return (null, new UnsupportedXamlDocumentError(
                    "This .xaml document is not a registered MAUI document.",
                    "Pass a MAUI .xaml whose default xmlns is http://schemas.microsoft.com/dotnet/2021/maui. WPF/WinUI .xaml is not registered."));
            }

            return (new XamlDocumentRoot(
                path,
                string.IsNullOrWhiteSpace(className) ? null : className.Trim(),
                xmlns,
                text,
                projectId), null);
        }
        catch (XmlException ex)
        {
            return (null, ParseError(ex));
        }
    }

    internal Task<(SymbolResolveSuccess? Success, SymbolQueryError? Error)> ResolveNameInDocumentProjectAsync(
        IWorkspaceSession session,
        XamlDocumentRoot root,
        string name,
        CancellationToken cancellationToken) =>
        _languages.ResolveByNameAsync(session, name, root.ProjectId, cancellationToken);

    private static IEnumerable<XamlXmlnsMapping> ResolveDeclaration(
        string prefix,
        string xmlNamespace,
        string? defaultAssembly,
        IReadOnlyList<XmlnsDefinition> definitions)
    {
        if (xmlNamespace.StartsWith("using:", StringComparison.Ordinal))
        {
            yield return new XamlXmlnsMapping(
                prefix,
                xmlNamespace,
                xmlNamespace["using:".Length..].Trim(),
                defaultAssembly,
                XamlXmlnsSource.Using);
            yield break;
        }

        if (xmlNamespace.StartsWith("clr-namespace:", StringComparison.Ordinal))
        {
            var (clr, assembly) = ParseClrNamespace(xmlNamespace);
            yield return new XamlXmlnsMapping(
                prefix,
                xmlNamespace,
                clr,
                assembly ?? defaultAssembly,
                XamlXmlnsSource.ClrNamespace);
            yield break;
        }

        var hits = definitions
            .Where(d => string.Equals(d.XmlNamespace, xmlNamespace, StringComparison.Ordinal))
            .ToArray();
        if (hits.Length == 0)
        {
            yield return new XamlXmlnsMapping(
                prefix,
                xmlNamespace,
                ClrNamespace: null,
                AssemblyName: null,
                XamlXmlnsSource.XmlNamespace);
            yield break;
        }

        foreach (var hit in hits)
        {
            yield return new XamlXmlnsMapping(
                prefix,
                xmlNamespace,
                hit.ClrNamespace,
                hit.AssemblyName,
                XamlXmlnsSource.XmlnsDefinition);
        }
    }

    private static (string ClrNamespace, string? Assembly) ParseClrNamespace(string value)
    {
        var body = value["clr-namespace:".Length..];
        var parts = body.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var clr = parts.Length == 0 ? "" : parts[0];
        string? assembly = null;
        foreach (var part in parts.Skip(1))
        {
            const string prefix = "assembly=";
            if (part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                assembly = part[prefix.Length..].Trim();
            }
        }

        return (clr, assembly);
    }

    internal async Task<(string? TypeName, SymbolQueryError? Error)> TryResolveStaticDataContextTypeAsync(
        IWorkspaceSession session,
        XamlDocumentRoot root,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(root.ClassName))
        {
            return (null, null);
        }

        var (resolved, symbolError) = await ResolveNameInDocumentProjectAsync(
                session, root, root.ClassName, cancellationToken)
            .ConfigureAwait(false);
        if (symbolError is not null || resolved is null)
        {
            return (null, symbolError);
        }

        var (_, symbol, handleError) = await _roslyn
            .ResolveHandleSymbolAsync(session, resolved.Handle, cancellationToken)
            .ConfigureAwait(false);
        if (handleError is not null || symbol is not INamedTypeSymbol type)
        {
            return (null, handleError);
        }

        foreach (var member in type.GetMembers("DataContext"))
        {
            ITypeSymbol? declared = member switch
            {
                IPropertySymbol property => property.Type,
                IFieldSymbol field => field.Type,
                _ => null
            };
            if (declared is null ||
                declared.SpecialType == SpecialType.System_Object ||
                declared.TypeKind == TypeKind.Dynamic)
            {
                continue;
            }

            return (declared.ToDisplayString(), null);
        }

        return (null, null);
    }

    private static async Task<string?> ResolveDefaultAssemblyNameAsync(
        IWorkspaceSession session,
        string? className,
        string? projectId,
        CancellationToken cancellationToken)
    {
        var owner = FindRoslynProject(session, projectId);
        if (owner is not null)
        {
            try
            {
                var compilation = await session.GetCompilationAsync(owner.Id, cancellationToken)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(className) ||
                    compilation.GetTypeByMetadataName(className) is not null)
                {
                    return compilation.AssemblyName ?? owner.Name;
                }
            }
            catch (InvalidOperationException)
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(className))
        {
            foreach (var project in session.Solution.Projects.Where(IsRoslynProject))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Compilation compilation;
                try
                {
                    compilation = await session.GetCompilationAsync(project.Id, cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    continue;
                }

                if (compilation.GetTypeByMetadataName(className) is not null)
                {
                    return compilation.AssemblyName ?? project.Name;
                }
            }
        }

        var first = session.Solution.Projects.FirstOrDefault(IsRoslynProject);
        return first?.AssemblyName ?? first?.Name;
    }

    private async Task<(IReadOnlyList<XmlnsDefinition> Definitions, bool Stopped)> CollectXmlnsDefinitionsAsync(
        IWorkspaceSession session,
        CancellationToken cancellationToken,
        Func<bool>? stopCollection = null)
    {
        if (stopCollection?.Invoke() == true)
        {
            return ([], true);
        }

        XmlnsDefinitionCollections++;
        var seen = new HashSet<XmlnsDefinition>();
        var definitions = new List<XmlnsDefinition>();
        var stopped = false;

        foreach (var project in session.Solution.Projects.Where(IsRoslynProject))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stopCollection?.Invoke() == true)
            {
                stopped = true;
                break;
            }
            Compilation compilation;
            try
            {
                compilation = await session.GetCompilationAsync(project.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            foreach (var definition in CompilationXmlns.GetValue(compilation, ReadXmlnsDefinitions))
            {
                if (seen.Add(definition))
                {
                    definitions.Add(definition);
                }
            }
        }

        return (definitions, stopped);
    }

    private static IReadOnlyList<XmlnsDefinition> ReadXmlnsDefinitions(Compilation compilation)
    {
        var definitions = new List<XmlnsDefinition>();
        AddDefinitions(compilation.Assembly, definitions);
        foreach (var reference in compilation.References)
        {
            if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol assembly)
            {
                AddDefinitions(assembly, definitions);
            }
        }

        return definitions;
    }

    private static void AddDefinitions(IAssemblySymbol assembly, List<XmlnsDefinition> definitions)
    {
        foreach (var attribute in assembly.GetAttributes())
        {
            if (attribute.AttributeClass?.Name != "XmlnsDefinitionAttribute" ||
                attribute.ConstructorArguments.Length < 2)
            {
                continue;
            }

            var xml = attribute.ConstructorArguments[0].Value as string;
            var clr = attribute.ConstructorArguments[1].Value as string;
            if (string.IsNullOrWhiteSpace(xml) || string.IsNullOrWhiteSpace(clr))
            {
                continue;
            }

            definitions.Add(new XmlnsDefinition(xml, clr, assembly.Name));
        }
    }

    private static bool HasOrdinaryMethod(ITypeSymbol type, string name) =>
        type.GetMembers(name).OfType<IMethodSymbol>().Any(m =>
            m.MethodKind == MethodKind.Ordinary && !m.IsStatic);

    private static string? FindFirstDataType(string text)
    {
        try
        {
            using var reader = CreateReader(text);

            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                var dataType = GetXamlDirective(reader, "DataType");
                if (!string.IsNullOrWhiteSpace(dataType))
                {
                    return XamlMarkup.TryReadTypeToken(dataType, reader.LookupNamespace, out var token)
                        ? token.Value
                        : dataType.Trim();
                }
            }
        }
        catch (XmlException)
        {
            return null;
        }

        return null;
    }

    internal static string ResolveTypeName(string dataType, IReadOnlyList<XamlXmlnsMapping> xmlns)
    {
        var colon = dataType.IndexOf(':');
        if (colon <= 0)
        {
            var defaultNs = xmlns.FirstOrDefault(x => x.Prefix == "" && x.ClrNamespace is not null);
            return defaultNs?.ClrNamespace is { Length: > 0 } ns
                ? $"{ns}.{dataType}"
                : dataType;
        }

        var prefix = dataType[..colon];
        var name = dataType[(colon + 1)..];
        var mapping = xmlns.FirstOrDefault(x =>
            string.Equals(x.Prefix, prefix, StringComparison.Ordinal) && x.ClrNamespace is not null);
        return mapping?.ClrNamespace is { Length: > 0 } clr
            ? $"{clr}.{name}"
            : dataType;
    }

    internal static IReadOnlySet<string> CollectXNames(string text)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var reader = CreateReader(text);

            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                var name = GetXamlDirective(reader, "Name");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    names.Add(name.Trim());
                }
            }
        }
        catch (XmlException)
        {
        }

        return names;
    }

    private async Task<(List<DiagnosticItem> Items, bool StoppedEarly, int NextUnit, int NextOffset,
        DiagnosticItem[] Pending, bool PastEnd)> CollectSemanticDiagnosticsAsync(
        IWorkspaceSession session,
        string path,
        XamlDocumentRoot root,
        IReadOnlyList<XamlXmlnsMapping> xmlns,
        string? classProjectId,
        Stopwatch clock,
        TimeSpan budget,
        int startUnit,
        int pageLimit,
        CancellationToken cancellationToken)
    {
        var items = new List<DiagnosticItem>();
        var projectId = classProjectId ?? root.ProjectId
            ?? session.Solution.Projects.FirstOrDefault(IsRoslynProject)?.Id.Id.ToString("D")
            ?? "";

        INamedTypeSymbol? classType = null;
        if (!string.IsNullOrWhiteSpace(root.ClassName) && FindRoslynProject(session, classProjectId) is { } classProject)
        {
            try
            {
                var compilation = await session.GetCompilationAsync(classProject.Id, cancellationToken).ConfigureAwait(false);
                classType = FindClassType(compilation, root.ClassName);
            }
            catch (InvalidOperationException)
            {
            }
        }

        var elementIndex = 0;
        var processed = false;
        int[]? lineStarts = null;
        try
        {
            using var reader = CreateReader(root.Text);

            string? currentDataType = null;
            var dataTypeStack = new Stack<string?>();
            var lineInfo = reader as IXmlLineInfo;
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reader.NodeType == XmlNodeType.EndElement)
                {
                    if (dataTypeStack.Count > 0)
                    {
                        currentDataType = dataTypeStack.Pop();
                    }

                    continue;
                }

                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                var dataType = GetXamlDirective(reader, "DataType");
                var effectiveDataType = !string.IsNullOrWhiteSpace(dataType)
                    ? XamlMarkup.TryReadTypeToken(dataType, reader.LookupNamespace, out var token)
                        ? token.Value
                        : string.Empty
                    : currentDataType;
                if (!reader.IsEmptyElement)
                {
                    dataTypeStack.Push(currentDataType);
                    currentDataType = effectiveDataType;
                }

                if (elementIndex < startUnit)
                {
                    elementIndex++;
                    continue;
                }
                if (processed && clock.Elapsed >= budget)
                    return (items, true, elementIndex, 0, [], false);
                var nodeItems = new List<DiagnosticItem>();
                var prefix = reader.Prefix;
                var local = reader.LocalName;
                var unprefixedWindow = prefix.Length == 0 &&
                    string.Equals(local, "Window", StringComparison.Ordinal);
                var elementType = IsPropertyElementName(local)
                    ? null
                    : await ResolveElementTypeAsync(
                            session, prefix, local, xmlns, projectId, cancellationToken)
                        .ConfigureAwait(false);
                if (elementType is null &&
                    !IsXamlNamespace(reader.NamespaceURI) &&
                    !IsPropertyElementName(local) &&
                    !unprefixedWindow)
                {
                    nodeItems.Add(Diag("XAML0001", "Error",
                        $"Unknown element '{FormatName(prefix, local)}' given xmlns.",
                        path, root.Text, lineStarts ??= XmlLineStarts(root.Text), lineInfo, reader.Name, projectId));
                }

                if (reader.HasAttributes && reader.MoveToFirstAttribute())
                {
                    do
                    {
                        if (IsXamlNamespace(reader.NamespaceURI) &&
                            string.Equals(reader.LocalName, "Name", StringComparison.Ordinal) &&
                            classType is not null &&
                            !string.IsNullOrWhiteSpace(reader.Value))
                        {
                            var named = reader.Value.Trim();
                            var field = classType.GetMembers(named).OfType<IFieldSymbol>().FirstOrDefault();
                            if (field is null)
                            {
                                nodeItems.Add(Diag("XAML0004", "Error",
                                    $"x:Name '{named}' has no matching NameGenerator field on '{classType.ToDisplayString()}'.",
                                    path, root.Text, lineStarts ??= XmlLineStarts(root.Text), lineInfo, reader.Name, projectId));
                            }
                        }

                        if (IsSkippableAttribute(reader.Prefix, reader.NamespaceURI, reader.Name))
                        {
                            continue;
                        }

                        if (XamlMarkup.TryReadBinding(reader.Value, out var binding) &&
                            !binding.HasExplicitSource && !string.IsNullOrWhiteSpace(effectiveDataType))
                        {
                            var bindingPath = binding.Path;
                            if (!string.IsNullOrWhiteSpace(bindingPath))
                            {
                                var (_, bindError, symbolError) = await ResolveBindingWithXmlnsAsync(
                                        session, root, path, bindingPath, effectiveDataType, xmlns, cancellationToken,
                                        usePreparedCompilation: true)
                                    .ConfigureAwait(false);
                                if (bindError is BindingPropertyNotFoundError or BindingTypeMismatchError)
                                {
                                    nodeItems.Add(Diag("XAML0003", "Error",
                                        $"Binding path '{bindingPath}' is invalid: {bindError.Message}",
                                        path, root.Text, lineStarts ??= XmlLineStarts(root.Text), lineInfo, reader.Name, projectId));
                                }
                                else if (symbolError is not null)
                                {
                                    nodeItems.Add(Diag("XAML0005", "Error",
                                        $"x:DataType '{effectiveDataType}' could not be resolved: {symbolError.Message}",
                                        path, root.Text, lineStarts ??= XmlLineStarts(root.Text), lineInfo, reader.Name, projectId));
                                }
                            }
                        }

                        if (elementType is not null &&
                            !IsAttachedPropertyName(reader.LocalName, reader.Name) &&
                            !HasPublicMember(elementType, reader.LocalName))
                        {
                            nodeItems.Add(Diag("XAML0002", "Error",
                                $"Unknown property '{reader.LocalName}' on '{elementType.ToDisplayString()}'.",
                                path, root.Text, lineStarts ??= XmlLineStarts(root.Text), lineInfo, reader.Name, projectId));
                        }
                    } while (reader.MoveToNextAttribute());
                    reader.MoveToElement();
                }
                var count = Math.Min(pageLimit - items.Count, nodeItems.Count);
                items.AddRange(nodeItems.Take(count));
                if (count < nodeItems.Count)
                    return (items, true, elementIndex, count, [.. nodeItems], false);
                elementIndex++;
                processed = true;
                if (items.Count == pageLimit)
                    return (items, true, elementIndex, 0, [], false);
            }
        }
        catch (XmlException)
        {
            // ReadDocumentAsync already rejected malformed XML.
        }

        return (items, false, elementIndex, 0, [], startUnit > elementIndex);
    }

    internal async Task<INamedTypeSymbol?> ResolveElementTypeAsync(
        IWorkspaceSession session,
        string prefix,
        string localName,
        IReadOnlyList<XamlXmlnsMapping> xmlns,
        string? projectId,
        CancellationToken cancellationToken)
    {
        var mappings = xmlns
            .Where(x => string.Equals(x.Prefix, prefix, StringComparison.Ordinal) && x.ClrNamespace is not null)
            .ToList();
        if (mappings.Count == 0)
        {
            return null;
        }

        IEnumerable<Project> projects = session.Solution.Projects.Where(IsRoslynProject);
        var owner = FindRoslynProject(session, projectId);
        if (owner is not null)
        {
            projects = [owner];
        }

        foreach (var project in projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Compilation compilation;
            try
            {
                compilation = await session.GetCompilationAsync(project.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            foreach (var mapping in mappings)
            {
                var metadataName = $"{mapping.ClrNamespace}.{localName}";
                var type = ResolveTypeInMapping(compilation, mapping, metadataName);
                if (type is not null)
                {
                    return type;
                }
            }
        }

        return null;
    }

    private static INamedTypeSymbol? FindClassType(Compilation compilation, string? className)
    {
        if (string.IsNullOrWhiteSpace(className)) return null;
        var candidate = className;
        while (true)
        {
            var type = compilation.GetTypeByMetadataName(candidate);
            if (type is not null) return type;
            var separator = candidate.LastIndexOf('.');
            if (separator < 0) return null;
            candidate = candidate[..separator] + "+" + candidate[(separator + 1)..];
        }
    }

    internal async Task<(INamedTypeSymbol? Type, bool MatchedMapping)> ResolveMappedTypeAsync(
        IWorkspaceSession session,
        string token,
        IReadOnlyList<XamlXmlnsMapping> xmlns,
        string? projectId,
        CancellationToken cancellationToken)
    {
        var colon = token.IndexOf(':');
        if (colon < 0 && token.Contains('.', StringComparison.Ordinal))
        {
            return (null, false);
        }

        var prefix = colon < 0 ? "" : token[..colon];
        var local = colon < 0 ? token : token[(colon + 1)..];
        if (!xmlns.Any(x => string.Equals(x.Prefix, prefix, StringComparison.Ordinal) && x.ClrNamespace is not null))
        {
            return (null, false);
        }
        return (await ResolveElementTypeAsync(session, prefix, local, xmlns, projectId, cancellationToken)
            .ConfigureAwait(false), true);
    }

    private static INamedTypeSymbol? ResolveTypeInMapping(
        Compilation compilation, XamlXmlnsMapping mapping, string metadataName)
    {
        var assemblyName = mapping.Source switch
        {
            XamlXmlnsSource.ClrNamespace => ParseClrNamespace(mapping.XmlNamespace).Assembly,
            XamlXmlnsSource.XmlnsDefinition => mapping.AssemblyName,
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(assemblyName))
        {
            return compilation.GetTypeByMetadataName(metadataName);
        }
        if (string.Equals(compilation.Assembly.Name, assemblyName, StringComparison.OrdinalIgnoreCase))
        {
            return compilation.Assembly.GetTypeByMetadataName(metadataName);
        }
        var matches = compilation.SourceModule.ReferencedAssemblySymbols
            .Where(assembly => string.Equals(assembly.Name, assemblyName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return matches.Length == 1 ? matches[0].GetTypeByMetadataName(metadataName) : null;
    }

    private static bool HasPublicMember(ITypeSymbol type, string name)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.GetMembers(name).Any(m =>
                    m.DeclaredAccessibility == Accessibility.Public &&
                    m.Kind is SymbolKind.Property or SymbolKind.Field or SymbolKind.Event))
            {
                return true;
            }
        }

        return false;
    }

    internal static string? GetXamlDirective(XmlReader reader, string name) =>
        reader.GetAttribute(name, XamlXmlns.Xaml) ?? reader.GetAttribute(name, XamlXmlns.Xaml2009);

    internal static bool IsXamlNamespace(string namespaceUri) =>
        namespaceUri is XamlXmlns.Xaml or XamlXmlns.Xaml2009;

    internal static bool IsPropertyElementName(string localName) =>
        localName.Contains('.', StringComparison.Ordinal);

    internal static bool IsAttachedPropertyName(string localName, string qualifiedName) =>
        localName.Contains('.', StringComparison.Ordinal) ||
        qualifiedName.Contains('.', StringComparison.Ordinal);

    internal static bool IsSkippableAttribute(string prefix, string namespaceUri, string name) =>
        name.StartsWith("xmlns", StringComparison.Ordinal) ||
        IsXamlNamespace(namespaceUri) ||
        string.Equals(prefix, "xml", StringComparison.Ordinal);

    private static string FormatName(string prefix, string local) =>
        string.IsNullOrEmpty(prefix) ? local : $"{prefix}:{local}";

    private static int[] XmlLineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                starts.Add(i + 1);
            }
            else if (text[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }
        return [.. starts];
    }

    private static DiagnosticItem Diag(
        string id,
        string severity,
        string message,
        string path,
        string text,
        int[] lineStarts,
        IXmlLineInfo? lineInfo,
        string name,
        string projectId)
    {
        int? line = lineInfo is not null && lineInfo.HasLineInfo() ? lineInfo.LineNumber : null;
        int? column = lineInfo is not null && lineInfo.HasLineInfo() ? lineInfo.LinePosition : null;
        var width = Math.Max(name.Length, 1);
        int? startOffset = null;
        if (line is > 0 && line <= lineStarts.Length && column is > 0)
        {
            var candidate = (long)lineStarts[line.Value - 1] + column.Value - 1;
            var endOfLine = line.Value < lineStarts.Length ? lineStarts[line.Value] : text.Length;
            if (candidate + name.Length <= endOfLine && candidate + name.Length <= text.Length &&
                text.AsSpan((int)candidate, name.Length).SequenceEqual(name.AsSpan()))
                startOffset = (int)candidate;
        }
        return new DiagnosticItem(
            id,
            severity,
            message,
            path,
            line,
            column,
            line,
            column is int start ? start + width : null,
            projectId,
            Start: startOffset,
            Length: startOffset is null ? null : name.Length);
    }


    internal static bool IsRoslynProject(Project project) =>
        project.Language is LanguageNames.CSharp or LanguageNames.VisualBasic;

    internal static Project? FindRoslynProject(IWorkspaceSession session, string? projectId)
    {
        var project = LanguageAdapters.FindProjectById(session.Solution, projectId);
        return project is not null && IsRoslynProject(project) ? project : null;
    }

    internal static XmlReader CreateReader(string text, bool ignoreWhitespace = false) =>
        XmlReader.Create(new StringReader(text), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = ignoreWhitespace
        });

    private static async Task<(string? Text, string? ProjectId, XamlQueryError? Error)> TryGetSnapshotTextAsync(
        IWorkspaceSession session,
        string path,
        CancellationToken cancellationToken)
    {
        var hits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in SnapshotPathCandidates(path))
        {
            foreach (var documentId in session.Solution.GetDocumentIdsWithFilePath(candidate))
            {
                var document = (TextDocument?)session.Solution.GetDocument(documentId)
                    ?? session.Solution.GetAdditionalDocument(documentId);
                if (document is null)
                {
                    continue;
                }

                await AddSnapshotHitAsync(hits, document, cancellationToken).ConfigureAwait(false);
            }
        }

        if (hits.Count == 0)
        {
            string? fullPath;
            try
            {
                fullPath = PathCanonical.Of(path);
            }
            catch (Exception)
            {
                return (null, null, null);
            }

            foreach (var project in session.Solution.Projects)
            {
                foreach (var document in EnumerateTextDocuments(project))
                {
                    if (string.IsNullOrWhiteSpace(document.FilePath))
                    {
                        continue;
                    }

                    string documentPath;
                    try
                    {
                        documentPath = PathCanonical.Of(document.FilePath);
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    if (!string.Equals(documentPath, fullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    await AddSnapshotHitAsync(hits, document, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        if (hits.Count == 0)
        {
            return (null, null, null);
        }

        if (hits.Count > 1)
        {
            var ids = string.Join(", ", hits.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
            return (null, null, new XamlDocumentAmbiguousError(
                $"The XAML document is included in {hits.Count} projects (projectId: {ids}).",
                "The same path belongs to more than one project (for example multi-TFM inner projects). Ensure the document is in a single project, then retry."));
        }

        var hit = hits.Single();
        return (hit.Value, hit.Key, null);
    }

    private static async Task AddSnapshotHitAsync(
        Dictionary<string, string> hits,
        TextDocument document,
        CancellationToken cancellationToken)
    {
        var projectId = document.Project.Id.Id.ToString("D");
        if (hits.ContainsKey(projectId))
        {
            return;
        }

        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        hits[projectId] = text.ToString();
    }

    private static IEnumerable<string> SnapshotPathCandidates(string path)
    {
        yield return path;
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception)
        {
            yield break;
        }

        if (!string.Equals(fullPath, path, StringComparison.OrdinalIgnoreCase))
        {
            yield return fullPath;
        }

        // macOS keeps /var as a symlink to /private/var, so the lexical path and the canonical path differ.
        string canonical;
        try
        {
            canonical = PathCanonical.Of(fullPath);
        }
        catch (Exception)
        {
            yield break;
        }

        if (!string.Equals(canonical, fullPath, StringComparison.OrdinalIgnoreCase))
        {
            yield return canonical;
        }
    }

    private static IEnumerable<TextDocument> EnumerateTextDocuments(Project project)
    {
        foreach (var document in project.Documents)
        {
            yield return document;
        }

        foreach (var document in project.AdditionalDocuments)
        {
            yield return document;
        }
    }

    private static XamlParseError ParseError(XmlException ex) =>
        new(
            $"The XAML document is not well-formed: {ex.Message}",
            "Fix the XML syntax, then retry the XAML tool.");

    private static MissingXamlClassError MissingClassError() =>
        new(
            "The XAML document has no x:Class on the root element.",
            "Add x:Class to the document root (xmlns:x maps to the XAML namespace), then retry xaml_resolve_class.");

    internal sealed record XamlDocumentRoot(
        string Path,
        string? ClassName,
        IReadOnlyList<(string Prefix, string XmlNamespace)> XmlnsDeclarations,
        string Text,
        string? ProjectId);

    private sealed record XmlnsDefinition(string XmlNamespace, string ClrNamespace, string AssemblyName);
    private sealed record DiagnosticScanState(XmlnsDefinition[] Definitions, string? DefaultAssembly, DiagnosticItem[] Pending,
        string? OwnerAssembly = null, string? MatchingAssembly = null, string? ClassProjectId = null,
        string? ClassIdentity = null, bool ClassAmbiguous = false);
}
