using Ssis.Extract.Model.Pipeline;
using Ssis.Extract.Model.Shared;

namespace Ssis.Extract.Codegen;

/// <summary>
/// Emits the reference-table cache scaffold for a Lookup component, e.g.
/// LoadX.Mapping.LookupCustomerCache, with three strategies behind one shape (plan P2.5, Appendix E):
/// <list type="bullet">
/// <item><c>LoadAsync&lt;TKey&gt;</c> -- the full-cache dictionary (CacheType 0, or any Lookup whose
/// estimate fits).</item>
/// <item><c>LoadKeysAsync</c> -- key-only, for a Lookup that copies no columns (KeySet).</item>
/// <item><c>BatchQuery</c> + <c>FetchAsync</c> -- per-batch fetch of only the keys a batch needs
/// (Batched). CacheType 1 and 2 always use it, because the SQL collation decides the match there.</item>
/// </list>
/// The Lookup's own reference query is emitted once as <c>Query</c>, and <c>EstimatedBytesPerRow</c>
/// lets the runtime choose a strategy from the real row count.
///
/// Only the join key and the copied columns are kept in <c>ReferenceRow</c>. Reference columns are
/// read by POSITION in the Lookup's own SELECT list (the only ordering this tool has evidence for).
/// The key and copied columns are read at their positions and nothing else is read.
/// </summary>
public static class LookupCacheEmitter
{
    private static readonly Dictionary<string, string> BatchSqlTypes = new(StringComparer.Ordinal)
    {
        ["int"] = "int",
        ["long"] = "bigint",
        ["short"] = "smallint",
        ["string"] = "nvarchar(4000)",
        ["Guid"] = "uniqueidentifier",
        ["DateTime"] = "datetime2",
        ["bool"] = "bit",
        ["decimal"] = "decimal(38,10)",
    };

    /// <summary>The SQL type a batched key is bound as, or null when the key CLR type cannot be
    /// batched (Appendix E.3) -- such a Lookup is FullCache only.</summary>
    public static string? BatchSqlTypeFor(string? keyClrType) =>
        keyClrType is not null && BatchSqlTypes.TryGetValue(keyClrType, out var sqlType) ? sqlType : null;

    /// <param name="copiedColumns">The reference columns the Lookup copies into its output (its
    /// CopyFromReferenceColumn values). Null means "keep every mapped column" (scaffold only).</param>
    /// <param name="referenceKeyColumn">The reference-table column the join key matches, or null when
    /// no join key is resolved (then only the full-cache scaffold is emitted).</param>
    /// <param name="keyClrType">The join key's CLR type, from the input column.</param>
    public static EmitResult Emit(string ns, string cacheClassName, PipelineComponentSpec lookupComponent,
        string? referenceKeyColumn = null, string? keyClrType = null, IReadOnlyCollection<string>? copiedColumns = null)
    {
        var payload = lookupComponent.Lookup;
        if (payload is null)
        {
            return new EmitResult([], [new GenerationGap(cacheClassName, $"'{lookupComponent.Name}' has no Lookup payload")]);
        }

        if (string.IsNullOrEmpty(payload.SqlCommand))
        {
            return new EmitResult([], [new GenerationGap(cacheClassName, $"Lookup '{lookupComponent.Name}' has no SqlCommand -- cannot build a reference-table cache")]);
        }

        var cacheType = payload.CacheTypeRaw ?? 0;
        if (cacheType is not (0 or 1 or 2))
        {
            return new EmitResult([], [new GenerationGap(cacheClassName,
                $"Lookup '{lookupComponent.Name}' has CacheType={payload.CacheTypeRaw} -- not a recognized SSIS cache type (0 full, 1 partial, 2 none)")]);
        }

        var batchSqlType = BatchSqlTypeFor(keyClrType);
        var keyed = referenceKeyColumn is not null && keyClrType is not null;
        if (cacheType != 0 && batchSqlType is null)
        {
            return new EmitResult([], [new GenerationGap(cacheClassName,
                $"Lookup '{lookupComponent.Name}' has CacheType={cacheType}, which needs the Batched strategy, but its join key type '{keyClrType ?? "(none)"}' cannot be batched (only a single int/long/short/string/Guid/DateTime/bool/decimal key is supported)")]);
        }

        // See PackageGenerator.MakeColumnIdentifierResolver's own doc comment. The value side of
        // PackageGenerator's own OutputToReferenceColumn map (consumed by
        // LookupJoinExpressionBuilder.Build, via bare PackageGenerator.SanitizeIdentifier at the
        // reference site) is the identical raw reference-column name resolved here.
        var identifierOf = PackageGenerator.MakeColumnIdentifierResolver();
        var copied = copiedColumns is null ? null : new HashSet<string>(copiedColumns, StringComparer.Ordinal);

        var gaps = new List<GenerationGap>();
        var propertyLines = new List<string>();
        var readRowLines = new List<string>();
        long estimatedBytesPerRow = 48;
        string? keyIdentifier = null;
        for (var index = 0; index < payload.ReferenceColumns.Count; index++)
        {
            var col = payload.ReferenceColumns[index];
            var isKey = keyed && string.Equals(col.Name, referenceKeyColumn, StringComparison.Ordinal);
            var isKept = copied is null || isKey || copied.Contains(col.Name);
            if (!isKept) continue;

            var type = SsisPipelineTypeMap.Resolve(CsvRowEmitter.ToPipelineTypeKey(col.DataType ?? ""));
            if (type is null)
            {
                gaps.Add(new GenerationGap($"{cacheClassName}.{col.Name}", $"unmapped reference column data type '{col.DataType}'"));
                continue;
            }

            var identifier = identifierOf(col.Name);
            if (isKey) keyIdentifier = identifier;
            if (propertyLines.Count > 0) propertyLines.Add("");
            var initializer = type.ClrTypeName == "string" ? " = \"\";" : "";
            propertyLines.Add($"        public {type.ClrTypeName} {identifier} {{ get; set; }}{initializer}");
            readRowLines.Add($"        {identifier} = reader.GetFieldValue<{type.ClrTypeName}>({index} + offset),");
            estimatedBytesPerRow += EstimatedBytes(type.ClrTypeName, col.Length);
        }

        if (propertyLines.Count == 0)
        {
            if (gaps.Count == 0) gaps.Add(new GenerationGap(cacheClassName, "no reference columns could be generated"));
            return new EmitResult([], gaps);
        }

        // A keyed Lookup whose key column never resolved to a property cannot be batched or keyed.
        if (keyed && keyIdentifier is null)
        {
            return new EmitResult([], [new GenerationGap(cacheClassName,
                $"Lookup '{lookupComponent.Name}' join key column '{referenceKeyColumn}' is not one of its mapped reference columns")]);
        }

        var copiesNothing = copied is not null && copied.Count == 0;
        var emitBatch = keyed && batchSqlType is not null;
        var emitKeySet = keyed && copiesNothing;
        var cacheTypeText = cacheType switch { 1 => "partial cache", 2 => "no cache", _ => "full cache" };

        var lines = new List<string>();
        lines.Add("using System.Data.Common;");
        if (emitBatch) lines.Add("using System.Text.Json;");
        lines.Add("using Microsoft.Data.SqlClient;");
        lines.Add("");
        lines.Add($"namespace {ns};");
        lines.Add("");
        lines.Add($"/// <summary>Reference data for the '{lookupComponent.Name}' Lookup ({cacheTypeText}). Holds only the join key and the copied columns.</summary>");
        lines.Add($"public static class {cacheClassName}");
        lines.Add("{");
        lines.Add("    public sealed class ReferenceRow");
        lines.Add("    {");
        lines.AddRange(propertyLines);
        lines.Add("    }");
        lines.Add("");
        lines.Add($"    /// <summary>Estimated in-memory size of one ReferenceRow, for LookupStrategySelector.Choose.</summary>");
        lines.Add($"    public const long EstimatedBytesPerRow = {estimatedBytesPerRow};");
        lines.Add("");
        lines.Add("    /// <summary>The Lookup's own reference query, verbatim from the package.</summary>");
        lines.Add($"    public const string Query = {ProgramEmitter.CSharpSqlLiteral(payload.SqlCommand, "        ")};");
        lines.Add("");
        lines.Add("    private static ReferenceRow ReadRow(DbDataReader reader, int offset) => new ReferenceRow");
        lines.Add("    {");
        lines.AddRange(readRowLines);
        lines.Add("    };");
        lines.Add("");

        if (emitBatch)
        {
            var sqlTypeArg = "keySqlType";
            var keyColumnSql = "[" + referenceKeyColumn!.Replace("]", "]]") + "]";
            string batchExpr;
            if (cacheType == 0)
            {
                // Appendix E.3, CacheType 0: the match is on the reference key, so a case-different
                // incoming key misses the ordinal dictionary (FetchAsync keys its rows by the reference key).
                batchExpr = $"{CSharpStringLiteral("SELECT r.* FROM (")} + Query + {CSharpStringLiteral($") AS r WHERE r.{keyColumnSql} IN (SELECT k FROM OPENJSON(@keys) WITH (k ")} + {sqlTypeArg} + {CSharpStringLiteral(" '$'));")};";
            }
            else
            {
                // Appendix E.3, CacheType 1/2: the match is on the incoming key, so the SQL collation decides.
                batchExpr = $"{CSharpStringLiteral("SELECT k.k AS __incoming_key, r.* FROM OPENJSON(@keys) WITH (k ")} + {sqlTypeArg} + {CSharpStringLiteral(" '$') AS k JOIN (")} + Query + {CSharpStringLiteral($") AS r ON r.{keyColumnSql} = k.k;")};";
            }

            lines.Add("    /// <summary>The batched fetch query for one batch of join keys (Appendix E.3).</summary>");
            lines.Add($"    public static string BatchQuery(string {sqlTypeArg}) =>");
            lines.Add($"        {batchExpr}");
            lines.Add("");
        }

        lines.Add("    public static async Task<Dictionary<TKey, ReferenceRow>> LoadAsync<TKey>(");
        lines.Add("        string connectionString, Func<ReferenceRow, TKey> keySelector, CancellationToken ct)");
        lines.Add("        where TKey : notnull");
        lines.Add("    {");
        lines.Add("        var result = new Dictionary<TKey, ReferenceRow>();");
        lines.Add("        await using var connection = new SqlConnection(connectionString);");
        lines.Add("        await connection.OpenAsync(ct);");
        lines.Add("        await using var command = connection.CreateCommand();");
        lines.Add("        command.CommandText = Query;");
        lines.Add("        await using var reader = await command.ExecuteReaderAsync(ct);");
        lines.Add("        while (await reader.ReadAsync(ct))");
        lines.Add("        {");
        lines.Add("            var row = ReadRow(reader, 0);");
        // FIRST duplicate wins, and this is MEASURED against real SSIS (2026-09-02), not
        // assumed: a full-cache Lookup whose reference query returned Canada twice
        // (CountryCode CA then CA-DUP) resolved every matching row to CA. This line used to be
        // "result[keySelector(row)] = row", i.e. LAST wins, which would have produced CA-DUP on
        // that same data -- silently different joined values on every duplicated key, with no
        // error and no gap.
        lines.Add("            result.TryAdd(keySelector(row), row);");
        lines.Add("        }");
        lines.Add("        return result;");
        lines.Add("    }");

        if (emitKeySet)
        {
            lines.Add("");
            lines.Add($"    /// <summary>Key-only load for a Lookup that copies no columns (KeySet, Appendix E.1).</summary>");
            lines.Add($"    public static async Task<HashSet<{keyClrType}>> LoadKeysAsync(string connectionString, CancellationToken ct)");
            lines.Add("    {");
            lines.Add($"        var keys = new HashSet<{keyClrType}>();");
            lines.Add("        await using var connection = new SqlConnection(connectionString);");
            lines.Add("        await connection.OpenAsync(ct);");
            lines.Add("        await using var command = connection.CreateCommand();");
            lines.Add("        command.CommandText = Query;");
            lines.Add("        await using var reader = await command.ExecuteReaderAsync(ct);");
            lines.Add("        while (await reader.ReadAsync(ct))");
            lines.Add("        {");
            lines.Add($"            keys.Add(ReadRow(reader, 0).{keyIdentifier});");
            lines.Add("        }");
            lines.Add("        return keys;");
            lines.Add("    }");
        }

        if (emitBatch)
        {
            lines.Add("");
            lines.Add("    /// <summary>Fetches only the reference rows for one batch of join keys (Appendix E.3). Called by");
            lines.Add("    /// BatchedLookupPrefetchSource; the fetch's own key is what the batch is published under.</summary>");
            lines.Add($"    public static async Task<IReadOnlyList<({keyClrType} Key, ReferenceRow Value)>> FetchAsync(");
            lines.Add($"        string connectionString, IReadOnlyCollection<{keyClrType}> keys, CancellationToken ct)");
            lines.Add("    {");
            lines.Add($"        var result = new List<({keyClrType} Key, ReferenceRow Value)>();");
            lines.Add("        await using var connection = new SqlConnection(connectionString);");
            lines.Add("        await connection.OpenAsync(ct);");
            lines.Add("        await using var command = connection.CreateCommand();");
            lines.Add($"        command.CommandText = BatchQuery(\"{batchSqlType}\");");
            lines.Add("        command.Parameters.Add(new SqlParameter(\"@keys\", System.Data.SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(keys) });");
            lines.Add("        await using var reader = await command.ExecuteReaderAsync(ct);");
            lines.Add("        while (await reader.ReadAsync(ct))");
            lines.Add("        {");
            if (cacheType == 0)
            {
                lines.Add("            var row = ReadRow(reader, 0);");
                lines.Add($"            result.Add((row.{keyIdentifier}, row));");
            }
            else
            {
                // Column 0 is the incoming key the SQL join matched on, so the batch is published
                // under the incoming key and the SQL collation decides the match (Appendix E.2).
                lines.Add("            var row = ReadRow(reader, 1);");
                lines.Add($"            result.Add((reader.GetFieldValue<{keyClrType}>(0), row));");
            }
            lines.Add("        }");
            lines.Add("        return result;");
            lines.Add("    }");
        }

        lines.Add("}");

        return new EmitResult([new GeneratedFile($"Mapping/{cacheClassName}.cs", Rendering.JoinLines(lines))], gaps);
    }

    /// <summary>Appendix E.1's per-column size estimate. An unbounded or unknown string length is
    /// costed at 4000 characters, the same ceiling the batched key parameter uses.</summary>
    private static long EstimatedBytes(string clrType, int? length) => clrType switch
    {
        "string" => 2L * (length is > 0 ? length.Value : 4000) + 26,
        "short" => 2,
        "int" or "float" => 4,
        "long" or "double" or "DateTime" => 8,
        "decimal" or "Guid" => 16,
        "bool" => 1,
        _ => 8,
    };

    private static string CSharpStringLiteral(string value) =>
        "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";
}
