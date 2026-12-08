using Etl.Core.Storage;

namespace Etl.Core.Tests.Storage;

public class FileNameHintsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fnh-" + Guid.NewGuid().ToString("N"));

    public FileNameHintsTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "Customers.csv"), "x");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void CaseInsensitiveMatch_FindsTheActualNameWhenOnlyTheCaseDiffers()
    {
        Assert.Equal("Customers.csv", FileNameHints.CaseInsensitiveMatch(Path.Combine(_dir, "customers.csv")));
    }

    [Fact]
    public void CaseInsensitiveMatch_ReturnsNull_WhenNoFileMatchesAtAll()
    {
        Assert.Null(FileNameHints.CaseInsensitiveMatch(Path.Combine(_dir, "Orders.csv")));
    }

    [Fact]
    public void CaseInsensitiveMatch_ReturnsNull_WhenTheExactNameExists()
    {
        Assert.Null(FileNameHints.CaseInsensitiveMatch(Path.Combine(_dir, "Customers.csv")));
    }

    [Fact]
    public void NotFoundSuffix_IsEmpty_ForANonLocalStore()
    {
        // An object store's keys are not folders, so no folder lookup is attempted at all.
        Assert.Equal("", FileNameHints.NotFoundSuffix(new NonLocalStore(), Path.Combine(_dir, "customers.csv")));
    }

    [Fact]
    public void NotFoundSuffix_NamesTheCaseOnlyMatch_ForTheLocalStore()
    {
        Assert.Equal(
            " Did you mean 'Customers.csv'? Linux file names are case-sensitive.",
            FileNameHints.NotFoundSuffix(LocalFileStore.Instance, Path.Combine(_dir, "customers.csv")));
    }

    /// <summary>Stands in for any non-local store; only the type check matters to NotFoundSuffix.</summary>
    private sealed class NonLocalStore : IFileStore
    {
        public string Combine(string folder, string name) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> OpenWriteAsync(string path, bool append, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListAsync(string folder, string pattern, bool recurse, CancellationToken ct) => throw new NotSupportedException();
        public Task CopyAsync(string source, string destination, bool overwrite, CancellationToken ct) => throw new NotSupportedException();
        public Task MoveAsync(string source, string destination, bool overwrite, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteAsync(string path, CancellationToken ct) => throw new NotSupportedException();
        public Task EnsureFolderAsync(string path, CancellationToken ct) => throw new NotSupportedException();
    }
}
