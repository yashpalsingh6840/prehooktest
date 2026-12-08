using System.Data.Common;
using Etl.Core.Data;
using Microsoft.Extensions.Logging;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;

namespace Etl.Core.Tests.Data;

/// <summary>A constructible stand-in for a real ADO.NET provider exception -- DbException's own
/// constructors are protected specifically so a provider builds it, not a caller, which is exactly
/// what makes it otherwise impossible to inject in a unit test with no real database. RedirectingSqlSink
/// deliberately catches the base DbException (not SqlException specifically) for this reason.</summary>
public sealed class FakeDbException(string message) : DbException(message);

public class RedirectingSqlSinkTests
{
    private static async IAsyncEnumerable<TestEntity> Rows(params TestEntity[] entities)
    {
        foreach (var entity in entities)
        {
            yield return entity;
            await Task.Yield();
        }
    }

    private static RedirectingSqlSink<TestEntity, TestErrorEntity> MakeSink(IBulkSinkSpy? errorSink = null) =>
        new(errorSink ?? new IBulkSinkSpy(),
            (failed, ex) => new TestErrorEntity { Id = failed.Id, Name = failed.Name, ErrorCode = -1 },
            NullLogger<RedirectingSqlSink<TestEntity, TestErrorEntity>>.Instance);

    [Fact]
    public async Task WriteAsync_InsertsEveryRow_WhenNothingFails()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var sink = MakeSink();

        var written = await sink.WriteAsync(uow, Rows(
            new TestEntity { Id = 1, Name = "Alice" },
            new TestEntity { Id = 2, Name = "Bob" }), CancellationToken.None);

        Assert.Equal(2, written);
        Assert.Empty(uow.ExecutedParameterizedSql); // a clean chunk is one batched SqlBulkCopy, never per-row
        Assert.Single(uow.BulkInserts);
    }

    [Fact]
    public async Task WriteAsync_RedirectsOnlyTheFailingRow_AndStillWritesTheRest()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context)
        {
            // "Bob" (the 2nd positional value, matching EntityTableMap's own column order Id,Name)
            // is the one that fails to insert.
            BulkInsertRejects = row => row.Contains("Bob"),
            ParameterizedSqlFailure = values => values.Contains("Bob") ? new FakeDbException("duplicate key") : null,
        };
        var errorSink = new IBulkSinkSpy();
        var sink = MakeSink(errorSink);

        var written = await sink.WriteAsync(uow, Rows(
            new TestEntity { Id = 1, Name = "Alice" },
            new TestEntity { Id = 2, Name = "Bob" },
            new TestEntity { Id = 3, Name = "Carol" }), CancellationToken.None);

        Assert.Equal(2, written); // Alice + Carol
        Assert.Equal(2, uow.ExecutedParameterizedSql.Count); // the failed row's own INSERT still counts as an attempt
        var redirected = Assert.Single(errorSink.Written);
        Assert.Equal("Bob", redirected.Name);
    }

    [Fact]
    public async Task WriteAsync_NeverCallsTheErrorSink_WhenNothingFails()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var errorSink = new IBulkSinkSpy();
        var sink = MakeSink(errorSink);

        await sink.WriteAsync(uow, Rows(new TestEntity { Id = 1, Name = "Alice" }), CancellationToken.None);

        Assert.False(errorSink.WriteAsyncCalled);
    }

    [Fact]
    public async Task WriteAsync_PropagatesTheErrorSinksOwnFailure_NotASecondRedirect()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context)
        {
            BulkInsertRejects = row => row.Contains("Bob"),
            ParameterizedSqlFailure = values => values.Contains("Bob") ? new FakeDbException("duplicate key") : null,
        };
        var errorSink = new IBulkSinkSpy { ThrowOnWrite = new InvalidOperationException("error table itself is unreachable") };
        var sink = MakeSink(errorSink);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sink.WriteAsync(uow, Rows(
            new TestEntity { Id = 1, Name = "Bob" }), CancellationToken.None));
    }

    private static TestEntity[] Numbered(int count) =>
        Enumerable.Range(1, count).Select(i => new TestEntity { Id = i, Name = $"Row{i}" }).ToArray();

    private static RedirectingSqlSink<TestEntity, TestErrorEntity> MakeChunkedSink(
        IBulkSinkSpy errorSink, int chunkSize, ILogger<RedirectingSqlSink<TestEntity, TestErrorEntity>>? logger = null) =>
        new(errorSink,
            (failed, ex) => new TestErrorEntity { Id = failed.Id, Name = failed.Name, ErrorCode = -1 },
            logger ?? NullLogger<RedirectingSqlSink<TestEntity, TestErrorEntity>>.Instance,
            chunkSize: chunkSize);

    [Fact]
    public async Task WriteAsync_RedirectsOnlyThePoisonedRow_AcrossChunks()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context)
        {
            BulkInsertRejects = row => row.Contains("Row13"),
            ParameterizedSqlFailure = values => values.Contains("Row13") ? new FakeDbException("duplicate key") : null,
        };
        var errorSink = new IBulkSinkSpy();
        var sink = MakeChunkedSink(errorSink, chunkSize: 10);
        await uow.BeginAsync(System.Data.IsolationLevel.ReadCommitted, CancellationToken.None);

        var written = await sink.WriteAsync(uow, Rows(Numbered(25)), CancellationToken.None);

        Assert.Equal(24, written);
        Assert.Equal(3, uow.BulkInsertAttempts);
        Assert.Equal(new long[] { 10, 5 }, uow.BulkInserts.Select(b => b.RowsWritten).ToArray());
        Assert.Equal(new[] { "save redir1", "save redir2", "rollback redir2", "save redir3" }, uow.SavepointCalls);
        Assert.Equal(10, uow.PreparedExecutions);
        Assert.Equal("Row13", Assert.Single(errorSink.Written).Name);
    }

    [Fact]
    public async Task WriteAsync_UsesNoPreparedExecution_WhenNoChunkFails()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var sink = MakeChunkedSink(new IBulkSinkSpy(), chunkSize: 10);
        await uow.BeginAsync(System.Data.IsolationLevel.ReadCommitted, CancellationToken.None);

        var written = await sink.WriteAsync(uow, Rows(Numbered(3)), CancellationToken.None);

        Assert.Equal(3, written);
        Assert.Equal(0, uow.PreparedExecutions);
        Assert.Equal(new[] { "save redir1" }, uow.SavepointCalls);
        Assert.Single(uow.BulkInserts);
    }

    // PerTask mode: no transaction is open, so a savepoint cannot exist (the real UnitOfWork throws).
    // The sink must skip savepoints, send each chunk as ONE bulk batch (atomic server-side), and still
    // redirect only the failing row.
    [Fact]
    public async Task WriteAsync_PerTaskMode_UsesNoSavepoints_AndASingleBatchPerChunk()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context)
        {
            BulkInsertRejects = row => row.Contains("Row13"),
            ParameterizedSqlFailure = values => values.Contains("Row13") ? new FakeDbException("duplicate key") : null,
        };
        Assert.False(uow.HasActiveTransaction);
        var errorSink = new IBulkSinkSpy();
        var logger = NullLogger<RedirectingSqlSink<TestEntity, TestErrorEntity>>.Instance;
        var sink = new RedirectingSqlSink<TestEntity, TestErrorEntity>(
            errorSink, (f, _) => new TestErrorEntity { Id = f.Id, Name = f.Name, ErrorCode = -1 }, logger,
            chunkSize: 10,
            bulkOptions: Microsoft.Extensions.Options.Options.Create(new BulkCopyOptions { BatchSize = 1000 }));

        var written = await sink.WriteAsync(uow, Rows(Numbered(25)), CancellationToken.None);

        Assert.Equal(24, written);
        Assert.Empty(uow.SavepointCalls);
        Assert.All(uow.BulkInsertBatchSizes, b => Assert.Equal(0, b));
        Assert.Equal("Row13", Assert.Single(errorSink.Written).Name);
    }

    [Fact]
    public async Task WriteAsync_LogsOnlyTheFirstTenRedirects_ButRedirectsAllFifteen()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context)
        {
            BulkInsertRejects = _ => true,
            ParameterizedSqlFailure = _ => new FakeDbException("duplicate key"),
        };
        var errorSink = new IBulkSinkSpy();
        var logger = new CapturingLogger<RedirectingSqlSink<TestEntity, TestErrorEntity>>();
        var sink = MakeChunkedSink(errorSink, chunkSize: 10000, logger);

        var written = await sink.WriteAsync(uow, Rows(Numbered(15)), CancellationToken.None);

        Assert.Equal(0, written);
        Assert.Equal(15, errorSink.Written.Count);
        Assert.Equal(10, logger.Levels.Count(l => l == LogLevel.Warning));
    }

    /// <summary>Keeps every log level it is asked for, so a test can count warnings exactly.</summary>
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<LogLevel> Levels { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }
}

/// <summary>Records what it was asked to write instead of touching a real destination -- the same
/// role FakeUnitOfWork plays for IUnitOfWork, just for the error sink RedirectingSqlSink delegates
/// to.</summary>
public sealed class IBulkSinkSpy : Etl.Core.Abstractions.IBulkSink<TestErrorEntity>
{
    public List<TestErrorEntity> Written { get; } = [];
    public bool WriteAsyncCalled { get; private set; }
    public Exception? ThrowOnWrite { get; set; }

    public async Task<long> WriteAsync(Etl.Core.Abstractions.IUnitOfWork uow, IAsyncEnumerable<TestErrorEntity> rows, CancellationToken ct)
    {
        WriteAsyncCalled = true;
        if (ThrowOnWrite is { } ex) throw ex;

        long count = 0;
        await foreach (var row in rows.WithCancellation(ct))
        {
            Written.Add(row);
            count++;
        }
        return count;
    }
}



