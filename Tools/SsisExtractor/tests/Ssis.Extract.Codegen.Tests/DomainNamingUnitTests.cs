using System.Runtime.CompilerServices;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>P3.9a (Appendix F.6): under --naming domain, the Derived Column holder, Lookup unit, Merge Join
/// row/mapper, Multicast branch transform, flat-file record and PctSampling router take their F.6 names.
/// Each test also checks the ssis-mode name is gone in domain mode, so the flag is proven to change it.</summary>
public class DomainNamingUnitTests
{
    private static string ThisFilePath([CallerFilePath] string path = "") => path;

    private static PackageSpec LoadSyntheticFixture(string dtsxFileName)
    {
        var fixturesDir = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures"));
        return DtsxPackageReader.Read(Path.Combine(fixturesDir, dtsxFileName), noRedact: false);
    }

    private static HashSet<string> FilesOf(PackageSpec package, bool domain) =>
        PackageGenerator.Generate(package, namespacePrefix: null,
                naming: domain ? NamingComponentBuilder.Build(package) : null)
            .Files.Select(f => Path.GetFileName(f.RelativePath)).ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void DomainNaming_LookupUnit_UsesF63Name()
    {
        var package = LoadSyntheticFixture("SyntheticLookupThenAggregate.dtsx");
        var domain = FilesOf(package, domain: true);
        var ssis = FilesOf(package, domain: false);

        Assert.Contains("CountryLookupUnit.cs", domain);
        Assert.Contains("CountryLookup.cs", domain);
        Assert.DoesNotContain("LKP_CountryUnit.cs", domain);
        Assert.DoesNotContain("CountryLookupUnit.cs", ssis);
    }

    [Fact]
    public void DomainNaming_MulticastBranchTransform_UsesF65Name()
    {
        var package = LoadSyntheticFixture("SyntheticMulticast.dtsx");
        var domain = FilesOf(package, domain: true);
        var ssis = FilesOf(package, domain: false);

        Assert.Contains("MCFanoutMulticastOutput1Transform.cs", domain);
        Assert.Contains("MCFanoutMulticastOutput2Transform.cs", domain);
        Assert.DoesNotContain("MCFanoutMulticastOutput1Transform.cs", ssis);
        Assert.Contains("MC_Fanout_MulticastOutput1.cs", ssis);
    }

    [Fact]
    public void DomainNaming_MergeJoinRowAndMapper_UseF62Names()
    {
        var package = LoadSyntheticFixture("SyntheticMergeJoin.dtsx");
        var domain = FilesOf(package, domain: true);
        var ssis = FilesOf(package, domain: false);

        Assert.Contains("LeftRightRow.cs", domain);
        Assert.Contains("LeftRightMapper.cs", domain);
        Assert.DoesNotContain("LeftRightRow.cs", ssis);
    }

    [Fact]
    public void DomainNaming_PctSamplingRouter_UsesF67Name()
    {
        var package = LoadSyntheticFixture("SyntheticPctSampling.dtsx");
        var domain = FilesOf(package, domain: true);
        var ssis = FilesOf(package, domain: false);

        Assert.Contains("PCTSAMPTenPercentRouter.cs", domain);
        Assert.DoesNotContain("PCTSAMPTenPercentRouter.cs", ssis);
        Assert.Contains("PCTSAMP_TenPercentSamplingRouter.cs", ssis);
    }

    [Fact]
    public void DomainNaming_ComponentMap_MapsTheLookupUnitAndPctSamplingRouterToTheirDomainNames()
    {
        // P3.9a: component-map.md resolves the F.6 identifiers back to their components, so neither row is
        // "unclassified" under --naming domain (ssis mode is unchanged and its own map is not asserted here).
        var package = LoadSyntheticFixture("SyntheticLookupThenAggregate.dtsx");
        var map = PackageGenerator.Generate(package, namespacePrefix: null, naming: NamingComponentBuilder.Build(package))
            .Files.Single(f => f.RelativePath.EndsWith("component-map.md", StringComparison.Ordinal)).Content;
        Assert.Contains("| LKP_Country | Microsoft.Lookup | `CountryLookupUnit`", map);

        var sampling = LoadSyntheticFixture("SyntheticPctSampling.dtsx");
        var samplingMap = PackageGenerator.Generate(sampling, namespacePrefix: null, naming: NamingComponentBuilder.Build(sampling))
            .Files.Single(f => f.RelativePath.EndsWith("component-map.md", StringComparison.Ordinal)).Content;
        Assert.Contains("| PCTSAMP_TenPercent | Microsoft.PctSampling | `PCTSAMPTenPercentRouter`", samplingMap);
    }

    [Fact]
    public void DomainNaming_FlatFileRecordAndDerivation_UseF61AndF64Names()
    {
        var package = LoadSyntheticFixture("SyntheticFlatFileDestination.dtsx");
        var domain = FilesOf(package, domain: true);
        var ssis = FilesOf(package, domain: false);

        Assert.Contains("ExportDelimitedRecord.cs", domain);
        Assert.Contains("ExportDelimitedRecordTransform.cs", domain);
        Assert.Contains("LoadedAtUtcDerivation.cs", domain);
        Assert.DoesNotContain("ExportDelimitedRecord.cs", ssis);
        Assert.DoesNotContain("LoadedAtUtcDerivation.cs", ssis);
        Assert.Contains("DER_LoadedAtUtc.cs", ssis);
    }

    [Fact]
    public void DomainNaming_MulticastFlatFileBranch_UsesFlatFileRecordName()
    {
        var package = LoadSyntheticFixture("SyntheticMulticast.dtsx");
        var domain = FilesOf(package, domain: true);
        var ssis = FilesOf(package, domain: false);

        Assert.Contains("FixedWidthImportRecord.cs", domain);
        Assert.DoesNotContain("FixedWidthImportRecord.cs", ssis);
    }

    [Fact]
    public void ResolveDomainFlatFileRecordNames_DistinctDestinations_TakeAscendingSuffixesInRefIdOrder()
    {
        var names = PackageGenerator.ResolveDomainFlatFileRecordNames("DFT_ExportCustomers", ["b", "a", "a"]);

        Assert.Equal(2, names.Count);
        Assert.Equal("ExportCustomersRecord", names["a"]);
        Assert.Equal("ExportCustomersRecord2", names["b"]);
    }

    [Fact]
    public void ResolveDomainFlatFileRecordNames_NoDestinations_ReturnsEmpty()
    {
        Assert.Empty(PackageGenerator.ResolveDomainFlatFileRecordNames("DFT_ExportCustomers", []));
    }}
