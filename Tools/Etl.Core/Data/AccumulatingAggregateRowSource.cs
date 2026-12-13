// Data/AccumulatingAggregateRowSource.cs
using Etl.Core.Abstractions;
namespace Etl.Core.Data;
public sealed class AccumulatingAggregateRowSource<TSourceRow, TKey, TAcc, TRow>(
    string name, IRowSource<TSourceRow> source, Func<TSourceRow, TKey> keySelector,
    Func<TAcc> seed, Func<TAcc, TSourceRow, TAcc> accumulate, Func<TKey, TAcc, TRow> project,
    IEqualityComparer<TKey>? keyComparer = null,
    // An Aggregate with no GroupBy column treats the whole input as ONE group and, measured against
    // SSIS, still emits that one row (seeded totals, e.g. CountAll = 0) when the input is empty.
    bool emitWhenEmpty = false) : IRowSource<TRow> where TKey : notnull
{
    public string Name => name;
    public async IAsyncEnumerable<TRow> ReadAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var groups = new Dictionary<TKey, TAcc>(keyComparer ?? EqualityComparer<TKey>.Default);
        var order = new List<TKey>();
        await foreach (var row in source.ReadAsync(ct))
        {
            var key = keySelector(row);
            if (!groups.TryGetValue(key, out var acc)) { acc = seed(); order.Add(key); }
            groups[key] = accumulate(acc, row);
        }
        if (emitWhenEmpty && order.Count == 0) yield return project(default!, seed());
        foreach (var key in order) yield return project(key, groups[key]);
    }
}
