namespace Etl.Core.Data;

/// <summary>
/// A key-only Lookup cache, used when the Lookup copies no reference columns (only the match/no-match
/// decision matters). Holds keys alone, so it is far smaller than a full cache.
/// </summary>
public sealed class KeySetLookup<TKey, TValue>(HashSet<TKey> keys) : ILookupCache<TKey, TValue>
    where TKey : notnull
{
    public TValue this[TKey key]
    {
        get
        {
            if (keys.Contains(key)) return default!;
            throw new KeyNotFoundException($"Lookup key '{key}' not found.");
        }
    }

    public bool ContainsKey(TKey key) => keys.Contains(key);

    public bool TryGetValue(TKey key, out TValue value)
    {
        value = default!;
        return keys.Contains(key);
    }
}
