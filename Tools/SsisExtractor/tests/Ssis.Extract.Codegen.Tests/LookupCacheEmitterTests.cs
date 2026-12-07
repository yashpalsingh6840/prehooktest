using System.Runtime.CompilerServices;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;
using Ssis.Extract.Model.Pipeline;

namespace Ssis.Extract.Codegen.Tests;

public class LookupCacheEmitterTests
{
    private static string ThisFilePath([CallerFilePath] string path = "") => path;

    private static PackageSpec LoadSyntheticFixture(string dtsxFileName)
    {
        var fixturesDir = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures"));
        return DtsxPackageReader.Read(Path.Combine(fixturesDir, dtsxFileName), noRedact: false);
    }

    [Fact]
    public void Emit_ProducesAReferenceRowAndAGenericLoadAsync_FromTheRealLookupPayload()
    {
        var package = LoadSyntheticFixture("SyntheticLookupSplit.dtsx");
        var lookup = TestFixtures.FindComponent(package, "Microsoft.Lookup", "Lookup");

        var result = LookupCacheEmitter.Emit("Generated.Mapping", "LookupCache", lookup);

        Assert.Empty(result.Gaps);
        var file = Assert.Single(result.Files);
        Assert.Equal("Mapping/LookupCache.cs", file.RelativePath);

        Assert.Contains("public sealed class ReferenceRow", file.Content);
        Assert.Contains("public int CustomerID { get; set; }", file.Content);
        Assert.Contains("public string CustomerName { get; set; } = \"\";", file.Content);
        Assert.Contains("public string Region { get; set; } = \"\";", file.Content);

        // Read by position (0, 1, 2), not by name -- LookupPayload carries no independent
        // column ordinal beyond the SqlCommand's own SELECT list order.
        Assert.Contains("CustomerID = reader.GetFieldValue<int>(0 + offset),", file.Content);
        Assert.Contains("CustomerName = reader.GetFieldValue<string>(1 + offset),", file.Content);
        Assert.Contains("Region = reader.GetFieldValue<string>(2 + offset),", file.Content);

        Assert.Contains("public static async Task<Dictionary<TKey, ReferenceRow>> LoadAsync<TKey>(", file.Content);
        Assert.Contains("public const string Query = \"SELECT CustomerID, CustomerName, Region FROM dbo.SyntheticCustomer\";", file.Content);

        CodeAssertions.AssertNoSyntaxErrors(file.Content);
    }

    [Fact]
    public void Emit_EndsInASingleTrailingNewline_NoCarriageReturnsAnywhere()
    {
        var package = LoadSyntheticFixture("SyntheticLookupSplit.dtsx");
        var lookup = TestFixtures.FindComponent(package, "Microsoft.Lookup", "Lookup");

        var file = Assert.Single(LookupCacheEmitter.Emit("Generated.Mapping", "LookupCache", lookup).Files);

        Assert.DoesNotContain('\r', file.Content);
        Assert.EndsWith("\n", file.Content);
        Assert.False(file.Content.EndsWith("\n\n", StringComparison.Ordinal));
    }

    [Fact]
    public void Emit_ReportsAGap_WhenCacheTypeIsNotFull()
    {
        var partialCacheLookup = new PipelineComponentSpec
        {
            RefId = "Package\\DFT_Test\\Lookup",
            Name = "Lookup",
            ComponentClassId = "Microsoft.Lookup",
            Lookup = new LookupPayload
            {
                ConnectionName = "CM_Sql",
                SqlCommand = "SELECT CustomerID FROM dbo.SyntheticCustomer",
                CacheTypeRaw = 1,
                ReferenceColumns = [new LookupReferenceColumnSpec { Name = "CustomerID", DataType = "DT_I4" }],
            },
        };

        // P2.5: CacheType 1 needs the Batched strategy, which needs a batch-supported key -- with no
        // resolved key it is still a gap (never a silent full-cache fallback with the wrong semantics).
        var result = LookupCacheEmitter.Emit("Generated.Mapping", "LookupCache", partialCacheLookup);

        Assert.Empty(result.Files);
        var gap = Assert.Single(result.Gaps);
        Assert.Contains("needs the Batched strategy", gap.Reason);
    }

    [Fact]
    public void Emit_EmitsBatchedQueryAndFetch_ForACacheTypeOneLookupWithAnIntKey()
    {
        var partialCacheLookup = new PipelineComponentSpec
        {
            RefId = "Package\\DFT_Test\\Lookup",
            Name = "LKP Partial",
            ComponentClassId = "Microsoft.Lookup",
            Lookup = new LookupPayload
            {
                ConnectionName = "CM_Sql",
                SqlCommand = "SELECT CustomerID, CustomerName FROM dbo.SyntheticCustomer",
                CacheTypeRaw = 1,
                ReferenceColumns =
                [
                    new LookupReferenceColumnSpec { Name = "CustomerID", DataType = "DT_I4" },
                    new LookupReferenceColumnSpec { Name = "CustomerName", DataType = "DT_WSTR", Length = 50 },
                ],
            },
        };

        var result = LookupCacheEmitter.Emit("Generated.Mapping", "LookupCache", partialCacheLookup,
            referenceKeyColumn: "CustomerID", keyClrType: "int", copiedColumns: ["CustomerName"]);

        Assert.Empty(result.Gaps);
        var file = Assert.Single(result.Files).Content;
        // The key is kept even though only CustomerName is copied; the key's own position is still 0.
        Assert.Contains("public int CustomerID { get; set; }", file);
        Assert.Contains("public string CustomerName { get; set; } = \"\";", file);
        Assert.Contains("CustomerID = reader.GetFieldValue<int>(0 + offset),", file);
        // CacheType 1: the batch is matched on the INCOMING key (E.3), so column 0 is __incoming_key.
        Assert.Contains("SELECT k.k AS __incoming_key, r.* FROM OPENJSON(@keys) WITH (k ", file);
        Assert.Contains("public static async Task<IReadOnlyList<(int Key, ReferenceRow Value)>> FetchAsync(", file);
        Assert.Contains("result.Add((reader.GetFieldValue<int>(0), row));", file);
        Assert.Contains("public const long EstimatedBytesPerRow = ", file);
        Assert.Contains("(partial cache)", file);
        CodeAssertions.AssertNoSyntaxErrors(file);
    }

    [Fact]
    public void Emit_KeepsOnlyTheKeyAndCopiedColumns_AndEmitsKeySetWhenNothingIsCopied()
    {
        var package = LoadSyntheticFixture("SyntheticLookupSplit.dtsx");
        var lookup = TestFixtures.FindComponent(package, "Microsoft.Lookup", "Lookup");

        var keyOnly = LookupCacheEmitter.Emit("Generated.Mapping", "LookupCache", lookup,
            referenceKeyColumn: "CustomerID", keyClrType: "int", copiedColumns: []);

        Assert.Empty(keyOnly.Gaps);
        var file = Assert.Single(keyOnly.Files).Content;
        Assert.Contains("public int CustomerID { get; set; }", file);
        Assert.DoesNotContain("public string", file); // no copied string columns survive a key-only cache
        Assert.Contains("public static async Task<HashSet<int>> LoadKeysAsync(", file);
        CodeAssertions.AssertNoSyntaxErrors(file);
    }

    [Fact]
    public void Emit_DocCommentIsTheCurrentOneLineSummary()
    {
        var package = LoadSyntheticFixture("SyntheticLookupSplit.dtsx");
        var lookup = TestFixtures.FindComponent(package, "Microsoft.Lookup", "Lookup");

        var file = Assert.Single(LookupCacheEmitter.Emit("Generated.Mapping", "LookupCache", lookup).Files).Content;

        Assert.Contains("/// <summary>Reference data for the 'Lookup' Lookup (full cache). Holds only the join key and the copied columns.</summary>", file);
        Assert.DoesNotContain("NOT", file.Split("public static class")[0]);
    }
}
