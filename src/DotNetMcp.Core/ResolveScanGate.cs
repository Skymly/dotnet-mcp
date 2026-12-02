using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace DotNetMcp.Core;

/// <summary>
/// Candidate gate for unscoped <c>symbol_resolve</c> (issue #550). Compiling every
/// project unit of a multi-hundred-project workspace just to enumerate its symbols
/// cannot finish inside the resolve soft budget, so cold projects are classified
/// first without paying a compilation: a project is a candidate when Roslyn's
/// source-declaration or referenced-metadata names could satisfy the query, or
/// when it carries analyzer references. Non-candidate projects are skipped
/// unless a dotted-name metadata fallback is still needed.
/// </summary>
internal static class ResolveScanGate
{
    private const int MaxParallelProjects = 8;
    private static readonly ConditionalWeakTable<MetadataId, MetadataNameIndex> MetadataNames = new();

    /// <summary>
    /// Trailing identifier the resolve matcher can yield for <paramref name="query"/>:
    /// the last '.'-segment after dropping any signature tail
    /// (<c>"Ns.Outer.Member(int)"</c> → <c>"Member"</c>, <c>"Ns.Type`1"</c> →
    /// <c>"Type"</c>, <c>"Ns.Type&lt;T&gt;"</c> → <c>"Type"</c>). Every symbol
    /// <c>FindSymbols</c> can produce has this as its <see cref="ISymbol.Name"/> —
    /// the match always ends on a whole segment. <see langword="null"/> when no
    /// identifier-shaped name can be extracted (no gating; all projects stay
    /// candidates).
    /// </summary>
    public static string? SimpleName(string query)
    {
        var head = query.Split('(', 2)[0];
        var segment = head.Split('.')[^1];
        var cut = segment.IndexOfAny('`', '<');
        if (cut >= 0)
        {
            segment = segment[..cut];
        }

        if (segment.Length == 0 ||
            !(char.IsLetter(segment[0]) || segment[0] == '_'))
        {
            return null;
        }

        foreach (var c in segment)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_'))
            {
                return null;
            }
        }

        return segment;
    }

    /// <summary>
    /// The project ids in <paramref name="projects"/> that could produce a resolve
    /// match for <paramref name="query"/>. A project is kept when the declaration
    /// index or referenced metadata sees the queried name, or the project declares
    /// analyzer references. A <see langword="null"/>-extractable name or an index
    /// failure also keeps the project: the gate may narrow work, never correctness.
    /// </summary>
    public static async Task<HashSet<ProjectId>> ClassifyAsync(
        IReadOnlyList<Project> projects,
        string query,
        CancellationToken cancellationToken)
    {
        var simpleName = SimpleName(query);
        if (simpleName is null || projects.Count == 0)
        {
            return AllCandidates(projects, cancellationToken);
        }

        var candidates = new ConcurrentBag<ProjectId>();
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, MaxParallelProjects),
            CancellationToken = cancellationToken,
        };

        await Parallel.ForEachAsync(projects, options, async (project, ct) =>
        {
            if (await IsCandidateAsync(project, query, simpleName, ct).ConfigureAwait(false))
            {
                candidates.Add(project.Id);
            }
        }).ConfigureAwait(false);

        return candidates.ToHashSet();
    }

    private static HashSet<ProjectId> AllCandidates(IReadOnlyList<Project> projects, CancellationToken cancellationToken)
    {
        var all = new HashSet<ProjectId>();
        foreach (var project in projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            all.Add(project.Id);
        }

        return all;
    }

    private static async Task<bool> IsCandidateAsync(
        Project project,
        string query,
        string simpleName,
        CancellationToken cancellationToken)
    {
        // Generator-emitted declarations live outside the source-declaration
        // index, so an analyzer-bearing project can never be ruled out cheaply.
        if (project.AnalyzerReferences.Count > 0)
        {
            return true;
        }

        try
        {
            var sourceName = AccessorSourceName(simpleName);
            var declared = await SymbolFinder
                .FindSourceDeclarationsAsync(project, NameMatches, SymbolFilter.All, cancellationToken)
                .ConfigureAwait(false);
            if (declared.Any()) return true;
            return await MayContainMetadataNameAsync(
                project, MetadataQueryNames(query, simpleName), cancellationToken).ConfigureAwait(false);

            bool NameMatches(string name) =>
                string.Equals(name, simpleName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, sourceName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, query, StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("." + simpleName, StringComparison.OrdinalIgnoreCase) ||
                query.EndsWith("." + name, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) when (cancellationToken is { IsCancellationRequested: false })
        {
            return true;
        }
    }

    private static string AccessorSourceName(string name)
    {
        foreach (var prefix in new[] { "get_", "set_", "add_", "remove_" })
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > prefix.Length)
                return name[prefix.Length..];
        }
        return name;
    }

    private static IReadOnlyList<string> MetadataQueryNames(string query, string simpleName)
    {
        var parts = query.Split('(', 2)[0].Split('.');
        foreach (var part in parts)
        {
            if (part.Length == 0 || !(char.IsLetter(part[0]) || part[0] == '_') ||
                part.Any(c => !(char.IsLetterOrDigit(c) || c == '_')))
                return [simpleName];
        }
        return parts;
    }

    private static async Task<bool> MayContainMetadataNameAsync(
        Project project, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        foreach (var reference in project.MetadataReferences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reference is not PortableExecutableReference pe) return true;
            var metadata = pe.GetMetadata();
            IEnumerable<ModuleMetadata> modules = metadata switch
            {
                AssemblyMetadata assembly => assembly.GetModules(),
                ModuleMetadata module => [module],
                _ => throw new InvalidOperationException("Unknown metadata kind.")
            };
            foreach (var module in modules)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var index = MetadataNames.GetValue(module.Id, static _ => new MetadataNameIndex());
                var available = await index.GetAsync(module, cancellationToken).ConfigureAwait(false);
                var allPresent = true;
                foreach (var name in names)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (available.Contains(name)) continue;
                    allPresent = false;
                    break;
                }
                if (allPresent) return true;
            }
        }
        return false;
    }

    private sealed class MetadataNameIndex
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private FrozenSet<string>? _names;

        public async Task<FrozenSet<string>> GetAsync(ModuleMetadata module, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return _names ??= ReadMetadataNames(module, cancellationToken);
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private static FrozenSet<string> ReadMetadataNames(ModuleMetadata module, CancellationToken cancellationToken)
    {
        var reader = module.GetMetadataReader();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(StringHandle handle)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = reader.GetString(handle);
            names.Add(name);
            foreach (var part in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
                names.Add(part);
            var arity = name.IndexOf('`');
            if (arity > 0) names.Add(name[..arity]);
        }
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            Add(type.Name);
            Add(type.Namespace);
        }
        foreach (var handle in reader.ExportedTypes)
        {
            var type = reader.GetExportedType(handle);
            Add(type.Name);
            Add(type.Namespace);
        }
        foreach (var handle in reader.MethodDefinitions) Add(reader.GetMethodDefinition(handle).Name);
        foreach (var handle in reader.FieldDefinitions) Add(reader.GetFieldDefinition(handle).Name);
        foreach (var handle in reader.PropertyDefinitions) Add(reader.GetPropertyDefinition(handle).Name);
        foreach (var handle in reader.EventDefinitions) Add(reader.GetEventDefinition(handle).Name);
        var frozen = names.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        cancellationToken.ThrowIfCancellationRequested();
        return frozen;
    }
}

/// <summary>
/// Coverage accounting for an unscoped resolve scan (issue #550): whether the
/// soft budget cut the scan short, how many cold project units were compiled,
/// how many the declaration gate ruled out without compiling, and the names of
/// project units that were never reached — the "unsearched list" the issue asks
/// the budget error to carry.
/// </summary>
internal readonly record struct ResolveScanOutcome(
    bool TimedOut,
    int Scanned,
    int RuledOut,
    IReadOnlyList<Project> UnscannedProjects)
{
    /// <summary>A fully scanned (or projectId-scoped) pass: no coverage to report.</summary>
    public static readonly ResolveScanOutcome Complete = new(false, 0, 0, []);

    /// <summary>
    /// Coverage parenthetical appended to a budget-exceeded message
    /// (<c>"; scanned 3, skipped 180 by the declaration-name check, 40 not reached: 'A', 'B'"</c>).
    /// </summary>
    public string DescribeCoverage()
    {
        var parts = new List<string>();
        if (Scanned > 0)
        {
            parts.Add($"scanned {Scanned}");
        }

        if (RuledOut > 0)
        {
            parts.Add($"{RuledOut} ruled out by source and metadata name checks");
        }

        if (UnscannedProjects.Count > 0)
        {
            var listed = string.Join(", ", UnscannedProjects.Take(5).Select(p => $"'{p.Name}'"));
            listed += UnscannedProjects.Count > 5 ? $", and {UnscannedProjects.Count - 5} more" : string.Empty;
            parts.Add($"not scanned: {listed}");
        }

        return parts.Count == 0 ? string.Empty : " (" + string.Join("; ", parts) + ")";
    }
}
