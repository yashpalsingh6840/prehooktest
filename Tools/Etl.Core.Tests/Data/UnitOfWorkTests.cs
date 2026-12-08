using Etl.Core.Data;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

namespace Etl.Core.Tests.Data;

/// <summary>
/// UnitOfWork's own precondition guards, exercised without ever opening a real connection.
/// There was no test file for UnitOfWork at all before this -- a real coverage hole, found
/// auditing GetBindTokenAsync/ExecuteSqlWithoutTransactionAsync specifically because both carry
/// a guard clause worth pinning. BeginAsync itself needs a live SQL Server (it opens the
/// connection to start the transaction), so these are the only UnitOfWork behaviours a purely
/// in-memory test can reach: every guard that fires BEFORE a transaction exists at all --
/// GetBindTokenAsync/CommitAsync/RollbackAsync each check <c>_tx</c>/<c>Transaction</c> via a
/// null-safe read, never touching the connection, so "call before BeginAsync" is genuinely
/// DB-free. Everything past BeginAsync (bind-token caching against a real transaction, the
/// bulk-copy path, the connection-type check, ExecuteSqlWithoutTransactionAsync's own
/// "must not be called while a transaction is still active" branch when one genuinely IS
/// active) needs a live server and is deliberately left for an Integration-tagged test, not
/// faked here -- a fake transaction would prove nothing about the real guard.
/// </summary>
public class UnitOfWorkTests
{
    private sealed class ThrowingBulkCopyFactory : ISqlBulkCopyFactory
    {
        public ISqlBulkCopy Create(SqlConnection connection, SqlBulkCopyOptions options, SqlTransaction? transaction) =>
            throw new NotSupportedException("not exercised by these preconditions-only tests");
    }

    private static UnitOfWork NewUnitOfWork() =>
        new(new TestDbContext(), new ThrowingBulkCopyFactory(), NullLogger<UnitOfWork>.Instance);

    [Fact]
    public async Task GetBindTokenAsync_Throws_WhenNoTransactionIsActive()
    {
        await using var uow = NewUnitOfWork();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => uow.GetBindTokenAsync(CancellationToken.None));

        Assert.Contains("GetBindTokenAsync requires an active UnitOfWork transaction", ex.Message);
    }

    [Fact]
    public async Task CommitAsync_Throws_WhenNoTransactionIsActive()
    {
        await using var uow = NewUnitOfWork();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => uow.CommitAsync(CancellationToken.None));

        Assert.Contains("No transaction is active", ex.Message);
    }

    [Fact]
    public async Task RollbackAsync_Throws_WhenNoTransactionIsActive()
    {
        await using var uow = NewUnitOfWork();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => uow.RollbackAsync(CancellationToken.None));

        Assert.Contains("No transaction is active", ex.Message);
    }
}
