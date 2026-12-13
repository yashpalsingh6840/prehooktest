using System.Text;
using System.Text.Json;
using Ssis.Extract.Codegen;
using Ssis.Extract.Model.Analysis;
using Ssis.Extract.Model.Package;
using Ssis.Extract.Model.Serialization;

using Ssis.Extract.Model.Diagnostics;

namespace Ssis.Extract.Cli;

/// <summary>
/// <c>ssisx generate</c> -- the `ssisx generate` plan's Phase 3: the thin CLI shell over
/// <see cref="Ssis.Extract.Codegen.PackageGenerator"/> (all per-package orchestration lives
/// there now, specifically so it's unit/golden-file-testable without PackageLoader/file I/O
/// -- see <c>Ssis.Extract.Codegen.Tests/GenerateGoldenFileTests.cs</c>). This file is left
/// with only what's genuinely CLI-shaped: argument parsing, calling PackageLoader, writing
/// files to disk, and the repo-wide fixed files that only make sense once per --out
/// directory (Directory.Build.props etc. -- see WriteFixedFiles below).
///
/// Scenario coverage matches the plan's milestone 1 table exactly: Flat File Source ->
/// [Derived Column] -> OLE DB Destination (fast load only), N data flows per package,
/// Execute SQL Task as pre-load. Anything else degrades to a <see cref="GenerationGap"/>,
/// never a guess -- see PackageGenerator's own comments for exactly which gate reports which
/// gap.
/// </summary>
internal static class GenerateCommand
{
    public static int Run(string[] args)
    {
        string? input = null;
        string? outDir = null;
        var recursive = false;
        string? namespacePrefix = null;
        // Seams are the default (see the --unsafe-skip-seams case below for why): without
        // them, a Script Task/Script Component's logic is silently omitted from otherwise
        // clean-building, clean-running generated code -- exactly the "compiles and runs but
        // is wrong" failure class this tool otherwise refuses to allow. --seams is kept as an
        // accepted no-op so any script/doc still passing it explicitly keeps working.
        var seams = true;
        // Docs/Generated-Tests-Plan.md's own "Opt-out": named plainly (not "--no-tests"), since
        // skipping tests only loses coverage -- unlike --unsafe-skip-seams, it can never make
        // this tool produce silently WRONG code, so it carries none of that flag's own warning
        // framing.
        var skipTests = false;
        // Off by default -- a .dtsx carries no notification-recipient information at all, so
        // wiring IPackageResultNotifier/AddEmailNotifications unconditionally would add an
        // email-sending call the original SSIS package never had any equivalent of, on the
        // strength of nothing but "maybe someone configures it later" (see the {Package}.
        // Notification gap, only reported when this is set). Opt in once real recipients/SMTP
        // settings actually exist to configure.
        var includeNotifications = false;
        string? fillsDir = null;
        string? configDir = null;
        string? etlCorePath = null;
        var packageNames = new List<string>();
        // net10.0 stays the default -- omitting --framework changes nothing for an existing
        // caller. net8.0 exists because Etl.Core's own EF Core SqlServer provider (10.0.11)
        // targets net10.0 ONLY (confirmed against the real published package, not assumed);
        // the only way to build against net8.0 at all is a DIFFERENT EF Core major version
        // (9.0.15, the newest that still targets net8.0), so this flag has to pick a package
        // version, not just a TFM string. Everything else (Microsoft.Extensions.Hosting/
        // Configuration.UserSecrets, System.Text.Encoding.CodePages, all pinned at 10.0.11)
        // already multi-targets net8.0 for real and stays unchanged either way.
        var framework = "net10.0";
        // local stays the default -- omitting --storage changes nothing for an existing caller.
        var storage = StorageMode.Local;
        // Chunk C: true only when --storage was given explicitly; otherwise the settings file decides per package.
        var storageExplicit = false;
        // Chunk C: --settings <file> (read-only generate-settings.json). Null = no file, behaviour unchanged.
        string? settingsPath = null;
        // P3.9d: domain is the default; --naming ssis is the opt-out that keeps the SSIS component names.
        var namingMode = "domain";

        for (var i = 0; i < args.Length; i++)
        {
            try
            {
                switch (args[i])
                {
                    case "--input": input = RequireValue(args, ref i, "--input"); break;
                    case "--out": outDir = RequireValue(args, ref i, "--out"); break;
                    case "--recursive": recursive = true; break;
                    // Generation is the command a real 73-package portfolio least wants run
                    // all-at-once against -- --package (repeatable, comma-splittable) is how a
                    // caller (human or an AI coding assistant with a limited token budget) asks
                    // for one package, or a small named batch, without touching the rest.
                    case "--package":
                        var pkgArg = RequireValue(args, ref i, "--package");
                        packageNames.AddRange(pkgArg.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
                        break;
                    case "--namespace-prefix": namespacePrefix = RequireValue(args, ref i, "--namespace-prefix"); break;
                    case "--seams": seams = true; break;
                    // DISABLED (2026-09-22, on the user's own explicit call): this used to opt
                    // back into the pre-seams behavior for a Script Component's own produced
                    // columns -- silently omitted, no compile-time signal at all. That capability
                    // is now turned OFF: the flag is still accepted (so an old script/doc that
                    // passes it doesn't break), but it no longer has any effect -- seams are
                    // always emitted, exactly like the default. A Script Task's own seam was
                    // NEVER affected by this flag in the first place (ScriptTaskEmitter.Emit is
                    // unconditional -- see its own doc comment). If a real need to skip seams
                    // ever comes back, re-enable by setting `seams = false` here again.
                    case "--unsafe-skip-seams":
                        Console.Error.WriteLine("warning: --unsafe-skip-seams is currently disabled -- seams are always emitted regardless of this flag.");
                        break;
                    case "--skip-tests": skipTests = true; break;
                    case "--notifications": includeNotifications = true; break;
                    case "--settings": settingsPath = RequireValue(args, ref i, "--settings"); break;
                    case "--fills": fillsDir = RequireValue(args, ref i, "--fills"); break;
                    case "--config-dir": configDir = RequireValue(args, ref i, "--config-dir"); break;
                    // Folds the "copy Etl.Core alongside the generated output" step into this
                    // command instead of leaving it as a separate manual step someone (a human,
                    // or an AI assistant with limited budget/attention) can forget -- exactly
                    // what happened running this through GitHub Copilot: the tool correctly
                    // reported the gap, but nothing forced the follow-up copy to actually run.
                    case "--etl-core": etlCorePath = RequireValue(args, ref i, "--etl-core"); break;
                    case "--framework":
                        var fw = RequireValue(args, ref i, "--framework");
                        if (!SupportedFrameworks.Contains(fw))
                        {
                            Console.Error.WriteLine($"error: --framework '{fw}' is not supported. Supported values: {string.Join(", ", SupportedFrameworks.OrderBy(f => f, StringComparer.Ordinal))}.");
                            return 2;
                        }
                        framework = fw;
                        break;
                    case "--naming":
                        var nm = RequireValue(args, ref i, "--naming");
                        if (nm.Equals("ssis", StringComparison.Ordinal) || nm.Equals("domain", StringComparison.Ordinal)) namingMode = nm;
                        else
                        {
                            Console.Error.WriteLine($"error: --naming '{nm}' is not supported. Supported values: ssis, domain.");
                            return 2;
                        }
                        break;
                    case "--storage":
                        var st = RequireValue(args, ref i, "--storage");
                        storageExplicit = true;
                        if (st.Equals("local", StringComparison.OrdinalIgnoreCase)) storage = StorageMode.Local;
                        else if (st.Equals("s3", StringComparison.OrdinalIgnoreCase)) storage = StorageMode.S3;
                        else
                        {
                            Console.Error.WriteLine($"error: --storage '{st}' is not supported. Supported values: local, s3.");
                            return 2;
                        }
                        break;
                    default:
                        Console.Error.WriteLine($"error: unknown generate option '{args[i]}'");
                        return 2;
                }
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine($"error: {ex.Message}");
                return 2;
            }
        }

        if (input is null || outDir is null)
        {
            Console.Error.WriteLine("error: --input and --out are required. Run 'ssisx --help'.");
            return 2;
        }

        // Phase 1.5 (R6): an EXPLICITLY given --etl-core that doesn't exist is a typo -- a hard
        // usage error up front, not a soft advisory discovered only after Generated.slnx has
        // already been written referencing an Etl.Core/ directory nothing ever put there
        // (confirmed as exactly this shape: WriteFixedFiles's own try/catch around the copy
        // only ever fires for a permission-style failure, not a straightforwardly-missing
        // source directory, which Directory copy helpers tend to treat as "0 files", not an
        // exception). Checked here, before anything is written, rather than folded into that
        // later try/catch.
        if (etlCorePath is not null && !Directory.Exists(etlCorePath))
        {
            Console.Error.WriteLine($"error: --etl-core '{etlCorePath}' does not exist.");
            return ExitCodes.UsageOrInputError;
        }

        // Chunk C: --settings <file>. Strict and read-only (see GenerateSettings): any problem is exit 2 with the
        // JSON path named. Explicit CLI flags (--storage, --notifications) are applied per package below.
        var settingsFile = GenerateSettings.Empty;
        if (settingsPath is not null)
        {
            if (!File.Exists(settingsPath))
            {
                Console.Error.WriteLine($"error: --settings '{settingsPath}' does not exist.");
                return ExitCodes.UsageOrInputError;
            }
            try
            {
                settingsFile = GenerateSettings.Load(settingsPath);
            }
            catch (GenerateSettingsException ex)
            {
                Console.Error.WriteLine($"error: {Path.GetFileName(settingsPath)}: {ex.Message}");
                return ExitCodes.UsageOrInputError;
            }
        }

        // A durable copy of this run's own console narration (see RunLog's own doc comment) --
        // every `return` below restores Console.Out/Error via this `using` regardless of where
        // it happens to exit.
        using var runLog = RunLog.Start(Path.Combine(outDir, "generate.log"));

        // Phase 3.2 (R8): delete the three summary files FIRST, not last. They are written fresh
        // at the very end of a successful run (below) -- that ordering alone means a run killed
        // or crashed partway through used to leave the PREVIOUS run's generate-report.md/
        // gaps.json/Generated.slnx sitting next to a half-written (or entirely stale) generate/
        // tree, looking like a complete, trustworthy result when it no longer describes what's
        // actually on disk. Deleting them here instead makes "these three files exist and agree
        // with generate/" true only when a run actually finished.
        DeleteIfExists(Path.Combine(outDir, "generate-report.md"));
        DeleteIfExists(Path.Combine(outDir, "gaps.json"));
        DeleteIfExists(Path.Combine(outDir, "generate", "Generated.slnx"));

        PackageLoader.LoadResult loaded;
        try
        {
            loaded = PackageLoader.Load(input, noRedact: false, recursive, packageNames);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 2;
        }
        using var _ = loaded;

        if (loaded.Packages.Count == 0)
        {
            Console.Error.WriteLine(packageNames.Count > 0
                ? "error: --package matched no packages under this --input -- nothing to generate."
                : "error: no package could be loaded -- nothing to generate.");
            return 2;
        }

        var generateDir = Path.Combine(outDir, "generate");
        var gapsDir = Path.Combine(outDir, "gaps");
        // Fills default to a sibling of generate/, NOT a subdirectory of it: generate/ is
        // regenerated freely (this command's own report says so), while a decisions file is
        // hand-maintained work product that must survive that. Same reasoning, and the same
        // never-overwrite rule, as ConformanceCommand's claims directory.
        fillsDir = Path.GetFullPath(fillsDir ?? Path.Combine(outDir, "fills"));
        var results = new List<PackageGenerateResult>();
        var allGaps = new List<GapSpec>();
        var decisionOutcomes = new List<(string Package, GapDecisionOutcome Outcome)>();

        // Shared Notification:SendEmail comes from the file's defaults only, and is false when unset: a package that
        // wants mail sets notifications.sendEmail for itself. Never true unless the settings explicitly say so.
        var sharedSendEmail = settingsFile.Defaults.Notifications?.SendEmail ?? false;

        var crashCount = 0;
        var crashedPackages = new List<(string Package, string DiagnosticPath)>();
        // P3.7: every naming.json entry's outcome, per package, for generate-report.md (domain mode only).
        var namingResults = new List<(string Package, Ssis.Extract.Codegen.NamingOverrides.NamingOverrideResult Result)>();
        var packageOrdinal = 0;
        foreach (var package in loaded.Packages)
        {
            packageOrdinal++;
            var decisions = LoadDecisions(fillsDir, package.ObjectName);

            Console.WriteLine($"generating {package.ObjectName} ({packageOrdinal} of {loaded.Packages.Count})...");
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            // Apply any legacy .dtsConfig found next to the .dtsx (or in --config-dir) before generating.
            foreach (var o in Ssis.Extract.Dtsx.ConfigurationOverlay.Apply(package, configDir is null ? [] : [Path.GetFullPath(configDir)]))
            {
                Console.WriteLine($"  configuration {o.ConfigName}: applied {o.AppliedCount} override(s) from {o.FilePath}");
                foreach (var n in o.Notes) Console.WriteLine($"    {n}");
            }

            PackageGenerateResult result;
            try
            {
                // P3.2: --naming domain builds the batch naming service per package; ssis (default)
                // passes null, so every migrated site keeps its existing name and output is unchanged.
                // P3.7: under --naming domain, <fills>/<Package>.naming.json names components; ssis mode
                // never reads it, so its output stays byte-identical.
                Ssis.Extract.Codegen.NamingOverrides.NamingOverrideSet? nameOverrides = null;
                if (namingMode == "domain")
                {
                    var nameFileErrors = new List<Ssis.Extract.Codegen.NamingOverrides.NamingOverrideResult>();
                    var nameEntries = Ssis.Extract.Codegen.NamingOverrides.ReadEntries(
                        Path.Combine(fillsDir, $"{package.ObjectName}.naming.json"), nameFileErrors);
                    nameOverrides = Ssis.Extract.Codegen.NamingOverrides.Evaluate(package, nameEntries, nameFileErrors);
                    foreach (var r in nameOverrides.Results) namingResults.Add((package.ObjectName, r));
                }
                var naming = namingMode == "domain"
                    ? Ssis.Extract.Codegen.NamingComponentBuilder.Build(package, nameOverrides!.Applied)
                    : null;
                // Chunk C: per package, an explicit CLI flag wins over the settings file; the file wins over the built-in default.
                var packageSettings = settingsFile.ForPackage(package.ObjectName);
                var packageStorage = storageExplicit
                    ? storage
                    : (string.Equals(packageSettings.Storage?.Mode, "s3", StringComparison.OrdinalIgnoreCase) ? StorageMode.S3 : StorageMode.Local);
                // A package gets notification wiring when --notifications is given or its settings name notification
                // behaviour (sendEmail or a recipient list). Wiring alone never sends mail: SendEmail stays false unless set.
                var packageNotifications = includeNotifications || NotificationsRequested(packageSettings.Notifications);
                result = PackageGenerator.Generate(package, namespacePrefix, decisions, seams, skipTests, packageNotifications, packageStorage, naming, framework, packageSettings);
                if (naming is not null)
                {
                    // P3.7: the packet a reviewer (or the ssisx-naming prompt) answers from. Read-only output.
                    var namingDir = Path.Combine(outDir, "naming");
                    Directory.CreateDirectory(namingDir);
                    File.WriteAllText(Path.Combine(namingDir, $"{package.ObjectName}.naming-packet.md"),
                        Ssis.Extract.Codegen.NamingOverrides.BuildPacket(package, naming, nameOverrides!));
                }
                Console.WriteLine($"  {SummaryLine(result, stopwatch.ElapsedMilliseconds)}");
                foreach (var unwiredLine in UnwiredLines(result))
                    Console.WriteLine($"  {unwiredLine}");
            }
            catch (Exception ex)
            {
                // A real crash generating ONE package must never cost every other package in
                // the batch -- the same "one bad package never costs you the rest" rule this
                // tool already applies to a package that fails to LOAD (PackageLoader's own
                // load-failures.md). Capture a client-data-free diagnostic (ordinal position
                // only, never the package name/path) and move on to the next package.
                crashCount++;
                var scrubbed = DiagnosticReport.ScrubArgs("ssisx", "generate", args);
                var diagPath = DiagnosticReport.Capture(
                    "ssisx", scrubbed, "package-generation", ex,
                    context: [("Package", $"{packageOrdinal} of {loaded.Packages.Count}")],
                    outDir: outDir);
                // Phase 1.3(d): a crashed package used to be visible only as a console line and a
                // diagnostic file -- generate-report.md, the one file this tool writes for someone
                // to read AFTER the run, said nothing about it at all, so a package silently
                // missing from the "Files written" table looked identical to one that was never
                // in --input to begin with.
                crashedPackages.Add((package.ObjectName, diagPath));
                Console.Error.WriteLine($"error: package {packageOrdinal} of {loaded.Packages.Count} hit an unexpected internal error during generation -- skipped, continuing with the rest.");
                Console.Error.WriteLine($"  A diagnostic file with no client data was written to: {diagPath}");
                continue;
            }

            results.Add(result);
            decisionOutcomes.AddRange(decisions.Outcomes.Concat(decisions.Orphans())
                .Select(o => (package.ObjectName, o)));

            // Phase 3.1 (R2): clean this package's own PREVIOUS output before writing this run's
            // -- otherwise a component the package no longer has (renamed, disabled, or removed
            // since the last `ssisx generate` into this same --out) leaves a stale Mapping/*.cs
            // sitting next to this run's own files, and the two together produce confusing
            // compile errors that read like a generator bug, not a stale-output problem. Fills/
            // and TestData/ are explicitly preserved -- both are hand-maintained work product
            // this tool only ever reads, never something it generates, so they must survive a
            // clean the exact same way a conformance claims file survives re-running
            // `conformance`.
            CleanPreviousPackageOutput(generateDir, gapsDir, package.ObjectName);

            foreach (var file in result.Files)
            {
                var path = Path.Combine(generateDir, package.ObjectName, file.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, file.Content);
            }

            // Unlike result.Files, each RelativePath here is already relative to generateDir
            // itself (e.g. "LoadEmployees.Tests/LoadEmployees.Tests.csproj") -- see
            // PackageGenerateResult.SiblingFiles' own doc comment for why a starter test
            // project must be a SIBLING of the main project, not nested inside it.
            foreach (var file in result.SiblingFiles)
            {
                var path = Path.Combine(generateDir, file.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, file.Content);
            }

            // Work packets live under <out>/gaps/, deliberately NOT inside <out>/generate/ --
            // that tree is "the buildable solution" and nothing else, so a stray .md never ends up
            // in a project directory someone is about to `dotnet build`.
            var packetResult = AiPacketEmitter.Emit(package, result.Gaps, result.Files);
            allGaps.AddRange(packetResult.Gaps);
            foreach (var packet in packetResult.Packets)
            {
                var path = Path.Combine(gapsDir, package.ObjectName, packet.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, packet.Content);
            }
        }

        // Phase 3.1 (R2): a package this run never touched (renamed since a previous run into
        // this same --out, or scoped out via --package this time) still has its OLD folder on
        // disk, unreferenced by the Generated.slnx this run is about to write -- reported, never
        // auto-deleted, since it's the only place a since-descoped package's own hand-written
        // fills might still live.
        ReportStalePackageFolders(generateDir, results);

        // Chunk D: the shared package pins are needed when ANY package in this run resolves a serilog provider.
        var anySerilog = loaded.Packages.Any(p => settingsFile.ForPackage(p.ObjectName).Logging?.Provider == "serilog");
        var fixedFileGaps = WriteFixedFiles(generateDir, loaded.Packages, results, etlCorePath, framework, settingsFile.Defaults, sharedSendEmail, anySerilog);

        var gapsPath = Path.Combine(outDir, "gaps.json");
        StableJsonWriter.WriteToFile(allGaps, gapsPath);

        // Advisory: pipeline attributes the packages set that nothing in the reader/generator reads.
        File.WriteAllText(
            Path.Combine(outDir, "unconsumed-attributes.md"),
            ConsumedAttributeLedger.RenderMarkdown(
                ConsumedAttributeLedger.Build(loaded.Packages),
                ConsumedAttributeLedger.BuildTyped(loaded.Packages)));

        var reportPath = Path.Combine(outDir, "generate-report.md");
        WriteReport(reportPath, results, loaded.Failures, crashedPackages, fixedFileGaps, allGaps, decisionOutcomes,
            namingMode == "domain" ? namingResults : null);

        // Phase 5.3 (P3): an EncryptedConnectionManagerSecret gap gets no per-gap packet any more
        // (GapIdentity.HasWorkPacket) -- every one of them says the identical thing, so N copies
        // of the same contract is pure token cost. One portfolio-wide table instead. The gaps
        // themselves are untouched: still in gaps.json, still blocking, still need acknowledging.
        WriteSecretsChecklist(Path.Combine(outDir, "secrets-checklist.md"), loaded.Packages, results, allGaps);

        // Independent-review fix plan, packet-corpus-size round: AiPacketEmitter.PinnedTestingApiBlock
        // used to be embedded verbatim inside EVERY TEST-ORACLE answer -- identical bytes repeated
        // once per gap in the whole run (measured: the single largest contributor to cross-packet
        // duplication on a real portfolio). Written here ONCE, unconditionally -- same
        // always-write-regardless-of-row-count pattern as secrets-checklist.md just above -- so a
        // TEST-ORACLE packet can point at it instead of repeating it.
        Directory.CreateDirectory(gapsDir);
        File.WriteAllText(Path.Combine(gapsDir, "TESTING-API.md"), BuildTestingApiReference());

        // Written unconditionally, at the --out ROOT (not inside generate/, not inside gaps/)
        // specifically so it is the first thing visible to anyone -- a person or an AI coding
        // assistant -- who opens this output folder directly, regardless of which repo/workspace
        // root their tool auto-loaded instructions from (or didn't). This exists because relying
        // solely on Tools/.github/copilot-instructions.md failed in practice: a caller who opens
        // the GENERATED solution on its own (e.g. Generated.slnx directly in an IDE) never has
        // Tools/ in view at all, so nothing there was ever going to be picked up automatically.
        WriteAiAssistantGuide(Path.Combine(outDir, "HOW-TO-FILL-GAPS.md"), allGaps, fillsDir, outDir);

        var totalFiles = results.Sum(r => r.Files.Count + r.SiblingFiles.Count);
        var totalGaps = results.Sum(r => r.Gaps.Count) + fixedFileGaps.Count;
        var packets = allGaps.Count(g => g.PacketPath is not null);
        Console.WriteLine($"generate: {totalFiles} file(s) written across {results.Count} package(s), {totalGaps} gap(s) -- see {reportPath}");
        Console.WriteLine($"  {packets} work packet(s) written to {gapsDir}  (paste one into a chat window; see gaps.json for the index)");
        if (decisionOutcomes.Count > 0)
        {
            var applied = decisionOutcomes.Count(o => o.Outcome.Status == GapDecisionStatus.Applied);
            var refused = decisionOutcomes.Count - applied;
            Console.WriteLine($"  {applied} confirmed decision(s) applied from {fillsDir}" +
                              $"{(refused > 0 ? $", {refused} NOT used -- see the report" : "")}");
        }

        if (crashCount > 0)
        {
            Console.WriteLine($"  {crashCount} package(s) crashed during generation and were skipped -- see the diagnostic file(s) reported above");
        }

        // Phase 1.5 (R6): the exit-code contract, see ExitCodes.cs. Two real bugs here before
        // this fix:
        //  - `totalGaps` counted EVERY gap, including non-blocking Advisory ones (the always-
        //    present {Package}.Notification gap alone made a clean 0/BlockingGaps outcome
        //    unreachable for any real package -- confirmed across all 83 tracked fixtures).
        //  - There was no way to tell "wrote real files, some gaps remain" (exit 3, meaningful)
        //    apart from "wrote NOTHING at all" (also exit 3) without re-parsing generate-report.md.
        var totalBlockingGaps = results.Sum(r => r.Gaps.Count(g => g.IsBlocking)) + fixedFileGaps.Count(g => g.IsBlocking);
        if (crashCount > 0) return ExitCodes.PartialCrash;
        if (totalFiles == 0) return ExitCodes.NothingWritten;
        return totalBlockingGaps > 0 ? ExitCodes.BlockingGaps : ExitCodes.Ok;
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>
    /// Phase 3.1 (R2): removes everything this tool itself generated for one package on a PRIOR
    /// run, so this run's own output is never mixed with a leftover file (e.g. Mapping/*.cs for
    /// a component the package no longer has). Fills/ and TestData/ are preserved untouched --
    /// see <see cref="CleanDirectoryPreserving"/>. Also removes gaps/&lt;Pkg&gt;/ entirely (that
    /// tree carries no hand-maintained content at all -- every file in it is a generated work
    /// packet, safe to fully replace).
    /// </summary>
    private static void CleanPreviousPackageOutput(string generateDir, string gapsDir, string packageName)
    {
        CleanDirectoryPreserving(Path.Combine(generateDir, packageName), "Fills", "TestData");
        CleanDirectoryPreserving(Path.Combine(generateDir, $"{packageName}.Tests"), "Fills", "TestData");

        var gapsPkgDir = Path.Combine(gapsDir, packageName);
        if (Directory.Exists(gapsPkgDir)) Directory.Delete(gapsPkgDir, recursive: true);
    }

    /// <summary>
    /// Deletes every file and subdirectory directly under <paramref name="dir"/> EXCEPT the
    /// named subdirectories (kept, and left completely untouched, contents included). A no-op if
    /// <paramref name="dir"/> doesn't exist -- the ordinary case for a package this --out has
    /// never generated before.
    /// </summary>
    private static void CleanDirectoryPreserving(string dir, params string[] preserve)
    {
        if (!Directory.Exists(dir)) return;

        var preserveSet = new HashSet<string>(preserve, StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(dir))
            File.Delete(file);
        foreach (var subDir in Directory.EnumerateDirectories(dir))
        {
            if (preserveSet.Contains(Path.GetFileName(subDir))) continue;
            Directory.Delete(subDir, recursive: true);
        }
    }

    /// <summary>
    /// Phase 3.1 (R2): a package folder under generate/ that this run neither cleaned nor wrote
    /// to (renamed since a previous run into this same --out, or scoped out of this run via
    /// --package) is dead weight Generated.slnx no longer references -- reported so a human
    /// notices, never deleted automatically, since it may be the only place that package's own
    /// hand-written Fills/TestData still live.
    /// </summary>
    private static void ReportStalePackageFolders(string generateDir, List<PackageGenerateResult> results)
    {
        if (!Directory.Exists(generateDir)) return;

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Etl.Core", "Shared" };
        foreach (var r in results)
        {
            known.Add(r.PackageName);
            known.Add($"{r.PackageName}.Tests");
        }

        foreach (var dir in Directory.EnumerateDirectories(generateDir))
        {
            var name = Path.GetFileName(dir);
            if (known.Contains(name)) continue;
            Console.WriteLine($"warning: stale package folder '{name}' under {generateDir} is not referenced by Generated.slnx (from a previous run, or a package not generated this time) -- not deleted automatically; remove it by hand once you've confirmed nothing in it (e.g. hand-written Fills/) is still needed.");
        }
    }

    /// <summary>
    /// Reads <c>fills/&lt;Package&gt;.decisions.json</c> if it exists. Deliberately does NOT write
    /// a stub when it doesn't -- unlike a conformance claims file, where a stub of all-Pending
    /// rules is a useful starting point, a decisions file is only worth creating once there is an
    /// answered work packet to record, and an empty one on disk would just be noise in every
    /// output directory.
    ///
    /// A malformed file is a hard error rather than a silent "no decisions": someone recorded a
    /// decision and it is not taking effect, which must not look like never having made one.
    /// </summary>
    private static GapDecisions LoadDecisions(string fillsDir, string packageName)
    {
        var path = Path.Combine(fillsDir, $"{packageName}.decisions.json");
        if (!File.Exists(path)) return GapDecisions.None;

        var parsed = JsonSerializer.Deserialize<Dictionary<string, GapDecisionSpec>>(File.ReadAllText(path), DecisionReadOptions)
            ?? throw new InvalidOperationException($"'{path}' parsed as null -- expected a JSON object keyed by GapId.");
        return new GapDecisions(parsed);
    }

    private static readonly JsonSerializerOptions DecisionReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly HashSet<string> SupportedFrameworks = new(StringComparer.Ordinal) { "net8.0", "net10.0" };

    /// <summary>
    /// The one package version that actually depends on <paramref name="framework"/> --
    /// Microsoft.EntityFrameworkCore.SqlServer 10.0.11 targets net10.0 ONLY (confirmed against
    /// the real published package), so net8.0 needs a different EF Core MAJOR VERSION (9.0.15,
    /// the newest 9.x that still targets net8.0), not just a different TargetFramework string.
    /// Every other pinned package (Microsoft.Extensions.Hosting/Configuration.UserSecrets,
    /// System.Text.Encoding.CodePages, all at 10.0.11) already multi-targets net8.0 for real
    /// and is unaffected -- confirmed the same way, not assumed by analogy with this one.
    /// </summary>
    private static string EfCoreSqlServerVersionFor(string framework) => framework switch
    {
        "net8.0" => "9.0.15",
        "net10.0" => "10.0.11",
        _ => throw new ArgumentOutOfRangeException(nameof(framework), framework, $"unsupported framework -- expected one of: {string.Join(", ", SupportedFrameworks.OrderBy(f => f, StringComparer.Ordinal))}"),
    };

    /// <summary>
    /// A transitive dependency of AWSSDK.S3 (the --storage s3 feature), pinned explicitly because
    /// NuGet's own built-in vulnerability audit (NU1902/NU1903, an error under this project's own
    /// TreatWarningsAsErrors) flags whatever version floats in otherwise. Real, confirmed advisories
    /// (GHSA-2fmv-rv2c-59x7 moderate, GHSA-846f-f764-76mx high -- both a SignedCms.CheckSignature
    /// DoS, fetched from GitHub's own advisory pages, not assumed): fixed in 10.0.13 for the 10.x
    /// line, 8.0.2 for the 8.x line -- this package ships parallel major-version lines matching the
    /// .NET runtime's own versioning, the same shape EfCoreSqlServerVersionFor already handles for a
    /// genuinely different reason (a different MAJOR VERSION, not just a patch bump) -- so this one
    /// needs the identical per-framework switch, not a single shared version number.
    /// </summary>
    private static string SecurityCryptographyPkcsVersionFor(string framework) => framework switch
    {
        "net8.0" => "8.0.2",
        "net10.0" => "10.0.13",
        _ => throw new ArgumentOutOfRangeException(nameof(framework), framework, $"unsupported framework -- expected one of: {string.Join(", ", SupportedFrameworks.OrderBy(f => f, StringComparer.Ordinal))}"),
    };

    private static string[] BuildDirectoryBuildProps(string framework) =>
    [
        "<Project>",
        "",
        "  <PropertyGroup>",
        $"    <TargetFramework>{framework}</TargetFramework>",
        "    <LangVersion>latest</LangVersion>",
        "    <Nullable>enable</Nullable>",
        "    <ImplicitUsings>enable</ImplicitUsings>",
        "    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>",
        // NU1900 fires whenever NuGet's vulnerability-audit service (api.nuget.org) is
        // unreachable -- a real, confirmed failure mode on a client machine with restricted
        // outbound internet (not hypothetical: it broke restore for every single generated
        // package on a real client portfolio, 2026-10-16). It is purely a connectivity signal,
        // never a real finding, unlike NU1901-1904 (an ACTUAL vulnerability, reachable or not)
        // which must stay fatal under TreatWarningsAsErrors -- so only NU1900 is exempted here,
        // not the audit feature as a whole.
        "    <WarningsNotAsErrors>NU1900</WarningsNotAsErrors>",
        "    <InvariantGlobalization>false</InvariantGlobalization>",
        "  </PropertyGroup>",
        "",
        "</Project>",
    ];

    /// <summary>Chunk D: central pins for the Serilog packages, added ONLY when a package in this run resolves
    /// logging.provider "serilog" (ilogger output stays byte-identical). Chosen as the newest stable versions that
    /// list BOTH net8.0 and net10.0 in their own nuspec (checked against nuget.org, 2026-12) and restore on both
    /// (a real `dotnet restore` per framework). Mirrored verbatim in Tools/Etl.Core/Directory.Packages.props.</summary>
    internal static readonly string[] SerilogPackageVersionLines =
    [
        "    <PackageVersion Include=\"Serilog.Extensions.Hosting\" Version=\"10.0.0\" />",
        "    <PackageVersion Include=\"Serilog.Settings.Configuration\" Version=\"10.0.1\" />",
        "    <PackageVersion Include=\"Serilog.Sinks.Console\" Version=\"6.1.2\" />",
        "    <PackageVersion Include=\"Serilog.Sinks.File\" Version=\"7.0.0\" />",
    ];

    internal static string[] BuildDirectoryPackagesProps(string framework, bool serilog = false) =>
    [
        "<Project>",
        "",
        "  <PropertyGroup>",
        "    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>",
        "    <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>",
        "  </PropertyGroup>",
        "",
        "  <ItemGroup>",
        "    <PackageVersion Include=\"AWSSDK.S3\" Version=\"4.0.104.1\" />",
        $"    <PackageVersion Include=\"System.Security.Cryptography.Pkcs\" Version=\"{SecurityCryptographyPkcsVersionFor(framework)}\" />",
        "    <PackageVersion Include=\"CsvHelper\" Version=\"33.1.0\" />",
        "    <PackageVersion Include=\"ExcelDataReader\" Version=\"3.7.0\" />",
        "    <PackageVersion Include=\"MailKit\" Version=\"4.17.0\" />",
        $"    <PackageVersion Include=\"Microsoft.EntityFrameworkCore.SqlServer\" Version=\"{EfCoreSqlServerVersionFor(framework)}\" />",
        "    <PackageVersion Include=\"Microsoft.Extensions.Hosting\" Version=\"10.0.11\" />",
        "    <PackageVersion Include=\"Microsoft.Extensions.Configuration.UserSecrets\" Version=\"10.0.11\" />",
        "    <PackageVersion Include=\"System.Text.Encoding.CodePages\" Version=\"10.0.11\" />",
        // Matches the hand-written reference runtime (not shipped) exactly -- the one source of truth
        // for these three versions (see that repo's own Etl.Core.Tests, which builds against them
        // today). Only referenced by a {PackageName}.Tests project (TestProjectEmitter), never by
        // the main generated project itself.
        "    <PackageVersion Include=\"Microsoft.NET.Test.Sdk\" Version=\"17.14.1\" />",
        "    <PackageVersion Include=\"xunit\" Version=\"2.9.3\" />",
        "    <PackageVersion Include=\"xunit.runner.visualstudio\" Version=\"3.1.4\" />",
        // Lets `dotnet test --collect:\"XPlat Code Coverage\"` work out of the box against every
        // generated {Package}.Tests project -- previously had to be patched in by hand per package
        // (a real, avoidable manual step) to compute a code-coverage report at all.
        "    <PackageVersion Include=\"coverlet.collector\" Version=\"6.0.4\" />",
        .. (serilog ? SerilogPackageVersionLines : Array.Empty<string>()),
        "  </ItemGroup>",
        "",
        "</Project>",
    ];

    /// <summary>
    /// Files written once per --out directory, not per package: Directory.Build.props /
    /// Directory.Packages.props (content driven by <paramref name="framework"/> -- see
    /// BuildDirectoryBuildProps/BuildDirectoryPackagesProps below, and Tools/Etl.Core's own
    /// copies alongside this tool, which must match whatever this method would emit for
    /// net10.0) and Shared/appsettings.Shared.json (TargetDatabase.Server/Database filled in
    /// from whichever generated package resolved one -- see ResolveDatabaseAuth's caller).
    ///
    /// Does NOT copy Etl.Core itself UNLESS <paramref name="etlCorePath"/> is given: that
    /// library is hand-written, "written once" runtime plumbing (see the generate plan's own
    /// context table), not something derivable from a .dtsx the way every file above it is --
    /// this generator has no business assuming where a caller's copy lives, or that one even
    /// exists at all (a caller may only want to inspect the generated source, never build it).
    /// When --etl-core IS given, though, copying it here rather than leaving it as a separate
    /// step is worth doing: a manual follow-up copy is exactly the kind of thing that gets
    /// silently skipped by an agent (or a person) moving fast through a checklist -- confirmed
    /// in practice, not hypothetically, running this through GitHub Copilot. See "Sensitive
    /// credential"-style reasoning elsewhere in this tool for why a MISSING step should fail
    /// loudly rather than be assumed done.
    /// </summary>
    /// <summary>True when a notifications block says something about notification behaviour (sendEmail or a recipient list).
/// Such a package gets its Notification section and the IPackageResultNotifier wiring; it still does not mail unless SendEmail is true.</summary>
private static bool NotificationsRequested(NotificationSettings? n) =>
    n is not null && (n.SendEmail is not null || n.OnSuccessRecipients is not null || n.OnFailureRecipients is not null);

private static List<GenerationGap> WriteFixedFiles(string generateDir, List<PackageSpec> packages, List<PackageGenerateResult> results, string? etlCorePath, string framework, GenerateSettingsScope defaults, bool sharedSendEmail, bool anySerilog)
    {
        Directory.CreateDirectory(generateDir);

        File.WriteAllText(Path.Combine(generateDir, "Directory.Build.props"), JoinLines(BuildDirectoryBuildProps(framework)));
        File.WriteAllText(Path.Combine(generateDir, "Directory.Packages.props"), JoinLines(BuildDirectoryPackagesProps(framework, anySerilog)));
        // P3.8: style gate for the generated solution (Check-GeneratedStyle.ps1 checks the same rules).
        File.WriteAllText(Path.Combine(generateDir, ".editorconfig"), JoinLines(
        [
            "root = true",
            "[*.cs]",
            "indent_style = space",
            "indent_size = 4",
            "end_of_line = lf",
            "charset = utf-8",
            "csharp_style_namespace_declarations = file_scoped:suggestion",
            "csharp_style_var_when_type_is_apparent = true:suggestion",
            "dotnet_sort_system_directives_first = true",
            "max_line_length = 140",
        ]));

        var gaps = new List<GenerationGap>();
        var resolved = results.FirstOrDefault(r => r.TargetServer is not null);
        var server = defaults.Sql?.Server ?? resolved?.TargetServer;
        var database = defaults.Sql?.Database ?? resolved?.TargetDatabase;
        if (server is null)
        {
            gaps.Add(new GenerationGap("Shared/appsettings.Shared.json", "no generated package resolved a target server/database -- TargetDatabase.Server/Database were written as TODO placeholders; fill in manually"));
            server = "TODO";
            database = "TODO";
        }

        // Chunk C: generate-settings.json's defaults fill this shared file; with no file every value below is the original literal.
        var smtp = defaults.Notifications?.Smtp;
        var smtpHost = JStr(smtp?.Host ?? "localhost");
        var smtpPort = smtp?.Port ?? 25;
        var smtpUseSsl = B(smtp?.UseSsl ?? false);
        var fromAddress = JStr(smtp?.SenderAddress ?? "ssis-generated@example.local");
        var logLevel = JStr(defaults.Logging?.Level ?? "Information");
        var includeScopes = B(defaults.Logging?.IncludeScopes ?? true);
        var encrypt = B(defaults.Sql?.Encrypt ?? true);
        var trustCertificate = B(defaults.Sql?.TrustServerCertificate ?? true);

        Directory.CreateDirectory(Path.Combine(generateDir, "Shared"));
        File.WriteAllText(Path.Combine(generateDir, "Shared", "appsettings.Shared.json"), JoinLines(
        [
            "{",
            "  \"TargetDatabase\": {",
            $"    \"Server\": \"{server.Replace("\\", "\\\\")}\",",
            $"    \"Database\": \"{JStr(database)}\",",
            $"    \"Encrypt\": {encrypt},",
            $"    \"TrustServerCertificate\": {trustCertificate},",
            "    \"ConnectTimeoutSeconds\": 15",
            "  },",
            "  \"BulkCopy\": {",
            "    \"UseTableLock\": true,",
            "    \"BatchSize\": 0,",
            "    \"TimeoutSeconds\": 0,",
            "    \"NotifyAfter\": 10000",
            "  },",
            "  \"Notification\": {",
            $"    \"SendEmail\": {B(sharedSendEmail)},",
            $"    \"SmtpHost\": \"{smtpHost}\",",
            $"    \"SmtpPort\": {smtpPort},",
            $"    \"UseSsl\": {smtpUseSsl},",
            $"    \"FromAddress\": \"{fromAddress}\",",
            "    \"FromName\": \"SSIS Generated\"",
            "  },",
            "  \"Logging\": {",
            "    \"LogLevel\": {",
            $"      \"Default\": \"{logLevel}\",",
            "      \"Microsoft\": \"Warning\"",
            "    },",
            "    \"Console\": {",
            $"      \"IncludeScopes\": {includeScopes}",
            "    }",
            "  }",
            "}",
        ]));

        var slnLines = new List<string> { "<Solution>", "  <Folder Name=\"/src/\">", "    <Project Path=\"Etl.Core/Etl.Core.csproj\" />" };
        foreach (var r in results.Where(r => r.Files.Any(f => f.RelativePath == "Program.cs")).OrderBy(r => r.PackageName, StringComparer.Ordinal))
            slnLines.Add($"    <Project Path=\"{r.PackageName}/{r.PackageName}.csproj\" />");
        slnLines.Add("  </Folder>");

        var testProjectPackageNames = results
            .Where(r => r.SiblingFiles.Any(f => f.RelativePath == $"{r.PackageName}.Tests/{r.PackageName}.Tests.csproj"))
            .Select(r => r.PackageName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        if (testProjectPackageNames.Count > 0)
        {
            slnLines.Add("  <Folder Name=\"/tests/\">");
            foreach (var packageName in testProjectPackageNames)
                slnLines.Add($"    <Project Path=\"{packageName}.Tests/{packageName}.Tests.csproj\" />");
            slnLines.Add("  </Folder>");
        }

        // Etl.Core's own unit tests travel with --etl-core (a sibling "Etl.Core.Tests" folder next to
        // the Etl.Core path), so coverage for the branch includes the shared library.
        var etlCoreTestsSource = etlCorePath is null
            ? null
            : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(etlCorePath).TrimEnd(Path.DirectorySeparatorChar)) ?? "", "Etl.Core.Tests");
        if (etlCoreTestsSource is not null && !Directory.Exists(etlCoreTestsSource)) etlCoreTestsSource = null;
        if (etlCoreTestsSource is not null && testProjectPackageNames.Count == 0)
        {
            slnLines.Add("  <Folder Name=\"/tests/\">");
            slnLines.Add("    <Project Path=\"Etl.Core.Tests/Etl.Core.Tests.csproj\" />");
            slnLines.Add("  </Folder>");
        }
        else if (etlCoreTestsSource is not null)
        {
            // Add to the existing /tests/ folder written above.
            var closeIdx = slnLines.FindLastIndex(l => l == "  </Folder>");
            slnLines.Insert(closeIdx, "    <Project Path=\"Etl.Core.Tests/Etl.Core.Tests.csproj\" />");
        }

        slnLines.Add("</Solution>");
        File.WriteAllText(Path.Combine(generateDir, "Generated.slnx"), JoinLines(slnLines));

        // P0.2 (D1): coverage settings for the generated solution. Run-Coverage.ps1 passes this to
        // `dotnet test --settings`, and templates/package-ci.yml passes the same file in CI.
        File.WriteAllText(Path.Combine(generateDir, "coverage.runsettings"), JoinLines(
        [
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>",
            "<RunSettings>",
            "  <DataCollectionRunSettings>",
            "    <DataCollectors>",
            "      <DataCollector friendlyName=\"XPlat Code Coverage\">",
            "        <Configuration>",
            "          <Format>cobertura</Format>",
            "          <Exclude>[*.Tests]*</Exclude>",
            "          <ExcludeByAttribute>GeneratedCodeAttribute,CompilerGeneratedAttribute,ExcludeFromCodeCoverageAttribute</ExcludeByAttribute>",
            "        </Configuration>",
            "      </DataCollector>",
            "    </DataCollectors>",
            "  </DataCollectionRunSettings>",
            "</RunSettings>",
        ]));

        if (etlCorePath is null)
        {
            gaps.Add(new GenerationGap("Etl.Core", "this generator does not produce Etl.Core -- it is hand-written shared plumbing (SqlBulkCopy wrapper, CSV reader, host, email notifier), not derivable from any .dtsx. Pass --etl-core <path> to copy it in as part of this command, or copy the Etl.Core folder shipped alongside this tool (Tools/Etl.Core, a sibling of Tools/SsisExtractor) to generate/Etl.Core/ by hand before building."));
        }
        else
        {
            try
            {
                var etlCoreDest = Path.Combine(generateDir, "Etl.Core");
                var copied = CopyDirectoryExcludingBuildOutput(etlCorePath, etlCoreDest);
                // Overwrite the copied Etl.Core's own two props files with the SAME
                // framework-matched content just written above, regardless of what the source
                // copy's own committed props say -- these two files are the one place
                // Tools/Etl.Core and every generated .csproj must agree byte-for-byte (each
                // side's own doc comment already says "keep in sync"; this makes the OUTPUT
                // side of that promise unconditional rather than trusting a second, manually
                // maintained copy to have been kept current).
                File.WriteAllText(Path.Combine(etlCoreDest, "Directory.Build.props"), JoinLines(BuildDirectoryBuildProps(framework)));
                File.WriteAllText(Path.Combine(etlCoreDest, "Directory.Packages.props"), JoinLines(BuildDirectoryPackagesProps(framework, anySerilog)));
                if (etlCoreTestsSource is not null)
                {
                    var testsCopied = CopyDirectoryExcludingBuildOutput(etlCoreTestsSource, Path.Combine(generateDir, "Etl.Core.Tests"));
                    Console.WriteLine($"copied Etl.Core.Tests ({testsCopied} file(s)) -> {Path.Combine(generateDir, "Etl.Core.Tests")}");
                }
                Console.WriteLine($"copied Etl.Core ({copied} file(s)) from {Path.GetFullPath(etlCorePath)} -> {etlCoreDest} (targeting {framework})");
            }
            catch (Exception ex)
            {
                // A failed copy must still show up as a gap -- the alternative is a Generated.slnx
                // that references a project directory nothing put there, discovered only much
                // later as "Etl.Core (not found)" in an IDE's Solution Explorer.
                gaps.Add(new GenerationGap("Etl.Core", $"--etl-core '{etlCorePath}' could not be copied: {ex.Message}. Copy the Etl.Core folder shipped alongside this tool (Tools/Etl.Core, a sibling of Tools/SsisExtractor) to generate/Etl.Core/ by hand before building."));
            }
        }

        return gaps;
    }

    /// <summary>Plain recursive file copy, skipping any bin/obj directory found anywhere under
    /// the source -- the same exclusion <c>robocopy /XD bin obj</c> gives, reimplemented here
    /// (rather than shelling out to robocopy) so this stays a pure .NET dependency, portable to
    /// whatever OS this CLI itself runs on.</summary>
    private static int CopyDirectoryExcludingBuildOutput(string sourceDir, string destDir)
    {
        if (!Directory.Exists(sourceDir))
        {
            throw new DirectoryNotFoundException($"source directory not found: {Path.GetFullPath(sourceDir)}");
        }

        var fullSource = Path.GetFullPath(sourceDir);
        var copied = 0;
        foreach (var file in Directory.EnumerateFiles(fullSource, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(fullSource, file);
            var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Any(s => s.Equals("bin", StringComparison.OrdinalIgnoreCase) || s.Equals("obj", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var destPath = Path.Combine(destDir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            File.Copy(file, destPath, overwrite: true);
            copied++;
        }

        return copied;
    }

    /// <summary>
    /// Phase 7.3 (L1/L2) of the independent-review fix plan. The old per-package console line
    /// (<c>"done (Nms, F file(s), G gap(s))"</c>) said nothing about how much of the package's own
    /// data flow actually wired, or which one gap kind dominates -- a reader had to open
    /// generate-report.md and count by hand. This reads it straight off
    /// <see cref="PackageGenerateResult.FlowDispositions"/>/<see cref="PackageGenerateResult.Gaps"/>,
    /// which <c>PackageGenerator.Generate</c> already computed; nothing here re-derives anything.
    /// </summary>
    private static string SummaryLine(PackageGenerateResult result, long elapsedMs)
    {
        var wired = result.FlowDispositions.Count(f => f.Wired);
        var total = result.FlowDispositions.Count;
        var blocking = result.Gaps.Count(g => g.IsBlocking);
        var advisory = result.Gaps.Count - blocking;
        var byKind = result.Gaps
            .GroupBy(g => g.Kind)
            .Select(g => (Kind: g.Key, Count: g.Count()))
            .OrderByDescending(x => x.Count)
            .ToList();
        var kindTally = byKind.Count == 0 ? "" : $" [{string.Join(", ", byKind.Select(k => $"{k.Kind} {k.Count}"))}]";
        var dominant = byKind.Count == 0 ? "none" : byKind[0].Kind.ToString();
        var flowPart = total == 0 ? "" : $", {wired}/{total} flow(s) wired";
        return $"done {result.PackageName} ({elapsedMs}ms): {result.Files.Count} file(s){flowPart}, {result.Gaps.Count} gap(s) = {blocking} blocking{kindTally} + {advisory} advisory -- dominant: {dominant}";
    }

    /// <summary>One line per flow that never made it into Program.cs, naming the flow and its
    /// first blocking reason (truncated -- the full text is in generate-report.md/the flow's own
    /// work packet). Empty when every flow wired, which is the common case and prints nothing.</summary>
    private static IEnumerable<string> UnwiredLines(PackageGenerateResult result) =>
        result.FlowDispositions.Where(f => !f.Wired)
            .Select(f => $"unwired: {f.FlowName} -- {Truncate(f.Reason ?? "(no matching blocking gap found)", 120)}");

    private static string Truncate(string s, int max) => s.Length <= max ? s : string.Concat(s.AsSpan(0, max - 3), "...");

    private static void WriteReport(string path, List<PackageGenerateResult> results, List<PackageLoader.LoadFailure> loadFailures, List<(string Package, string DiagnosticPath)> crashedPackages, List<GenerationGap> fixedFileGaps, List<GapSpec> allGaps, List<(string Package, GapDecisionOutcome Outcome)> decisionOutcomes,
        List<(string Package, Ssis.Extract.Codegen.NamingOverrides.NamingOverrideResult Result)>? namingResults = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# ssisx generate -- report");
        sb.AppendLine();
        sb.AppendLine("Phase 3 of the `ssisx generate` plan: one runnable C# project per package, written under `generate/<Package>/`, plus Directory.Build.props/Directory.Packages.props/Shared/appsettings.Shared.json/Generated.slnx written once under `generate/`. Every generated file carries no hand-editing expectation -- regenerate freely; anything a human needs to add belongs in the package's own appsettings.json or a sibling file this tool never writes.");
        sb.AppendLine();

        var totalFiles = results.Sum(r => r.Files.Count + r.SiblingFiles.Count);
        var totalGaps = results.Sum(r => r.Gaps.Count) + fixedFileGaps.Count;
        sb.AppendLine($"**{totalFiles} file(s) written across {results.Count} package(s), {totalGaps} gap(s).**"
            + (crashedPackages.Count > 0 ? $" **{crashedPackages.Count} package(s) crashed during generation -- see below.**" : ""));
        sb.AppendLine();

        sb.AppendLine("| Package | Files written | Starter tests | Gaps |");
        sb.AppendLine("|---|---|---|---|");
        foreach (var r in results.OrderBy(r => r.PackageName, StringComparer.Ordinal))
            sb.AppendLine($"| {r.PackageName} | {r.Files.Count} | {r.SiblingFiles.Count} | {r.Gaps.Count} |");
        sb.AppendLine();

        // COMPONENT-PORT: one extra bullet per package that has at least one unverified component
        // port. Nothing at all is written for a package without one, so output is unchanged for them.
        var portBullets = results.OrderBy(r => r.PackageName, StringComparer.Ordinal)
            .Select(r => (r.PackageName, Line: FormatUnverifiedPortLine(r.Gaps.Count(g => g.Kind == GapKind.ComponentPort))))
            .Where(x => x.Line is not null)
            .ToList();
        if (portBullets.Count > 0)
        {
            foreach (var (pkg, line) in portBullets)
                sb.AppendLine($"- {pkg}: {line}");
            sb.AppendLine();
        }

        // Phase 7.3 (L1/L2): component disposition -- what happened to every pipeline component
        // in every package, not just whether the flow it belongs to wired. Four buckets, see
        // ComponentDisposition's own doc comment: Translated (real generated logic), Passthrough
        // (a recognized no-transform component), Seam (a Script Task/Component ported by a
        // human), Gapped (this tool could not translate it).
        var anyComponents = results.Any(r => r.ComponentDispositions.Count > 0);
        if (anyComponents)
        {
            sb.AppendLine("## Component disposition -- what happened to every pipeline component");
            sb.AppendLine();
            sb.AppendLine("| Package | Translated | Passthrough | Seam | Gapped |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var r in results.OrderBy(r => r.PackageName, StringComparer.Ordinal).Where(r => r.ComponentDispositions.Count > 0))
            {
                var byBucket = r.ComponentDispositions.GroupBy(c => c.Bucket).ToDictionary(g => g.Key, g => g.Count());
                int Count(string bucket) => byBucket.TryGetValue(bucket, out var n) ? n : 0;
                sb.AppendLine($"| {r.PackageName} | {Count("Translated")} | {Count("Passthrough")} | {Count("Seam")} | {Count("Gapped")} |");
            }
            sb.AppendLine();
        }

        // U8: component-map totals -- every package's component-map.md status, bucketed, so the
        // report says how much of the portfolio is unit-tested, folded by design, or missing.
        var mapPackages = results.Where(r => r.ComponentMap is { Count: > 0 }).OrderBy(r => r.PackageName, StringComparer.Ordinal).ToList();
        if (mapPackages.Count > 0)
        {
            var buckets = new[] { "unit+test", "unit only", "no logic", "folded", "gap", "unclassified" };
            sb.AppendLine("## Component map totals -- each package's component-map.md");
            sb.AppendLine();
            sb.AppendLine("| Package | Components | " + string.Join(" | ", buckets) + " |");
            sb.AppendLine("|---|---|" + string.Concat(buckets.Select(_ => "---|")));
            var grand = new int[buckets.Length + 1];
            foreach (var r in mapPackages)
            {
                var counts = buckets.Select(b => r.ComponentMap!.Count(c => ComponentMapEmitter.StatusBucket(c.Status) == b)).ToArray();
                sb.AppendLine($"| {r.PackageName} | {r.ComponentMap!.Count} | " + string.Join(" | ", counts) + " |");
                grand[0] += r.ComponentMap!.Count;
                for (var i = 0; i < counts.Length; i++) grand[i + 1] += counts[i];
            }
            sb.AppendLine($"| **Total** | **{grand[0]}** | " + string.Join(" | ", grand.Skip(1).Select(n => $"**{n}**")) + " |");
            sb.AppendLine();
        }
        sb.AppendLine("## Gaps -- not silently dropped, each has a reason");
        sb.AppendLine();
        var anyGaps = results.Any(r => r.Gaps.Count > 0) || fixedFileGaps.Count > 0;
        if (!anyGaps)
        {
            sb.AppendLine("_None._");
        }
        else
        {
            sb.AppendLine("Each gap carries a stable `GapId` and a tier. **Tier 1/2 gaps have a work packet** under");
            sb.AppendLine("`gaps/<Package>/` -- a self-contained brief you can paste into a chat window. **Tier 3 gaps");
            sb.AppendLine("deliberately do not**: those are missing tool support, and closing them per-package by hand");
            sb.AppendLine("would hide one systemic emitter gap behind N one-off patches. See `gaps.json` for the index.");
            sb.AppendLine();
            sb.AppendLine("| Package | Tier | GapId | Reason |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var g in allGaps)
                sb.AppendLine($"| {g.Package} | {TierLabel(g)} | `{g.GapId}` | {g.Reason} |");
            foreach (var gap in fixedFileGaps)
                sb.AppendLine($"| _(shared)_ | advisory | `{gap.Location}` | {gap.Reason} |");
        }
        sb.AppendLine();

        if (decisionOutcomes.Count > 0)
        {
            sb.AppendLine("## Tier-1 decisions -- what was applied, and what was refused");
            sb.AppendLine();
            sb.AppendLine("Confirmed answers read from `fills/<Package>.decisions.json`, which `ssisx` never writes.");
            sb.AppendLine("A decision is applied only when a human confirmed it, it is complete for its gap kind, and it");
            sb.AppendLine("still matches the evidence it was made against. Anything else is listed here and NOT used --");
            sb.AppendLine("an unconfirmed proposal quietly taking effect is the one outcome this whole mechanism exists");
            sb.AppendLine("to prevent.");
            sb.AppendLine();
            sb.AppendLine("| Package | Status | GapId | Detail |");
            sb.AppendLine("|---|---|---|---|");
            foreach (var (pkg, outcome) in decisionOutcomes)
                sb.AppendLine($"| {pkg} | {outcome.Status} | `{outcome.GapId}` | {outcome.Detail} |");
            sb.AppendLine();
        }

        if (crashedPackages.Count > 0)
        {
            sb.AppendLine("## Packages that crashed during generation -- an internal ssisx bug, not a gap");
            sb.AppendLine();
            sb.AppendLine("Loaded successfully but generation itself threw an unexpected exception -- this is a real,");
            sb.AppendLine("unclassified ssisx defect, not a reported gap. Every OTHER package in this run still");
            sb.AppendLine("generated normally (one package crashing never costs the rest). Check the named diagnostic");
            sb.AppendLine("file for the real exception, and consider filing it.");
            sb.AppendLine();
            sb.AppendLine("| Package | Diagnostic file |");
            sb.AppendLine("|---|---|");
            foreach (var (pkg, diagPath) in crashedPackages)
                sb.AppendLine($"| {pkg} | {diagPath} |");
            sb.AppendLine();
        }

        sb.AppendLine("## Packages that failed to load -- not generated at all");
        sb.AppendLine();
        if (loadFailures.Count == 0)
        {
            sb.AppendLine("_None._");
        }
        else
        {
            sb.AppendLine("| Path | Kind | Reason |");
            sb.AppendLine("|---|---|---|");
            foreach (var f in loadFailures)
                sb.AppendLine($"| {f.Path} | {f.Kind} | {f.Reason} |");
        }

        // P3.7: naming.json outcomes. Only written under --naming domain (namingResults is null otherwise).
        if (namingResults is not null)
        {
            sb.AppendLine();
            sb.AppendLine("## Component names from naming.json (`--naming domain`)");
            sb.AppendLine();
            sb.AppendLine("Read from `<fills>/<Package>.naming.json`. Only **Applied** entries change generated names.");
            sb.AppendLine("Every other status is refused and the derived name is kept. Proposals are written by the");
            sb.AppendLine("`ssisx-naming` prompt with `confirmedBy` empty; a human sets it to apply them.");
            sb.AppendLine();
            if (namingResults.Count == 0)
            {
                sb.AppendLine("_No naming.json entries were read._");
            }
            else
            {
                sb.AppendLine("| Package | Component | Identifier | Status | Reason |");
                sb.AppendLine("|---|---|---|---|---|");
                foreach (var (pkg, r) in namingResults.OrderBy(x => x.Package, StringComparer.Ordinal))
                    sb.AppendLine($"| {pkg} | {r.Entry.ComponentName} | {r.Entry.Identifier} | {r.Status} | {r.Reason} |");
            }
        }

        File.WriteAllText(path, sb.ToString());
    }

    /// <summary>
    /// A short, fully self-contained gap-filling guide, written at the --out ROOT every run.
    /// Deliberately duplicates (rather than just linking to) the handful of facts a reader
    /// actually needs -- this file's whole reason to exist is surviving a context where nothing
    /// else this tool ships (Tools/COPILOT_GUIDE.md, Tools/.github/copilot-instructions.md) is
    /// anywhere in view, e.g. someone opened generate/Generated.slnx directly in an IDE with no
    /// idea Tools/ even exists. See GenerateCommand's own call site for the concrete failure
    /// this was built to close.
    ///
    /// <paramref name="fillsDir"/> is the ACTUAL resolved fills directory for this run (already
    /// an absolute path by the time this is called -- see the call site). Printing the real path
    /// here, rather than a generic "fills/" reference, is itself a fix for a real, repeated
    /// incident: earlier versions of this file always said "fills/" as if that were always
    /// `&lt;out&gt;/fills/`, which is exactly the disposable-by-default location whose contents
    /// were silently lost more than once across sessions. If a caller passed a durable `--fills`
    /// path outside `--out` (the recommended pattern -- see the warning below when they didn't),
    /// this file now says so explicitly and gives the exact command to use, so a reader has no
    /// way to fall back to the wrong default by omission.
    /// </summary>
    /// <summary>
    /// Phase 5.3 (P3): one portfolio-wide table for every <see cref="GapKind.EncryptedConnectionManagerSecret"/>
    /// gap, replacing what used to be one near-identical work packet per connection manager. The
    /// gaps themselves are unchanged (still blocking, still in gaps.json/generate-report.md) --
    /// this file only changes WHERE the "what do I do about this" answer lives.
    /// </summary>
    private static void WriteSecretsChecklist(string path, List<PackageSpec> packages, List<PackageGenerateResult> results, List<GapSpec> allGaps)
    {
        var packagesByName = packages.ToDictionary(p => p.ObjectName);
        var resultsByPackage = results.ToDictionary(r => r.PackageName);
        var rows = allGaps
            .Where(g => g.Kind == GapKind.EncryptedConnectionManagerSecret)
            .OrderBy(g => g.Package, StringComparer.Ordinal)
            .ThenBy(g => g.Location, StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("# Encrypted connection-manager secrets -- checklist");
        sb.AppendLine();
        sb.AppendLine("Every row below carries a DPAPI-encrypted sensitive value in its own .dtsx --");
        sb.AppendLine("undecryptable outside the original author's Windows account, so this tool never");
        sb.AppendLine("extracts the ciphertext or guesses the real value. Each one is still a blocking");
        sb.AppendLine("`EncryptedConnectionManagerSecret` gap in gaps.json/generate-report.md -- this file is");
        sb.AppendLine("just the one place to work through all of them, instead of N near-identical packets.");
        sb.AppendLine();

        if (rows.Count == 0)
        {
            sb.AppendLine("No encrypted connection-manager secrets found in this run.");
        }
        else
        {
            sb.AppendLine("| Package | Connection Manager | Encrypted Properties | User Secrets key | How to acknowledge |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var gap in rows)
            {
                var properties = "(see gaps.json)";
                if (packagesByName.TryGetValue(gap.Package, out var pkg))
                {
                    var cm = pkg.ConnectionManagers.FirstOrDefault(c => c.ObjectName == gap.Location);
                    if (cm is { EncryptedProperties.Count: > 0 })
                        properties = string.Join(", ", cm.EncryptedProperties);
                }

                var key = ResolveSecretsUserSecretsKey(resultsByPackage, gap.Package, gap.Location);
                sb.AppendLine($"| {gap.Package} | {gap.Location} | {properties} | `{key}` | `fills-library/{gap.Package}.decisions.json`, GapId `{gap.GapId}` |");
            }
        }

        sb.AppendLine();
        sb.AppendLine("Acknowledging a row does not supply the secret -- it only records that a human reviewed");
        sb.AppendLine("it (see the ENCRYPTED-SECRET work-packet contract for the exact decisions.json shape).");
        sb.AppendLine("The real value always goes into User Secrets/an environment variable at the key shown,");
        sb.AppendLine("**never** into a tracked decisions.json file.");

        File.WriteAllText(path, sb.ToString());
    }

    /// <summary>
    /// Independent-review fix plan, packet-corpus-size round: the ONE full copy of
    /// <see cref="AiPacketEmitter.PinnedTestingApiBlock"/> for this run -- every TEST-ORACLE work
    /// packet (<c>gaps/&lt;Package&gt;/TEST-ORACLE_...md</c>) embeds only a short recap and a
    /// pointer here instead of repeating this verbatim once per gap. The content is identical
    /// regardless of which package asked for it (it describes the shared <c>PackageHarness</c>/
    /// <c>FakeUnitOfWork</c> test doubles, not anything package-specific), so one copy at the
    /// <c>gaps/</c> root -- not one per package -- is correct.
    /// </summary>
    private static string BuildTestingApiReference()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Known-good testing API -- written once per run");
        sb.AppendLine();
        sb.AppendLine("Every TEST-ORACLE work packet under `gaps/<Package>/` points here instead of repeating");
        sb.AppendLine("this block -- it is identical for every package in this run (it describes the shared");
        sb.AppendLine("`PackageHarness`/`FakeUnitOfWork` test doubles `ssisx generate` always emits, not");
        sb.AppendLine("anything package-specific). Read it once per run, not once per packet.");
        sb.AppendLine();
        sb.AppendLine(AiPacketEmitter.PinnedTestingApiBlock);
        sb.AppendLine();
        sb.AppendLine(AiPacketEmitter.ScriptTaskDtsMappingTable);
        return sb.ToString();
    }

    /// <summary>
    /// Best-effort: reads the SAME <c>appsettings.json</c> this run already generated for the
    /// package (in <see cref="PackageGenerateResult.Files"/>) to say which User Secrets key a
    /// connection manager's real value actually resolves to -- <c>SecondaryConnections:&lt;CM&gt;
    /// :Password</c> when the CM shows up there, else <c>TargetDatabase:Password</c> when the
    /// package's primary connection is SQL-authenticated. Deliberately conservative: nothing in
    /// the generated output records WHICH connection manager fed <c>TargetDatabase</c> (only that
    /// something did), so that half is phrased as "if this is the primary connection" rather than
    /// asserted outright -- a wrong guess here would send someone to edit the wrong secret.
    /// </summary>
    private static string ResolveSecretsUserSecretsKey(Dictionary<string, PackageGenerateResult> resultsByPackage, string package, string connectionManagerName)
    {
        if (!resultsByPackage.TryGetValue(package, out var result))
            return "(see appsettings.json / the generate report)";

        var appsettings = result.Files.FirstOrDefault(f => f.RelativePath == "appsettings.json");
        if (appsettings is null)
            return "(see appsettings.json / the generate report)";

        try
        {
            using var doc = JsonDocument.Parse(appsettings.Content);
            if (doc.RootElement.TryGetProperty("SecondaryConnections", out var secondary)
                && secondary.TryGetProperty(connectionManagerName, out _))
            {
                return $"SecondaryConnections:{connectionManagerName}:Password";
            }

            if (doc.RootElement.TryGetProperty("TargetDatabase", out var target)
                && target.TryGetProperty("AuthMode", out var authMode)
                && authMode.GetString() == "SqlServer")
            {
                return "TargetDatabase:Password (if this is the package's primary connection -- confirm against appsettings.json)";
            }
        }
        catch (JsonException)
        {
            // Fall through to the generic pointer below.
        }

        return "not wired to any generated connection (not used by any wired flow -- see the gap's own reason)";
    }

    private static void WriteAiAssistantGuide(string path, List<GapSpec> allGaps, string fillsDir, string outDir)
    {
        var fillable = allGaps.Where(g => g.Tier is GapTier.MissingDatum or GapTier.MissingLogic).ToList();
        var defaultFillsDir = Path.GetFullPath(Path.Combine(outDir, "fills"));
        var fillsIsDefault = string.Equals(
            fillsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            defaultFillsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        var applyFillsCommand = $"ssisx apply-fills --out <this folder> --fills \"{fillsDir}\"";

        var sb = new StringBuilder();
        sb.AppendLine("# How to fill the gaps in this generated output");
        sb.AppendLine();
        sb.AppendLine("Read this before touching anything under `generate/`. This file was written by");
        sb.AppendLine("`ssisx generate` itself, fresh, every run -- it will be overwritten next time, same as");
        sb.AppendLine($"everything else under this output folder except the fills directory (see below).");
        sb.AppendLine();
        sb.AppendLine("## The fills directory for THIS run -- read this even if you've done this before");
        sb.AppendLine();
        sb.AppendLine($"`--fills` was resolved to:");
        sb.AppendLine();
        sb.AppendLine($"    {fillsDir}");
        sb.AppendLine();
        if (fillsIsDefault)
        {
            sb.AppendLine("**This is the DEFAULT location, and it is INSIDE this disposable `--out` folder.**");
            sb.AppendLine("Anything you write here (a Tier-2 `.cs` fill, a Tier-1 `.decisions.json`) will be");
            sb.AppendLine("permanently lost the next time someone deletes or regenerates this `--out` folder from");
            sb.AppendLine("scratch -- this has already happened for real, more than once, and is exactly why this");
            sb.AppendLine("warning exists. **Before writing any fill, re-run `generate` with an explicit `--fills`");
            sb.AppendLine("pointing OUTSIDE this `--out` folder** -- e.g. `--fills ..\\fills-library` (a sibling of");
            sb.AppendLine("`--out`, not inside it), or ask where the durable fills location for this engagement is");
            sb.AppendLine("if you don't know. Do not write fills into the path above as-is.");
        }
        else
        {
            sb.AppendLine("Good -- this is OUTSIDE the disposable `--out` folder, so it survives `--out` being");
            sb.AppendLine("deleted or regenerated from scratch. Keep using this exact `--fills` path on every");
            sb.AppendLine("`generate`/`apply-fills` call for this engagement, and make sure it's committed to git");
            sb.AppendLine("once a fill is confirmed working (`git add` + `git commit` on that folder) -- an");
            sb.AppendLine("uncommitted fill is still one accidental delete away from being lost.");
        }
        sb.AppendLine();
        sb.AppendLine("## Where things are, relative to THIS file");
        sb.AppendLine();
        sb.AppendLine("- `gaps/<Package>/<GapId>.md` -- auto-generated work packets, one per open gap. Read the");
        sb.AppendLine("  exact one you're working on before writing anything -- it has the real question or the");
        sb.AppendLine("  real script source, not a paraphrase.");
        sb.AppendLine($"- `{fillsDir}\\<Package>\\*.cs` and `{fillsDir}\\<Package>.decisions.json` -- where YOUR");
        sb.AppendLine("  answer goes (the exact path printed above, not a generic `fills/`). **These are empty");
        sb.AppendLine("  right now on purpose.** `ssisx` never writes here, ever -- so an empty folder, or");
        sb.AppendLine("  `apply-fills` reporting \"0 fills applied\", means nobody has answered a packet yet. It");
        sb.AppendLine("  does not mean the packets are missing -- check `gaps/`. If files you expect to be here");
        sb.AppendLine("  are genuinely gone, do NOT re-port everything from scratch before checking whether they");
        sb.AppendLine("  still exist somewhere else (e.g. committed in git, or under an old `--out`'s own");
        sb.AppendLine("  `fills/` from before this path was made explicit).");
        sb.AppendLine("- `generate/<Package>/` -- the generated C# project. **Never hand-edit files here** --");
        sb.AppendLine("  regenerated/overwritten on every `ssisx generate` run. A Script Task/Component's unfilled");
        sb.AppendLine("  logic shows up here as an unimplemented `partial` method (a Script Component's own");
        sb.AppendLine("  combined method, named after the component, or a Script Task's");
        sb.AppendLine("  `RunScriptAsync`) that deliberately fails to build (`CS8795`) until you supply the other");
        sb.AppendLine("  half in the fills directory above -- that failure is intentional, not something to patch");
        sb.AppendLine("  around here.");
        sb.AppendLine("- `generate-report.md` / `gaps.json` -- the full gap list, with every `GapId` and tier.");
        sb.AppendLine("- `secrets-checklist.md` -- every `EncryptedConnectionManagerSecret` gap, portfolio-wide,");
        sb.AppendLine("  one table instead of N near-identical packets.");
        sb.AppendLine();

        if (fillable.Count == 0)
        {
            sb.AppendLine("## Nothing to fill right now");
            sb.AppendLine();
            sb.AppendLine("No Tier-1/2 gaps exist in this output -- either everything generated clean, or every");
            sb.AppendLine("remaining gap is Tier 3 (missing tool support, not something to fill in by hand; see");
            sb.AppendLine("`generate-report.md` for those). If a build still fails with `CS8795`, re-run");
            sb.AppendLine("`ssisx generate` for this package -- something changed since this file was written.");
        }
        else
        {
            sb.AppendLine($"## {fillable.Count} gap(s) waiting for an answer, right now");
            sb.AppendLine();
            sb.AppendLine("| Package | Tier | Kind | GapId | Work packet |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var g in fillable.OrderBy(g => g.Package, StringComparer.Ordinal).ThenBy(g => g.GapId, StringComparer.Ordinal))
            {
                // Phase 5.3 (P3): EncryptedConnectionManagerSecret gets no per-gap packet any
                // more -- point at the one portfolio-wide checklist instead of "(none)", which
                // used to read as though the gap had simply lost its packet.
                var packetRef = g.Kind == GapKind.EncryptedConnectionManagerSecret
                    ? "`secrets-checklist.md`"
                    : g.PacketPath is not null ? $"`{g.PacketPath}`" : "_(none)_";
                sb.AppendLine($"| {g.Package} | {(g.Tier == GapTier.MissingDatum ? "1 -- datum" : "2 -- logic")} | {g.Kind} | `{g.GapId}` | {packetRef} |");
            }
            sb.AppendLine();
            sb.AppendLine("## Names in the generated code (domain is the default)");
            sb.AppendLine();
            sb.AppendLine("Generated classes, methods and files use domain names, not SSIS names (for example `CustomerCsvRow`, `ValidateAndLogStart()`, `ByCountryRouter`). `component-map.md` in each package folder maps every SSIS component to its generated name, and each generated method carries `[SsisComponent(\"<SSIS name>\")]`. GapIds, fill provenance hashes, seam signatures and decisions.json keys do not change. A fill or test that CALLS a generated method or class by its old SSIS name must use the name from `component-map.md`. To get the SSIS names back, regenerate with `--naming ssis`.");
            sb.AppendLine();
            sb.AppendLine("## What to actually do for each tier");
            sb.AppendLine();
            sb.AppendLine("**Tier 1 is one workflow with FOUR different answer shapes -- check the Kind column above");
            sb.AppendLine("before writing anything, they are not interchangeable:**");
            sb.AppendLine();
            sb.AppendLine("- **`LookupJoinKey`** (a missing FACT): open the work packet, read its exact question, do");
            sb.AppendLine("  **not** guess a confident-sounding answer -- confirm it with a human if you're not");
            sb.AppendLine($"  certain. Write the answer into `{fillsDir}\\<Package>.decisions.json`, in the exact JSON");
            sb.AppendLine("  shape the packet shows, with a real `ConfirmedBy`.");
            sb.AppendLine("- **`EncryptedConnectionManagerSecret`** (an acknowledgment, never a value): read");
            sb.AppendLine("  `secrets-checklist.md` at this file's own level, NOT a per-gap packet -- there isn't");
            sb.AppendLine("  one; every instance of this kind says the identical thing, so they're all answered from");
            sb.AppendLine("  that one table instead. It names the real User Secrets key to supply the value at; the");
            sb.AppendLine($"  acknowledgment itself (never the secret) still goes into `{fillsDir}\\<Package>.decisions.json`.");
            sb.AppendLine("- **`TestOracle`** (a starter test the deterministic emitter could not itself derive --");
            sb.AppendLine("  a Conditional Split case, or a test for a filled Script Task/Component seam): the packet");
            sb.AppendLine("  asks for a WHOLE new xUnit test file, not a value in a JSON file. Write it under");
            sb.AppendLine($"  `{fillsDir}\\<Package>\\Tests\\<Name>Tests.cs`, with this comment as the file's own FIRST");
            sb.AppendLine("  line (not above a seam -- there is no seam here, this is a brand-new file):");
            sb.AppendLine("  ```");
            sb.AppendLine("  // ssisx-fill: GapId=<exact GapId> Author=<you> Date=<yyyy-mm-dd> EvidenceSha256=<from the packet>");
            sb.AppendLine("  ```");
            sb.AppendLine("- **`LocalFileSourceData`** (a realistic sample file to replace the synthetic Tier-A");
            sb.AppendLine("  placeholder): the packet names the EXACT file name to use (its own \"Save as\" line --");
            sb.AppendLine($"  do not guess one). Write it under `{fillsDir}\\<Package>\\TestData\\<that exact name>`,");
            sb.AppendLine("  with no comment of any kind (a data file has no provenance convention -- see the packet's");
            sb.AppendLine("  own contract for why).");
            sb.AppendLine();
            sb.AppendLine("**Tier 2 (a Script Task/Component whose real source IS in the packet, just needs");
            sb.AppendLine("porting to C#):** read the packet -- it includes the actual original script text and the");
            sb.AppendLine("exact seam signature you must match (do not rename or reshape it). Write the `.cs` file it");
            sb.AppendLine($"describes under `{fillsDir}\\<Package>\\`, with this comment immediately above the seam,");
            sb.AppendLine("copying `EvidenceSha256` from the packet verbatim:");
            sb.AppendLine();
            sb.AppendLine("```");
            sb.AppendLine("// ssisx-fill: GapId=<exact GapId from the table above> Author=<you> Date=<yyyy-mm-dd> EvidenceSha256=<from the packet>");
            sb.AppendLine("```");
            sb.AppendLine();
            sb.AppendLine("- **`ComponentPort`** (Tier 2, always UNVERIFIED): an unrecognized component with no source. Fill it only if you actually know its behaviour, otherwise say so; it is always recorded UNVERIFIED.");
            sb.AppendLine();
            sb.AppendLine("## After writing a fill");
            sb.AppendLine();
            sb.AppendLine($"Run `{applyFillsCommand}` -- the `--fills` value MUST match the path printed above");
            sb.AppendLine("exactly, or your fill will not be found. This validates and copies your fill into");
            sb.AppendLine("`generate/<Package>/Fills/`, and reports anything still outstanding or stale. `ssisx.exe`");
            sb.AppendLine("lives under `Tools/SsisExtractor/src/Ssis.Extract.Cli/bin/Debug/net8.0/` relative to");
            sb.AppendLine("wherever this was generated FROM -- if you're working from this output folder alone and");
            sb.AppendLine("don't have that path, ask where the `Tools/` folder is before assuming it isn't");
            sb.AppendLine("available; do not skip `apply-fills` and hand-copy a file into `generate/` instead, since");
            sb.AppendLine("that bypasses the staleness/provenance check it exists to provide.");
        }

        sb.AppendLine();
        sb.AppendLine("## Adding more tests -- NOT a gap, do this separately");
        sb.AppendLine();
        sb.AppendLine("Once a package builds clean with zero gaps left above, you can still raise coverage past");
        sb.AppendLine("the deterministic starter tests -- this is voluntary enrichment, never listed in");
        sb.AppendLine("`gaps.json` and never affecting whether a package counts as generatable. Read");
        sb.AppendLine("`generate/<Package>/README.md`'s own \"Test coverage notes\" section (not the whole");
        sb.AppendLine($"`.Tests` project) for what to add, write it under `{fillsDir}\\<Package>\\MoreTests\\`");
        sb.AppendLine("(a `// ssisx-more-test: Author=... Date=... Targets=...` first-line comment is audit-only,");
        sb.AppendLine("never required), then apply with `ssisx apply-tests --out <this folder> --fills");
        sb.AppendLine($"\"{fillsDir}\"`. See `Docs/AI-Test-Enrichment-Plan.md` for the full design.");
        sb.AppendLine();
        sb.AppendLine("## One rule that applies regardless of tier");
        sb.AppendLine();
        sb.AppendLine("Do not attempt to build/run this project against a REAL database, or invent a throwaway one,");
        sb.AppendLine("to \"verify\" a fill -- none is available in this environment. `dotnet build` succeeding is");
        sb.AppendLine("the expected extent of checking here (this does not apply to a `LocalFileSourceData` fill --");
        sb.AppendLine("supplying a realistic sample FILE is precisely what that gap kind asks for; it is the");
        sb.AppendLine("no-server, no-database `dotnet test --filter Category!=Integration` tier this concerns).");

        File.WriteAllText(path, sb.ToString());
    }

    /// <summary>
    /// The per-package generate-report line for unverified component ports (GapKind.ComponentPort).
    /// Returns null for zero, so a package without any gets no line at all.
    /// </summary>
    internal static string? FormatUnverifiedPortLine(int count) =>
        count <= 0
            ? null
            : $"Unverified component ports: {count} (AI-authored behaviour with no source to check against; apply-fills records Basis)";

    /// <summary>Tier 1/2 read as actionable work items; tier 3 reads as an emitter feature request. The packet marker is what a reader scans for.</summary>
    private static string TierLabel(GapSpec gap) => gap.Tier switch
    {
        GapTier.MissingDatum => "1 -- datum (packet)",
        GapTier.MissingLogic => "2 -- logic (packet)",
        GapTier.MissingToolSupport => "3 -- tool",
        _ => "advisory",
    };

    private static string B(bool value) => value ? "true" : "false";

    /// <summary>Escapes a value for a JSON string literal written by hand (the shared appsettings below).</summary>
    private static string JStr(string? value) => (value ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string RequireValue(string[] args, ref int i, string flag)
    {
        if (i + 1 >= args.Length) throw new ArgumentException($"{flag} requires a value");
        i++;
        return args[i];
    }

    /// <summary>Same LF-only-with-trailing-newline rule Ssis.Extract.Codegen's own
    /// Rendering.JoinLines follows (that type is internal to that assembly, so this is a
    /// separate copy, not a shared one) -- for the repo-wide fixed files this command writes
    /// directly rather than through an emitter.</summary>
    private static string JoinLines(IEnumerable<string> lines) => string.Join('\n', lines) + "\n";
}
