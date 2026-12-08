using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Ssis.Extract.Cli;

/// <summary>
/// <c>ssisx advisory-pack --out &lt;dir&gt; [--package A,B]</c>. A deterministic, offline pass (no AI,
/// no network) over the generated C# of one pipeline run, writing <c>&lt;out&gt;/advisory/</c>:
/// <list type="bullet">
/// <item><c>context/&lt;Package&gt;.md</c>: file index, the matching svk walkthrough, gaps by tier, and anti-pattern findings.</item>
/// <item><c>context/PORTFOLIO.md</c>: package list, totals, and the shared Etl.Core runtime.</item>
/// <item><c>findings.json</c>: every anti-pattern hit (category <c>maintainability</c> included), plus <c>inputHash</c> (SHA256 over every scanned file, in order).</item>
/// <item><c>coverage.json</c>: own generated-code line and branch coverage per package, plus the lowest-covered methods. A scoped run keeps other packages' entries.</item>
/// </list>
/// <c>--out</c> is the pipeline root holding <c>gen/generate</c>. A folder that IS the generate root
/// (it holds <c>&lt;Package&gt;/</c> folders directly) is also accepted. Read-only outside <c>advisory/</c>.
/// Findings are advisory only: a run that finds something still exits 0.
/// </summary>
internal static class AdvisoryPackCommand
{
    private const int MaxWalkthroughChars = 8000;
    private const int MaxSnippetChars = 200;
    private const int SerialRunThreshold = 4;

    private static readonly string[] TierOrder = { "MissingDatum", "MissingLogic", "MissingToolSupport", "Advisory" };

    private static readonly Regex SelectStar = new(@"""[^""]*SELECT\s+\*[^""]*""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SyncOverAsync = new(@"\.Result\b|\.GetAwaiter\(\)\.GetResult\(\)|\.Wait\(\)", RegexOptions.Compiled);
    private static readonly Regex RunAsyncDecl = new(@"\bRunAsync\s*\(", RegexOptions.Compiled);
    private static readonly Regex SerialStep = new(@"^\s*await\s+(DFT_|SQL_|SEQ_|SCR_|FST_|FEL_|EXPR_)\w*\s*\(", RegexOptions.Compiled);
    private static readonly Regex NoBatchTrigger = new(@"new\s+(BulkCopyOptions\b|SqlBulkSink<|FlatFileBulkSink<)", RegexOptions.Compiled);
    private static readonly Regex MapSignature = new(@"^\s*(?!return\b)[\w<>\[\],?\s]+\bMap\s*\(", RegexOptions.Compiled);
    private static readonly Regex LinqCall = new(@"\.(Select|Where|ToList|ToArray)\(", RegexOptions.Compiled);
    private static readonly Regex LoopHeader = new(@"\b(for|foreach|while)\s*\(", RegexOptions.Compiled);
    private static readonly Regex StringDecl = new(@"\bstring\??\s+(\w+)\s*[=;]", RegexOptions.Compiled);
    private static readonly Regex ConcatAssign = new(@"\b(\w+)\s*\+=\s*(.*)$", RegexOptions.Compiled);
    private static readonly Regex CatchHeader = new(@"\bcatch\s*(\(|\{|$)", RegexOptions.Compiled);

    private sealed record SourceFile(string Package, string RelPath, string FullPath, byte[] Bytes, string[] Lines);

    private sealed record Block(int Open, int Close, string Interior);

    private sealed record Finding(string Id, string Package, string File, int Line, string Rule,
        string Category, string Severity, string Snippet);

    private sealed record FindingsScope(List<string> Packages, bool All);

    private sealed record FindingsDocument(string InputHash, FindingsScope Scope, List<string> PackagesScanned,
        List<object> Findings);

    private sealed record GapRow(string GapId, string Tier);

    public static int Run(string[] args)
    {
        string? outDir = null;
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
                default:
                    Console.Error.WriteLine($"error: unknown option '{args[i]}'. Run 'ssisx --help'.");
                    return ExitCodes.UsageOrInputError;
            }
        }

        if (outDir is null)
        {
            Console.Error.WriteLine("error: advisory-pack requires --out <dir> (the pipeline root holding gen/, or the generate folder itself).");
            return ExitCodes.UsageOrInputError;
        }

        outDir = Path.GetFullPath(outDir);
        var genRoot = Path.Combine(outDir, "gen", "generate");
        if (!Directory.Exists(genRoot))
        {
            genRoot = Path.Combine(outDir, "generate");
            if (!Directory.Exists(genRoot))
            {
                Console.Error.WriteLine($"error: neither '{Path.Combine(outDir, "gen", "generate")}' nor '{genRoot}' exists -- run 'ssisx generate' first.");
                return ExitCodes.UsageOrInputError;
            }
        }

        var packages = Directory.EnumerateDirectories(genRoot)
            .Select(Path.GetFileName)
            .Where(n => n is not null && n != "Etl.Core" && n != "Shared" && !n.EndsWith(".Tests", StringComparison.Ordinal))
            .Where(n => File.Exists(Path.Combine(genRoot, n!, n! + ".csproj")))
            .Select(n => n!)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        // Every generated package is scanned (so inputHash never depends on --package); only the
        // selected ones get context files and findings written.
        var allPackages = packages;
        if (allPackages.Count == 0)
        {
            Console.Error.WriteLine($"error: no generated packages (a <Name>/<Name>.csproj folder) under '{genRoot}'.");
            return ExitCodes.UsageOrInputError;
        }

        if (requested.Count > 0)
        {
            foreach (var name in requested.Where(r => !allPackages.Contains(r, StringComparer.Ordinal)))
            {
                Console.Error.WriteLine($"error: --package '{name}' matched no generated package under '{genRoot}'. " +
                                        $"Available packages: {string.Join(", ", allPackages)}.");
                return ExitCodes.UsageOrInputError;
            }
        }
        var selected = requested.Count > 0
            ? allPackages.Where(p => requested.Contains(p, StringComparer.Ordinal)).ToList()
            : allPackages;
        var scopeAll = requested.Count == 0;

        var advisoryDir = Path.Combine(outDir, "advisory");
        var contextDir = Path.Combine(advisoryDir, "context");
        var findingsPath = Path.Combine(advisoryDir, "findings.json");
        using var _ = RunLog.Start(Path.Combine(advisoryDir, "advisory-pack.log"));

        var gapsByPackage = LoadGaps(outDir, genRoot);
        var walkthroughDir = FindWalkthroughDir(outDir, genRoot);

        Console.WriteLine($"advisory-pack: {allPackages.Count} package(s) under '{genRoot}'" +
                          (scopeAll ? "." : $", scoped to {string.Join(", ", selected)}."));
        Console.WriteLine(walkthroughDir is null
            ? "  no svk/walkthrough folder found -- context files will say so."
            : $"  walkthroughs: {walkthroughDir}");

        // Read every package's sources, whatever the scope, so the input hash is global.
        var allFiles = new List<SourceFile>();
        var perPackage = new Dictionary<string, List<SourceFile>>(StringComparer.Ordinal);
        foreach (var package in allPackages)
        {
            var files = LoadSources(genRoot, package);
            perPackage[package] = files;
            allFiles.AddRange(files);
        }

        var freshFindings = allPackages.SelectMany(p => ScanPackage(p, perPackage[p])).ToList();

        // Coverage: fresh for the selected packages. A scoped run keeps every other package's entry as it was.
        var coveragePath = Path.Combine(advisoryDir, "coverage.json");
        var existingCoverage = scopeAll ? null : ReadExistingCoverage(coveragePath);
        if (!scopeAll && existingCoverage is null && File.Exists(coveragePath))
        {
            Console.Error.WriteLine($"error: '{coveragePath}' exists but is not valid coverage JSON. " +
                                    "Fix or delete it, or run without --package to rewrite it.");
            return ExitCodes.UsageOrInputError;
        }
        var freshCoverage = selected.ToDictionary(p => p, p => AdvisoryCoverage.Compute(genRoot, p), StringComparer.Ordinal);

        // Scope-only outputs: a full run regenerates context/ from scratch (no stale files survive); a
        // scoped run only (re)writes its own packages' files and leaves every other package's alone.
        if (scopeAll && Directory.Exists(contextDir)) Directory.Delete(contextDir, recursive: true);
        Directory.CreateDirectory(contextDir);

        var sizes = new List<(string Name, int Chars)>();
        foreach (var package in selected)
        {
            var text = BuildPackageContext(package, perPackage[package], walkthroughDir, gapsByPackage,
                freshFindings.Where(f => f.Package == package).ToList(), freshCoverage[package],
                File.Exists(Path.Combine(outDir, "coverage-gaps", package + ".md")),
                ReadUnconsumedSection(outDir, package),
                ReadValidationSection(outDir, package));
            File.WriteAllText(Path.Combine(contextDir, package + ".md"), text, new UTF8Encoding(false));
            sizes.Add((package + ".md", text.Length));
        }

        var contextWritten = allPackages
            .Where(p => File.Exists(Path.Combine(contextDir, p + ".md")))
            .ToHashSet(StringComparer.Ordinal);

        var coverageCells = allPackages.ToDictionary(p => p,
            p => CoverageCell(p, freshCoverage, existingCoverage), StringComparer.Ordinal);
        var portfolio = BuildPortfolio(outDir, genRoot, allPackages, perPackage, contextWritten, coverageCells);
        File.WriteAllText(Path.Combine(contextDir, "PORTFOLIO.md"), portfolio, new UTF8Encoding(false));
        sizes.Add(("PORTFOLIO.md", portfolio.Length));

        // findings.json: a scoped run keeps findings of packages it did not select, replaces the rest.
        var selectedSet = selected.ToHashSet(StringComparer.Ordinal);
        var rows = new List<FindingRow>();
        if (!scopeAll && File.Exists(findingsPath))
        {
            var existing = ReadExistingFindings(findingsPath);
            if (existing is null)
            {
                Console.Error.WriteLine($"error: '{findingsPath}' exists but is not valid findings JSON. " +
                                        "Fix or delete it, or run without --package to rewrite it.");
                return ExitCodes.UsageOrInputError;
            }
            rows.AddRange(existing.Where(r => !selectedSet.Contains(r.Package)));
        }
        rows.AddRange(freshFindings.Where(f => selectedSet.Contains(f.Package))
            .Select(f => new FindingRow(f.Package, f.File, f.Line, f.Rule, f)));
        rows = rows
            .OrderBy(r => r.Package, StringComparer.Ordinal)
            .ThenBy(r => r.File, StringComparer.Ordinal)
            .ThenBy(r => r.Line)
            .ThenBy(r => r.Rule, StringComparer.Ordinal)
            .ToList();

        var packagesScanned = rows.Select(r => r.Package)
            .Concat(contextWritten)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        // The hash is always over every package's files, so it is the same whichever --package was given.
        var inputHash = HashInputs(allFiles);
        var doc = new FindingsDocument(inputHash,
            new FindingsScope(selected, scopeAll),
            packagesScanned,
            rows.Select(r => (object)r.Payload).ToList());
        var json = JsonSerializer.Serialize(doc, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        });
        File.WriteAllText(findingsPath, json + "\n", new UTF8Encoding(false));

        // coverage.json: selected packages always get an entry (a missing run is recorded, not skipped).
        var coverageEntries = new SortedDictionary<string, object>(StringComparer.Ordinal);
        if (existingCoverage is not null)
            foreach (var (name, element) in existingCoverage)
                if (!selectedSet.Contains(name)) coverageEntries[name] = element;
        foreach (var p in selected)
            coverageEntries[p] = ToCoverageJson(freshCoverage[p]);
        var coverageJson = JsonSerializer.Serialize(
            new CoverageDocument(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                AdvisoryCoverage.Target, coverageEntries.Values.ToList()),
            new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        File.WriteAllText(coveragePath, coverageJson + "\n", new UTF8Encoding(false));

        Console.WriteLine($"  scanned {allFiles.Count} file(s) in {allPackages.Count} package(s), inputHash {inputHash}");
        Console.WriteLine($"  findings written for {string.Join(", ", selected)}; {rows.Count} finding(s) in total.");
        foreach (var p in selected)
        {
            var c = freshCoverage[p];
            Console.WriteLine(c.OwnLinePct is { } pct
                ? $"  coverage {p}: own line {pct.ToString("F1", CultureInfo.InvariantCulture)}% (target {AdvisoryCoverage.Target}%)"
                : $"  coverage {p}: {c.Reason}");
        }
        Console.WriteLine($"  wrote {coveragePath}");
        Console.WriteLine("  context file sizes (chars):");
        foreach (var (name, chars) in sizes)
            Console.WriteLine($"    {name}: {chars}");
        Console.WriteLine($"  wrote {findingsPath} and {contextDir}");

        return ExitCodes.Ok;
    }

    private sealed record FindingRow(string Package, string File, int Line, string Rule, object Payload);

    /// <summary>
    /// Reads an existing findings.json as rows, keeping each finding's own JSON so that a merge
    /// re-emits it byte-for-byte. Returns null when the file is not a findings document.
    /// </summary>
    private static List<FindingRow>? ReadExistingFindings(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("findings", out var list) ||
                list.ValueKind != JsonValueKind.Array)
                return null;

            var rows = new List<FindingRow>();
            foreach (var element in list.EnumerateArray())
            {
                var package = JsonField(element, "package");
                var file = JsonField(element, "file") ?? string.Empty;
                var rule = JsonField(element, "rule") ?? string.Empty;
                if (package is null) return null;
                var line = element.TryGetProperty("line", out var lineEl) && lineEl.ValueKind == JsonValueKind.Number
                    ? lineEl.GetInt32()
                    : 0;
                rows.Add(new FindingRow(package, file, line, rule, element.Clone()));
            }
            return rows;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ---- inputs -----------------------------------------------------------------------------

    private static List<SourceFile> LoadSources(string genRoot, string package)
    {
        var pkgDir = Path.Combine(genRoot, package);
        var files = new List<SourceFile>();
        foreach (var full in Directory.EnumerateFiles(pkgDir, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(pkgDir, full).Replace('\\', '/');
            if (rel.Split('/').Any(s => s is "bin" or "obj")) continue;

            var bytes = File.ReadAllBytes(full);
            var text = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n");
            var lines = text.Split('\n').ToList();
            if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
            files.Add(new SourceFile(package, rel, full, bytes, lines.ToArray()));
        }
        return files.OrderBy(f => f.RelPath, StringComparer.Ordinal).ToList();
    }

    private static Dictionary<string, List<GapRow>> LoadGaps(string outDir, string genRoot)
    {
        var result = new Dictionary<string, List<GapRow>>(StringComparer.Ordinal);
        var candidates = new[]
        {
            Path.Combine(outDir, "gen", "gaps.json"),
            Path.Combine(outDir, "gaps.json"),
            Path.Combine(Path.GetDirectoryName(genRoot) ?? outDir, "gaps.json"),
        };
        var path = candidates.FirstOrDefault(File.Exists);
        if (path is null)
        {
            Console.WriteLine("  no gaps.json found -- gap summaries will be empty.");
            return result;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;

        foreach (var element in doc.RootElement.EnumerateArray())
        {
            var package = JsonField(element, "Package");
            var gapId = JsonField(element, "GapId");
            if (package is null || gapId is null) continue;
            if (!result.TryGetValue(package, out var list))
                result[package] = list = new List<GapRow>();
            list.Add(new GapRow(gapId, JsonField(element, "Tier") ?? "(unknown tier)"));
        }
        return result;
    }

    private static string? JsonField(JsonElement element, string name)
    {
        foreach (var prop in element.EnumerateObject())
        {
            if (!string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            return prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : prop.Value.ToString();
        }
        return null;
    }

    private static string? FindWalkthroughDir(string outDir, string genRoot)
    {
        var candidates = new[]
        {
            Path.Combine(outDir, "svk", "walkthrough"),
            Path.Combine(outDir, "walkthrough"),
            Path.GetFullPath(Path.Combine(genRoot, "..", "..", "svk", "walkthrough")),
        };
        return candidates.FirstOrDefault(Directory.Exists);
    }

    // ---- anti-pattern rules -----------------------------------------------------------------

    private static List<Finding> ScanPackage(string package, List<SourceFile> files)
    {
        var findings = new List<Finding>();

        void Add(string rule, string category, string severity, SourceFile file, int line, string text) =>
            findings.Add(new Finding($"{rule}:{package}:{file.RelPath}:{line}", package, file.RelPath, line,
                rule, category, severity, Snippet(text)));

        foreach (var file in files)
        {
            // SERIAL-INDEPENDENT-STEPS: only the package's own main class, only its RunAsync body.
            if (file.RelPath == package + ".cs")
            {
                foreach (var (line, text) in SerialSteps(file.Lines))
                    Add("SERIAL-INDEPENDENT-STEPS", "perf", "info", file, line, text);
            }

            for (var i = 0; i < file.Lines.Length; i++)
            {
                var line = file.Lines[i];
                if (IsComment(line)) continue;
                if (SelectStar.IsMatch(line)) Add("SELECT-STAR", "perf", "warning", file, i + 1, line);
                if (SyncOverAsync.IsMatch(line)) Add("SYNC-OVER-ASYNC", "robustness", "warning", file, i + 1, line);
            }

            foreach (var (line, text) in CatchSwallows(file.Lines))
                Add("CATCH-SWALLOW", "robustness", "warning", file, line, text);

            if (file.RelPath.StartsWith("Mapping/", StringComparison.Ordinal))
            {
                foreach (var (line, text) in LinqInMap(file.Lines))
                    Add("LINQ-IN-TRANSFORM", "perf", "info", file, line, text);
            }

            if (file.RelPath.StartsWith("Mapping/", StringComparison.Ordinal) ||
                file.RelPath.StartsWith("Sql/", StringComparison.Ordinal))
            {
                foreach (var (line, text) in StringConcatInLoops(file.Lines))
                    Add("STRING-CONCAT-IN-LOOP", "perf", "warning", file, line, text);
            }
        }

        // NO-BATCH-SETTINGS: a bulk sink/copy is constructed and no file in the package mentions BatchSize.
        var trigger = files
            .SelectMany(f => f.Lines.Select((l, i) => (File: f, Line: l, Index: i)))
            .FirstOrDefault(x => !IsComment(x.Line) && NoBatchTrigger.IsMatch(x.Line));
        var batchMentioned = files.Any(f => f.Lines.Any(l => l.Contains("BatchSize", StringComparison.Ordinal)));
        if (trigger.File is not null && !batchMentioned)
            Add("NO-BATCH-SETTINGS", "perf", "info", trigger.File, trigger.Index + 1, trigger.Line);

        // MAINTAINABILITY: LONG-METHOD, DUPLICATE-BLOCK, MAGIC-NUMBER (informational, capped per rule).
        var scanned = files.Select(f => new ScannedLines(f.RelPath, f.Lines)).ToList();
        foreach (var hit in AdvisoryMaintainability.Scan(scanned))
            findings.Add(new Finding($"{hit.Rule}:{package}:{hit.File}:{hit.Line}", package, hit.File, hit.Line,
                hit.Rule, "maintainability", "info", Snippet(hit.Snippet)));

        return findings;
    }

    /// <summary>Longest run of consecutive serial step awaits inside RunAsync. Blank and comment lines do not break a run.</summary>
    private static List<(int Line, string Text)> SerialSteps(string[] lines)
    {
        var hits = new List<(int, string)>();
        var declIndex = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (RunAsyncDecl.IsMatch(lines[i]) && !lines[i].Contains("await", StringComparison.Ordinal))
            {
                declIndex = i;
                break;
            }
        }
        if (declIndex < 0) return hits;

        var block = ReadBlock(lines, declIndex, 0);
        if (block is null) return hits;

        var run = 0;
        var bestRun = 0;
        var bestStart = -1;
        var runStart = -1;
        for (var li = block.Open; li <= block.Close; li++)
        {
            var line = lines[li];
            if (SerialStep.IsMatch(line))
            {
                if (run == 0) runStart = li;
                run++;
                if (run > bestRun)
                {
                    bestRun = run;
                    bestStart = runStart;
                }
            }
            else if (string.IsNullOrWhiteSpace(line) || IsComment(line))
            {
                // transparent: does not end a run
            }
            else
            {
                run = 0;
            }
        }

        if (bestRun >= SerialRunThreshold)
            hits.Add((bestStart + 1,
                $"{bestRun} consecutive serial step calls run one after another: {lines[bestStart].Trim()}"));
        return hits;
    }

    private static List<(int Line, string Text)> CatchSwallows(string[] lines)
    {
        var hits = new List<(int, string)>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (IsComment(lines[i]) || !CatchHeader.IsMatch(lines[i])) continue;
            var block = ReadBlock(lines, i, 0);
            if (block is null) continue;

            var meaningful = block.Interior.Split('\n')
                .Where(l => !string.IsNullOrWhiteSpace(l) && !l.TrimStart().StartsWith("//", StringComparison.Ordinal));
            if (!meaningful.Any()) hits.Add((i + 1, lines[i]));
        }
        return hits;
    }

    private static List<(int Line, string Text)> LinqInMap(string[] lines)
    {
        var hits = new List<(int, string)>();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (IsComment(line) || line.Contains('=') || !MapSignature.IsMatch(line)) continue;
            var block = ReadBlock(lines, i, 0);
            if (block is null) continue;

            for (var li = block.Open; li <= block.Close; li++)
            {
                if (LinqCall.IsMatch(lines[li]) && !IsComment(lines[li])) hits.Add((li + 1, lines[li]));
            }
            i = block.Close;
        }
        return hits;
    }

    private static List<(int Line, string Text)> StringConcatInLoops(string[] lines)
    {
        var stringNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
            foreach (Match m in StringDecl.Matches(line))
                stringNames.Add(m.Groups[1].Value);

        var hits = new List<(int, string)>();
        var seen = new HashSet<int>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (IsComment(lines[i]) || !LoopHeader.IsMatch(lines[i])) continue;
            var block = ReadBlock(lines, i, 0);
            if (block is null) continue;

            for (var li = block.Open; li <= block.Close; li++)
            {
                if (IsComment(lines[li]) || !seen.Add(li)) continue;
                var m = ConcatAssign.Match(lines[li]);
                if (!m.Success) continue;

                var rhs = m.Groups[2].Value.TrimStart();
                var rhsIsString = rhs.StartsWith("\"", StringComparison.Ordinal) ||
                                  rhs.StartsWith("$\"", StringComparison.Ordinal) ||
                                  rhs.StartsWith("@\"", StringComparison.Ordinal);
                if (stringNames.Contains(m.Groups[1].Value) || rhsIsString)
                    hits.Add((li + 1, lines[li]));
            }
        }
        return hits;
    }

    /// <summary>
    /// The first brace-delimited block at or after <paramref name="startLine"/>: its opening and closing
    /// line indices and the text strictly between the braces. Brace counting is naive (it does not skip
    /// string literals), which is acceptable for this generated code's balanced braces.
    /// </summary>
    private static Block? ReadBlock(string[] lines, int startLine, int startCol)
    {
        var started = false;
        var depth = 0;
        var openLine = -1;
        var interior = new StringBuilder();

        for (var li = startLine; li < lines.Length; li++)
        {
            var text = lines[li];
            for (var ci = li == startLine ? startCol : 0; ci < text.Length; ci++)
            {
                var ch = text[ci];
                if (!started)
                {
                    if (ch != '{') continue;
                    started = true;
                    depth = 1;
                    openLine = li;
                    continue;
                }

                if (ch == '{') depth++;
                else if (ch == '}')
                {
                    depth--;
                    if (depth == 0) return new Block(openLine, li, interior.ToString());
                }
                interior.Append(ch);
            }
            if (started) interior.Append('\n');
        }
        return null;
    }

    private static bool IsComment(string line) => line.TrimStart().StartsWith("//", StringComparison.Ordinal);

    private static string Snippet(string text)
    {
        var t = text.Trim();
        return t.Length > MaxSnippetChars ? t[..MaxSnippetChars] + "..." : t;
    }

    // ---- outputs ----------------------------------------------------------------------------

    /// <summary>The `## {package}` table from generate's unconsumed-attributes.md, or null.</summary>
    private static string? ReadUnconsumedSection(string outDir, string package)
    {
        var path = Path.Combine(outDir, "unconsumed-attributes.md");
        if (!File.Exists(path)) return null;
        var text = File.ReadAllText(path).Replace("\r\n", "\n");
        text = "\n" + text;
        string? Take(string header)
        {
            var start = text.IndexOf(header, StringComparison.Ordinal);
            if (start < 0) return null;
            var body = text[(start + header.Length)..];
            var next = body.IndexOf("\n#", StringComparison.Ordinal); // next heading of any level
            return (next < 0 ? body : body[..next]).Trim();
        }
        var pipeline = Take($"\n## {package}\n");
        var typed = Take($"\n### {package}\n");
        if (pipeline is null && typed is null) return null;
        return string.Join("\n\n", new[]
        {
            pipeline is null ? null : "Pipeline properties:\n\n" + pipeline,
            typed is null ? null : "Typed fields:\n\n" + typed,
        }.Where(s => s is not null));
    }

    /// <summary>Bullet list of this package's open items in the UI-written validation-triage.json, or null.</summary>
    private static string? ReadValidationSection(string outDir, string package)
    {
        var path = Path.Combine(outDir, "validation-triage.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("items", out var items)) return null;
            string S(JsonElement e, string n) =>
                e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            var lines = new List<string>();
            foreach (var it in items.EnumerateArray())
            {
                if (S(it, "package") != package) continue;
                var t2 = S(it, "tier2Verdict");
                lines.Add($"- **{S(it, "component")}** [{S(it, "category")}] Tier 1: {S(it, "tier1Verdict")}; " +
                          $"Tier 2: {(t2.Length == 0 ? "none" : t2)} -- {S(it, "reason").Replace('\n', ' ')}");
            }
            return lines.Count == 0 ? null : string.Join("\n", lines);
        }
        catch (JsonException) { return null; }
    }

    private static string BuildPackageContext(string package, List<SourceFile> files, string? walkthroughDir,
        Dictionary<string, List<GapRow>> gapsByPackage, List<Finding> findings, CoverageRecord coverage,
        bool hasCoveragePacket, string? unconsumedSection = null, string? validationSection = null)
    {
        var sb = new StringBuilder();
        var totalLines = files.Sum(f => f.Lines.Length);
        sb.Append($"# {package}\n\n");
        sb.Append($"- Package: `{package}`\n");
        sb.Append($"- Generated .cs files (bin/obj and the .Tests project excluded): {files.Count}, {totalLines} lines\n\n");

        sb.Append("## File index\n\n");
        if (files.Count == 0) sb.Append("_No generated .cs files._\n\n");
        else
        {
            sb.Append("| File | Lines |\n|---|---|\n");
            foreach (var f in files) sb.Append($"| `{f.RelPath}` | {f.Lines.Length} |\n");
            sb.Append('\n');
        }

        sb.Append("## SSIS walkthrough\n\n");
        var walkthrough = walkthroughDir is null ? null : FindWalkthrough(walkthroughDir, package);
        if (walkthrough is null)
            sb.Append("_No svk walkthrough found for this package._\n\n");
        else
        {
            var text = File.ReadAllText(walkthrough).Replace("\r\n", "\n").TrimEnd();
            sb.Append($"_From `{Path.GetFileName(walkthrough)}`_\n\n");
            if (text.Length > MaxWalkthroughChars)
                sb.Append(text[..MaxWalkthroughChars]).Append($"\n\n_(truncated at {MaxWalkthroughChars} of {text.Length} characters)_\n\n");
            else
                sb.Append(text).Append("\n\n");
        }

        sb.Append("## Gaps (from gaps.json)\n\n");
        if (!gapsByPackage.TryGetValue(package, out var gaps) || gaps.Count == 0)
            sb.Append("_No gaps recorded for this package._\n\n");
        else
        {
            var counts = gaps.GroupBy(g => g.Tier, StringComparer.Ordinal)
                .OrderBy(g => Array.IndexOf(TierOrder, g.Key) is var i && i >= 0 ? i : int.MaxValue)
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => $"{g.Key} {g.Count()}");
            sb.Append($"- Count by tier: {string.Join(", ", counts)}\n\n");
            foreach (var gap in gaps.OrderBy(g => g.GapId, StringComparer.Ordinal))
                sb.Append($"- `{gap.GapId}` -- {gap.Tier}\n");
            sb.Append('\n');
        }

        AppendCoverageSection(sb, package, coverage, hasCoveragePacket);

        sb.Append("## Unconsumed attributes (from unconsumed-attributes.md)\n\n");
        if (string.IsNullOrWhiteSpace(unconsumedSection))
            sb.Append("_None recorded (or `ssisx generate` has not written unconsumed-attributes.md for this run)._\n\n");
        else
            sb.Append("Properties the package sets that the reader/generator never reads. Advisory; many are inert. " +
                      "Judge whether any should change the generated behaviour.\n\n")
              .Append(unconsumedSection.TrimEnd()).Append("\n\n");

        sb.Append("## Validation findings still open (from validation-triage.json)\n\n");
        if (string.IsNullOrWhiteSpace(validationSection))
            sb.Append("_None recorded (or the Validation step has not run / no snapshot was written)._\n\n");
        else
            sb.Append("Independent validator findings not yet resolved. `new` = unexpected, `unreviewed` = no AI verdict yet, " +
                      "`known` = the generator already reported it as a gap.\n\n")
              .Append(validationSection.TrimEnd()).Append("\n\n");

        sb.Append("## Anti-pattern findings\n\n");
        if (findings.Count == 0) sb.Append("_No anti-pattern findings._\n");
        else
        {
            foreach (var f in findings)
                sb.Append($"- **{f.Rule}** ({f.Category}, {f.Severity}) `{f.File}:{f.Line}` -- `{f.Snippet.Replace('`', '\'')}`\n");
        }
        return sb.ToString();
    }

    // ---- coverage ---------------------------------------------------------------------------

    private sealed record CoveragePackageJson(
        string Name,
        double? OwnLinePct,
        double? OwnBranchPct,
        bool MeetsTarget,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason,
        IReadOnlyList<MethodCoverage> LowestMethods);

    private sealed record CoverageDocument(string GeneratedAt, int Target, List<object> Packages);

    private static CoveragePackageJson ToCoverageJson(CoverageRecord c) =>
        new(c.Package, c.OwnLinePct, c.OwnBranchPct, c.MeetsTarget, c.Reason, c.LowestMethods);

    /// <summary>
    /// Reads an existing coverage.json as name -> entry, keeping each entry's own JSON so a scoped run
    /// re-emits other packages' entries unchanged. Returns null when the file is not a coverage document.
    /// </summary>
    private static Dictionary<string, JsonElement>? ReadExistingCoverage(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("packages", out var list) ||
                list.ValueKind != JsonValueKind.Array)
                return null;

            var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var element in list.EnumerateArray())
            {
                var name = JsonField(element, "name");
                if (name is null) return null;
                result[name] = element.Clone();
            }
            return result;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The portfolio's coverage cell: a fresh figure, a kept figure from coverage.json, or the reason none exists.</summary>
    private static string CoverageCell(string package, Dictionary<string, CoverageRecord> fresh,
        Dictionary<string, JsonElement>? existing)
    {
        if (fresh.TryGetValue(package, out var record))
            return record.OwnLinePct is { } p ? $"{FormatOne(p)}%" : record.Reason ?? "no coverage run yet";

        if (existing is not null && existing.TryGetValue(package, out var element))
        {
            if (element.TryGetProperty("ownLinePct", out var pct) && pct.ValueKind == JsonValueKind.Number)
                return $"{FormatOne(pct.GetDouble())}%";
            return JsonField(element, "reason") ?? "no coverage run yet";
        }
        return "no coverage run yet";
    }

    private static void AppendCoverageSection(StringBuilder sb, string package, CoverageRecord coverage, bool hasPacket)
    {
        sb.Append("## Test coverage\n\n");
        if (!coverage.HasRun)
        {
            sb.Append($"_No coverage run yet. Run `dotnet test --collect:\"XPlat Code Coverage\"` in `generate/{package}.Tests` first._\n\n");
            return;
        }
        if (coverage.OwnLinePct is not { } pct)
        {
            sb.Append($"_{coverage.Reason ?? "no generated-code lines matched"}._\n\n");
            return;
        }

        var gap = Math.Max(0.0, AdvisoryCoverage.Target - pct);
        sb.Append($"- Own generated-code line coverage: {FormatOne(pct)}% (target {AdvisoryCoverage.Target}%, gap {FormatOne(gap)} points)\n");
        sb.Append($"- Own generated-code branch coverage: {(coverage.OwnBranchPct is { } b ? FormatOne(b) + "%" : "not measured")}\n");
        if (hasPacket)
            sb.Append($"- Gap packet: `../../coverage-gaps/{package}.md`\n");
        sb.Append('\n');

        if (coverage.LowestMethods.Count == 0)
        {
            sb.Append("_No method has uncovered lines._\n\n");
            return;
        }
        sb.Append($"Lowest-covered methods (up to {AdvisoryCoverage.LowestMethodCount}):\n\n");
        sb.Append("| Class | Method | File | Uncovered / total lines | Line % |\n|---|---|---|---|---|\n");
        foreach (var m in coverage.LowestMethods)
            sb.Append($"| `{m.Class}` | `{m.Method}` | `{m.File}` | {m.UncoveredLines} / {m.TotalLines} | {FormatOne(m.LinePct)}% |\n");
        sb.Append('\n');
    }

    private static string FormatOne(double value) => value.ToString("F1", CultureInfo.InvariantCulture);

    private static string? FindWalkthrough(string dir, string package)
    {
        return Directory.EnumerateFiles(dir, "*.md")
            .Where(p => Path.GetFileName(p).StartsWith(package + ".", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static string BuildPortfolio(string outDir, string genRoot, List<string> packages,
        Dictionary<string, List<SourceFile>> perPackage, HashSet<string> contextWritten,
        Dictionary<string, string> coverageCells)
    {
        var sb = new StringBuilder();
        var relGen = Path.GetRelativePath(outDir, genRoot).Replace('\\', '/');
        var totalFiles = perPackage.Values.Sum(v => v.Count);
        var totalLines = perPackage.Values.Sum(v => v.Sum(f => f.Lines.Length));

        sb.Append("# Portfolio\n\n");
        sb.Append($"- Generated packages: {packages.Count}\n");
        sb.Append($"- Generated .cs files (bin/obj and .Tests excluded): {totalFiles}, {totalLines} lines\n\n");
        sb.Append("## Packages\n\n| Package | Files | Lines | Context written | Own line coverage |\n|---|---|---|---|---|\n");
        foreach (var package in packages)
        {
            var files = perPackage[package];
            var written = contextWritten.Contains(package) ? "yes" : "no";
            sb.Append($"| `{package}` | {files.Count} | {files.Sum(f => f.Lines.Length)} | {written} | {coverageCells[package]} |\n");
        }
        sb.Append('\n');

        sb.Append("## Shared runtime\n\n");
        var etlCore = Path.Combine(genRoot, "Etl.Core");
        if (!Directory.Exists(etlCore))
            sb.Append("Etl.Core is not present under the generate folder.\n");
        else
        {
            sb.Append($"Etl.Core is the shared runtime under `{relGen}/Etl.Core/`, used by every package above. Top-level folders:\n\n");
            foreach (var dir in Directory.EnumerateDirectories(etlCore)
                         .Select(Path.GetFileName)
                         .OrderBy(n => n, StringComparer.Ordinal))
                sb.Append($"- `{dir}/`\n");
        }
        return sb.ToString();
    }

    /// <summary>
    /// SHA256 over every scanned file, in (package, relative path) order. Each file contributes its
    /// identity and its exact bytes, so the hash changes when and only when a scanned input changes.
    /// </summary>
    private static string HashInputs(List<SourceFile> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var f in files.OrderBy(f => f.Package, StringComparer.Ordinal).ThenBy(f => f.RelPath, StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes($"{f.Package}/{f.RelPath}\n"));
            hash.AppendData(f.Bytes);
            hash.AppendData(new byte[] { 0 });
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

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
