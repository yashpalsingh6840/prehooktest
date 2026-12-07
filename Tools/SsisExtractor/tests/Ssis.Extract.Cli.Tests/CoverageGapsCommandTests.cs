using System.Text;

namespace Ssis.Extract.Cli.Tests;

/// <summary>
/// Covers <c>CoverageGapsCommand</c> (plan P4.6). Real filesystem fixtures: a hand-written cobertura
/// file, the real source files it points at, and a <c>component-map.md</c>. The generated tree is
/// laid out exactly like <c>ssisx generate</c> writes it, so path resolution is exercised for real.
/// </summary>
public class CoverageGapsCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ssisx-coverage-gaps-tests-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private const string Pkg = "Pkg";
    private const string Marker = " // <-- uncovered";

    // 1-based line numbers are noted per line; the cobertura fixture below points at them.
    private const string WeakSource = """
        namespace Pkg;
        internal sealed class Weak
        {
            public int Covered(int x)
            {
                var a = x + 1;
                return a;
            }
            public int Partly(int x)
            {
                return x * 2;
            }
            public int Missing(int x)
            {
                if (x > 0)
                    return 1;
                return 2;
            }
        }

        """;

    private const string GoodSource = """
        namespace Pkg;
        internal sealed class Good
        {
            public int Value(int x)
            {
                return x;
            }
        }

        """;

    private const string ComponentMap = """
        # Pkg -- component map

        ## DFT_Load

        | Seq | SSIS component | Type | C# unit | Starter test file(s) | Status |
        |---|---|---|---|---|---|
        | 1 | OLESRC_Weak | Microsoft.OLEDBSource | `Weak` | — | unit only |

        """;

    /// <summary>Writes <c>generate/&lt;package&gt;/</c> with its sources, a component map, and a coverage file.</summary>
    private void Generate(string package, string coberturaXml, params (string File, string Text)[] sources)
    {
        var pkgDir = Path.Combine(_root, "generate", package);
        Directory.CreateDirectory(pkgDir);
        foreach (var (file, text) in sources)
            File.WriteAllText(Path.Combine(pkgDir, file), text);
        File.WriteAllText(Path.Combine(pkgDir, "component-map.md"), ComponentMap);

        var resultsDir = Path.Combine(_root, "generate", package + ".Tests", "TestResults", Guid.NewGuid().ToString());
        Directory.CreateDirectory(resultsDir);
        File.WriteAllText(Path.Combine(resultsDir, "coverage.cobertura.xml"), coberturaXml);
    }

    private int Run(params string[] extra) =>
        CoverageGapsCommand.Run(new[] { "--out", _root }.Concat(extra).ToArray());

    private string Packet(string package) =>
        File.ReadAllText(Path.Combine(_root, "coverage-gaps", package + ".md"));

    private static string LineXml(IEnumerable<(int Line, int Hits)> lines) =>
        string.Concat(lines.Select(l => $"<line number=\"{l.Line}\" hits=\"{l.Hits}\" branch=\"False\" />"));

    private static string ClassXml(string name, string file, params (string Method, (int Line, int Hits)[] Lines)[] methods)
    {
        var sb = new StringBuilder();
        sb.Append($"<class name=\"Pkg.{name}\" filename=\"{file}\" line-rate=\"0\" branch-rate=\"0\"><methods>");
        foreach (var (method, lines) in methods)
            sb.Append($"<method name=\"{method}\" signature=\"(System.Int32)\" line-rate=\"0\" branch-rate=\"0\">" +
                      $"<lines>{LineXml(lines)}</lines></method>");
        sb.Append($"</methods><lines>{LineXml(methods.SelectMany(m => m.Lines))}</lines></class>");
        return sb.ToString();
    }

    private static string Cobertura(params string[] classes) =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        "<coverage line-rate=\"0\" branch-rate=\"0\" version=\"1.9\" timestamp=\"0\">" +
        "<sources><source>C:\\unused\\generate\\Pkg\\</source></sources>" +
        "<packages><package name=\"Pkg\"><classes>" + string.Concat(classes) +
        "</classes></package></packages></coverage>";

    /// <summary>Good: 1/1 covered. Weak: 2 of 5 covered (40%). Etl.Core (a sibling folder) must not count.</summary>
    private static string WeakAndGoodCobertura() => Cobertura(
        ClassXml("Good", "Good.cs", ("Value", new[] { (6, 3) })),
        ClassXml("Weak", "Weak.cs",
            ("Covered", new[] { (6, 1), (7, 1) }),
            ("Partly", new[] { (11, 0) }),
            ("Missing", new[] { (15, 0), (16, 0) })),
        ClassXml("CsvRowSource", "..\\Etl.Core\\Csv\\CsvRowSource.cs",
            ("ReadAsync", Enumerable.Range(1, 10).Select(n => (n, 0)).ToArray())));

    [Fact]
    public void Run_WritesAPacket_OnlyForTheClassBelowTarget()
    {
        Generate(Pkg, WeakAndGoodCobertura(),
            ("Weak.cs", WeakSource), ("Good.cs", GoodSource));

        Assert.Equal(0, Run());

        var packet = Packet(Pkg);
        Assert.Contains("Weak.Missing", packet);
        Assert.Contains("Weak.Partly", packet);
        Assert.DoesNotContain("Good.Value", packet);
        Assert.DoesNotContain("Weak.Covered", packet); // fully covered method never listed
    }

    [Fact]
    public void Run_MarksExactlyTheUncoveredLines()
    {
        Generate(Pkg, WeakAndGoodCobertura(),
            ("Weak.cs", WeakSource), ("Good.cs", GoodSource));

        Assert.Equal(0, Run());

        var marked = Packet(Pkg).Split('\n')
            .Where(l => l.EndsWith(Marker, StringComparison.Ordinal))
            .Select(l => l[..^Marker.Length].Trim())
            .ToList();

        // Compared as a set: sections appear in method-rank order (Missing before Partly), not source order.
        Assert.Equal(new[] { "if (x > 0)", "return 1;", "return x * 2;" }, marked.OrderBy(s => s, StringComparer.Ordinal));
        Assert.DoesNotContain("var a = x + 1;" + Marker, Packet(Pkg));
    }

    [Fact]
    public void Run_OrdersMethodsByUncoveredLineCount_Descending()
    {
        Generate(Pkg, WeakAndGoodCobertura(),
            ("Weak.cs", WeakSource), ("Good.cs", GoodSource));

        Assert.Equal(0, Run());

        var packet = Packet(Pkg);
        // Missing has 2 uncovered lines, Partly has 1: Missing must come first.
        Assert.True(packet.IndexOf("Weak.Missing", StringComparison.Ordinal)
                    < packet.IndexOf("Weak.Partly", StringComparison.Ordinal));
    }

    [Fact]
    public void Run_ReportsOwnCodeCoverage_ExcludingEtlCoreAndTests()
    {
        Generate(Pkg, WeakAndGoodCobertura(),
            ("Weak.cs", WeakSource), ("Good.cs", GoodSource));

        Assert.Equal(0, Run());

        var packet = Packet(Pkg);
        // Own lines: Good 1/1 + Weak 2/5 = 3/6 = 50.0%. Counting the 10 Etl.Core lines would give 3/16.
        Assert.Contains("50.0% (3/6 lines), target 80%", packet);
        // 80% of 6 lines is 4.8, rounded up to 5 covered lines; 5 - 3 = 2 more needed.
        Assert.Contains("Uncovered lines needed to reach target: 2", packet);
    }

    [Fact]
    public void Run_NamesTheOwningComponent_FromComponentMap()
    {
        Generate(Pkg, WeakAndGoodCobertura(),
            ("Weak.cs", WeakSource), ("Good.cs", GoodSource));

        Assert.Equal(0, Run());

        Assert.Contains("`DFT_Load` / OLESRC_Weak (Microsoft.OLEDBSource)", Packet(Pkg));
    }

    [Fact]
    public void Run_WritesNothing_ForAPackageAtTarget()
    {
        Generate("Ok", Cobertura(ClassXml("Ok", "Ok.cs", ("Run", new[] { (3, 1) }))),
            ("Ok.cs", "namespace Pkg;\ninternal sealed class Ok\n{\n    public int Run(int x) => x;\n}\n"));

        Assert.Equal(0, Run());

        Assert.False(File.Exists(Path.Combine(_root, "coverage-gaps", "Ok.md")));
        Assert.False(Directory.Exists(Path.Combine(_root, "coverage-gaps")));
    }

    [Fact]
    public void Run_CapsThePacket_AndTruncatesTheRest()
    {
        // 15 methods, each with 60 uncovered lines: far more than 12,000 characters in full.
        var src = new StringBuilder("namespace Pkg;\ninternal sealed class Big\n{\n");
        var line = 3;
        var methods = new List<(string Method, (int Line, int Hits)[] Lines)>();
        for (var m = 0; m < 15; m++)
        {
            src.Append($"    public int M{m:D2}(int x)\n    {{\n");
            line += 2;
            var numbers = new List<(int Line, int Hits)>();
            for (var k = 0; k < 60; k++)
            {
                line++;
                src.Append($"        Console.WriteLine(\"m{m} line {k} padding padding padding\");\n");
                numbers.Add((line, 0));
            }
            src.Append("    }\n");
            line++;
            methods.Add(($"M{m:D2}", numbers.ToArray()));
        }
        src.Append("}\n");

        Generate(Pkg, Cobertura(ClassXml("Big", "Big.cs", methods.ToArray())),
            ("Big.cs", src.ToString()));

        Assert.Equal(0, Run());

        var packet = Packet(Pkg);
        Assert.True(packet.Length <= 12_000, $"packet was {packet.Length} chars");
        Assert.Contains("(truncated)", packet);
        Assert.Contains("further method(s) omitted", packet);
    }

    [Fact]
    public void Run_ExitsWithUsageError_WhenPackageMatchesNothing()
    {
        Generate(Pkg, WeakAndGoodCobertura(),
            ("Weak.cs", WeakSource), ("Good.cs", GoodSource));

        Assert.Equal(ExitCodes.UsageOrInputError, Run("--package", "NoSuchPackage"));
        Assert.False(Directory.Exists(Path.Combine(_root, "coverage-gaps")));
    }
}
