using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;

namespace Etl.Core.Data;

/// <summary>
/// Reshapes every row of another source into a different row type -- used where an SSIS component
/// hands its rows to another whose columns are named differently (a Sort's output alias feeding
/// a Union All input), so the next stage sees its own row type without any other change.
/// </summary>
public sealed class MappedRowSource<TIn, TOut>(string name, IRowSource<TIn> source, Func<TIn, TOut> map) : IRowSource<TOut>
{
    public string Name => name;

    public async IAsyncEnumerable<TOut> ReadAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var row in source.ReadAsync(ct))
            yield return map(row);
    }
}
