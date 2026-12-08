using Etl.Core.Abstractions;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

namespace Etl.Core.Tests.Pipeline;

[Collection("EnvVar")]
public class SecondaryConnectionSqlStepTests
{
    [Fact]
    public void Name_ReturnsTheConstructorValue()
    {
        var step = new SecondaryConnectionSqlStep(
            "SQL_CacheSet_SecondDb", "CM_SQL_SSISDemoCache", "Data Source=.;Initial Catalog=Nope;",
            "EXEC dbo.Cache_Set N'x', N'y';", NullLogger<SecondaryConnectionSqlStep>.Instance);

        Assert.Equal("SQL_CacheSet_SecondDb", step.Name);
    }

    [Fact]
    public async Task RunAsync_NeverTouchesTheUnitOfWork()
    {
        // The whole point: this step owns its own connection (see its own doc comment for why --
        // real SSIS gives every connection manager its own physical connection by default, and
        // this database has no transaction of the package's own to join in the first place). A
        // failure connecting must not silently fall back to running the SQL through uow instead.
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var step = new SecondaryConnectionSqlStep(
            "SQL_CacheSet_SecondDb", "CM_SQL_SSISDemoCache",
            "Data Source=(local)\\NonexistentInstance12345;Initial Catalog=Nope;Connect Timeout=1;",
            "EXEC dbo.Cache_Set N'x', N'y';", NullLogger<SecondaryConnectionSqlStep>.Instance);

        await Assert.ThrowsAsync<SqlException>(() =>
            step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None));

        Assert.Empty(uow.ExecutedSql);
        Assert.Empty(uow.ExecutedParameterizedSql);
        Assert.False(uow.BeginCalled);
    }
}
