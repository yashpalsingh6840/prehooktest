using System;
using System.Threading;
using System.Threading.Tasks;

namespace Etl.Core.Abstractions;

/// <summary>A statement prepared once on the unit of work's connection, executed once per row.</summary>
public interface IPreparedSql : IAsyncDisposable
{
    Task<int> ExecuteAsync(object?[] values, CancellationToken ct);
}
