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
///
/// <paramref name="name"/> is the Lookup's own name (its SSIS component name). It appears in the error raised
/// when one fetched batch returns the same reference key more than once. Such a batch is refused rather than
/// resolved: FullCache keeps the first duplicate in SSIS's own read order, and a batch fetch cannot promise
/// that order, so this source fails loudly and names the strategy setting that switches the Lookup to FullCache.
/// Duplicates are checked within one fetched batch only; the same key in two different batches is not an error.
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
            {
                if (!dict.TryAdd(k, v))
                    throw new InvalidOperationException(
                        $"Lookup '{name}': reference key '{k}' was returned more than once in one batch, and the Batched strategy will not pick a winner. " +
                        "FullCache keeps the first duplicate in SSIS's own read order, which a batch fetch cannot reproduce. " +
                        $"Use FullCache for this Lookup via its strategy setting (Lookups:{name}:Strategy = FullCache), or remove the duplicate reference rows.");
            }
        }

        cache.Publish(dict);
    }
}
