using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>
/// P3.5 (Docs/Emitter-Improvement-Plan.md, Appendix F.2 "Config file key = stripped source name"): under
/// <c>--naming domain</c> a file-backed source's appsettings.json FileSource key takes its stripped domain
/// name. That one value must reach every surface that reads it -- appsettings.json, appsettings.Development.json,
/// the generated PackageHarness, and the package class's own <c>File(key)</c> call -- or the generated project
/// silently reads from a key nothing defines.
/// </summary>
public class DomainNamingConfigKeysTests
{
    private static string ThisFilePath([CallerFilePath] string path = "") => path;

    private static PackageSpec LoadSyntheticFixture(string dtsxFileName)
    {
        var fixturesDir = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures"));
        return DtsxPackageReader.Read(Path.Combine(fixturesDir, dtsxFileName), noRedact: false);
    }

    private static JsonNode Json(PackageGenerateResult result, string path) =>
        JsonNode.Parse(Assert.Single(result.Files, f => f.RelativePath == path).Content)!;

    private static IReadOnlyCollection<string> FileKeys(JsonNode root) =>
        root["FileSource"]?["Files"] is JsonObject files ? files.Select(kv => kv.Key).ToList() : [];

    private static string Harness(PackageGenerateResult result) =>
        Assert.Single(result.SiblingFiles, f => f.RelativePath.EndsWith("TestDoubles/PackageHarness.cs")).Content;

    // SQL-only fixtures: their Appendix F rules name SQL row types and methods, not file keys, so the honest
    // expectation is that no file-source key exists on any surface, in either naming mode.
    [Theory]
    [InlineData("SyntheticConditionalSplitRemerge.dtsx")]
    [InlineData("SyntheticLookupThenAggregate.dtsx")]
    public void DomainNaming_ConfigKeys_SqlOnlyFixture_HasNoFileKeyOnAnySurface(string fixture)
    {
        var package = LoadSyntheticFixture(fixture);

        foreach (var result in new[]
        {
            PackageGenerator.Generate(package, namespacePrefix: null, naming: NamingComponentBuilder.Build(package)),
            PackageGenerator.Generate(package, namespacePrefix: null),
        })
        {
            Assert.Empty(FileKeys(Json(result, "appsettings.json")));
            Assert.Empty(FileKeys(Json(result, "appsettings.Development.json")));
            Assert.DoesNotContain("SourceFileName = \"", Harness(result));
            Assert.DoesNotContain(result.Files, f => f.Content.Contains("File(\""));
        }
    }

    [Fact]
    public void DomainNaming_ConfigKeys_ExcelSource_UsesTheStrippedNameOnEverySurface()
    {
        // SyntheticExcelSource's source is an SSIS-default "Excel Source" on sheet DripEligibility$. Appendix F.2:
        // a default name takes its source noun, and F.1 strips the "$" as a separator, so the key is DripEligibility.
        var package = LoadSyntheticFixture("SyntheticExcelSource.dtsx");

        var domain = PackageGenerator.Generate(package, namespacePrefix: null, naming: NamingComponentBuilder.Build(package));

        Assert.Equal(["DripEligibility"], FileKeys(Json(domain, "appsettings.json")));
        Assert.Equal(["DripEligibility"], FileKeys(Json(domain, "appsettings.Development.json")));
        Assert.Contains("SourceFileName = \"", Harness(domain));
        Assert.Contains("[\"DripEligibility\"]", Harness(domain));
        Assert.Contains(domain.Files, f => f.Content.Contains("File(\"DripEligibility\")"));
        Assert.DoesNotContain(domain.Files, f => f.Content.Contains("File(\"Excel Source\")"));
    }

    [Fact]
    public void DomainNaming_ConfigKeys_ExcelSource_SsisModeKeepsTheComponentName()
    {
        var package = LoadSyntheticFixture("SyntheticExcelSource.dtsx");

        var ssis = PackageGenerator.Generate(package, namespacePrefix: null);

        Assert.Equal(["Excel Source"], FileKeys(Json(ssis, "appsettings.json")));
        Assert.Equal(["Excel Source"], FileKeys(Json(ssis, "appsettings.Development.json")));
        Assert.Contains("[\"Excel Source\"]", Harness(ssis));
        Assert.Contains(ssis.Files, f => f.Content.Contains("File(\"Excel Source\")"));
    }
}
