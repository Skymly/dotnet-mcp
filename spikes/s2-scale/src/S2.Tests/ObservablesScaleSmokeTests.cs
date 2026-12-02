using System.Text.RegularExpressions;
using S2.Core;
using Xunit;
using Xunit.Abstractions;

namespace S2.Tests;

/// <summary>
/// Skipped unless opted in; an opted-in run must find and open the actual solution.
/// </summary>
public sealed class ObservablesScaleSmokeTests
{
    private readonly ITestOutputHelper _output;

    public ObservablesScaleSmokeTests(ITestOutputHelper output) => _output = output;

    private sealed class ExternalScaleFactAttribute : FactAttribute
    {
        public ExternalScaleFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("RUN_SCALE_TESTS") != "1")
                Skip = "Set RUN_SCALE_TESTS=1 to run the external workspace.";
        }
    }

    [ExternalScaleFact]
    [Trait("Scale", "Full")]
    public async Task OpenSolutionAsync_opens_Observables_slnx_when_enabled()
    {
        var path = SpikePaths.DefaultObservablesSlnx;
        Assert.True(File.Exists(path), $"Observables.slnx not found: {path}");

        await using var loaded = await SolutionLoader.OpenSolutionAsync(path);
        _output.WriteLine($"Projects={loaded.Solution.ProjectIds.Count}");
        _output.WriteLine($"ElapsedMs={loaded.LoadElapsed.TotalMilliseconds:F0}");
        _output.WriteLine($"MaxEntryExitWSMiB={loaded.PeakWorkingSetBytes / (1024.0 * 1024):F1}");
        _output.WriteLine($"Diagnostics={loaded.Diagnostics.Count}");

        var multi = loaded.Solution.Projects
            .GroupBy(p => p.FilePath ?? "")
            .Where(g => g.Count() > 1)
            .Take(5)
            .ToArray();
        foreach (var g in multi)
        {
            _output.WriteLine($"MultiTFM {g.Key}: {string.Join(", ", g.Select(p => p.Name))}");
            Assert.All(g, p => Assert.Matches(new Regex(@"\(net", RegexOptions.IgnoreCase), p.Name));
        }

        Assert.True(loaded.Solution.ProjectIds.Count > 50);
    }
}
