// Data/AccumulatingAggregateRowSource.cs
using Etl.Core.Abstractions;
namespace Etl.Core.Data;
public sealed class AccumulatingAggregateRowSource<TSourceRow, TKey, TAcc, TRow>(
    string name, IRowSource<TSourceRow> source, Func<TSourceRow, TKey> keySelector,
    Func<TAcc> seed, Func<TAcc, TSourceRow, TAcc> accumulate, Func<TKey, TAcc, TRow> project,
    IEqualityComparer<TKey>? keyComparer = null) : IRowSource<TRow> where TKey : notnull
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
        foreach (var key in order) yield return project(key, groups[key]);
    }
}
