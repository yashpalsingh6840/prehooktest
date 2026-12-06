using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using Etl.Core.Abstractions;
using Etl.Core.Csv;
using Etl.Core.Storage;
using Microsoft.Extensions.Logging;

namespace Etl.Core.Data;

/// <summary>
/// A Flat File Destination. Not transactional -- never touches <paramref name="uow"/>, since a
/// file write has no transaction to join (same read-side separation as <see cref="SqlRowSource{TRow}"/>).
/// Columns are matched by NAME (never ordinal) against each entity property, in the order the
/// flat file connection manager declares them -- that order is the real file layout, which need
/// not match the entity's own C# property order. A fixed-width column pads a short value with
/// spaces and silently truncates a long one (never errors), matching real SSIS behavior --
/// verified against a real run; see CLAUDE.md's Flat File Destination section for specifics.
/// </summary>
public sealed class FlatFileBulkSink<TEntity>(
    string filePath,
    bool overwrite,
    string? headerLine,
    IReadOnlyList<FlatFileColumnFormat> columns,
    ILogger<FlatFileBulkSink<TEntity>> logger,
    IFileStore? fileStore = null,
    int codePage = 65001,
    bool unicode = false) : IBulkSink<TEntity>
    where TEntity : class
{
    /// <summary>
    /// Compiled property getters keyed by (entity type, property name). PropertyInfo.GetValue ran
    /// once per cell on the write hot path; a compiled delegate does not, and is cached for the
    /// life of the process.
    /// </summary>
    private static readonly Dictionary<(Type, string), Func<object, object?>> Getters = new();

    private static Func<object, object?> Getter(Type t, string property)
    {
        lock (Getters)
        {
            if (Getters.TryGetValue((t, property), out var cached)) return cached;
            var pi = t.GetProperty(property, BindingFlags.Public | BindingFlags.Instance)
                ?? throw new InvalidOperationException($"{t.Name} has no public property '{property}'");
            var p = Expression.Parameter(typeof(object));
            var compiled = Expression.Lambda<Func<object, object?>>(
                Expression.Convert(Expression.Property(Expression.Convert(p, t), pi), typeof(object)), p).Compile();
            Getters[(t, property)] = compiled;
            return compiled;
        }
    }

    /// <summary>True once this instance has written. A later WriteAsync on the same instance appends
    /// (no second header, no second byte-order mark) -- this is how a Multicast/Conditional Split branch
    /// flushes in chunks into one file.</summary>
    private bool _hasWritten;

    public async Task<long> WriteAsync(IUnitOfWork uow, IAsyncEnumerable<TEntity> rows, CancellationToken ct)
    {
        var getters = columns
            .Select(c => (Format: c, Get: Getter(typeof(TEntity), c.PropertyName)))
            .ToArray();

        // Overwrite=true recreates the file; otherwise append to it (local store only -- an object
        // store cannot append and always replaces). The store creates any missing parent folder.
        var store = fileStore ?? LocalFileStore.Instance;
        CodePageSupport.EnsureRegistered();
        // A byte-order mark is written only when the file is created fresh (overwrite); an append
        // must not inject a second BOM into the middle of the file.
        Encoding encoding = unicode
            ? new UnicodeEncoding(bigEndian: false, byteOrderMark: overwrite && !_hasWritten)
            : codePage == 65001 ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false) : Encoding.GetEncoding(codePage);
        await using var stream = await store.OpenWriteAsync(filePath, append: !overwrite || _hasWritten, ct);
        await using var writer = new StreamWriter(stream, encoding, bufferSize: 1 << 16);

        if (!_hasWritten && !string.IsNullOrEmpty(headerLine))
            await writer.WriteAsync(headerLine);

        var line = new StringBuilder(256);
        long written = 0;
        await foreach (var row in rows.WithCancellation(ct))
        {
            line.Clear();
            foreach (var (format, get) in getters)
            {
                var raw = get(row)?.ToString() ?? "";
                line.Append(format.FixedWidth is { } width
                    ? (raw.Length >= width ? raw[..width] : raw.PadRight(width))
                    : raw);
                line.Append(format.Delimiter);
            }
            writer.Write(line);   // synchronous into the 64 KB buffer; the stream flushes asynchronously below
            written++;
        }

        await writer.FlushAsync(ct);
        _hasWritten = true;
        logger.LogInformation("{File}: flat file write complete, {Rows:N0} rows", filePath, written);
        return written;
    }
}
