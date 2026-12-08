using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;

namespace Etl.Core.Tests.Pipeline;

public class OleDbCommandStepTests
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

    private static OleDbCommandStep<int> MakeStep(IEnumerable<int> rows, string sql, Func<int, object?[]> parameterValues, bool failOnEmptySource = false) =>
        new("OLECMD_Test", new FakeRowSource("FakeSource", rows), sql, parameterValues,
            NullLogger<OleDbCommandStep<int>>.Instance, failOnEmptySource);

    [Fact]
    public async Task RunAsync_ExecutesTheCommandOnce_PerRow_WithThatRowsOwnParameters()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var step = MakeStep([10, 20, 30], "EXEC dbo.usp_SetCustomerFlag {0}, N'flagged'", id => [id]);

        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(3, uow.ExecutedParameterizedSql.Count);
        Assert.Equal([10], uow.ExecutedParameterizedSql[0].Parameters);
        Assert.Equal([20], uow.ExecutedParameterizedSql[1].Parameters);
        Assert.Equal([30], uow.ExecutedParameterizedSql[2].Parameters);
        Assert.All(uow.ExecutedParameterizedSql, call => Assert.Equal("EXEC dbo.usp_SetCustomerFlag {0}, N'flagged'", call.Sql));
        Assert.Equal(3, result.RowsRead);
        Assert.Equal(3, result.RowsWritten); // FakeUnitOfWork reports 1 row affected per call
    }

    [Fact]
    public async Task RunAsync_DoesNotThrow_AndExecutesNothing_WhenSourceProducesZeroRowsByDefault()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var step = MakeStep([], "EXEC dbo.usp_NoOp {0}", id => [id]);

        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(0, result.RowsRead);
        Assert.Empty(uow.ExecutedParameterizedSql);
    }
    [Fact]
    public async Task RunAsync_Throws_WhenSourceProducesZeroRows()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var step = MakeStep([], "EXEC dbo.usp_NoOp {0}", id => [id], failOnEmptySource: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None));

        Assert.Empty(uow.ExecutedParameterizedSql);
    }
}
