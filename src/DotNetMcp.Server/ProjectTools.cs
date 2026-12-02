using System.ComponentModel;
using DotNetMcp.Core;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DotNetMcp.Server;

[McpServerToolType]
public sealed class ProjectTools
{
    private readonly WorkspaceHost _workspaceHost;
    private readonly DiagnosticQueryService _diagnostics;
    private readonly GeneratorQueryService _generators;
    private readonly DynamicInvocationQueryService _dynamicInvocations;
    private readonly LanguageAdapters _languages;
    private readonly IAuditLogger _audit;

    public ProjectTools(
        WorkspaceHost workspaceHost,
        DiagnosticQueryService diagnostics,
        GeneratorQueryService generators,
        DynamicInvocationQueryService dynamicInvocations,
        LanguageAdapters languages,
        IAuditLogger audit)
    {
        _workspaceHost = workspaceHost;
        _diagnostics = diagnostics;
        _generators = generators;
        _dynamicInvocations = dynamicInvocations;
        _languages = languages;
        _audit = audit;
    }

    [McpServerTool(Name = "project_diagnostics", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "List compile errors and warnings for a projectId with forced pagination. " +
        "Soft time budget may truncate with nextCursor (do not restart from scratch). " +
        "Omit projectId to page across projects. A project that fails is a row with error and suggestedAction set, not a Severity=Error diagnostic; do not pass that row to diagnostics_list_fixes. " +
        "Fails with WorkspaceNotReady when the workspace is still loading — call workspace_status instead. " +
        "Cursors bind to the workspace epoch. An unbuilt F# project reference adds DependencyOutputNotBuilt and missingDependencyOutputs instead of only FS0039. " +
        "degraded marks a project whose compile inputs did not fully resolve — CS0006/CS0012 metadata diagnostics, declared project references that resolved to no usable metadata, or declared analyzer/generator references that did not materialize; verify with dotnet build before trusting fix previews.")]
    public async Task<CallToolResult> ProjectDiagnostics(
        [Description("Optional Roslyn projectId. Omit to page diagnostics across projects. A failed project is a row with error and suggestedAction, not a compile diagnostic.")]
        string? projectId = null,
        [Description("Page size (default 50, max 100).")]
        int? limit = null,
        [Description("Opaque nextCursor from a previous project_diagnostics page.")]
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _audit.ToolInvoked("project_diagnostics");

        if (!McpToolEnvelope.TryGetReadySession(_workspaceHost, out var session, out var notReady))
        {
            return notReady!;
        }

        var (success, error) = await _diagnostics
            .GetProjectDiagnosticsAsync(
                session!,
                projectId ?? string.Empty,
                limit,
                cursor,
                softBudget: null,
                cancellationToken)
            .ConfigureAwait(false);

        if (error is not null)
        {
            return McpToolEnvelope.ErrorResult(McpToolEnvelope.ToPolicyError(error));
        }

        var dto = ToDto(success!);
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            var missing = session!.FSharpSnapshot.FindProject(projectId)?.MissingDependencyOutputs;
            if (missing is { Count: > 0 })
            {
                dto = dto with { MissingDependencyOutputs = missing };
            }
        }

        return McpToolEnvelope.OkResult(dto);
    }

    [McpServerTool(Name = "project_list_generators", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "List source generators registered on a project (assembly name, type full name, version) " +
        "via AnalyzerReferences.GetGenerators — not FilePath heuristics. " +
        "An analyzer path MSBuild declared but Roslyn could not materialize an assembly for — an " +
        "OutputItemType=Analyzer project reference whose output is not built, a missing DLL — is not " +
        "silent: unresolvedAnalyzerReferences lists the paths and message says to build them and reopen. " +
        "Fails with WorkspaceNotReady when the workspace is still loading — call workspace_status instead. " +
        "Results are cached per (projectId, workspace epoch). F# projects return GeneratorLanguageNotSupported.")]
    public async Task<CallToolResult> ProjectListGenerators(
        [Description("Roslyn projectId GUID string from workspace_list_projects.")]
        string projectId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _audit.ToolInvoked("project_list_generators");

        if (!McpToolEnvelope.TryGetReadySession(_workspaceHost, out var session, out var notReady))
        {
            return notReady!;
        }

        var (success, error) = await _generators
            .ListGeneratorsAsync(
                session!,
                projectId,
                cancellationToken,
                _languages)
            .ConfigureAwait(false);

        if (error is not null)
        {
            return McpToolEnvelope.ErrorResult(McpToolEnvelope.ToPolicyError(error));
        }

        var unresolved = success!.UnresolvedAnalyzerReferences;
        return McpToolEnvelope.OkResult(new ProjectListGeneratorsResultDto
        {
            Generators = success.Generators.Select(g => new GeneratorIdentityDto
            {
                AssemblyName = g.AssemblyName,
                TypeFullName = g.TypeFullName,
                Version = g.Version
            }).ToArray(),
            UnresolvedAnalyzerReferences = unresolved.Count > 0 ? unresolved : null,
            Message = unresolved.Count > 0
                ? $"{unresolved.Count} declared analyzer reference(s) resolved to no loadable assembly — " +
                  "their paths are in unresolvedAnalyzerReferences. Build the analyzer project or restore " +
                  "its package, then reopen the workspace to enumerate the generators inside."
                : null,
            Epoch = session.Epoch
        });
    }

    [McpServerTool(Name = "project_list_generated_sources", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "List GeneratedSources for one source generator identity (HintName + content) with forced pagination. " +
        "HintName is not assumed unique across generators — filter by assemblyName + typeFullName. " +
        "Uses public GeneratorDriver reconciliation (ADR-0001 §6). Cursors bind to workspace epoch. F# projects return GeneratorLanguageNotSupported.")]
    public async Task<CallToolResult> ProjectListGeneratedSources(
        [Description("Roslyn projectId GUID string from workspace_list_projects.")]
        string projectId,
        [Description("Generator assembly name from project_list_generators.")]
        string assemblyName,
        [Description("Generator type full name from project_list_generators.")]
        string typeFullName,
        [Description("Page size (default 50, max 100).")]
        int? limit = null,
        [Description("Opaque nextCursor from a previous project_list_generated_sources page.")]
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _audit.ToolInvoked("project_list_generated_sources");

        if (!McpToolEnvelope.TryGetReadySession(_workspaceHost, out var session, out var notReady))
        {
            return notReady!;
        }

        var (success, error) = await _generators
            .ListGeneratedSourcesAsync(
                session!,
                projectId,
                assemblyName,
                typeFullName,
                limit,
                cursor,
                cancellationToken,
                _languages)
            .ConfigureAwait(false);

        if (error is not null)
        {
            return McpToolEnvelope.ErrorResult(McpToolEnvelope.ToPolicyError(error));
        }

        return McpToolEnvelope.OkResult(new ProjectListGeneratedSourcesResultDto
        {
            Items = success!.Items.Select(i => new GeneratedSourceItemDto
            {
                HintName = i.HintName,
                Content = i.Content
            }).ToArray(),
            Truncated = success.Truncated,
            NextCursor = success.NextCursor,
            Message = success.Message,
            Epoch = session.Epoch
        });
    }

    [McpServerTool(Name = "project_list_generator_diagnostics", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "List diagnostics reported by one source generator identity (severity + message) with forced pagination. " +
        "Uses the attribution GeneratorDriver run result — distinct from project_diagnostics compile errors. " +
        "Filter by assemblyName + typeFullName from project_list_generators. Cursors bind to workspace epoch. F# projects return GeneratorLanguageNotSupported.")]
    public async Task<CallToolResult> ProjectListGeneratorDiagnostics(
        [Description("Roslyn projectId GUID string from workspace_list_projects.")]
        string projectId,
        [Description("Generator assembly name from project_list_generators.")]
        string assemblyName,
        [Description("Generator type full name from project_list_generators.")]
        string typeFullName,
        [Description("Page size (default 50, max 100).")]
        int? limit = null,
        [Description("Opaque nextCursor from a previous project_list_generator_diagnostics page.")]
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _audit.ToolInvoked("project_list_generator_diagnostics");

        if (!McpToolEnvelope.TryGetReadySession(_workspaceHost, out var session, out var notReady))
        {
            return notReady!;
        }

        var (success, error) = await _generators
            .ListGeneratorDiagnosticsAsync(
                session!,
                projectId,
                assemblyName,
                typeFullName,
                limit,
                cursor,
                cancellationToken,
                _languages)
            .ConfigureAwait(false);

        if (error is not null)
        {
            return McpToolEnvelope.ErrorResult(McpToolEnvelope.ToPolicyError(error));
        }

        var page = success!.Page;
        return McpToolEnvelope.OkResult(new ProjectListGeneratorDiagnosticsResultDto
        {
            Generator = new GeneratorIdentityDto
            {
                AssemblyName = success.Identity.AssemblyName,
                TypeFullName = success.Identity.TypeFullName,
                Version = success.Identity.Version
            },
            Items = page.Items.Select(i => new GeneratorDiagnosticItemDto
            {
                Id = i.Id,
                Severity = i.Severity,
                Message = i.Message
            }).ToArray(),
            Truncated = page.Truncated,
            NextCursor = page.NextCursor,
            Message = page.Message,
            Epoch = session.Epoch
        });
    }

    [McpServerTool(Name = "project_list_dynamic_invocations", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description(
        "List dynamic invocation / member / indexer sites in a C# or VB project, with static receiver and argument types when Roslyn knows them. " +
        "This is an IOperation call-site listing — not SymbolAttribution. Soft budget and epoch cursors apply. A budget hit stays truncated with nextCursor even when the collected page is not full. F# projects return DynamicInvocationLanguageNotSupported.")]
    public async Task<CallToolResult> ProjectListDynamicInvocations(
        [Description("Roslyn projectId GUID string from workspace_list_projects.")]
        string projectId,
        [Description("Page size (default 50, max 100).")]
        int? limit = null,
        [Description("Opaque nextCursor from a previous project_list_dynamic_invocations page.")]
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _audit.ToolInvoked("project_list_dynamic_invocations");

        if (!McpToolEnvelope.TryGetReadySession(_workspaceHost, out var session, out var notReady))
        {
            return notReady!;
        }

        var (success, error) = await _dynamicInvocations
            .ListAsync(session!, projectId, limit, cursor, softBudget: null, cancellationToken)
            .ConfigureAwait(false);
        if (error is not null)
        {
            return McpToolEnvelope.ErrorResult(McpToolEnvelope.ToPolicyError(error));
        }

        return McpToolEnvelope.OkResult(new ProjectListDynamicInvocationsResultDto
        {
            Items = success!.Items.Select(i => new DynamicInvocationItemDto
            {
                Kind = i.Kind,
                FilePath = i.FilePath,
                Start = i.Start,
                Length = i.Length,
                Line = i.Line,
                Column = i.Column,
                EndLine = i.EndLine,
                EndColumn = i.EndColumn,
                ProjectId = i.ProjectId,
                ReceiverStaticType = i.ReceiverStaticType,
                ArgumentStaticTypes = i.ArgumentStaticTypes
            }).ToArray(),
            Truncated = success.Truncated,
            NextCursor = success.NextCursor,
            Message = success.Message
        });
    }

    private static ProjectDiagnosticsResultDto ToDto(ProjectDiagnosticsResult result) => new()
    {
        Items = result.Page.Items.Select(d => new DiagnosticItemDto
        {
            Id = d.Id,
            Severity = d.Severity,
            Message = d.Message,
            FilePath = d.FilePath,
            Line = d.Line,
            Column = d.Column,
            EndLine = d.EndLine,
            EndColumn = d.EndColumn,
            ProjectId = d.ProjectId,
            Error = d.Error,
            SuggestedAction = d.SuggestedAction,
            Start = d.Start,
            Length = d.Length
        }).ToArray(),
        Truncated = result.Page.Truncated,
        NextCursor = result.Page.NextCursor,
        Message = result.Page.Message,
        Degraded = result.Degraded ? true : null,
        DegradedReason = DegradedDiagnostics.ComposeReason(
            result.MissingMetadataDiagnosticCount,
            result.UnmaterializedReferences,
            result.UnresolvedAnalyzers)
    };
}
