using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Etl.Core.Tests.Pipeline;

public class ConditionalSplitStepTests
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

    private sealed class FakeRouter(Func<int, int> select) : IRowRouter<int>
    {
        public int SelectBranch(int row, in RowContext ctx) => select(row);
    }

    private sealed class IdentityTransform : IRowTransform<int, TestEntity>
    {
        public TestEntity Map(int row, in RowContext ctx) => new() { Id = row, Name = $"Row{row}" };
    }

    private static ConditionalSplitBranch<int, TestEntity> MakeBranch(string name) =>
        new(name, new IdentityTransform(),
            new SqlBulkSink<TestEntity>(Options.Create(new BulkCopyOptions()), NullLogger<SqlBulkSink<TestEntity>>.Instance));

    private static ConditionalSplitStep<int> MakeStep(
        IEnumerable<int> rows, Func<int, int> select, params IConditionalSplitBranch<int>[] branches) =>
        new("CSPL_Test", new FakeRowSource("FakeSource", rows), new FakeRouter(select), branches,
            NullLogger<ConditionalSplitStep<int>>.Instance);

    [Fact]
    public async Task RunAsync_RoutesEachRow_ToTheBranchTheRouterSelects()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var highValue = MakeBranch("HighValue");
        var lowValue = MakeBranch("LowValue");
        var step = MakeStep([1, 2, 3, 4, 5], row => row % 2 == 0 ? 0 : 1, highValue, lowValue);

        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(2, uow.BulkInserts.Count);
        Assert.Equal(2, uow.BulkInserts[0].RowsWritten); // 2, 4 -> HighValue
        Assert.Equal(3, uow.BulkInserts[1].RowsWritten); // 1, 3, 5 -> LowValue
        Assert.Equal(5, result.RowsRead);
        Assert.Equal(5, result.RowsWritten);
    }

    [Fact]
    public async Task RunAsync_SkipsFlushingABranch_ThatReceivedNoRows()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var everything = MakeBranch("Everything");
        var neverMatched = MakeBranch("NeverMatched");
        var step = MakeStep([1, 2, 3], _ => 0, everything, neverMatched);

        await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        // Only one flush recorded -- NeverMatched's buffer stayed empty and FlushAsync
        // short-circuited to 0 without calling the sink at all.
        var call = Assert.Single(uow.BulkInserts);
        Assert.Equal(3, call.RowsWritten);
    }

    [Fact]
    public async Task RunAsync_DoesNotThrow_AndFlushesNothing_WhenSourceProducesZeroRowsByDefault()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var step = MakeStep([], _ => 0, MakeBranch("OnlyBranch"));

        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(0, result.RowsRead);
        Assert.Empty(uow.BulkInserts);
    }

    [Fact]
    public async Task RunAsync_Throws_AndFlushesNothing_WhenSourceProducesZeroRows()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var branch = MakeBranch("OnlyBranch");
        var step = new ConditionalSplitStep<int>("CSPL_Test", new FakeRowSource("FakeSource", []), new FakeRouter(_ => 0), [branch],
            NullLogger<ConditionalSplitStep<int>>.Instance, failOnEmptySource: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None));

        Assert.Empty(uow.BulkInserts);
    }
}
