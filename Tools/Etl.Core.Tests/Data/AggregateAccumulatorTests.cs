using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;

namespace Etl.Core.Tests.Data;

/// <summary>
/// P1.3: proves each accumulator in <c>AggregateAccumulators.cs</c> returns exactly what the LINQ
/// expression the generator emitted before (<c>PackageClassEmitter.EmitAggregateFunctionExpression</c>)
/// returns over the same materialized group, plus a grouping test for
/// <see cref="AccumulatingAggregateRowSource{TSourceRow,TKey,TAcc,TRow}"/>.
/// </summary>
public class AggregateAccumulatorTests
{
    public sealed record Row(int? I, long? L, decimal? D, double? F);

    // Fixed seed 42, 200 rows, roughly a quarter null per column.
    private static List<Row> Rows()
    {
        var r = new Random(42);
        var list = new List<Row>();
        for (int i = 0; i < 200; i++)
        {
            list.Add(new Row(
                r.Next(4) == 0 ? null : r.Next(-1000, 1000),
                r.Next(4) == 0 ? null : (long)r.Next(-1000, 1000) * 1_000_000L,
                r.Next(4) == 0 ? null : (decimal)r.Next(-100000, 100000) / 100m,
                r.Next(4) == 0 ? null : r.NextDouble() * 200 - 100));
        }
        return list;
    }

    private static TRes Fold<TVal, TAcc, TRes>(IEnumerable<TVal> values, TAcc acc,
        Action<TAcc, TVal> add, Func<TAcc, TRes> result)
    {
        foreach (var v in values) add(acc, v);
        return result(acc);
    }

    [Fact]
    public void CountNonNull_MatchesLinqCountWhere()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.I), new CountNonNull(), (a, v) => a.Add(v), a => a.Value);
        Assert.Equal((long)rows.Count(r => r.I != null), actual);
    }

    [Fact]
    public void CountAll_MatchesLinqCount()
    {
        var rows = Rows();
        var acc = new CountAll();
        foreach (var _ in rows) acc.Add();
        Assert.Equal((long)rows.Count, acc.Value);
    }

    [Fact]
    public void CountDistinct_MatchesLinqDistinctCountOfNonNull()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.I), new CountDistinct<int>(), (a, v) => { if (v is { } x) a.Add(x); }, a => a.Value);
        Assert.Equal((long)rows.Select(r => r.I).Where(v => v != null).Distinct().Count(), actual);
    }

    [Fact]
    public void Sum_Int_MatchesLinq_NullWhenAllNull()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.I), new Sum<int>(), (a, v) => a.Add(v), a => a.Value);
        int? expected = rows.All(r => r.I == null) ? null : rows.Sum(r => r.I);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Sum_Long_MatchesLinq()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.L), new Sum<long>(), (a, v) => a.Add(v), a => a.Value);
        long? expected = rows.All(r => r.L == null) ? null : rows.Sum(r => r.L);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Sum_Decimal_MatchesLinq()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.D), new Sum<decimal>(), (a, v) => a.Add(v), a => a.Value);
        decimal? expected = rows.All(r => r.D == null) ? null : rows.Sum(r => r.D);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Sum_Double_MatchesLinq()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.F), new Sum<double>(), (a, v) => a.Add(v), a => a.Value);
        double? expected = rows.All(r => r.F == null) ? null : rows.Sum(r => r.F);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Average_Int_MatchesLinq()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.I), new AverageDouble<int>(), (a, v) => a.Add(v), a => a.Value);
        Assert.Equal(rows.Average(r => r.I), actual);
    }

    [Fact]
    public void Average_Long_MatchesLinq()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.L), new AverageDouble<long>(), (a, v) => a.Add(v), a => a.Value);
        Assert.Equal(rows.Average(r => r.L), actual);
    }

    [Fact]
    public void Average_Double_MatchesLinq()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.F), new AverageDouble<double>(), (a, v) => a.Add(v), a => a.Value);
        Assert.Equal(rows.Average(r => r.F), actual);
    }

    [Fact]
    public void Average_Decimal_MatchesLinq()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.D), new AverageDecimal(), (a, v) => a.Add(v), a => a.Value);
        Assert.Equal(rows.Average(r => r.D), actual);
    }

    [Fact]
    public void Min_Int_MatchesLinq()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.I), new Min<int>(), (a, v) => a.Add(v), a => a.Value);
        Assert.Equal(rows.Min(r => r.I), actual);
    }

    [Fact]
    public void Min_Long_MatchesLinq()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.L), new Min<long>(), (a, v) => a.Add(v), a => a.Value);
        Assert.Equal(rows.Min(r => r.L), actual);
    }

    [Fact]
    public void Min_Decimal_MatchesLinq()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.D), new Min<decimal>(), (a, v) => a.Add(v), a => a.Value);
        Assert.Equal(rows.Min(r => r.D), actual);
    }

    [Fact]
    public void Min_Double_MatchesLinq()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.F), new Min<double>(), (a, v) => a.Add(v), a => a.Value);
        Assert.Equal(rows.Min(r => r.F), actual);
    }

    [Fact]
    public void Max_Int_MatchesLinq()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.I), new Max<int>(), (a, v) => a.Add(v), a => a.Value);
        Assert.Equal(rows.Max(r => r.I), actual);
    }

    [Fact]
    public void Max_Long_MatchesLinq()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.L), new Max<long>(), (a, v) => a.Add(v), a => a.Value);
        Assert.Equal(rows.Max(r => r.L), actual);
    }

    [Fact]
    public void Max_Decimal_MatchesLinq()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.D), new Max<decimal>(), (a, v) => a.Add(v), a => a.Value);
        Assert.Equal(rows.Max(r => r.D), actual);
    }

    [Fact]
    public void Max_Double_MatchesLinq()
    {
        var rows = Rows();
        var actual = Fold(rows.Select(r => r.F), new Max<double>(), (a, v) => a.Add(v), a => a.Value);
        Assert.Equal(rows.Max(r => r.F), actual);
    }

    [Fact]
    public void Min_And_Average_ReturnNull_ForAllNullGroup()
    {
        var nulls = new int?[] { null, null };
        Assert.Null(Fold(nulls, new Min<int>(), (a, v) => a.Add(v), a => a.Value));
        Assert.Null(Fold(nulls, new AverageDouble<int>(), (a, v) => a.Add(v), a => a.Value));
        Assert.Null(Fold(nulls, new Sum<int>(), (a, v) => a.Add(v), a => a.Value));
    }

    // ---- AccumulatingAggregateRowSource grouping ----

    public sealed record Item(string K, int V);

    private sealed class ListSource<T>(IEnumerable<T> items) : IRowSource<T>
    {
        public string Name => "list";
        public async IAsyncEnumerable<T> ReadAsync([EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                yield return item;
                await Task.Yield();
            }
        }
    }

    [Fact]
    public async Task AccumulatingAggregate_ProjectsEachGroupOnce_InFirstSeenKeyOrder()
    {
        var items = new[]
        {
            new Item("b", 1), new Item("a", 2), new Item("b", 3),
            new Item("c", 4), new Item("a", 5), new Item("b", 6),
        };
        var projectCalls = 0;
        var source = new AccumulatingAggregateRowSource<Item, string, CountAll, (string Key, long Count)>(
            "agg", new ListSource<Item>(items), i => i.K,
            () => new CountAll(),
            (acc, _) => { acc.Add(); return acc; },
            (k, acc) => { projectCalls++; return (k, acc.Value); });

        var result = new List<(string Key, long Count)>();
        await foreach (var row in source.ReadAsync(CancellationToken.None)) result.Add(row);

        Assert.Equal(new[] { ("b", 3L), ("a", 2L), ("c", 1L) }, result);
        Assert.Equal(3, projectCalls);
        Assert.Equal("agg", source.Name);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task AccumulatingAggregate_EmitsOneSeededRowForEmptyInput_OnlyWhenAsked(bool emitWhenEmpty, int expectedRows)
    {
        // Measured against SSIS: an Aggregate with no GroupBy column still emits one row (CountAll = 0)
        // for an empty input; a grouped Aggregate emits nothing.
        var source = new AccumulatingAggregateRowSource<Item, int, CountAll, long>(
            "agg", new ListSource<Item>([]), _ => 0,
            () => new CountAll(),
            (acc, _) => { acc.Add(); return acc; },
            (_, acc) => acc.Value,
            emitWhenEmpty: emitWhenEmpty);

        var result = new List<long>();
        await foreach (var row in source.ReadAsync(CancellationToken.None)) result.Add(row);

        Assert.Equal(expectedRows, result.Count);
        if (emitWhenEmpty) Assert.Equal(0L, Assert.Single(result));
    }
}
