using Etl.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Etl.Core.Hosting;

namespace Etl.Core.Tests.Hosting;

/// <summary>Storage:UseS3 is a runtime switch: the local store must stay in place unless it is true.</summary>
public sealed class StorageRegistrationTests
{
    private static ServiceProvider Build(Dictionary<string, string?> config)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(config).Build();
        var services = new ServiceCollection();
        // Mirrors EtlHost.Create's own default registration, which runs before a package's Program.cs calls AddS3FileStore.
        services.TryAddSingleton<IFileStore>(LocalFileStore.Instance);
        services.AddS3FileStore(configuration);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void UseS3Unset_KeepsTheLocalFileStore_EvenWhenABucketIsConfigured()
    {
        using var provider = Build(new Dictionary<string, string?> { ["Storage:Bucket"] = "b", ["Storage:Region"] = "us-east-1" });
        Assert.IsType<LocalFileStore>(provider.GetRequiredService<IFileStore>());
    }

    [Fact]
    public void UseS3False_KeepsTheLocalFileStore_AndIgnoresAMissingBucket()
    {
        using var provider = Build(new Dictionary<string, string?> { ["Storage:UseS3"] = "false" });
        Assert.IsType<LocalFileStore>(provider.GetRequiredService<IFileStore>());
    }

    [Fact]
    public void UseS3True_ReplacesTheLocalFileStoreWithS3()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["Storage:UseS3"] = "true", ["Storage:Bucket"] = "b", ["Storage:Region"] = "us-east-1",
        });
        Assert.IsType<S3FileStore>(provider.GetRequiredService<IFileStore>());
    }

    [Fact]
    public void UseS3True_WithNoBucket_FailsAtStartupWithAnActionableMessage()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Build(new Dictionary<string, string?> { ["Storage:UseS3"] = "true" }));
        Assert.Contains("Storage:Bucket", ex.Message);
    }

    [Fact]
    public void UseS3True_AcceptsServiceUrlPathStyleAndPrefix_WithoutTouchingTheNetwork()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["Storage:UseS3"] = "true", ["Storage:Bucket"] = "b", ["Storage:Region"] = "us-east-1",
            ["Storage:ServiceUrl"] = "http://localhost:9000", ["Storage:ForcePathStyle"] = "true", ["Storage:Prefix"] = "etl/dev",
        });
        Assert.IsType<S3FileStore>(provider.GetRequiredService<IFileStore>());
    }
}