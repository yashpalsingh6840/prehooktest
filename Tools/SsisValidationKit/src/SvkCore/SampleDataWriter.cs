using System.Globalization;
using System.Text;
using Ssis.Extract.Model.Shared;

namespace Svk.Core;

/// <summary>
/// Writes a package's synthetic sample data to disk: a CSV per Flat File/Excel source, a
/// CREATE TABLE + INSERT script per SQL-shaped source, a runnable schema.sql covering every
/// destination table, and (for any Lookup with a resolvable join key) a reference-table seed
/// sharing keys with the main flow so both the match and no-match paths get exercised.
/// </summary>
public static class SampleDataWriter
{
    public static List<string> Write(PackagePlan plan, string outDir, int rows, int seed)
    {
        Directory.CreateDirectory(outDir);
        var written = new List<string>();
        var keyPoolsByInputColumn = new Dictionary<string, SharedKeyPool>(StringComparer.OrdinalIgnoreCase);

        foreach (var lookup in plan.Lookups)
        {
            written.Add(WriteLookupReference(plan, lookup, outDir, rows, seed, keyPoolsByInputColumn));
        }

        var joinPools = BuildJoinPools(plan, rows, seed);
        var generated = new Dictionary<string, List<Dictionary<string, object?>>>(StringComparer.Ordinal);
        var sqlFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var src in plan.Sources)
        {
            written.Add(WriteSource(plan, src, outDir, rows, seed, keyPoolsByInputColumn, joinPools, generated, sqlFileNames));
        }

        written.AddRange(BuildRoutingReport(plan, generated));

        var schemaLines = WriteDestinations(plan, outDir, written);
        if (schemaLines.Count > 0)
        {
            File.WriteAllText(Path.Combine(outDir, "schema.sql"), string.Join("\n\n", schemaLines) + "\n");
            written.Add("schema.sql (every destination table in this package)");
        }

        return written;
    }

    private static string WriteLookupReference(PackagePlan plan, LookupTouchPoint lookup, string outDir, int rows, int seed, Dictionary<string, SharedKeyPool> keyPoolsByInputColumn)
    {
        if (lookup.JoinKey is not { } jk)
        {
            return $"lookup '{lookup.ComponentName}': no join key declared in the .dtsx -- skipped (needs a confirmed Tier-1 decision, see ssisx generate's own decisions.json mechanism)";
        }

        var refType = lookup.ReferenceColumns.FirstOrDefault(c => string.Equals(c.Name, jk.ReferenceColumn, StringComparison.OrdinalIgnoreCase));
        var keyRng = ValueSynthesizer.RngFor(plan.PackageName, lookup.ComponentName, jk.ReferenceColumn, seed, rowIndex: 0);
        var pool = new SharedKeyPool(
            matchableCount: Math.Max(3, rows / 3),
            mainFlowOnlyCount: Math.Max(2, rows / 5),
            keyFactory: r => ValueSynthesizer.Synthesize(refType?.PipelineDataType ?? "i4", refType?.Length, refType?.Precision, refType?.Scale, r, allowNull: false)
                             ?? r.Next(1, 100_000),
            rng: keyRng);
        keyPoolsByInputColumn[jk.InputColumn] = pool;

        var refColumns = lookup.ReferenceColumns.Count > 0
            ? lookup.ReferenceColumns
            : [new ColumnSchema(jk.ReferenceColumn, "i4", null, null, null)];

        var fromTable = Naming.TryExtractSingleFromTable(lookup.SqlCommand);
        var refTableName = Naming.NormalizeTableName(fromTable ?? lookup.ComponentName);

        var refRows = new List<Dictionary<string, object?>>();
        for (var i = 0; i < pool.ReferenceTableKeys.Count; i++)
        {
            var row = GenerateRow(plan.PackageName, lookup.ComponentName, refColumns, seed, i, keyPoolsByInputColumn: null);
            row[jk.ReferenceColumn] = pool.ReferenceTableKeys[i];
            refRows.Add(row);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"-- Reference table for Lookup '{lookup.ComponentName}'.");
        sb.AppendLine(fromTable is null
            ? "-- Table name below is a best-effort fallback (no single FROM/JOIN table found in the reference query) -- rename before use."
            : "-- Table name resolved from the Lookup's own reference query.");
        sb.AppendLine($"-- Seeded so ~70% of the main flow's own '{jk.InputColumn}' values match a row here (match path) and the rest deliberately don't (no-match path).");
        sb.AppendLine();
        sb.Append(RenderSqlSeed(refTableName, refColumns, refRows));

        var refPath = Path.Combine(outDir, $"{Naming.SafeFileName(lookup.ComponentName)}.reference.sql");
        File.WriteAllText(refPath, sb.ToString());
        return $"lookup reference '{lookup.ComponentName}' -> {Path.GetFileName(refPath)} (table {refTableName}, {refRows.Count} rows)";
    }

    private static string WriteSource(
        PackagePlan plan, SourceTouchPoint src, string outDir, int rows, int seed, Dictionary<string, SharedKeyPool> keyPoolsByInputColumn,
        Dictionary<(string Source, string Column), (JoinKeyPool Pool, bool IsLeft)> joinPools,
        Dictionary<string, List<Dictionary<string, object?>>> generated, HashSet<string> sqlFileNames)
    {
        // The generated Excel Source reader has no null-handling at all (ssisx generate tracks
        // no nullability for this source type -- CLAUDE.md's own "remaining known gaps" list),
        // so it calls IExcelDataReader.GetDouble/GetString unconditionally and throws on a blank
        // cell. A null-injected row would make this "directly usable" sample actively broken more
        // often than not, so Excel is the one source kind synthesized with allowNull: false.
        var allowNull = src.Kind is not TouchPointKind.ExcelSource;
        var rowsData = new List<Dictionary<string, object?>>();
        for (var i = 0; i < rows; i++)
        {
            rowsData.Add(GenerateRow(plan.PackageName, src.ComponentName, src.Columns, seed, i, keyPoolsByInputColumn, allowNull, src.Hints, joinPools));
        }
        generated[src.ComponentName] = rowsData;

        if (src.Kind is TouchPointKind.FlatFileSource && IsFixedWidthWithoutHeader(src.Format))
        {
            var txtPath = Path.Combine(outDir, $"{Naming.SafeFileName(src.ComponentName)}.txt");
            File.WriteAllText(txtPath, RenderFixedWidth(src.Format!, rowsData));
            return $"{src.Kind} '{src.ComponentName}' -> {Path.GetFileName(txtPath)} ({rows} rows, fixed-width layout from the connection manager's own column widths)";
        }

        if (src.Kind is TouchPointKind.ExcelSource)
        {
            var worksheetName = (src.TargetTableOrFile ?? src.ComponentName).TrimEnd('$');
            var hasHeaderRow = src.ExcelHasHeaderRow ?? true;
            var xlsxPath = Path.Combine(outDir, $"{Naming.SafeFileName(src.ComponentName)}.xlsx");
            ExcelSampleWriter.Write(xlsxPath, worksheetName, hasHeaderRow, src.Columns, rowsData);
            return $"{src.Kind} '{src.ComponentName}' -> {Path.GetFileName(xlsxPath)} (worksheet '{worksheetName}', {rows} rows)";
        }

        if (src.Kind is TouchPointKind.FlatFileSource)
        {
            var csvPath = Path.Combine(outDir, $"{Naming.SafeFileName(src.ComponentName)}.csv");
            File.WriteAllText(csvPath, RenderCsv(src.Columns, rowsData));
            return $"{src.Kind} '{src.ComponentName}' -> {Path.GetFileName(csvPath)} ({rows} rows)";
        }

        var tableName = Naming.NormalizeTableName(src.TargetTableOrFile ?? src.ComponentName);
        // Named after the queried table (what a person looks for), not the component; a second
        // source reading the same table falls back to the component name so nothing overwrites.
        var tableFileStem = Naming.SafeFileName(tableName.Replace("[", "").Replace("]", ""));
        var sqlStem = sqlFileNames.Add(tableFileStem) ? tableFileStem : Naming.SafeFileName(src.ComponentName);
        sqlFileNames.Add(sqlStem);
        var sqlPath = Path.Combine(outDir, $"{sqlStem}.sql");
        File.WriteAllText(sqlPath, RenderSqlSeed(tableName, src.Columns, rowsData));
        return $"{src.Kind} '{src.ComponentName}' -> {Path.GetFileName(sqlPath)} (table {tableName}, {rows} rows)";
    }

    private static List<string> WriteDestinations(PackagePlan plan, string outDir, List<string> written)
    {
        var schemaLines = new List<string>();
        if (plan.Destinations.Count == 0) return schemaLines;

        schemaLines.Add(
            $"-- Destination schema for package '{plan.PackageName}' -- built from spec.json's own ExternalMetadataColumns.\n" +
            "-- No .dtsx carries primary-key/nullability/identity information; PK lines are INFERRED, not authoritative -- verify before relying on them.");

        foreach (var dest in plan.Destinations)
        {
            var tableName = Naming.NormalizeTableName(dest.TableName ?? dest.ComponentName);
            var ddl = SchemaEmitter.RenderCreateTable(tableName, dest.Columns, dest.PrimaryKey);
            schemaLines.Add(ddl);

            var expectedPath = Path.Combine(outDir, $"{Naming.SafeFileName(dest.ComponentName)}.expected.sql");
            File.WriteAllText(expectedPath, ddl + "\n");
            written.Add($"destination '{dest.ComponentName}' -> {Path.GetFileName(expectedPath)} (table {tableName})");
        }

        return schemaLines;
    }

    private static Dictionary<string, object?> GenerateRow(
        string packageName, string componentName, IReadOnlyList<ColumnSchema> columns, int seed, int rowIndex,
        Dictionary<string, SharedKeyPool>? keyPoolsByInputColumn, bool allowNull = true, SourceHints? hints = null,
        Dictionary<(string Source, string Column), (JoinKeyPool Pool, bool IsLeft)>? joinPools = null)
    {
        var row = new Dictionary<string, object?>();
        foreach (var col in columns)
        {
            if (joinPools is not null && joinPools.TryGetValue((componentName, col.Name), out var join))
            {
                row[col.Name] = join.IsLeft ? join.Pool.LeftKey(rowIndex) : join.Pool.RightKey(rowIndex);
                continue;
            }

            // A value harvested from a downstream split case wins over a Lookup key pool that is
            // keyed by column NAME alone (the pool cannot tell which source feeds the Lookup).
            if (hints is not null && col.PipelineDataType is not null
                && hints.Preferred.TryGetValue(col.Name, out var earlyPreferred) && earlyPreferred.Count > 0 && rowIndex % 5 < 3)
            {
                hints.ParseAs.TryGetValue(col.Name, out var earlyTarget);
                if (ConvertPreferred(earlyPreferred[rowIndex % earlyPreferred.Count], col.PipelineDataType, earlyTarget) is { } early)
                {
                    row[col.Name] = early;
                    continue;
                }
            }

            if (keyPoolsByInputColumn is not null && keyPoolsByInputColumn.TryGetValue(col.Name, out var pool))
            {
                row[col.Name] = pool.MainFlowKeyForRow(rowIndex);
                continue;
            }

            if (col.PipelineDataType is null)
            {
                row[col.Name] = null;
                continue;
            }

            var rng = ValueSynthesizer.RngFor(packageName, componentName, col.Name, seed, rowIndex);
            if (hints is not null)
            {
                hints.ParseAs.TryGetValue(col.Name, out var parseTarget);
                // 3 rows in 5 take a value harvested from a downstream split case, so every
                // output is reachable; the rest keep the ordinary (or parseable) synthesis.
                if (hints.Preferred.TryGetValue(col.Name, out var preferred) && preferred.Count > 0 && rowIndex % 5 < 3
                    && ConvertPreferred(preferred[rowIndex % preferred.Count], col.PipelineDataType, parseTarget) is { } chosen)
                {
                    row[col.Name] = chosen;
                    continue;
                }

                if (parseTarget is not null)
                {
                    row[col.Name] = SampleDataBias.IsUnparseableRow(rowIndex)
                        ? SampleDataBias.UnparseableText
                        : SampleDataBias.ParseableValue(parseTarget, rng);
                    continue;
                }
            }

            row[col.Name] = ValueSynthesizer.Synthesize(col.PipelineDataType, col.Length, col.Precision, col.Scale, rng, allowNull);
        }
        return row;
    }

    /// <summary>A harvested literal as a value for one column: a string stays a string (only for
    /// text columns), a number is rendered as text for a text/parsed column or cast to the
    /// column's own numeric type. Null when the literal does not fit the column.</summary>
    private static object? ConvertPreferred(object literal, string? pipelineType, string? parseTarget)
    {
        var isText = pipelineType is null || pipelineType.ToLowerInvariant() is "wstr" or "str";
        if (literal is string s) return isText && parseTarget is null ? s : null;
        if (literal is not double n) return null;
        if (isText) return n % 1 == 0 ? ((long)n).ToString(CultureInfo.InvariantCulture) : n.ToString(CultureInfo.InvariantCulture);
        return pipelineType!.ToLowerInvariant() switch
        {
            "i2" => (short)n,
            "i4" => (int)n,
            "i8" => (long)n,
            "r4" => (float)n,
            "r8" => n,
            "numeric" or "decimal" => (decimal)n,
            _ => null,
        };
    }

    private static Dictionary<(string Source, string Column), (JoinKeyPool Pool, bool IsLeft)> BuildJoinPools(PackagePlan plan, int rows, int seed)
    {
        var pools = new Dictionary<(string, string), (JoinKeyPool, bool)>();
        foreach (var join in plan.Joins)
        {
            var left = plan.Sources.FirstOrDefault(s => s.ComponentName == join.LeftSource);
            var right = plan.Sources.FirstOrDefault(s => s.ComponentName == join.RightSource);
            var leftColumn = left?.Columns.FirstOrDefault(c => c.Name == join.LeftColumn);
            if (left is null || right is null || leftColumn is null) continue;

            string? parseTarget = null;
            left.Hints?.ParseAs.TryGetValue(join.LeftColumn, out parseTarget);
            var rng = ValueSynthesizer.RngFor(plan.PackageName, join.JoinComponentName, join.LeftColumn, seed, rowIndex: 0);
            var pool = new JoinKeyPool(
                matchableCount: Math.Max(3, rows / 2),
                onlyCount: Math.Max(2, rows / 5),
                keyFactory: r => parseTarget is not null
                    ? SampleDataBias.ParseableValue(parseTarget, r)
                    : ValueSynthesizer.Synthesize(leftColumn.PipelineDataType ?? "i4", leftColumn.Length, leftColumn.Precision, leftColumn.Scale, r, allowNull: false) ?? r.Next(1, 100_000),
                rng: rng);
            pools[(join.LeftSource, join.LeftColumn)] = (pool, true);
            pools[(join.RightSource, join.RightColumn)] = (pool, false);
        }
        return pools;
    }

    /// <summary>Lines for the sample-data report: how many rows reach each Conditional Split
    /// output, and how many rows are deliberately unparseable for a Data Conversion. A split
    /// output that receives no sample row at all is a WARNING -- that branch is untested.</summary>
    private static List<string> BuildRoutingReport(PackagePlan plan, Dictionary<string, List<Dictionary<string, object?>>> generated)
    {
        var lines = new List<string>();
        foreach (var src in plan.Sources.Where(s => s.Hints is { ParseAs.Count: > 0 }))
        {
            if (!generated.TryGetValue(src.ComponentName, out var rowsData)) continue;
            foreach (var (column, target) in src.Hints!.ParseAs)
            {
                var bad = rowsData.Count(r => r.TryGetValue(column, out var v)
                    && SampleDataBias.ParseAs(Convert.ToString(v, CultureInfo.InvariantCulture), target).IsNull);
                lines.Add($"data conversion: '{src.ComponentName}'.'{column}' is converted to {target}; {rowsData.Count - bad} of {rowsData.Count} sample rows parse, {bad} deliberately do not (exercising the failure path)");
            }
        }

        foreach (var probe in plan.Splits)
        {
            if (!probe.Evaluable || !generated.TryGetValue(probe.SourceComponentName, out var rowsData))
            {
                lines.Add($"split '{probe.ComponentName}': routing not checked -- a referenced column does not trace to a single source (for example a Derived Column output)");
                continue;
            }

            var source = plan.Sources.First(s => s.ComponentName == probe.SourceComponentName);
            var (perOutput, unevaluated) = SampleDataBias.RouteCounts(probe, rowsData, name => source.Columns.FirstOrDefault(c => c.Name == name)?.PipelineDataType);
            lines.Add($"split '{probe.ComponentName}': {rowsData.Count} rows from '{probe.SourceComponentName}' -> "
                      + string.Join(", ", perOutput.Select(kv => $"{kv.Key}={kv.Value}"))
                      + (unevaluated > 0 ? $" ({unevaluated} not evaluable)" : ""));
            foreach (var (output, count) in perOutput)
                if (count == 0)
                    lines.Add($"WARNING: split '{probe.ComponentName}' output '{output}' receives 0 of {rowsData.Count} sample rows -- that branch is not exercised by this data");
        }
        return lines;
    }

    /// <summary>Mirrors Ssis.Extract.Codegen.FlatFileRuntimeShape.IsFixedWidthWithoutHeader
    /// exactly, deliberately DUPLICATED rather than referenced -- SvkCore's own governance
    /// boundary (see SvkCore.csproj) forbids a ProjectReference to Ssis.Extract.Codegen. Keep
    /// both in sync by hand if the detection rule ever changes.</summary>
    private static bool IsFixedWidthWithoutHeader(FlatFileFormatSpec? format) =>
        format is not null
        && format.Format is "FixedWidth" or "RaggedRight"
        && format.ColumnNamesInFirstDataRow != true;

    /// <summary>Writes one line per row, positional (no delimiter), padded/truncated to each
    /// column's own connection-manager-declared MaximumWidth -- the real, measured SSIS
    /// convention for a fixed-width column (right-pad a short value with spaces, silently
    /// TRUNCATE an over-length one, never error; see CLAUDE.md's "Flat File Destination"
    /// section, and Etl.Core's own FlatFileBulkSink, which applies the identical rule on the
    /// write side). A column with no declared width (i.e. one still carrying a delimiter -- the
    /// ragged trailing column, in every evidenced real package) is written unpadded, "whatever
    /// the synthesized value is". Column widths come from the FLAT FILE CONNECTION MANAGER
    /// (format.Columns), never from ColumnSchema.Length -- the two are independently populated
    /// in the source .dtsx and are not guaranteed to agree.</summary>
    private static string RenderFixedWidth(FlatFileFormatSpec format, List<Dictionary<string, object?>> rows)
    {
        var plans = format.Columns
            .Select(c => (c.ObjectName, Width: c.MaximumWidth is int w && string.IsNullOrEmpty(c.ColumnDelimiterDecoded) ? (int?)w : null))
            .ToList();

        var sb = new StringBuilder();
        for (var i = 0; i < (format.HeaderRowsToSkip ?? 0); i++)
        {
            // A control/header record SSIS itself skips on read -- a genuine fixed-width source
            // never has a column-name header (see IsFixedWidthWithoutHeader), only literal
            // skipped lines. "SKIP" is a placeholder, matching ssisx generate's own
            // SampleDataEmitter.EmitFixedWidth convention so both tools' output reads the same way.
            sb.Append("SKIP\r\n");
        }
        foreach (var row in rows)
        {
            var line = string.Concat(plans.Select(p =>
            {
                var raw = row.TryGetValue(p.ObjectName, out var v) ? FormatValue(v) : "";
                return p.Width is int w ? (raw.Length >= w ? raw[..w] : raw.PadRight(w)) : raw;
            }));
            sb.Append(line).Append("\r\n");
        }
        return sb.ToString();
    }

    private static string RenderCsv(IReadOnlyList<ColumnSchema> columns, List<Dictionary<string, object?>> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", columns.Select(c => CsvField(c.Name))));
        foreach (var row in rows)
        {
            sb.AppendLine(string.Join(",", columns.Select(c => CsvField(FormatValue(row[c.Name])))));
        }
        return sb.ToString();
    }

    private static string CsvField(string? value)
    {
        value ??= "";
        return value.Contains(',') || value.Contains('"') || value.Contains('\n')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }

    private static string RenderSqlSeed(string tableName, IReadOnlyList<ColumnSchema> columns, List<Dictionary<string, object?>> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine(SchemaEmitter.RenderCreateTable(tableName, columns, primaryKey: null));
        sb.AppendLine();
        var columnList = string.Join(", ", columns.Select(c => $"[{c.Name}]"));
        foreach (var row in rows)
        {
            var values = string.Join(", ", columns.Select(c => SqlLiteral(row[c.Name])));
            sb.AppendLine($"INSERT INTO {tableName} ({columnList}) VALUES ({values});");
        }
        return sb.ToString();
    }

    private static string FormatValue(object? value) => value switch
    {
        null => "",
        DateOnly d => d.ToString("yyyy-MM-dd"),
        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss"),
        DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm:ss zzz"),
        TimeSpan ts => ts.ToString(@"hh\:mm\:ss"),
        bool b => b ? "1" : "0",
        decimal dec => dec.ToString(CultureInfo.InvariantCulture),
        float f => f.ToString(CultureInfo.InvariantCulture),
        double db => db.ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    private static string SqlLiteral(object? value) => value switch
    {
        null => "NULL",
        string s => "N'" + s.Replace("'", "''") + "'",
        DateOnly d => $"'{d:yyyy-MM-dd}'",
        DateTime dt => $"'{dt:yyyy-MM-dd HH:mm:ss}'",
        DateTimeOffset dto => $"'{dto:yyyy-MM-dd HH:mm:ss zzz}'",
        TimeSpan ts => $"'{ts:hh\\:mm\\:ss}'",
        bool b => b ? "1" : "0",
        decimal dec => dec.ToString(CultureInfo.InvariantCulture),
        float f => f.ToString(CultureInfo.InvariantCulture),
        double db => db.ToString(CultureInfo.InvariantCulture),
        Guid g => $"'{g}'",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL",
    };
}
