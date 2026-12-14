using System.Diagnostics;
using Etl.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace Etl.Core.Pipeline;

/// <summary>
/// One Data Flow Task shaped as a Conditional Split: one source, routed row-by-row to exactly
/// one of N branches (see IRowRouter&lt;TRow&gt;), each branch its own transform + destination.
///
/// Unlike DataFlowStep&lt;TRow,TEntity&gt;, this does NOT stream straight through to the sink --
/// IUnitOfWork exposes one shared SqlConnection/SqlTransaction for the whole package run, and
/// two SqlBulkCopy operations can't safely run concurrently against it. So every source row is
/// read and routed into its branch's in-memory buffer first (ConditionalSplitBranch.Add), and
/// only once the source is exhausted does each branch bulk-insert its own buffer, one at a time.
/// This trades true end-to-end streaming for correctness under the existing single-connection
/// design -- an explicit, accepted limitation, not an oversight.
/// </summary>
public sealed class ConditionalSplitStep<TRow>(
    string name,
    IRowSource<TRow> source,
    IRowRouter<TRow> router,
    IReadOnlyList<IConditionalSplitBranch<TRow>> branches,
    ILogger<ConditionalSplitStep<TRow>> logger,
    int flushThreshold = 100_000,
    bool failOnEmptySource = false) : ILoadTask
{
    public string Name => name;

    public async Task<StepResult> RunAsync(IUnitOfWork uow, LoadContext load, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        long read = 0;
        long written = 0;

        await foreach (var row in source.ReadAsync(ct))
        {
            var rowCtx = new RowContext(++read, load.StartedAtUtc, source.Name, load.StartedAtLocal) { Variables = load.Variables };
            var branch = branches[router.SelectBranch(row, in rowCtx)];
            branch.Add(row, in rowCtx);
            if (branch.BufferedCount >= flushThreshold)
                written += await FlushAsync(branch, uow, ct);
        }

        // Fails before the package's transaction commits (still inside the generated Program.cs's
        // own try block) rather than silently succeeding with an empty load -- same rule as DataFlowStep.
        if (read == 0)
        {
            if (failOnEmptySource)
                throw new InvalidOperationException(
                    $"{name}: source '{source.Name}' produced zero rows -- refusing to commit an empty load.");
            logger.LogWarning("{Step}: source '{Source}' produced zero rows", name, source.Name);
        }

        foreach (var branch in branches)
            written += await FlushAsync(branch, uow, ct);

        logger.LogInformation("{Step}: {Read:N0} read, {Written:N0} written across {Branches} branch(es) in {Ms} ms",
            name, read, written, branches.Count, stopwatch.ElapsedMilliseconds);

        return new StepResult(name, read, written, stopwatch.Elapsed);
    }

    private async Task<long> FlushAsync(IConditionalSplitBranch<TRow> branch, IUnitOfWork uow, CancellationToken ct)
    {
        var n = await branch.FlushAsync(uow, ct);
        if (n > 0) logger.LogInformation("{Step}/{Branch}: {Rows:N0} rows written", name, branch.Name, n);
        return n;
    }
}
