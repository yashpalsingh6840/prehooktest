using System.Runtime.CompilerServices;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;
using Xunit;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>P2.2b (D10b): rerun-safety classification. ResetTables is tested directly against the
/// plan's own table; PackagePlanner is tested against the real PoC package and the synthetic
/// fixtures the plan names (LoadEmployees truncates first, SyntheticOleDbSourceTransform never does).</summary>
public class RerunSafetyTests
{
    [Theory]
    [InlineData("TRUNCATE TABLE dbo.A;", new[] { "dbo.a" })]
    [InlineData("TRUNCATE TABLE [dbo].[A]; TRUNCATE TABLE B", new[] { "dbo.a", "dbo.b" })]
    [InlineData("DELETE FROM dbo.A", new[] { "dbo.a" })]
    [InlineData("DELETE dbo.A", new[] { "dbo.a" })]
    [InlineData("DELETE FROM dbo.A WHERE X=1", new string[0])]
    [InlineData("UPDATE dbo.A SET x=1", new string[0])]
    [InlineData("TRUNCATE TABLE dbo.A\nGO\nINSERT INTO dbo.A VALUES (1)", new[] { "dbo.a" })]
    [InlineData("truncate table a", new[] { "dbo.a" })]
    [InlineData("BEGIN TRANSACTION [Tran1];\nBEGIN TRY\n    TRUNCATE TABLE dbo.A;\n    COMMIT TRANSACTION [Tran1];\nEND TRY\nBEGIN CATCH\n    ROLLBACK TRANSACTION [Tran1];\nEND CATCH", new[] { "dbo.a" })]
    [InlineData("DELETE FROM dbo.A\nWHERE X=1", new string[0])]
    public void ResetTables_FindsOnlyWholeTableResets(string sql, string[] expected)
    {
        var actual = RerunSafety.ResetTables(sql).OrderBy(t => t, StringComparer.Ordinal).ToArray();
        Assert.Equal(expected.OrderBy(t => t, StringComparer.Ordinal), actual);
    }

    [Fact]
    public void LoadEmployees_TruncatesFirst_SoEveryDestinationIsSafe_AndTheModeStaysPerTask()
    {
        var plan = PackagePlanner.Plan(LoadPoc("LoadEmployees.dtsx"));

        Assert.NotEmpty(plan.RerunSafety);
        Assert.All(plan.RerunSafety, r => Assert.Equal(RerunVerdict.Safe, r.Verdict));
        Assert.Equal(PackageTransactionMode.PerTask, plan.TransactionMode);
        Assert.DoesNotContain(plan.Gaps, g => g.Location.EndsWith(".RerunSafety", StringComparison.Ordinal));
    }

    [Fact]
    public void SyntheticOleDbSourceTransform_NeverTruncates_SoItIsUnsafe_DemotesToWholePackage_AndAddsTheAdvisory()
    {
        var plan = PackagePlanner.Plan(LoadSyntheticFixture("SyntheticOleDbSourceTransform.dtsx"));

        Assert.Contains(plan.RerunSafety, r => r.Verdict == RerunVerdict.Unsafe && r.Reason == "appends without truncating");
        Assert.Equal(PackageTransactionMode.WholePackage, plan.TransactionMode);

        var advisory = Assert.Single(plan.Gaps, g => g.Location.EndsWith(".RerunSafety", StringComparison.Ordinal));
        Assert.False(advisory.IsBlocking);
        Assert.Contains("Set Package:TransactionMode=PerTask", advisory.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void SyntheticLookupNoMatchIsLive_LookupReadsAReferenceTableNotItsOwnTarget_SoItIsUnsafe()
    {
        // D10 accepts an insert-if-new Lookup only when its SQL names the destination table itself.
        // This fixture's Lookup reads SyntheticLookupNoMatchIsLiveReference while it inserts into
        // SyntheticLookupNoMatchIsLiveTarget, so a rerun re-inserts Bob and Dave: genuinely unsafe.
        // (The plan's expectation of Safe for this fixture contradicts its own rule; the rule is kept.)
        var plan = PackagePlanner.Plan(LoadSyntheticFixture("SyntheticLookupNoMatchIsLive.dtsx"));

        var destination = Assert.Single(plan.RerunSafety);
        Assert.Equal(RerunVerdict.Unsafe, destination.Verdict);
        Assert.Equal("appends without truncating", destination.Reason);
        Assert.Equal(PackageTransactionMode.WholePackage, plan.TransactionMode);
    }

    [Fact]
    public void SyntheticScd_ComparesAgainstTheDimension_SoItIsSafe()
    {
        var plan = PackagePlanner.Plan(LoadSyntheticFixture("SyntheticScd.dtsx"));

        Assert.NotEmpty(plan.RerunSafety);
        Assert.All(plan.RerunSafety, r => Assert.Equal(RerunVerdict.Safe, r.Verdict));
    }

    [Fact]
    public void SyntheticFlatFileDestination_OverwritesItsFiles_SoThoseAreSafe_AndItsOleDbFlowIsUnsafe()
    {
        // The fixture's two Flat File Destinations both have Overwrite=true; its third flow (DFT_Log)
        // is an ordinary OLE DB destination with no truncate, so it is the one unsafe row.
        var plan = PackagePlanner.Plan(LoadSyntheticFixture("SyntheticFlatFileDestination.dtsx"));

        var flatFile = plan.RerunSafety.Where(r => r.Reason == "flat file with overwrite on").ToList();
        Assert.Equal(2, flatFile.Count);
        Assert.All(flatFile, r => Assert.Equal(RerunVerdict.Safe, r.Verdict));
        Assert.Contains(plan.RerunSafety, r => r.Verdict == RerunVerdict.Unsafe);
    }

    private static PackageSpec LoadPoc(string dtsxFileName) => TestFixtures.LoadPackage(dtsxFileName);

    private static PackageSpec LoadSyntheticFixture(string dtsxFileName)
    {
        var fixturesDir = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures"));
        return DtsxPackageReader.Read(Path.Combine(fixturesDir, dtsxFileName), noRedact: false);
    }

    private static string ThisFilePath([CallerFilePath] string path = "") => path;
}
