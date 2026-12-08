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
}
