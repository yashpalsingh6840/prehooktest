using System.Text.Json;
using System.Text.Json.Serialization;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Diagnostics;
using Svk.Core;

namespace Svk.Cli;

public static class WalkthroughCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static int Run(string[] args)
    {
        string? spec = null, outDir = null, claimsDir = null, gapsPath = null;
        var packages = new List<string>();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--spec": spec = CliArgs.Require(args, ref i); break;
                case "--out": outDir = CliArgs.Require(args, ref i); break;
                case "--claims": claimsDir = CliArgs.Require(args, ref i); break;
                case "--package": packages.AddRange(CliArgs.SplitPackages(CliArgs.Require(args, ref i))); break;
                // Phase 7.4/7.5 of the independent-review fix plan: an OPTIONAL pointer at a
                // prior `ssisx generate` run's own gaps.json, for the "At a glance" header's gap
                // counts. Parsed as plain JSON (Package/IsBlocking fields only) -- never a
                // reference to Ssis.Extract.Codegen, which SvkCore/SvkCli must never depend on
                // (see SvkCore.csproj's own governance-boundary comment).
                case "--gaps": gapsPath = CliArgs.Require(args, ref i); break;
                case "--help": PrintHelp(); return 0;
                default: Console.Error.WriteLine($"error: unknown option '{args[i]}'."); return 2;
            }
        }

        if (spec is null || outDir is null)
        {
            Console.Error.WriteLine("error: --spec and --out are required. Run 'svk walkthrough --help'.");
            return 2;
        }
        claimsDir ??= Path.Combine(outDir, "walkthrough", "claims");
        var gapCountsByPackage = LoadGapCounts(gapsPath);

        List<Ssis.Extract.Model.Package.PackageSpec> loaded;
        try
        {
            loaded = PackageSpecLoader.Load(spec, packages);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 2;
        }

        if (loaded.Count == 0)
        {
            Console.Error.WriteLine("error: no packages loaded -- check --spec and --package.");
            return 2;
        }

        var crashCount = 0;
        var ordinal = 0;
        foreach (var pkg in loaded)
        {
            ordinal++;
            try
            {
                var steps = ExecutionOrderBuilder.Build(pkg);
                var dataFlowRules = ConformanceRulesBuilder.Build(pkg).Where(r => r.Category == "DataFlow").ToList();

                var claimsPath = Path.Combine(claimsDir, $"{pkg.ObjectName}.claims.json");
                var claims = LoadClaims(claimsPath);
                foreach (var rule in dataFlowRules)
                {
                    if (!claims.ContainsKey(rule.RuleId))
                    {
                        claims[rule.RuleId] = new WalkthroughClaim { RuleId = rule.RuleId };
                    }
                }
                if (!File.Exists(claimsPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(claimsPath)!);
                    var ordered = claims.Values.OrderBy(c => c.RuleId, StringComparer.Ordinal).ToList();
                    File.WriteAllText(claimsPath, JsonSerializer.Serialize(ordered, JsonOptions));
                }

                gapCountsByPackage.TryGetValue(pkg.ObjectName, out var gapCounts);
                var md = WalkthroughBuilder.BuildMarkdown(pkg, steps, dataFlowRules, claims, gapCounts);
                var mdPath = Path.Combine(outDir, "walkthrough", $"{pkg.ObjectName}.walkthrough.md");
                Directory.CreateDirectory(Path.GetDirectoryName(mdPath)!);
                File.WriteAllText(mdPath, md);

                Console.WriteLine($"{pkg.ObjectName}: {steps.Count} step(s), {dataFlowRules.Count} data-flow obligation(s) -> {mdPath}");
            }
            catch (Exception ex)
            {
                // One package's crash must not cost every other package's walkthrough --
                // capture a client-data-free diagnostic (ordinal only, never the package name)
                // and move on to the next package.
                crashCount++;
                var scrubbed = DiagnosticReport.ScrubArgs("svk", "walkthrough", args);
                var diagPath = DiagnosticReport.Capture(
                    "svk", scrubbed, "walkthrough", ex,
                    context: [("Package", $"{ordinal} of {loaded.Count}")],
                    outDir: outDir);
                Console.Error.WriteLine($"error: package {ordinal} of {loaded.Count} hit an unexpected internal error building its walkthrough -- skipped, continuing with the rest.");
                Console.Error.WriteLine($"  A diagnostic file with no client data was written to: {diagPath}");
            }
        }

        return crashCount > 0 ? 98 : 0;
    }

    private static Dictionary<string, WalkthroughClaim> LoadClaims(string path)
    {
        if (!File.Exists(path)) return new Dictionary<string, WalkthroughClaim>(StringComparer.Ordinal);
        var list = JsonSerializer.Deserialize<List<WalkthroughClaim>>(File.ReadAllText(path), JsonOptions) ?? [];
        return list.ToDictionary(c => c.RuleId, StringComparer.Ordinal);
    }

    /// <summary>Reads gaps.json (an `ssisx generate` output) as plain JSON -- only the two fields
    /// this needs (Package, IsBlocking), never Ssis.Extract.Codegen's own GapSpec type, which
    /// SvkCli must not reference (see SvkCore.csproj's governance-boundary comment). Absent/
    /// missing --gaps is not an error: the "At a glance" header just omits the gap-count row.</summary>
    private static Dictionary<string, WalkthroughGapCounts> LoadGapCounts(string? path)
    {
        var result = new Dictionary<string, WalkthroughGapCounts>(StringComparer.Ordinal);
        if (path is null || !File.Exists(path)) return result;

        var rows = JsonSerializer.Deserialize<List<GapRow>>(File.ReadAllText(path), JsonOptions) ?? [];
        foreach (var group in rows.GroupBy(r => r.Package, StringComparer.Ordinal))
        {
            var blocking = group.Count(r => r.IsBlocking);
            result[group.Key] = new WalkthroughGapCounts(blocking, group.Count() - blocking);
        }
        return result;
    }

    private sealed record GapRow(string Package, bool IsBlocking);

    private static void PrintHelp() => Console.WriteLine("""
        svk walkthrough --spec <extract-out-dir> --out <dir> [--claims <dir>] [--package <name>[,<name>...]] [--gaps <gaps.json>]

        One markdown document per package, in real SSIS execution order, calling out
        parallel-execution groups and linking each Data Flow component to its matching
        `ssisx conformance` rule ID. Regenerates the walkthrough .md on every run; the
        claims file (default <out>/walkthrough/claims/<Package>.claims.json) is written
        once, stubbed, and never overwritten again -- record Status/Reviewer/Note there.

        --gaps points at a prior `ssisx generate` run's own gaps.json -- when supplied, each
        package's "At a glance" header shows its blocking/advisory gap count from that run.
        Optional; the walkthrough is fully useful without it.
        """);
}
