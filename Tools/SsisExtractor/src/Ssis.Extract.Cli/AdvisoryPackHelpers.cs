using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Ssis.Extract.Cli;

/// <summary>One method's own generated-code coverage, read from a cobertura file.</summary>
internal sealed record MethodCoverage(string Class, string Method, string File, int UncoveredLines, int TotalLines, double LinePct);

/// <summary>
/// One package's own generated-code coverage. <see cref="HasRun"/> is false when no
/// <c>TestResults/*/coverage.cobertura.xml</c> exists yet; <see cref="OwnLinePct"/> is null when a run
/// exists but no generated-code line could be matched to this package.
/// </summary>
internal sealed record CoverageRecord(string Package, bool HasRun, double? OwnLinePct, double? OwnBranchPct,
    bool MeetsTarget, string? Reason, IReadOnlyList<MethodCoverage> LowestMethods);

/// <summary>A generated file's package-relative path and its lines, as the maintainability scan sees them.</summary>
internal sealed record ScannedLines(string RelPath, string[] Lines);

/// <summary>One maintainability hit, before it is turned into a finding.</summary>
internal sealed record MaintainabilityHit(string Rule, string File, int Line, string Snippet);

/// <summary>
/// Own generated-code coverage for advisory-pack. Parsing mirrors <c>CoverageGapsCommand</c>
/// (own classes = those whose source resolves under the package's generated folder; Etl.Core and the
/// .Tests project fall outside it). That command's helpers are private and it is not part of this
/// change, so the logic is repeated here rather than shared.
/// </summary>
internal static class AdvisoryCoverage
{
    public const int Target = 80;
    public const int LowestMethodCount = 10;

    private static readonly StringComparison PathCompare =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly Regex ConditionCoverage = new(@"\((\d+)/(\d+)\)", RegexOptions.Compiled);

    public static CoverageRecord Compute(string genRoot, string package)
    {
        var packageDir = Path.Combine(genRoot, package);
        var resultsDir = Path.Combine(genRoot, package + ".Tests", "TestResults");
        var coverageFile = Directory.Exists(resultsDir)
            ? Directory.EnumerateFiles(resultsDir, "coverage.cobertura.xml", SearchOption.AllDirectories)
                .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                .ThenBy(f => f, StringComparer.Ordinal)
                .FirstOrDefault()
            : null;
        if (coverageFile is null)
            return new CoverageRecord(package, false, null, null, false, "no coverage run yet", Array.Empty<MethodCoverage>());

        long covered = 0, total = 0, branchCovered = 0, branchTotal = 0;
        var methods = new List<MethodCoverage>();
        foreach (var cls in XDocument.Load(coverageFile).Descendants("class"))
        {
            var filename = (string?)cls.Attribute("filename");
            if (string.IsNullOrWhiteSpace(filename)) continue;
            var full = ResolveOwnPath(packageDir, package, filename);
            if (full is null) continue;

            var rel = Path.GetRelativePath(packageDir, full).Replace('\\', '/');
            var simpleClass = SimpleName((string?)cls.Attribute("name") ?? string.Empty);

            foreach (var line in cls.Element("lines")?.Elements("line") ?? Enumerable.Empty<XElement>())
            {
                total++;
                if ((int?)line.Attribute("hits") > 0) covered++;
                if ((string?)line.Attribute("branch") == "true")
                {
                    var m = ConditionCoverage.Match((string?)line.Attribute("condition-coverage") ?? string.Empty);
                    if (m.Success)
                    {
                        branchCovered += int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                        branchTotal += int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                    }
                }
            }

            foreach (var method in cls.Element("methods")?.Elements("method") ?? Enumerable.Empty<XElement>())
            {
                var lines = method.Descendants("line")
                    .Select(l => (Number: (int?)l.Attribute("number"), Hits: (int?)l.Attribute("hits")))
                    .Where(x => x.Number is not null)
                    .Select(x => (Number: x.Number!.Value, x.Hits))
                    .ToList();

                var uncovered = lines.Where(x => x.Hits == 0).Select(x => x.Number).Distinct().ToArray();
                if (uncovered.Length == 0) continue;
                var all = lines.Select(x => x.Number).Distinct().ToArray();
                var pct = (all.Length - uncovered.Length) * 100.0 / all.Length;

                methods.Add(new MethodCoverage(simpleClass, (string?)method.Attribute("name") ?? "?", rel,
                    uncovered.Length, all.Length, Round1(pct)));
            }
        }

        if (total == 0)
            return new CoverageRecord(package, true, null, null, false,
                "coverage file lists no generated-code lines for this package", Array.Empty<MethodCoverage>());

        var lowest = methods
            .OrderBy(m => m.LinePct)
            .ThenByDescending(m => m.UncoveredLines)
            .ThenBy(m => m.File, StringComparer.Ordinal)
            .ThenBy(m => m.Class, StringComparer.Ordinal)
            .ThenBy(m => m.Method, StringComparer.Ordinal)
            .Take(LowestMethodCount)
            .ToList();

        return new CoverageRecord(
            package,
            HasRun: true,
            OwnLinePct: Round1(covered * 100.0 / total),
            OwnBranchPct: branchTotal > 0 ? Round1(branchCovered * 100.0 / branchTotal) : null,
            MeetsTarget: covered * 100 >= (long)Target * total,
            Reason: null,
            LowestMethods: lowest);
    }

    private static double Round1(double value) => Math.Round(value, 1, MidpointRounding.AwayFromZero);

    /// <summary>Mirrors CoverageGapsCommand.ResolveOwnPath: a path only when it lies under this package's folder.</summary>
    private static string? ResolveOwnPath(string packageDir, string package, string filename)
    {
        var norm = filename.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        var prefix = Path.GetFullPath(packageDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        var driveRooted = norm.Length > 1 && norm[1] == ':';
        if (!driveRooted)
        {
            var direct = Path.GetFullPath(Path.IsPathRooted(norm) ? norm : Path.Combine(packageDir, norm));
            if (direct.StartsWith(prefix, PathCompare)) return direct;
        }

        var segments = norm.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var idx = Array.LastIndexOf(segments, package);
        if (idx < 0 || idx == segments.Length - 1) return null;

        return Path.GetFullPath(Path.Combine(packageDir, Path.Combine(segments[(idx + 1)..])));
    }

    /// <summary>Mirrors CoverageGapsCommand.SimpleName.</summary>
    private static string SimpleName(string classFullName)
    {
        var cut = classFullName.LastIndexOfAny(new[] { '.', '+', '/' });
        var name = cut >= 0 ? classFullName[(cut + 1)..] : classFullName;
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }
}

/// <summary>
/// Maintainability rules for advisory-pack (category <c>maintainability</c>, all informational):
/// LONG-METHOD, DUPLICATE-BLOCK and MAGIC-NUMBER. Input is one package's own generated files, so the
/// .Tests project and Etl.Core are never seen here. Each rule reports at most <see cref="CapPerRule"/>
/// hits per package.
/// </summary>
internal static class AdvisoryMaintainability
{
    public const int LongMethodLines = 80;
    public const int DuplicateWindowLines = 8;
    public const int MagicNumberThreshold = 1000;
    public const int CapPerRule = 25;

    private static readonly Regex MemberSignature = new(
        @"^\s*(?:(?:public|internal|private|protected|static|async|override|virtual|sealed|partial|new|extern|unsafe)\s+)+[^=;{}]*?\b([A-Za-z_]\w*)\s*\(",
        RegexOptions.Compiled);
    private static readonly Regex TypeDeclaration = new(@"\b(class|record|struct|interface|enum)\b", RegexOptions.Compiled);
    private static readonly Regex ConstOrReadonly = new(@"\b(const|readonly)\b", RegexOptions.Compiled);
    private static readonly Regex StringLiteral = new(@"""(?:[^""\\]|\\.)*""", RegexOptions.Compiled);
    private static readonly Regex NumberLiteral = new(@"(?<![\w.])(\d[\d_]*)(\.\d+)?[lLuUfFdDmM]*(?!\w)", RegexOptions.Compiled);

    public static List<MaintainabilityHit> Scan(IReadOnlyList<ScannedLines> files)
    {
        var hits = new List<MaintainabilityHit>();
        hits.AddRange(LongMethods(files).Take(CapPerRule));
        hits.AddRange(DuplicateBlocks(files).Take(CapPerRule));
        hits.AddRange(MagicNumbers(files).Take(CapPerRule));
        return hits;
    }

    private static List<MaintainabilityHit> LongMethods(IReadOnlyList<ScannedLines> files)
    {
        var hits = new List<MaintainabilityHit>();
        foreach (var file in files)
        {
            var lines = file.Lines;
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (IsComment(line) || TypeDeclaration.IsMatch(line)) continue;
                var m = MemberSignature.Match(line);
                if (!m.Success) continue;

                var open = FindOpeningBrace(lines, i);
                if (open < 0) continue;
                var close = ReadBlockClose(lines, open);
                if (close < 0) continue;

                var length = close - i + 1;
                if (length > LongMethodLines)
                    hits.Add(new MaintainabilityHit("LONG-METHOD", file.RelPath, i + 1,
                        $"method '{m.Groups[1].Value}' spans {length} lines (threshold {LongMethodLines})"));

                // Members nested inside this method (local functions) are part of it; do not report them again.
                i = close;
            }
        }
        return hits;
    }

    /// <summary>
    /// Runs of <see cref="DuplicateWindowLines"/> consecutive significant lines (trimmed, non-blank,
    /// non-comment) that occur at two or more places in the package. A run that also extends the
    /// occurrence before it is reported once, from its earliest window, and extended as far as every
    /// occurrence still matches.
    /// </summary>
    private static List<MaintainabilityHit> DuplicateBlocks(IReadOnlyList<ScannedLines> files)
    {
        var sigText = new string[files.Count][];
        var sigLine = new int[files.Count][];
        for (var f = 0; f < files.Count; f++)
        {
            var text = new List<string>();
            var number = new List<int>();
            var lines = files[f].Lines;
            for (var i = 0; i < lines.Length; i++)
            {
                var t = lines[i].Trim();
                if (t.Length == 0 || t.StartsWith("//", StringComparison.Ordinal)) continue;
                text.Add(t);
                number.Add(i + 1);
            }
            sigText[f] = text.ToArray();
            sigLine[f] = number.ToArray();
        }

        const int w = DuplicateWindowLines;
        var keys = new string[files.Count][];
        var occurrences = new Dictionary<string, List<(int File, int Index)>>(StringComparer.Ordinal);
        for (var f = 0; f < files.Count; f++)
        {
            var count = Math.Max(0, sigText[f].Length - w + 1);
            keys[f] = new string[count];
            for (var k = 0; k < count; k++)
            {
                var key = string.Join("\n", sigText[f], k, w);
                keys[f][k] = key;
                if (!occurrences.TryGetValue(key, out var list))
                    occurrences[key] = list = new List<(int, int)>();
                list.Add((f, k));
            }
        }

        var found = new List<(int File, int Index, int Span, List<(int File, int Index)> Occ)>();
        foreach (var occ in occurrences.Values)
        {
            if (occ.Count < 2) continue;
            var (f0, k0) = occ[0];

            var extendsBack = k0 > 0 && occ.All(o => o.Index > 0 && keys[o.File][o.Index - 1] == keys[f0][k0 - 1]);
            if (extendsBack) continue;

            var extra = 0;
            while (occ.All(o => o.Index + extra + 1 < keys[o.File].Length) &&
                   occ.All(o => keys[o.File][o.Index + extra + 1] == keys[f0][k0 + extra + 1]))
                extra++;

            found.Add((f0, k0, w + extra, occ));
        }

        var hits = new List<MaintainabilityHit>();
        foreach (var g in found.OrderBy(g => g.File).ThenBy(g => g.Index))
        {
            var first = g.Occ.OrderBy(o => o.File).ThenBy(o => o.Index).First();
            var locations = g.Occ.OrderBy(o => o.File).ThenBy(o => o.Index)
                .Select(o => $"{files[o.File].RelPath}:{sigLine[o.File][o.Index]}")
                .ToList();
            var shown = string.Join(", ", locations.Take(5));
            if (locations.Count > 5) shown += $" (+{locations.Count - 5} more)";

            hits.Add(new MaintainabilityHit("DUPLICATE-BLOCK", files[first.File].RelPath,
                sigLine[first.File][first.Index],
                $"{g.Span} consecutive lines repeated {g.Occ.Count} times at {shown}; first line: {sigText[first.File][first.Index]}"));
        }
        return hits;
    }

    private static List<MaintainabilityHit> MagicNumbers(IReadOnlyList<ScannedLines> files)
    {
        var hits = new List<MaintainabilityHit>();
        foreach (var file in files)
        {
            for (var i = 0; i < file.Lines.Length; i++)
            {
                var line = file.Lines[i];
                if (IsComment(line) || ConstOrReadonly.IsMatch(line)) continue;

                var code = StringLiteral.Replace(line, "\"\"");
                var comment = code.IndexOf("//", StringComparison.Ordinal);
                if (comment >= 0) code = code[..comment];

                foreach (Match m in NumberLiteral.Matches(code))
                {
                    var text = m.Groups[1].Value.Replace("_", string.Empty, StringComparison.Ordinal) + m.Groups[2].Value;
                    if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
                        value >= MagicNumberThreshold)
                    {
                        hits.Add(new MaintainabilityHit("MAGIC-NUMBER", file.RelPath, i + 1,
                            $"literal {m.Value} outside a const/readonly declaration"));
                        break;
                    }
                }
            }
        }
        return hits;
    }

    /// <summary>The line holding the opening brace of a member whose signature starts at <paramref name="start"/>, or -1 for an expression-bodied or field-like line.</summary>
    private static int FindOpeningBrace(string[] lines, int start)
    {
        for (var j = start; j < lines.Length && j < start + 8; j++)
        {
            var t = lines[j];
            if (t.Contains("=>", StringComparison.Ordinal) || t.Contains(';')) return -1;
            if (t.Contains('{')) return j;
        }
        return -1;
    }

    /// <summary>The line index of the brace that closes the block opened on <paramref name="openLine"/>, or -1.</summary>
    private static int ReadBlockClose(string[] lines, int openLine)
    {
        var depth = 0;
        var started = false;
        for (var li = openLine; li < lines.Length; li++)
        {
            if (IsComment(lines[li])) continue;
            foreach (var ch in lines[li])
            {
                if (ch == '{')
                {
                    depth++;
                    started = true;
                }
                else if (ch == '}')
                {
                    depth--;
                    if (started && depth == 0) return li;
                }
            }
        }
        return -1;
    }

    private static bool IsComment(string line) => line.TrimStart().StartsWith("//", StringComparison.Ordinal);
}
