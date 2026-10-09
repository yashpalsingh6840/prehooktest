using System.Globalization;
using Ssis.Runtime.Expressions;

namespace Svk.Core;

/// <summary>
/// Value synthesis and routing checks that make svk's sample data exercise the flow around a
/// source rather than just fill its columns (Phase 7.5 of the independent-review fix plan):
/// text that parses to the Data Conversion target type (with a deliberate unparseable share),
/// literals harvested from Conditional Split cases, and a count of how many generated rows reach
/// each split output, evaluated by the same oracle library gate 2 uses.
/// </summary>
public static class SampleDataBias
{
    /// <summary>One row in this many carries text that does NOT parse, so the conversion's
    /// failure path (IgnoreFailure turns it into NULL) is exercised too.</summary>
    public const int UnparseableEvery = 10;

    public const string UnparseableText = "not-a-value";

    public static bool IsUnparseableRow(int rowIndex) => rowIndex % UnparseableEvery == UnparseableEvery - 1;

    /// <summary>True for a Data Conversion target whose input is text that has to PARSE.</summary>
    public static bool IsParsedTarget(string target) =>
        target.ToLowerInvariant() is "i1" or "i2" or "i4" or "i8" or "ui1" or "ui2" or "ui4" or "ui8"
            or "r4" or "r8" or "numeric" or "decimal" or "bool" or "dbdate" or "dbtimestamp";

    /// <summary>Text that parses to <paramref name="target"/>; deterministic for a given rng.</summary>
    public static string ParseableValue(string target, Random rng) => target.ToLowerInvariant() switch
    {
        "i1" => rng.Next(1, 100).ToString(CultureInfo.InvariantCulture),
        "i2" or "ui1" or "ui2" => rng.Next(1, 30_000).ToString(CultureInfo.InvariantCulture),
        "i4" or "ui4" => rng.Next(1, 100_000).ToString(CultureInfo.InvariantCulture),
        "i8" or "ui8" => rng.Next(1, 1_000_000).ToString(CultureInfo.InvariantCulture),
        "r4" or "r8" or "numeric" or "decimal" =>
            $"{rng.Next(1, 1000)}.{rng.Next(0, 100):D2}",
        "bool" => rng.Next(2) == 1 ? "1" : "0",
        "dbdate" => new DateTime(2020, 1, 1).AddDays(rng.Next(0, 1500)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        "dbtimestamp" => new DateTime(2020, 1, 1).AddDays(rng.Next(0, 1500)).AddSeconds(rng.Next(0, 86_400))
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        _ => "Sample",
    };

    /// <summary>Collects the names a split expression references, and its string/number
    /// literals.</summary>
    public static void Harvest(ExprNode node, List<string> references, List<string> strings, List<double> numbers)
    {
        switch (node)
        {
            case StringLiteral sl: if (!strings.Contains(sl.Value)) strings.Add(sl.Value); break;
            case IntLiteral il: if (!numbers.Contains(il.Value)) numbers.Add(il.Value); break;
            case FloatLiteral fl: if (!numbers.Contains(fl.Value)) numbers.Add(fl.Value); break;
            case Reference r: if (!references.Contains(r.Name)) references.Add(r.Name); break;
            case FunctionCall fc: foreach (var a in fc.Args) Harvest(a, references, strings, numbers); break;
            case Cast c: Harvest(c.Operand, references, strings, numbers); break;
            case UnaryExpr u: Harvest(u.Operand, references, strings, numbers); break;
            case BinaryExpr b: Harvest(b.Left, references, strings, numbers); Harvest(b.Right, references, strings, numbers); break;
            case Conditional cn:
                Harvest(cn.Condition, references, strings, numbers);
                Harvest(cn.WhenTrue, references, strings, numbers);
                Harvest(cn.WhenFalse, references, strings, numbers);
                break;
        }
    }

    public static SsisType? MapType(string? pipelineType) => pipelineType?.ToLowerInvariant() switch
    {
        "wstr" => SsisType.WStr,
        "str" => SsisType.Str,
        "i2" => SsisType.I2,
        "i4" => SsisType.I4,
        "i8" => SsisType.I8,
        "r4" => SsisType.R4,
        "r8" => SsisType.R8,
        "numeric" or "decimal" => SsisType.Numeric,
        "bool" => SsisType.Bool,
        "dbdate" => SsisType.DbDate,
        "dbtimestamp" => SsisType.DbTimeStamp,
        _ => null,
    };

    /// <summary>Converts the text of a Data-Conversion-bound column the way the generated
    /// conversion does (NULL on any failure). Returns the typed value or a typed NULL.</summary>
    public static SsisValue ParseAs(string? text, string target)
    {
        var type = MapType(target) ?? SsisType.WStr;
        if (string.IsNullOrWhiteSpace(text)) return SsisValue.Null(type);
        text = text.Trim();
        switch (type)
        {
            case SsisType.I2 or SsisType.I4 or SsisType.I8:
                return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? SsisValue.OfInt(l, type) : SsisValue.Null(type);
            case SsisType.R4:
                return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? SsisValue.OfFloat(f) : SsisValue.Null(type);
            case SsisType.R8:
                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? SsisValue.OfDouble(d) : SsisValue.Null(type);
            case SsisType.Numeric:
                return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var m) ? SsisValue.OfDecimal(m) : SsisValue.Null(type);
            case SsisType.Bool:
                if (bool.TryParse(text, out var b)) return SsisValue.OfBool(b);
                return text == "1" ? SsisValue.OfBool(true) : text == "0" ? SsisValue.OfBool(false) : SsisValue.Null(type);
            case SsisType.DbDate or SsisType.DbTimeStamp:
                return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ? SsisValue.OfDate(dt, type) : SsisValue.Null(type);
            default:
                return SsisValue.OfString(text, type);
        }
    }

    /// <summary>A generated cell as the oracle sees it.</summary>
    public static SsisValue? ToSsisValue(object? raw, string? pipelineType, string? parseAs)
    {
        if (parseAs is not null && IsParsedTarget(parseAs))
            return ParseAs(raw is null ? null : Convert.ToString(raw, CultureInfo.InvariantCulture), parseAs);

        var type = MapType(pipelineType);
        if (raw is null) return type is { } t ? SsisValue.Null(t) : null;
        return raw switch
        {
            string s => SsisValue.OfString(s, type is SsisType.Str ? SsisType.Str : SsisType.WStr),
            sbyte or byte or short or int or long => SsisValue.OfInt(Convert.ToInt64(raw, CultureInfo.InvariantCulture), type switch { SsisType.I2 or SsisType.I8 => type.Value, _ => SsisType.I4 }),
            float f => SsisValue.OfFloat(f),
            double d => SsisValue.OfDouble(d),
            decimal m => SsisValue.OfDecimal(m),
            bool b => SsisValue.OfBool(b),
            DateOnly dateOnly => SsisValue.OfDate(dateOnly.ToDateTime(TimeOnly.MinValue), SsisType.DbDate),
            DateTime dt => SsisValue.OfDate(dt, SsisType.DbTimeStamp),
            _ => null,
        };
    }

    /// <summary>How many of <paramref name="rows"/> reach each output of the split, evaluated
    /// case by case in order (first true wins, the rest go to the default output). Rows whose
    /// expression cannot be evaluated are counted separately, never silently dropped.</summary>
    public static (Dictionary<string, int> PerOutput, int Unevaluated) RouteCounts(
        SplitProbe probe, IReadOnlyList<Dictionary<string, object?>> rows, Func<string, string?> columnType)
    {
        var counts = probe.Cases.ToDictionary(c => c.Output, _ => 0, StringComparer.Ordinal);
        counts[probe.DefaultOutputName] = 0;
        var unevaluated = 0;

        foreach (var row in rows)
        {
            var env = new Dictionary<string, SsisValue>(StringComparer.Ordinal);
            foreach (var reference in probe.References)
            {
                row.TryGetValue(reference.SourceColumn, out var raw);
                if (ToSsisValue(raw, columnType(reference.SourceColumn), reference.ParseAs) is { } value)
                    env[reference.Alias] = value;
            }

            var routed = probe.DefaultOutputName;
            var failed = false;
            foreach (var (output, expression) in probe.Cases)
            {
                SsisValue result;
                try { result = SsisExpression.Evaluate(expression, env); }
                catch (SsisExpressionError) { failed = true; break; }

                if (result.IsNull || result.Type != SsisType.Bool) { failed = true; break; }
                if (result.AsBool) { routed = output; break; }
            }

            if (failed) unevaluated++;
            else counts[routed]++;
        }

        return (counts, unevaluated);
    }
}
