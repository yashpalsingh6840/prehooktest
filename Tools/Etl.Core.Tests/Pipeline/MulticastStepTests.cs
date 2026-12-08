using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Etl.Core.Tests.Pipeline;

public class MulticastStepTests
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

    private sealed class IdentityTransform : IRowTransform<int, TestEntity>
    {
        public TestEntity Map(int row, in RowContext ctx) => new() { Id = row, Name = $"Row{row}" };
    }

    private static ConditionalSplitBranch<int, TestEntity> MakeBranch(string name) =>
        new(name, new IdentityTransform(),
            new SqlBulkSink<TestEntity>(Options.Create(new BulkCopyOptions()), NullLogger<SqlBulkSink<TestEntity>>.Instance));

    private static MulticastStep<int> MakeStep(IEnumerable<int> rows, params IConditionalSplitBranch<int>[] branches) =>
        new("MC_Test", new FakeRowSource("FakeSource", rows), branches, NullLogger<MulticastStep<int>>.Instance);

    [Fact]
    public async Task RunAsync_CopiesEveryRow_ToEveryBranch()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var branchA = MakeBranch("BranchA");
        var branchB = MakeBranch("BranchB");
        var step = MakeStep([1, 2, 3], branchA, branchB);

        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        // Unlike Conditional Split, EVERY branch gets EVERY row -- no routing decision at all.
        Assert.Equal(2, uow.BulkInserts.Count);
        Assert.Equal(3, uow.BulkInserts[0].RowsWritten);
        Assert.Equal(3, uow.BulkInserts[1].RowsWritten);
        Assert.Equal(3, result.RowsRead);
        Assert.Equal(6, result.RowsWritten); // 3 rows x 2 branches
    }

    [Fact]
    public async Task RunAsync_DoesNotThrow_AndCopiesNothing_WhenSourceProducesZeroRowsByDefault()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var step = MakeStep([], MakeBranch("OnlyBranch"));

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
        var step = new MulticastStep<int>("MC_Test", new FakeRowSource("FakeSource", []), [branch],
            NullLogger<MulticastStep<int>>.Instance, failOnEmptySource: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None));

        Assert.Empty(uow.BulkInserts);
    }
}
