using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace DotNetMcp.Core;

/// <summary>
/// Candidate gate for unscoped <c>symbol_resolve</c> (issue #550). Compiling every
/// project unit of a multi-hundred-project workspace just to enumerate its symbols
/// cannot finish inside the resolve soft budget, so cold projects are classified
/// first without paying a compilation: a project is a candidate when Roslyn's
/// source-declaration index reports a declaration whose name could satisfy the
/// query, or when it carries analyzer references — source-generator output is not
/// in the declaration index. Non-candidate projects are skipped entirely unless a
/// fallback metadata scan is still needed.
/// </summary>
internal static class ResolveScanGate
{
    private const int MaxParallelProjects = 8;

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
    /// index sees the queried name or the project declares analyzer references —
    /// generator-emitted symbols never reach the index, so that path fails open.
    /// A <see langword="null"/>-extractable name or an index failure also keeps the
    /// project: the gate may narrow work, never correctness.
    /// </summary>
    public static async Task<HashSet<ProjectId>> ClassifyAsync(
        IReadOnlyList<Project> projects,
        string query,
        CancellationToken cancellationToken)
    {
        var simpleName = SimpleName(query);
        if (simpleName is null || projects.Count == 0)
        {
            return AllCandidates(projects);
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

    private static HashSet<ProjectId> AllCandidates(IReadOnlyList<Project> projects)
    {
        var all = new HashSet<ProjectId>();
        foreach (var project in projects)
        {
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
            var declared = await SymbolFinder
                .FindSourceDeclarationsAsync(project, NameMatches, SymbolFilter.All, cancellationToken)
                .ConfigureAwait(false);
            return declared.Any();
        }
        catch (Exception) when (cancellationToken is { IsCancellationRequested: false })
        {
            return true;
        }

        // The predicate may see a simple name or a qualified one depending on the
        // index's key; accepting both keeps the gate a strict superset of what
        // FindSymbols can yield from source. Case-insensitive so VB decls cannot
        // be ruled out by casing (over-accepting only widens candidates).
        bool NameMatches(string name) =>
            string.Equals(name, simpleName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, query, StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("." + simpleName, StringComparison.OrdinalIgnoreCase) ||
            query.EndsWith("." + name, StringComparison.OrdinalIgnoreCase);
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
    IReadOnlyList<string> UnscannedNames)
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
            parts.Add($"{RuledOut} ruled out by a source-declaration name check");
        }

        if (UnscannedNames.Count > 0)
        {
            var listed = string.Join(", ", UnscannedNames.Take(5).Select(n => $"'{n}'"));
            listed += UnscannedNames.Count > 5 ? $", and {UnscannedNames.Count - 5} more" : string.Empty;
            parts.Add($"not scanned: {listed}");
        }

        return parts.Count == 0 ? string.Empty : " (" + string.Join("; ", parts) + ")";
    }
}
