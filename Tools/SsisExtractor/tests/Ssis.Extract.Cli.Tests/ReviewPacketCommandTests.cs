namespace Ssis.Extract.Cli.Tests;

/// <summary>P5.1: <c>ssisx review-packet</c> writes one capped, read-only review packet per package.</summary>
public class ReviewPacketCommandTests : IDisposable
{
    private const string Package = "Pkg";
    private readonly string _root = Directory.CreateTempSubdirectory("ssisx-review-packet-tests-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private void WriteManifest(params string[] fileNames)
    {
        var entries = fileNames.Select(f =>
            $"{{\"package\":\"{Package}\",\"fileName\":\"{f}\",\"seam\":\"SCR_Foo\",\"gapId\":\"SCRIPT-COLUMN:Pkg:Foo.SCR_Foo\",\"status\":\"Applied\"}}");
        File.WriteAllText(Path.Combine(_root, "fills-applied.json"), "[" + string.Join(",", entries) + "]");
    }

    private void WriteFill(string fileName, string content)
    {
        var dir = Path.Combine(_root, "fills", Package);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, fileName), content);
    }

    private string ReadPacket() =>
        File.ReadAllText(Path.Combine(_root, "review", $"{Package}.review-packet.md"));

    [Fact]
    public void ConcatenatedSql_InAFill_AppearsUnderHazards()
    {
        WriteManifest("Foo.Fills.cs");
        WriteFill("Foo.Fills.cs", "public static class Foo\n{\n    static string Q(int id) => \"SELECT * FROM t WHERE id = \" + id;\n}\n");

        var exit = ReviewPacketCommand.Run(["--out", _root]);

        Assert.Equal(0, exit);
        var packet = ReadPacket();
        var hazards = packet[packet.IndexOf("## 5. Hazards", StringComparison.Ordinal)..packet.IndexOf("## 6. Checklist", StringComparison.Ordinal)];
        Assert.Contains("[SQL built by concatenation]", hazards);
        Assert.Contains("Foo.Fills.cs:3", hazards);
    }

    [Fact]
    public void CleanFill_ReportsNoHazards()
    {
        WriteManifest("Foo.Fills.cs");
        WriteFill("Foo.Fills.cs", "public static class Foo\n{\n    static int Twice(int x) => x * 2;\n}\n");

        Assert.Equal(0, ReviewPacketCommand.Run(["--out", _root]));

        Assert.Contains("None found by regex", ReadPacket());
    }

    [Fact]
    public void Packet_IsCappedAtTheCharacterLimit_WhenAFillIsHuge()
    {
        WriteManifest("Big.Fills.cs");
        WriteFill("Big.Fills.cs", "// " + new string('x', 60_000) + "\n");

        Assert.Equal(0, ReviewPacketCommand.Run(["--out", _root]));

        var packet = ReadPacket();
        Assert.True(packet.Length <= ReviewPacketCommand.MaxCharacters, $"packet is {packet.Length} chars");
        Assert.Contains("## 6. Checklist", packet);
    }

    [Fact]
    public void Performance_ListsEachLookupStrategy_AutoBeingDecidedAtRunTime()
    {
        WriteManifest("Foo.Fills.cs");
        WriteFill("Foo.Fills.cs", "class Foo {}\n");
        var genDir = Path.Combine(_root, "generate", Package);
        Directory.CreateDirectory(genDir);
        File.WriteAllText(Path.Combine(genDir, "appsettings.json"),
            """
            {
              "Lookups": {
                "LKP_Country": { "Strategy": "Auto", "BatchSize": 10000, "MaxCacheMegabytes": 1024 },
                "LKP_Dept": { "Strategy": "FullCache", "BatchSize": 10000, "MaxCacheMegabytes": 1024 }
              }
            }
            """);

        Assert.Equal(0, ReviewPacketCommand.Run(["--out", _root]));

        var packet = ReadPacket();
        var perf = packet[packet.IndexOf("## 3. Performance decisions", StringComparison.Ordinal)..packet.IndexOf("## 4. Coverage", StringComparison.Ordinal)];
        Assert.Contains("LKP_Country: Auto (decided at runtime)", perf);
        Assert.Contains("LKP_Dept: FullCache", perf);
        Assert.DoesNotContain("LKP_Dept: Auto", perf);
    }

    [Fact]
    public void UnknownPackage_IsAUsageError()
    {
        WriteManifest("Foo.Fills.cs");
        WriteFill("Foo.Fills.cs", "class Foo {}\n");

        Assert.Equal(ExitCodes.UsageOrInputError, ReviewPacketCommand.Run(["--out", _root, "--package", "NoSuchPackage"]));
    }
}
