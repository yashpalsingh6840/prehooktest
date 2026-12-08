using Etl.Core.Data;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Etl.Core.Tests.Data;

public class SqlBulkSinkTests
{
    private static async IAsyncEnumerable<TestEntity> Rows(params TestEntity[] entities)
    {
        foreach (var entity in entities)
        {
            yield return entity;
            await Task.Yield();
        }
    }

    [Fact]
    public async Task WriteAsync_DelegatesToTheUnitOfWork_NoSqlBulkCopyInvolved()
    {
        // This is the test the old shape (SqlBulkSink `new`-ing SqlBulkCopy directly against
        // uow.Connection/uow.Transaction) could never have: no SQL Server anywhere here.
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var sink = new SqlBulkSink<TestEntity>(
            Options.Create(new BulkCopyOptions()),
            NullLogger<SqlBulkSink<TestEntity>>.Instance);

        var written = await sink.WriteAsync(uow, Rows(
            new TestEntity { Id = 1, Name = "Alice" },
            new TestEntity { Id = 2, Name = "Bob" }), CancellationToken.None);

        Assert.Equal(2, written);
        var call = Assert.Single(uow.BulkInserts);
        Assert.Equal("[dbo].[TestEntity]", call.DestinationTable);
        Assert.Equal(2, call.RowsWritten);
    }

    [Fact]
    public async Task WriteAsync_MapsColumnsByPropertyName_NotByOrdinal()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var sink = new SqlBulkSink<TestEntity>(
            Options.Create(new BulkCopyOptions()),
            NullLogger<SqlBulkSink<TestEntity>>.Instance);

        await sink.WriteAsync(uow, Rows(new TestEntity { Id = 1, Name = "Alice" }), CancellationToken.None);

        var mappings = Assert.Single(uow.BulkInserts).ColumnMappings;
        Assert.Contains(mappings, m => m is { SourcePropertyName: "Id", DestinationColumnName: "Id" });
        Assert.Contains(mappings, m => m is { SourcePropertyName: "Name", DestinationColumnName: "Name" });
    }
}
