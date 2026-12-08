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
}
