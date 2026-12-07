using System.Runtime.CompilerServices;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>
/// P3.3 (Docs/Emitter-Improvement-Plan.md, Appendix F.5): under <c>--naming domain</c>, Conditional Split
/// routers and split-branch transforms take their domain names; ssis mode keeps the component-derived names.
/// </summary>
public class DomainNamingTests
{
    private static string ThisFilePath([CallerFilePath] string path = "") => path;

    private static PackageSpec LoadSyntheticFixture(string dtsxFileName)
    {
        var fixturesDir = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures"));
        return DtsxPackageReader.Read(Path.Combine(fixturesDir, dtsxFileName), noRedact: false);
    }

    [Fact]
    public void DomainNaming_TransformsAndRouters_ConditionalSplitRemerge_UsesAppendixFNames()
    {
        var package = LoadSyntheticFixture("SyntheticConditionalSplitRemerge.dtsx");

        var domain = PackageGenerator.Generate(package, namespacePrefix: null,
            naming: NamingComponentBuilder.Build(package));
        var domainFiles = domain.Files.Select(f => f.RelativePath).ToHashSet();

        // F.5: router AmountRouter; branch transforms <Output><Entity>Transform.
        Assert.Contains("Mapping/AmountRouter.cs", domainFiles);
        Assert.Contains("Mapping/HighSyntheticRemergeTargetTransform.cs", domainFiles);
        Assert.Contains("Mapping/LowSyntheticRemergeTargetTransform.cs", domainFiles);
        Assert.DoesNotContain("Mapping/CSPLIT_AmountRouter.cs", domainFiles);
        Assert.DoesNotContain("Mapping/CSPLIT_Amount_High.cs", domainFiles);
        Assert.DoesNotContain("Mapping/CSPLIT_Amount_Low.cs", domainFiles);
    }

    [Fact]
    public void DomainNaming_TransformsAndRouters_ConditionalSplitRemerge_SsisModeKeepsComponentNames()
    {
        var package = LoadSyntheticFixture("SyntheticConditionalSplitRemerge.dtsx");

        // Default (no naming service) is ssis mode: the component-derived names, unchanged.
        var ssis = PackageGenerator.Generate(package, namespacePrefix: null);
        var ssisFiles = ssis.Files.Select(f => f.RelativePath).ToHashSet();

        Assert.Contains("Mapping/CSPLIT_AmountRouter.cs", ssisFiles);
        Assert.Contains("Mapping/CSPLIT_Amount_High.cs", ssisFiles);
        Assert.Contains("Mapping/CSPLIT_Amount_Low.cs", ssisFiles);
        Assert.DoesNotContain("Mapping/AmountRouter.cs", ssisFiles);
    }

    [Fact]
    public void DomainNaming_TransformsAndRouters_LookupThenAggregate_HasNoSplitRouterOrBranchTransform()
    {
        // This fixture has a Multicast and an Aggregate but no Conditional Split. Appendix F gives no
        // router or split-branch rule for it, so the P3.3 sites stay on their ssis names in both modes.
        // The Lookup field and accumulator names (F.5) belong to P3.4 and Wave U, not this test.
        var package = LoadSyntheticFixture("SyntheticLookupThenAggregate.dtsx");

        var domain = PackageGenerator.Generate(package, namespacePrefix: null,
            naming: NamingComponentBuilder.Build(package));
        var domainFiles = domain.Files.Select(f => f.RelativePath).ToHashSet();

        Assert.DoesNotContain(domainFiles, f => f.StartsWith("Mapping/", StringComparison.Ordinal) && f.EndsWith("Router.cs", StringComparison.Ordinal));
        Assert.Contains("Mapping/SyntheticLookupThenAggregateTargetTransform.cs", domainFiles);

        var ssis = PackageGenerator.Generate(package, namespacePrefix: null);
        // Mapping/ paths only: the row-type files differ by design under domain naming (P3.2), but no
        // P3.3 router or transform site applies here, so the transform file names must match exactly.
        static IEnumerable<string> MappingPaths(IEnumerable<string> paths) =>
            paths.Where(p => p.StartsWith("Mapping/", StringComparison.Ordinal)).OrderBy(p => p, StringComparer.Ordinal);
        Assert.Equal(
            MappingPaths(ssis.Files.Select(f => f.RelativePath)),
            MappingPaths(domainFiles));
    }
}