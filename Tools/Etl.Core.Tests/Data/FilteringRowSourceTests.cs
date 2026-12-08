using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;

namespace Etl.Core.Tests.Data;

/// <summary>
/// Proves FilteringRowSource's own streaming/filtering behavior directly -- built alongside
/// the Lookup+Aggregate composed-flow round (a Lookup's NoMatchBehavior=1/redirect rows must be
/// excluded from the stream entirely before an AggregateRowSource -- which requires
/// TKey : notnull -- ever groups them).
/// </summary>
public class FilteringRowSourceTests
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
    public async Task ReadAsync_YieldsOnlyRowsMatchingThePredicate()
    {
        var inner = new FakeRowSource<int>("Inner", [1, 2, 3, 4, 5, 6]);
        var filtered = new FilteringRowSource<int>("Test", inner, x => x % 2 == 0);

        var result = await CollectAsync(filtered);

        Assert.Equal([2, 4, 6], result);
    }

    [Fact]
    public async Task ReadAsync_YieldsEveryRow_WhenThePredicateAlwaysMatches()
    {
        var inner = new FakeRowSource<int>("Inner", [1, 2, 3]);
        var filtered = new FilteringRowSource<int>("Test", inner, _ => true);

        var result = await CollectAsync(filtered);

        Assert.Equal([1, 2, 3], result);
    }

    [Fact]
    public async Task ReadAsync_YieldsNothing_WhenThePredicateNeverMatches()
    {
        var inner = new FakeRowSource<int>("Inner", [1, 2, 3]);
        var filtered = new FilteringRowSource<int>("Test", inner, _ => false);

        var result = await CollectAsync(filtered);

        Assert.Empty(result);
    }

    [Fact]
    public async Task ReadAsync_YieldsNothing_WhenTheInnerSourceIsEmpty()
    {
        var inner = new FakeRowSource<int>("Inner", []);
        var filtered = new FilteringRowSource<int>("Test", inner, _ => true);

        var result = await CollectAsync(filtered);

        Assert.Empty(result);
    }

    [Fact]
    public void Name_ReturnsTheConstructorValue()
    {
        var inner = new FakeRowSource<int>("Inner", []);
        var filtered = new FilteringRowSource<int>("MyFilter", inner, _ => true);

        Assert.Equal("MyFilter", filtered.Name);
    }
}
