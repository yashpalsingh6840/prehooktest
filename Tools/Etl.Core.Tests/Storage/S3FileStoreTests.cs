using System.Text;
using Etl.Core.Storage;
using Xunit;

namespace Etl.Core.Tests.Storage;

public sealed class S3FileStoreTests
{
    private const string Bucket = "b";

    private static (S3FileStore Store, FakeS3 State) New()
    {
        var (client, state) = FakeS3.Create();
        return (new S3FileStore(client, Bucket), state);
    }

    private static async Task Put(S3FileStore store, string path, string text)
    {
        await using var s = await store.OpenWriteAsync(path, append: false, default);
        await s.WriteAsync(Encoding.UTF8.GetBytes(text));
    }

    private static async Task<string> Read(S3FileStore store, string path)
    {
        await using var s = await store.OpenReadAsync(path, default);
        using var r = new StreamReader(s);
        return await r.ReadToEndAsync();
    }

    [Fact]
    public void Combine_JoinsWithSlash_AndAcceptsBackslashesAndStraySeparators()
    {
        var (store, _) = New();
        Assert.Equal("in/data/a.csv", store.Combine("in\\data\\", "/a.csv"));
        Assert.Equal("a.csv", store.Combine("", "a.csv"));
    }

    [Fact]
    public async Task Write_UploadsOnDispose_AndReadsBack()
    {
        var (store, state) = New();
        await using (var s = await store.OpenWriteAsync("out/x.txt", append: false, default))
        {
            await s.WriteAsync(Encoding.UTF8.GetBytes("hello"));
            Assert.False(state.Objects.ContainsKey("out/x.txt")); // nothing uploaded until dispose
        }
        Assert.Equal("hello", await Read(store, "out/x.txt"));
    }

    [Fact]
    public async Task Write_AlwaysReplaces_EvenWhenAppendIsRequested()
    {
        var (store, _) = New();
        await Put(store, "x.txt", "one");
        await using (var s = await store.OpenWriteAsync("x.txt", append: true, default))
            await s.WriteAsync(Encoding.UTF8.GetBytes("two"));
        Assert.Equal("two", await Read(store, "x.txt"));
    }

    [Fact]
    public async Task Exists_IsFalseForAMissingKey_AndTrueOnceWritten()
    {
        var (store, _) = New();
        Assert.False(await store.ExistsAsync("nope.txt", default));
        await Put(store, "yes.txt", "y");
        Assert.True(await store.ExistsAsync("yes.txt", default));
    }

    [Fact]
    public async Task Read_OfAMissingKey_ThrowsFileNotFound()
    {
        var (store, _) = New();
        await Assert.ThrowsAsync<FileNotFoundException>(() => store.OpenReadAsync("nope.txt", default));
    }

    [Fact]
    public async Task List_FiltersByPattern_Recursion_AndSortsOrdinally_AcrossPages()
    {
        var (store, state) = New();
        state.PageSize = 2; // force continuation tokens
        foreach (var k in new[] { "in/b.csv", "in/a.CSV", "in/c.txt", "in/sub/d.csv", "in/folder/", "other/e.csv" })
            state.Objects[k] = [];

        var top = await store.ListAsync("in", "*.csv", recurse: false, default);
        Assert.Equal(new[] { "in/a.CSV", "in/b.csv" }, top); // case-insensitive pattern, folder marker skipped

        var all = await store.ListAsync("in", "*.csv", recurse: true, default);
        Assert.Equal(new[] { "in/a.CSV", "in/b.csv", "in/sub/d.csv" }, all);
    }

    [Fact]
    public async Task List_DoesNotMatchASiblingFolderThatSharesAPrefix()
    {
        var (store, state) = New();
        state.Objects["in/a.csv"] = [];
        state.Objects["inbox/b.csv"] = [];
        Assert.Equal(new[] { "in/a.csv" }, await store.ListAsync("in", "*", recurse: true, default));
    }

    [Fact]
    public async Task Copy_RespectsOverwriteFlag_AndLeavesTheSource()
    {
        var (store, state) = New();
        await Put(store, "s.txt", "src");
        await Put(store, "d.txt", "old");
        await Assert.ThrowsAsync<IOException>(() => store.CopyAsync("s.txt", "d.txt", overwrite: false, default));
        await store.CopyAsync("s.txt", "d.txt", overwrite: true, default);
        Assert.Equal("src", await Read(store, "d.txt"));
        Assert.True(state.Objects.ContainsKey("s.txt"));
    }

    [Fact]
    public async Task Copy_OfAMissingSource_ThrowsFileNotFound()
    {
        var (store, _) = New();
        await Assert.ThrowsAsync<FileNotFoundException>(() => store.CopyAsync("nope.txt", "d.txt", overwrite: true, default));
    }

    [Fact]
    public async Task Move_CopiesThenDeletesTheSource()
    {
        var (store, state) = New();
        await Put(store, "s.txt", "src");
        await store.MoveAsync("s.txt", "d.txt", overwrite: false, default);
        Assert.False(state.Objects.ContainsKey("s.txt"));
        Assert.Equal("src", await Read(store, "d.txt"));
    }

    [Fact]
    public async Task Move_ThatWouldNotOverwrite_KeepsTheSource()
    {
        var (store, state) = New();
        await Put(store, "s.txt", "src");
        await Put(store, "d.txt", "old");
        await Assert.ThrowsAsync<IOException>(() => store.MoveAsync("s.txt", "d.txt", overwrite: false, default));
        Assert.True(state.Objects.ContainsKey("s.txt"));
    }

    [Fact]
    public async Task Delete_OfAMissingKey_IsNotAnError_AndEnsureFolderIsANoOp()
    {
        var (store, state) = New();
        await store.DeleteAsync("nope.txt", default);
        state.Calls.Clear();
        await store.EnsureFolderAsync("any/folder", default);
        Assert.Empty(state.Calls);
    }

    [Fact]
    public async Task AMissingBucket_IsReportedAsSuch_NotAsAMissingFile()
    {
        var (store, state) = New();
        state.BucketExists = false;

        var exists = await Assert.ThrowsAsync<InvalidOperationException>(() => store.ExistsAsync("in/a.csv", default));
        Assert.Contains("bucket 'b' does not exist", exists.Message);
        var read = await Assert.ThrowsAsync<InvalidOperationException>(() => store.OpenReadAsync("in/a.csv", default));
        Assert.Contains("Storage:Bucket", read.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CopyAsync("a", "b", true, default));
    }

    [Fact]
    public async Task AMissingKeyInARealBucket_StillBehavesAsMissingFile_AndTheBucketIsOnlyCheckedOnce()
    {
        var (store, state) = New();
        Assert.False(await store.ExistsAsync("nope1", default));
        Assert.False(await store.ExistsAsync("nope2", default));
        await Assert.ThrowsAsync<FileNotFoundException>(() => store.OpenReadAsync("nope3", default));
        Assert.Equal(1, state.Calls.Count(c => c == "ListObjectsV2Async"));
    }
}
