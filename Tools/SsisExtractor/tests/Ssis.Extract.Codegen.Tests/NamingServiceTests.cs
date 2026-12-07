using Ssis.Extract.Codegen;
using Xunit;
using NC = Ssis.Extract.Codegen.NamingService.NamingComponent;
using Fmt = Ssis.Extract.Codegen.NamingService.NamingFormat;
using Role = Ssis.Extract.Codegen.NamingService.NamingRole;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>The 40 required cases of Docs/Emitter-Improvement-Plan.md Appendix F.4 (P3.1).
/// Each [Fact] or [InlineData] row is one F.4 case, numbered in its comment.</summary>
public class NamingServiceTests
{
    private static NamingService Batch(params NC[] components) => new(components);

    // F.4 #1
    [Fact]
    public void F4_01_SourceMethodAndRowType()
    {
        var s = Batch(new NC("1", "FF_SRC_Customers", "DFT_DerivedAndSplit", Role.Source, Fmt.Csv, "Customers.csv"));
        Assert.Equal("ReadCustomers", s.MethodName("1"));
        Assert.Equal("CustomerCsvRow", s.RowTypeName("1"));
    }

    // F.4 #2 (with #1 as the lower RefId in another DFT)
    [Fact]
    public void F4_02_RowTypeCollisionQualifiedByOwningDataFlow()
    {
        var s = Batch(
            new NC("1", "FF_SRC_Customers", "DFT_DerivedAndSplit", Role.Source, Fmt.Csv, "Customers.csv"),
            new NC("2", "FF_SRC_Customers4", "DFT_MergeSortedBranches", Role.Source, Fmt.Csv, "Customers.csv"));
        Assert.Equal("MergeSortedBranchesCustomerCsvRow", s.RowTypeName("2"));
        Assert.Equal("CustomerCsvRow", s.RowTypeName("1"));
    }

    // F.4 #3
    [Fact]
    public void F4_03_DestinationMethod()
    {
        var s = Batch(new NC("1", "OLEDST_CustomerEnriched", "DFT_X", Role.Destination, Fmt.Sql, "dbo.CustomerEnriched"));
        Assert.Equal("WriteCustomerEnriched", s.MethodName("1"));
    }

    // F.4 #4
    [Fact]
    public void F4_04_RouterName()
    {
        Assert.Equal("ValidityRouter", NamingService.RouterName("CSPLIT_Validity"));
    }

    // F.4 #5
    [Fact]
    public void F4_05_BranchTransformName()
    {
        Assert.Equal("ValidCustomerEnrichedTransform", NamingService.BranchTransform("Valid", "CustomerEnriched"));
    }

    // F.4 #6
    [Fact]
    public void F4_06_LookupClassAndField()
    {
        Assert.Equal("CountryLookup", NamingService.LookupClass("LKP_Country"));
        Assert.Equal("_countryLookup", NamingService.LookupField("LKP_Country"));
    }

    // F.4 #7
    [Fact]
    public void F4_07_AccumulatorName()
    {
        Assert.Equal("ByRegionAccumulator", NamingService.Accumulator("AGG_ByRegion"));
    }

    // F.4 #8
    [Fact]
    public void F4_08_ConversionName()
    {
        Assert.Equal("TypesConversion", NamingService.Conversion("DCONV_Types"));
    }

    // F.4 #9
    [Fact]
    public void F4_09_SortOrderName()
    {
        Assert.Equal("CanadaSortOrder", NamingService.SortOrder("SORT_Canada"));
    }

    // F.4 #10
    [Fact]
    public void F4_10_MergeJoinNameAndMapper()
    {
        Assert.Equal("CustomerContacts", NamingService.Stripped("MRG_CustomerContacts"));
        Assert.Equal("CustomerContactsMapper", NamingService.MapperName("MRG_CustomerContacts"));
    }

    // F.4 #11 and #12 (SQL task and DFT name, no verb prefix per the orchestrator decision)
    [Theory]
    [InlineData("SQL_TruncateEnriched", "TruncateEnriched")]
    [InlineData("DFT_LookupAndAggregate", "LookupAndAggregate")]
    public void F4_11_12_TaskMethodNames(string componentName, string expected)
    {
        var s = Batch(new NC("1", componentName, "DFT_X", Role.Task));
        Assert.Equal(expected, s.MethodName("1"));
    }

    // F.4 #13
    [Fact]
    public void F4_13_DefaultOleDbSourceUsesTableNoun()
    {
        var s = Batch(new NC("1", "OLE DB Source", "DFT_X", Role.Source, Fmt.Sql, "dbo.Orders"));
        Assert.Equal("ReadOrders", s.MethodName("1"));
        Assert.Equal("OrderSqlRow", s.RowTypeName("1"));
    }

    // F.4 #14
    [Fact]
    public void F4_14_DefaultFlatFileSourceUsesFileNoun()
    {
        var s = Batch(new NC("1", "Flat File Source", "DFT_X", Role.Source, Fmt.Csv, "sales-jan.csv"));
        Assert.Equal("ReadSalesJan", s.MethodName("1"));
        Assert.Equal("SalesJanCsvRow", s.RowTypeName("1"));
    }

    // F.4 #15 and #16 (case-insensitive prefix, hyphen separators)
    [Theory]
    [InlineData("ff_src_customers")]
    [InlineData("FF-SRC-Customers")]
    public void F4_15_16_PrefixMatchingIsCaseAndSeparatorTolerant(string componentName)
    {
        var s = Batch(new NC("1", componentName, "DFT_X", Role.Source, Fmt.Csv, "Customers.csv"));
        Assert.Equal("ReadCustomers", s.MethodName("1"));
    }

    // F.4 #17, #18, #19
    [Theory]
    [InlineData("SCR_CleanseCustomerRow", "CleanseCustomerRow")]
    [InlineData("SEQ_Prepare", "Prepare")]
    [InlineData("FST_ArchiveWorkbook", "ArchiveWorkbook")]
    public void F4_17_18_19_ContainerAndScriptPrefixes(string componentName, string expected)
    {
        Assert.Equal(expected, NamingService.Stripped(componentName));
    }

    // F.4 #20: a single keyword word is escaped and not capitalised
    [Fact]
    public void F4_20_KeywordIsEscaped()
    {
        Assert.Equal("@class", NamingService.Stripped("class"));
    }

    // F.4 #21: a leading digit gets the SanitizeIdentifier underscore
    [Fact]
    public void F4_21_LeadingDigitGetsUnderscore()
    {
        var s = Batch(new NC("1", "1stLoad", "DFT_X", Role.Task));
        Assert.Equal("_1stLoad", s.MethodName("1"));
    }

    // F.4 #22 to #27
    [Theory]
    [InlineData("Countries", "Country")]
    [InlineData("Addresses", "Address")]
    [InlineData("Status", "Status")]
    [InlineData("Analysis", "Analysis")]
    [InlineData("Glass", "Glass")]
    [InlineData("Boxes", "Box")]
    public void F4_22_to_27_Singularisation(string word, string expected)
    {
        Assert.Equal(expected, NamingService.Singular(word));
    }

    // F.4 #28
    [Fact]
    public void F4_28_SqlTableNounDropsSchema()
    {
        var s = Batch(new NC("1", "OLE DB Source", "DFT_X", Role.Source, Fmt.Sql, "dbo.StagingCustomers"));
        Assert.Equal("StagingCustomer", s.EntityName("1"));
        Assert.Equal("StagingCustomerSqlRow", s.RowTypeName("1"));
    }

    // F.4 #29
    [Fact]
    public void F4_29_BracketedSqlTableNounIsPascalCased()
    {
        var s = Batch(new NC("1", "OLE DB Source", "DFT_X", Role.Source, Fmt.Sql, "[dbo].[Customer Export Log]"));
        Assert.Equal("CustomerExportLog", s.EntityName("1"));
    }

    // F.4 #30
    [Fact]
    public void F4_30_FileNameWithSpacesIsPascalCased()
    {
        var s = Batch(new NC("1", "Flat File Source", "DFT_X", Role.Source, Fmt.Csv, "Customer Export Log.csv"));
        Assert.Equal("CustomerExportLog", s.EntityName("1"));
    }

    // F.4 #31: same DFT, so numeric suffixes in RefId order
    [Fact]
    public void F4_31_SameDataFlowCollisionUsesNumericSuffix()
    {
        var s = Batch(
            new NC("1", "FF_SRC_Customers", "DFT_X", Role.Other),
            new NC("2", "OLEDST_Customers", "DFT_X", Role.Other));
        Assert.Equal("Customers", s.Name("1"));
        Assert.Equal("Customers2", s.Name("2"));
    }

    // F.4 #32
    [Fact]
    public void F4_32_InnerCacheWordIsNotStripped()
    {
        Assert.Equal("CountryCacheLookup", NamingService.LookupClass("LKP_CountryCache"));
    }

    // F.4 #33 to #35
    [Theory]
    [InlineData("DER_TagValid", "TagValid")]
    [InlineData("MCAST_Matched", "Matched")]
    [InlineData("RC_UnmatchedRows", "UnmatchedRows")]
    public void F4_33_to_35_StrippedNames(string componentName, string expected)
    {
        Assert.Equal(expected, NamingService.Stripped(componentName));
    }

    // F.4 #36 and #37
    [Fact]
    public void F4_36_37_UnitClassSuffixes()
    {
        Assert.Equal("SetFlag", NamingService.Stripped("OLECMD_SetFlag"));
        Assert.Equal("SetFlagCommand", NamingService.CommandUnit("OLECMD_SetFlag"));
        Assert.Equal("DimCustomer", NamingService.Stripped("SCD_DimCustomer"));
        Assert.Equal("DimCustomerScd", NamingService.ScdUnit("SCD_DimCustomer"));
    }

    // F.4 #38
    [Fact]
    public void F4_38_UnionName()
    {
        Assert.Equal("Recombine", NamingService.Stripped("UNION_Recombine"));
    }

    // F.4 #39
    [Fact]
    public void F4_39_ExcelSourceStripsSheetDollar()
    {
        var s = Batch(new NC("1", "EXCEL_SRC_Drip", "DFT_X", Role.Source, Fmt.Excel, "DripEligibility$"));
        Assert.Equal("ReadDrip", s.MethodName("1"));
        Assert.Equal("DripEligibilityExcelRow", s.RowTypeName("1"));
    }

    // F.4 #40
    [Fact]
    public void F4_40_XmlSource()
    {
        var s = Batch(new NC("1", "XML_SRC_Orders", "DFT_X", Role.Source, Fmt.Xml, "orders.xml"));
        Assert.Equal("ReadOrders", s.MethodName("1"));
        Assert.Equal("OrderXmlRow", s.RowTypeName("1"));
    }
}
