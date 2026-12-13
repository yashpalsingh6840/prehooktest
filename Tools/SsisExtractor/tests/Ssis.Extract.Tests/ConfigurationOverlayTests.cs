using System.Runtime.CompilerServices;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;

namespace Ssis.Extract.Tests;

public class ConfigurationOverlayTests
{
    private static string ThisFilePath([CallerFilePath] string path = "") => path;
    private static readonly string FixturesDir = Path.Combine(Path.GetDirectoryName(ThisFilePath())!, "Fixtures");

    [Fact]
    public void Apply_OverridesAConnectionStringAndAVariable_FromADtsConfigInAnExtraDirectory()
    {
        var package = DtsxPackageReader.Read(Path.Combine(FixturesDir, "SyntheticPostFlowSql.dtsx"), noRedact: false);
        var cm = package.ConnectionManagers.First(c => c.CreationName == "OLEDB");
        package.Configurations.Add(new PackageConfigurationSpec { ObjectName = "Cfg", ConfigurationType = "1", ConfigurationString = "Cfg.dtsConfig" });

        var dir = Directory.CreateTempSubdirectory().FullName;
        File.WriteAllText(Path.Combine(dir, "Cfg.dtsConfig"), $$"""
            <?xml version="1.0"?>
            <DTSConfiguration>
              <Configuration ConfiguredType="Property" Path="\Package.Connections[{{cm.ObjectName}}].Properties[ConnectionString]" ValueType="String">
                <ConfiguredValue>Data Source=prod-sql;Initial Catalog=ProdDb;User ID=etl;Password=secret;Provider=SQLNCLI11.1;</ConfiguredValue>
              </Configuration>
              <Configuration ConfiguredType="Property" Path="\Package.Variables[User::Nope].Properties[Value]" ValueType="String">
                <ConfiguredValue>x</ConfiguredValue>
              </Configuration>
            </DTSConfiguration>
            """);

        var outcomes = ConfigurationOverlay.Apply(package, [dir]);

        var o = Assert.Single(outcomes);
        Assert.Equal(1, o.AppliedCount);
        Assert.Single(o.Notes);
        Assert.Contains("Cfg", package.AppliedConfigurations);
        var after = package.ConnectionManagers.First(c => c.ObjectName == cm.ObjectName);
        Assert.Equal("prod-sql", after.Parsed!.Server);
        Assert.Equal("ProdDb", after.Parsed.Database);
        Assert.Equal("SqlLogin", after.Parsed.AuthMode);
        Assert.DoesNotContain("secret", after.ConnectionString);
    }

    [Fact]
    public void Apply_DoesNothing_WhenTheConfigFileIsNotFound()
    {
        var package = DtsxPackageReader.Read(Path.Combine(FixturesDir, "SyntheticPostFlowSql.dtsx"), noRedact: false);
        package.Configurations.Add(new PackageConfigurationSpec { ObjectName = "Cfg", ConfigurationType = "1", ConfigurationString = "Missing.dtsConfig" });
        Assert.Empty(ConfigurationOverlay.Apply(package, []));
        Assert.Empty(package.AppliedConfigurations);
    }
}
