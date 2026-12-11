using Etl.Core.Hosting;
using Etl.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Etl.Core.Tests.Storage;

public sealed class AddS3FileStoreTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => KeyValuePair.Create<string, string?>(v.Key, v.Value))).Build();

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void FailsFastAtStartup_WhenS3IsOnButNoBucketIsConfigured(string bucket)
    {
        var services = new ServiceCollection();
        var ex = Assert.Throws<InvalidOperationException>(() => services.AddS3FileStore(Config(("Storage:UseS3", "true"), ("Storage:Bucket", bucket))));
        Assert.Contains("Storage:Bucket", ex.Message);
    }

    [Fact]
    public void IsANoOp_WhenTheStorageSectionIsMissingEntirely()
    {
        var services = new ServiceCollection();
        services.AddS3FileStore(Config());
        Assert.Empty(services);
    }

    [Fact]
    public void ReplacesTheDefaultLocalStore_WithAnS3One()
    {
        var services = new ServiceCollection();
        services.TryAddSingleton<IFileStore>(LocalFileStore.Instance); // what EtlHost.Create registers by default

        services.AddS3FileStore(Config(("Storage:UseS3", "true"), ("Storage:Bucket", "my-bucket"), ("Storage:Region", "us-east-1")));

        using var provider = services.BuildServiceProvider();
        Assert.IsType<S3FileStore>(provider.GetRequiredService<IFileStore>());
        Assert.Single(services, d => d.ServiceType == typeof(IFileStore));
    }

    [Fact]
    public void AcceptsABucketWithNoConfiguredRegion_WhenTheEnvironmentSuppliesOne()
    {
        var previous = Environment.GetEnvironmentVariable("AWS_REGION");
        Environment.SetEnvironmentVariable("AWS_REGION", "us-east-1");
        try
        {
            var services = new ServiceCollection();
            services.AddS3FileStore(Config(("Storage:UseS3", "true"), ("Storage:Bucket", "my-bucket")));
            using var provider = services.BuildServiceProvider();
            Assert.IsType<S3FileStore>(provider.GetRequiredService<IFileStore>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("AWS_REGION", previous);
        }
    }
}
