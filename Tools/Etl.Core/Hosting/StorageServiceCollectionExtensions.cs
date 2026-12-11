using Etl.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Etl.Core.Hosting;

public static class StorageServiceCollectionExtensions
{
    /// <summary>
    /// Switches this package's file store to S3 when <c>Storage:UseS3</c> is true, per the "Storage"
    /// configuration section. When it is false (the default) this is a NO-OP and the local store that
    /// <see cref="EtlHost.Create"/> already registered stays in place -- so a package generated for S3
    /// is safe to run in any environment without this flag being set. Fails fast at startup if S3 is
    /// switched on but no bucket is configured, rather than at the first file access.
    /// </summary>
    public static IServiceCollection AddS3FileStore(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection("Storage").Get<StorageOptions>() ?? new StorageOptions();
        if (!options.UseS3) return services;

        if (string.IsNullOrWhiteSpace(options.Bucket))
            throw new InvalidOperationException(
                "This package was generated for S3 storage but Storage:Bucket is not configured. " +
                "Set it in appsettings.json, an environment variable (Storage__Bucket) or on the command line.");

        // Built here, not lazily, so a missing region surfaces at startup with an actionable message
        // instead of as an AWS SDK exception on the first file access.
        S3FileStore store;
        try
        {
            store = S3FileStore.Create(options.Bucket, options.Region, options.ServiceUrl, options.ForcePathStyle, options.Prefix);
        }
        catch (Amazon.Runtime.AmazonClientException ex)
        {
            throw new InvalidOperationException(
                "Could not create the S3 client: " + ex.Message + " Set Storage:Region in appsettings.json " +
                "(or the AWS_REGION environment variable / an AWS profile region).", ex);
        }

        services.RemoveAll<IFileStore>();
        services.AddSingleton<IFileStore>(store);
        return services;
    }
}
