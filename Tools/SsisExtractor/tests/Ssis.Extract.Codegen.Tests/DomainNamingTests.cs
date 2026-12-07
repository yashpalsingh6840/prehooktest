using System.Runtime.CompilerServices;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>
/// P3.3 (Docs/Emitter-Improvement-Plan.md, Appendix F.5): under <c>--naming domain</c>, Conditional Split
/// routers and split-branch transforms take their domain names; ssis mode keeps the component-derived names.
/// </summary>
public class DomainNamingTests
{
    private static string ThisFilePath([CallerFilePath] string path = "") => path;

    private static PackageSpec LoadSyntheticFixture(string dtsxFileName)
    {
        var fixturesDir = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures"));
        return DtsxPackageReader.Read(Path.Combine(fixturesDir, dtsxFileName), noRedact: false);
    }

    [Fact]
    public void DomainNaming_TransformsAndRouters_ConditionalSplitRemerge_UsesAppendixFNames()
    {
        var package = LoadSyntheticFixture("SyntheticConditionalSplitRemerge.dtsx");

        var domain = PackageGenerator.Generate(package, namespacePrefix: null,
            naming: NamingComponentBuilder.Build(package));
        var domainFiles = domain.Files.Select(f => f.RelativePath).ToHashSet();

        // F.5: router AmountRouter; branch transforms <Output><Entity>Transform.
        Assert.Contains("Mapping/AmountRouter.cs", domainFiles);
        Assert.Contains("Mapping/HighSyntheticRemergeTargetTransform.cs", domainFiles);
        Assert.Contains("Mapping/LowSyntheticRemergeTargetTransform.cs", domainFiles);
        Assert.DoesNotContain("Mapping/CSPLIT_AmountRouter.cs", domainFiles);
        Assert.DoesNotContain("Mapping/CSPLIT_Amount_High.cs", domainFiles);
        Assert.DoesNotContain("Mapping/CSPLIT_Amount_Low.cs", domainFiles);
    }

    [Fact]
    public void DomainNaming_TransformsAndRouters_ConditionalSplitRemerge_SsisModeKeepsComponentNames()
    {
        var package = LoadSyntheticFixture("SyntheticConditionalSplitRemerge.dtsx");

        // Default (no naming service) is ssis mode: the component-derived names, unchanged.
        var ssis = PackageGenerator.Generate(package, namespacePrefix: null);
        var ssisFiles = ssis.Files.Select(f => f.RelativePath).ToHashSet();

        Assert.Contains("Mapping/CSPLIT_AmountRouter.cs", ssisFiles);
        Assert.Contains("Mapping/CSPLIT_Amount_High.cs", ssisFiles);
        Assert.Contains("Mapping/CSPLIT_Amount_Low.cs", ssisFiles);
        Assert.DoesNotContain("Mapping/AmountRouter.cs", ssisFiles);
    }

    [Fact]
    public void DomainNaming_PackageMembers_ConditionalSplitRemerge_UsesSourceAndDestinationMethodNames()
    {
        // P3.4 (Appendix F.2/F.5): source method Read+<table noun>, destination Write+<entity>, DFT step
        // stripped. The ssis names are asserted too, so the test proves the flag actually changes them.
        var package = LoadSyntheticFixture("SyntheticConditionalSplitRemerge.dtsx");
        var domain = PackageGenerator.Generate(package, namespacePrefix: null, naming: NamingComponentBuilder.Build(package));
        var ssis = PackageGenerator.Generate(package, namespacePrefix: null);

        var domainText = domain.Files.Single(f => f.RelativePath == "SyntheticConditionalSplitRemerge.cs").Content;
        var ssisText = ssis.Files.Single(f => f.RelativePath == "SyntheticConditionalSplitRemerge.cs").Content;

        Assert.Contains("internal async Task ConditionalSplitRemergeDemo(", domainText);
        Assert.Contains("internal IRowSource<SyntheticRemergeInputSqlRow> ReadSyntheticRemergeInput(", domainText);
        Assert.Contains("internal IBulkSink<SyntheticRemergeTarget> WriteSyntheticRemergeTarget(", domainText);
        Assert.Contains("internal async Task DFT_ConditionalSplitRemergeDemo(", ssisText);
        Assert.Contains("internal IBulkSink<SyntheticRemergeTarget> OLEDBDestination(", ssisText);
    }

    [Fact]
    public void DomainNaming_PackageMembers_LookupThenAggregate_UsesLookupFieldAndSourceNames()
    {
        // P3.4 (F.4 #6): LKP_Country's cache field is _countryLookup under --naming domain. The Lookup
        // unit field follows the F.6.3 unit class (countryLookupUnit, P3.9a); the cache and unit classes are F.6.3.
        var package = LoadSyntheticFixture("SyntheticLookupThenAggregate.dtsx");
        var domain = PackageGenerator.Generate(package, namespacePrefix: null, naming: NamingComponentBuilder.Build(package));
        var ssis = PackageGenerator.Generate(package, namespacePrefix: null);

        var domainText = domain.Files.Single(f => f.RelativePath == "SyntheticLookupThenAggregate.cs").Content;
        var ssisText = ssis.Files.Single(f => f.RelativePath == "SyntheticLookupThenAggregate.cs").Content;

        // P3.9a (F.6.3): the cache class is CountryLookup and the unit class CountryLookupUnit under domain naming.
        Assert.Contains("private ILookupCache<string, CountryLookup.ReferenceRow> _countryLookup = null!;", domainText);
        Assert.Contains("countryLookupUnit = new CountryLookupUnit(_countryLookup);", domainText);
        Assert.Contains("internal async Task LookupAndAggregate(", domainText);
        Assert.Contains("internal IRowSource<SyntheticLookupThenAggregateSourceSqlRow> ReadSyntheticLookupThenAggregateSource(", domainText);
        Assert.Contains("private ILookupCache<string, LKP_CountryCache.ReferenceRow> lKP_CountryCache = null!;", ssisText);
        Assert.Contains("internal async Task DFT_LookupAndAggregate(", ssisText);
    }
    [Fact]
    public void DomainNaming_TransformsAndRouters_LookupThenAggregate_HasNoSplitRouterOrBranchTransform()
    {
        // This fixture has a Multicast and an Aggregate but no Conditional Split. Appendix F gives no
        // router or split-branch rule for it, so the P3.3 sites stay on their ssis names in both modes.
        // The Lookup field and accumulator names (F.5) belong to P3.4 and Wave U, not this test.
        var package = LoadSyntheticFixture("SyntheticLookupThenAggregate.dtsx");

        var domain = PackageGenerator.Generate(package, namespacePrefix: null,
            naming: NamingComponentBuilder.Build(package));
        var domainFiles = domain.Files.Select(f => f.RelativePath).ToHashSet();

        Assert.DoesNotContain(domainFiles, f => f.StartsWith("Mapping/", StringComparison.Ordinal) && f.EndsWith("Router.cs", StringComparison.Ordinal));
        Assert.Contains("Mapping/SyntheticLookupThenAggregateTargetTransform.cs", domainFiles);

        var ssis = PackageGenerator.Generate(package, namespacePrefix: null);
        // Mapping/ paths only: the row-type files differ by design under domain naming (P3.2), but no
        // P3.3 router or transform site applies here, so the transform file names must match exactly.
        static IEnumerable<string> MappingPaths(IEnumerable<string> paths) =>
            paths.Where(p => p.StartsWith("Mapping/", StringComparison.Ordinal)).OrderBy(p => p, StringComparer.Ordinal);
        // P3.9a (F.6.3, F.2): the Lookup cache and unit classes are renamed under domain naming. Every other
        // Mapping/ path must match the ssis set exactly.
        var expected = MappingPaths(ssis.Files.Select(f => f.RelativePath))
            .Select(p => p.Replace("Mapping/LKP_CountryCache.cs", "Mapping/CountryLookup.cs", StringComparison.Ordinal)
                          .Replace("Mapping/LKP_Country.cs", "Mapping/CountryLookupUnit.cs", StringComparison.Ordinal))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        Assert.Equal(expected, MappingPaths(domainFiles).ToList());
    }
}