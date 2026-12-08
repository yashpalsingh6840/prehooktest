using Etl.Core.Data;
using Microsoft.Data.SqlClient;

namespace Etl.Core.Tests.Data;

/// <summary>
/// Pins the BulkCopyOptions -> SqlBulkCopyOptions mapping. BulkInsertAsync itself needs a live
/// SqlTransaction (EF InMemory/SQLite cannot provide one), so the mapping is extracted into
/// UnitOfWork.ToSqlBulkCopyOptions and tested directly (plan P1.1 fallback).
/// </summary>
public class UnitOfWorkBulkOptionsTests
{
    [Fact]
    public void Defaults_MapToTableLockOnly()
    {
        var result = UnitOfWork.ToSqlBulkCopyOptions(new BulkCopyOptions());

        Assert.Equal(SqlBulkCopyOptions.TableLock, result);
    }

    [Fact]
    public void KeepIdentity_AddsKeepIdentityFlag()
    {
        var result = UnitOfWork.ToSqlBulkCopyOptions(new BulkCopyOptions { KeepIdentity = true });

        Assert.True(result.HasFlag(SqlBulkCopyOptions.KeepIdentity));
        Assert.False(result.HasFlag(SqlBulkCopyOptions.KeepNulls));
        Assert.False(result.HasFlag(SqlBulkCopyOptions.FireTriggers));
    }

    [Fact]
    public void KeepNulls_AddsKeepNullsFlag()
    {
        var result = UnitOfWork.ToSqlBulkCopyOptions(new BulkCopyOptions { KeepNulls = true });

        Assert.True(result.HasFlag(SqlBulkCopyOptions.KeepNulls));
        Assert.False(result.HasFlag(SqlBulkCopyOptions.KeepIdentity));
        Assert.False(result.HasFlag(SqlBulkCopyOptions.FireTriggers));
    }

    [Fact]
    public void FireTriggers_AddsFireTriggersFlag()
    {
        var result = UnitOfWork.ToSqlBulkCopyOptions(new BulkCopyOptions { FireTriggers = true });

        Assert.True(result.HasFlag(SqlBulkCopyOptions.FireTriggers));
        Assert.False(result.HasFlag(SqlBulkCopyOptions.KeepIdentity));
        Assert.False(result.HasFlag(SqlBulkCopyOptions.KeepNulls));
    }

    [Fact]
    public void AllFlags_Combined_AddsEveryFlagAndNeverUseInternalTransaction()
    {
        var result = UnitOfWork.ToSqlBulkCopyOptions(new BulkCopyOptions
        {
            UseTableLock = true,
            CheckConstraints = true,
            KeepIdentity = true,
            KeepNulls = true,
            FireTriggers = true,
        });

        Assert.Equal(
            SqlBulkCopyOptions.TableLock | SqlBulkCopyOptions.CheckConstraints |
            SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.FireTriggers,
            result);
        Assert.False(result.HasFlag(SqlBulkCopyOptions.UseInternalTransaction));
    }
}
