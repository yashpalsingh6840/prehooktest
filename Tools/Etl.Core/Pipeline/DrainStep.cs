using System.Diagnostics;
using Etl.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace Etl.Core.Pipeline;

/// <summary>
/// A Data Flow Task with no sink at all -- <c>Source -> Row Count</c>, whose only job is to read every row
/// and leave its count in a package variable (the counting itself is done by a
/// <see cref="Etl.Core.Data.CountingRowSource{TRow}"/> wrapped around the source by the generated code).
/// Reads the source to exhaustion and discards the rows.
/// </summary>
public sealed class DrainStep<TRow>(string name, IRowSource<TRow> source, ILogger<DrainStep<TRow>> logger) : ILoadTask
{
    public string Name => name;

    public async Task<StepResult> RunAsync(IUnitOfWork uow, LoadContext load, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        long read = 0;
        await foreach (var _ in source.ReadAsync(ct)) read++;
        logger.LogInformation("{Step}: read {Rows} row(s) from '{Source}' and discarded them (count-only flow)", name, read, source.Name);
        return new StepResult(name, read, 0, stopwatch.Elapsed);
    }
}
