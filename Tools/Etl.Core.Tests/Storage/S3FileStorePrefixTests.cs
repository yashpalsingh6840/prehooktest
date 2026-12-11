using System.Text;
using Etl.Core.Storage;
using Xunit;

namespace Etl.Core.Tests.Storage;

/// <summary>Storage:Prefix is prepended to every object key, consistently across read, write, list, exists, copy and delete.</summary>
public sealed class S3FileStorePrefixTests
{
    private const string Bucket = "b";

    private static async Task Put(S3FileStore store, string path, string text)
    {
        await using var s = await store.OpenWriteAsync(path, append: false, default);
        await s.WriteAsync(Encoding.UTF8.GetBytes(text));
    }

    [Fact]
    public async Task Prefix_IsPrependedToTheKey_AndReadsRoundTripThroughTheStore()
    {
        var (client, state) = FakeS3.Create();
        var store = new S3FileStore(client, Bucket, "etl/dev");

        await Put(store, "out/x.txt", "hello");

        Assert.True(state.Objects.ContainsKey("etl/dev/out/x.txt"));
        Assert.False(state.Objects.ContainsKey("out/x.txt"));
        await using var read = await store.OpenReadAsync("out/x.txt", default);
        using var reader = new StreamReader(read);
        Assert.Equal("hello", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task Prefix_IsNormalised_SoSlashesAtTheEdgesDoNotDoubleUp()
    {
        var (client, state) = FakeS3.Create();
        var store = new S3FileStore(client, Bucket, "/etl/dev/");

        await Put(store, "/out\\x.txt", "a");

        Assert.Equal(new[] { "etl/dev/out/x.txt" }, state.Objects.Keys.ToArray());
    }

    [Fact]
    public async Task Listing_ReturnsStoreRelativePaths_SoEachCanBePassedBackToTheStore()
    {
        var (client, state) = FakeS3.Create();
        var store = new S3FileStore(client, Bucket, "etl/dev");
        await Put(store, "in/b.csv", "2");
        await Put(store, "in/a.csv", "1");
        await Put(store, "in/nested/c.csv", "3");
        await Put(store, "other/z.csv", "z");

        var listed = await store.ListAsync("in", "*.csv", recurse: false, default);

        Assert.Equal(new[] { "in/a.csv", "in/b.csv" }, listed);
        await using var read = await store.OpenReadAsync(listed[0], default);
        using var reader = new StreamReader(read);
        Assert.Equal("1", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task ExistsCopyAndDelete_AllApplyThePrefix()
    {
        var (client, state) = FakeS3.Create();
        var store = new S3FileStore(client, Bucket, "etl/dev");
        await Put(store, "a.txt", "x");

        Assert.True(await store.ExistsAsync("a.txt", default));
        await store.CopyAsync("a.txt", "b.txt", overwrite: true, default);
        Assert.True(state.Objects.ContainsKey("etl/dev/b.txt"));
        await store.DeleteAsync("a.txt", default);
        Assert.False(state.Objects.ContainsKey("etl/dev/a.txt"));
    }

    [Fact]
    public async Task EmptyPrefix_LeavesKeysExactlyAsBefore()
    {
        var (client, state) = FakeS3.Create();
        var store = new S3FileStore(client, Bucket);
        await Put(store, "out/x.txt", "x");
        Assert.True(state.Objects.ContainsKey("out/x.txt"));
    }

    [Fact]
    public void Create_AcceptsServiceUrlPathStyleAndPrefix_WithoutANetworkCall()
    {
        var store = S3FileStore.Create("b", "us-east-1", "http://localhost:9000", forcePathStyle: true, prefix: "etl/dev");
        Assert.NotNull(store);
    }
}