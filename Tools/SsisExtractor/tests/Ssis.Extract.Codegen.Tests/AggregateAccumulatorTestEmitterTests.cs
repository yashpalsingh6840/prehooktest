using Ssis.Extract.Codegen;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>
/// U4 (emitter-improvement plan): direct coverage for
/// <see cref="ComponentTestEmitter.EmitAggregateAccumulatorTest"/>. The checked-in SyntheticAggregate
/// fixture only uses Count (AggregationType 1), so the CountDistinct and Sum/Average/Min/Max facts
/// are proven here against hand-built function facts rather than a live fixture.
/// </summary>
public class AggregateAccumulatorTestEmitterTests
{
    private static ComponentTestEmitter.AggregateSourceTestFunction Fn(string output, string source, string clr, int raw, string outputClr) =>
        new(output, source, clr, raw, outputClr);

    [Fact]
    public void Emit_IncludesTheCountDistinctFact_OnlyWhenACountDistinctIsPresent()
    {
        var functions = new[]
        {
            Fn("CustomerCount", "CustomerID", "int", 1, "long"),
            Fn("DistinctCustomers", "CustomerID", "int", 3, "long"),
        };
        var file = ComponentTestEmitter.EmitAggregateAccumulatorTest("Pkg.Tests", "Pkg", "Pkg.Sql", "AggSourceRow",
            "RegionAggregateRow", "AGG_Region", "Region", "string", functions);

        Assert.NotNull(file);
        Assert.Equal("RegionAccumulatorTests.cs", file!.RelativePath);
        Assert.Contains("public void CountDistinct_CountsADuplicateOnce()", file.Content);
        Assert.Contains("Assert.Equal(1, row.DistinctCustomers);", file.Content);
        Assert.Contains("Assert.Equal(2, row.CustomerCount);", file.Content);
    }

    [Fact]
    public void Emit_OmitsTheCountDistinctFact_WhenNoCountDistinctIsPresent()
    {
        var functions = new[] { Fn("CustomerCount", "CustomerID", "int", 1, "long") };
        var file = ComponentTestEmitter.EmitAggregateAccumulatorTest("Pkg.Tests", "Pkg", "Pkg.Sql", "AggSourceRow",
            "RegionAggregateRow", "AGG_Region", "Region", "string", functions);

        Assert.NotNull(file);
        Assert.DoesNotContain("CountDistinct_CountsADuplicateOnce", file!.Content);
    }

    [Fact]
    public void Emit_AssertsSumAndMinAgainstTheSinglePopulatedValue_AndNullForTheEmptyResult()
    {
        var functions = new[]
        {
            Fn("TotalAmount", "Amount", "int", 4, "int?"),
            Fn("SmallestAmount", "Amount", "int", 6, "int?"),
        };
        var file = ComponentTestEmitter.EmitAggregateAccumulatorTest("Pkg.Tests", "Pkg", "Pkg.Sql", "AggSourceRow",
            "RegionAggregateRow", "AGG_Region", "Region", "string", functions);

        Assert.NotNull(file);
        // Two rows, one populated (7) and one all-NULL: Sum and Min are both the single populated value.
        Assert.Contains("Assert.Equal((int)(7), row.TotalAmount);", file!.Content);
        Assert.Contains("Assert.Equal((int)(7), row.SmallestAmount);", file.Content);
        // Empty accumulator: a non-count function is null.
        Assert.Contains("Assert.Null(row.TotalAmount);", file.Content);
        Assert.Contains("Assert.Null(row.SmallestAmount);", file.Content);
    }

    [Fact]
    public void Emit_ReturnsNull_WhenAFunctionsOutputClrTypeIsUnresolved()
    {
        var functions = new[] { Fn("CustomerCount", "CustomerID", "int", 1, null!) };
        var file = ComponentTestEmitter.EmitAggregateAccumulatorTest("Pkg.Tests", "Pkg", "Pkg.Sql", "AggSourceRow",
            "RegionAggregateRow", "AGG_Region", "Region", "string", functions);

        Assert.Null(file);
    }
}
