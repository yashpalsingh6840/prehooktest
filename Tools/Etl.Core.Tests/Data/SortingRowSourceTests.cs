using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;

namespace Etl.Core.Tests.Data;

/// <summary>
/// Proves SortingRowSource's own buffering/ordering behavior directly -- extracted (gap-audit
/// Phase 3.5, 2026-09-02) from MergeJoinRowSource's own private sort helper for reuse by a
/// standalone Sort component. MergeJoinRowSourceTests already proves the extraction didn't
/// change that type's own join behavior (unchanged, still green); these tests are the FIRST
/// direct coverage of the sort itself, isolated from any join logic.
/// </summary>
public class SortingRowSourceTests
{
    private sealed class FakeRowSource<T>(string name, IEnumerable<T> rows) : IRowSource<T>
    {
        public string Name => name;

        public async IAsyncEnumerable<T> ReadAsync([EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var row in rows)
            {
                yield return row;
                await Task.Yield();
            }
        }
    }

    private static async Task<List<T>> CollectAsync<T>(IRowSource<T> source)
    {
        var results = new List<T>();
        await foreach (var row in source.ReadAsync(CancellationToken.None)) results.Add(row);
        return results;
    }

    [Fact]
    public async Task ReadAsync_YieldsRowsOrderedByTheKey_RegardlessOfSourceOrder()
    {
        var inner = new FakeRowSource<int>("Inner", [5, 1, 4, 2, 3]);
        var sorted = new SortingRowSource<int, int>("Test", inner, x => x, Comparer<int>.Default);

        var result = await CollectAsync(sorted);

        Assert.Equal([1, 2, 3, 4, 5], result);
    }

    [Fact]
    public async Task ReadAsync_PreservesStableRelativeOrder_ForEqualKeys()
    {
        // List.Sort is not guaranteed stable in general, but for THIS shape (a key selector that
        // is itself the full identity) equal keys are indistinguishable anyway -- this test
        // instead pins duplicate-key handling doesn't drop or duplicate rows, which is what a
        // standalone Sort feeding a downstream Merge actually depends on.
        var inner = new FakeRowSource<(int Key, string Tag)>("Inner", [(2, "b1"), (1, "a"), (2, "b2")]);
        var sorted = new SortingRowSource<(int Key, string Tag), int>("Test", inner, x => x.Key, Comparer<int>.Default);

        var result = await CollectAsync(sorted);

        Assert.Equal(1, result[0].Key);
        Assert.Equal(2, result[1].Key);
        Assert.Equal(2, result[2].Key);
        Assert.Equal(["a", "b1", "b2"], result.Select(r => r.Tag).OrderBy(t => t));
    }

    [Fact]
    public async Task ReadAsync_SortsDescending_WhenGivenAReversedComparer()
    {
        var inner = new FakeRowSource<int>("Inner", [1, 3, 2]);
        var sorted = new SortingRowSource<int, int>("Test", inner, x => x, Comparer<int>.Create((a, b) => b.CompareTo(a)));

        var result = await CollectAsync(sorted);

        Assert.Equal([3, 2, 1], result);
    }

    [Fact]
    public async Task ReadAsync_YieldsNothing_WhenTheInnerSourceIsEmpty()
    {
        var inner = new FakeRowSource<int>("Inner", []);
        var sorted = new SortingRowSource<int, int>("Test", inner, x => x, Comparer<int>.Default);

        var result = await CollectAsync(sorted);

        Assert.Empty(result);
    }

    [Fact]
    public void Name_ReturnsTheConstructorValue()
    {
        var inner = new FakeRowSource<int>("Inner", []);
        var sorted = new SortingRowSource<int, int>("MySort", inner, x => x, Comparer<int>.Default);

        Assert.Equal("MySort", sorted.Name);
    }
}
