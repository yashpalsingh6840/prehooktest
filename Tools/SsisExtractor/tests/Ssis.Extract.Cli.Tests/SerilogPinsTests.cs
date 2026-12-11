using System.Runtime.CompilerServices;

namespace Ssis.Extract.Cli.Tests;

/// <summary>Chunk D: the Serilog central pins written into generated Directory.Packages.props must match the copy
/// shipped in Tools/Etl.Core byte-for-byte, and must be absent when no package in the run uses serilog.</summary>
public class SerilogPinsTests
{
    private static string[] SerilogLines(string[] props) =>
        props.Where(l => l.Contains("PackageVersion Include=\"Serilog.", StringComparison.Ordinal))
            .Select(l => l.Trim())
            .ToArray();

    [Fact]
    public void BuildDirectoryPackagesProps_WithSerilog_PinsAllFourPackagesForBothFrameworks()
    {
        foreach (var framework in new[] { "net8.0", "net10.0" })
        {
            var lines = SerilogLines(GenerateCommand.BuildDirectoryPackagesProps(framework, serilog: true));
            Assert.Equal(4, lines.Length);
            Assert.Contains(lines, l => l.Contains("Serilog.Extensions.Hosting\" Version=\"10.0.0\""));
            Assert.Contains(lines, l => l.Contains("Serilog.Settings.Configuration\" Version=\"10.0.1\""));
            Assert.Contains(lines, l => l.Contains("Serilog.Sinks.Console\" Version=\"6.1.2\""));
            Assert.Contains(lines, l => l.Contains("Serilog.Sinks.File\" Version=\"7.0.0\""));
        }
    }

    [Theory]
    [InlineData("net8.0")]
    [InlineData("net10.0")]
    public void BuildDirectoryPackagesProps_WithoutSerilog_HasNoSerilogPins(string framework)
    {
        Assert.Empty(SerilogLines(GenerateCommand.BuildDirectoryPackagesProps(framework)));
    }

    [Fact]
    public void EtlCoreCopy_CarriesTheSameSerilogPins_AsTheGeneratedProps()
    {
        var etlCoreProps = Path.GetFullPath(Path.Combine(GetThisDirectory(), "..", "..", "..", "Etl.Core", "Directory.Packages.props"));
        var shipped = SerilogLines(File.ReadAllLines(etlCoreProps));

        Assert.Equal(SerilogLines(GenerateCommand.BuildDirectoryPackagesProps("net10.0", serilog: true)), shipped);
    }

    private static string GetThisDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}