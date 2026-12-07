using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ssis.Extract.Codegen;
using Ssis.Extract.Model.Analysis;

namespace Ssis.Extract.Cli;

/// <summary>
/// <c>ssisx review-packet --out &lt;dir&gt; [--fills &lt;dir&gt;] [--package &lt;name&gt;]</c> (P5.1).
///
/// Writes one plain-text review packet per package to <c>&lt;out&gt;/review/&lt;Package&gt;.review-packet.md</c>
/// for a human or AI reviewer. Read-only with respect to everything it reads: it never writes a fill,
/// a claim, or a generated file. Capped at <see cref="MaxCharacters"/>; sections 1 and 6 are shortened
/// first when the cap is exceeded.
/// </summary>
internal static class ReviewPacketCommand
{
    internal const int MaxCharacters = 20_000;

    private const string TruncationMarker = "\n\n[truncated to fit the 20,000-character review-packet cap]\n";

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private static readonly Regex SqlKeyword = new(@"\b(SELECT|INSERT|UPDATE|DELETE|EXEC)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SqlConcat = new(@"""\s*\+\s*\w|\$""", RegexOptions.Compiled);

    private static readonly Regex DateTimeNow = new(@"\bDateTime\.Now\b", RegexOptions.Compiled);
    private static readonly Regex NewLineProperty = new(@"\bEnvironment\.NewLine\b", RegexOptions.Compiled);
    private static readonly Regex DriveOrUnc = new(@"(?<![A-Za-z])[A-Za-z]:\\|\\\\[A-Za-z0-9._-]+\\", RegexOptions.Compiled);
    private static readonly Regex EmptyCatch = new(@"\bcatch\s*(\(\s*(Exception\b[^)]*)?\))?\s*\{\s*\}", RegexOptions.Compiled);
    private static readonly Regex ThreadSleep = new(@"\bThread\.Sleep\b", RegexOptions.Compiled);
    private static readonly Regex PasswordLiteral = new(@"Password\s*=", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] Checklist =
    [
        "NULL handling vs SSIS: does every nullable input keep SSIS's NULL semantics (three-valued logic, NULL-propagating concat)?",
        "Culture and InvariantCulture: are parses and formats culture-neutral where SSIS was?",
        "UTC vs local time (GETDATE): does a timestamp match the source's UTC/local choice (see X4)?",
        "Integer vs decimal arithmetic: does division, rounding and narrowing match SSIS (ties-to-even, checked casts)?",
        "The row-count invariant: rows in = sum of branches + redirected rows?",
        "Transaction mode vs SSIS TransactionOption, and rerun safety (see the README performance table)?",
        "Lookup strategy vs reference size: is the chosen strategy sane for the real row count?",
        "No secrets: no literal passwords, tokens or connection strings with credentials?",
        "Linux paths: Path.Combine and explicit delimiters, no drive letters, no backslash separators?",
        "Names read as domain language, not SSIS component names?",
        "Tests assert values, not just that a method ran?",
    ];

    public static int Run(string[] args)
    {
        string? outDir = null;
        string? fillsDir = null;
        var packageFilter = new List<string>();
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--out": outDir = RequireValue(args, ref i, "--out"); break;
                    case "--fills": fillsDir = RequireValue(args, ref i, "--fills"); break;
                    case "--package":
                        packageFilter.AddRange(RequireValue(args, ref i, "--package")
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                        break;
                    default:
                        Console.Error.WriteLine($"error: unknown argument '{args[i]}' for review-packet. Run 'ssisx --help'.");
                        return ExitCodes.UsageOrInputError;
                }
            }
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return ExitCodes.UsageOrInputError;
        }

        if (outDir is null)
        {
            Console.Error.WriteLine("error: review-packet requires --out <dir>.");
            return ExitCodes.UsageOrInputError;
        }

        outDir = Path.GetFullPath(outDir);
        fillsDir = Path.GetFullPath(fillsDir ?? Path.Combine(outDir, "fills"));

        var manifestPath = Path.Combine(outDir, "fills-applied.json");
        if (!File.Exists(manifestPath))
        {
            Console.Error.WriteLine($"error: {manifestPath} not found -- run 'ssisx apply-fills --out {outDir}' first.");
            return ExitCodes.UsageOrInputError;
        }

        var records = JsonSerializer.Deserialize<List<FillRecordSpec>>(File.ReadAllText(manifestPath), ReadOptions) ?? [];

        var known = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var r in records) known.Add(r.Package);
        var generateDir = Path.Combine(outDir, "generate");
        if (Directory.Exists(generateDir))
        {
            foreach (var dir in Directory.GetDirectories(generateDir))
            {
                var name = Path.GetFileName(dir);
                if (name.EndsWith(".Tests", StringComparison.Ordinal) || name == "Etl.Core") continue;
                known.Add(name);
            }
        }

        var targets = packageFilter.Count == 0 ? known.ToList() : packageFilter.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList();
        var unknown = targets.Where(p => !known.Contains(p)).ToList();
        if (unknown.Count > 0)
        {
            Console.Error.WriteLine($"error: --package matched no package in {outDir}: {string.Join(", ", unknown)}");
            return ExitCodes.UsageOrInputError;
        }

        var reviewDir = Path.Combine(outDir, "review");
        Directory.CreateDirectory(reviewDir);
        foreach (var pkg in targets)
        {
            var text = BuildPacket(outDir, fillsDir, pkg, records);
            var path = Path.Combine(reviewDir, $"{pkg}.review-packet.md");
            File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            Console.WriteLine($"wrote {path} ({text.Length:N0} chars)");
        }
        return ExitCodes.Ok;
    }

    private static string RequireValue(string[] args, ref int i, string flag)
    {
        if (i + 1 >= args.Length) throw new ArgumentException($"{flag} requires a value.");
        return args[++i];
    }

    // ---- packet assembly -------------------------------------------------------------------

    private static string BuildPacket(string outDir, string fillsDir, string pkg, List<FillRecordSpec> records)
    {
        var fillsBody = FillsSection(outDir, fillsDir, pkg, records, out var fillFiles);
        var sections = new List<(string Id, string Title, string Body)>
        {
            ("1", "1. Fills vs original", fillsBody),
            ("2", "2. Conformance", ConformanceSection(outDir, pkg)),
            ("3", "3. Performance decisions", PerformanceSection(outDir, pkg)),
            ("4", "4. Coverage", CoverageSection(outDir, pkg)),
            ("5", "5. Hazards found by regex in fills", HazardSection(fillsDir, pkg, fillFiles)),
            ("6", "6. Checklist", ChecklistSection()),
        };
        return Compose(pkg, sections);
    }

    private static string Compose(string pkg, IReadOnlyList<(string Id, string Title, string Body)> sections)
    {
        var bodies = sections.ToDictionary(s => s.Id, s => s.Body, StringComparer.Ordinal);
        string Build() => $"# Review packet: {pkg}\n\n"
            + "Generated by `ssisx review-packet` from fills-applied.json, gaps/, claims, README and coverage-report.md.\n"
            + "Read-only: nothing in this packet changes the generated code or any fill.\n\n"
            + string.Join("\n", sections.Select(s => $"## {s.Title}\n\n{bodies[s.Id].TrimEnd()}\n"));

        var text = Build();
        // Sections 1 and 6 are shortened first, in that order, as the plan requires.
        foreach (var id in new[] { "1", "6" })
        {
            if (text.Length <= MaxCharacters) break;
            var excess = text.Length - MaxCharacters;
            var body = bodies[id];
            var keep = Math.Max(0, body.Length - excess - TruncationMarker.Length);
            bodies[id] = keep == 0 ? TruncationMarker.Trim() : body[..keep] + TruncationMarker;
            text = Build();
        }
        // Safety net only: if even the shortened sections cannot fit, hard-cut rather than exceed the cap.
        return text.Length <= MaxCharacters ? text : text[..MaxCharacters];
    }

    // ---- section 1 --------------------------------------------------------------------------

    private static string FillsSection(string outDir, string fillsDir, string pkg, List<FillRecordSpec> records, out List<string> fillFiles)
    {
        fillFiles = [];
        var selected = records
            .Where(r => r.Package == pkg
                && r.Status is FillStatus.Applied or FillStatus.Unattributed
                && !IsNonTier2(r.GapId))
            .OrderBy(r => r.GapId ?? r.FileName, StringComparer.Ordinal)
            .ThenBy(r => r.Seam, StringComparer.Ordinal)
            .ToList();
        if (selected.Count == 0) return "No applied Tier-2 fills for this package.";

        var sb = new StringBuilder();
        var printedFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in selected)
        {
            var fillPath = ResolveFillPath(fillsDir, pkg, r.FileName);
            if (fillPath is not null && !fillFiles.Contains(fillPath)) fillFiles.Add(fillPath);

            sb.AppendLine($"### {r.Seam} -- {r.GapId ?? "(no gap id)"} ({r.Status})");
            sb.AppendLine();
            sb.AppendLine("Original script source (gap evidence):");
            sb.AppendLine();
            sb.AppendLine(EvidenceFor(outDir, pkg, r.GapId));
            sb.AppendLine();
            sb.AppendLine($"Fill code ({r.FileName}):");
            sb.AppendLine();
            if (fillPath is null)
            {
                sb.AppendLine("(fill file not found under fills/)");
            }
            else if (!printedFiles.Add(fillPath))
            {
                sb.AppendLine("(same file as the seam above -- see above)");
            }
            else
            {
                sb.AppendLine("```csharp");
                sb.AppendLine(File.ReadAllText(fillPath).TrimEnd());
                sb.AppendLine("```");
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static bool IsNonTier2(string? gapId) =>
        gapId is not null && (gapId.StartsWith("TEST-ORACLE", StringComparison.Ordinal) || gapId.StartsWith("LOCAL-DATA", StringComparison.Ordinal));

    private static string? ResolveFillPath(string fillsDir, string pkg, string fileName)
    {
        var direct = Path.Combine(fillsDir, pkg, fileName);
        if (File.Exists(direct)) return direct;
        var inTests = Path.Combine(fillsDir, pkg, "Tests", fileName);
        return File.Exists(inTests) ? inTests : null;
    }

    private static string EvidenceFor(string outDir, string pkg, string? gapId)
    {
        if (gapId is null) return "(no gap id -- nothing to compare against)";
        var packetPath = Path.Combine(outDir, "gaps", pkg, GapIdentity.ToFileName(gapId) + ".md");
        if (!File.Exists(packetPath)) return $"(no gap packet at gaps/{pkg}/{GapIdentity.ToFileName(gapId)}.md)";

        var lines = File.ReadAllLines(packetPath);
        var start = Array.FindIndex(lines, l => l.StartsWith("## Evidence from the package", StringComparison.Ordinal));
        if (start < 0) return "(gap packet has no 'Evidence from the package' section)";
        var end = Array.FindIndex(lines, start + 1, l => l.StartsWith("## ", StringComparison.Ordinal));
        if (end < 0) end = lines.Length;
        return string.Join("\n", lines[(start + 1)..end]).Trim();
    }

    // ---- section 2 --------------------------------------------------------------------------

    private static string ConformanceSection(string outDir, string pkg)
    {
        var claimsRel = $"metadata/conformance/claims/{SanitizeFileName(pkg)}.claims.json";
        var claimsPath = Path.Combine(outDir, "metadata", "conformance", "claims", SanitizeFileName(pkg) + ".claims.json");
        if (!File.Exists(claimsPath))
            return $"No claims file ({claimsRel}). Run 'ssisx extract --out {outDir}' to create claim stubs.";

        using var doc = JsonDocument.Parse(File.ReadAllText(claimsPath));
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var claim in doc.RootElement.EnumerateArray())
        {
            var status = claim.TryGetProperty("status", out var s) ? s.GetString() ?? "(blank)" : "(missing)";
            counts[status] = counts.GetValueOrDefault(status) + 1;
        }
        var sb = new StringBuilder($"Claims file: {claimsRel}\n\n");
        if (counts.Count == 0) sb.Append("No claims recorded.");
        foreach (var (status, n) in counts) sb.AppendLine($"- {status}: {n}");
        return sb.ToString();
    }

    private static string SanitizeFileName(string s)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(s.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    // ---- section 3 --------------------------------------------------------------------------

    private static string PerformanceSection(string outDir, string pkg)
    {
        var sb = new StringBuilder();
        var readme = Path.Combine(outDir, "generate", pkg, "README.md");
        if (!File.Exists(readme))
        {
            sb.AppendLine($"No README at generate/{pkg}/README.md.");
        }
        else
        {
            var lines = File.ReadAllLines(readme);
            var start = Array.FindIndex(lines, l => l.StartsWith("## Performance decisions", StringComparison.Ordinal));
            if (start < 0)
            {
                sb.AppendLine("No 'Performance decisions' table in the README (no performance advisories for this package).");
            }
            else
            {
                var end = Array.FindIndex(lines, start + 1, l => l.StartsWith("## ", StringComparison.Ordinal));
                if (end < 0) end = lines.Length;
                sb.AppendLine(string.Join("\n", lines[(start + 1)..end]).Trim());
            }
        }
        sb.AppendLine();
        sb.Append(LookupStrategiesSection(outDir, pkg));
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// P5.1 follow-up: one "name: strategy" line per Lookup, read from the generated
    /// generate/&lt;Package&gt;/appsettings.json "Lookups" section (written by ProjectEmitter, default
    /// Strategy=Auto). Auto means the strategy is chosen at run time from the real reference row count,
    /// so it is printed as such rather than guessed.
    /// </summary>
    private static string LookupStrategiesSection(string outDir, string pkg)
    {
        var appSettings = Path.Combine(outDir, "generate", pkg, "appsettings.json");
        if (!File.Exists(appSettings)) return $"Lookup strategies: no appsettings.json at generate/{pkg}/appsettings.json.";

        using var doc = JsonDocument.Parse(File.ReadAllText(appSettings));
        if (!doc.RootElement.TryGetProperty("Lookups", out var lookups) || lookups.ValueKind != JsonValueKind.Object)
            return "Lookup strategies: none (this package has no Lookup flows).";

        var sb = new StringBuilder("Lookup strategies:\n\n");
        foreach (var lookup in lookups.EnumerateObject())
        {
            var strategy = lookup.Value.TryGetProperty("Strategy", out var s) && s.ValueKind == JsonValueKind.String
                ? s.GetString()
                : null;
            var shown = string.IsNullOrWhiteSpace(strategy) || strategy == "Auto"
                ? "Auto (decided at runtime)"
                : strategy;
            sb.AppendLine($"{lookup.Name}: {shown}");
        }
        return sb.ToString().TrimEnd();
    }

    // ---- section 4 --------------------------------------------------------------------------

    private static string CoverageSection(string outDir, string pkg)
    {
        var reportPath = Path.Combine(outDir, "generate", "coverage-report.md");
        var sb = new StringBuilder();
        if (!File.Exists(reportPath))
        {
            sb.AppendLine("No coverage-report.md under generate/ (run the coverage step first).");
        }
        else
        {
            var lines = File.ReadAllLines(reportPath);
            var header = lines.FirstOrDefault(l => l.StartsWith("| Package |", StringComparison.Ordinal));
            var row = lines.FirstOrDefault(l => l.StartsWith($"| {pkg} |", StringComparison.Ordinal));
            if (header is not null) sb.AppendLine(header);
            if (header is not null) sb.AppendLine(new string('-', Math.Min(header.Length, 80)));
            sb.AppendLine(row ?? $"(no coverage row for {pkg} in coverage-report.md)");
        }
        sb.AppendLine();
        sb.Append("apply-tests --strict findings are printed to the console only; re-run apply-tests --strict to see them.");
        return sb.ToString();
    }

    // ---- section 5 --------------------------------------------------------------------------

    private static string HazardSection(string fillsDir, string pkg, List<string> fillFiles)
    {
        var hits = new List<string>();
        foreach (var file in fillFiles)
        {
            var name = Path.GetRelativePath(fillsDir, file).Replace('\\', '/');
            var lines = File.ReadAllLines(file);
            for (var n = 0; n < lines.Length; n++)
            {
                var line = lines[n];
                var rule = MatchRule(line);
                if (rule is null) continue;
                var shown = rule == "hard-coded password" ? "[line redacted]" : Trunc(line.Trim(), 160);
                hits.Add($"- {name}:{n + 1} [{rule}] {shown}");
            }
        }
        if (hits.Count == 0) return "None found by regex. (A text check only -- it is not a review.)";
        return string.Join("\n", hits);
    }

    private static string? MatchRule(string line)
    {
        if (SqlKeyword.IsMatch(line) && SqlConcat.IsMatch(line)) return "SQL built by concatenation";
        if (DateTimeNow.IsMatch(line)) return "DateTime.Now";
        if (NewLineProperty.IsMatch(line)) return "Environment.NewLine";
        if (DriveOrUnc.IsMatch(line)) return "drive-letter or UNC literal";
        if (EmptyCatch.IsMatch(line)) return "empty catch";
        if (ThreadSleep.IsMatch(line)) return "Thread.Sleep";
        if (PasswordLiteral.IsMatch(line)) return "hard-coded password";
        return null;
    }

    private static string Trunc(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    // ---- section 6 --------------------------------------------------------------------------

    private static string ChecklistSection() =>
        string.Join("\n", Checklist.Select(item => $"- [ ] {item}"));
}
