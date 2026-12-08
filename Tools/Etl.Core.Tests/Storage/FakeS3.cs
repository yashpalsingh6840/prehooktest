using System.Net;
using System.Reflection;
using Amazon.S3;
using Amazon.S3.Model;

namespace Etl.Core.Tests.Storage;

/// <summary>
/// An in-memory bucket behind <see cref="IAmazonS3"/>. IAmazonS3 is far too large to implement by
/// hand, so this is a DispatchProxy answering only the six request-object calls S3FileStore makes;
/// anything else throws, which keeps the store honest about which S3 surface it depends on.
/// </summary>
public class FakeS3 : DispatchProxy
{
    public Dictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);
    public int PageSize { get; set; } = 1000;

    /// <summary>False simulates a mistyped bucket name: a HEAD gets a bare 404 (indistinguishable from a
    /// missing key, exactly like real S3), while a GET/LIST carries the NoSuchBucket error code.</summary>
    public bool BucketExists { get; set; } = true;
    public List<string> Calls { get; } = [];

    public static (IAmazonS3 Client, FakeS3 State) Create()
    {
        var client = Create<IAmazonS3, FakeS3>();
        return (client, (FakeS3)(object)client);
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var name = method!.Name;
        Calls.Add(name);
        if (!BucketExists)
        {
            var code = name == "GetObjectMetadataAsync" ? "NotFound" : "NoSuchBucket";
            throw new AmazonS3Exception("bucket", Amazon.Runtime.ErrorType.Sender, code, "req", HttpStatusCode.NotFound);
        }
        switch (name)
        {
            case "GetObjectMetadataAsync":
            {
                var r = (GetObjectMetadataRequest)args![0]!;
                Require(r.Key);
                return Task.FromResult(new GetObjectMetadataResponse());
            }
            case "GetObjectAsync":
            {
                var r = (GetObjectRequest)args![0]!;
                Require(r.Key);
                return Task.FromResult(new GetObjectResponse { ResponseStream = new MemoryStream(Objects[r.Key], writable: false) });
            }
            case "PutObjectAsync":
            {
                var r = (PutObjectRequest)args![0]!;
                using var copy = new MemoryStream();
                r.InputStream.CopyTo(copy);
                Objects[r.Key] = copy.ToArray();
                return Task.FromResult(new PutObjectResponse());
            }
            case "CopyObjectAsync":
            {
                var r = (CopyObjectRequest)args![0]!;
                Require(r.SourceKey);
                Objects[r.DestinationKey] = Objects[r.SourceKey].ToArray();
                return Task.FromResult(new CopyObjectResponse());
            }
            case "DeleteObjectAsync":
            {
                var r = (DeleteObjectRequest)args![0]!;
                Objects.Remove(r.Key);
                return Task.FromResult(new DeleteObjectResponse());
            }
            case "ListObjectsV2Async":
            {
                var r = (ListObjectsV2Request)args![0]!;
                var all = Objects.Keys.Where(k => k.StartsWith(r.Prefix ?? "", StringComparison.Ordinal)).OrderBy(k => k, StringComparer.Ordinal).ToList();
                var skip = r.ContinuationToken is null ? 0 : int.Parse(r.ContinuationToken);
                var page = all.Skip(skip).Take(PageSize).ToList();
                var more = skip + page.Count < all.Count;
                return Task.FromResult(new ListObjectsV2Response
                {
                    S3Objects = page.Select(k => new S3Object { Key = k }).ToList(),
                    IsTruncated = more,
                    NextContinuationToken = more ? (skip + page.Count).ToString() : null,
                });
            }
            default:
                throw new NotSupportedException($"FakeS3 does not implement IAmazonS3.{name}");
        }
    }

    private void Require(string key)
    {
        if (!Objects.ContainsKey(key))
            throw new AmazonS3Exception("not found", Amazon.Runtime.ErrorType.Sender, "NoSuchKey", "req", HttpStatusCode.NotFound);
    }
}
