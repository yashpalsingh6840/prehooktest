using Ssis.Extract.Codegen;
using Xunit;
using NC = Ssis.Extract.Codegen.NamingService.NamingComponent;
using Role = Ssis.Extract.Codegen.NamingService.NamingRole;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>P3.9a: the Appendix F.6 rules (Derived Column holder, Merge Join row, Lookup unit, flat-file
/// record, Multicast/SCD branch transform, PctSampling router) and the F.6 batch collision rule.</summary>
public class NamingServiceUnitTests
{
    [Fact]
    public void F6_01_DerivedColumnHolderClass()
    {
        Assert.Equal("EnrichDerivation", NamingService.DerivationClass("DER_Enrich"));
        Assert.Equal("LoadedAtUtcDerivation", NamingService.DerivationClass("DER_LoadedAtUtc"));
    }

    [Fact]
    public void F6_02_MergeJoinRowType_MapperKeepsF4_10()
    {
        Assert.Equal("CustomerContactsRow", NamingService.MergeJoinRow("MRG_CustomerContacts"));
        Assert.Equal("CustomerContactsMapper", NamingService.MapperName("MRG_CustomerContacts"));
    }

    [Fact]
    public void F6_03_LookupUnitClass_CacheClassKeepsF2()
    {
        Assert.Equal("CountryLookupUnit", NamingService.LookupUnit("LKP_Country"));
        Assert.Equal("CountryLookup", NamingService.LookupClass("LKP_Country"));
    }

    [Fact]
    public void F6_04_FlatFileRecordFromDataFlowName()
    {
        Assert.Equal("ExportCustomersRecord", NamingService.FlatFileRecord("DFT_ExportCustomers"));
        Assert.Equal("ExportCustomersRecordTransform", NamingService.FlatFileRecord("DFT_ExportCustomers") + "Transform");
    }

    [Fact]
    public void F6_05_MulticastBranchTransform()
    {
        Assert.Equal("FixedRowsOutput1Transform", NamingService.BranchOutputTransform("MCAST_FixedRows", "Output 1"));
    }

    [Fact]
    public void F6_06_ScdBranchTransform()
    {
        Assert.Equal("DimCustomerChangingAttributeUpdatesTransform",
            NamingService.BranchOutputTransform("SCD_DimCustomer", "Changing Attribute Updates"));
    }

    [Fact]
    public void F6_07_PctSamplingRouter()
    {
        // "PCT" is not in the F.1 prefix list, so it survives stripping (F.6.7, deliberate; see the note there).
        Assert.Equal("PCTSampleRouter", NamingService.SamplingRouterName("PCT_Sample"));
        Assert.Equal("PCTSAMPTenPercentRouter", NamingService.SamplingRouterName("PCTSAMP_TenPercent"));
    }

    [Fact]
    public void F6_08_UnitCollision_OtherDataFlowGetsItsQualifier()
    {
        var resolved = NamingService.ResolveUnitNames(new[]
        {
            (new NC("1", "LKP_Country", "DFT_LoadA", Role.Other), NamingService.LookupUnit("LKP_Country")),
            (new NC("2", "LKP_Country2", "DFT_LoadB", Role.Other), NamingService.LookupUnit("LKP_Country")),
        });
        Assert.Equal("CountryLookupUnit", resolved["1"]);
        Assert.Equal("LoadBCountryLookupUnit", resolved["2"]);
    }

    [Fact]
    public void F6_09_UnitCollision_SameDataFlowGetsNumericSuffixInRefIdOrder()
    {
        var resolved = NamingService.ResolveUnitNames(new[]
        {
            (new NC("b", "DER_Enrich", "DFT_Same", Role.Other), NamingService.DerivationClass("DER_Enrich")),
            (new NC("a", "DER_Enrich", "DFT_Same", Role.Other), NamingService.DerivationClass("DER_Enrich")),
        });
        Assert.Equal("EnrichDerivation", resolved["a"]);
        Assert.Equal("EnrichDerivation2", resolved["b"]);
    }

    [Fact]
    public void F6_10_UnitCollision_IsIndependentOfInputOrder()
    {
        var items = new[]
        {
            (new NC("1", "MRG_X", "DFT_A", Role.Other), NamingService.MergeJoinRow("MRG_X")),
            (new NC("2", "MRG_X", "DFT_B", Role.Other), NamingService.MergeJoinRow("MRG_X")),
            (new NC("3", "MRG_X", "DFT_C", Role.Other), NamingService.MergeJoinRow("MRG_X")),
        };
        var forward = NamingService.ResolveUnitNames(items);
        var reversed = NamingService.ResolveUnitNames(items.Reverse());
        foreach (var refId in new[] { "1", "2", "3" })
            Assert.Equal(forward[refId], reversed[refId]);
    }
}
