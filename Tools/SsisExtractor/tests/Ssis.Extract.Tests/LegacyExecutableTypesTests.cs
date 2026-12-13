using Ssis.Extract.Dtsx;
using Xunit;

namespace Ssis.Extract.Tests;

public class LegacyExecutableTypesTests
{
    [Theory]
    // Both spellings observed on a real client package (CPC2N600), SQL Server 2012 format.
    [InlineData("SSIS.Pipeline.3", "Microsoft.Pipeline")]
    [InlineData("SSIS.Pipeline.2", "Microsoft.Pipeline")]
    [InlineData("Microsoft.SqlServer.Dts.Tasks.ExecuteSQLTask.ExecuteSQLTask, Microsoft.SqlServer.SQLTask, Version=11.0.0.0, Culture=neutral, PublicKeyToken=89845dcd8080cc91", "Microsoft.ExecuteSQLTask")]
    [InlineData("Microsoft.SqlServer.Dts.Tasks.ScriptTask.ScriptTask, Microsoft.SqlServer.ScriptTask, Version=11.0.0.0, Culture=neutral, PublicKeyToken=89845dcd8080cc91", "Microsoft.ScriptTask")]
    [InlineData("Microsoft.SqlServer.Dts.Tasks.FileSystemTask.FileSystemTask, Microsoft.SqlServer.FileSystemTask, Version=11.0.0.0, Culture=neutral, PublicKeyToken=89845dcd8080cc91", "Microsoft.FileSystemTask")]
    [InlineData("SSIS.ExecutePackageTask.3", "Microsoft.ExecutePackageTask")]
    // Already canonical, and anything not on the allowlist, comes back unchanged -- never guessed.
    [InlineData("Microsoft.Pipeline", "Microsoft.Pipeline")]
    [InlineData("Microsoft.ExecuteSQLTask", "Microsoft.ExecuteSQLTask")]
    [InlineData("STOCK:SEQUENCE", "STOCK:SEQUENCE")]
    [InlineData("Microsoft.SqlServer.Dts.Tasks.WebServiceTask.WebServiceTask, Microsoft.SqlServer.WebServiceTask, Version=11.0.0.0", "Microsoft.SqlServer.Dts.Tasks.WebServiceTask.WebServiceTask, Microsoft.SqlServer.WebServiceTask, Version=11.0.0.0")]
    [InlineData("SSIS.Package.2", "SSIS.Package.2")]
    public void Normalize_MapsLegacySpellings_AndLeavesEverythingElseAlone(string raw, string expected) =>
        Assert.Equal(expected, LegacyExecutableTypes.Normalize(raw));
}
