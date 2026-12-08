using System.Text.Json;

namespace Ssis.Extract.Cli.Tests;

/// <summary>
/// Covers <c>ssisx advisory-pack</c>: the deterministic anti-pattern scan over generated C#, the
/// per-package context file, and the input hash. Real filesystem tests against a temp pipeline root
/// (the command's whole job is reading and writing files, so the filesystem is the seam).
/// </summary>
public class AdvisoryPackCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ssisx-advisory-pack-tests-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private const string Package = "Pkg";

    private void WriteFakePipeline()
    {
        var pkgDir = Path.Combine(_root, "gen", "generate", Package);
        Directory.CreateDirectory(Path.Combine(pkgDir, "Mapping"));
        File.WriteAllText(Path.Combine(pkgDir, Package + ".csproj"), "<Project />\n");
        File.WriteAllText(Path.Combine(pkgDir, Package + ".cs"),
            "namespace Pkg;\n" +
            "public class Pkg\n" +
            "{\n" +
            "    public async Task RunAsync(IUnitOfWork uow, CancellationToken ct)\n" +
            "    {\n" +
            "        var n = Load().Result;\n" +
            "    }\n" +
            "}\n");
        File.WriteAllText(Path.Combine(pkgDir, "Mapping", "Foo.cs"),
            "namespace Pkg.Mapping;\n" +
            "public static class Foo\n" +
            "{\n" +
            "    public const string Q = \"SELECT * FROM dbo.Employee\";\n" +
            "    public static int Load() => 1;\n" +
            "}\n");

        // A .Tests project must be excluded from every scan and file index.
        var testsDir = Path.Combine(_root, "gen", "generate", Package + ".Tests");
        Directory.CreateDirectory(testsDir);
        File.WriteAllText(Path.Combine(testsDir, "Leak.cs"), "var x = \"SELECT * FROM t\";\n");

        Directory.CreateDirectory(Path.Combine(_root, "gen"));
        File.WriteAllText(Path.Combine(_root, "gen", "gaps.json"),
            "[{\"Package\":\"Pkg\",\"GapId\":\"ENCRYPTED-SECRET:Pkg:CM\",\"Tier\":\"MissingDatum\"}]");
    }

    private JsonDocument ReadFindings() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, "advisory", "findings.json")));

    [Fact]
    public void Run_FlagsSelectStarAndSyncOverAsync_AndWritesThePackageContext()
    {
        WriteFakePipeline();

        var exit = AdvisoryPackCommand.Run(new[] { "--out", _root });

        Assert.Equal(0, exit);
        using var doc = ReadFindings();
        var rules = doc.RootElement.GetProperty("findings").EnumerateArray()
            .Select(f => f.GetProperty("rule").GetString())
            .ToList();
        Assert.Contains("SELECT-STAR", rules);
        Assert.Contains("SYNC-OVER-ASYNC", rules);

        // The .Tests project's own SELECT * must NOT appear: it is excluded from every scan.
        var files = doc.RootElement.GetProperty("findings").EnumerateArray()
            .Select(f => f.GetProperty("file").GetString())
            .ToList();
        Assert.DoesNotContain(files, f => f!.Contains("Leak", StringComparison.Ordinal));

        var contextPath = Path.Combine(_root, "advisory", "context", Package + ".md");
        Assert.True(File.Exists(contextPath));
        var context = File.ReadAllText(contextPath);
        Assert.Contains("Mapping/Foo.cs", context);
        Assert.Contains("ENCRYPTED-SECRET:Pkg:CM", context);
        Assert.True(File.Exists(Path.Combine(_root, "advisory", "context", "PORTFOLIO.md")));
    }

    [Fact]
    public void Run_ProducesTheSameInputHash_OnTwoConsecutiveRuns()
    {
        WriteFakePipeline();

        Assert.Equal(0, AdvisoryPackCommand.Run(new[] { "--out", _root }));
        string firstHash;
        using (var first = ReadFindings())
            firstHash = first.RootElement.GetProperty("inputHash").GetString()!;
        var firstFindings = File.ReadAllText(Path.Combine(_root, "advisory", "findings.json"));

        Assert.Equal(0, AdvisoryPackCommand.Run(new[] { "--out", _root }));
        using var second = ReadFindings();

        Assert.Equal(firstHash, second.RootElement.GetProperty("inputHash").GetString());
        Assert.Equal(64, firstHash.Length);
        Assert.Equal(firstFindings, File.ReadAllText(Path.Combine(_root, "advisory", "findings.json")));
    }

    /// <summary>Adds a second generated package (its own SELECT * finding) next to <see cref="Package"/>.</summary>
    private void WriteSecondPackage(string name)
    {
        var pkgDir = Path.Combine(_root, "gen", "generate", name);
        Directory.CreateDirectory(pkgDir);
        File.WriteAllText(Path.Combine(pkgDir, name + ".csproj"), "<Project />\n");
        File.WriteAllText(Path.Combine(pkgDir, name + ".cs"),
            "namespace " + name + ";\n" +
            "public static class Q\n" +
            "{\n" +
            "    public const string Q1 = \"SELECT * FROM dbo.Other\";\n" +
            "}\n");
    }

    private static HashSet<string> FindingPackages(JsonDocument doc) =>
        doc.RootElement.GetProperty("findings").EnumerateArray()
            .Select(f => f.GetProperty("package").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

    private static string FindingsHash(JsonDocument doc) =>
        doc.RootElement.GetProperty("inputHash").GetString()!;

    [Fact]
    public void ScopedRunsForAThenB_KeepBothPackagesFindingsAndContext()
    {
        WriteFakePipeline();
        WriteSecondPackage("Pkg2");

        Assert.Equal(0, AdvisoryPackCommand.Run(new[] { "--out", _root, "--package", Package }));
        Assert.Equal(0, AdvisoryPackCommand.Run(new[] { "--out", _root, "--package", "Pkg2" }));

        using var doc = ReadFindings();
        Assert.Equal(new[] { Package, "Pkg2" }, FindingPackages(doc).OrderBy(p => p, StringComparer.Ordinal));
        Assert.False(doc.RootElement.GetProperty("scope").GetProperty("all").GetBoolean());
        Assert.Equal("Pkg2", doc.RootElement.GetProperty("scope").GetProperty("packages")[0].GetString());
        Assert.Equal(new[] { Package, "Pkg2" },
            doc.RootElement.GetProperty("packagesScanned").EnumerateArray().Select(e => e.GetString()!));

        Assert.True(File.Exists(Path.Combine(_root, "advisory", "context", Package + ".md")));
        Assert.True(File.Exists(Path.Combine(_root, "advisory", "context", "Pkg2.md")));
    }

    [Fact]
    public void InputHash_IsIdenticalForAScopedRunAndAFullRun()
    {
        WriteFakePipeline();
        WriteSecondPackage("Pkg2");

        Assert.Equal(0, AdvisoryPackCommand.Run(new[] { "--out", _root, "--package", Package }));
        string scopedHash;
        using (var scoped = ReadFindings()) scopedHash = FindingsHash(scoped);

        Assert.Equal(0, AdvisoryPackCommand.Run(new[] { "--out", _root }));
        using var full = ReadFindings();

        Assert.Equal(scopedHash, FindingsHash(full));
        Assert.True(full.RootElement.GetProperty("scope").GetProperty("all").GetBoolean());
    }

    [Fact]
    public void ScopedRun_LeavesUnselectedPackageContextFilesUntouched()
    {
        WriteFakePipeline();
        WriteSecondPackage("Pkg2");
        Assert.Equal(0, AdvisoryPackCommand.Run(new[] { "--out", _root }));

        var pkg2Context = Path.Combine(_root, "advisory", "context", "Pkg2.md");
        File.WriteAllText(pkg2Context, "sentinel");

        Assert.Equal(0, AdvisoryPackCommand.Run(new[] { "--out", _root, "--package", Package }));

        Assert.Equal("sentinel", File.ReadAllText(pkg2Context));
    }

    [Fact]
    public void UnknownPackage_ExitsTwo_ListingTheAvailablePackages()
    {
        WriteFakePipeline();
        WriteSecondPackage("Pkg2");

        Assert.Equal(2, AdvisoryPackCommand.Run(new[] { "--out", _root, "--package", "Nope" }));
        Assert.False(File.Exists(Path.Combine(_root, "advisory", "findings.json")));
    }

    // ---- coverage.json ------------------------------------------------------------------------

    /// <summary>
    /// Pkg's own classes: Mapping\Foo.cs has 4 lines (2 covered, one of them a branch at 50%) and two
    /// methods. Etl.Core's class (3 covered lines) sits outside the package and must not count.
    /// </summary>
    private const string OwnCobertura = """
        <coverage line-rate="0.5" branch-rate="0.5" version="1.9" timestamp="0">
          <packages><package name="x"><classes>
            <class name="Pkg.Mapping.Foo" filename="Mapping\Foo.cs">
              <methods>
                <method name="Load" signature="()"><lines>
                  <line number="3" hits="1" branch="false" />
                  <line number="4" hits="0" branch="false" />
                </lines></method>
                <method name="Other" signature="()"><lines>
                  <line number="8" hits="0" branch="false" />
                </lines></method>
              </methods>
              <lines>
                <line number="3" hits="1" branch="false" />
                <line number="4" hits="0" branch="false" />
                <line number="8" hits="0" branch="false" />
                <line number="9" hits="1" branch="true" condition-coverage="50% (1/2)" />
              </lines>
            </class>
            <class name="Etl.Core.Csv.Thing" filename="..\Etl.Core\Csv\Thing.cs">
              <lines>
                <line number="2" hits="1" branch="false" />
                <line number="3" hits="1" branch="false" />
                <line number="4" hits="1" branch="false" />
              </lines>
            </class>
          </classes></package></packages>
        </coverage>
        """;

    private void WriteCobertura(string xml)
    {
        var dir = Path.Combine(_root, "gen", "generate", Package + ".Tests", "TestResults", "run1");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "coverage.cobertura.xml"), xml);
    }

    private JsonDocument ReadCoverage() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, "advisory", "coverage.json")));

    private static JsonElement PackageEntry(JsonDocument doc, string name) =>
        doc.RootElement.GetProperty("packages").EnumerateArray()
            .Single(p => p.GetProperty("name").GetString() == name);

    [Fact]
    public void Coverage_OwnSplit_ExcludesEtlCore_AndRecordsTheLowestMethods()
    {
        WriteFakePipeline();
        WriteCobertura(OwnCobertura);

        Assert.Equal(0, AdvisoryPackCommand.Run(new[] { "--out", _root }));

        using var doc = ReadCoverage();
        Assert.Equal(80, doc.RootElement.GetProperty("target").GetInt32());
        var entry = PackageEntry(doc, Package);
        Assert.Equal(50.0, entry.GetProperty("ownLinePct").GetDouble());   // 2 of 4; Etl.Core's 3 excluded
        Assert.Equal(50.0, entry.GetProperty("ownBranchPct").GetDouble()); // 1 of 2 branch conditions
        Assert.False(entry.GetProperty("meetsTarget").GetBoolean());

        var lowest = entry.GetProperty("lowestMethods").EnumerateArray().ToList();
        Assert.Equal(2, lowest.Count);
        Assert.Equal("Other", lowest[0].GetProperty("method").GetString());
        Assert.Equal(0.0, lowest[0].GetProperty("linePct").GetDouble());
        Assert.Equal(1, lowest[0].GetProperty("uncoveredLines").GetInt32());
        Assert.Equal(1, lowest[0].GetProperty("totalLines").GetInt32());
        Assert.Equal("Mapping/Foo.cs", lowest[0].GetProperty("file").GetString());
        Assert.Equal("Load", lowest[1].GetProperty("method").GetString());
    }

    [Fact]
    public void Coverage_WithNoTestRun_RecordsTheReasonInsteadOfDroppingThePackage()
    {
        WriteFakePipeline();

        Assert.Equal(0, AdvisoryPackCommand.Run(new[] { "--out", _root }));

        using var doc = ReadCoverage();
        var entry = PackageEntry(doc, Package);
        Assert.Equal(JsonValueKind.Null, entry.GetProperty("ownLinePct").ValueKind);
        Assert.Equal("no coverage run yet", entry.GetProperty("reason").GetString());
    }

    [Fact]
    public void Coverage_ScopedRun_KeepsOtherPackagesEntries_AndDoesNotRecomputeThem()
    {
        WriteFakePipeline();
        WriteSecondPackage("Pkg2");
        WriteCobertura(OwnCobertura);
        Assert.Equal(0, AdvisoryPackCommand.Run(new[] { "--out", _root }));

        // Pkg's figure in the file is now stale relative to its cobertura; a scoped run for Pkg2 must keep it.
        WriteCobertura(OwnCobertura.Replace("hits=\"0\"", "hits=\"1\""));
        Assert.Equal(0, AdvisoryPackCommand.Run(new[] { "--out", _root, "--package", "Pkg2" }));

        using var doc = ReadCoverage();
        Assert.Equal(50.0, PackageEntry(doc, Package).GetProperty("ownLinePct").GetDouble());
        Assert.Equal("no coverage run yet", PackageEntry(doc, "Pkg2").GetProperty("reason").GetString());
    }

    // ---- maintainability rules ----------------------------------------------------------------

    private void WriteMaintainabilityFixtures()
    {
        var mapping = Path.Combine(_root, "gen", "generate", Package, "Mapping");

        // LONG-METHOD (Big: 89 lines), a const that must NOT trip MAGIC-NUMBER, an expression-bodied
        // literal and a plain literal that MUST, and a block that repeats 8+ lines of Baz.cs.
        var big = new System.Text.StringBuilder("namespace Pkg.Mapping;\npublic static class Bar\n{\n    public static int Big()\n    {\n");
        for (var i = 0; i < 85; i++) big.Append($"        var v{i} = {i};\n");
        big.Append("        return v0;\n    }\n");
        big.Append("    public const int Threshold = 9000;\n");
        big.Append("    public static int Limit() => 5000;\n");
        big.Append("    public static int Small()\n    {\n        var x = 2500;\n        return x;\n    }\n}\n");
        File.WriteAllText(Path.Combine(mapping, "Bar.cs"), big.ToString());

        var copy = new System.Text.StringBuilder("namespace Pkg.Mapping;\npublic static class Baz\n{\n    public static void Copy()\n    {\n");
        for (var i = 0; i < 10; i++) copy.Append($"        var v{i} = {i};\n");
        copy.Append("    }\n}\n");
        File.WriteAllText(Path.Combine(mapping, "Baz.cs"), copy.ToString());
    }

    [Fact]
    public void Maintainability_DetectsLongMethod_DuplicateBlock_AndMagicNumber()
    {
        WriteFakePipeline();
        WriteMaintainabilityFixtures();

        Assert.Equal(0, AdvisoryPackCommand.Run(new[] { "--out", _root }));

        using var doc = ReadFindings();
        var all = doc.RootElement.GetProperty("findings").EnumerateArray().ToList();
        IEnumerable<JsonElement> Rule(string rule) => all.Where(f => f.GetProperty("rule").GetString() == rule);

        var longMethod = Rule("LONG-METHOD").ToList();
        Assert.Single(longMethod);
        Assert.Contains("'Big' spans", longMethod[0].GetProperty("snippet").GetString());

        var duplicates = Rule("DUPLICATE-BLOCK").ToList();
        Assert.NotEmpty(duplicates);
        Assert.Contains("consecutive lines repeated 2 times", duplicates[0].GetProperty("snippet").GetString());

        // The 9000 const is exempt; 5000 (expression body) and 2500 (local) are the two magic literals in Bar.cs.
        var magic = Rule("MAGIC-NUMBER").Where(f => f.GetProperty("file").GetString() == "Mapping/Bar.cs").ToList();
        Assert.Equal(2, magic.Count);
        Assert.DoesNotContain(magic, f => f.GetProperty("snippet").GetString()!.Contains("9000", StringComparison.Ordinal));

        Assert.All(new[] { "LONG-METHOD", "DUPLICATE-BLOCK", "MAGIC-NUMBER" }
            .SelectMany(r => Rule(r)), f => Assert.Equal("maintainability", f.GetProperty("category").GetString()));
    }
}
