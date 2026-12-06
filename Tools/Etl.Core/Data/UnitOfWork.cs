using System.Data;
using System.Data.Common;
using Etl.Core.Abstractions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Etl.Core.Data;

/// <summary>
/// The one IUnitOfWork implementation. Pulls the live SqlConnection and SqlTransaction out of
/// EF Core's own DbContext so a SqlBulkCopy sink can enlist in the exact same transaction as the
/// TRUNCATE -- otherwise the truncate and the bulk insert land on different connections/transactions
/// and atomicity is lost. Connection/Transaction are private: IUnitOfWork itself never exposes
/// them (see that interface's remarks), so this class is the only place ADO.NET types are visible.
/// </summary>
public sealed class UnitOfWork(
    DbContext context,
    ISqlBulkCopyFactory bulkCopyFactory,
    ILogger<UnitOfWork> logger) : IUnitOfWork
{
    private IDbContextTransaction? _tx;
    private string? _bindToken;

    public DbContext Context => context;

    public bool HasActiveTransaction => _tx is not null;

    /// <summary>
    /// PerTask-mode bulk-copy routing (P1.8). With an active transaction the copy enlists in it. Without one,
    /// a positive batch size runs SqlBulkCopy's own internal transaction per batch (SSIS-like commit size),
    /// and a zero batch size runs the whole copy as one batch.
    /// </summary>
    internal static (SqlBulkCopyOptions Extra, bool PassTransaction) ResolveTransactionForBulk(bool hasTx, int batchSize) =>
        hasTx ? (SqlBulkCopyOptions.Default, true)
              : (batchSize > 0 ? SqlBulkCopyOptions.UseInternalTransaction : SqlBulkCopyOptions.Default, false);

    private SqlConnection Connection =>
        context.Database.GetDbConnection() as SqlConnection
        ?? throw new InvalidOperationException(
            "Etl.Core requires Microsoft.Data.SqlClient. The DbContext's connection is " +
            $"'{context.Database.GetDbConnection().GetType().AssemblyQualifiedName}' -- " +
            "check for a System.Data.SqlClient reference or a mismatched SqlClient version.");

    private SqlTransaction? Transaction =>
        _tx?.GetDbTransaction() as SqlTransaction;

    public async Task BeginAsync(IsolationLevel level, CancellationToken ct)
    {
        if (_tx is not null)
            throw new InvalidOperationException("A transaction is already active on this UnitOfWork.");

        // BeginTransactionAsync opens the connection and pins it open for the transaction's
        // lifetime -- every subsequent EF command AND the bulk copy run on this one connection.
        _tx = await context.Database.BeginTransactionAsync(level, ct);

        logger.LogDebug("Transaction {TransactionId} started ({IsolationLevel}) on {Server}/{Database}",
            _tx.TransactionId, level, Connection.DataSource, Connection.Database);
    }

    public Task<int> ExecuteSqlAsync(string sql, CancellationToken ct) =>
        context.Database.ExecuteSqlRawAsync(sql, ct);

    public Task<int> ExecuteSqlAsync(string sql, object?[] parameters, CancellationToken ct) =>
        context.Database.ExecuteSqlRawAsync(sql, parameters.Select(p => p ?? DBNull.Value), ct);

    /// <summary>Converts EF's "{0}" placeholders to the named @p0, @p1, ... ADO.NET form a prepared command needs.</summary>
    internal static string ToNamedParameters(string template) =>
        System.Text.RegularExpressions.Regex.Replace(template, @"\{(\d+)\}", "@p$1");

    /// <summary>Highest "{n}" placeholder in the template, plus one; zero when there are none.</summary>
    internal static int CountPlaceholders(string template) =>
        System.Text.RegularExpressions.Regex.Matches(template, @"\{(\d+)\}")
            .Select(m => int.Parse(m.Groups[1].Value))
            .DefaultIfEmpty(-1)
            .Max() + 1;

    public Task<IPreparedSql> PrepareAsync(string sqlTemplate, int parameterCount, CancellationToken ct)
    {
        var command = Connection.CreateCommand();
        command.Transaction = Transaction;            // null in PerTask mode is fine
        command.CommandText = ToNamedParameters(sqlTemplate);
        for (var i = 0; i < parameterCount; i++) command.Parameters.Add(new SqlParameter($"@p{i}", DBNull.Value));
        return Task.FromResult<IPreparedSql>(new PreparedSql(command));
    }

    // Deliberately NOT SqlCommand.PrepareAsync: SqlClient rejects Prepare while any parameter lacks an explicitly
    // set type, and these parameters are only typed by the first value bound -- after Prepare would run. Measured
    // against a live SQL Server ("requires all parameters to have an explicitly set type"). The reused command
    // still avoids per-row command construction, which is the cost that matters for a per-row statement.
    private sealed class PreparedSql(SqlCommand command) : IPreparedSql
    {
        public async Task<int> ExecuteAsync(object?[] values, CancellationToken ct)
        {
            for (var i = 0; i < values.Length; i++) command.Parameters[i].Value = values[i] ?? DBNull.Value;
            return await command.ExecuteNonQueryAsync(ct);
        }
        public ValueTask DisposeAsync() => command.DisposeAsync();
    }

    public async Task<long> BulkInsertAsync(
        string destinationTable,
        DbDataReader reader,
        IReadOnlyList<BulkColumnMapping> columnMappings,
        BulkCopyOptions options,
        CancellationToken ct)
    {
        var (extra, passTx) = ResolveTransactionForBulk(Transaction is not null, options.BatchSize);

        // SqlBulkCopyOptions.Default (== None) is the faithful mapping of the source .dtsx files:
        //   FastLoadKeepNulls    = false -> do not set KeepNulls
        //   FastLoadKeepIdentity = false -> do not set KeepIdentity
        //   FastLoadOptions      = ""    -> do not set CheckConstraints / FireTriggers
        // UseInternalTransaction must NEVER be set -- SqlBulkCopy throws when combined with
        // an external transaction, which is exactly what we're passing.
        var bulkOptions = ToSqlBulkCopyOptions(options) | extra;

        // PerTask mode: no BeginAsync opened the connection, so open it here.
        if (Connection.State != ConnectionState.Open) await Connection.OpenAsync(ct);
        await using var bulk = bulkCopyFactory.Create(Connection, bulkOptions, passTx ? Transaction : null);
        bulk.DestinationTableName = destinationTable;
        bulk.BatchSize = options.BatchSize;
        bulk.BulkCopyTimeout = options.TimeoutSeconds;
        bulk.EnableStreaming = true;
        bulk.NotifyAfter = options.NotifyAfter;

        foreach (var mapping in columnMappings)
            bulk.AddColumnMapping(mapping.SourcePropertyName, mapping.DestinationColumnName);

        bulk.SqlRowsCopied += (_, e) =>
            logger.LogInformation("{Table}: {Rows:N0} rows copied", destinationTable, e.RowsCopied);

        await bulk.WriteToServerAsync(reader, ct);
        return bulk.RowsCopied;
    }

    /// <summary>
    /// Maps the .dtsx fast-load flags onto SqlBulkCopyOptions. Kept internal and static so it can be
    /// unit-tested without a live transaction (see UnitOfWorkBulkOptionsTests).
    /// </summary>
    internal static SqlBulkCopyOptions ToSqlBulkCopyOptions(BulkCopyOptions options)
    {
        // SqlBulkCopyOptions.Default (== None) is the faithful mapping of the source .dtsx files:
        //   FastLoadKeepNulls    = false -> do not set KeepNulls
        //   FastLoadKeepIdentity = false -> do not set KeepIdentity
        //   FastLoadOptions      = ""    -> do not set CheckConstraints / FireTriggers
        // UseInternalTransaction must NEVER be set -- SqlBulkCopy throws when combined with
        // an external transaction, which is exactly what we're passing.
        var bulkOptions = SqlBulkCopyOptions.Default;
        if (options.UseTableLock) bulkOptions |= SqlBulkCopyOptions.TableLock;
        if (options.CheckConstraints) bulkOptions |= SqlBulkCopyOptions.CheckConstraints;
        if (options.KeepIdentity) bulkOptions |= SqlBulkCopyOptions.KeepIdentity;
        if (options.KeepNulls) bulkOptions |= SqlBulkCopyOptions.KeepNulls;
        if (options.FireTriggers) bulkOptions |= SqlBulkCopyOptions.FireTriggers;
        return bulkOptions;
    }

    public Task SavepointAsync(string name, CancellationToken ct)
    {
        (Transaction ?? throw new InvalidOperationException(
            "SavepointAsync requires an active UnitOfWork transaction.")).Save(name);
        return Task.CompletedTask;
    }

    public Task RollbackToSavepointAsync(string name, CancellationToken ct)
    {
        (Transaction ?? throw new InvalidOperationException(
            "RollbackToSavepointAsync requires an active UnitOfWork transaction.")).Rollback(name);
        return Task.CompletedTask;
    }

    public async Task<string> GetBindTokenAsync(CancellationToken ct)
    {
        if (_bindToken is not null) return _bindToken;

        var transaction = Transaction ?? throw new InvalidOperationException(
            "GetBindTokenAsync requires an active UnitOfWork transaction -- call BeginAsync first.");

        await using var command = Connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DECLARE @token varchar(255); EXEC sp_getbindtoken @token OUTPUT; SELECT @token;";
        _bindToken = (string)(await command.ExecuteScalarAsync(ct))!;

        logger.LogDebug("Transaction {TransactionId}: bind token issued for cross-connection reads", _tx!.TransactionId);
        return _bindToken;
    }

    public Task<int> ExecuteSqlWithoutTransactionAsync(string sql, CancellationToken ct)
    {
        // Deliberately strict rather than charitable: a failure handler that quietly joined the
        // package transaction would be rolled back with everything else and write nothing, which
        // is the one outcome this position exists to prevent.
        if (context.Database.CurrentTransaction is not null)
            throw new InvalidOperationException(
                "ExecuteSqlWithoutTransactionAsync was called while a transaction is still active. " +
                "It is only valid after RollbackAsync -- a failure handler must not enlist in the " +
                "transaction being discarded.");

        return context.Database.ExecuteSqlRawAsync(sql, ct);
    }

    public async Task CommitAsync(CancellationToken ct)
    {
        var tx = _tx ?? throw NoTransaction();
        await tx.CommitAsync(ct);
        // Cleared so the SAME UnitOfWork can BeginAsync a second, later transaction -- the emitter
        // rewrite's phase 7 (Docs/Emitter-Rewrite-Plan.md §4) commits the ambient transaction before
        // a concurrent wave and re-begins it afterward, on this one instance. The bind token is tied
        // to the transaction it was issued under (sp_getbindtoken), so it must be dropped too --
        // otherwise GetBindTokenAsync would hand a later step a stale token for a transaction that
        // no longer exists.
        _tx = null;
        _bindToken = null;
    }

    public async Task RollbackAsync(CancellationToken ct)
    {
        var tx = _tx ?? throw NoTransaction();
        await tx.RollbackAsync(ct);
        _tx = null;
        _bindToken = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_tx is not null) await _tx.DisposeAsync();
        await context.DisposeAsync();
    }

    private static InvalidOperationException NoTransaction() =>
        new("No transaction is active on this UnitOfWork -- call BeginAsync first.");
}
