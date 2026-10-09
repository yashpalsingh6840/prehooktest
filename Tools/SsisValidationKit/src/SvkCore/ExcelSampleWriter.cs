using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;

namespace Svk.Core;

/// <summary>
/// Writes a real, openable .xlsx workbook for an Excel Source touch point -- unlike a delimited
/// flat file or a SQL seed script, a renamed/reformatted CSV cannot stand in for this: Etl.Core's
/// own <c>ExcelRowSource{TRow}</c> reads via ExcelDataReader against genuine OOXML zip/XML
/// structure, so the sample data has to actually BE a workbook. Values are read back on the
/// generated side purely by ORDINAL POSITION (a raw <c>IDataRecord.GetName</c> throws for
/// ExcelDataReader, per <c>ExcelRowSource</c>'s own doc comment -- there is no by-name lookup to
/// fall back on), so columns here are written in exactly <paramref name="columns"/>' own order --
/// the same order the generated reader's own positional mapping expects.
/// </summary>
public static class ExcelSampleWriter
{
    public static void Write(string path, string worksheetName, bool hasHeaderRow, IReadOnlyList<ColumnSchema> columns, List<Dictionary<string, object?>> rows)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add(SanitizeWorksheetName(worksheetName));

        var rowIndex = 1;
        if (hasHeaderRow)
        {
            for (var col = 0; col < columns.Count; col++)
            {
                sheet.Cell(rowIndex, col + 1).Value = columns[col].Name;
            }
            rowIndex++;
        }

        foreach (var row in rows)
        {
            for (var col = 0; col < columns.Count; col++)
            {
                SetCellValue(sheet.Cell(rowIndex, col + 1), row[columns[col].Name]);
            }
            rowIndex++;
        }

        // Fixed document properties, so two runs write the same workbook metadata.
        var fixedStamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        workbook.Properties.Created = fixedStamp;
        workbook.Properties.Modified = fixedStamp;
        workbook.Properties.Author = "svk";
        workbook.Properties.LastModifiedBy = "svk";

        workbook.SaveAs(path);
        Normalize(path);
    }

    /// <summary>Makes the .xlsx byte-stable across runs (Phase 7.5): rewrites the archive with
    /// fixed entry timestamps in a fixed order, and replaces the random GUID in the core-properties
    /// part name (<c>.psmdcp</c>) with a constant, in the entry name and in every relationship or
    /// content-type reference to it. The content is otherwise untouched.</summary>
    internal static void Normalize(string path)
    {
        var guidPattern = new Regex(@"[0-9a-fA-F]{32}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.Compiled);
        const string stableName = "svk-core-properties";
        var fixedTime = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var entries = new List<(string Name, byte[] Data)>();
        using (var read = ZipFile.OpenRead(path))
        {
            foreach (var entry in read.Entries)
            {
                using var stream = entry.Open();
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                entries.Add((entry.FullName, buffer.ToArray()));
            }
        }

        // The GUID that names the core-properties part, found from the part's own name.
        var guids = entries.Where(e => e.Name.EndsWith(".psmdcp", StringComparison.OrdinalIgnoreCase))
            .Select(e => guidPattern.Match(e.Name)).Where(m => m.Success).Select(m => m.Value).ToList();

        string Rename(string text) => guids.Aggregate(text, (current, guid) => current.Replace(guid, stableName, StringComparison.OrdinalIgnoreCase));

        var rewritten = entries.Select(e =>
        {
            var name = Rename(e.Name);
            var isText = name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);
            var data = e.Data;
            if (isText)
            {
                var text = Rename(Encoding.UTF8.GetString(e.Data));
                // The package-level relationships carry a random 16-hex relationship id
                // ("R04af86e6ef9c42cb"); nothing else references it, so number them in order.
                if (name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
                {
                    var next = 0;
                    var seen = new Dictionary<string, string>(StringComparer.Ordinal);
                    text = Regex.Replace(text, "Id=\"R[0-9a-fA-F]{16}\"", m =>
                    {
                        if (!seen.TryGetValue(m.Value, out var replacement)) seen[m.Value] = replacement = $"Id=\"Rsvk{next++}\"";
                        return replacement;
                    });
                }
                data = Encoding.UTF8.GetBytes(text);
            }
            return (Name: name, Data: data);
        })
        // [Content_Types].xml first, as the format expects, then a stable ordinal order.
        .OrderBy(e => e.Name == "[Content_Types].xml" ? 0 : 1).ThenBy(e => e.Name, StringComparer.Ordinal)
        .ToList();

        File.Delete(path);
        using var write = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, data) in rewritten)
        {
            var entry = write.CreateEntry(name, CompressionLevel.Optimal);
            entry.LastWriteTime = fixedTime;
            using var stream = entry.Open();
            stream.Write(data, 0, data.Length);
        }
    }

    /// <summary>Excel worksheet names cap at 31 characters and reject <c>[ ] : * ? / \</c>
    /// outright -- ClosedXML itself THROWS on an illegal name rather than silently sanitizing it,
    /// so this has to happen before the name ever reaches <c>Worksheets.Add</c>.</summary>
    private static string SanitizeWorksheetName(string name)
    {
        var illegal = "[]:*?/\\";
        var cleaned = new string(name.Select(c => illegal.Contains(c) ? '_' : c).ToArray());
        if (cleaned.Length == 0) return "Sheet1";
        return cleaned.Length > 31 ? cleaned[..31] : cleaned;
    }

    /// <summary>Every numeric shape is written as a plain double -- matching ExcelDataReader's own
    /// observed cell typing (double/string/DateTime/bool/null only, per <c>ExcelRowSource</c>'s
    /// doc comment), the same real component behavior this whole sample-data feature exists to
    /// reproduce, not the C# type the pipeline schema happens to name.</summary>
    private static void SetCellValue(IXLCell cell, object? value)
    {
        switch (value)
        {
            case null:
                break; // leave blank -- a real NULL cell, no special marker needed
            case string s:
                cell.Value = s;
                break;
            case bool b:
                cell.Value = b;
                break;
            case DateOnly d:
                cell.Value = d.ToDateTime(TimeOnly.MinValue);
                break;
            case DateTime dt:
                cell.Value = dt;
                break;
            case DateTimeOffset dto:
                cell.Value = dto.DateTime;
                break;
            case TimeSpan ts:
                cell.Value = ts;
                break;
            case Guid g:
                cell.Value = g.ToString();
                break;
            case sbyte or byte or short or int or long or float or double or decimal:
                cell.Value = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                break;
            default:
                cell.Value = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                break;
        }
    }
}
