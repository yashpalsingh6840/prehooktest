using Etl.Core.Abstractions;

namespace Etl.Core.Pipeline;

/// <summary>
/// The translation of a <c>Microsoft.RowCount</c> that sits on a Conditional Split / Multicast branch
/// (mid-chain, or as the branch's dead end): counts every row routed to the branch and writes the
/// total into <see cref="PackageVariables"/> when the branch is flushed -- i.e. once the source is
/// fully drained, matching <see cref="Etl.Core.Data.CountingRowSource{TRow}"/>. Wraps the branch's real
/// inner branch (or a <see cref="DiscardBranch{TRow}"/> for a count-only dead end).
/// </summary>
public sealed class CountingBranch<TRow>(IConditionalSplitBranch<TRow> inner, PackageVariables variables, string variableName)
    : IConditionalSplitBranch<TRow>
{
    private int _count;

    public string Name => inner.Name;

    public void Add(TRow row, in RowContext ctx)
    {
        _count++;
        inner.Add(row, in ctx);
    }

    public int BufferedCount => inner.BufferedCount;

    public async Task<long> FlushAsync(IUnitOfWork uow, CancellationToken ct)
    {
        // Set on every flush (a threshold flush mid-run gives a running total; the final flush gives the real one).
        variables.Set(variableName, _count);
        return await inner.FlushAsync(uow, ct);
    }
}
