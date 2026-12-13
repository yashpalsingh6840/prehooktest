using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;

namespace Etl.Core.Data;

/// <summary>
/// The read-side translation of an SSIS Sort with "Remove rows with duplicate sort values" ticked:
/// buffers the whole source, sorts it ascending by the key, then drops every row whose key equals
/// the one before it (keeping the first). Only the KEY columns decide what counts as a duplicate --
/// a row that differs elsewhere but shares its key is still removed, exactly like the SSIS
/// component. The sort is stable, so "the first" is the first in source order.
/// </summary>
public sealed class DistinctRowSource<TRow, TKey>(
    string name,
    IRowSource<TRow> source,
    Func<TRow, TKey> key,
    IComparer<TKey> comparer) : IRowSource<TRow>
{
    public string Name => name;

    public async IAsyncEnumerable<TRow> ReadAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var list = new List<TRow>();
        await foreach (var row in source.ReadAsync(ct)) list.Add(row);

        // List.Sort is unstable; order by (key, original index) to keep source order among equals.
        var indexed = list.Select((row, i) => (row, i)).ToList();
        indexed.Sort((a, b) =>
        {
            var c = comparer.Compare(key(a.row), key(b.row));
            return c != 0 ? c : a.i.CompareTo(b.i);
        });

        var havePrevious = false;
        TKey previous = default!;
        foreach (var (row, _) in indexed)
        {
            ct.ThrowIfCancellationRequested();
            var k = key(row);
            if (havePrevious && comparer.Compare(previous, k) == 0) continue;
            previous = k;
            havePrevious = true;
            yield return row;
        }
    }
}
