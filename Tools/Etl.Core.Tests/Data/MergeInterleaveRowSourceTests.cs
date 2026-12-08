using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;

namespace Etl.Core.Tests.Data;

/// <summary>
/// Proves MergeInterleaveRowSource's own two-pointer merge algorithm directly -- gap-audit
/// Phase 3.6 (2026-09-02). The real-world question this type exists to answer (does
/// Microsoft.Merge truly interleave, or just concatenate two sorted sides) was already settled
/// by a real dtexec run (see the type's own doc comment) -- these tests instead pin the
/// algorithm itself, isolated from SSIS.
/// </summary>
public class MergeInterleaveRowSourceTests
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
    public async Task ReadAsync_InterleavesTwoDisjointSortedSides_MatchingTheRealDtexecProbe()
    {
        // Reproduces gap-audit Phase 3.6's own real probe exactly: Left {1,3,5}, Right {2,4,6},
        // real SSIS output 1,2,3,4,5,6.
        var left = new FakeRowSource<int>("Left", [1, 3, 5]);
        var right = new FakeRowSource<int>("Right", [2, 4, 6]);
        var merge = new MergeInterleaveRowSource<int, int>("Test", left, right, x => x, Comparer<int>.Default);

        var result = await CollectAsync(merge);

        Assert.Equal([1, 2, 3, 4, 5, 6], result);
    }

    [Fact]
    public async Task ReadAsync_SortsEachSideFirst_RegardlessOfSourceOrder()
    {
        // Seeded out of order on both sides, same "the Sort component genuinely reorders"
        // discipline as every other Sort-adjacent fixture in this repo.
        var left = new FakeRowSource<int>("Left", [5, 1, 3]);
        var right = new FakeRowSource<int>("Right", [6, 2, 4]);
        var merge = new MergeInterleaveRowSource<int, int>("Test", left, right, x => x, Comparer<int>.Default);

        var result = await CollectAsync(merge);

        Assert.Equal([1, 2, 3, 4, 5, 6], result);
    }

    [Fact]
    public async Task ReadAsync_EmitsEveryRowFromBothSides_EvenWhenOneSideIsLonger()
    {
        var left = new FakeRowSource<int>("Left", [1, 2]);
        var right = new FakeRowSource<int>("Right", [3, 4, 5, 6]);
        var merge = new MergeInterleaveRowSource<int, int>("Test", left, right, x => x, Comparer<int>.Default);

        var result = await CollectAsync(merge);

        Assert.Equal([1, 2, 3, 4, 5, 6], result);
    }

    [Fact]
    public async Task ReadAsync_EmitsTheLeftRowFirst_OnATiedKey()
    {
        // A stated, not independently dtexec-measured, choice -- see the type's own doc comment.
        var left = new FakeRowSource<(int Key, string Tag)>("Left", [(1, "L")]);
        var right = new FakeRowSource<(int Key, string Tag)>("Right", [(1, "R")]);
        var merge = new MergeInterleaveRowSource<(int Key, string Tag), int>("Test", left, right, x => x.Key, Comparer<int>.Default);

        var result = await CollectAsync(merge);

        Assert.Equal(["L", "R"], result.Select(r => r.Tag));
    }

    [Fact]
    public async Task ReadAsync_YieldsNothing_WhenBothSidesAreEmpty()
    {
        var left = new FakeRowSource<int>("Left", []);
        var right = new FakeRowSource<int>("Right", []);
        var merge = new MergeInterleaveRowSource<int, int>("Test", left, right, x => x, Comparer<int>.Default);

        var result = await CollectAsync(merge);

        Assert.Empty(result);
    }

    [Fact]
    public void Name_ReturnsTheConstructorValue()
    {
        var left = new FakeRowSource<int>("Left", []);
        var right = new FakeRowSource<int>("Right", []);
        var merge = new MergeInterleaveRowSource<int, int>("MyMerge", left, right, x => x, Comparer<int>.Default);

        Assert.Equal("MyMerge", merge.Name);
    }
}
