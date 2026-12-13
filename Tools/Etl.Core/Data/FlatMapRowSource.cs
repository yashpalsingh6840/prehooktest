using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;

namespace Etl.Core.Data;

/// <summary>
/// Wraps another <see cref="IRowSource{TRow}"/>, yielding every output row <paramref name="map"/>
/// produces for each input row. One input may produce zero outputs (a filter), exactly one (1:1),
/// or many (1:N), so the wrapper expresses all three shapes with one type.
///
/// Built so an AI-authored component port (a <c>private partial IEnumerable&lt;TOut&gt; X(TIn row,
/// in RowContext ctx)</c> seam) can sit between a source and the rest of a flow without the flow
/// needing to know whether the port filters, maps or fans out.
///
/// Deliberately generic and not tied to any component -- a plain, reusable row transform over a
/// stream, not a bespoke type per feature.
/// </summary>
public sealed class FlatMapRowSource<TIn, TOut>(string name, IRowSource<TIn> source, Func<TIn, IEnumerable<TOut>> map) : IRowSource<TOut>
{
    public string Name => name;

    public async IAsyncEnumerable<TOut> ReadAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var row in source.ReadAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var output in map(row))
                yield return output;
        }
    }
}
