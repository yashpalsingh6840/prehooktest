using Etl.Core.Abstractions;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;

namespace Etl.Core.Tests.Pipeline;

public class ExpressionTaskStepTests
{
    [Fact]
    public async Task RunAsync_InvokesTheAssignAction_AndReportsZeroRowsBothWays()
    {
        await using var context = new TestDbContext();
        var pv = new PackageVariables();
        var step = new ExpressionTaskStep("SetTableName", () => pv.Set("User::TableName", "City"), NullLogger<ExpressionTaskStep>.Instance);
        var uow = new FakeUnitOfWork(context);

        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal("City", pv.Get<string>("User::TableName"));
        Assert.Equal("SetTableName", result.Name);
        Assert.Equal(0, result.RowsRead);
        Assert.Equal(0, result.RowsWritten);
    }

    [Fact]
    public async Task RunAsync_SupportsAComputedDateTimeAssignment_MatchingDateAddSemantics()
    {
        await using var context = new TestDbContext();
        var pv = new PackageVariables();
        var before = DateTime.UtcNow;
        var step = new ExpressionTaskStep(
            "CalcCutoff", () => pv.Set("User::TargetETLCutoffTime", DateTime.UtcNow.AddMinutes(-(5))), NullLogger<ExpressionTaskStep>.Instance);
        var uow = new FakeUnitOfWork(context);

        await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        var stored = pv.GetRequired<DateTime>("User::TargetETLCutoffTime");
        // Roughly 5 minutes before "now" -- a wide tolerance band, not an exact stopwatch match,
        // since this proves the real runtime mechanism (Set/Get round trip through
        // PackageVariables with a genuine DateTime value), not the AddMinutes arithmetic itself
        // (already oracle-verified independently, see Ssis.Runtime.Expressions.Tests).
        var expected = before.AddMinutes(-5);
        Assert.True(Math.Abs((stored - expected).TotalSeconds) < 5, $"expected ~{expected:o}, got {stored:o}");
    }
}
