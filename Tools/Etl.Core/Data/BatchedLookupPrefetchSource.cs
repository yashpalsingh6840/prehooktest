using Etl.Core.Abstractions;

namespace Etl.Core.Data;

/// <summary>
/// A Lookup cache that is filled one batch at a time. Read by a <see cref="BatchedLookupPrefetchSource{TRow,TKey,TValue}"/>,
/// which publishes each batch's reference rows here before yielding that batch's rows downstream.
/// </summary>
public sealed class BatchedLookupCache<TKey, TValue> : ILookupCache<TKey, TValue> where TKey : notnull
{
    private Dictionary<TKey, TValue> _current = new();

    internal void Publish(Dictionary<TKey, TValue> batch) => _current = batch;

    public TValue this[TKey key] => _current[key];

    public bool ContainsKey(TKey key) => _current.ContainsKey(key);

    public bool TryGetValue(TKey key, out TValue value)
    {
        var found = _current.TryGetValue(key, out var v);
        value = v!;
        return found;
    }
}

/// <summary>
/// Reads <c>batchSize</c> rows, fetches the reference rows for their distinct keys in ONE query, publishes
/// them into the shared cache, then yields those rows. Downstream (filter/transform) reads the same cache.
///
/// Ordinal versus SQL-collation matching is decided by which key <paramref name="fetch"/> returns: a
/// reference-keyed fetch publishes under the reference key (ordinal), an incoming-keyed fetch publishes
/// under the incoming key (SQL collation decides the match). There is no separate flag.
/// </summary>
public sealed class BatchedLookupPrefetchSource<TRow, TKey, TValue>(
    string name,
    IRowSource<TRow> inner,
    Func<TRow, TKey?> incomingKey,
    Func<IReadOnlyCollection<TKey>, CancellationToken, Task<IReadOnlyList<(TKey Key, TValue Value)>>> fetch,
    BatchedLookupCache<TKey, TValue> cache,
    int batchSize) : IRowSource<TRow> where TKey : notnull
{
    public string Name => name;

    public async IAsyncEnumerable<TRow> ReadAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var buffer = new List<TRow>(batchSize);
        await foreach (var row in inner.ReadAsync(ct))
        {
            buffer.Add(row);
            if (buffer.Count < batchSize) continue;
            await PublishAsync(buffer, ct);
            foreach (var r in buffer) yield return r;
            buffer.Clear();
        }

        if (buffer.Count > 0)
        {
            await PublishAsync(buffer, ct);
            foreach (var r in buffer) yield return r;
        }
    }

    private async Task PublishAsync(List<TRow> rows, CancellationToken ct)
    {
        var keys = rows.Select(incomingKey).Where(k => k is not null).Select(k => k!).Distinct().ToList();
        var dict = new Dictionary<TKey, TValue>();
        if (keys.Count > 0)
        {
            foreach (var (k, v) in await fetch(keys, ct))
                dict.TryAdd(k, v); // first duplicate in the FETCH'S result order wins. That order is SQL Server's own (the OPENJSON join has no ORDER BY), so Batched matches SSIS's first-wins only when the reference query has no duplicate keys or returns them in a stable order. FullCache reads the same reference query in one scan, so the two strategies can differ on duplicated keys.
        }

        cache.Publish(dict);
    }
}
