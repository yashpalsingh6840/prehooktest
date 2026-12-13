using Etl.Core.Abstractions;

namespace Etl.Core.Pipeline;

/// <summary>
/// A Conditional Split output (or other routed output) that is not connected to anything: SSIS
/// silently drops the rows routed there, so this branch counts them and writes nothing. Kept as a
/// real branch (rather than removing it) so the router's 0-based branch index still lines up with
/// the branch list.
/// </summary>
public sealed class DiscardBranch<TRow>(string name) : IConditionalSplitBranch<TRow>
{
    public string Name => name;

    /// <summary>Rows routed here and dropped, for diagnostics only.</summary>
    public long Discarded { get; private set; }

    public void Add(TRow row, in RowContext ctx) => Discarded++;

    public int BufferedCount => 0;

    public Task<long> FlushAsync(IUnitOfWork uow, CancellationToken ct) => Task.FromResult(0L);
}
