using Etl.Core.Abstractions;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;

namespace Etl.Core.Tests.Pipeline;

public class ExecuteSqlStepTests
{
    [Fact]
    public async Task RunAsync_ExecutesTheGivenSql_AndReportsItAsRowsWritten()
    {
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var step = new ExecuteSqlStep("SQL_UpdateLoadA", "UPDATE dbo.SyntheticLoadATemp SET EntryDate = EntryDate;", NullLogger<ExecuteSqlStep>.Instance);

        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(["UPDATE dbo.SyntheticLoadATemp SET EntryDate = EntryDate;"], uow.ExecutedSql);
        Assert.Equal("SQL_UpdateLoadA", result.Name);
        Assert.Equal(0, result.RowsRead);
    }
}
