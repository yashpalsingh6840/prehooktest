using System.Data;
using System.Data.Common;
using Etl.Core.Abstractions;
using Etl.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace Etl.Core.Tests.TestDoubles;

/// <summary>
/// A fake IUnitOfWork with no database behind it at all -- BeginAsync/CommitAsync/RollbackAsync
/// just flip flags, and BulkInsertAsync drains the reader and records what it was called with
/// instead of touching SqlBulkCopy. This is the whole point of moving Connection/Transaction out
/// of IUnitOfWork: SqlBulkSink and every ILoadTask step can be exercised against this, with no
/// SQL Server anywhere in the test run.
/// </summary>
public sealed class FakeUnitOfWork(DbContext context) : IUnitOfWork
{
    public DbContext Context { get; } = context;

    public bool BeginCalled { get; private set; }
    public bool CommitCalled { get; private set; }
    public bool RollbackCalled { get; private set; }
    public bool HasActiveTransaction { get; private set; }
    public List<string> ExecutedSql { get; } = [];
    public List<ParameterizedSqlCall> ExecutedParameterizedSql { get; } = [];
    public List<string> ExecutedSqlWithoutTransaction { get; } = [];

    /// <summary>When set, a without-transaction statement containing this text throws -- so a
    /// handler failing in isolation can be tested without a database.</summary>
    public string? ThrowOnSqlWithoutTransactionContaining { get; set; }

    public List<BulkInsertCall> BulkInserts { get; } = [];

    /// <summary>The BatchSize each BulkInsertAsync attempt was called with, in order.</summary>
    public List<int> BulkInsertBatchSizes { get; } = [];

    /// <summary>Every BulkInsertAsync call, including ones that failed.</summary>
    public int BulkInsertAttempts { get; private set; }

    /// <summary>When set, a bulk insert whose row values satisfy this throws InvalidOperationException
    /// before anything is recorded -- the way a real SqlBulkCopy fails a whole batch on one bad row.</summary>
    public Func<object[], bool>? BulkInsertRejects { get; set; }

    /// <summary>Every SavepointAsync ("save NAME") and RollbackToSavepointAsync ("rollback NAME") call, in order.</summary>
    public List<string> SavepointCalls { get; } = [];

    /// <summary>Count of executions through a prepared statement (the per-row replay path).</summary>
    public int PreparedExecutions { get; private set; }

    public Task SavepointAsync(string name, CancellationToken ct)
    {
        SavepointCalls.Add($"save {name}");
        return Task.CompletedTask;
    }

    public Task RollbackToSavepointAsync(string name, CancellationToken ct)
    {
        SavepointCalls.Add($"rollback {name}");
        return Task.CompletedTask;
    }

    public Task BeginAsync(IsolationLevel level, CancellationToken ct)
    {
        BeginCalled = true;
        HasActiveTransaction = true;
        return Task.CompletedTask;
    }

    public Task<int> ExecuteSqlAsync(string sql, CancellationToken ct)
    {
        ExecutedSql.Add(sql);
        return Task.FromResult(0);
    }

    /// <summary>When set, a parameterized call is passed to this first -- a non-null result is
    /// thrown instead of recording/succeeding, so a row-by-row sink's own per-row failure/redirect
    /// path (RedirectingSqlSink) can be exercised with no real database at all.</summary>
    public Func<object?[], DbException?>? ParameterizedSqlFailure { get; set; }

    public Task<int> ExecuteSqlAsync(string sql, object?[] parameters, CancellationToken ct)
    {
        if (ParameterizedSqlFailure?.Invoke(parameters) is { } failure) throw failure;

        ExecutedParameterizedSql.Add(new ParameterizedSqlCall(sql, parameters));
        return Task.FromResult(1);
    }

    public Task<IPreparedSql> PrepareAsync(string sqlTemplate, int parameterCount, CancellationToken ct) =>
        Task.FromResult<IPreparedSql>(new FakePreparedSql(this, sqlTemplate));

    private sealed class FakePreparedSql(FakeUnitOfWork owner, string sql) : IPreparedSql
    {
        public Task<int> ExecuteAsync(object?[] values, CancellationToken ct)
        {
            owner.PreparedExecutions++;
            return owner.ExecuteSqlAsync(sql, values, ct);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    public async Task<long> BulkInsertAsync(
        string destinationTable,
        DbDataReader reader,
        IReadOnlyList<BulkColumnMapping> columnMappings,
        BulkCopyOptions options,
        CancellationToken ct)
    {
        BulkInsertAttempts++;
        BulkInsertBatchSizes.Add(options.BatchSize);
        long rowsWritten = 0;
        while (await reader.ReadAsync(ct))
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            if (BulkInsertRejects?.Invoke(row) == true)
                throw new InvalidOperationException("fake bulk rejection: a row in this batch violates a constraint");
            rowsWritten++;
        }

        BulkInserts.Add(new BulkInsertCall(destinationTable, columnMappings, rowsWritten));
        return rowsWritten;
    }

    /// <summary>
    /// Mirrors the real UnitOfWork's own precondition rather than just recording the call -- that
    /// is what lets a test prove a failure handler runs AFTER the rollback with no database
    /// involved. A handler that ran first would silently be rolled back in production, so the
    /// ordering is the behaviour worth pinning, not an implementation detail.
    /// </summary>
    public Task<int> ExecuteSqlWithoutTransactionAsync(string sql, CancellationToken ct)
    {
        if (!RollbackCalled)
            throw new InvalidOperationException(
                "ExecuteSqlWithoutTransactionAsync was called before RollbackAsync.");

        ExecutedSqlWithoutTransaction.Add(sql);

        if (ThrowOnSqlWithoutTransactionContaining is { } marker && sql.Contains(marker))
            throw new InvalidOperationException($"fake failure for SQL containing '{marker}'");

        return Task.FromResult(1);
    }

    public int BindTokensIssued { get; private set; }
    private string? _bindToken;

    /// <summary>Mirrors the real UnitOfWork's own caching -- a fake, plainly-not-a-real-SQL-Server
    /// value the first time, then that same value on every later call, with NO further increment
    /// to <see cref="BindTokensIssued"/>. Caching is the behaviour worth pinning here: it is what
    /// makes a step's own lazy call safe, since the real one must never be the first fetch (a
    /// generated Program.cs pre-fetches it once, right after the transaction begins, precisely so
    /// every later step's own lazy call is a cache hit).</summary>
    public Task<string> GetBindTokenAsync(CancellationToken ct)
    {
        if (_bindToken is not null) return Task.FromResult(_bindToken);

        BindTokensIssued++;
        _bindToken = "fake-bind-token";
        return Task.FromResult(_bindToken);
    }

    public Task CommitAsync(CancellationToken ct)
    {
        CommitCalled = true;
        HasActiveTransaction = false;
        return Task.CompletedTask;
    }

    public Task RollbackAsync(CancellationToken ct)
    {
        RollbackCalled = true;
        HasActiveTransaction = false;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed record BulkInsertCall(string DestinationTable, IReadOnlyList<BulkColumnMapping> ColumnMappings, long RowsWritten);

public sealed record ParameterizedSqlCall(string Sql, object?[] Parameters);

