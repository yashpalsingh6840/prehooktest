using Etl.Core.Data;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Etl.Core.Tests.Data;

/// <summary>
/// PerTask transaction mode (P1.8): with no package transaction open, a bulk copy either runs
/// SqlBulkCopy's own internal per-batch transaction (BatchSize &gt; 0, SSIS-like commit size) or one
/// whole batch with no transaction at all (BatchSize == 0). With a transaction it enlists in it.
/// </summary>
public class PerTaskModeTests
{
    [Fact]
    public void NoTransaction_WithBatchSize_UsesInternalTransactionAndPassesNoTransaction()
    {
        var (extra, passTransaction) = UnitOfWork.ResolveTransactionForBulk(hasTx: false, batchSize: 1000);

        Assert.Equal(SqlBulkCopyOptions.UseInternalTransaction, extra);
        Assert.False(passTransaction);
    }

    [Fact]
    public void NoTransaction_ZeroBatchSize_RunsOneBatchWithNoFlagsAndNoTransaction()
    {
        var (extra, passTransaction) = UnitOfWork.ResolveTransactionForBulk(hasTx: false, batchSize: 0);

        Assert.Equal(SqlBulkCopyOptions.Default, extra);
        Assert.False(passTransaction);
    }

    [Fact]
    public void WithTransaction_PassesTheTransactionAndAddsNoFlags()
    {
        var (extra, passTransaction) = UnitOfWork.ResolveTransactionForBulk(hasTx: true, batchSize: 1000);

        Assert.Equal(SqlBulkCopyOptions.Default, extra);
        Assert.True(passTransaction);
    }
}