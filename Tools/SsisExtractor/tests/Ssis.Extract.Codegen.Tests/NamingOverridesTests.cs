using System.Runtime.CompilerServices;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;
using Ssis.Extract.Model.Pipeline;
using static Ssis.Extract.Codegen.NamingOverrides;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>
/// P3.7 (Docs/Emitter-Improvement-Plan.md): the naming.json entry rules. Each test reads the real
/// <c>SyntheticConditionalSplitRemerge.dtsx</c> fixture, whose components are CSPLIT_Amount,
/// DER_LoadedAtUtc and DER_TagHigh (pipeline) and DFT_ConditionalSplitRemergeDemo (task).
/// </summary>
public sealed class NamingOverridesTests
{
    private static string ThisFilePath([CallerFilePath] string path = "") => path;

    private static PackageSpec LoadFixture()
    {
        var fixturesDir = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures"));
        return DtsxPackageReader.Read(Path.Combine(fixturesDir, "SyntheticConditionalSplitRemerge.dtsx"), noRedact: false);
    }

    private static PipelineComponentSpec Component(PackageSpec package, string name) =>
        PackageTree.AllExecutables(package).Single(e => e.DataFlowTask is not null)
            .DataFlowTask!.Pipeline.Components.Single(c => c.Name == name);

    private static string HashOf(PackageSpec package, string name) => EvidenceHash(Component(package, name));

    private static NamingOverrideEntry Entry(string component, string identifier, string? confirmedBy, string? evidence) =>
        new(component, identifier, null, "copilot", confirmedBy, evidence);

    [Fact]
    public void Applied_WhenConfirmedValidAndFresh()
    {
        var package = LoadFixture();
        var set = Evaluate(package, [Entry("CSPLIT_Amount", "AmountSplit", "reviewer", HashOf(package, "CSPLIT_Amount"))]);

        var result = Assert.Single(set.Results);
        Assert.Equal(NamingOverrideStatus.Applied, result.Status);
        Assert.Equal("AmountSplit", set.Applied["CSPLIT_Amount"]);
    }

    [Fact]
    public void Unconfirmed_WhenConfirmedByIsEmpty_AndNothingApplies()
    {
        var package = LoadFixture();
        var set = Evaluate(package, [Entry("CSPLIT_Amount", "AmountSplit", "", HashOf(package, "CSPLIT_Amount"))]);

        Assert.Equal(NamingOverrideStatus.Unconfirmed, Assert.Single(set.Results).Status);
        Assert.Empty(set.Applied);
    }

    [Fact]
    public void Invalid_WhenIdentifierIsNotAValidIdentifier()
    {
        var package = LoadFixture();
        var set = Evaluate(package, [Entry("CSPLIT_Amount", "Amount Split", "reviewer", HashOf(package, "CSPLIT_Amount"))]);

        var result = Assert.Single(set.Results);
        Assert.Equal(NamingOverrideStatus.Invalid, result.Status);
        Assert.Contains("not a valid identifier", result.Reason);
        Assert.Empty(set.Applied);
    }

    [Fact]
    public void Invalid_WhenIdentifierIsACSharpKeyword()
    {
        var package = LoadFixture();
        var set = Evaluate(package, [Entry("CSPLIT_Amount", "class", "reviewer", HashOf(package, "CSPLIT_Amount"))]);

        var result = Assert.Single(set.Results);
        Assert.Equal(NamingOverrideStatus.Invalid, result.Status);
        Assert.Contains("C# keyword", result.Reason);
        Assert.Empty(set.Applied);
    }

    [Fact]
    public void Invalid_WhenTheNameMatchesNoComponent()
    {
        var package = LoadFixture();
        var set = Evaluate(package, [Entry("NoSuchComponent", "Anything", "reviewer", "abc")]);

        var result = Assert.Single(set.Results);
        Assert.Equal(NamingOverrideStatus.Invalid, result.Status);
        Assert.Contains("no component named", result.Reason);
    }

    [Fact]
    public void Collision_WhenTwoComponentsAskForTheSameIdentifier_FirstWins()
    {
        var package = LoadFixture();
        var set = Evaluate(package,
        [
            Entry("CSPLIT_Amount", "Shared", "reviewer", HashOf(package, "CSPLIT_Amount")),
            Entry("DER_LoadedAtUtc", "Shared", "reviewer", HashOf(package, "DER_LoadedAtUtc")),
        ]);

        Assert.Equal(NamingOverrideStatus.Applied, set.Results[0].Status);
        Assert.Equal(NamingOverrideStatus.Collision, set.Results[1].Status);
        Assert.Equal("Shared", set.Applied["CSPLIT_Amount"]);
        Assert.False(set.Applied.ContainsKey("DER_LoadedAtUtc"));
    }

    [Fact]
    public void Stale_WhenTheEvidenceHashNoLongerMatchesTheComponent()
    {
        var package = LoadFixture();
        var set = Evaluate(package, [Entry("CSPLIT_Amount", "AmountSplit", "reviewer", "0000deadbeef")]);

        var result = Assert.Single(set.Results);
        Assert.Equal(NamingOverrideStatus.Stale, result.Status);
        Assert.Contains("no longer matches", result.Reason);
        Assert.Empty(set.Applied);
    }

    [Fact]
    public void Stale_DoesNotReserveTheIdentifier_SoALaterFreshEntryStillApplies()
    {
        var package = LoadFixture();
        var set = Evaluate(package,
        [
            Entry("CSPLIT_Amount", "Shared", "reviewer", "0000deadbeef"),
            Entry("DER_LoadedAtUtc", "Shared", "reviewer", HashOf(package, "DER_LoadedAtUtc")),
        ]);

        Assert.Equal(NamingOverrideStatus.Stale, set.Results[0].Status);
        Assert.Equal(NamingOverrideStatus.Applied, set.Results[1].Status);
        Assert.Equal("Shared", set.Applied["DER_LoadedAtUtc"]);
    }

    [Fact]
    public void NamingService_ConsultsAnAppliedOverrideBeforeTheDerivedName()
    {
        var package = LoadFixture();
        var set = Evaluate(package, [Entry("CSPLIT_Amount", "AmountSplit", "reviewer", HashOf(package, "CSPLIT_Amount"))]);

        var naming = NamingComponentBuilder.Build(package, set.Applied);

        Assert.Equal("AmountSplit", naming.OverrideFor("CSPLIT_Amount"));
        Assert.Null(naming.OverrideFor("DER_LoadedAtUtc"));
        // Without an override the same component keeps its derived stripped name.
        Assert.Null(NamingComponentBuilder.Build(package).OverrideFor("CSPLIT_Amount"));
    }

    [Fact]
    public void ReadEntries_ReportsAnUnreadableFileAsInvalid_InsteadOfFailingSilently()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ssisx-naming-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "Pkg.naming.json");
            File.WriteAllText(path, "{ not json");
            var errors = new List<NamingOverrideResult>();

            var entries = ReadEntries(path, errors);

            Assert.Empty(entries);
            Assert.Equal(NamingOverrideStatus.Invalid, Assert.Single(errors).Status);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
