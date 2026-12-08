using Etl.Core.Abstractions;
using Etl.Core.Data;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Etl.Core.Tests.Pipeline;

/// <summary>
/// Pins the three real shapes an SCD branch takes (insert-only / command-only / command-then-insert
/// -- see <see cref="IScdBranch{TRow}"/>'s own doc comment for which real SCD output uses which
/// shape) and the two-phase contract <see cref="SlowlyChangingDimensionStep{TRow,TKey}"/> depends on:
/// every command must be buffered by <see cref="ScdBranch{TRow}.Add"/> without touching the
/// database, and only actually run when <see cref="ScdBranch{TRow}.ExecuteCommandsAsync"/> is called.
/// </summary>
public class ScdBranchTests
{
    private sealed class IdentityTransform : IRowTransform<int, TestEntity>
    {
        public TestEntity Map(int row, in RowContext ctx) => new() { Id = row, Name = $"Row{row}" };
    }

    private static ConditionalSplitBranch<int, TestEntity> MakeSink(string name) =>
        new(name, new IdentityTransform(),
            new SqlBulkSink<TestEntity>(Options.Create(new BulkCopyOptions()), NullLogger<SqlBulkSink<TestEntity>>.Instance));

    private static readonly RowContext Ctx = new(1, DateTime.UtcNow, "TestSource");

    [Fact]
    public async Task InsertOnlyBranch_BuffersAndFlushesRows_ButRunsNoCommand()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var branch = new ScdBranch<int>("New", MakeSink("New"), commandSql: null, commandParameters: null);

        branch.Add(1, in Ctx);
        branch.Add(2, in Ctx);

        var affected = await branch.ExecuteCommandsAsync(uow, CancellationToken.None);
        var written = await branch.FlushAsync(uow, CancellationToken.None);

        Assert.Equal(0, affected);
        Assert.Equal(2, written);
        Assert.Empty(uow.ExecutedParameterizedSql);
        Assert.Single(uow.BulkInserts);
    }

    [Fact]
    public async Task CommandOnlyBranch_RunsOnePerRowCommand_AndNeverFlushesASink()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var branch = new ScdBranch<int>(
            "ChangingAttributeUpdates", sink: null,
            commandSql: "UPDATE dbo.Dim SET LastName = ? WHERE EmpId = ?",
            commandParameters: row => [$"Row{row}", row]);

        branch.Add(1, in Ctx);
        branch.Add(2, in Ctx);

        var affected = await branch.ExecuteCommandsAsync(uow, CancellationToken.None);
        var written = await branch.FlushAsync(uow, CancellationToken.None);

        Assert.Equal(2, affected);
        Assert.Equal(0, written);
        Assert.Equal(2, uow.ExecutedParameterizedSql.Count);
        Assert.Equal(["Row1", 1], uow.ExecutedParameterizedSql[0].Parameters);
        Assert.Equal(["Row2", 2], uow.ExecutedParameterizedSql[1].Parameters);
        Assert.Empty(uow.BulkInserts);
    }

    [Fact]
    public async Task CommandThenInsertBranch_RunsTheCommandAndInsertsTheSameRow()
    {
        // The real Historical Attribute Inserts Output shape: close the old dimension row, then
        // insert the replacement through the very same destination the New Output branch feeds.
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var branch = new ScdBranch<int>(
            "HistoricalAttributeInserts", MakeSink("Historical"),
            commandSql: "UPDATE dbo.Dim SET EndDate = ? WHERE EmpId = ?",
            commandParameters: row => [DateTime.UtcNow, row]);

        branch.Add(5, in Ctx);

        var affected = await branch.ExecuteCommandsAsync(uow, CancellationToken.None);
        var written = await branch.FlushAsync(uow, CancellationToken.None);

        Assert.Equal(1, affected);
        Assert.Equal(1, written);
        Assert.Single(uow.ExecutedParameterizedSql);
        Assert.Single(uow.BulkInserts);
    }

    [Fact]
    public async Task Add_NeverTouchesTheDatabase()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var branch = new ScdBranch<int>(
            "ChangingAttributeUpdates", sink: null,
            commandSql: "UPDATE dbo.Dim SET LastName = ? WHERE EmpId = ?",
            commandParameters: row => [row]);

        branch.Add(1, in Ctx);
        branch.Add(2, in Ctx);
        branch.Add(3, in Ctx);

        Assert.Empty(uow.ExecutedParameterizedSql);
        Assert.Empty(uow.BulkInserts);
    }

    [Fact]
    public async Task ABranchWithNoRowsRouted_RunsNoCommandsAndFlushesNothing()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var branch = new ScdBranch<int>(
            "HistoricalAttributeInserts", MakeSink("Historical"),
            commandSql: "UPDATE dbo.Dim SET EndDate = ? WHERE EmpId = ?",
            commandParameters: row => [row]);

        var affected = await branch.ExecuteCommandsAsync(uow, CancellationToken.None);
        var written = await branch.FlushAsync(uow, CancellationToken.None);

        Assert.Equal(0, affected);
        Assert.Equal(0, written);
        Assert.Empty(uow.ExecutedParameterizedSql);
        Assert.Empty(uow.BulkInserts);
    }
}
