namespace Ssis.Extract.Codegen.Tests;

/// <summary>
/// Direct, hand-constructed-<c>ProgramRequest</c> coverage for two plan-item-8.6 fixes in
/// <see cref="PackageClassEmitter"/>'s own RunAsync bootstrap -- both are pure emitter-text
/// concerns, independent of <c>PackagePlanner</c>, so a fixture built via the real SSIS object
/// model buys nothing here that hand-built <see cref="ProgramStep"/>s with explicit
/// <see cref="ProgramStep.Wave"/>/<see cref="ProgramStep.FlowGroup"/> values don't already give
/// more directly -- the same reasoning <c>ConditionalConstraintTests</c>'
/// <c>Generate_EmitsAReachedFlag_SoADualPositionHandlerNeverRunsTwice</c> already uses for the
/// identical kind of structural-only assertion.
/// </summary>
public class PackageClassEmitterTests
{
    private static ProgramFlowStep TrivialFlow(string stepName, int wave, int flowGroup) =>
        new(new ProgramFlowSpec(stepName, new CsvFlowSource($"FF_SRC_{stepName}", stepName), $"{stepName}CsvRow", stepName, $"{stepName}Transform", new SqlFlowSink($"OLEDST_{stepName}")))
        { Wave = wave, FlowGroup = flowGroup };

    [Fact]
    public void Emit_SkipsTheAmbientOpenClosePair_WhenTheVeryFirstWaveIsConcurrent()
    {
        // Two root steps sharing Wave 0 -- nothing runs before them, so the ambient transaction's
        // own open (BeginAsync + GetBindTokenAsync) would otherwise do nothing but get committed
        // again immediately, a real, measurable wasted round trip.
        var request = new ProgramRequest(
            PackageName: "P", RootNamespace: "P", DbContextTypeName: "PDbContext",
            PreLoadStatements: [], PreLoadFileActions: [],
            Steps:
            [
                TrivialFlow("DFT_A", wave: 0, flowGroup: 0),
                new ProgramSqlStep("SQL_B", "SQL_BStatement") { Wave = 0, FlowGroup = 1 },
            ]);

        var result = PackageClassEmitter.Emit(request, out _, out _, out _, out var firstWaveIsConcurrent);
        var file = Assert.Single(result.Files);

        Assert.True(firstWaveIsConcurrent);
        // The FIRST uow.BeginAsync call in the file is the one REOPENING the ambient transaction
        // after the concurrent wave, not one immediately preceding it -- so the "// Concurrent"
        // comment must appear before any "await uow.BeginAsync" text at all.
        var concurrentIndex = file.Content.IndexOf("// Concurrent", StringComparison.Ordinal);
        var beginIndex = file.Content.IndexOf("await uow.BeginAsync", StringComparison.Ordinal);
        Assert.True(concurrentIndex >= 0);
        Assert.True(beginIndex >= 0);
        Assert.True(concurrentIndex < beginIndex);
        // Still exactly one CommitAsync-then-reopen pair -- the one AFTER the wave, which every
        // concurrent wave (first or not) still needs so whatever follows (here, just the final
        // commit) has a transaction to run in.
        Assert.Equal(1, CountOccurrences(file.Content, "await uow.BeginAsync(IsolationLevel.ReadCommitted, ct);"));
        // No commit happens BEFORE the wave either -- there was never anything open to commit.
        Assert.DoesNotContain("await uow.CommitAsync(ct);\n            uowActive = false;", file.Content);
        CodeAssertions.AssertNoSyntaxErrors(file.Content);
    }

    [Fact]
    public void Emit_DoesNotSkipTheAmbientOpen_WhenSomethingSequentialRunsBeforeTheFirstConcurrentWave()
    {
        // The existing, unaffected shape: a singleton Wave 0 step runs first, so the ambient
        // transaction genuinely has work to do before any concurrent wave -- it must still open
        // up front, exactly as before 8.6.
        var request = new ProgramRequest(
            PackageName: "P", RootNamespace: "P", DbContextTypeName: "PDbContext",
            PreLoadStatements: [], PreLoadFileActions: [],
            Steps:
            [
                new ProgramSqlStep("SQL_A", "SQL_AStatement") { Wave = 0, FlowGroup = 0 },
                TrivialFlow("DFT_B", wave: 1, flowGroup: 1),
                new ProgramSqlStep("SQL_C", "SQL_CStatement") { Wave = 1, FlowGroup = 2 },
            ]);

        var result = PackageClassEmitter.Emit(request, out _, out _, out _, out var firstWaveIsConcurrent);
        var file = Assert.Single(result.Files);

        Assert.False(firstWaveIsConcurrent);
        var beginIndex = file.Content.IndexOf("await uow.BeginAsync", StringComparison.Ordinal);
        var concurrentIndex = file.Content.IndexOf("// Concurrent", StringComparison.Ordinal);
        Assert.True(beginIndex >= 0);
        Assert.True(concurrentIndex >= 0);
        Assert.True(beginIndex < concurrentIndex);
        // Two opens total here: the ambient one up front, plus the wave's own reopen afterward.
        Assert.Equal(2, CountOccurrences(file.Content, "await uow.BeginAsync(IsolationLevel.ReadCommitted, ct);"));
        CodeAssertions.AssertNoSyntaxErrors(file.Content);
    }

    [Fact]
    public void Emit_NamesOnlyTheNodesInTheCurrentSingletonRun_NotEveryNodeTheFlowGroupEverHad()
    {
        // A real, reachable shape (confirmed against RBC_Demo_ETL's own Package_Exports.dtsx,
        // see Tools/SsisExtractor/CLAUDE.md's 8.6 section): three independent root branches of
        // DIFFERING depth. SQL_A0 (flow group 0) and SQL_C0 (flow group 2) are each only one
        // node deep; DFT_B0/SQL_B1/SQL_B2 (flow group 1) is three deep. All three branches share
        // wave 0, so DFT_B0/SQL_C0's first nodes run inside a Concurrent block alongside SQL_A0;
        // group 1's SECOND node (SQL_B1) shares wave 1 with group 2's second node (SQL_C1),
        // another Concurrent block; only group 1's THIRD node (SQL_B2) is ever left alone, at
        // wave 2. Before this fix, its own header named EVERY node flow group 1 ever had
        // ("DFT_B0 -> SQL_B1 -> SQL_B2"), even though DFT_B0 and SQL_B1 already ran, each inside
        // an earlier Concurrent block -- misleadingly implying they run again here.
        var request = new ProgramRequest(
            PackageName: "P", RootNamespace: "P", DbContextTypeName: "PDbContext",
            PreLoadStatements: [], PreLoadFileActions: [],
            Steps:
            [
                new ProgramSqlStep("SQL_A0", "SQL_A0Statement") { Wave = 0, FlowGroup = 0 },
                TrivialFlow("DFT_B0", wave: 0, flowGroup: 1),
                new ProgramSqlStep("SQL_C0", "SQL_C0Statement") { Wave = 0, FlowGroup = 2 },
                new ProgramSqlStep("SQL_B1", "SQL_B1Statement") { Wave = 1, FlowGroup = 1 },
                new ProgramSqlStep("SQL_C1", "SQL_C1Statement") { Wave = 1, FlowGroup = 2 },
                new ProgramSqlStep("SQL_B2", "SQL_B2Statement") { Wave = 2, FlowGroup = 1 },
            ]);

        var result = PackageClassEmitter.Emit(request, out _);
        var file = Assert.Single(result.Files);

        Assert.Contains("// Flow 1: SQL_B2", file.Content);
        Assert.DoesNotContain("DFT_B0 -> SQL_B1 -> SQL_B2", file.Content);
        Assert.DoesNotContain("SQL_B1 -> SQL_B2", file.Content);
        // Flow group 0 (SQL_A0) and flow group 2 (SQL_C0/SQL_C1) never run standalone at all --
        // neither ever gets a header (unchanged from before this fix).
        Assert.DoesNotContain("Flow 2:", file.Content);
        Assert.DoesNotContain("Flow 3:", file.Content);
        CodeAssertions.AssertNoSyntaxErrors(file.Content);
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
