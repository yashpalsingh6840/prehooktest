using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Etl.Core.Tests.Pipeline;

/// <summary>A Conditional Split behind one Multicast output: the plain Multicast branch gets every
/// row, each routed leaf only the rows its router selects.</summary>
public class RoutedBranchTests
{
    private sealed class FakeRowSource(IEnumerable<int> rows) : IRowSource<int>
    {
        public string Name => "FakeSource";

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

    // 0 = even, 1 = odd, 2 = dropped (multiples of 5 are a discarded split output)
    private sealed class ParityRouter : IRowRouter<int>
    {
        public int SelectBranch(int row, in RowContext ctx) => row % 5 == 0 ? 2 : row % 2;
    }

    private static ConditionalSplitBranch<int, TestEntity> MakeBranch(string name) =>
        new(name, new IdentityTransform(),
            new SqlBulkSink<TestEntity>(Options.Create(new BulkCopyOptions()), NullLogger<SqlBulkSink<TestEntity>>.Instance));

    [Fact]
    public async Task RunAsync_SendsEveryRowToThePlainBranch_AndEachRowToOnlyItsRoutedLeaf()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var router = new ParityRouter();
        var step = new MulticastStep<int>("MC", new FakeRowSource([1, 2, 3, 4, 5, 6]),
            [
                MakeBranch("Plain"),
                new RoutedBranch<int>(MakeBranch("Even"), router, 0),
                new RoutedBranch<int>(MakeBranch("Odd"), router, 1),
            ],
            NullLogger<MulticastStep<int>>.Instance);

        await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        // Plain gets all 6; Even gets 2,4,6; Odd gets 1,3; row 5 is routed to the discarded output 2.
        Assert.Equal([6, 3, 2], uow.BulkInserts.Select(b => b.RowsWritten).ToArray());
    }
}
