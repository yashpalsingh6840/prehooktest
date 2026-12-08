using Etl.Core.Hosting;
using Etl.Core.Storage;

namespace Etl.Core.Tests.Hosting;

public class FileSourceOptionsValidatorTests
{
    [Fact]
    public void Validate_RejectsWindowsPaths_OnNonWindows()
    {
        // Documented skip pattern: the validator is a no-op on Windows, where these paths are valid.
        if (OperatingSystem.IsWindows()) return;

        var options = new FileSourceOptions
        {
            Files = new Dictionary<string, FileSourceEntry>
            {
                ["Employees"] = new FileSourceEntry { SourceFolder = @"D:\Data", SourceFileName = "Employees.csv" },
            },
        };

        var result = new FileSourceOptionsValidator(LocalFileStore.Instance).Validate(null, options);

        Assert.True(result.Failed);
        var message = Assert.Single(result.Failures);
        Assert.Contains("FileSource:Files:Employees:SourceFolder is a Windows path ('D:\\Data')", message);
        Assert.Contains("FileSource__Files__Employees__SourceFolder=/data/", message);
    }

    [Fact]
    public void Validate_AcceptsPosixPaths_OnNonWindows()
    {
        if (OperatingSystem.IsWindows()) return;

        var options = new FileSourceOptions
        {
            Files = new Dictionary<string, FileSourceEntry>
            {
                ["Employees"] = new FileSourceEntry { SourceFolder = "/data", SourceFileName = "Employees.csv" },
            },
        };

        Assert.True(new FileSourceOptionsValidator(LocalFileStore.Instance).Validate(null, options).Succeeded);
    }
}
