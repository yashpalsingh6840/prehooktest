using CsvHelper.Configuration;
using Etl.Core.Csv;
using Etl.Core.Ssis;

namespace Etl.Core.Tests.Csv;

public class CsvRowSourceTests
{
    private sealed class Row
    {
        public int Id { get; set; }

        [SsisWidth(3)]
        public string Code { get; set; } = "";
    }

    private sealed class RowMap : ClassMap<Row>
    {
        public RowMap()
        {
            Map(m => m.Id).Name("Id");
            Map(m => m.Code).Name("Code");
        }
    }

    [Fact]
    public async Task ReadAsync_UsesTheConfiguredDelimiter_NotAlwaysComma()
    {
        // An earlier version hard-coded Delimiter = "," inside CsvRowSource itself, so a
        // pipe-delimited Flat File Source had no way to be read correctly at all.
        var path = Path.GetTempFileName();
        await File.WriteAllTextAsync(path, "Id|Code\r\n1|ENG\r\n2|FIN\r\n");
        try
        {
            var source = new CsvRowSource<Row>("FF_SRC_Test", new CsvSourceOptions { FilePath = path, Delimiter = "|" }, new RowMap());

            var rows = new List<Row>();
            await foreach (var row in source.ReadAsync(CancellationToken.None))
                rows.Add(row);

            Assert.Equal(2, rows.Count);
            Assert.Equal("ENG", rows[0].Code);
            Assert.Equal("FIN", rows[1].Code);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ReadAsync_Throws_WhenAColumnExceedsItsSsisWidth()
    {
        var path = Path.GetTempFileName();
        await File.WriteAllTextAsync(path, "Id,Code\r\n1,TOOLONG\r\n");
        try
        {
            var source = new CsvRowSource<Row>("FF_SRC_Test", new CsvSourceOptions { FilePath = path }, new RowMap());

            async Task ReadAll()
            {
                await foreach (var _ in source.ReadAsync(CancellationToken.None)) { }
            }

            var ex = await Assert.ThrowsAsync<SsisTruncationException>(ReadAll);
            Assert.Equal("FF_SRC_Test.Code", ex.ColumnName);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ReadAsync_Throws_WhenTheSourceFileDoesNotExist()
    {
        var source = new CsvRowSource<Row>(
            "FF_SRC_Missing",
            new CsvSourceOptions { FilePath = Path.Combine(Path.GetTempPath(), "does-not-exist.csv") },
            new RowMap());

        async Task ReadAll()
        {
            await foreach (var _ in source.ReadAsync(CancellationToken.None)) { }
        }

        await Assert.ThrowsAsync<FileNotFoundException>(ReadAll);
    }

    // Real client shape (MFDBUpdate.dtsx): a Flat File Source's error output, routed onward
    // instead of aborting the whole read. divertErrorsToErrorRows defaults to false specifically
    // so every package without error-output routing configured keeps today's exact
    // throw-on-failure behavior -- confirmed by ReadAsync_Throws_WhenAColumnExceedsItsSsisWidth
    // above still passing unchanged.
    private sealed class IntRow
    {
        public int Id { get; set; }
    }

    private sealed class IntRowMap : ClassMap<IntRow>
    {
        public IntRowMap() => Map(m => m.Id).Name("Id");
    }

    [Fact]
    public async Task ReadAsync_DivertsAConversionFailure_WhenToldTo()
    {
        var path = Path.GetTempFileName();
        await File.WriteAllTextAsync(path, "Id\r\n1\r\nabc\r\n2\r\n");
        try
        {
            var source = new CsvRowSource<IntRow>("FF_SRC_Test", new CsvSourceOptions { FilePath = path }, new IntRowMap(), divertErrorsToErrorRows: true);

            var rows = new List<IntRow>();
            await foreach (var row in source.ReadAsync(CancellationToken.None))
                rows.Add(row);

            // The bad row is skipped, not thrown -- the two good rows on either side still read.
            Assert.Equal(2, rows.Count);
            Assert.Equal(1, rows[0].Id);
            Assert.Equal(2, rows[1].Id);

            var error = Assert.Single(source.ErrorRows);
            // Includes the trailing CRLF -- confirmed, not assumed, to be an EXACT match with
            // real SSIS's own "Flat File Source Error Output Column": a real dtexec probe
            // against the same literal row measured DATALENGTH=11 for "abc,Carol" (9 chars),
            // the same +2 bytes CsvHelper's own RawRecord already includes here.
            Assert.Equal("abc\r\n", error.RawRow);
            Assert.Equal(-1071607676, error.ErrorCode); // measured via a real dtexec run, see CsvRowSource's own doc comment
            Assert.Equal(0, error.ErrorColumn); // SSIS's own lineage-id semantics have no equivalent here
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ReadAsync_DivertsATruncationFailure_WhenToldTo()
    {
        var path = Path.GetTempFileName();
        await File.WriteAllTextAsync(path, "Id,Code\r\n1,ENG\r\n2,TOOLONG\r\n3,FIN\r\n");
        try
        {
            var source = new CsvRowSource<Row>("FF_SRC_Test", new CsvSourceOptions { FilePath = path }, new RowMap(), divertErrorsToErrorRows: true);

            var rows = new List<Row>();
            await foreach (var row in source.ReadAsync(CancellationToken.None))
                rows.Add(row);

            Assert.Equal(2, rows.Count);
            Assert.Equal("ENG", rows[0].Code);
            Assert.Equal("FIN", rows[1].Code);

            var error = Assert.Single(source.ErrorRows);
            // Includes the trailing CRLF -- see ReadAsync_DivertsAConversionFailure_WhenToldTo's
            // own comment for the real dtexec measurement confirming this is an exact match.
            Assert.Equal("2,TOOLONG\r\n", error.RawRow);
            Assert.Equal(-1071607675, error.ErrorCode); // measured via a real dtexec run, see CsvRowSource's own doc comment
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ReadAsync_StillThrows_WhenDivertIsNotRequested_EvenIfErrorRowsWouldOtherwiseBeEmpty()
    {
        // The opt-in default (false) must never silently change -- a package with no
        // error-output routing configured keeps aborting loudly on a bad row.
        var path = Path.GetTempFileName();
        await File.WriteAllTextAsync(path, "Id\r\nabc\r\n");
        try
        {
            var source = new CsvRowSource<IntRow>("FF_SRC_Test", new CsvSourceOptions { FilePath = path }, new IntRowMap());

            async Task ReadAll()
            {
                await foreach (var _ in source.ReadAsync(CancellationToken.None)) { }
            }

            await Assert.ThrowsAsync<InvalidOperationException>(ReadAll);
            Assert.Empty(source.ErrorRows);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
