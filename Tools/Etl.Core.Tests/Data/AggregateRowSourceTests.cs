using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;

namespace Etl.Core.Tests.Data;

/// <summary>
/// Proves AggregateRowSource's own grouping algorithm directly, in isolation from any real SSIS
/// package or database -- mirrors MergeJoinRowSourceTests' own "prove the runtime algorithm
/// directly" tier. Built speculatively (see the type's own doc comment: no real evidenced
/// instance anywhere in the tracked portfolio ever reaches a runnable state, since it's always
/// blocked by an upstream Lookup), so this is its only test coverage anywhere.
/// </summary>
public class AggregateRowSourceTests
{
    private sealed class FakeRowSource<T>(string name, IEnumerable<T> rows, Action<T>? onRead = null) : IRowSource<T>
    {
        public string Name => name;

        public async IAsyncEnumerable<T> ReadAsync([EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var row in rows)
            {
                onRead?.Invoke(row);
                yield return row;
                await Task.Yield();
            }
        }
    }

    private sealed record SourceRow(string Category, int Amount);
    private sealed record GroupResult(string Category, int Count);

    private static async Task<List<T>> CollectAsync<T>(IRowSource<T> source)
    {
        var results = new List<T>();
        await foreach (var row in source.ReadAsync(CancellationToken.None)) results.Add(row);
        return results;
    }

    [Fact]
    public async Task ReadAsync_GroupsRowsByKey_InFirstSeenOrder()
    {
        var rows = new[]
        {
            new SourceRow("B", 1),
            new SourceRow("A", 1),
            new SourceRow("B", 1),
            new SourceRow("A", 1),
            new SourceRow("A", 1),
        };
        var aggregate = new AggregateRowSource<SourceRow, string, GroupResult>(
            "AGG_Test", new FakeRowSource<SourceRow>("Source", rows),
            r => r.Category,
            (key, group) => new GroupResult(key, group.Count));

        var results = await CollectAsync(aggregate);

        // "B" appears BEFORE "A" despite "A" having more rows -- first-seen order, not sorted
        // and not grouped-by-count order.
        Assert.Equal([new GroupResult("B", 2), new GroupResult("A", 3)], results);
    }

    [Fact]
    public async Task ReadAsync_UsesTheProvidedEqualityComparer_ForGrouping()
    {
        var rows = new[] { new SourceRow("Alice", 1), new SourceRow("ALICE", 1), new SourceRow("bob", 1) };
        var aggregate = new AggregateRowSource<SourceRow, string, GroupResult>(
            "AGG_Test", new FakeRowSource<SourceRow>("Source", rows),
            r => r.Category,
            (key, group) => new GroupResult(key, group.Count),
            StringComparer.OrdinalIgnoreCase);

        var results = await CollectAsync(aggregate);

        Assert.Equal(2, results.Count);
        // The first-seen casing ("Alice") is what surfaces as the group's own key.
        Assert.Contains(results, r => r is { Category: "Alice", Count: 2 });
        Assert.Contains(results, r => r is { Category: "bob", Count: 1 });
    }

    [Fact]
    public async Task ReadAsync_YieldsNothing_WhenTheSourceIsEmpty()
    {
        var aggregate = new AggregateRowSource<SourceRow, string, GroupResult>(
            "AGG_Test", new FakeRowSource<SourceRow>("Source", []),
            r => r.Category,
            (key, group) => new GroupResult(key, group.Count));

        var results = await CollectAsync(aggregate);

        Assert.Empty(results);
    }

    [Fact]
    public async Task ReadAsync_ReadsTheWholeSourceBeforeYieldingItsFirstOutputRow()
    {
        // A group's count isn't known until every row belonging to it has been seen -- this is
        // what makes AggregateRowSource BLOCKING on its input side, unlike every other IRowSource
        // in this project (see the type's own doc comment). Proven here by counting how many
        // source rows had actually been read by the time the FIRST (and only) output row comes
        // out.
        var rows = Enumerable.Range(1, 5).Select(i => new SourceRow("Only", i)).ToArray();
        var readSoFar = 0;
        var aggregate = new AggregateRowSource<SourceRow, string, GroupResult>(
            "AGG_Test", new FakeRowSource<SourceRow>("Source", rows, _ => readSoFar++),
            r => r.Category,
            (key, group) => new GroupResult(key, group.Count));

        await using var enumerator = aggregate.ReadAsync(CancellationToken.None).GetAsyncEnumerator();
        var hasFirst = await enumerator.MoveNextAsync();

        Assert.True(hasFirst);
        Assert.Equal(5, readSoFar);
    }
}
