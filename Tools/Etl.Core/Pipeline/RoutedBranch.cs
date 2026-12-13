using Etl.Core.Abstractions;

namespace Etl.Core.Pipeline;

/// <summary>
/// One leaf of a Conditional Split that sits BEHIND a Multicast output. The Multicast copies every
/// row to every one of its branches, and one of those branches is itself a split that sends each
/// row to exactly one of its own outputs, so this wrapper forwards a row to its inner branch only
/// when the split's router selects this branch's index. Everything else (buffering, flushing,
/// counts) is the inner branch's own.
/// </summary>
public sealed class RoutedBranch<TRow>(IConditionalSplitBranch<TRow> inner, IRowRouter<TRow> router, int index)
    : IConditionalSplitBranch<TRow>
{
    public string Name => inner.Name;

    public void Add(TRow row, in RowContext ctx)
    {
        if (router.SelectBranch(row, in ctx) == index)
            inner.Add(row, in ctx);
    }

    public int BufferedCount => inner.BufferedCount;

    public Task<long> FlushAsync(IUnitOfWork uow, CancellationToken ct) => inner.FlushAsync(uow, ct);
}
