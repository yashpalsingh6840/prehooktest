using System.Globalization;
using System.Text.RegularExpressions;
using Ssis.Extract.Dtsx;
using Svk.Core;

namespace SvkCore.Tests;

/// <summary>
/// Phase 7.5 of the independent-review fix plan: svk sample data must exercise the flow around
/// a source (parseable conversion input, every Conditional Split output, shared Merge Join keys)
/// and the workbook it writes must be byte-stable. Real extractor fixtures, no mocks.
/// </summary>
public class SampleDataBiasTests
{
    private static string Fixture(string name)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "Tools", "SsisExtractor")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var path = Path.Combine(dir!, "Tools", "SsisExtractor", "tests", "Ssis.Extract.Tests", "Fixtures", name);
        Assert.True(File.Exists(path), $"fixture missing: {path}");
        return path;
    }

    private static (PackagePlan Plan, string OutDir, List<string> Report) Generate(string fixture, int rows = 20)
    {
        var package = DtsxPackageReader.Read(Fixture(fixture), noRedact: false);
        var plan = SampleDataPlanner.Plan(package);
        var outDir = Path.Combine(Path.GetTempPath(), "svk-tests", Path.GetRandomFileName());
        var report = SampleDataWriter.Write(plan, outDir, rows, seed: 20260903);
        return (plan, outDir, report);
    }

    [Theory]
    [InlineData("i2")] [InlineData("i4")] [InlineData("i8")] [InlineData("r8")] [InlineData("numeric")]
    [InlineData("bool")] [InlineData("dbdate")] [InlineData("dbtimestamp")]
    public void ParseableValue_ParsesToItsOwnTarget(string target)
    {
        var rng = new Random(7);
        for (var i = 0; i < 30; i++)
            Assert.False(SampleDataBias.ParseAs(SampleDataBias.ParseableValue(target, rng), target).IsNull, $"{target} value {i} did not parse");
    }

    [Fact]
    public void TheUnparseableText_DoesNotParse_AndIsEveryTenthRow()
    {
        Assert.True(SampleDataBias.ParseAs(SampleDataBias.UnparseableText, "i4").IsNull);
        Assert.Equal(2, Enumerable.Range(0, 20).Count(SampleDataBias.IsUnparseableRow));
    }

    [Fact]
    public void ConditionalSplitCases_AreAllReached_AndTheReportSaysSo()
    {
        var (plan, _, report) = Generate("SyntheticConditionalSplit.dtsx");

        var probe = Assert.Single(plan.Splits);
        Assert.True(probe.Evaluable);
        Assert.DoesNotContain(report, line => line.StartsWith("WARNING", StringComparison.Ordinal));
        var summary = Assert.Single(report, line => line.StartsWith("split '", StringComparison.Ordinal));
        var counts = Regex.Matches(summary, @"(\w+)=(\d+)").ToDictionary(m => m.Groups[1].Value, m => int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
        Assert.All(counts.Values, count => Assert.True(count > 0));
        Assert.Equal(20, counts.Values.Sum());
    }

    [Fact]
    public void ADataConversion_GetsParseableText_WithADeliberateUnparseableShare()
    {
        var (plan, _, report) = Generate("SyntheticDataConversion.dtsx");

        var source = Assert.Single(plan.Sources);
        Assert.Equal("i4", source.Hints!.ParseAs["CustomerIdText"]);
        Assert.Contains(report, line => line.Contains("'CustomerIdText' is converted to i4; 18 of 20 sample rows parse, 2 deliberately do not", StringComparison.Ordinal));
    }

    [Fact]
    public void AMergeJoin_SharesKeysBetweenItsSides_AndLeavesSomeUnmatchedOnEach()
    {
        var (plan, _, _) = Generate("SyntheticMergeJoin.dtsx");

        var join = Assert.Single(plan.Joins);
        var pool = new JoinKeyPool(5, 2, r => r.Next(1, 1_000_000), new Random(3));
        var left = Enumerable.Range(0, 30).Select(i => pool.LeftKey(i)).ToHashSet();
        var right = Enumerable.Range(0, 30).Select(i => pool.RightKey(i)).ToHashSet();
        Assert.NotEmpty(left.Intersect(right));
        Assert.NotEmpty(left.Except(right));
        Assert.NotEmpty(right.Except(left));
        Assert.NotEqual(join.LeftSource, join.RightSource);
    }

    [Fact]
    public void ASqlSourceSample_IsNamedAfterTheQueriedTable()
    {
        var (plan, outDir, _) = Generate("SyntheticConditionalSplit.dtsx");

        var source = Assert.Single(plan.Sources);
        var tableStem = Naming.SafeFileName(Naming.NormalizeTableName(source.TargetTableOrFile ?? source.ComponentName).Replace("[", "").Replace("]", ""));
        Assert.True(File.Exists(Path.Combine(outDir, tableStem + ".sql")), $"expected {tableStem}.sql in {string.Join(", ", Directory.GetFiles(outDir).Select(Path.GetFileName))}");
    }

    [Fact]
    public void TheWorkbook_IsByteIdentical_AcrossRuns()
    {
        var columns = new List<ColumnSchema> { new("Id", "i4", null, null, null), new("Name", "wstr", 20, null, null) };
        var rows = new List<Dictionary<string, object?>> { new() { ["Id"] = 1, ["Name"] = "Alpha" }, new() { ["Id"] = 2, ["Name"] = "Beta" } };
        var dir = Path.Combine(Path.GetTempPath(), "svk-tests", Path.GetRandomFileName());
        Directory.CreateDirectory(dir);
        var first = Path.Combine(dir, "a.xlsx");
        var second = Path.Combine(dir, "b.xlsx");

        ExcelSampleWriter.Write(first, "Sheet1", true, columns, rows);
        Thread.Sleep(1500);
        ExcelSampleWriter.Write(second, "Sheet1", true, columns, rows);

        Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(second));
    }
}
