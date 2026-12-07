using Ssis.Extract.Codegen;
using Xunit;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>X7: Dockerfile, deploy/cronjob.yaml and the README OCP4/Linux section, built from the
/// package's own appsettings.json.</summary>
public class DeploymentEmitterTests
{
    private const string AppSettings = """
        {
          "FileSource": { "Files": { "Employees": { "SourceFolder": "C:/in", "SourceFileName": "e.csv" }, "Depts": { "SourceFolder": "C:/in", "SourceFileName": "d.csv" } } },
          "TargetDatabase": { "AuthMode": "SqlServer", "UserId": "ssis_loader" },
          "SecondaryConnections": { "CM_Second": { "AuthMode": "SqlServer" }, "CM_Audit": { "AuthMode": "SqlServer" } },
          "Package": { "TimeZoneId": "" }
        }
        """;

    private static DeploymentFacts Facts(string framework = "net10.0") =>
        DeploymentFacts.FromAppSettings("Package_Advanced", framework, AppSettings);

    [Fact]
    public void DockerIgnore_ExcludesWindowsBuildOutput()
    {
        var ignore = DeploymentEmitter.Emit(Facts()).Single(f => f.RelativePath == "Dockerfile.dockerignore").Content;
        Assert.Contains("**/bin/", ignore);
        Assert.Contains("**/obj/", ignore);
        Assert.Contains("**/TestResults/", ignore);
    }

    [Theory]
    [InlineData("net10.0", "10.0")]
    [InlineData("net8.0", "8.0")]
    public void Dockerfile_UsesTheRuntimeMatchingTheFramework(string framework, string version)
    {
        var files = DeploymentEmitter.Emit(Facts(framework));
        var dockerfile = files.Single(f => f.RelativePath == "Dockerfile").Content;

        Assert.Contains($"FROM mcr.microsoft.com/dotnet/runtime:{version}", dockerfile);
        Assert.Contains($"FROM mcr.microsoft.com/dotnet/sdk:{version} AS build", dockerfile);
        Assert.Contains("RUN dotnet publish Package_Advanced/Package_Advanced.csproj", dockerfile);
        Assert.Contains("ENTRYPOINT [\"dotnet\", \"Package_Advanced.dll\"]", dockerfile);
        Assert.DoesNotContain("alpine", dockerfile, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CronJob_HasOneSecretEnvEntryPerSecondaryConnection()
    {
        var cron = DeploymentEmitter.Emit(Facts()).Single(f => f.RelativePath == "deploy/cronjob.yaml").Content;

        Assert.Contains("name: SecondaryConnections__CM_Audit__Password", cron);
        Assert.Contains("name: SecondaryConnections__CM_Second__Password", cron);
        Assert.Equal(2, cron.Split("SecondaryConnections__").Length - 1);
        Assert.Contains("name: package-advanced", cron);
        Assert.Contains("terminationGracePeriodSeconds: 300", cron);
    }

    [Fact]
    public void CronJob_CommentsEachFileSourceFolderForLinux()
    {
        var cron = DeploymentEmitter.Emit(Facts()).Single(f => f.RelativePath == "deploy/cronjob.yaml").Content;

        Assert.Contains("# set FileSource__Files__Depts__SourceFolder=/data/Depts", cron);
        Assert.Contains("# set FileSource__Files__Employees__SourceFolder=/data/Employees", cron);
    }

    [Fact]
    public void CronJob_CommentsTheNotificationAndUserIdOverrides()
    {
        var cron = DeploymentEmitter.Emit(Facts()).Single(f => f.RelativePath == "deploy/cronjob.yaml").Content;

        Assert.Contains("# Notification__Enabled=false is for local runs only", cron);
        Assert.Contains("# set TargetDatabase__UserId to the cluster login (appsettings has the development login 'ssis_loader')", cron);
    }

    [Fact]
    public void ReadmeSection_NamesTheDockerignoreAndTheLinuxEnvOverrides()
    {
        var text = string.Join('\n', DeploymentEmitter.RenderReadmeSection(Facts()));

        Assert.Contains("Dockerfile.dockerignore", text);
        Assert.Contains("`bin/`, `obj/` and `TestResults/`", text);
        Assert.Contains("FileSource__Files__Employees__SourceFolder=/data/Employees", text);
        Assert.Contains("TargetDatabase__UserId", text);
        Assert.Contains("Notification__Enabled=false", text);
        Assert.Contains("MSYS_NO_PATHCONV=1", text);
        Assert.Contains("docker run --rm", text);
    }

    [Fact]
    public void Facts_ReadTimeZoneAndAuthFromAppSettings()
    {
        var facts = Facts();
        Assert.True(facts.UsesGetDate);
        Assert.Equal("SqlServer", facts.TargetAuthMode);
        Assert.Equal(new[] { "Depts", "Employees" }, facts.FileSourceKeys);
    }

    [Fact]
    public void ReadmeSection_CoversTheRequiredOperatorFacts()
    {
        var text = string.Join('\n', DeploymentEmitter.RenderReadmeSection(Facts()));

        Assert.StartsWith("## Running on OCP4/Linux", text);
        Assert.Contains("/data/Employees", text);
        Assert.Contains("Package:TimeZoneId", text);
        Assert.Contains("300 s", text);
        Assert.Contains("Do not use Alpine", text);
    }

    [Fact]
    public void ReadmeSection_IsAppendedToTheGeneratedReadme_OnlyWhenDeploymentFactsArePresent()
    {
        var request = new ReadmeRequest(
            PackageName: "Package_Advanced",
            Steps: [],
            MethodInventory: [],
            Flows: [],
            TestFiles: [],
            TestCoverageNotes: [],
            Gaps: []);
        var without = PackageReadmeEmitter.Emit(request).Content;
        var with = PackageReadmeEmitter.Emit(request with { Deployment = Facts() }).Content;

        Assert.DoesNotContain("## Running on OCP4/Linux", without);
        Assert.Contains("## Running on OCP4/Linux", with);
    }
}
