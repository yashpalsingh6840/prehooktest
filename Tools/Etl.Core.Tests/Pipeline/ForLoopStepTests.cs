using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Etl.Core.Tests.Pipeline;

/// <summary>
/// Proves ForLoopStep's own counter-driven while-loop directly -- Phase 3 of the
/// unsupported-component-types plan (STOCK:FORLOOP / For Loop Container), the counter-driven
/// sibling of <see cref="ForEachFileDataFlowStep{TRow,TEntity}"/> tested alongside it. No real
/// SQL Server involved here -- this is the same "prove the runtime algorithm directly" tier
/// <see cref="ForEachFileDataFlowStepTests"/> already uses.
/// </summary>
public class ForLoopStepTests
{
    private sealed class FakeRowSource(string name, IEnumerable<int> rows) : IRowSource<int>
    {
        public string Name => name;

        public async IAsyncEnumerable<int> ReadAsync([EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var row in rows)
            {
                yield return row;
                await Task.Yield();
            }
        }
    }

    private sealed class IdentityTransform : IRowTransform<int, TestEntity>
    {
        public TestEntity Map(int row, in RowContext ctx) => new() { Id = row, Name = $"Row{row}" };
    }

    private static IBulkSink<TestEntity> NewSink() =>
        new SqlBulkSink<TestEntity>(Options.Create(new BulkCopyOptions()), NullLogger<SqlBulkSink<TestEntity>>.Instance);

    [Fact]
    public async Task RunAsync_RunsInit_ThenIteratesWhileEvalHolds_AssigningAfterEachIteration()
    {
        var counter = 0;
        var initCalls = 0;
        var evalCallCounters = new List<int>();
        var sourceFactoryCounters = new List<int>();

        var step = new ForLoopStep<int, TestEntity>(
            "For Loop Container",
            init: () => { initCalls++; counter = 1; },
            eval: () => { evalCallCounters.Add(counter); return counter < 4; },
            assign: () => counter++,
            sourceFactory: () =>
            {
                sourceFactoryCounters.Add(counter);
                return new FakeRowSource($"iter-{counter}", [counter]);
            },
            transform: new IdentityTransform(),
            sink: NewSink(),
            stepLogger: NullLogger<DataFlowStep<int, TestEntity>>.Instance);

        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(1, initCalls); // Init runs exactly once, before the first Eval check
        Assert.Equal([1, 2, 3, 4], evalCallCounters); // Eval re-evaluated live each time, including the final false check
        Assert.Equal([1, 2, 3], sourceFactoryCounters); // exactly 3 iterations, each reading the counter's own CURRENT value
        Assert.Equal(3, result.RowsRead);
        Assert.Equal(3, result.RowsWritten);
        Assert.Equal(3, uow.BulkInserts.Count); // one bulk insert per iteration, not one combined insert
    }

    [Fact]
    public async Task RunAsync_NeverRunsAnyIteration_WhenEvalIsFalseFromTheStart()
    {
        var sourceFactoryCalls = 0;

        var step = new ForLoopStep<int, TestEntity>(
            "For Loop Container",
            init: () => { },
            eval: () => false,
            assign: () => throw new InvalidOperationException("assign should never run"),
            sourceFactory: () => { sourceFactoryCalls++; return new FakeRowSource("never", [1]); },
            transform: new IdentityTransform(),
            sink: NewSink(),
            stepLogger: NullLogger<DataFlowStep<int, TestEntity>>.Instance);

        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(0, sourceFactoryCalls);
        Assert.Equal(0, result.RowsRead);
        Assert.Equal(0, result.RowsWritten);
    }

    [Fact]
    public async Task RunAsync_SkipsInitEntirely_WhenNoneIsSupplied()
    {
        // Mirrors ForLoopPlan.InitCSharpExpression being null -- a container that declares no
        // InitExpression at all, so the counter's own already-seeded design-time default stands.
        var counter = 5; // pretend this was already seeded elsewhere (e.g. VariableSeeds)
        var ran = new List<int>();

        var step = new ForLoopStep<int, TestEntity>(
            "For Loop Container",
            init: null,
            eval: () => counter < 7,
            assign: () => counter++,
            sourceFactory: () => { ran.Add(counter); return new FakeRowSource($"iter-{counter}", [counter]); },
            transform: new IdentityTransform(),
            sink: NewSink(),
            stepLogger: NullLogger<DataFlowStep<int, TestEntity>>.Instance);

        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal([5, 6], ran); // started from the pre-seeded 5, not reset to some Init default
        Assert.Equal(2, result.RowsRead);
    }

    [Fact]
    public async Task RunAsync_DoesNotThrow_WhenAnIterationProducesZeroRowsByDefault()
    {
        var counter = 0;
        var rowsByIteration = new Dictionary<int, int[]> { [1] = [], [2] = [1] };

        var step = new ForLoopStep<int, TestEntity>(
            "For Loop Container",
            init: () => counter = 1,
            eval: () => counter < 3,
            assign: () => counter++,
            sourceFactory: () => new FakeRowSource($"iter-{counter}", rowsByIteration[counter]),
            transform: new IdentityTransform(),
            sink: NewSink(),
            stepLogger: NullLogger<DataFlowStep<int, TestEntity>>.Instance);

        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);

        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None);

        Assert.Equal(1, result.RowsRead); // iteration 1's empty read is a warning, not a failure
    }
    [Fact]
    public async Task RunAsync_StopsAtTheFailingIteration_AndNeverRunsAnyIterationAfterIt()
    {
        var counter = 0;
        var rowsByIteration = new Dictionary<int, int[]> { [1] = [], [2] = [1] }; // iteration 1 has zero rows -> DataFlowStep throws
        var ran = new List<int>();

        var step = new ForLoopStep<int, TestEntity>(
            "For Loop Container",
            init: () => counter = 1,
            eval: () => counter < 3,
            assign: () => counter++,
            sourceFactory: () => { ran.Add(counter); return new FakeRowSource($"iter-{counter}", rowsByIteration[counter]); },
            transform: new IdentityTransform(),
            sink: NewSink(),
            stepLogger: NullLogger<DataFlowStep<int, TestEntity>>.Instance, failOnEmptySource: true);

        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "TestPackage"), CancellationToken.None));

        Assert.Equal([1], ran); // iteration 2's own source factory was never even called
    }

    [Fact]
    public void Name_ReturnsTheConstructorValue()
    {
        var step = new ForLoopStep<int, TestEntity>(
            "For Loop Container", null, () => false, () => { }, () => new FakeRowSource("x", []),
            new IdentityTransform(), NewSink(), NullLogger<DataFlowStep<int, TestEntity>>.Instance);

        Assert.Equal("For Loop Container", step.Name);
    }
}
