using System.Runtime.CompilerServices;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>
/// P3.2 (Docs/Emitter-Improvement-Plan.md, Appendix F.2 and F.5): the <c>--naming domain</c> row-type
/// names for the two fixtures the chunk names, plus the SqlCommand-noun helper the source-row naming relies on.
/// </summary>
public class DomainNamingRowTypeTests
{
    private static string ThisFilePath([CallerFilePath] string path = "") => path;

    // tests/Ssis.Extract.Codegen.Tests -> tests/Ssis.Extract.Tests/Fixtures.
    private static PackageSpec LoadSyntheticFixture(string dtsxFileName)
    {
        var fixturesDir = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures"));
        return DtsxPackageReader.Read(Path.Combine(fixturesDir, dtsxFileName), noRedact: false);
    }

    [Fact]
    public void DomainNaming_RowTypes_SyntheticConditionalSplitRemerge_NamesTheSourceFromItsSqlCommandTable()
    {
        // SqlCommand "SELECT ID, Amount FROM dbo.SyntheticRemergeInput" -> noun SyntheticRemergeInput (F.2 Row type,
        // table without schema), so the row type is SyntheticRemergeInputSqlRow. The ssis-mode name for the same
        // source is the split flow's own name, DFT_ConditionalSplitRemergeDemoSqlRow (split flows key off the
        // Data Flow Task, not a destination entity), which must stay unchanged.
        var package = LoadSyntheticFixture("SyntheticConditionalSplitRemerge.dtsx");

        var domain = PackageGenerator.Generate(package, namespacePrefix: null,
            naming: NamingComponentBuilder.Build(package));
        Assert.Single(domain.Files, f => f.RelativePath == "Sql/SyntheticRemergeInputSqlRow.cs");
        Assert.DoesNotContain(domain.Files, f => f.RelativePath == "Sql/DFT_ConditionalSplitRemergeDemoSqlRow.cs");

        var ssis = PackageGenerator.Generate(package, namespacePrefix: null);
        Assert.Single(ssis.Files, f => f.RelativePath == "Sql/DFT_ConditionalSplitRemergeDemoSqlRow.cs");
        Assert.DoesNotContain(ssis.Files, f => f.RelativePath == "Sql/SyntheticRemergeInputSqlRow.cs");
    }

    [Fact]
    public void DomainNaming_RowTypes_SyntheticLookupThenAggregate_NamesTheSourceFromItsSqlCommandTable()
    {
        // SqlCommand "SELECT Country, CustomerID FROM dbo.SyntheticLookupThenAggregateSource" -> SyntheticLookupThenAggregateSourceSqlRow.
        // The reference table's own SqlCommand is never a row type here (it is a Lookup cache, not a source flow).
        var package = LoadSyntheticFixture("SyntheticLookupThenAggregate.dtsx");

        var domain = PackageGenerator.Generate(package, namespacePrefix: null,
            naming: NamingComponentBuilder.Build(package));
        Assert.Single(domain.Files, f => f.RelativePath == "Sql/SyntheticLookupThenAggregateSourceSqlRow.cs");

        var ssis = PackageGenerator.Generate(package, namespacePrefix: null);
        Assert.DoesNotContain(ssis.Files, f => f.RelativePath == "Sql/SyntheticLookupThenAggregateSourceSqlRow.cs");
    }

    [Theory]
    [InlineData("SELECT ID, Amount FROM dbo.SyntheticRemergeInput", "SyntheticRemergeInput")]
    [InlineData("select * from [dbo].[Customer Export Log] where ID > 5", "Customer Export Log")]
    [InlineData("SELECT a FROM db.dbo.Orders;", "Orders")]
    [InlineData("SELECT a FROM Orders", "Orders")]
    public void DomainNaming_SqlCommandSingleTable_ReturnsTheOneFromTable(string sql, string expected) =>
        Assert.Equal(expected, NamingService.SqlCommandSingleTable(sql));

    [Theory]
    [InlineData("SELECT a FROM x JOIN y ON x.id = y.id")]            // a join reads more than one table
    [InlineData("SELECT (SELECT 1) FROM x")]                          // a subquery / function call
    [InlineData("SELECT a FROM x UNION SELECT b FROM y")]            // two FROM keywords
    [InlineData("SELECT 1")]                                          // no FROM at all
    [InlineData("")]
    [InlineData(null)]
    public void DomainNaming_SqlCommandSingleTable_ReturnsNullWhenTheStatementDoesNotReadExactlyOneTable(string? sql) =>
        Assert.Null(NamingService.SqlCommandSingleTable(sql));
}
