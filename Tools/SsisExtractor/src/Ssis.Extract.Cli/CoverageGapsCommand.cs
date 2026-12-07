using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Ssis.Extract.Cli;

/// <summary>
/// <c>ssisx coverage-gaps</c> (plan P4.6, Docs/Emitter-Improvement-Plan.md). Reads the newest
/// <c>TestResults/*/coverage.cobertura.xml</c> under each <c>&lt;out&gt;/generate/&lt;Package&gt;.Tests</c>.
/// For every package whose OWN generated-code line coverage is below <c>--target</c>, writes one
/// packet to <c>&lt;out&gt;/coverage-gaps/&lt;Package&gt;.md</c>: the top uncovered methods, each with its SSIS
/// component, its file, the existing tests that touch its class, and its source with
/// <c>// &lt;-- uncovered</c> markers, plus a "How to answer" section for writing "more tests" via
/// <c>apply-tests</c>. A package at or above target writes nothing.
///
/// Read-only with respect to everything except its own <c>coverage-gaps/</c> folder.
/// </summary>
internal static class CoverageGapsCommand
{
    private const int DefaultTarget = 80;
    private const int MaxMethods = 15;
    private const int MaxPacketChars = 12_000;

    /// <summary>Characters held back from the cap so the "further methods omitted" note always fits.</summary>
    private const int OmittedNoteReserve = 200;

    private const string Marker = " // <-- uncovered";

    private static readonly StringComparison PathCompare =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private sealed record Candidate(
        string ClassFullName, string ClassSimple, string MethodName,
        string FullPath, string RelPath, int[] Lines, int[] Uncovered);

    private sealed record MapEntry(string Flow, string Ssis, string Type);

    private sealed record TestFile(string RelPath, string Text);

    public static int Run(string[] args)
    {
        string? outDir = null;
        var target = DefaultTarget;
        var requested = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out":
                    if (!TryNext(args, ref i, "--out", out outDir)) return ExitCodes.UsageOrInputError;
                    break;
                case "--package":
                    {
                        if (!TryNext(args, ref i, "--package", out var pkgArg)) return ExitCodes.UsageOrInputError;
                        requested.AddRange((pkgArg ?? string.Empty)
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                        break;
                    }
                case "--target":
                    {
                        if (!TryNext(args, ref i, "--target", out var targetArg)) return ExitCodes.UsageOrInputError;
                        if (!int.TryParse(targetArg ?? string.Empty, NumberStyles.None, CultureInfo.InvariantCulture, out target)
                            || target < 1 || target > 100)
                        {
                            Console.Error.WriteLine($"error: --target must be a whole number from 1 to 100 (got '{targetArg}').");
                            return ExitCodes.UsageOrInputError;
                        }
                        break;
                    }
                default:
                    Console.Error.WriteLine($"error: unknown option '{args[i]}'. Run 'ssisx --help'.");
                    return ExitCodes.UsageOrInputError;
            }
        }

        if (outDir is null)
        {
            Console.Error.WriteLine("error: coverage-gaps requires --out <dir> (the same --out 'ssisx generate' wrote).");
            return ExitCodes.UsageOrInputError;
        }

        outDir = Path.GetFullPath(outDir);
        var generateDir = Path.Combine(outDir, "generate");
        if (!Directory.Exists(generateDir))
        {
            Console.Error.WriteLine($"error: '{generateDir}' does not exist -- run 'ssisx generate --out {outDir}' first.");
            return ExitCodes.UsageOrInputError;
        }

        var packages = Directory.EnumerateDirectories(generateDir, "*.Tests")
            .Select(d => Path.GetFileName(d))
            .Where(n => n.EndsWith(".Tests", StringComparison.Ordinal) && n.Length > ".Tests".Length)
            .Select(n => n[..^".Tests".Length])
            .Where(p => Directory.Exists(Path.Combine(generateDir, p)))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        if (requested.Count > 0)
        {
            foreach (var name in requested.Where(r => !packages.Contains(r, StringComparer.Ordinal)))
            {
                Console.Error.WriteLine($"error: --package '{name}' matched no generated package with a test project under '{generateDir}'.");
                return ExitCodes.UsageOrInputError;
            }
            packages = packages.Where(p => requested.Contains(p, StringComparer.Ordinal)).ToList();
        }

        if (packages.Count == 0)
        {
            Console.Error.WriteLine($"error: no generated <Package>.Tests projects under '{generateDir}'.");
            return ExitCodes.UsageOrInputError;
        }

        var coverageDir = Path.Combine(outDir, "coverage-gaps");
        Console.WriteLine($"coverage-gaps: target {target}% own-generated-code line coverage, {packages.Count} package(s).");
        foreach (var package in packages)
            ProcessPackage(generateDir, coverageDir, package, target);

        return ExitCodes.Ok;
    }

    private static void ProcessPackage(string generateDir, string coverageDir, string package, int target)
    {
        var packageDir = Path.Combine(generateDir, package);
        var testDir = Path.Combine(generateDir, package + ".Tests");
        var resultsDir = Path.Combine(testDir, "TestResults");

        var coverageFile = Directory.Exists(resultsDir)
            ? Directory.EnumerateFiles(resultsDir, "coverage.cobertura.xml", SearchOption.AllDirectories)
                .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                .ThenBy(f => f, StringComparer.Ordinal)
                .FirstOrDefault()
            : null;

        if (coverageFile is null)
        {
            Console.WriteLine($"  {package}: no coverage.cobertura.xml under {package}.Tests/TestResults -- skipped " +
                              "(run 'dotnet test --collect:\"XPlat Code Coverage\"' in that project first).");
            return;
        }

        // Own classes: those whose source lives under this package's own generated folder. Etl.Core
        // and the .Tests project sit beside it, not inside it, so they fall out here.
        var own = new List<(XElement Class, string FullPath, string RelPath)>();
        long covered = 0, total = 0;
        foreach (var cls in XDocument.Load(coverageFile).Descendants("class"))
        {
            var filename = (string?)cls.Attribute("filename");
            if (string.IsNullOrWhiteSpace(filename)) continue;
            var full = ResolveOwnPath(packageDir, package, filename);
            if (full is null) continue;

            own.Add((cls, full, Path.GetRelativePath(packageDir, full).Replace('\\', '/')));
            foreach (var line in cls.Element("lines")?.Elements("line") ?? Enumerable.Empty<XElement>())
            {
                total++;
                if ((int?)line.Attribute("hits") > 0) covered++;
            }
        }

        var pct = total == 0 ? 100.0 : covered * 100.0 / total;
        if (total == 0 || covered * 100 >= (long)target * total)
        {
            Console.WriteLine($"  {package}: own-code {FormatPct(pct)} >= target {target}% -- nothing written.");
            return;
        }

        var needed = Math.Max(0L, ((long)target * total + 99) / 100 - covered);

        var candidates = new List<Candidate>();
        foreach (var (cls, full, rel) in own)
        {
            var classFull = (string?)cls.Attribute("name") ?? string.Empty;
            foreach (var method in cls.Element("methods")?.Elements("method") ?? Enumerable.Empty<XElement>())
            {
                var lines = method.Descendants("line")
                    .Select(l => (Number: (int?)l.Attribute("number"), Hits: (int?)l.Attribute("hits")))
                    .Where(x => x.Number is not null)
                    .Select(x => (Number: x.Number!.Value, x.Hits))
                    .ToList();

                var uncovered = lines.Where(x => x.Hits == 0).Select(x => x.Number).Distinct().OrderBy(n => n).ToArray();
                if (uncovered.Length == 0) continue;

                var all = lines.Select(x => x.Number).Distinct().OrderBy(n => n).ToArray();
                candidates.Add(new Candidate(classFull, SimpleName(classFull),
                    (string?)method.Attribute("name") ?? "?", full, rel, all, uncovered));
            }
        }

        var top = candidates
            .OrderByDescending(c => c.Uncovered.Length)
            .ThenBy(c => c.RelPath, StringComparer.Ordinal)
            .ThenBy(c => c.ClassFullName, StringComparer.Ordinal)
            .ThenBy(c => c.MethodName, StringComparer.Ordinal)
            .Take(MaxMethods)
            .ToList();

        var map = ParseComponentMap(Path.Combine(packageDir, "component-map.md"));
        var tests = LoadTestFiles(testDir);

        var sb = new StringBuilder();
        sb.Append($"# Coverage gaps: {package}\n\n");
        sb.Append($"- Package: `{package}`\n");
        sb.Append($"- Own generated-code line coverage: {FormatPct(pct)} ({covered}/{total} lines), target {target}%\n");
        sb.Append($"- Uncovered lines needed to reach target: {needed}\n");
        sb.Append($"- Methods listed: {top.Count} of {candidates.Count} with uncovered lines " +
                  $"(ranked by uncovered line count; source under `generate/{package}/`)\n\n");
        sb.Append(HowToAnswer(package));
        sb.Append("## Methods\n\n");

        var limit = MaxPacketChars - OmittedNoteReserve;
        var omitted = 0;
        var truncating = false;
        for (var i = 0; i < top.Count; i++)
        {
            var c = top[i];
            var src = ReadSource(c.FullPath);
            var (start, end) = Range(c, src);

            if (!truncating)
            {
                var section = BuildSection(i + 1, c, src, start, end, map, tests);
                if (sb.Length + section.Length <= limit)
                {
                    sb.Append(section);
                    continue;
                }
                truncating = true;
            }

            var brief = BuildTruncated(i + 1, c, src, start, end);
            if (sb.Length + brief.Length > limit)
            {
                omitted = top.Count - i;
                break;
            }
            sb.Append(brief);
        }

        if (omitted > 0)
            sb.Append($"... {omitted} further method(s) omitted to keep this packet within {MaxPacketChars} characters.\n");

        Directory.CreateDirectory(coverageDir);
        var outPath = Path.Combine(coverageDir, package + ".md");
        File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));
        Console.WriteLine($"  {package}: own-code {FormatPct(pct)} < target {target}% -- wrote {outPath} " +
                          $"({top.Count} method(s), {sb.Length} chars, {needed} uncovered line(s) needed).");
    }

    private static string HowToAnswer(string package) =>
        "## How to answer\n\n" +
        "- Write one file per target at `fills/" + package + "/MoreTests/<Target>MoreTests.cs` " +
        "(`<Target>` is the class or method the test exercises; `fills/` is the --fills folder you use).\n" +
        "- The first line of each file must be: `// ssisx-more-test: Author=<model> Date=<yyyy-mm-dd> Targets=<Class.Method>`\n" +
        "- Apply them with `ssisx apply-tests --out <out> --fills <fills>`, then rebuild and run `generate/" + package + ".Tests`.\n" +
        "- Read `generate/" + package + "/README.md` and `gaps/TESTING-API.md` first.\n\n";

    private static string BuildSection(
        int index, Candidate c, string[]? src, int start, int end,
        IReadOnlyDictionary<string, MapEntry> map, IReadOnlyList<TestFile> tests)
    {
        var sb = new StringBuilder();
        sb.Append($"### {index}. {c.ClassSimple}.{c.MethodName} -- {c.Uncovered.Length} uncovered line(s)\n\n");
        sb.Append($"- SSIS component: {ComponentFor(c, map)}\n");
        sb.Append($"- File: `{c.RelPath}` (lines {start}-{end})\n");
        sb.Append($"- Existing tests touching `{c.ClassSimple}`: {TestsFor(c.ClassSimple, tests)}\n\n");
        sb.Append("```csharp\n");
        sb.Append(Body(c, src, start, end));
        sb.Append("```\n\n");
        return sb.ToString();
    }

    private static string BuildTruncated(int index, Candidate c, string[]? src, int start, int end)
    {
        var signature = src is not null && start - 1 < src.Length ? src[start - 1].TrimEnd() : c.MethodName;
        var span = end - start + 1;
        return $"### {index}. {c.ClassSimple}.{c.MethodName} -- {c.Uncovered.Length} uncovered line(s) (truncated)\n\n" +
               $"- File: `{c.RelPath}`\n\n" +
               "```csharp\n" +
               $"{signature}\n" +
               $"… ({span} lines)\n" +
               "```\n\n";
    }

    private static string Body(Candidate c, string[]? src, int start, int end)
    {
        if (src is null) return $"// source file not found in the generated project: {c.RelPath}\n";

        var uncovered = new HashSet<int>(c.Uncovered);
        var sb = new StringBuilder();
        for (var n = start; n <= end && n <= src.Length; n++)
        {
            sb.Append(src[n - 1].TrimEnd());
            if (uncovered.Contains(n)) sb.Append(Marker);
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// The method's own line range: from its declaration (found by looking a few lines above its first
    /// statement for its name followed by "(") to its last statement. Falls back to the first statement
    /// when no declaration can be matched (constructors, accessors).
    /// </summary>
    private static (int Start, int End) Range(Candidate c, string[]? src)
    {
        var minStmt = c.Lines[0];
        var maxStmt = c.Lines[^1];
        var start = minStmt;

        if (src is not null)
        {
            var declaration = new Regex(@"\b" + Regex.Escape(c.MethodName) + @"\s*\(");
            for (var n = minStmt - 1; n >= Math.Max(1, minStmt - 8); n--)
            {
                if (n - 1 < src.Length && declaration.IsMatch(src[n - 1]))
                {
                    start = n;
                    break;
                }
            }
        }

        return (start, maxStmt);
    }

    private static string ComponentFor(Candidate c, IReadOnlyDictionary<string, MapEntry> map)
    {
        var entry = map.GetValueOrDefault(c.ClassSimple)
                    ?? map.GetValueOrDefault(Path.GetFileNameWithoutExtension(c.RelPath));
        return entry is null
            ? "not in component-map.md (shared or helper code)"
            : $"`{entry.Flow}` / {entry.Ssis} ({entry.Type})";
    }

    private static string TestsFor(string simpleName, IReadOnlyList<TestFile> tests)
    {
        if (simpleName.Length == 0) return "none";
        var pattern = new Regex(@"\b" + Regex.Escape(simpleName) + @"\b");
        var hits = tests.Where(t => pattern.IsMatch(t.Text)).Select(t => t.RelPath).ToList();
        if (hits.Count == 0) return "none";

        var shown = string.Join(", ", hits.Take(8).Select(h => $"`{h}`"));
        return hits.Count > 8 ? $"{shown} (+{hits.Count - 8} more)" : shown;
    }

    private static List<TestFile> LoadTestFiles(string testDir)
    {
        var list = new List<TestFile>();
        if (!Directory.Exists(testDir)) return list;

        foreach (var file in Directory.EnumerateFiles(testDir, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(testDir, file).Replace('\\', '/');
            if (rel.Split('/').Any(s => s is "obj" or "bin" or "TestResults")) continue;
            list.Add(new TestFile(rel, File.ReadAllText(file)));
        }
        return list.OrderBy(t => t.RelPath, StringComparer.Ordinal).ToList();
    }

    private static Dictionary<string, MapEntry> ParseComponentMap(string path)
    {
        var map = new Dictionary<string, MapEntry>(StringComparer.Ordinal);
        if (!File.Exists(path)) return map;

        var flow = "(no flow heading)";
        foreach (var raw in File.ReadLines(path))
        {
            if (raw.StartsWith("## ", StringComparison.Ordinal))
            {
                flow = raw[3..].Trim();
                continue;
            }
            if (!raw.StartsWith("| ", StringComparison.Ordinal)) continue;

            var cells = raw.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();
            if (cells.Length < 4 || !int.TryParse(cells[0], NumberStyles.None, CultureInfo.InvariantCulture, out _)) continue;

            var unit = cells[3].Trim('`');
            if (unit.Length == 0 || unit == "—") continue;
            map.TryAdd(unit, new MapEntry(flow, cells[1], cells[2]));
        }
        return map;
    }

    /// <summary>
    /// Resolves a cobertura <c>filename</c> to a full path and returns it only when it belongs to this
    /// package's own generated folder. Cobertura usually writes a path relative to its own
    /// <c>&lt;source&gt;</c> (the package folder, e.g. <c>Mapping\X.cs</c>), but an absolute path from
    /// another machine is also handled by locating this package's folder name inside it.
    /// </summary>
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

    private static string SimpleName(string classFullName)
    {
        var cut = classFullName.LastIndexOfAny(new[] { '.', '+', '/' });
        var name = cut >= 0 ? classFullName[(cut + 1)..] : classFullName;
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }

    private static string[]? ReadSource(string path) => File.Exists(path) ? File.ReadAllLines(path) : null;

    private static string FormatPct(double pct) => pct.ToString("F1", CultureInfo.InvariantCulture) + "%";

    private static bool TryNext(string[] args, ref int i, string flag, out string? value)
    {
        if (i + 1 < args.Length)
        {
            value = args[++i];
            return true;
        }
        Console.Error.WriteLine($"error: {flag} needs a value.");
        value = null;
        return false;
    }
}
