using Etl.Core.Hosting;

namespace Etl.Core.Tests.Hosting;

// Mutates a process-wide environment variable, so it must not run in parallel with other
// environment-variable tests.
[Collection("EnvVar")]
public class EtlHostTests
{
    private const string InvariantVar = "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT";

    [Fact]
    public void Create_Throws_WhenGlobalizationInvariantEnvVarIs1()
    {
        var previous = Environment.GetEnvironmentVariable(InvariantVar);
        try
        {
            Environment.SetEnvironmentVariable(InvariantVar, "1");
            var ex = Assert.Throws<InvalidOperationException>(() => EtlHost.Create([], "TestPackage"));
            Assert.Contains("Globalization-invariant mode is on", ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(InvariantVar, previous);
        }
    }

    [Fact]
    public void Create_Throws_WhenGlobalizationInvariantEnvVarIsTrue()
    {
        var previous = Environment.GetEnvironmentVariable(InvariantVar);
        try
        {
            Environment.SetEnvironmentVariable(InvariantVar, "true");
            Assert.Throws<InvalidOperationException>(() => EtlHost.Create([], "TestPackage"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(InvariantVar, previous);
        }
    }
}
