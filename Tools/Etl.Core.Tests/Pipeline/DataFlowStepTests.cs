using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Etl.Core.Tests.Pipeline;

/// <summary>
/// DataFlowStep is the most-used step in every generated package (Source -> Transform -> Sink),
/// yet had never been tested in isolation -- every other test exercising it did so only
/// indirectly, through a generated package's own end-to-end run. Proven here with zero database
/// (SqlBulkSink + FakeUnitOfWork, the same pattern SqlBulkSinkTests/ConditionalSplitStepTests
/// already established) and zero SSIS.
/// </summary>
public class DataFlowStepTests
{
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

    private sealed class RecordingTransform(Func<int, RowContext, TestEntity>? map = null) : IRowTransform<int, TestEntity>
    {
        public List<long> ObservedRowNumbers { get; } = [];

        public TestEntity Map(int row, in RowContext ctx)
        {
            ObservedRowNumbers.Add(ctx.RowNumber);
            return map is null ? new TestEntity { Id = row, Name = $"Row{row}" } : map(row, ctx);
        }
    }

    private static IBulkSink<TestEntity> NewSink() =>
        new SqlBulkSink<TestEntity>(Options.Create(new BulkCopyOptions()), NullLogger<SqlBulkSink<TestEntity>>.Instance);

    private static DataFlowStep<int, TestEntity> NewStep(IEnumerable<int> rows, RecordingTransform transform, bool failOnEmptySource = false) =>
        new("DFT_Test", new FakeRowSource("FakeSource", rows), transform, NewSink(), NullLogger<DataFlowStep<int, TestEntity>>.Instance, failOnEmptySource);

    [Fact]
    public async Task RunAsync_ReadsEveryRow_TransformsIt_AndBulkInsertsTheResult()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var step = NewStep([1, 2, 3], new RecordingTransform());

        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(3, result.RowsRead);
        Assert.Equal(3, result.RowsWritten);
        var call = Assert.Single(uow.BulkInserts);
        Assert.Equal(3, call.RowsWritten);
    }

    [Fact]
    public async Task RunAsync_GivesEachRowAConsecutiveRowNumber_StartingAtOne()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var transform = new RecordingTransform();
        var step = NewStep([10, 20, 30], transform);

        await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal([1L, 2L, 3L], transform.ObservedRowNumbers);
    }

    [Fact]
    public async Task RunAsync_Throws_BeforeTheLoadCouldSilentlySucceedEmpty_WhenTheSourceProducesZeroRows()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var step = NewStep([], new RecordingTransform(), failOnEmptySource: true);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None));

        Assert.Contains("FakeSource", ex.Message);
        Assert.Contains("zero rows", ex.Message);
    }

    [Fact]
    public async Task RunAsync_DoesNotThrow_AndReturnsZeroRows_WhenSourceProducesZeroRowsByDefault()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var step = NewStep([], new RecordingTransform());

        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(0, result.RowsRead);
        Assert.Equal(0, result.RowsWritten);
    }
    [Fact]
    public async Task RunAsync_PropagatesATransformException_RatherThanSwallowingIt()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var transform = new RecordingTransform((row, _) => row == 2
            ? throw new InvalidOperationException("boom")
            : new TestEntity { Id = row, Name = $"Row{row}" });
        var step = NewStep([1, 2, 3], transform);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None));

        Assert.Equal("boom", ex.Message);
    }
}
