namespace Etl.Core.Data;

/// <summary>
/// A Lookup's reference cache, independent of how it is held (fully materialised, key-set only, or
/// a per-batch prefetch). The indexer throws <see cref="KeyNotFoundException"/> on a miss, matching
/// SSIS's fail-on-no-match default.
/// </summary>
public interface ILookupCache<TKey, TValue> where TKey : notnull
{
    TValue this[TKey key] { get; }
    bool ContainsKey(TKey key);
    bool TryGetValue(TKey key, out TValue value);
}
