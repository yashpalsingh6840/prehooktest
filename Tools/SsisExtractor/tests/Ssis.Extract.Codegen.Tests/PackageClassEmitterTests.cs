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
        Assert.DoesNotContain("await uow.CommitAsync(ct);\n            _uowActive = false;", file.Content);
        CodeAssertions.AssertNoSyntaxErrors(file.Content);
    }

    [Fact]
    public void Emit_KeepsRunAsyncAThinOrchestrator_AtMostEightyLines()
    {
        // C02: setup, lookup preload, the step/wave sequence, failure handling and the success
        // summary each live in their own private method; RunAsync only wires them together.
        var request = new ProgramRequest(
            PackageName: "P", RootNamespace: "P", DbContextTypeName: "PDbContext",
            PreLoadStatements: [], PreLoadFileActions: [],
            Steps:
            [
                new ProgramSqlStep("SQL_A", "SQL_AStatement") { Wave = 0, FlowGroup = 0 },
                TrivialFlow("DFT_B", wave: 1, flowGroup: 1),
                new ProgramSqlStep("SQL_C", "SQL_CStatement") { Wave = 1, FlowGroup = 2 },
            ]);

        var file = Assert.Single(PackageClassEmitter.Emit(request, out _, out _, out _, out _).Files);
        var lines = file.Content.Split('\n');
        var start = Array.FindIndex(lines, l => l.Contains("public async Task<int> RunAsync(CancellationToken ct)"));
        Assert.True(start >= 0);
        var end = Array.FindIndex(lines, start + 1, l => l.TrimEnd('\r') == "    }");
        Assert.True(end > start);
        Assert.InRange(end - start + 1, 1, 80);
        foreach (var m in new[] { "private async Task RunStepsAsync(", "private async Task<int> FailRunAsync(", "private void CompleteRun(" })
            Assert.Contains(m, file.Content);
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

    [Fact]
    public void Emit_TracesTheRunAndEachStep_WithRunIdScopeAndACancelledOutcome()
    {
        // Run-level tracing: every log line carries Package/RunId through a logger scope, the
        // run announces its UTC start, each step is timed, a concurrent wave announces and times
        // itself, and the run ends with one of three outcome lines -- succeeded, failed, or
        // cancelled (cancellation is caught separately, ahead of the generic Exception catch).
        var request = new ProgramRequest(
            PackageName: "P", RootNamespace: "P", DbContextTypeName: "PDbContext",
            PreLoadStatements: [], PreLoadFileActions: [],
            Steps:
            [
                new ProgramSqlStep("SQL_A", "SQL_AStatement") { Wave = 0, FlowGroup = 0 },
                TrivialFlow("DFT_B", wave: 1, flowGroup: 1),
                new ProgramSqlStep("SQL_C", "SQL_CStatement") { Wave = 1, FlowGroup = 2 },
            ]);

        var result = PackageClassEmitter.Emit(request, out _, out _, out _, out _);
        var file = Assert.Single(result.Files);
        var c = file.Content;

        Assert.Contains("using var runScope = Logger.BeginScope(\"Package={Package} RunId={RunId}\", PackageName, _load.RunId);", c);
        Assert.Contains("\"Run started: {Package} RunId={RunId} at {StartedAtUtc:o}\"", c);
        Assert.Contains("catch (OperationCanceledException oce)", c);
        Assert.Contains("\"Run cancelled: {Package} RunId={RunId} finished at {FinishedAtUtc:o}, took {Duration}", c);
        Assert.Contains("\"Run succeeded: {Package} RunId={RunId} finished at {FinishedAtUtc:o}, took {Duration}\"", c);
        Assert.Contains("\"Run failed: {Package} RunId={RunId} finished at {FinishedAtUtc:o}, took {Duration}", c);
        // The cancelled catch must precede the generic one -- a reversed order would not compile.
        Assert.True(c.IndexOf("catch (OperationCanceledException", StringComparison.Ordinal) < c.IndexOf("catch (Exception ex)", StringComparison.Ordinal));
        // Per-step start/finish lines, on a sequential step and inside a container-free wave alike.
        Assert.Contains("\"Step {Step} starting\", \"SQL_A\"", c);
        Assert.Contains("\"Step {Step} finished in {Ms} ms\", \"SQL_A\"", c);
        Assert.Contains("\"Step {Step} failed after {Ms} ms\", \"SQL_A\"", c);
        Assert.Contains("\"Wave {Wave}: starting {Count} concurrent step(s): {Steps}\", 1, 2, \"DFT_B, SQL_C\"", c);
        Assert.Contains("\"Wave {Wave} finished in {Ms} ms\", 1,", c);
        CodeAssertions.AssertNoSyntaxErrors(c);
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
