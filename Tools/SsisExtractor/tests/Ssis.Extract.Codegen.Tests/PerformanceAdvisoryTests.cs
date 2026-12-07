using System.Runtime.CompilerServices;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Analysis;
using Ssis.Extract.Model.Package;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>
/// P2.7: non-blocking performance advisories and the README "Performance decisions" table. Every
/// advisory is a Location "&lt;Flow&gt;.Performance" gap with IsBlocking false, and the README
/// section appears only when at least one row exists (so an unaffected package's README is
/// byte-identical to before this chunk).
/// </summary>
public class PerformanceAdvisoryTests
{
    private static string ThisFilePath([CallerFilePath] string path = "") => path;

    private static PackageSpec LoadSyntheticFixture(string dtsxFileName)
    {
        var fixturesDir = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures"));
        return DtsxPackageReader.Read(Path.Combine(fixturesDir, dtsxFileName), noRedact: false);
    }

    private static string ReadmeOf(PackageGenerateResult result) =>
        result.Files.Single(f => f.RelativePath.EndsWith("README.md", StringComparison.Ordinal)).Content;

    [Fact]
    public void Lookup_ProducesAPerformanceAdvisory_AndAReadmeRowPointingAtAppsettings()
    {
        var result = PackageGenerator.Generate(LoadSyntheticFixture("SyntheticLookupSingle.dtsx"), namespacePrefix: null);

        var advisories = result.Gaps.Where(g => g.Location.EndsWith(".Performance", StringComparison.Ordinal)).ToList();
        Assert.Single(advisories);
        Assert.False(advisories[0].IsBlocking);
        Assert.Contains("Lookups:", advisories[0].Reason);

        var readme = ReadmeOf(result);
        Assert.Contains("## Performance decisions", readme, StringComparison.Ordinal);
        Assert.Contains("appsettings Lookups:", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void Multicast_WithTwoBranches_ProducesNoPerformanceAdvisory()
    {
        // Trigger rules: a Multicast advisory fires only above two branches, and this fixture
        // has exactly two, so no row and therefore no README section.
        var result = PackageGenerator.Generate(LoadSyntheticFixture("SyntheticMulticast.dtsx"), namespacePrefix: null);

        Assert.DoesNotContain(result.Gaps, g => g.Location.EndsWith(".Performance", StringComparison.Ordinal));
        Assert.DoesNotContain("## Performance decisions", ReadmeOf(result), StringComparison.Ordinal);
    }

    [Fact]
    public void Aggregate_WithCountOnly_ProducesNoPerformanceAdvisory()
    {
        // Trigger rules: only CountDistinct (AggregationType 3) fires; this fixture uses Count (1).
        var result = PackageGenerator.Generate(LoadSyntheticFixture("SyntheticAggregate.dtsx"), namespacePrefix: null);

        Assert.DoesNotContain(result.Gaps, g => g.Location.EndsWith(".Performance", StringComparison.Ordinal));
        Assert.DoesNotContain("## Performance decisions", ReadmeOf(result), StringComparison.Ordinal);
    }

    [Fact]
    public void Advisories_AreNonBlocking_AndDeterministic()
    {
        var package = LoadSyntheticFixture("SyntheticLookupSingle.dtsx");
        var first = PackageGenerator.Generate(package, namespacePrefix: null);
        var second = PackageGenerator.Generate(package, namespacePrefix: null);

        var firstAdvisories = first.Gaps.Where(g => g.Location.EndsWith(".Performance", StringComparison.Ordinal)).ToList();
        Assert.All(firstAdvisories, g => Assert.False(g.IsBlocking));
        Assert.Equal(
            second.Gaps.Where(g => g.Location.EndsWith(".Performance", StringComparison.Ordinal)).Select(g => (g.Location, g.Reason)),
            firstAdvisories.Select(g => (g.Location, g.Reason)));
        Assert.Equal(ReadmeOf(first), ReadmeOf(second));
    }
}
