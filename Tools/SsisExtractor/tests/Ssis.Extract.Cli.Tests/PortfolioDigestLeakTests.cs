using Ssis.Extract.Dtsx;
using Xunit;

namespace Ssis.Extract.Cli.Tests;

/// <summary>
/// Phase 7.2 of the independent-review fix plan
/// (<c>C:\Users\yashpal.singh01\.claude\plans\snappy-skipping-grove.md</c>). Runs the whole
/// <c>ssisx extract</c> pipeline against a real, checked-in copy of the RBC_Demo_ETL portfolio
/// (the fixture Phase 0 already copied to <c>Fixtures/Robustness/pipeline_good/</c>) and asserts
/// that neither <c>portfolio-digest.md</c> nor <c>portfolio-digest.json</c> -- the ONE artifact
/// this tool's own design intends to leave a locked-down client site -- contains a single
/// executable/connection-manager/pipeline-component ObjectName drawn from the real specs.
///
/// Built generically (every real name in the loaded specs, not a hand-picked list of "known
/// leaky" strings) so it keeps proving the allow-list property even as the portfolio's own real
/// task/component/connection-manager names change over time.
/// </summary>
public class PortfolioDigestLeakTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ssisx-digest-leak-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private static string ThisFilePath([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    private static readonly string RbcInputDir = Path.Combine(
        Path.GetDirectoryName(ThisFilePath())!, "Fixtures", "Robustness", "pipeline_good");

    [Fact]
    public void PortfolioDigest_NeverContainsARealObjectName_FromTheRbcPortfolio()
    {
        var outDir = Path.Combine(_root, "out");
        var exit = ExtractCommand.Run(["--input", RbcInputDir, "--out", outDir, "--recursive"]);
        Assert.True(exit is 0 or 2, $"extract exited {exit}, expected a benign duplicate-name skip (0/2) -- something else failed");

        var digestMd = File.ReadAllText(Path.Combine(outDir, "metadata", "report", "portfolio-digest.md"));
        var digestJson = File.ReadAllText(Path.Combine(outDir, "metadata", "report", "portfolio-digest.json"));

        // Every real, identifying name the extractor produced for this portfolio: package
        // ObjectNames, every executable's own ObjectName (tasks/containers/loops/handlers),
        // every connection manager's ObjectName, and every pipeline component's Name -- the
        // exact vocabulary PortfolioDigest.cs's own doc comment says must never appear.
        // Deliberately excludes the package's own ObjectName: PortfolioDigest already
        // pseudonymizes it (PKG-nnn) by design, and one real RBC package is literally named
        // "Package" -- a plain English word that legitimately appears throughout the digest's
        // own vocabulary prose ("Package names appear only as pseudonyms"), so testing for it
        // as a substring would be a false positive, not evidence of a leak. Connection
        // managers/executables/pipeline components are real signal: none of their names in this
        // portfolio collides with the digest's own prose.
        using var loaded = PackageLoader.Load(RbcInputDir, noRedact: false, recursive: true);
        var realNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pkg in loaded.Packages)
        {
            foreach (var cm in pkg.ConnectionManagers) realNames.Add(cm.ObjectName);
            foreach (var ex in PackageTree.AllExecutables(pkg))
            {
                if (!string.IsNullOrWhiteSpace(ex.ObjectName)) realNames.Add(ex.ObjectName!);
                if (ex.DataFlowTask?.Pipeline is { } pipeline)
                {
                    foreach (var comp in pipeline.Components) realNames.Add(comp.Name);
                }
            }
        }

        // Filter out names too short/generic to be a meaningful leak signal on their own (a
        // 2-3 char name could coincidentally appear inside an unrelated word in the digest's
        // own prose, e.g. a GapKind name) -- every real name in this portfolio is well over
        // this length, so the filter costs nothing here.
        var meaningfulNames = realNames.Where(n => n.Length >= 5).ToList();
        Assert.NotEmpty(meaningfulNames);

        var leaksInMd = meaningfulNames.Where(n => digestMd.Contains(n, StringComparison.Ordinal)).ToList();
        var leaksInJson = meaningfulNames.Where(n => digestJson.Contains(n, StringComparison.Ordinal)).ToList();

        Assert.True(leaksInMd.Count == 0, $"portfolio-digest.md leaks real identifier(s): {string.Join(", ", leaksInMd)}");
        Assert.True(leaksInJson.Count == 0, $"portfolio-digest.json leaks real identifier(s): {string.Join(", ", leaksInJson)}");
    }
}
