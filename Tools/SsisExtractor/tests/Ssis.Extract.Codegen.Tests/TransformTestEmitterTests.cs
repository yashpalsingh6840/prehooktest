using System.Runtime.CompilerServices;

using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;
using Ssis.Extract.Model.Pipeline;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>
/// Direct unit tests for <see cref="TransformTestEmitter"/>'s Data Conversion support (added
/// alongside the plain Derived-Column pilot) -- reach into a REAL fixture's already-parsed
/// pipeline/components rather than hand-building a <see cref="PipelineComponentSpec"/> graph, the
/// same discipline <c>TestFixtures</c>' own doc comment states: a hand-rolled spec might not
/// match what the extractor actually produces. <see cref="PackageGeneratorTests"/> already covers
/// the plain string-Derived-Column path end to end (through the whole generator); these tests
/// exercise this emitter directly so the Data-Conversion-specific branches don't need a full
/// package-generation round trip each.
/// </summary>
public class TransformTestEmitterTests
{
    private static string ThisFilePath([CallerFilePath] string path = "") => path;

    // tests/Ssis.Extract.Codegen.Tests -> tests/Ssis.Extract.Tests/Fixtures.
    private static PackageSpec LoadSyntheticFixture(string dtsxFileName)
    {
        var fixturesDir = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures"));
        return DtsxPackageReader.Read(Path.Combine(fixturesDir, dtsxFileName), noRedact: false);
    }

    private static PipelineComponentSpec Component(PipelineSpec pipeline, string name) =>
        pipeline.Components.Single(c => c.Name == name);

    [Fact]
    public void Emit_AssertsAllThreeColumns_ForADataConversionOnlyFlow_WithNoDerivedColumn()
    {
        // SyntheticDataConversion.dtsx: OLE DB Source -> Data Conversion (DCONV_Types:
        // CustomerIdText -> CustomerId_i4 DT_I4, SignupDateText -> SignupDate_dt DT_DBDATE) ->
        // OLE DB Destination, plus a plain passthrough "ID". No Derived Column anywhere -- this
        // is the "convertedByName only, computedByName empty" path.
        var package = LoadSyntheticFixture("SyntheticDataConversion.dtsx");
        var pipeline = TestFixtures.FindPipeline(package, "DFT_DataConversionDemo");
        var dataConversion = Component(pipeline, "DCONV_Types");
        var destination = Component(pipeline, "OLE DB Destination");

        var result = TransformTestEmitter.Emit(new TransformTestRequest(
            TestNamespace: "Test.Tests",
            TransformClassName: "TargetTransform",
            MappingNamespace: "Test.Mapping",
            RowTypeNamespace: "Test.Sql",
            RowTypeName: "TargetSqlRow",
            EntityNamespace: "Test.Model",
            EntityName: "Target",
            Pipeline: pipeline,
            DerivedColumns: null,
            DataConversions: [dataConversion],
            DestinationComponent: destination));

        Assert.Empty(result.Gaps);
        var file = Assert.Single(result.Files);
        Assert.Equal("TargetTransformTests.cs", file.RelativePath);

        // The plain passthrough column -- distinct per column name since Phase 6.1 (independent-
        // review fix plan): computed via the same RepresentativeLiteral this emitter itself calls,
        // rather than a hardcoded value that would silently drift the moment the seed algorithm
        // changes.
        Assert.Contains($"ID = {TransformTestEmitter.RepresentativeLiteral("int", "ID")},", file.Content);
        // Both converted columns' raw source properties, with a canonical, cleanly-parseable value.
        Assert.Contains("CustomerIdText = \"123\",", file.Content);
        Assert.Contains("SignupDateText = \"2020-06-15\",", file.Content);
        // Computed by literally invoking int.Parse/DateOnly.Parse on that same raw value, not
        // hand-encoded -- see RepresentativeDataConversion's own doc comment.
        Assert.Contains("// CustomerId_i4 <- Data Conversion (CustomerIdText -> i4)", file.Content);
        Assert.Contains("Assert.Equal((int?)123, result.CustomerId_i4);", file.Content);
        // The comment quotes the RAW extracted TargetDataType verbatim ("dbDate", not "dbdate") --
        // only the switch inside RepresentativeDataConversion/WrapDataConversion lowercases it.
        Assert.Contains("// SignupDate_dt <- Data Conversion (SignupDateText -> dbDate)", file.Content);
        Assert.Contains("Assert.Equal((DateOnly?)new DateOnly(2020, 6, 15), result.SignupDate_dt);", file.Content);

        CodeAssertions.AssertNoSyntaxErrors(file.Content);
    }

    [Fact]
    public void Emit_AssertsTheRemainingFourSupportedTargetTypes()
    {
        // SyntheticDataConversionTypes.dtsx (R8/BOOL/WSTR) + SyntheticDataConversionTypes2.dtsx
        // (I2/I8/DBTIMESTAMP) between them exercise every Data Conversion target type
        // TransformEmitter.WrapDataConversion itself supports -- run both through the same
        // emitter call to prove each representative/expected pairing, not just the two types
        // the first test above already covers (I4/DBDATE).
        AssertTypesFixture("SyntheticDataConversionTypes.dtsx", "DFT_Coerce", "DCONV_Types",
        [
            ("// ValR8 <- Data Conversion (R8Text -> r8)", "Assert.Equal((double?)7.5, result.ValR8);"),
            ("// ValBool <- Data Conversion (BoolText -> bool)", "Assert.Equal((bool?)true, result.ValBool);"),
            // WSTR's own representative ("Sample", 6 chars) fits under this fixture's declared
            // width (10) with no truncation -- proven not to guess a truncated value it doesn't
            // need, the truncating case itself is a one-line ternary covered by inspection.
            ("// ValWstr <- Data Conversion (WstrText -> wstr)", "Assert.Equal(\"Sample\", result.ValWstr);"),
        ]);

        AssertTypesFixture("SyntheticDataConversionTypes2.dtsx", "DFT_Coerce", "DCONV_Types2",
        [
            ("// Val_i2 <- Data Conversion (I2Text -> i2)", "Assert.Equal((short?)7, result.Val_i2);"),
            ("// Val_i8 <- Data Conversion (I8Text -> i8)", "Assert.Equal((long?)123456789012L, result.Val_i8);"),
            ("// Val_dt <- Data Conversion (TimestampText -> dbTimeStamp)",
             "Assert.Equal((DateTime?)new DateTime(2020, 6, 15, 12, 0, 0), result.Val_dt);"),
        ]);
    }

    private static void AssertTypesFixture(string dtsxFileName, string dftName, string dataConversionName,
        (string CommentPrefix, string Assertion)[] expected)
    {
        var package = LoadSyntheticFixture(dtsxFileName);
        var pipeline = TestFixtures.FindPipeline(package, dftName);
        var dataConversion = Component(pipeline, dataConversionName);
        var destination = Component(pipeline, "OLE DB Destination");

        var result = TransformTestEmitter.Emit(new TransformTestRequest(
            TestNamespace: "Test.Tests",
            TransformClassName: "TargetTransform",
            MappingNamespace: "Test.Mapping",
            RowTypeNamespace: "Test.Sql",
            RowTypeName: "TargetSqlRow",
            EntityNamespace: "Test.Model",
            EntityName: "Target",
            Pipeline: pipeline,
            DerivedColumns: null,
            DataConversions: [dataConversion],
            DestinationComponent: destination));

        Assert.Empty(result.Gaps);
        var file = Assert.Single(result.Files);
        foreach (var (commentPrefix, assertion) in expected)
        {
            Assert.Contains(commentPrefix, file.Content);
            Assert.Contains(assertion, file.Content);
        }
        CodeAssertions.AssertNoSyntaxErrors(file.Content);
    }

    [Fact]
    public void Emit_ReportsAGap_ForADerivedColumnExpression_ThatCrossReferencesADataConversionColumn()
    {
        // SyntheticDataConversionSplit.dtsx: DCONV_Types converts CustomerIdText/SignupDateText
        // into CustomerId_i4/SignupDate_dt; DER_ValidTenure's own TenureDays then computes
        // ISNULL(SignupDate_dt) ? -1 : DATEDIFF("dd", SignupDate_dt, GETDATE()) -- a Derived
        // Column expression referencing a Data-Conversion-PRODUCED column, not a raw row
        // property. This is the exact shape this emitter's own doc comment says it refuses to
        // guess at (that reference has no row property of its own to assign a representative
        // literal to) rather than silently emitting a broken row initializer.
        var package = LoadSyntheticFixture("SyntheticDataConversionSplit.dtsx");
        var pipeline = TestFixtures.FindPipeline(package, "DFT_DataConversionSplitDemo");
        var dataConversion = Component(pipeline, "DCONV_Types");
        var derivedColumn = Component(pipeline, "DER_ValidTenure");
        var destination = Component(pipeline, "OLE DB Destination");

        var result = TransformTestEmitter.Emit(new TransformTestRequest(
            TestNamespace: "Test.Tests",
            TransformClassName: "TargetTransform",
            MappingNamespace: "Test.Mapping",
            RowTypeNamespace: "Test.Sql",
            RowTypeName: "TargetSqlRow",
            EntityNamespace: "Test.Model",
            EntityName: "Target",
            Pipeline: pipeline,
            DerivedColumns: [derivedColumn],
            DataConversions: [dataConversion],
            DestinationComponent: destination));

        Assert.Contains(result.Gaps, g => g.Location == "Target.TenureDays"
            && g.Reason.Contains("cross-reference", StringComparison.Ordinal));

        var file = Assert.Single(result.Files);
        // The gapped column never appears in the generated assertions or the row initializer --
        // no compile-breaking reference to a nonexistent "SignupDate_dt" row property.
        Assert.DoesNotContain("TenureDays", file.Content);
        // But the columns this emitter CAN resolve for the same destination still get asserted:
        // the Data Conversion outputs directly, and the plain "ID" passthrough.
        Assert.Contains("Assert.Equal((int?)123, result.CustomerId_i4);", file.Content);
        Assert.Contains("Assert.Equal((DateOnly?)new DateOnly(2020, 6, 15), result.SignupDate_dt);", file.Content);
        Assert.Contains($"ID = {TransformTestEmitter.RepresentativeLiteral("int", "ID")},", file.Content);

        CodeAssertions.AssertNoSyntaxErrors(file.Content);
    }

    [Fact]
    public void Emit_RendersANonStringDerivedColumnOutput_ForANumericTernary()
    {
        // SyntheticTernary.dtsx: DER_Enrich.SignFlag <- Amount < 0 ? -1 : 1 -- a numeric (i4)
        // ternary with no outer (DT_WSTR/DT_STR,n) cast at all. Phase 6.7 (independent-review fix
        // plan) dropped the earlier "string-only" restriction on a computed column's own output
        // type; this is the direct proof the generic oracle-literal renderer actually handles a
        // non-string CLR type, not just string (SignFlag's own sibling column, Category, is a
        // string ternary and was already covered before this phase).
        var package = LoadSyntheticFixture("SyntheticTernary.dtsx");
        var pipeline = TestFixtures.FindPipeline(package, "DFT_Load");
        var derivedColumn = Component(pipeline, "DER_Enrich");
        var destination = Component(pipeline, "OLE DB Destination");

        var result = TransformTestEmitter.Emit(new TransformTestRequest(
            TestNamespace: "Test.Tests",
            TransformClassName: "TargetTransform",
            MappingNamespace: "Test.Mapping",
            RowTypeNamespace: "Test.Sql",
            RowTypeName: "TargetSqlRow",
            EntityNamespace: "Test.Model",
            EntityName: "Target",
            Pipeline: pipeline,
            DerivedColumns: [derivedColumn],
            DestinationComponent: destination));

        Assert.Empty(result.Gaps);
        var file = Assert.Single(result.Files);
        // Amount's own representative value (a StableSeed-derived positive decimal) is never
        // negative, so the ternary's "else" branch (1) is what the oracle genuinely computes --
        // not hand-picked to make the assertion look right.
        Assert.Contains("// SignFlag <- Amount < 0 ? -1 : 1", file.Content);
        Assert.Contains("Assert.Equal(1, result.SignFlag);", file.Content);

        CodeAssertions.AssertNoSyntaxErrors(file.Content);
    }

    [Fact]
    public void Emit_BuildsANullInputRow_ForAnIsNullGuardedSqlSourcedColumn()
    {
        // SyntheticDateDiff.dtsx: DER_Enrich.TenureDays <- ISNULL(SignupDate) ? -1 :
        // DATEDIFF("dd",SignupDate,GETDATE()) -- ISNULL guards a RAW SQL-sourced column directly
        // (not one produced by a Data Conversion, which is the already-gapped cross-reference
        // case covered above). NullableColumnNames mirrors exactly what PackageGenerator.
        // ResolveNullableColumnNames computes for a flow with this one DerivedColumn and no Data
        // Conversion -- the authoritative set this emitter requires before it will build a NULL
        // row at all (see TransformTestRequest.NullableColumnNames's own doc comment).
        var package = LoadSyntheticFixture("SyntheticDateDiff.dtsx");
        var pipeline = TestFixtures.FindPipeline(package, "DFT_Load");
        var derivedColumn = Component(pipeline, "DER_Enrich");
        var destination = Component(pipeline, "OLE DB Destination");
        var nullableColumnNames = NullabilityInference.InferNullableColumnNames([derivedColumn]);

        var result = TransformTestEmitter.Emit(new TransformTestRequest(
            TestNamespace: "Test.Tests",
            TransformClassName: "TargetTransform",
            MappingNamespace: "Test.Mapping",
            RowTypeNamespace: "Test.Sql",
            RowTypeName: "TargetSqlRow",
            EntityNamespace: "Test.Model",
            EntityName: "Target",
            Pipeline: pipeline,
            DerivedColumns: [derivedColumn],
            DestinationComponent: destination,
            NullableColumnNames: nullableColumnNames));

        Assert.Empty(result.Gaps);
        var file = Assert.Single(result.Files);
        Assert.Contains("Map_PropagatesNull_ThroughAnIsNullGuardedReference", file.Content);
        Assert.Contains("SignupDate = null,", file.Content);
        // The ISNULL branch's own fallback (-1), oracle-evaluated against the SAME null override,
        // not hand-encoded.
        Assert.Contains("Assert.Equal(-1, result.TenureDays); // TenureDays: ISNULL(SignupDate) branch", file.Content);

        CodeAssertions.AssertNoSyntaxErrors(file.Content);
    }

    [Fact]
    public void Emit_DoesNotBuildANullInputRow_WhenNullableColumnNamesIsNotSupplied()
    {
        // Same fixture as above, but WITHOUT threading NullableColumnNames through -- the
        // conservative default (null -> treated as empty) this emitter falls back to for any
        // caller that hasn't computed the authoritative set yet. Proves the NULL row is never
        // guessed into existence just because an ISNULL(...) happens to appear in the expression.
        var package = LoadSyntheticFixture("SyntheticDateDiff.dtsx");
        var pipeline = TestFixtures.FindPipeline(package, "DFT_Load");
        var derivedColumn = Component(pipeline, "DER_Enrich");
        var destination = Component(pipeline, "OLE DB Destination");

        var result = TransformTestEmitter.Emit(new TransformTestRequest(
            TestNamespace: "Test.Tests",
            TransformClassName: "TargetTransform",
            MappingNamespace: "Test.Mapping",
            RowTypeNamespace: "Test.Sql",
            RowTypeName: "TargetSqlRow",
            EntityNamespace: "Test.Model",
            EntityName: "Target",
            Pipeline: pipeline,
            DerivedColumns: [derivedColumn],
            DestinationComponent: destination));

        Assert.Empty(result.Gaps);
        var file = Assert.Single(result.Files);
        Assert.DoesNotContain("Map_PropagatesNull", file.Content);

        CodeAssertions.AssertNoSyntaxErrors(file.Content);
    }
}
