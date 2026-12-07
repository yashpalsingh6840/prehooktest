using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;

namespace Etl.Core.Data;

/// <summary>
/// A streaming Microsoft.Merge: the same interleave as <see cref="MergeInterleaveRowSource{TRow,TKey}"/>
/// (every row from both sides, in overall key order, tied keys emitting the LEFT row first), but for
/// two inputs that are ALREADY sorted by the key. Reads both sides as streams with a one-row lookahead,
/// so no side is buffered in full.
///
/// <para>It does not sort. Each input must already be ascending by <c>keyComparer</c>; a key that
/// decreases on either side throws <see cref="InvalidOperationException"/> as it is read, rather than
/// silently emitting rows out of order.</para>
/// </summary>
public sealed class StreamingMergeInterleaveRowSource<TRow, TKey>(
    string name,
    IRowSource<TRow> leftSource,
    IRowSource<TRow> rightSource,
    Func<TRow, TKey> keySelector,
    IComparer<TKey> keyComparer) : IRowSource<TRow>
{
    public string Name => name;

    public async IAsyncEnumerable<TRow> ReadAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await using var leftEnumerator = leftSource.ReadAsync(ct).GetAsyncEnumerator(ct);
        await using var rightEnumerator = rightSource.ReadAsync(ct).GetAsyncEnumerator(ct);
        var left = new Cursor(leftEnumerator, keySelector, keyComparer);
        var right = new Cursor(rightEnumerator, keySelector, keyComparer);
        await left.AdvanceAsync();
        await right.AdvanceAsync();

        while (left.HasCurrent && right.HasCurrent)
        {
            if (keyComparer.Compare(left.CurrentKey, right.CurrentKey) <= 0)
            {
                yield return left.Current!;
                await left.AdvanceAsync();
            }
            else
            {
                yield return right.Current!;
                await right.AdvanceAsync();
            }
        }

        while (left.HasCurrent)
        {
            yield return left.Current!;
            await left.AdvanceAsync();
        }

        while (right.HasCurrent)
        {
            yield return right.Current!;
            await right.AdvanceAsync();
        }
    }

    /// <summary>One input's position: its current row, that row's key, and a check that keys never decrease.</summary>
    private sealed class Cursor(IAsyncEnumerator<TRow> enumerator, Func<TRow, TKey> key, IComparer<TKey> comparer)
    {
        private bool _hasPrevious;
        private TKey _previousKey = default!;

        public TRow? Current { get; private set; }
        public TKey CurrentKey { get; private set; } = default!;
        public bool HasCurrent { get; private set; }

        public async Task<bool> AdvanceAsync()
        {
            if (!await enumerator.MoveNextAsync())
            {
                Current = default;
                HasCurrent = false;
                return false;
            }

            var row = enumerator.Current;
            var rowKey = key(row);
            if (_hasPrevious && comparer.Compare(_previousKey, rowKey) > 0)
                throw new InvalidOperationException("input not sorted");

            _previousKey = rowKey;
            _hasPrevious = true;
            Current = row;
            CurrentKey = rowKey;
            HasCurrent = true;
            return true;
        }
    }
}
