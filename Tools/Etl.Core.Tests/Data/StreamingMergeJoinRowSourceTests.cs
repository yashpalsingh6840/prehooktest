using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;

namespace Etl.Core.Tests.Data;

/// <summary>
/// Proves StreamingMergeJoinRowSource and StreamingMergeInterleaveRowSource against their
/// materializing counterparts: on the same sorted input they must produce the same rows in the
/// same order, and out-of-order input must fail rather than produce a silently wrong result.
/// </summary>
public class StreamingMergeJoinRowSourceTests
{
    private sealed record Left(int Id, string Name);
    private sealed record Right(int Id, string Phone);
    private sealed record Joined(int Id, string Name, string? Phone);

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

    private static Joined Project(Left? l, Right? r) =>
        new(l?.Id ?? r!.Id, l?.Name ?? "", r?.Phone);

    private static async Task<List<Joined>> RunMaterializing(IEnumerable<Left> left, IEnumerable<Right> right, MergeJoinType joinType)
    {
        var source = new MergeJoinRowSource<Left, Right, int, Joined>(
            "mj", new FakeRowSource<Left>("l", left), new FakeRowSource<Right>("r", right),
            l => l.Id, r => r.Id, Comparer<int>.Default, joinType, Project);
        return await Collect(source);
    }

    private static async Task<List<Joined>> RunStreaming(IEnumerable<Left> left, IEnumerable<Right> right, MergeJoinType joinType)
    {
        var source = new StreamingMergeJoinRowSource<Left, Right, int, Joined>(
            "smj", new FakeRowSource<Left>("l", left), new FakeRowSource<Right>("r", right),
            l => l.Id, r => r.Id, Comparer<int>.Default, joinType, Project);
        return await Collect(source);
    }

    private static async Task<List<T>> Collect<T>(IRowSource<T> source)
    {
        var list = new List<T>();
        await foreach (var row in source.ReadAsync(CancellationToken.None)) list.Add(row);
        return list;
    }

    /// <summary>Sorted keys with deliberate duplicates and gaps, so every branch of the join runs.</summary>
    private static List<int> RandomSortedKeys(Random rng, int count)
    {
        var keys = new List<int>(count);
        var current = rng.Next(0, 3);
        for (var i = 0; i < count; i++)
        {
            keys.Add(current);
            if (rng.Next(0, 3) > 0) current += rng.Next(1, 3); // else: duplicate key
        }
        return keys;
    }

    [Theory]
    [InlineData(MergeJoinType.Inner)]
    [InlineData(MergeJoinType.LeftOuter)]
    [InlineData(MergeJoinType.FullOuter)]
    public async Task Streaming_EqualsMaterializing_OnRandomSortedInput(MergeJoinType joinType)
    {
        var rng = new Random(20260917);
        for (var round = 0; round < 200; round++)
        {
            var leftKeys = RandomSortedKeys(rng, rng.Next(0, 12));
            var rightKeys = RandomSortedKeys(rng, rng.Next(0, 12));
            var left = leftKeys.Select((k, i) => new Left(k, $"L{i}")).ToList();
            var right = rightKeys.Select((k, i) => new Right(k, $"R{i}")).ToList();

            var expected = await RunMaterializing(left, right, joinType);
            var actual = await RunStreaming(left, right, joinType);

            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public async Task Streaming_ThrowsWhenTheLeftInputIsNotSorted()
    {
        var left = new[] { new Left(1, "a"), new Left(3, "b"), new Left(2, "c") };
        var right = new[] { new Right(1, "x"), new Right(2, "y"), new Right(3, "z") };

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunStreaming(left, right, MergeJoinType.Inner));
    }

    [Fact]
    public async Task Streaming_ThrowsWhenTheRightInputIsNotSorted_EvenAfterTheLeftSideIsExhausted()
    {
        // Left runs out first; the out-of-order right tail must still be read and rejected,
        // not silently skipped by an Inner join that has nothing left to match.
        var left = new[] { new Left(1, "a") };
        var right = new[] { new Right(1, "x"), new Right(5, "y"), new Right(2, "z") };

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunStreaming(left, right, MergeJoinType.Inner));
    }

    [Fact]
    public async Task StreamingInterleave_EqualsMaterializingInterleave_OnRandomSortedInput()
    {
        var rng = new Random(20260918);
        for (var round = 0; round < 200; round++)
        {
            var leftRows = RandomSortedKeys(rng, rng.Next(0, 12)).Select((k, i) => (k, v: $"L{i}")).ToList();
            var rightRows = RandomSortedKeys(rng, rng.Next(0, 12)).Select((k, i) => (k, v: $"R{i}")).ToList();

            var expected = await Collect(new MergeInterleaveRowSource<(int k, string v), int>(
                "mi", new FakeRowSource<(int k, string v)>("l", leftRows), new FakeRowSource<(int k, string v)>("r", rightRows),
                row => row.k, Comparer<int>.Default));
            var actual = await Collect(new StreamingMergeInterleaveRowSource<(int k, string v), int>(
                "smi", new FakeRowSource<(int k, string v)>("l", leftRows), new FakeRowSource<(int k, string v)>("r", rightRows),
                row => row.k, Comparer<int>.Default));

            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public async Task StreamingInterleave_ThrowsWhenAnInputIsNotSorted()
    {
        var leftRows = new[] { (k: 2, v: "a"), (k: 1, v: "b") };
        var rightRows = new[] { (k: 1, v: "c") };

        await Assert.ThrowsAsync<InvalidOperationException>(() => Collect(new StreamingMergeInterleaveRowSource<(int k, string v), int>(
            "smi", new FakeRowSource<(int k, string v)>("l", leftRows), new FakeRowSource<(int k, string v)>("r", rightRows),
            row => row.k, Comparer<int>.Default)));
    }
}
