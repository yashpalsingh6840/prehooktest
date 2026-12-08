using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Etl.Core.Tests.Pipeline;

/// <summary>
/// Bounded branch buffers (P1.2): every branch flushes as soon as its own buffered count reaches the
/// step's threshold, and a flush clears what it wrote, so a branch never holds more than one chunk.
/// </summary>
public class BranchFlushTests
{
    private sealed class FlushEntity
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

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

    private sealed class IdentityTransform : IRowTransform<int, FlushEntity>
    {
        public FlushEntity Map(int row, in RowContext ctx) => new() { Id = row, Name = $"Row{row}" };
    }

    /// <summary>Records each WriteAsync batch as the list of row Ids it received, and optionally logs
    /// "insert" to a shared call log so cross-kind ordering can be asserted.</summary>
    private sealed class RecordingSink(List<string>? log = null) : IBulkSink<FlushEntity>
    {
        public List<List<int>> Batches { get; } = [];

        public async Task<long> WriteAsync(IUnitOfWork uow, IAsyncEnumerable<FlushEntity> rows, CancellationToken ct)
        {
            var ids = new List<int>();
            await foreach (var row in rows.WithCancellation(ct))
                ids.Add(row.Id);

            Batches.Add(ids);
            log?.Add("insert");
            return ids.Count;
        }
    }

    /// <summary>Delegates everything to a FakeUnitOfWork, and records each per-row command into a shared
    /// log so it can be ordered against inserts.</summary>
    private sealed class OrderedUnitOfWork(FakeUnitOfWork inner, List<string> log) : IUnitOfWork
    {
    public Task SavepointAsync(string name, CancellationToken ct) => Task.CompletedTask;
    public Task RollbackToSavepointAsync(string name, CancellationToken ct) => Task.CompletedTask;
        public DbContext Context => inner.Context;
        public bool HasActiveTransaction => inner.HasActiveTransaction;
        public Task BeginAsync(IsolationLevel level, CancellationToken ct) => inner.BeginAsync(level, ct);
        public Task<int> ExecuteSqlAsync(string sql, CancellationToken ct) => inner.ExecuteSqlAsync(sql, ct);

        public Task<int> ExecuteSqlAsync(string sql, object?[] parameters, CancellationToken ct)
        {
            log.Add("command");
            return inner.ExecuteSqlAsync(sql, parameters, ct);
        }

        public async Task<IPreparedSql> PrepareAsync(string sqlTemplate, int parameterCount, CancellationToken ct) =>
            new LoggingPreparedSql(await inner.PrepareAsync(sqlTemplate, parameterCount, ct), log);

        private sealed class LoggingPreparedSql(IPreparedSql inner, List<string> log) : IPreparedSql
        {
            public Task<int> ExecuteAsync(object?[] values, CancellationToken ct)
            {
                log.Add("command");
                return inner.ExecuteAsync(values, ct);
            }
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
        public Task<long> BulkInsertAsync(string destinationTable, DbDataReader reader,
            IReadOnlyList<BulkColumnMapping> columnMappings, BulkCopyOptions options, CancellationToken ct) =>
            inner.BulkInsertAsync(destinationTable, reader, columnMappings, options, ct);

        public Task<int> ExecuteSqlWithoutTransactionAsync(string sql, CancellationToken ct) =>
            inner.ExecuteSqlWithoutTransactionAsync(sql, ct);

        public Task<string> GetBindTokenAsync(CancellationToken ct) => inner.GetBindTokenAsync(ct);
        public Task CommitAsync(CancellationToken ct) => inner.CommitAsync(ct);
        public Task RollbackAsync(CancellationToken ct) => inner.RollbackAsync(ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private static readonly LoadContext Load = new(Guid.NewGuid(), DateTime.UtcNow, "TestPackage");

    private static ConditionalSplitBranch<int, FlushEntity> MakeBranch(string name, RecordingSink sink) =>
        new(name, new IdentityTransform(), sink);

    private sealed class FixedRouter(int index) : IRowRouter<int>
    {
        public int SelectBranch(int row, in RowContext ctx) => index;
    }

    [Fact]
    public async Task ConditionalSplit_FlushesInChunks()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var sink = new RecordingSink();
        var step = new ConditionalSplitStep<int>(
            "CS_Test", new FakeRowSource([1, 2, 3, 4, 5, 6, 7, 8, 9, 10]), new FixedRouter(0),
            new List<IConditionalSplitBranch<int>> { MakeBranch("Branch0", sink) },
            NullLogger<ConditionalSplitStep<int>>.Instance,
            flushThreshold: 3);

        var result = await step.RunAsync(uow, Load, CancellationToken.None);

        Assert.Equal([3, 3, 3, 1], sink.Batches.Select(b => b.Count));
        var allIds = sink.Batches.SelectMany(b => b).ToList();
        Assert.Equal(10, allIds.Count);
        Assert.Equal(10, allIds.Distinct().Count());
        Assert.Equal(10, result.RowsWritten);
    }

    [Fact]
    public async Task Multicast_FlushesEachBranchIndependently()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var sinkA = new RecordingSink();
        var sinkB = new RecordingSink();
        var step = new MulticastStep<int>(
            "MC_Test", new FakeRowSource([1, 2, 3, 4, 5, 6, 7, 8, 9, 10]),
            new List<IConditionalSplitBranch<int>> { MakeBranch("BranchA", sinkA), MakeBranch("BranchB", sinkB) },
            NullLogger<MulticastStep<int>>.Instance,
            flushThreshold: 4);

        await step.RunAsync(uow, Load, CancellationToken.None);

        Assert.Equal([4, 4, 2], sinkA.Batches.Select(b => b.Count));
        Assert.Equal([4, 4, 2], sinkB.Batches.Select(b => b.Count));
    }

    [Fact]
    public async Task Scd_ExecutesCommandsBeforeInsertsPerChunk()
    {
        // A Historical branch (command, then insert) is the one real shape that has both. Its
        // BufferedCount sums commands and sink rows, so with threshold 2 each routed row reaches the
        // threshold on its own and produces a command-then-insert pair, in that order.
        await using var context = new TestDbContext();
        var fake = new FakeUnitOfWork(context);
        var log = new List<string>();
        var uow = new OrderedUnitOfWork(fake, log);
        var sink = new RecordingSink(log);
        var branches = new ScdBranches<int>
        {
            HistoricalAttributeInserts = new ScdBranch<int>(
                "Historical", MakeBranch("Historical", sink),
                commandSql: "UPDATE dbo.Dim SET EndDate = ? WHERE EmpId = ?",
                commandParameters: row => [row]),
        };
        var reference = new Dictionary<int, object?[]>
        {
            [1] = ["Old"], [2] = ["Old"], [3] = ["Old"], [4] = ["Old"],
        };
        var step = new SlowlyChangingDimensionStep<int, int>(
            "SCD_Test", new FakeRowSource([1, 2, 3, 4]),
            _ => Task.FromResult(reference),
            row => row, row => ["New"],
            new ScdClassifier([ScdColumnRole.Historical], failOnFixedAttributeChange: false, updateChangingAttributeHistory: false),
            branches,
            NullLogger<SlowlyChangingDimensionStep<int, int>>.Instance,
            flushThreshold: 2);

        await step.RunAsync(uow, Load, CancellationToken.None);

        Assert.Equal(["command", "insert", "command", "insert", "command", "insert", "command", "insert"], log);
        Assert.Equal([1, 1, 1, 1], sink.Batches.Select(b => b.Count));
    }

    [Fact]
    public async Task FlatFileBulkSink_SecondWriteAppends_NoSecondHeader()
    {
        var dir = Path.Combine(Path.GetTempPath(), "etl-branchflush-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "out.txt");
        try
        {
            await using var context = new TestDbContext();
            var uow = new FakeUnitOfWork(context);
            var columns = new List<FlatFileColumnFormat>
            {
                new("Id", null, "|"),
                new("Name", null, "\n"),
            };
            var logger = NullLogger<FlatFileBulkSink<FlushEntity>>.Instance;

            var first = new FlatFileBulkSink<FlushEntity>(path, overwrite: true, headerLine: "Id|Name\n", columns, logger);
            await first.WriteAsync(uow, ToAsync([new FlushEntity { Id = 1, Name = "Row1" }, new FlushEntity { Id = 2, Name = "Row2" }]), CancellationToken.None);

            // The same instance, a second time: must append, and must not write the header again.
            await first.WriteAsync(uow, ToAsync([new FlushEntity { Id = 3, Name = "Row3" }, new FlushEntity { Id = 4, Name = "Row4" }]), CancellationToken.None);

            var text = File.ReadAllText(path);
            Assert.Equal("Id|Name\n1|Row1\n2|Row2\n3|Row3\n4|Row4\n", text);
            Assert.Equal(1, CountOccurrences(text, "Id|Name"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task FlushThresholdDefault_Is100000()
    {
        // Pins the default itself, not just its behaviour: a 5-row load with the default threshold
        // must flush exactly once, at the end.
        var defaultThreshold = typeof(ConditionalSplitStep<int>).GetConstructors().Single()
            .GetParameters().Single(p => p.Name == "flushThreshold").DefaultValue;
        Assert.Equal(100_000, defaultThreshold);

        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var sink = new RecordingSink();
        var step = new ConditionalSplitStep<int>(
            "CS_Default", new FakeRowSource([1, 2, 3, 4, 5]), new FixedRouter(0),
            new List<IConditionalSplitBranch<int>> { MakeBranch("Branch0", sink) },
            NullLogger<ConditionalSplitStep<int>>.Instance);

        await step.RunAsync(uow, Load, CancellationToken.None);

        Assert.Single(sink.Batches);
        Assert.Equal(5, sink.Batches[0].Count);
    }

    private static async IAsyncEnumerable<T> ToAsync<T>(IEnumerable<T> items)
    {
        foreach (var item in items)
        {
            yield return item;
            await Task.Yield();
        }
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
