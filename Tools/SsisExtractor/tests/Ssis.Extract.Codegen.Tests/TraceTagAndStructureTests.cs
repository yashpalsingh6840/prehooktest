using Ssis.Extract.Codegen;
using Xunit;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>
/// P3.6 (Docs/Emitter-Improvement-Plan.md): the trace tag and the XML summary on the generated package
/// class, the LoadClock millisecond truncation, and the one-argument-per-line DataFlowStep construction.
/// Asserted on the real LoadEmployees package, whose text is pinned byte-for-byte by the golden test.
/// </summary>
public class TraceTagAndStructureTests
{
    private static string PackageClass(PackageGenerateResult result) =>
        result.Files.Single(f => f.RelativePath == "LoadEmployees.cs").Content;

    [Fact]
    public void SsisMode_EmitsTheSummaryOnATaskMethod_ButNoTraceTagOrUsing()
    {
        var package = TestFixtures.LoadPackage("LoadEmployees.dtsx");

        var text = PackageClass(PackageGenerator.Generate(package, namespacePrefix: null));

        Assert.Contains("/// <summary>SSIS ExecuteSQLTask `SQL_TruncateTarget`. Makes the package re-runnable.</summary>", text);
        Assert.DoesNotContain("[SsisComponent(", text);
        Assert.DoesNotContain("using Etl.Core.Ssis;", text);
    }

    [Fact]
    public void DomainMode_EmitsTheTraceTagOnTaskSourceAndSinkMethods_AndTheUsing()
    {
        var package = TestFixtures.LoadPackage("LoadEmployees.dtsx");

        var text = PackageClass(PackageGenerator.Generate(package, namespacePrefix: null,
            naming: NamingComponentBuilder.Build(package)));

        Assert.Contains("using Etl.Core.Ssis;", text);
        Assert.Contains("[SsisComponent(\"SQL_TruncateTarget\", \"ExecuteSQLTask\")]", text);
        Assert.Contains("[SsisComponent(\"DFT_LoadEmployees\", \"Pipeline\")]", text);
        Assert.Contains("[SsisComponent(\"FF_SRC_Employees\", \"FlatFileSource\")]", text);
        Assert.Contains("[SsisComponent(\"OLEDST_Employee\")]", text);
    }

    [Fact]
    public void Summary_ForADataFlowTask_NamesEachComponentSentence_AsciiAndXmlEscaped()
    {
        var package = TestFixtures.LoadPackage("LoadEmployees.dtsx");

        var text = PackageClass(PackageGenerator.Generate(package, namespacePrefix: null));

        // The summary may be word-wrapped across several /// lines (P3.8b): rejoin them, in order.
        var textLines = text.Split('\n');
        var first = Array.FindIndex(textLines, line => line.Contains("DER_MergeColumns: FullName &lt;-"));
        var last = Array.FindIndex(textLines, first, line => line.Contains("</summary>"));
        var summary = string.Join(" ", textLines[first..(last + 1)].Select(line => line.Trim().TrimStart('/').Trim()));
        Assert.Contains("FF_SRC_Employees: Reads flat file via `CM_EmployeesCsv`.", summary);
        Assert.Contains("OLEDST_Employee: Writes `[dbo].[Employee]` via `CM_TargetDb` (fast load).", summary);
        Assert.DoesNotContain("\u2026", text);
    }

    [Fact]
    public void LoadClock_ReplacesTheTwoLineMillisecondTruncation()
    {
        var package = TestFixtures.LoadPackage("LoadEmployees.dtsx");

        var text = PackageClass(PackageGenerator.Generate(package, namespacePrefix: null));

        Assert.Contains("var startedAtUtc = LoadClock.UtcNowToMillisecond(sp.GetRequiredService<TimeProvider>());", text);
        Assert.DoesNotContain("startedAtUtc = new DateTime(", text);
    }

    [Fact]
    public void DataFlowStep_IsWrappedOneArgumentPerLine_WhenItWouldExceedTheLimit()
    {
        var package = TestFixtures.LoadPackage("LoadEmployees.dtsx");

        var text = PackageClass(PackageGenerator.Generate(package, namespacePrefix: null));

        Assert.Contains("        var step = new DataFlowStep<EmployeeCsvRow, Employee>(\n            \"DFT_LoadEmployees\",\n            source,\n", text);
        Assert.DoesNotContain("var step = new DataFlowStep<EmployeeCsvRow, Employee>(\"DFT_LoadEmployees\"", text);
    }
}