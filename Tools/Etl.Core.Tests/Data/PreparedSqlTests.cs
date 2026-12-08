using System.Data.Common;
using System.Data;
using Etl.Core.Abstractions;
using Etl.Core.Data;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.CompilerServices;

namespace Etl.Core.Tests.Data;

public class PreparedSqlTests
{
    [Fact]
    public void ToNamedParameters_ConvertsEfPlaceholdersToNamedParameters()
    {
        Assert.Equal("UPDATE t SET a=@p0 WHERE b=@p1", UnitOfWork.ToNamedParameters("UPDATE t SET a={0} WHERE b={1}"));
    }

    [Fact]
    public void ToNamedParameters_HandlesMultiDigitIndexes()
    {
        Assert.Equal("EXEC x @p10", UnitOfWork.ToNamedParameters("EXEC x {10}"));
    }

    [Fact]
    public void CountPlaceholders_ReturnsHighestIndexPlusOne_AndZeroWhenThereAreNone()
    {
        Assert.Equal(3, UnitOfWork.CountPlaceholders("a {0} {2}"));
        Assert.Equal(0, UnitOfWork.CountPlaceholders("TRUNCATE TABLE dbo.Employee;"));
    }

    [Fact]
    public async Task OleDbCommandStep_PreparesOnce_ForAWholeRun_AndExecutesPerRow()
    {
        await using var context = new TestDbContext();
        var inner = new FakeUnitOfWork(context);
        var counting = new PrepareCountingUnitOfWork(inner);
        var step = new OleDbCommandStep<int>("OLECMD_Test", new Rows([10, 20, 30]),
            "EXEC dbo.usp_SetCustomerFlag {0}, N'flagged'", id => [id],
            NullLogger<OleDbCommandStep<int>>.Instance);

        await step.RunAsync(counting, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(1, counting.PrepareCalls);
        Assert.Equal(1, counting.LastParameterCount);
        Assert.Equal(3, inner.ExecutedParameterizedSql.Count);
        Assert.Equal([20], inner.ExecutedParameterizedSql[1].Parameters);
    }

    private sealed class Rows(IEnumerable<int> rows) : IRowSource<int>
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

    /// <summary>Delegates everything to a FakeUnitOfWork, counting how many times a statement is prepared.</summary>
    private sealed class PrepareCountingUnitOfWork(FakeUnitOfWork inner) : IUnitOfWork
    {
    public Task SavepointAsync(string name, CancellationToken ct) => Task.CompletedTask;
    public Task RollbackToSavepointAsync(string name, CancellationToken ct) => Task.CompletedTask;
        public int PrepareCalls { get; private set; }
        public int LastParameterCount { get; private set; }

        public DbContext Context => inner.Context;
        public bool HasActiveTransaction => inner.HasActiveTransaction;
        public Task BeginAsync(IsolationLevel level, CancellationToken ct) => inner.BeginAsync(level, ct);
        public Task<int> ExecuteSqlAsync(string sql, CancellationToken ct) => inner.ExecuteSqlAsync(sql, ct);
        public Task<int> ExecuteSqlAsync(string sql, object?[] parameters, CancellationToken ct) => inner.ExecuteSqlAsync(sql, parameters, ct);

        public Task<IPreparedSql> PrepareAsync(string sqlTemplate, int parameterCount, CancellationToken ct)
        {
            PrepareCalls++;
            LastParameterCount = parameterCount;
            return inner.PrepareAsync(sqlTemplate, parameterCount, ct);
        }

        public Task<long> BulkInsertAsync(string destinationTable, DbDataReader reader,
            IReadOnlyList<BulkColumnMapping> columnMappings, BulkCopyOptions options, CancellationToken ct) =>
            inner.BulkInsertAsync(destinationTable, reader, columnMappings, options, ct);
        public Task<int> ExecuteSqlWithoutTransactionAsync(string sql, CancellationToken ct) => inner.ExecuteSqlWithoutTransactionAsync(sql, ct);
        public Task<string> GetBindTokenAsync(CancellationToken ct) => inner.GetBindTokenAsync(ct);
        public Task CommitAsync(CancellationToken ct) => inner.CommitAsync(ct);
        public Task RollbackAsync(CancellationToken ct) => inner.RollbackAsync(ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
