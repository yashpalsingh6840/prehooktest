namespace Etl.Core.Data;

/// <summary>A fully materialised Lookup cache (CacheType 0, the default strategy).</summary>
public sealed class DictionaryLookupCache<TKey, TValue>(Dictionary<TKey, TValue> inner) : ILookupCache<TKey, TValue>
    where TKey : notnull
{
    public TValue this[TKey key] => inner[key];

    public bool ContainsKey(TKey key) => inner.ContainsKey(key);

    public bool TryGetValue(TKey key, out TValue value)
    {
        var found = inner.TryGetValue(key, out var v);
        value = v!;
        return found;
    }

    public int Count => inner.Count;
}
