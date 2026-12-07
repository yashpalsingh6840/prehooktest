using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>Plan U6: Sort and Merge ordering as callable units. Production keeps Comparer&lt;TKey&gt;.Default;
/// these tests pin the unit's naming, the emitted comparison, and the generator's wiring of both units.</summary>
public class OrderUnitEmitterTests
{
    [Theory]
    [InlineData("SORT_Canada", "CanadaSortOrder")]
    [InlineData("Sort 2", "Sort2SortOrder")]
    public void SortUnitClassName_StripsTheRolePrefix_AndAppendsTheRoleSuffix(string componentName, string expected) =>
        Assert.Equal(expected, OrderUnitEmitter.SortUnitClassName(componentName));

    [Fact]
    public void MergeUnitClassName_StripsTheRolePrefix_AndAppendsMergeOrder() =>
        Assert.Equal("SortedUnionMergeOrder", OrderUnitEmitter.MergeUnitClassName("MRG_SortedUnion"));

    [Fact]
    public void Emit_ForAStringKey_TakesNullableParameters_AndComparesWithTheDefaultComparer()
    {
        var file = OrderUnitEmitter.Emit("Pkg.Mapping", "CanadaSortOrder", "string", "SORT_Canada", "Sort");

        Assert.Equal("Mapping/CanadaSortOrder.cs", file.RelativePath);
        Assert.Contains("internal static class CanadaSortOrder", file.Content);
        Assert.Contains("internal static int Compare(string? a, string? b) => Comparer<string?>.Default.Compare(a, b);", file.Content);
        Assert.Contains("ascending by one key", file.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void Emit_ForAValueTypeKey_KeepsTheExactKeyType()
    {
        var file = OrderUnitEmitter.Emit("Pkg.Mapping", "IdSortOrder", "int", "SORT_Id", "Sort");

        Assert.Contains("internal static int Compare(int a, int b) => Comparer<int>.Default.Compare(a, b);", file.Content);
        Assert.DoesNotContain("int?", file.Content);
    }

    [Fact]
    public void EmitTest_ForAStringKey_IncludesTheNullFirstFact()
    {
        var test = OrderUnitEmitter.EmitTest("Pkg.Tests", "Pkg", "CanadaSortOrder", "string", "SORT_Canada", "Sort");

        Assert.NotNull(test);
        Assert.Equal("CanadaSortOrderTests.cs", test!.RelativePath);
        Assert.Contains("Compare_PutsNullFirst", test.Content);
        Assert.Contains("CanadaSortOrder.Compare(null, \"alpha\") < 0", test.Content);
    }

    [Fact]
    public void EmitTest_ForAnIntKey_OrdersByValue_AndOmitsTheNullFact()
    {
        var test = OrderUnitEmitter.EmitTest("Pkg.Tests", "Pkg", "IdSortOrder", "int", "SORT_Id", "Sort");

        Assert.NotNull(test);
        Assert.Contains("Assert.True(IdSortOrder.Compare((int)1, (int)2) < 0);", test!.Content);
        Assert.DoesNotContain("Compare_PutsNullFirst", test.Content);
    }

    [Fact]
    public void EmitTest_ForAKeyTypeWithoutLiterals_ReturnsNull()
    {
        Assert.Null(OrderUnitEmitter.EmitTest("Pkg.Tests", "Pkg", "DateSortOrder", "DateTime", "SORT_Date", "Sort"));
    }

    [Fact]
    public void Generate_EmitsTheSortUnit_ForAStandaloneSort()
    {
        var package = LoadSyntheticFixture("SyntheticStandaloneSort.dtsx");

        var result = PackageGenerator.Generate(package, namespacePrefix: null);

        var unit = Assert.Single(result.Files, f => f.RelativePath.StartsWith("Mapping/", StringComparison.Ordinal) && f.RelativePath.EndsWith("SortOrder.cs", StringComparison.Ordinal));
        Assert.Contains("internal static int Compare(int a, int b)", unit.Content);
        Assert.Single(result.SiblingFiles, f => f.RelativePath.EndsWith("SortOrderTests.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void Generate_EmitsTheMergeUnit_ForAMultiSourceMerge()
    {
        var package = LoadSyntheticFixture("SyntheticMergeInterleaveProbe.dtsx");

        var result = PackageGenerator.Generate(package, namespacePrefix: null);

        var unit = Assert.Single(result.Files, f => f.RelativePath.StartsWith("Mapping/", StringComparison.Ordinal) && f.RelativePath.EndsWith("MergeOrder.cs", StringComparison.Ordinal));
        Assert.Contains("internal static class", unit.Content);
        Assert.Single(result.SiblingFiles, f => f.RelativePath.EndsWith("MergeOrderTests.cs", StringComparison.Ordinal));
    }

    private static PackageSpec LoadSyntheticFixture(string dtsxFileName)
    {
        var fixturesDir = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures"));
        return DtsxPackageReader.Read(Path.Combine(fixturesDir, dtsxFileName), noRedact: false);
    }

    private static string ThisFilePath([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}
