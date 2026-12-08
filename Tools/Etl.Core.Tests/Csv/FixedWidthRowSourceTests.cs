using Etl.Core.Csv;

namespace Etl.Core.Tests.Csv;

/// <summary>
/// Proves FixedWidthRowSource's own positional slicing against real temp files on disk -- no
/// SSIS involved. Also the regression test for a real, previously-latent bug found writing this
/// suite (2026-09-03): unlike CsvRowSource/ExcelRowSource, this type never called
/// CodePageSupport.EnsureRegistered() before Encoding.GetEncoding(1252) -- so every test here
/// would throw NotSupportedException on a process where nothing else happened to register the
/// codepages provider first. Fixed alongside adding this file, not left as an execution-order
/// dependency.
/// </summary>
public class FixedWidthRowSourceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fixed-width-row-source-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string WriteFile(params string[] lines)
    {
        var path = Path.Combine(_dir, "data.txt");
        File.WriteAllText(path, string.Join("\r\n", lines) + "\r\n");
        return path;
    }

    private static async Task<List<string[]>> CollectAsync(FixedWidthRowSource<string[]> source)
    {
        var results = new List<string[]>();
        await foreach (var row in source.ReadAsync(CancellationToken.None)) results.Add(row);
        return results;
    }

    [Fact]
    public async Task ReadAsync_SlicesEachLine_ByItsOwnColumnWidth_WithNoTrimming()
    {
        var idColumn = "1".PadRight(10);
        var nameColumn = "John Smith".PadRight(20);
        var path = WriteFile(idColumn + nameColumn);
        var columns = new FixedWidthColumnFormat[] { new("Id", 10), new("Name", 20) };
        var source = new FixedWidthRowSource<string[]>("FF_Test", new FixedWidthSourceOptions { FilePath = path }, columns, fields => fields);

        var results = await CollectAsync(source);

        var row = Assert.Single(results);
        Assert.Equal(idColumn, row[0]); // padded, not trimmed
        Assert.Equal(nameColumn, row[1]);
    }

    [Fact]
    public async Task ReadAsync_TreatsTheLastColumn_AsWhateverRemains_WhenItHasNoFixedWidth()
    {
        var path = WriteFile("1234567890Short");
        var columns = new FixedWidthColumnFormat[] { new("Id", 10), new("Rest", null) };
        var source = new FixedWidthRowSource<string[]>("FF_Test", new FixedWidthSourceOptions { FilePath = path }, columns, fields => fields);

        var results = await CollectAsync(source);

        var row = Assert.Single(results);
        Assert.Equal("1234567890", row[0]);
        Assert.Equal("Short", row[1]);
    }

    [Fact]
    public async Task ReadAsync_DiscardsTheConfiguredNumberOfLeadingRows_BeforeAnyDataRow()
    {
        var row1 = "1".PadRight(10) + "DataRow1".PadRight(10);
        var row2 = "2".PadRight(10) + "DataRow2".PadRight(10);
        var path = WriteFile("CONTROL RECORD HEADER", row1, row2);
        var columns = new FixedWidthColumnFormat[] { new("Id", 10), new("Name", 10) };
        var source = new FixedWidthRowSource<string[]>(
            "FF_Test", new FixedWidthSourceOptions { FilePath = path, SkipRows = 1 }, columns, fields => fields);

        var results = await CollectAsync(source);

        Assert.Equal(2, results.Count);
        Assert.Equal("1".PadRight(10), results[0][0]);
        Assert.Equal("2".PadRight(10), results[1][0]);
    }

    [Fact]
    public async Task ReadAsync_YieldsNothing_WhenEverySingleLineIsSkipped()
    {
        var path = WriteFile("OnlyLine");
        var columns = new FixedWidthColumnFormat[] { new("Id", 8) };
        var source = new FixedWidthRowSource<string[]>(
            "FF_Test", new FixedWidthSourceOptions { FilePath = path, SkipRows = 5 }, columns, fields => fields);

        var results = await CollectAsync(source);

        Assert.Empty(results);
    }

    [Fact]
    public async Task ReadAsync_Throws_WhenALineIsShorterThanItsColumnsRequire()
    {
        var path = WriteFile("short");
        var columns = new FixedWidthColumnFormat[] { new("Id", 20) };
        var source = new FixedWidthRowSource<string[]>("FF_Test", new FixedWidthSourceOptions { FilePath = path }, columns, fields => fields);

        await Assert.ThrowsAsync<InvalidOperationException>(() => CollectAsync(source));
    }

    [Fact]
    public async Task ReadAsync_Throws_WhenTheFileDoesNotExist()
    {
        var columns = new FixedWidthColumnFormat[] { new("Id", 8) };
        var source = new FixedWidthRowSource<string[]>(
            "FF_Test", new FixedWidthSourceOptions { FilePath = Path.Combine(_dir, "missing.txt") }, columns, fields => fields);

        await Assert.ThrowsAsync<FileNotFoundException>(() => CollectAsync(source));
    }
}
