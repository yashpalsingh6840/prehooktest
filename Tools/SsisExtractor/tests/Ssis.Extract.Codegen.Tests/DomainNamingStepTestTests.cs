namespace Ssis.Extract.Codegen.Tests;

/// <summary>
/// P3.9: under <c>--naming domain</c> a step method is no longer its SSIS name, so the step-level starter test
/// must call the emitted method and the README must still join that test to the step.
/// </summary>
public class DomainNamingStepTestTests
{
    [Fact]
    public void Domain_StepTestCallsTheRenamedMethod_AndReadmeJoinsIt()
    {
        var package = TestFixtures.LoadPackage("LoadEmployees.dtsx");
        var result = PackageGenerator.Generate(package, namespacePrefix: null, naming: NamingComponentBuilder.Build(package));

        var stepTest = result.SiblingFiles.Single(f => f.RelativePath.EndsWith("SQL_TruncateTargetStepTests.cs", StringComparison.Ordinal));
        Assert.Contains("package.TruncateTarget(", stepTest.Content);
        Assert.DoesNotContain("package.SQL_TruncateTarget(", stepTest.Content);

        var readme = result.Files.Single(f => f.RelativePath == "README.md").Content;
        Assert.Contains("SQL_TruncateTargetStepTests.cs", readme);
        Assert.DoesNotContain("| _none_ |", readme.Split('\n').First(l => l.Contains("| SQL_TruncateTarget |")));
    }
}
