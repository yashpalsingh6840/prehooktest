using Etl.Core.Abstractions;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;

namespace Etl.Core.Tests.Pipeline;

/// <summary>
/// Proves ForEachLoopStep's own file enumeration and per-iteration SQL building against a REAL
/// temp directory on disk -- no SSIS involved at all, mirroring MergeJoinRowSourceTests' own
/// "prove the runtime algorithm directly" tier (built the same round Sort + Merge support was
/// added). The generated real-package/fixture correctness (translation, wiring) is proven
/// separately in Ssis.Extract.Codegen.Tests and by actually running the generated
/// SyntheticForEachFileLoop exe against .\SQLFORPOC_2022 -- see
/// Tools/SsisExtractor/CLAUDE.md's own "ForEach Loop" section.
/// </summary>
public class ForEachLoopStepTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("foreach-loop-step-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task RunAsync_ExecutesTheBuiltSql_OncePerMatchingFile_InSortedOrder()
    {
        // Deliberately created out of sorted order -- proves the step sorts them itself rather
        // than trusting filesystem enumeration order (which SSIS's own equivalent doesn't
        // guarantee either).
        File.WriteAllText(Path.Combine(_dir, "gamma.csv"), "");
        File.WriteAllText(Path.Combine(_dir, "alpha.csv"), "");
        File.WriteAllText(Path.Combine(_dir, "beta.csv"), "");
        File.WriteAllText(Path.Combine(_dir, "ignored.txt"), ""); // must not match "*.csv"

        var action = new ForEachFileLoopAction(_dir, "*.csv", Recurse: false, ForEachFileNameMode.NameAndExtension);
        var step = new ForEachLoopStep("FEL_Test", action, file => $"INSERT INTO Log VALUES ('{file}')", NullLogger<ForEachLoopStep>.Instance);

        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(
            ["INSERT INTO Log VALUES ('alpha.csv')", "INSERT INTO Log VALUES ('beta.csv')", "INSERT INTO Log VALUES ('gamma.csv')"],
            uow.ExecutedSql);
        Assert.Equal(3, result.RowsWritten);
        Assert.Equal("FEL_Test", result.Name);
    }

    [Fact]
    public async Task RunAsync_PassesTheFullyQualifiedPath_WhenNameModeIsFullyQualified()
    {
        var filePath = Path.Combine(_dir, "data.csv");
        File.WriteAllText(filePath, "");

        var action = new ForEachFileLoopAction(_dir, "*.csv", Recurse: false, ForEachFileNameMode.FullyQualified);
        string? capturedFile = null;
        var step = new ForEachLoopStep("FEL_Test", action, file => { capturedFile = file; return "SELECT 1"; }, NullLogger<ForEachLoopStep>.Instance);

        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(filePath, capturedFile);
    }

    [Fact]
    public async Task RunAsync_PassesTheNameWithoutExtension_WhenNameModeIsNameOnly()
    {
        File.WriteAllText(Path.Combine(_dir, "data.csv"), "");

        var action = new ForEachFileLoopAction(_dir, "*.csv", Recurse: false, ForEachFileNameMode.NameOnly);
        string? capturedFile = null;
        var step = new ForEachLoopStep("FEL_Test", action, file => { capturedFile = file; return "SELECT 1"; }, NullLogger<ForEachLoopStep>.Instance);

        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal("data", capturedFile);
    }

    [Fact]
    public async Task RunAsync_FindsNothing_WhenNoFileMatches()
    {
        var action = new ForEachFileLoopAction(_dir, "*.csv", Recurse: false, ForEachFileNameMode.NameAndExtension);
        var step = new ForEachLoopStep("FEL_Test", action, _ => "SELECT 1", NullLogger<ForEachLoopStep>.Instance);

        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Empty(uow.ExecutedSql);
        Assert.Equal(0, result.RowsWritten);
    }
}
