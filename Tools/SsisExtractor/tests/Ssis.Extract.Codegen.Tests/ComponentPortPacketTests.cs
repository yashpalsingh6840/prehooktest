using System.Runtime.CompilerServices;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Analysis;
using Ssis.Extract.Model.Package;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>A ComponentPort gap (an unrecognized source with no source to port) gets one small,
/// token-cheap packet, merged with its own companion TEST-ORACLE gap.</summary>
public class ComponentPortPacketTests
{
    private static string ThisFilePath([CallerFilePath] string path = "") => path;

    private static PackageSpec LoadSyntheticFixture(string dtsxFileName)
    {
        var fixturesDir = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures"));
        return DtsxPackageReader.Read(Path.Combine(fixturesDir, dtsxFileName), noRedact: false);
    }

    private static (AiPacketResult Result, GeneratedFile Packet) EmitUnknownSourcePacket()
    {
        var package = LoadSyntheticFixture("SyntheticUnknownSource.dtsx");
        var generated = PackageGenerator.Generate(package, namespacePrefix: null, emitSeams: true);
        var result = AiPacketEmitter.Emit(package, generated.Gaps, generated.Files);
        var packet = Assert.Single(result.Packets, p => Path.GetFileName(p.RelativePath).StartsWith("COMPONENT-PORT_", StringComparison.Ordinal));
        return (result, packet);
    }

    [Fact]
    public void ComponentPort_ProducesOneSmallPacket_WithClassIdPropertiesColumnsAndSuggestedModel()
    {
        var (_, packet) = EmitUnknownSourcePacket();
        var content = packet.Content;

        Assert.Contains("Component class id", content);
        Assert.Contains("Vendor.UnknownJsonSource", content);
        Assert.Contains("Basis=", content);
        Assert.Contains("Suggested-Model:", content);
        Assert.Contains("sonnet", content);
    }

    [Fact]
    public void ComponentPort_Packet_OmitsTheSsisSemanticsAppendix()
    {
        var (_, packet) = EmitUnknownSourcePacket();

        Assert.DoesNotContain("## SSIS semantics you must preserve", packet.Content);
    }

    [Fact]
    public void ComponentPort_SeamAndCompanionTestOracle_ShareOnePacketFile()
    {
        var (result, packet) = EmitUnknownSourcePacket();

        var seam = Assert.Single(result.Gaps, g => g.Kind == GapKind.ComponentPort);
        var companion = Assert.Single(result.Gaps, g => g.Kind == GapKind.TestOracle && g.Location == seam.Location);
        Assert.Equal(seam.PacketPath, companion.PacketPath);
        Assert.Equal(packet.RelativePath, seam.PacketPath);
        Assert.Equal(1, result.Packets.Count(p => Path.GetFileName(p.RelativePath).StartsWith("COMPONENT-PORT_", StringComparison.Ordinal)));
    }

    [Fact]
    public void ComponentPort_Packet_IsWithinTheTokenBudget()
    {
        var (_, packet) = EmitUnknownSourcePacket();

        Console.WriteLine($"ComponentPort packet length: {packet.Content.Length} chars");
        Assert.True(packet.Content.Length <= 5200, $"ComponentPort packet is {packet.Content.Length} chars (budget 5200: 4500 + the quoted usings skeleton, which fixed a real CS0246 in the Haiku pilot).");
    }
}
