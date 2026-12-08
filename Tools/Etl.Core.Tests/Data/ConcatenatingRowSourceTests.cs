using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;

namespace Etl.Core.Tests.Data;

/// <summary>
/// Proves ConcatenatingRowSource's own sequential-concatenation algorithm directly -- gap-audit
/// Phase 3.6 (2026-09-02). Unlike MergeInterleaveRowSource, this shape was NOT confirmed via a
/// clean dtexec run (see the type's own doc comment for the real, left-unresolved SSIS
/// object-model construction quirk) -- these tests are the primary evidence tier for this
/// algorithm's own correctness.
/// </summary>
public class ConcatenatingRowSourceTests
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
    public async Task ReadAsync_YieldsEverySideInFull_BeforeMovingToTheNext_PreservingEachSidesOwnOrder()
    {
        // Deliberately NOT sorted -- UnionAll performs no reordering of its own, so each side's
        // own (arbitrary) row order must survive untouched.
        var left = new FakeRowSource<int>("Left", [5, 1, 3]);
        var right = new FakeRowSource<int>("Right", [6, 2, 4]);
        var union = new ConcatenatingRowSource<int>("Test", [left, right]);

        var result = await CollectAsync(union);

        Assert.Equal([5, 1, 3, 6, 2, 4], result);
    }

    [Fact]
    public async Task ReadAsync_HandlesMoreThanTwoSources_InOrder()
    {
        var a = new FakeRowSource<int>("A", [1]);
        var b = new FakeRowSource<int>("B", [2, 3]);
        var c = new FakeRowSource<int>("C", [4]);
        var union = new ConcatenatingRowSource<int>("Test", [a, b, c]);

        var result = await CollectAsync(union);

        Assert.Equal([1, 2, 3, 4], result);
    }

    [Fact]
    public async Task ReadAsync_SkipsAnEmptySide_WithoutAffectingTheOthers()
    {
        var left = new FakeRowSource<int>("Left", []);
        var right = new FakeRowSource<int>("Right", [1, 2]);
        var union = new ConcatenatingRowSource<int>("Test", [left, right]);

        var result = await CollectAsync(union);

        Assert.Equal([1, 2], result);
    }

    [Fact]
    public async Task ReadAsync_YieldsNothing_WhenGivenNoSourcesAtAll()
    {
        var union = new ConcatenatingRowSource<int>("Test", []);

        var result = await CollectAsync(union);

        Assert.Empty(result);
    }

    [Fact]
    public void Name_ReturnsTheConstructorValue()
    {
        var union = new ConcatenatingRowSource<int>("MyUnion", []);

        Assert.Equal("MyUnion", union.Name);
    }
}
