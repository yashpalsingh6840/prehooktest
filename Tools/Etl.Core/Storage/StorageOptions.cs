namespace Etl.Core.Storage;

/// <summary>
/// The "Storage" configuration section. Credentials are never configured here -- the AWS SDK's default
/// chain (environment variables, shared profile, IAM role) supplies them, same rule as the database password.
/// </summary>
/// <remarks>
/// <see cref="UseS3"/> is a RUNTIME switch and is off by default, so a generated package that was built
/// for S3 still reads and writes the local filesystem until an environment explicitly turns it on
/// (<c>Storage__UseS3=true</c>, or <c>Storage:UseS3</c> in appsettings). Lower environments therefore
/// never upload to a bucket by accident; upper environments enable it without regenerating anything.
/// </remarks>
public sealed class StorageOptions
{
    /// <summary>When false (the default) the package keeps the local filesystem store and ignores the other fields.</summary>
    public bool UseS3 { get; init; } = false;

    /// <summary>The S3 bucket every file path in the package is resolved under.</summary>
    public string Bucket { get; init; } = "";

    /// <summary>AWS region system name (e.g. "us-east-1"). Empty uses the SDK's own resolution.</summary>
    public string Region { get; init; } = "";

    /// <summary>Optional endpoint override for S3-compatible services (MinIO, LocalStack, a gateway). When set it
    /// replaces the region's own endpoint. Null or empty uses the region endpoint.</summary>
    public string? ServiceUrl { get; init; }

    /// <summary>Address the bucket in the URL path rather than as a subdomain. Needed by most S3-compatible services.</summary>
    public bool ForcePathStyle { get; init; } = false;

    /// <summary>Prepended to every object key the package reads or writes ("" = bucket root).</summary>
    public string Prefix { get; init; } = "";
}