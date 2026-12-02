// Q3 — check cost on a two-project and a three-project chain, cold vs warm, route A vs B;
// and how a soft budget can gate a sequential cross-project scan.
//
// Numbers are appended to <temp>/s10-fsx/TIMING.txt (also written to test output) so they
// can be pasted into CONCLUSIONS.md. Timings are informative only — assertions cover
// semantics, not wall-clock bounds.

using System.Diagnostics;
using FSharp.Compiler.CodeAnalysis;
using Xunit.Abstractions;

namespace S10.Verification;

public sealed class TimingTests(ITestOutputHelper output)
{
    private static Lazy<(FixtureProject Lib, FixtureProject App)> Two => Fixtures.Two;

    private static Lazy<(FixtureProject Lib, FixtureProject Mid, FixtureProject Top)> Three => Fixtures.Three;

    private static readonly object Sync = new();

    private void Record(string line)
    {
        output.WriteLine(line);
        var path = Path.Combine(Path.GetTempPath(), "s10-fsx", "TIMING.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        lock (Sync)
        {
            File.AppendAllText(path, line + Environment.NewLine);
        }
    }

    private static FcsHost PublishAll(params FixtureProject[] projects)
    {
        var host = new FcsHost();
        foreach (var (path, text) in projects.SelectMany(p => p.Files))
        {
            host.Publish(path, text);
        }

        return host;
    }

    private static async Task<(FSharpCheckProjectResults Check, long Ms)> Timed(
        FcsHost host, FixtureProject project, FSharpProjectOptions options)
    {
        var clock = Stopwatch.StartNew();
        var check = await host.CheckAsync(project, options);
        clock.Stop();
        return (check, clock.ElapsedMilliseconds);
    }

    [Fact]
    public async Task two_project_chain_timing()
    {
        var (lib, app) = Two.Value;

        // Route A, cold checker: the FsLib check is paid once inside FsApp's check.
        {
            var host = PublishAll(lib, app);
            var libOptions = host.OptionsFor(lib);
            var appOptionsA = FcsHost.WithReferencedProjects(
                host.OptionsFor(app),
                [FSharpReferencedProject.NewFSharpReference(lib.ReferencedDllPath, libOptions)]);
            var (appCheck, ms) = await Timed(host, app, appOptionsA);
            Assert.Empty(appCheck.Diagnostics.Where(d => d.Severity.ToString() == "Error"));
            Record($"two/A cold  : app check (FsLib checked in-memory inside) = {ms} ms, " +
                   $"uses={appCheck.GetAllUsesOfAllSymbols(null).Length}");
        }

        // Route A, warm checker: FsLib already checked with the same options instance.
        {
            var host = PublishAll(lib, app);
            var libOptions = host.OptionsFor(lib);
            var (libCheck, libMs) = await Timed(host, lib, libOptions);
            var appOptionsA = FcsHost.WithReferencedProjects(
                host.OptionsFor(app),
                [FSharpReferencedProject.NewFSharpReference(lib.ReferencedDllPath, libOptions)]);
            var (appCheck, appMs) = await Timed(host, app, appOptionsA);
            Record($"two/A warm  : lib={libMs} ms then app={appMs} ms (sum={libMs + appMs} ms)");
        }

        // Route B: real `dotnet build` of FsLib + FsApp check via -r:dll.
        {
            var host = PublishAll(lib, app);
            var preBuilt = File.Exists(lib.OutputDllPath);
            var clock = Stopwatch.StartNew();
            var dll = Fixtures.BuildViaDotNet(lib);
            var buildMs = clock.ElapsedMilliseconds;
            var appB = app with { CompilerReferencePaths = [dll] };
            var (appCheck, appMs) = await Timed(host, appB, host.OptionsFor(appB));
            Assert.Empty(appCheck.Diagnostics.Where(d => d.Severity.ToString() == "Error"));
            Record($"two/B       : dotnet build FsLib={buildMs} ms (incremental={preBuilt}) + app check={appMs} ms (dll={dll})");
        }

        // Route B alternative the product already uses in tests: FCS CompileLibrary instead
        // of msbuild — the dll it emits is identical in kind for -r: purposes.
        {
            var host = PublishAll(lib, app);
            var clock = Stopwatch.StartNew();
            var dll = host.CompileLibrary(
                Path.Combine(Path.GetDirectoryName(lib.ProjectFilePath)!, "bin", "fcs", "FsLib.dll"),
                lib.Files.Select(f => f.Path).ToArray());
            var compileMs = clock.ElapsedMilliseconds;
            var appB = app with { CompilerReferencePaths = [dll] };
            var (appCheck, appMs) = await Timed(host, appB, host.OptionsFor(appB));
            Assert.Empty(appCheck.Diagnostics.Where(d => d.Severity.ToString() == "Error"));
            Record($"two/B(fsc)  : checker.Compile FsLib={compileMs} ms + app check={appMs} ms");
        }
    }

    [Fact]
    public async Task three_project_chain_timing()
    {
        var (lib, mid, top) = Three.Value;
        Assert.Equal(new[] { mid.ReferencedDllPath }, top.CompilerReferencePaths);
        Assert.Equal(new[] { lib.ReferencedDllPath }, mid.CompilerReferencePaths);
        Assert.False(File.Exists(lib.ReferencedDllPath));
        Assert.False(File.Exists(mid.ReferencedDllPath));
        Assert.False(File.Exists(lib.OutputDllPath));
        Assert.False(File.Exists(mid.OutputDllPath));
        Assert.False(File.Exists(top.OutputDllPath));
        foreach (var (project, expected) in new[] { (top, mid), (mid, lib) })
        {
            var refs = System.Xml.Linq.XDocument.Load(project.ProjectFilePath)
                .Descendants("ProjectReference").Select(e => (string)e.Attribute("Include")!).ToArray();
            var relative = Assert.Single(refs).Replace('\\', Path.DirectorySeparatorChar);
            Assert.Equal(expected.ProjectFilePath, Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project.ProjectFilePath)!, relative)));
        }

        (FSharpProjectOptions Lib, FSharpProjectOptions Mid, FSharpProjectOptions Top) Options(
            FcsHost host, FixtureProject source)
        {
            var libOptions = host.OptionsFor(lib);
            var midOptions = FcsHost.WithReferencedProjects(host.OptionsFor(mid),
                [FSharpReferencedProject.NewFSharpReference(lib.ReferencedDllPath, libOptions)]);
            var topOptions = FcsHost.WithReferencedProjects(host.OptionsFor(source),
                [FSharpReferencedProject.NewFSharpReference(mid.ReferencedDllPath, midOptions)]);
            var midRef = Assert.IsType<FSharpReferencedProject.FSharpReference>(Assert.Single(midOptions.ReferencedProjects));
            var topRef = Assert.IsType<FSharpReferencedProject.FSharpReference>(Assert.Single(topOptions.ReferencedProjects));
            Assert.Equal(lib.ReferencedDllPath, midRef.projectOutputFile);
            Assert.Same(libOptions, midRef.options);
            Assert.Equal(mid.ReferencedDllPath, topRef.projectOutputFile);
            Assert.Same(midOptions, topRef.options);
            Assert.Contains("-r:" + lib.ReferencedDllPath, midOptions.OtherOptions);
            Assert.Contains("-r:" + mid.ReferencedDllPath, topOptions.OtherOptions);
            Assert.DoesNotContain("-r:" + lib.ReferencedDllPath, topOptions.OtherOptions);
            return (libOptions, midOptions, topOptions);
        }

        var directHost = PublishAll(lib, mid, top);
        var directOptions = Options(directHost, top);
        var direct = await directHost.CheckAsync(top, directOptions.Top);
        var viaLibLine = top.Files[0].Text[..top.Files[0].Text.IndexOf("let viaLib", StringComparison.Ordinal)]
            .Count(c => c == '\n') + 1;
        var viaLibDiagnostics = direct.Diagnostics.Where(d => d.Range.StartLine == viaLibLine).ToArray();
        Record($"three strict/direct diagnostics all={direct.Diagnostics.Length}, viaLib={viaLibDiagnostics.Length}: " +
            string.Join(" | ", viaLibDiagnostics.Select(d => $"{d.ErrorNumber}: {d.Message} @ {d.Range}")));
        Record("three strict/direct all diagnostics: " +
            string.Join(" | ", direct.Diagnostics.Select(d => $"{d.ErrorNumber}: {d.Message} @ {d.Range}")));

        var strictSource = "module FsTop.Run\n\nlet viaMid (n: int) = FsMid.Extra.tripleThenBump n\n";
        var chainTop = top with { Files = [(top.Files[0].Path, strictSource)] };
        foreach (var warm in new[] { false, true })
        {
            var host = PublishAll(lib, mid, chainTop);
            var options = Options(host, chainTop);
            long libMs = 0, midMs = 0;
            if (warm)
            {
                var (libCheck, elapsed) = await Timed(host, lib, options.Lib);
                libMs = elapsed;
                Assert.DoesNotContain(libCheck.Diagnostics, d => d.Severity.ToString() == "Error");
                var (midCheck, duration) = await Timed(host, mid, options.Mid);
                midMs = duration;
                Assert.DoesNotContain(midCheck.Diagnostics, d => d.Severity.ToString() == "Error");
            }
            var (topCheck, topMs) = await Timed(host, chainTop, options.Top);
            Assert.DoesNotContain(topCheck.Diagnostics, d => d.Severity.ToString() == "Error");
            Assert.Contains(topCheck.GetAllUsesOfAllSymbols(null), u => u.Symbol.FullName == "FsMid.Extra.tripleThenBump");
            var checkedMid = await host.CheckAsync(mid, options.Mid);
            Assert.DoesNotContain(checkedMid.Diagnostics, d => d.Severity.ToString() == "Error");
            Assert.Contains(checkedMid.GetAllUsesOfAllSymbols(null), u => u.Symbol.FullName == "FsLib.Core.doubleThenBump");
            Assert.False(File.Exists(lib.ReferencedDllPath));
            Assert.False(File.Exists(mid.ReferencedDllPath));
            Assert.False(File.Exists(lib.OutputDllPath));
            Assert.False(File.Exists(mid.OutputDllPath));
            Assert.False(File.Exists(top.OutputDllPath));
            Record($"three strict/{(warm ? "warm" : "cold")}: lib={libMs} ms, mid={midMs} ms, top={topMs} ms");
        }

        var brokenMid = mid with { CompilerReferencePaths = [] };
        var brokenHost = PublishAll(lib, brokenMid, chainTop);
        var brokenOptions = brokenHost.OptionsFor(brokenMid);
        Assert.Empty(brokenOptions.ReferencedProjects);
        Assert.DoesNotContain("-r:" + lib.ReferencedDllPath, brokenOptions.OtherOptions);
        var broken = await brokenHost.CheckAsync(brokenMid, brokenOptions);
        var errors = broken.Diagnostics.Where(d => d.Severity.ToString() == "Error").ToArray();
        Assert.Contains(errors, d => d.ErrorNumber == 39);
        Record("three strict/missing-mid-lib diagnostics: " + string.Join(" | ", errors.Select(d => $"{d.ErrorNumber}: {d.Message}")));
    }

    [Fact]
    public async Task soft_budget_gates_sequential_cross_project_scan()
    {
        var (lib, app) = Two.Value;
        var host = PublishAll(lib, app);
        var libOptions = host.OptionsFor(lib);
        var libCheck = await host.CheckAsync(lib, libOptions);
        var libSymbol = libCheck.GetAllUsesOfAllSymbols(null)
            .Where(u => u.IsFromDefinition)
            .Select(u => u.Symbol)
            .First(s => s.DisplayName == "doubleThenBump");
        var libItem = new CatalogItem(
            ProductLogic.SignatureOf(libSymbol)!, "doubleThenBump", false,
            lib.Files.Select(f => f.Path).ToArray());

        var appOptionsA = FcsHost.WithReferencedProjects(
            host.OptionsFor(app),
            [FSharpReferencedProject.NewFSharpReference(lib.ReferencedDllPath, libOptions)]);
        var appCheck = await host.CheckAsync(app, appOptionsA);

        int Scan(FSharpCheckProjectResults check, TimeSpan budget, Stopwatch clock, out bool truncated)
        {
            var hits = 0;
            truncated = false;
            foreach (var use in check.GetAllUsesOfAllSymbols(null))
            {
                if (clock.Elapsed >= budget)
                {
                    truncated = true;
                    break;
                }

                if (ProductLogic.SameSymbol(use.Symbol, libItem))
                {
                    hits++;
                }
            }

            return hits;
        }

        // Generous budget: both projects scanned fully.
        var clock = Stopwatch.StartNew();
        var libHits = Scan(libCheck, TimeSpan.FromMinutes(1), clock, out var t1);
        var appHits = Scan(appCheck, TimeSpan.FromMinutes(1), clock, out var t2);
        Record($"budget scan: lib hits={libHits} (truncated={t1}), app hits={appHits} (truncated={t2})");
        Assert.False(t1 || t2);
        Assert.True(appHits >= 1);

        // Zero remaining budget reaching the second project -> truncation flag, no hits.
        var exhausted = new Stopwatch();
        exhausted.Start();
        var appHitsStarved = Scan(appCheck, TimeSpan.Zero, exhausted, out var starved);
        Assert.True(starved);
        Assert.Equal(0, appHitsStarved);
    }
}
