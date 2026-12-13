using Xunit;

namespace Ssis.Extract.Cli.Tests;

/// <summary>
/// Covers the per-package "Unverified component ports" line <c>generate-report.md</c> writes for
/// <c>GapKind.ComponentPort</c> gaps. The line is produced by <c>GenerateCommand.FormatUnverifiedPortLine</c>
/// (the report writer only appends it when that returns non-null), so testing that helper pins both
/// the "appears when a port exists" and the "absent otherwise" behaviour without driving the whole
/// generate pipeline.
/// </summary>
public sealed class UnverifiedPortReportLineTests
{
    [Fact]
    public void FormatUnverifiedPortLine_ReturnsNull_WhenThereAreNoComponentPorts()
    {
        Assert.Null(GenerateCommand.FormatUnverifiedPortLine(0));
    }

    [Fact]
    public void FormatUnverifiedPortLine_ReturnsNull_ForANegativeCount()
    {
        Assert.Null(GenerateCommand.FormatUnverifiedPortLine(-1));
    }

    [Fact]
    public void FormatUnverifiedPortLine_StatesTheCountAndTheUnverifiedBasis_WhenAPortExists()
    {
        var line = GenerateCommand.FormatUnverifiedPortLine(2);

        Assert.NotNull(line);
        Assert.Equal(
            "Unverified component ports: 2 (AI-authored behaviour with no source to check against; apply-fills records Basis)",
            line);
    }
}
