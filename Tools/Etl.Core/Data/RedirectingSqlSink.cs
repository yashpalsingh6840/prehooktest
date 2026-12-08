using System.Data.Common;
using Etl.Core.Abstractions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Etl.Core.Data;

/// <summary>
/// An OLE DB Destination configured <c>ErrorRowDisposition=RedirectRow</c>: a row that fails to
/// insert doesn't abort the load -- it's mapped and sent to a second, caller-supplied sink instead,
/// while every other row lands normally.
/// </summary>
/// <remarks>
/// Rows go in chunks of <paramref name="chunkSize"/>, each bulk-inserted under a savepoint. A chunk
/// that fails is rolled back to its savepoint and replayed row by row through a prepared statement,
/// so only the genuinely bad rows are redirected and the rest of the chunk still lands. Batching is
/// what makes the common case fast; the per-row replay only runs for chunks that actually contain a
/// failure. Savepoints require an active transaction, which a load step always has (see
/// <see cref="IUnitOfWork.BulkInsertAsync"/>).
///
/// Catches <see cref="DbException"/> (not just <c>SqlException</c>) so this is unit-testable without
/// a real database. On the redirected row, <c>ErrorCode</c> is filled from
/// <see cref="SqlException.Number"/> when available (SSIS's own OLE DB HRESULT has no equivalent
/// here); <c>ErrorColumn</c> is left to the caller's <c>mapToError</c> delegate. If the error sink's
/// own write throws, that propagates and aborts the run -- there's no second level of redirect.
/// Only the first 10 redirected rows are logged; the rest are counted and summarized at the end.
/// </remarks>
public sealed class RedirectingSqlSink<TEntity, TErrorEntity>(
    IBulkSink<TErrorEntity> errorSink,
    Func<TEntity, DbException, TErrorEntity> mapToError,
    ILogger<RedirectingSqlSink<TEntity, TErrorEntity>> logger,
    int chunkSize = 10_000,
    IOptions<BulkCopyOptions>? bulkOptions = null) : IBulkSink<TEntity>
    where TEntity : class
    where TErrorEntity : class
{
    private const int MaxLoggedRedirects = 10;

    private readonly BulkCopyOptions _bulk = (bulkOptions ?? Options.Create(new BulkCopyOptions())).Value;

    /// <summary>The same options with one batch per bulk copy; used when there is no transaction to savepoint.</summary>
    private BulkCopyOptions? _singleBatch;
    private BulkCopyOptions _bulkSingleBatch => _singleBatch ??= new BulkCopyOptions
    {
        UseTableLock = _bulk.UseTableLock,
        CheckConstraints = _bulk.CheckConstraints,
        BatchSize = 0,
        TimeoutSeconds = _bulk.TimeoutSeconds,
        KeepIdentity = _bulk.KeepIdentity,
        KeepNulls = _bulk.KeepNulls,
        FireTriggers = _bulk.FireTriggers,
        NotifyAfter = _bulk.NotifyAfter,
    };

    public async Task<long> WriteAsync(IUnitOfWork uow, IAsyncEnumerable<TEntity> rows, CancellationToken ct)
    {
        var map = EntityTableMap.For(uow.Context, typeof(TEntity));
        var mappings = map.Columns
            .Select(c => new BulkColumnMapping(c.PropertyName, c.ColumnName))
            .ToArray();
        var insertSql = BuildInsertSql(map);

        long written = 0;
        var redirected = 0;
        var chunkNo = 0;
        List<TErrorEntity>? errorRows = null;
        var chunk = new List<TEntity>(chunkSize);

        async Task FlushChunkAsync()
        {
            if (chunk.Count == 0) return;

            // WholePackage mode: a savepoint lets a failed chunk be undone inside the open transaction.
            // PerTask mode has no transaction, so no savepoint exists; the chunk is instead sent as ONE
            // bulk batch (BatchSize 0), which the server applies atomically -- a failure leaves no partial
            // rows, so the row-by-row replay below cannot duplicate anything.
            var hasTx = uow.HasActiveTransaction;
            var savepoint = $"redir{++chunkNo}";
            if (hasTx) await uow.SavepointAsync(savepoint, ct);
            try
            {
                await using var reader = new ObjectDataReader<TEntity>(ToChunkAsync(chunk), map.Columns, ct);
                written += await uow.BulkInsertAsync(map.QuotedName, reader, mappings, hasTx ? _bulk : _bulkSingleBatch, ct);
            }
            catch (Exception ex) when (ex is DbException or InvalidOperationException)
            {
                if (hasTx) await uow.RollbackToSavepointAsync(savepoint, ct);

                await using var prepared = await uow.PrepareAsync(insertSql, map.Columns.Count, ct);
                foreach (var entity in chunk)
                {
                    try
                    {
                        written += await prepared.ExecuteAsync(map.Columns.Select(c => c.GetValue(entity)).ToArray(), ct);
                    }
                    catch (DbException rowEx)
                    {
                        if (++redirected <= MaxLoggedRedirects)
                            logger.LogWarning(rowEx, "{Table}: row redirected ({Message})", map.Table, rowEx.Message);
                        (errorRows ??= []).Add(mapToError(entity, rowEx));
                    }
                }
            }
            chunk.Clear();
        }

        await foreach (var entity in rows.WithCancellation(ct))
        {
            chunk.Add(entity);
            if (chunk.Count >= chunkSize) await FlushChunkAsync();
        }
        await FlushChunkAsync();

        if (errorRows is { Count: > 0 })
        {
            await errorSink.WriteAsync(uow, ToAsyncEnumerable(errorRows), ct);
        }

        logger.LogInformation("{Table}: batched insert complete, {Rows:N0} row(s), {Errors:N0} redirected",
            map.Table, written, redirected);
        return written;
    }

    /// <summary>Built once per call, not per row. Columns are name-based, never ordinal.</summary>
    private static string BuildInsertSql(EntityTableMap map)
    {
        var columnList = string.Join(", ", map.Columns.Select(c => $"[{c.ColumnName}]"));
        var placeholders = string.Join(", ", map.Columns.Select((_, i) => $"{{{i}}}"));
        return $"INSERT INTO {map.QuotedName} ({columnList}) VALUES ({placeholders})";
    }

    private static async IAsyncEnumerable<TEntity> ToChunkAsync(List<TEntity> chunk)
    {
        foreach (var entity in chunk)
            yield return entity;

        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<TErrorEntity> ToAsyncEnumerable(List<TErrorEntity> rows)
    {
        foreach (var row in rows)
            yield return row;

        await Task.CompletedTask;
    }
}

/// <summary>Extracts <see cref="SqlException.Number"/> for a generated <c>mapToError</c> delegate's
/// own <c>ErrorCode</c>, so every generated error-map uses the same tested rule.</summary>
public static class DbExceptionErrorCode
{
    public static int Resolve(DbException ex) => ex is SqlException sqlEx ? sqlEx.Number : -1;
}
