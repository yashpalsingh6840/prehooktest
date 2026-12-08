using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Etl.Core.Tests.Pipeline;

/// <summary>
/// End-to-end step-level tests for <see cref="SlowlyChangingDimensionStep{TRow,TKey}"/>: routes
/// each incoming row through <see cref="ScdClassifier"/> (whose own rules are pinned independently
/// in <c>ScdClassifierTests</c>), reads the reference dimension once up front, and runs every
/// branch's own per-row command (phase 1) before any branch's bulk insert (phase 2) -- see this
/// type's own doc comment for why that ordering is load-bearing, and
/// <see cref="RunAsync_RunsEveryBranchsCommand_BeforeAnyBranchsInsert"/> below for the proof.
/// </summary>
public class SlowlyChangingDimensionStepTests
{
    private sealed record Row(int Id, string LastName);

    private sealed class FakeRowSource(string name, IEnumerable<Row> rows) : IRowSource<Row>
    {
        public string Name => name;

        public async IAsyncEnumerable<Row> ReadAsync([EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var row in rows)
            {
                yield return row;
                await Task.Yield();
            }
        }
    }

    private sealed class IdentityTransform : IRowTransform<Row, TestEntity>
    {
        public TestEntity Map(Row row, in RowContext ctx) => new() { Id = row.Id, Name = row.LastName };
    }

    /// <summary>Wraps a <see cref="FakeUnitOfWork"/> and records the ORDER commands vs. inserts
    /// actually happen in -- the one thing <see cref="FakeUnitOfWork"/> itself can't prove, since
    /// it tracks each call kind in its own separate list.</summary>
    private sealed class OrderTrackingUnitOfWork(FakeUnitOfWork inner) : IUnitOfWork
    {
    public Task SavepointAsync(string name, CancellationToken ct) => Task.CompletedTask;
    public Task RollbackToSavepointAsync(string name, CancellationToken ct) => Task.CompletedTask;
        public List<string> CallOrder { get; } = [];

        public DbContext Context => inner.Context;
        public bool HasActiveTransaction => inner.HasActiveTransaction;
        public Task BeginAsync(IsolationLevel level, CancellationToken ct) => inner.BeginAsync(level, ct);
        public Task<int> ExecuteSqlAsync(string sql, CancellationToken ct) => inner.ExecuteSqlAsync(sql, ct);

        public Task<int> ExecuteSqlAsync(string sql, object?[] parameters, CancellationToken ct)
        {
            CallOrder.Add("command");
            return inner.ExecuteSqlAsync(sql, parameters, ct);
        }

        public async Task<IPreparedSql> PrepareAsync(string sqlTemplate, int parameterCount, CancellationToken ct) =>
            new LoggingPreparedSql(await inner.PrepareAsync(sqlTemplate, parameterCount, ct), CallOrder);

        private sealed class LoggingPreparedSql(IPreparedSql inner, List<string> callOrder) : IPreparedSql
        {
            public Task<int> ExecuteAsync(object?[] values, CancellationToken ct)
            {
                callOrder.Add("command");
                return inner.ExecuteAsync(values, ct);
            }
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
        public Task<long> BulkInsertAsync(string destinationTable, DbDataReader reader,
            IReadOnlyList<BulkColumnMapping> columnMappings, BulkCopyOptions options, CancellationToken ct)
        {
            CallOrder.Add("insert");
            return inner.BulkInsertAsync(destinationTable, reader, columnMappings, options, ct);
        }

        public Task<int> ExecuteSqlWithoutTransactionAsync(string sql, CancellationToken ct) =>
            inner.ExecuteSqlWithoutTransactionAsync(sql, ct);

        public Task<string> GetBindTokenAsync(CancellationToken ct) => inner.GetBindTokenAsync(ct);
        public Task CommitAsync(CancellationToken ct) => inner.CommitAsync(ct);
        public Task RollbackAsync(CancellationToken ct) => inner.RollbackAsync(ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private static ConditionalSplitBranch<Row, TestEntity> MakeSink(string name) =>
        new(name, new IdentityTransform(),
            new SqlBulkSink<TestEntity>(Options.Create(new BulkCopyOptions()), NullLogger<SqlBulkSink<TestEntity>>.Instance));

    private static SlowlyChangingDimensionStep<Row, int> MakeStep(
        IEnumerable<Row> rows,
        Dictionary<int, object?[]> reference,
        ScdBranches<Row> branches,
        bool failOnFixedAttributeChange = false,
        bool updateChangingAttributeHistory = false,
        bool failOnEmptySource = false) =>
        new("SCD_DimEmployee", new FakeRowSource("FakeSource", rows),
            _ => Task.FromResult(reference), row => row.Id, row => [row.LastName],
            new ScdClassifier([ScdColumnRole.Changing], failOnFixedAttributeChange, updateChangingAttributeHistory),
            branches, NullLogger<SlowlyChangingDimensionStep<Row, int>>.Instance, failOnEmptySource: failOnEmptySource);

    [Fact]
    public async Task RunAsync_RoutesANewBusinessKey_ToTheNewBranch()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var branches = new ScdBranches<Row> { New = new ScdBranch<Row>("New", MakeSink("New"), null, null) };
        var step = MakeStep([new Row(1, "Fahmy")], reference: [], branches);

        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Single(uow.BulkInserts);
        Assert.Equal(1, uow.BulkInserts[0].RowsWritten);
        Assert.Equal(1, result.RowsRead);
    }

    [Fact]
    public async Task RunAsync_RoutesAnUnchangedRow_ToTheUnchangedBranch()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var branches = new ScdBranches<Row>
        {
            Unchanged = new ScdBranch<Row>("Unchanged", MakeSink("Unchanged"), null, null),
            New = new ScdBranch<Row>("New", MakeSink("New"), null, null),
        };
        var step = MakeStep([new Row(1, "Fahmy")], reference: new() { [1] = ["Fahmy"] }, branches);

        await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        var call = Assert.Single(uow.BulkInserts);
        Assert.Equal(1, call.RowsWritten);
    }

    [Fact]
    public async Task RunAsync_SilentlyDropsARoutedRow_WhenThatOutputsBranchIsUnwired()
    {
        // The one real evidenced package wires only 4 of the 6 outputs. A row routed to an
        // unwired output must not error -- it simply goes nowhere, exactly as in SSIS.
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var branches = new ScdBranches<Row>(); // every output left null
        var step = MakeStep([new Row(1, "Fahmy")], reference: [], branches); // routes to New, unwired

        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Empty(uow.BulkInserts);
        Assert.Empty(uow.ExecutedParameterizedSql);
        Assert.Equal(1, result.RowsRead);
    }

    [Fact]
    public async Task RunAsync_RunsEveryBranchsCommand_BeforeAnyBranchsInsert()
    {
        // The real Historical Attribute Inserts Output shape depends on this: its own UPDATE ...
        // WHERE EndDate IS NULL would also match a row this very load just inserted, if an insert
        // from ANY branch (not just this one) were allowed to run first.
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var tracking = new OrderTrackingUnitOfWork(uow);

        var branches = new ScdBranches<Row>
        {
            New = new ScdBranch<Row>("New", MakeSink("New"), null, null),
            HistoricalAttributeInserts = new ScdBranch<Row>(
                "Historical", MakeSink("Historical"),
                commandSql: "UPDATE dbo.Dim SET EndDate = ? WHERE EmpId = ?",
                commandParameters: row => [DateTime.UtcNow, row.Id]),
        };

        // Row 1 -> New (insert only, no reference row at all). Row 2 -> Historical (command then
        // insert) -- needs a Historical-role classifier, not MakeStep's default Changing role.
        var classifier = new ScdClassifier([ScdColumnRole.Historical], failOnFixedAttributeChange: false, updateChangingAttributeHistory: false);
        var step = new SlowlyChangingDimensionStep<Row, int>(
            "SCD_DimEmployee", new FakeRowSource("FakeSource", [new Row(1, "Fahmy"), new Row(2, "Ali")]),
            _ => Task.FromResult(new Dictionary<int, object?[]> { [2] = ["Original"] }),
            row => row.Id, row => [row.LastName], classifier, branches,
            NullLogger<SlowlyChangingDimensionStep<Row, int>>.Instance);

        await step.RunAsync(tracking, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        // Both branches ran an insert (2 total: New's + Historical's); exactly one command ran
        // (Historical's). The command must appear before BOTH inserts in call order.
        Assert.Equal(["command", "insert", "insert"], tracking.CallOrder);
    }

    [Fact]
    public async Task RunAsync_Throws_ForAFixedAttributeChange_WhenFailOnFixedAttributeChangeIsSet()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var classifier = new ScdClassifier([ScdColumnRole.Fixed], failOnFixedAttributeChange: true, updateChangingAttributeHistory: false);
        var branches = new ScdBranches<Row> { FixedAttribute = new ScdBranch<Row>("Fixed", MakeSink("Fixed"), null, null) };
        var step = new SlowlyChangingDimensionStep<Row, int>(
            "SCD_DimEmployee", new FakeRowSource("FakeSource", [new Row(1, "Changed")]),
            _ => Task.FromResult(new Dictionary<int, object?[]> { [1] = ["Original"] }),
            row => row.Id, row => [row.LastName], classifier, branches,
            NullLogger<SlowlyChangingDimensionStep<Row, int>>.Instance);

        await Assert.ThrowsAsync<ScdFixedAttributeChangeException>(() =>
            step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None));

        // Real SSIS lands nothing anywhere in this case -- confirm this translation matches:
        // the exception propagates before any branch's phase-1/phase-2 work ever runs.
        Assert.Empty(uow.BulkInserts);
        Assert.Empty(uow.ExecutedParameterizedSql);
    }

    [Fact]
    public async Task RunAsync_DoesNotThrow_AndCommitsNothing_WhenSourceProducesZeroRowsByDefault()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var branches = new ScdBranches<Row> { New = new ScdBranch<Row>("New", MakeSink("New"), null, null) };
        var step = MakeStep([], reference: [], branches);

        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(0, result.RowsRead);
        Assert.Empty(uow.BulkInserts);
    }
    [Fact]
    public async Task RunAsync_Throws_WhenSourceProducesZeroRows()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var branches = new ScdBranches<Row> { New = new ScdBranch<Row>("New", MakeSink("New"), null, null) };
        var step = MakeStep([], reference: [], branches, failOnEmptySource: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None));

        Assert.Empty(uow.BulkInserts);
    }

    [Fact]
    public async Task RunAsync_RoutesToBothHistoricalAndChanging_WhenUpdateChangingAttributeHistoryIsSet()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var branches = new ScdBranches<Row>
        {
            HistoricalAttributeInserts = new ScdBranch<Row>(
                "Historical", MakeSink("Historical"),
                commandSql: "UPDATE dbo.Dim SET EndDate = ? WHERE EmpId = ?",
                commandParameters: row => [row.Id]),
            ChangingAttributeUpdates = new ScdBranch<Row>(
                "Changing", sink: null,
                commandSql: "UPDATE dbo.Dim SET LastName = ? WHERE EmpId = ?",
                commandParameters: row => [row.LastName, row.Id]),
        };

        // A single Changing role means "changed" always routes to ChangingAttributeUpdates alone
        // under the plain classifier -- this test exists purely to prove the STEP correctly wires
        // both branches when the classifier itself decides on dual routing; ScdClassifierTests
        // already proves the classifier's own dual-routing rule with Historical+Changing roles.
        var classifier = new ScdClassifier(
            [ScdColumnRole.Historical, ScdColumnRole.Changing],
            failOnFixedAttributeChange: false, updateChangingAttributeHistory: true);
        var step = new SlowlyChangingDimensionStep<Row, int>(
            "SCD_DimEmployee", new FakeRowSource("FakeSource", [new Row(1, "NewLastName")]),
            _ => Task.FromResult(new Dictionary<int, object?[]> { [1] = ["OldDesignation", "OldLastName"] }),
            row => row.Id, row => ["OldDesignation-changed", row.LastName], classifier, branches,
            NullLogger<SlowlyChangingDimensionStep<Row, int>>.Instance);

        await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Single(uow.BulkInserts); // Historical's own sink
        Assert.Equal(2, uow.ExecutedParameterizedSql.Count); // Historical's command + Changing's command
    }
}
