using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;

namespace Etl.Core.Tests.Data;

/// <summary>
/// Proves FlatMapRowSource's own streaming behavior directly -- a 1:1, filter (0 outputs) and
/// 1:N mapping all through one wrapper, plus cancellation and exception propagation.
/// </summary>
public class FlatMapRowSourceTests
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

    private static async Task<List<T>> CollectAsync<T>(IRowSource<T> source, CancellationToken ct = default)
    {
        var results = new List<T>();
        await foreach (var row in source.ReadAsync(ct)) results.Add(row);
        return results;
    }

    [Fact]
    public async Task ReadAsync_YieldsEachMappedValue_InOrder_ForA1To1Mapping()
    {
        var inner = new FakeRowSource<int>("Inner", [1, 2, 3]);
        var mapped = new FlatMapRowSource<int, int>("Test", inner, x => [x * 10]);

        var result = await CollectAsync(mapped);

        Assert.Equal([10, 20, 30], result);
    }

    [Fact]
    public async Task ReadAsync_YieldsOnlyTheRowsThatMapToOutputs_ForAFilterMapping()
    {
        var inner = new FakeRowSource<int>("Inner", [1, 2, 3, 4, 5, 6]);
        var mapped = new FlatMapRowSource<int, int>("Test", inner, x => x % 2 == 0 ? [x] : []);

        var result = await CollectAsync(mapped);

        Assert.Equal([2, 4, 6], result);
    }

    [Fact]
    public async Task ReadAsync_YieldsEveryOutput_InOrder_ForA1ToNMapping()
    {
        var inner = new FakeRowSource<int>("Inner", [1, 2]);
        var mapped = new FlatMapRowSource<int, int>("Test", inner, x => [x, x + 100]);

        var result = await CollectAsync(mapped);

        Assert.Equal([1, 101, 2, 102], result);
    }

    [Fact]
    public async Task ReadAsync_YieldsNothing_WhenTheInnerSourceIsEmpty()
    {
        var inner = new FakeRowSource<int>("Inner", []);
        var mapped = new FlatMapRowSource<int, int>("Test", inner, x => [x]);

        var result = await CollectAsync(mapped);

        Assert.Empty(result);
    }

    [Fact]
    public async Task ReadAsync_ThrowsOperationCanceledException_WhenTheTokenIsCancelled()
    {
        var inner = new FakeRowSource<int>("Inner", [1, 2, 3]);
        var mapped = new FlatMapRowSource<int, int>("Test", inner, x => [x]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CollectAsync(mapped, cts.Token));
    }

    [Fact]
    public async Task ReadAsync_PropagatesAnException_ThrownByTheMapFunction()
    {
        var inner = new FakeRowSource<int>("Inner", [1, 2, 3]);
        var mapped = new FlatMapRowSource<int, int>("Test", inner, x =>
        {
            if (x == 2) throw new InvalidOperationException("boom");
            return [x];
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => CollectAsync(mapped));
    }

    [Fact]
    public void Name_ReturnsTheConstructorValue()
    {
        var inner = new FakeRowSource<int>("Inner", []);
        var mapped = new FlatMapRowSource<int, int>("MyFlatMap", inner, x => [x]);

        Assert.Equal("MyFlatMap", mapped.Name);
    }
}
