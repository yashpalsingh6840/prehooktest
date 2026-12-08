using Etl.Core.Storage;
using Xunit;

namespace Etl.Core.Tests.Storage;

public sealed class LocalFileStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "localstore-" + Guid.NewGuid().ToString("N"));
    private readonly LocalFileStore _store = LocalFileStore.Instance;

    public LocalFileStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string P(string name) => _store.Combine(_root, name);

    private async Task Write(string path, string text, bool append = false)
    {
        await using var s = await _store.OpenWriteAsync(path, append, default);
        await using var w = new StreamWriter(s);
        await w.WriteAsync(text);
    }

    private static async Task<string> Read(IFileStore store, string path)
    {
        await using var s = await store.OpenReadAsync(path, default);
        using var r = new StreamReader(s);
        return await r.ReadToEndAsync();
    }

    [Fact]
    public async Task OpenWrite_CreatesMissingParentFolders_AndReadsBack()
    {
        var path = P(Path.Combine("a", "b", "x.txt"));
        await Write(path, "hello");
        Assert.True(await _store.ExistsAsync(path, default));
        Assert.Equal("hello", await Read(_store, path));
    }

    [Fact]
    public async Task OpenWrite_Append_AddsToExistingContent_AndNonAppendReplacesIt()
    {
        var path = P("x.txt");
        await Write(path, "one");
        await Write(path, "two", append: true);
        Assert.Equal("onetwo", await Read(_store, path));
        await Write(path, "three");
        Assert.Equal("three", await Read(_store, path));
    }

    [Fact]
    public async Task List_IsOrdinalSortedAndHonorsPatternAndRecursion()
    {
        await Write(P("b.csv"), "");
        await Write(P("a.csv"), "");
        await Write(P("c.txt"), "");
        await Write(P(Path.Combine("sub", "d.csv")), "");

        var top = await _store.ListAsync(_root, "*.csv", recurse: false, default);
        Assert.Equal(new[] { P("a.csv"), P("b.csv") }, top);

        var all = await _store.ListAsync(_root, "*.csv", recurse: true, default);
        Assert.Equal(3, all.Count);
    }

    [Fact]
    public async Task ListAsync_MatchesExtension_CaseInsensitively()
    {
        await Write(P("a.CSV"), "");
        await Write(P("b.csv"), "");

        var files = await _store.ListAsync(_root, "*.csv", recurse: false, default);

        Assert.Equal(new[] { P("a.CSV"), P("b.csv") }, files);
    }

    [Fact]
    public async Task Copy_RespectsOverwriteFlag()
    {
        await Write(P("s.txt"), "src");
        await Write(P("d.txt"), "old");
        await Assert.ThrowsAsync<IOException>(() => _store.CopyAsync(P("s.txt"), P("d.txt"), overwrite: false, default));
        await _store.CopyAsync(P("s.txt"), P("d.txt"), overwrite: true, default);
        Assert.Equal("src", await Read(_store, P("d.txt")));
    }

    [Fact]
    public async Task Move_ReplacesDestinationOnlyWhenOverwrite_AndRemovesSource()
    {
        await Write(P("s.txt"), "src");
        await Write(P("d.txt"), "old");
        await Assert.ThrowsAsync<IOException>(() => _store.MoveAsync(P("s.txt"), P("d.txt"), overwrite: false, default));
        await _store.MoveAsync(P("s.txt"), P("d.txt"), overwrite: true, default);
        Assert.False(await _store.ExistsAsync(P("s.txt"), default));
        Assert.Equal("src", await Read(_store, P("d.txt")));
    }

    [Fact]
    public async Task Delete_OfAMissingFile_IsNotAnError()
    {
        await _store.DeleteAsync(P("nope.txt"), default);
        await Write(P("y.txt"), "z");
        await _store.DeleteAsync(P("y.txt"), default);
        Assert.False(await _store.ExistsAsync(P("y.txt"), default));
    }

    [Fact]
    public async Task EnsureFolder_CreatesTheFolder()
    {
        var folder = P("made");
        await _store.EnsureFolderAsync(folder, default);
        Assert.True(Directory.Exists(folder));
    }
}
