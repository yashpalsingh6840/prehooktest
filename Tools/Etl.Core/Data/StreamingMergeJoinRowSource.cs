using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;

namespace Etl.Core.Data;

/// <summary>
/// A streaming Merge Join: the same join as <see cref="MergeJoinRowSource{TLeft,TRight,TKey,TRow}"/>,
/// but for two inputs that are ALREADY sorted by the join key. Reads both inputs as streams with a
/// one-row lookahead per side, and buffers only the current key's duplicate run on the right side,
/// so memory is bounded by the largest right-side duplicate run rather than by both full inputs.
///
/// <para>It does NOT sort. The caller guarantees each input is ordered ascending by the key under
/// <c>keyComparer</c> (the generator only selects this type when that holds: an OpenRowset source
/// whose generated SELECT carries the ORDER BY, or a source whose own output is declared sorted).
/// Out-of-order input is detected as it is read, because a key that decreases on either side
/// throws <see cref="InvalidOperationException"/> rather than silently producing a wrong join.</para>
///
/// <para>Output order, duplicate-key cross product, and the Inner / LeftOuter / FullOuter rules are
/// identical to <see cref="MergeJoinRowSource{TLeft,TRight,TKey,TRow}"/>, which is what the unit tests
/// compare it against.</para>
/// </summary>
public sealed class StreamingMergeJoinRowSource<TLeft, TRight, TKey, TRow>(
    string name,
    IRowSource<TLeft> leftSource,
    IRowSource<TRight> rightSource,
    Func<TLeft, TKey> leftKey,
    Func<TRight, TKey> rightKey,
    IComparer<TKey> keyComparer,
    MergeJoinType joinType,
    Func<TLeft?, TRight?, TRow> project) : IRowSource<TRow>
    where TLeft : class
    where TRight : class
{
    public string Name => name;

    public async IAsyncEnumerable<TRow> ReadAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await using var leftEnumerator = leftSource.ReadAsync(ct).GetAsyncEnumerator(ct);
        await using var rightEnumerator = rightSource.ReadAsync(ct).GetAsyncEnumerator(ct);
        var left = new Cursor<TLeft, TKey>(leftEnumerator, leftKey, keyComparer);
        var right = new Cursor<TRight, TKey>(rightEnumerator, rightKey, keyComparer);
        await left.AdvanceAsync();
        await right.AdvanceAsync();

        while (left.HasCurrent && right.HasCurrent)
        {
            var cmp = keyComparer.Compare(left.CurrentKey, right.CurrentKey);
            if (cmp < 0)
            {
                if (joinType != MergeJoinType.Inner) yield return project(left.Current, null);
                await left.AdvanceAsync();
            }
            else if (cmp > 0)
            {
                if (joinType == MergeJoinType.FullOuter) yield return project(null, right.Current);
                await right.AdvanceAsync();
            }
            else
            {
                // Buffer the right side's equal-key run (the only buffering this join does), then
                // match every left row with that same key against all of it: the standard cross
                // product for a non-unique key, identical to MergeJoinRowSource's own run handling.
                var runKey = right.CurrentKey;
                var run = new List<TRight>();
                while (right.HasCurrent && keyComparer.Compare(right.CurrentKey, runKey) == 0)
                {
                    run.Add(right.Current!);
                    await right.AdvanceAsync();
                }

                while (left.HasCurrent && keyComparer.Compare(left.CurrentKey, runKey) == 0)
                {
                    foreach (var r in run) yield return project(left.Current, r);
                    await left.AdvanceAsync();
                }
            }
        }

        // Drain whichever side remains. Each side is still read to its end even when its unmatched
        // rows are discarded (Inner), so an out-of-order tail is still detected rather than ignored.
        while (left.HasCurrent)
        {
            if (joinType != MergeJoinType.Inner) yield return project(left.Current, null);
            await left.AdvanceAsync();
        }

        while (right.HasCurrent)
        {
            if (joinType == MergeJoinType.FullOuter) yield return project(null, right.Current);
            await right.AdvanceAsync();
        }
    }

    /// <summary>One input's position: its current row, that row's key, and a check that keys never decrease.</summary>
    private sealed class Cursor<T, TKey2>(IAsyncEnumerator<T> enumerator, Func<T, TKey2> key, IComparer<TKey2> comparer)
        where T : class
    {
        private bool _hasPrevious;
        private TKey2 _previousKey = default!;

        public T? Current { get; private set; }
        public TKey2 CurrentKey { get; private set; } = default!;
        public bool HasCurrent { get; private set; }

        public async Task<bool> AdvanceAsync()
        {
            if (!await enumerator.MoveNextAsync())
            {
                Current = null;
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
