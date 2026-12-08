using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;

namespace Etl.Core.Tests.Data;

/// <summary>
/// Proves CountingRowSource's own streaming/counting behavior directly -- built for gap-audit
/// Phase 3.2 (a live, mid-chain Microsoft.RowCount used to generate as an inert passthrough,
/// its own side effect -- the row count itself -- silently dropped with no gap reported).
/// </summary>
public class CountingRowSourceTests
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
    public async Task ReadAsync_YieldsEveryRowUnchanged_AndSetsTheVariableToTheTrueCount()
    {
        var inner = new FakeRowSource<int>("Inner", [10, 20, 30]);
        var variables = new PackageVariables();
        var counting = new CountingRowSource<int>("Test", inner, variables, "User::RowsLoaded");

        var result = await CollectAsync(counting);

        Assert.Equal([10, 20, 30], result);
        Assert.Equal(3, variables.Get<int>("User::RowsLoaded"));
    }

    [Fact]
    public async Task ReadAsync_SetsTheVariableToZero_WhenTheInnerSourceIsEmpty()
    {
        var inner = new FakeRowSource<int>("Inner", []);
        var variables = new PackageVariables();
        var counting = new CountingRowSource<int>("Test", inner, variables, "User::RowsLoaded");

        var result = await CollectAsync(counting);

        Assert.Empty(result);
        Assert.Equal(0, variables.Get<int>("User::RowsLoaded"));
    }

    [Fact]
    public async Task ReadAsync_DoesNotSetTheVariable_UntilTheStreamIsFullyDrained()
    {
        var inner = new FakeRowSource<int>("Inner", [1, 2, 3]);
        var variables = new PackageVariables();
        var counting = new CountingRowSource<int>("Test", inner, variables, "User::RowsLoaded");

        var seenBeforeExhaustion = false;
        await foreach (var _ in counting.ReadAsync(CancellationToken.None))
        {
            if (variables.Contains("User::RowsLoaded")) seenBeforeExhaustion = true;
        }

        Assert.False(seenBeforeExhaustion);
        Assert.Equal(3, variables.Get<int>("User::RowsLoaded"));
    }

    [Fact]
    public void Name_ReturnsTheConstructorValue()
    {
        var inner = new FakeRowSource<int>("Inner", []);
        var variables = new PackageVariables();
        var counting = new CountingRowSource<int>("MyCounter", inner, variables, "User::X");

        Assert.Equal("MyCounter", counting.Name);
    }
}
