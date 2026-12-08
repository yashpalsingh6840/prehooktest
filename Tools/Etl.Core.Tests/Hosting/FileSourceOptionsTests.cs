using Etl.Core.Hosting;

namespace Etl.Core.Tests.Hosting;

public class FileSourceOptionsTests
{
    [Fact]
    public void Indexer_ResolvesTheNamedEntry()
    {
        var options = new FileSourceOptions
        {
            Files = new Dictionary<string, FileSourceEntry>
            {
                ["Department"] = new FileSourceEntry { SourceFolder = @"C:\Data\Department", SourceFileName = "Departments.csv" },
                ["Designation"] = new FileSourceEntry { SourceFolder = @"C:\Data\Designation", SourceFileName = "Designations.csv" },
            },
        };

        Assert.Equal(Path.Combine(@"C:\Data\Department", "Departments.csv"), options["Department"].ResolvedPath);
        Assert.Equal(Path.Combine(@"C:\Data\Designation", "Designations.csv"), options["Designation"].ResolvedPath);
    }

    [Fact]
    public void Indexer_SupportsASingleEntry_TheOldOneFileShape()
    {
        var options = new FileSourceOptions
        {
            Files = new Dictionary<string, FileSourceEntry>
            {
                ["Employees"] = new FileSourceEntry { SourceFolder = @"C:\Data", SourceFileName = "Employees.csv" },
            },
        };

        Assert.Equal(Path.Combine(@"C:\Data", "Employees.csv"), options["Employees"].ResolvedPath);
    }

    [Fact]
    public void Indexer_ThrowsWithConfiguredNames_WhenEntryIsMissing()
    {
        var options = new FileSourceOptions
        {
            Files = new Dictionary<string, FileSourceEntry>
            {
                ["Department"] = new FileSourceEntry { SourceFolder = @"C:\Data", SourceFileName = "Departments.csv" },
            },
        };

        var ex = Assert.Throws<KeyNotFoundException>(() => options["Designation"]);

        Assert.Contains("Designation", ex.Message);
        Assert.Contains("Department", ex.Message);
    }
}
