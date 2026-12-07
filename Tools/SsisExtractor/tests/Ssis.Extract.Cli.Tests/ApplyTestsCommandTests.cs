using System.Text.Json;
using Ssis.Extract.Model.Analysis;

namespace Ssis.Extract.Cli.Tests;

/// <summary>
/// Covers <c>ApplyTestsCommand</c> -- see <c>Docs/AI-Test-Enrichment-Plan.md</c>. Unlike
/// <c>ApplyFillsCommand</c>, this command needs no <c>gaps.json</c> at all: a "more test" answers
/// no gap, so every file present under <c>MoreTests/</c> is applied unconditionally, and there is
/// no staleness concept to exercise.
///
/// Built as real filesystem integration tests, same reasoning as <see cref="ApplyFillsCommandTests"/>
/// -- this command's whole job is file I/O, so faking it away would test less than doing it.
/// </summary>
public class ApplyTestsCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ssisx-apply-tests-tests-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private const string Package = "Pkg";

    // A real, dependency-free class library: apply-tests now builds this project to verify each
    // copy, so the fixture must be buildable (no package references, so no network restore).
    private const string MinimalTestProjectCsproj = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net8.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """;

    private void WriteGeneratedPackage(bool withTestProject = true)
    {
        Directory.CreateDirectory(Path.Combine(_root, "generate", Package));
        if (!withTestProject) return;
        var testDir = Path.Combine(_root, "generate", $"{Package}.Tests");
        Directory.CreateDirectory(testDir);
        File.WriteAllText(Path.Combine(testDir, $"{Package}.Tests.csproj"), MinimalTestProjectCsproj);
    }

    private string WriteMoreTest(string fileName, string content)
    {
        var dir = Path.Combine(_root, "fills", Package, "MoreTests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);
        File.WriteAllText(path, content);
        return path;
    }

    private List<MoreTestRecordSpec> ReadManifest() =>
        JsonSerializer.Deserialize<List<MoreTestRecordSpec>>(File.ReadAllText(Path.Combine(_root, "tests-applied.json")))!;

    [Fact]
    public void Run_CopiesAnAttributedFile_AndRecordsItsProvenance()
    {
        WriteGeneratedPackage();
        WriteMoreTest("FooMoreTests.cs",
            "// ssisx-more-test: Author=me Date=2026-09-06 Targets=Foo.Bar\nclass X {}\n");

        var exitCode = ApplyTestsCommand.Run(["--out", _root]);

        Assert.Equal(0, exitCode);
        var copied = Path.Combine(_root, "generate", $"{Package}.Tests", "MoreTests", "FooMoreTests.cs");
        Assert.True(File.Exists(copied));

        var manifest = ReadManifest();
        var record = Assert.Single(manifest);
        Assert.Equal(MoreTestStatus.Applied, record.Status);
        Assert.True(record.Attributed);
        Assert.Equal("me", record.Author);
        Assert.Equal("2026-09-06", record.Date);
        Assert.Equal("Foo.Bar", record.Targets);
    }

    [Fact]
    public void Run_RecordsWhetherTargetsAreNamedInTheReadme_AndWarnsOnAMiss()
    {
        WriteGeneratedPackage();
        File.WriteAllText(Path.Combine(_root, "generate", Package, "README.md"),
            "| 1 | Load | `internal async Task DFT_Load(IUnitOfWork uow, CancellationToken ct)` |\n");
        WriteMoreTest("GoodMoreTests.cs", "// ssisx-more-test: Author=me Date=2026-09-06 Targets=Pkg.DFT_Load\nclass A {}\n");
        WriteMoreTest("BadMoreTests.cs", "// ssisx-more-test: Author=me Date=2026-09-06 Targets=Pkg.NoSuchMethod\nclass B {}\n");

        var writer = new StringWriter();
        var original = Console.Out;
        Console.SetOut(writer);
        int exitCode;
        try { exitCode = ApplyTestsCommand.Run(["--out", _root]); }
        finally { Console.SetOut(original); }

        Assert.Equal(0, exitCode); // a miss is a warning, never a refusal
        var manifest = ReadManifest();
        Assert.True(manifest.Single(r => r.FileName == "GoodMoreTests.cs").TargetsResolved);
        Assert.False(manifest.Single(r => r.FileName == "BadMoreTests.cs").TargetsResolved);
        Assert.Contains("Targets 'Pkg.NoSuchMethod' is not named in", writer.ToString());
    }

    [Fact]
    public void Run_CopiesAnUnattributedFile_ButFlagsItAsUndocumented()
    {
        WriteGeneratedPackage();
        WriteMoreTest("BareMoreTests.cs", "class X {}\n");

        var exitCode = ApplyTestsCommand.Run(["--out", _root]);

        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(Path.Combine(_root, "generate", $"{Package}.Tests", "MoreTests", "BareMoreTests.cs")));
        var record = Assert.Single(ReadManifest());
        Assert.Equal(MoreTestStatus.Applied, record.Status);
        Assert.False(record.Attributed);
        Assert.Null(record.Author);
    }

    [Fact]
    public void Run_RejectsOnlyTheFileTheCompilerBlames_AndRemovesItsCopyFromGenerate()
    {
        WriteGeneratedPackage();
        WriteMoreTest("GoodMoreTests.cs", "class Good {}\n");
        var badOriginal = WriteMoreTest("BadMoreTests.cs", "class Bad { int x = ; }\n");

        var exitCode = ApplyTestsCommand.Run(["--out", _root]);

        // 3 = a warning ("some files not applied"), not a crash. The package still builds.
        Assert.Equal(3, exitCode);
        var testDir = Path.Combine(_root, "generate", $"{Package}.Tests", "MoreTests");
        Assert.True(File.Exists(Path.Combine(testDir, "GoodMoreTests.cs")));
        Assert.False(File.Exists(Path.Combine(testDir, "BadMoreTests.cs")));
        // The hand-written original is never deleted or edited -- only the generate/ copy goes.
        Assert.True(File.Exists(badOriginal));

        var manifest = ReadManifest().ToDictionary(r => r.FileName);
        Assert.Equal(MoreTestStatus.Applied, manifest["GoodMoreTests.cs"].Status);
        Assert.Equal(MoreTestStatus.Rejected, manifest["BadMoreTests.cs"].Status);
        Assert.NotEmpty(manifest["BadMoreTests.cs"].CompilerErrors!);
        Assert.Contains("CS1525", string.Join("\n", manifest["BadMoreTests.cs"].CompilerErrors!));
    }

    [Fact]
    public void Run_LeavesTheCopyInPlace_WhenTheBuildFailsForAReasonNoMoreTestFileCaused()
    {
        WriteGeneratedPackage();
        // A malformed project file fails the build before any MoreTests file is compiled -- nothing
        // here can be blamed, so the copy must be left alone and reported. (A missing
        // ProjectReference is only a warning in this SDK, so it cannot be used to force this.)
        File.WriteAllText(
            Path.Combine(_root, "generate", $"{Package}.Tests", $"{Package}.Tests.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework>
            </Project>
            """);
        WriteMoreTest("FooMoreTests.cs", "class Foo {}\n");

        var exitCode = ApplyTestsCommand.Run(["--out", _root]);

        Assert.Equal(3, exitCode);
        Assert.True(File.Exists(Path.Combine(_root, "generate", $"{Package}.Tests", "MoreTests", "FooMoreTests.cs")));
        Assert.Equal(MoreTestStatus.Unverified, Assert.Single(ReadManifest()).Status);
    }

    [Fact]
    public void Run_NeverTouchesGapsJson_OrAnyOtherGenerateOutput()
    {
        WriteGeneratedPackage();
        var gapsPath = Path.Combine(_root, "gaps.json");
        File.WriteAllText(gapsPath, "[{\"sentinel\":true}]");
        var reportPath = Path.Combine(_root, "generate-report.md");
        File.WriteAllText(reportPath, "sentinel report");
        WriteMoreTest("FooMoreTests.cs", "class X {}\n");

        ApplyTestsCommand.Run(["--out", _root]);

        Assert.Equal("[{\"sentinel\":true}]", File.ReadAllText(gapsPath));
        Assert.Equal("sentinel report", File.ReadAllText(reportPath));
    }

    [Fact]
    public void Run_ReportsAnUnknownPackage_AndDoesNotCopyIt_ExitCode1()
    {
        // No generate/Pkg directory at all -- this package was never generated into --out.
        WriteMoreTest("FooMoreTests.cs", "class X {}\n");

        var exitCode = ApplyTestsCommand.Run(["--out", _root]);

        Assert.Equal(1, exitCode);
        Assert.False(Directory.Exists(Path.Combine(_root, "generate", $"{Package}.Tests", "MoreTests")));
        Assert.Empty(ReadManifest());
    }

    [Fact]
    public void Run_ReportsAPackageWithNoTestProject_AndDoesNotCopyIt()
    {
        // generate/Pkg exists but generate/Pkg.Tests does not -- e.g. generated with --skip-tests.
        WriteGeneratedPackage(withTestProject: false);
        WriteMoreTest("FooMoreTests.cs", "class X {}\n");

        var exitCode = ApplyTestsCommand.Run(["--out", _root]);

        Assert.Equal(0, exitCode); // not an "unknown package" refusal -- a different, softer case
        Assert.False(Directory.Exists(Path.Combine(_root, "generate", $"{Package}.Tests")));
        Assert.Empty(ReadManifest());
    }

    [Fact]
    public void Run_ReadsFromACustomFillsDirectory_WhenPassed()
    {
        WriteGeneratedPackage();
        var customFills = Directory.CreateTempSubdirectory("ssisx-apply-tests-custom-fills-").FullName;
        try
        {
            var dir = Path.Combine(customFills, Package, "MoreTests");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "FooMoreTests.cs"), "class X {}\n");

            var exitCode = ApplyTestsCommand.Run(["--out", _root, "--fills", customFills]);

            Assert.Equal(0, exitCode);
            Assert.True(File.Exists(Path.Combine(_root, "generate", $"{Package}.Tests", "MoreTests", "FooMoreTests.cs")));
        }
        finally
        {
            try { Directory.Delete(customFills, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    [Fact]
    public void Run_DoesNotReadTheTestOracleTestsFolder_ApplyFillsOwnFolder()
    {
        // fills/Pkg/Tests/ (TEST-ORACLE, ApplyFillsCommand's own folder) must never be treated as
        // fills/Pkg/MoreTests/ -- the two mechanisms are deliberately kept from ever colliding.
        WriteGeneratedPackage();
        var testsDir = Path.Combine(_root, "fills", Package, "Tests");
        Directory.CreateDirectory(testsDir);
        File.WriteAllText(Path.Combine(testsDir, "OracleTests.cs"), "class X {}\n");

        var exitCode = ApplyTestsCommand.Run(["--out", _root]);

        Assert.Equal(0, exitCode);
        Assert.Empty(ReadManifest());
        Assert.False(File.Exists(Path.Combine(_root, "generate", $"{Package}.Tests", "MoreTests", "OracleTests.cs")));
    }

    // ---- P4.7 test-quality guard (--strict) -------------------------------------------------

    // The minimal test project references no xunit, so each quality fixture declares its own stubs
    // (Fact, Trait, Assert) and is compiled alongside them. Each test writes exactly one file.
    private const string QualityPrelude = """
        using System;
        using System.IO;
        using System.Reflection;
        using System.Threading;
        using System.Threading.Tasks;
        using Stub;

        namespace Stub
        {
            public sealed class FactAttribute : Attribute { }
            public sealed class TraitAttribute : Attribute { public TraitAttribute(string name, string value) { } }
            public static class Assert
            {
                public static void True(bool condition) { }
                public static void Equal<T>(T expected, T actual) { }
            }
        }

        """;

    private static string QualityFile(string provenanceLine, string body) =>
        provenanceLine + "\n" + QualityPrelude + body;

    private int RunQuality(string fileName, string content, bool strict, string? componentMap = null)
    {
        WriteGeneratedPackage();
        if (componentMap is not null)
            File.WriteAllText(Path.Combine(_root, "generate", Package, "component-map.md"), componentMap);
        WriteMoreTest(fileName, content);
        var args = strict ? new[] { "--out", _root, "--strict" } : new[] { "--out", _root };
        return ApplyTestsCommand.Run(args);
    }

    [Fact]
    public void Strict_FlagsAMethodWithNoAssertion_ExitsOne()
    {
        var content = QualityFile("// ssisx-more-test: Author=me Date=2026-12-07", """
            public class QTests
            {
                [Fact]
                public void NoAssert() { var answer = 1 + 1; }
            }
            """);

        var exit = RunQuality("NoAssert.cs", content, strict: true);

        Assert.Equal(1, exit);
        Assert.Equal(MoreTestStatus.Applied, Assert.Single(ReadManifest()).Status);
    }

    [Fact]
    public void Strict_FlagsAMethodWhoseOnlyAssertionIsAssertTrueTrue_ExitsOne()
    {
        var content = QualityFile("// ssisx-more-test: Author=me Date=2026-12-07", """
            public class QTests
            {
                [Fact]
                public void TrivialOnly() { Assert.True(true); }
            }
            """);

        var exit = RunQuality("Trivial.cs", content, strict: true);

        Assert.Equal(1, exit);
        Assert.Equal(MoreTestStatus.Applied, Assert.Single(ReadManifest()).Status);
    }

    [Fact]
    public void Strict_FlagsReflection_ExitsOne()
    {
        var content = QualityFile("// ssisx-more-test: Author=me Date=2026-12-07", """
            public class QTests
            {
                [Fact]
                public void Reflects()
                {
                    var m = typeof(QTests).GetMethod("Reflects", BindingFlags.NonPublic | BindingFlags.Instance);
                    Assert.True(m != null);
                }
            }
            """);

        var exit = RunQuality("Reflect.cs", content, strict: true);

        Assert.Equal(1, exit);
        Assert.Equal(MoreTestStatus.Applied, Assert.Single(ReadManifest()).Status);
    }

    [Fact]
    public void Strict_FlagsASleepOf100msOrMore_ExitsOne()
    {
        var content = QualityFile("// ssisx-more-test: Author=me Date=2026-12-07", """
            public class QTests
            {
                [Fact]
                public void Sleeps()
                {
                    Thread.Sleep(250);
                    Assert.True(1 == 1);
                }
            }
            """);

        var exit = RunQuality("Sleep.cs", content, strict: true);

        Assert.Equal(1, exit);
        Assert.Equal(MoreTestStatus.Applied, Assert.Single(ReadManifest()).Status);
    }

    [Fact]
    public void Strict_FlagsRealIoWithoutTheIntegrationTrait_ExitsOne()
    {
        var content = QualityFile("// ssisx-more-test: Author=me Date=2026-12-07", """
            public class QTests
            {
                [Fact]
                public void Touches()
                {
                    var exists = File.Exists("x.txt");
                    Assert.True(exists || !exists);
                }
            }
            """);

        var exit = RunQuality("Io.cs", content, strict: true);

        Assert.Equal(1, exit);
        Assert.Equal(MoreTestStatus.Applied, Assert.Single(ReadManifest()).Status);
    }

    [Fact]
    public void Strict_FlagsATargetsClassMissingFromComponentMap_ExitsOne()
    {
        var content = QualityFile("// ssisx-more-test: Author=me Date=2026-12-07 Targets=Missing.Thing", """
            public class QTests
            {
                [Fact]
                public void Fine() { Assert.True(1 == 1); }
            }
            """);

        var exit = RunQuality("Targets.cs", content, strict: true,
            componentMap: "# Pkg -- component map\n\n| FooTransform | unit+test |\n");

        Assert.Equal(1, exit);
        Assert.Equal(MoreTestStatus.Applied, Assert.Single(ReadManifest()).Status);
    }

    [Fact]
    public void Strict_TreatsRuleFAsNotEvaluable_WhenNeitherComponentMapNorReadmeExists_ExitsZero()
    {
        var content = QualityFile("// ssisx-more-test: Author=me Date=2026-12-07 Targets=Missing.Thing", """
            public class QTests
            {
                [Fact]
                public void Fine() { Assert.True(1 == 1); }
            }
            """);

        var exit = RunQuality("NotEvaluable.cs", content, strict: true);

        Assert.Equal(0, exit);
        Assert.Equal(MoreTestStatus.Applied, Assert.Single(ReadManifest()).Status);
    }

    [Fact]
    public void Strict_PassesACleanFile_ExitsZero()
    {
        var content = QualityFile("// ssisx-more-test: Author=me Date=2026-12-07 Targets=FooTransform.Bar", """
            public class QTests
            {
                [Fact]
                public void Clean()
                {
                    Thread.Sleep(50);
                    Assert.Equal(2, 1 + 1);
                }

                [Fact]
                [Trait("Category", "Integration")]
                public void RealRead()
                {
                    var exists = File.Exists("x.txt");
                    Assert.True(exists || !exists);
                }
            }
            """);

        var exit = RunQuality("Clean.cs", content, strict: true,
            componentMap: "# Pkg -- component map\n\n| FooTransform | unit+test |\n");

        Assert.Equal(0, exit);
        Assert.Equal(MoreTestStatus.Applied, Assert.Single(ReadManifest()).Status);
    }

    [Fact]
    public void NonStrict_ReportsTheSameFindingButKeepsTheExitCodeAtZero()
    {
        var content = QualityFile("// ssisx-more-test: Author=me Date=2026-12-07", """
            public class QTests
            {
                [Fact]
                public void NoAssert() { var answer = 1 + 1; }
            }
            """);

        var exit = RunQuality("NoAssertNonStrict.cs", content, strict: false);

        Assert.Equal(0, exit);
        Assert.Equal(MoreTestStatus.Applied, Assert.Single(ReadManifest()).Status);
    }

    [Fact]
    public void Run_RequiresOut()
    {
        var exitCode = ApplyTestsCommand.Run([]);
        Assert.Equal(2, exitCode);
    }

    [Fact]
    public void Run_ReportsNothingToDo_WhenNoFillsDirectoryExistsAtAll()
    {
        var exitCode = ApplyTestsCommand.Run(["--out", _root]);
        Assert.Equal(0, exitCode);
        Assert.Empty(ReadManifest());
    }
}
