using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;
using Etl.Core.Pipeline;
using Etl.Core.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Etl.Core.Tests.Pipeline;

/// <summary>X4 (D9): a transform must see the package's local-zone stamp (SSIS GETDATE()) distinct
/// from the UTC stamp (GETUTCDATE()) whenever the load context carries a non-UTC local time, and the
/// three-argument constructors must keep the two equal for existing call sites.</summary>
public class LoadedAtLocalTests
{
    private sealed class OneRowSource : IRowSource<int>
    {
        public string Name => "OneRow";

        public async IAsyncEnumerable<int> ReadAsync([EnumeratorCancellation] CancellationToken ct)
        {
            yield return 1;
            await Task.Yield();
        }
    }

    private sealed class CapturingTransform : IRowTransform<int, TestEntity>
    {
        public RowContext? Seen { get; private set; }

        public TestEntity Map(int row, in RowContext ctx)
        {
            Seen = ctx;
            return new TestEntity { Id = row, Name = "x" };
        }
    }

    [Fact]
    public async Task Transform_SeesLoadedAtLocal_DistinctFromUtc_WhenTheLoadContextHasANonUtcLocalTime()
    {
        var utc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var local = new DateTime(2026, 6, 1, 8, 0, 0); // America/Toronto-style offset, -4h
        var load = new LoadContext(Guid.NewGuid(), utc, "TestPackage", local);
        var transform = new CapturingTransform();
        await using var context = new TestDbContext();
        var step = new DataFlowStep<int, TestEntity>("DFT_Local", new OneRowSource(), transform,
            new SqlBulkSink<TestEntity>(Options.Create(new BulkCopyOptions()), NullLogger<SqlBulkSink<TestEntity>>.Instance),
            NullLogger<DataFlowStep<int, TestEntity>>.Instance);

        await step.RunAsync(new FakeUnitOfWork(context), load, CancellationToken.None);

        var seen = Assert.NotNull(transform.Seen);
        Assert.Equal(utc, seen.LoadedAtUtc);
        Assert.Equal(local, seen.LoadedAtLocal);
        Assert.NotEqual(seen.LoadedAtUtc, seen.LoadedAtLocal);
    }

    [Fact]
    public void ThreeArgumentConstructors_KeepTheLocalStampEqualToUtc()
    {
        var utc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        var load = new LoadContext(Guid.NewGuid(), utc, "TestPackage");
        var row = new RowContext(1, utc, "Src");

        Assert.Equal(utc, load.StartedAtLocal);
        Assert.Equal(utc, row.LoadedAtLocal);
    }
}