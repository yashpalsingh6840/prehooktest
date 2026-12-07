using System.Runtime.CompilerServices;
using Ssis.Extract.Dtsx;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>P2.6 Step C: a Merge Join over two SQL sources with a numeric key streams, with the ordering
/// pushed into each source query; anything the SQL cannot be wrapped for keeps the in-memory join.</summary>
public class MergeJoinStreamingTests
{
    private static string ThisFilePath([CallerFilePath] string path = "") => path;

    [Fact]
    public void Generate_StreamsTheJoin_ForAnIntKeyOverSqlSources()
    {
        var dir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures"));
        var package = DtsxPackageReader.Read(Path.Combine(dir, "SyntheticMergeJoin.dtsx"), noRedact: false);

        var result = PackageGenerator.Generate(package, namespacePrefix: null);

        var classFile = result.Files.Single(f => f.RelativePath == $"{package.ObjectName}.cs").Content;
        Assert.Contains("new StreamingMergeJoinRowSource<", classFile);
        Assert.DoesNotContain("new MergeJoinRowSource<", classFile);
        Assert.Contains("ORDER BY [ID]", classFile);
        Assert.Contains(result.Gaps, g => g.Location.EndsWith(".Performance", StringComparison.Ordinal)
            && g.Reason.Contains("streaming merge join", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Gaps, g => g.Reason.Contains("both inputs held in memory", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("SELECT ID, Name FROM dbo.T", "SELECT * FROM (SELECT ID, Name FROM dbo.T) AS s ORDER BY [ID]")]
    [InlineData("  select ID from dbo.T ; ", "SELECT * FROM (select ID from dbo.T) AS s ORDER BY [ID]")]
    public void TryWrapOrderBy_WrapsAPlainSelect(string sql, string expected) =>
        Assert.Equal(expected, PackageGenerator.TryWrapOrderBy(sql, "ID"));

    [Theory]
    [InlineData("WITH c AS (SELECT 1 AS ID) SELECT * FROM c")]
    [InlineData("SELECT ID FROM dbo.T ORDER BY ID")]
    [InlineData("SELECT ID FROM dbo.T -- trailing comment")]
    [InlineData("SELECT /* x */ ID FROM dbo.T")]
    [InlineData("SELECT ID INTO #t FROM dbo.T")]
    [InlineData("SELECT ID FROM dbo.T; SELECT 2")]
    [InlineData("SELECT ID FROM dbo.T FOR XML AUTO")]
    [InlineData("EXEC dbo.GetRows")]
    public void TryWrapOrderBy_RefusesAnythingNotCertainlyWrappable(string sql) =>
        Assert.Null(PackageGenerator.TryWrapOrderBy(sql, "ID"));
}
