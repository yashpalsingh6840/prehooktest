using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Etl.Core.Tests.Pipeline;

/// <summary>
/// Proves ForEachFileDataFlowStep's own per-file re-run and total row accounting against a REAL
/// temp directory on disk, mirroring ForEachLoopStepTests' own "prove the runtime algorithm
/// directly" tier. This loop-body shape (a whole Data Flow Task re-run per file) was built
/// speculatively -- no real evidenced package anywhere in the tracked portfolio has it -- so this
/// is its only test coverage anywhere.
/// </summary>
public class ForEachFileDataFlowStepTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("foreach-file-dataflow-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class FakeRowSource(string name, IEnumerable<int> rows) : IRowSource<int>
    {
        public string Name => name;

        public async IAsyncEnumerable<int> ReadAsync([EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var row in rows)
            {
                yield return row;
                await Task.Yield();
            }
        }
    }

    private sealed class IdentityTransform : IRowTransform<int, TestEntity>
    {
        public TestEntity Map(int row, in RowContext ctx) => new() { Id = row, Name = $"Row{row}" };
    }

    private static IBulkSink<TestEntity> NewSink() =>
        new SqlBulkSink<TestEntity>(Options.Create(new BulkCopyOptions()), NullLogger<SqlBulkSink<TestEntity>>.Instance);

    [Fact]
    public async Task RunAsync_RunsAFreshDataFlow_PerFile_InSortedOrder_AndSumsRowCounts()
    {
        File.WriteAllText(Path.Combine(_dir, "beta.csv"), "");
        File.WriteAllText(Path.Combine(_dir, "alpha.csv"), "");
        var rowsByFile = new Dictionary<string, int[]> { ["alpha.csv"] = [1, 2], ["beta.csv"] = [3, 4, 5] };
        var processedOrder = new List<string>();

        var action = new ForEachFileLoopAction(_dir, "*.csv", Recurse: false, ForEachFileNameMode.NameAndExtension);
        var step = new ForEachFileDataFlowStep<int, TestEntity>(
            "FEL_Test", action,
            currentFile => { processedOrder.Add(currentFile); return new FakeRowSource(currentFile, rowsByFile[currentFile]); },
            new IdentityTransform(), NewSink(), NullLogger<DataFlowStep<int, TestEntity>>.Instance);

        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(["alpha.csv", "beta.csv"], processedOrder); // sorted, not filesystem/creation order
        Assert.Equal(5, result.RowsRead); // 2 + 3
        Assert.Equal(5, result.RowsWritten);
        Assert.Equal(2, uow.BulkInserts.Count); // one bulk insert per file, not one combined insert
    }

    [Fact]
    public async Task RunAsync_DoesNotThrow_WhenAFileProducesZeroRowsByDefault()
    {
        File.WriteAllText(Path.Combine(_dir, "alpha.csv"), "");
        File.WriteAllText(Path.Combine(_dir, "beta.csv"), "");
        var rowsByFile = new Dictionary<string, int[]> { ["alpha.csv"] = [], ["beta.csv"] = [1] };

        var action = new ForEachFileLoopAction(_dir, "*.csv", Recurse: false, ForEachFileNameMode.NameAndExtension);
        var step = new ForEachFileDataFlowStep<int, TestEntity>(
            "FEL_Test", action,
            currentFile => new FakeRowSource(currentFile, rowsByFile[currentFile]),
            new IdentityTransform(), NewSink(), NullLogger<DataFlowStep<int, TestEntity>>.Instance);

        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);

        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(1, result.RowsRead); // alpha.csv's empty read is a warning, not a failure
    }
    [Fact]
    public async Task RunAsync_StopsAtTheFailingFile_AndNeverProcessesAnyFileAfterIt()
    {
        File.WriteAllText(Path.Combine(_dir, "alpha.csv"), "");
        File.WriteAllText(Path.Combine(_dir, "beta.csv"), "");
        // "alpha" has zero rows, which DataFlowStep's own guard turns into a thrown exception
        // before it ever reaches "beta".
        var rowsByFile = new Dictionary<string, int[]> { ["alpha.csv"] = [], ["beta.csv"] = [1] };
        var processedOrder = new List<string>();

        var action = new ForEachFileLoopAction(_dir, "*.csv", Recurse: false, ForEachFileNameMode.NameAndExtension);
        var step = new ForEachFileDataFlowStep<int, TestEntity>(
            "FEL_Test", action,
            currentFile => { processedOrder.Add(currentFile); return new FakeRowSource(currentFile, rowsByFile[currentFile]); },
            new IdentityTransform(), NewSink(), NullLogger<DataFlowStep<int, TestEntity>>.Instance, failOnEmptySource: true);

        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None));

        Assert.Equal(["alpha.csv"], processedOrder); // beta.csv's own source factory was never even called
    }
}
