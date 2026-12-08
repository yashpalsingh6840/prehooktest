using Etl.Core.Excel;

namespace Etl.Core.Tests.Excel;

/// <summary>
/// Proves ExcelRowSource against the REAL sample-data/DripEligibility.xlsx from
/// SSIS_From_Sandeep (RBC_Demo_ETL's own Package_Advanced.dtsx, EXCEL_SRC_Drip) -- genuine
/// third-party bytes, not a hand-built stand-in, the strongest evidence tier available here
/// since building an .xlsx from code has no established writer in this repo.
/// </summary>
public class ExcelRowSourceTests
{
    private static string FixturePath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "DripEligibility.xlsx");

    [Fact]
    public async Task ReadAsync_ReadsEveryDataRow_SkippingTheHeaderRow_ByWorksheetNameWithTrailingDollar()
    {
        // "DripEligibility$" is the real .dtsx's own OpenRowset value -- the trailing "$" must
        // be stripped by ExcelRowSource itself, matching ExcelDataReader's own bare sheet name.
        var options = new ExcelSourceOptions { FilePath = FixturePath, WorksheetName = "DripEligibility$", HasHeaderRow = true };
        var source = new ExcelRowSource<(double CustomerId, string? DripEligible, string? ReviewedBy)>(
            "EXCEL_SRC_Drip", options,
            reader => (
                reader.GetDouble(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2)));

        var rows = new List<(double CustomerId, string? DripEligible, string? ReviewedBy)>();
        await foreach (var row in source.ReadAsync(CancellationToken.None))
            rows.Add(row);

        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.True(r.CustomerId > 0));
    }

    [Fact]
    public async Task ReadAsync_ResolvesTheWorksheet_WithoutTheTrailingDollar()
    {
        var options = new ExcelSourceOptions { FilePath = FixturePath, WorksheetName = "DripEligibility", HasHeaderRow = true };
        var source = new ExcelRowSource<double>("EXCEL_SRC_Drip", options, reader => reader.GetDouble(0));

        var rows = new List<double>();
        await foreach (var row in source.ReadAsync(CancellationToken.None))
            rows.Add(row);

        Assert.NotEmpty(rows);
    }

    [Fact]
    public async Task ReadAsync_Throws_WhenTheWorksheetDoesNotExist()
    {
        var options = new ExcelSourceOptions { FilePath = FixturePath, WorksheetName = "NoSuchSheet", HasHeaderRow = true };
        var source = new ExcelRowSource<double>("EXCEL_SRC_Drip", options, reader => reader.GetDouble(0));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in source.ReadAsync(CancellationToken.None)) { }
        });
    }

    [Fact]
    public async Task ReadAsync_Throws_WhenTheFileDoesNotExist()
    {
        var options = new ExcelSourceOptions { FilePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "DoesNotExist.xlsx"), WorksheetName = "Sheet1" };
        var source = new ExcelRowSource<double>("EXCEL_SRC_Drip", options, reader => reader.GetDouble(0));

        await Assert.ThrowsAsync<FileNotFoundException>(async () =>
        {
            await foreach (var _ in source.ReadAsync(CancellationToken.None)) { }
        });
    }
}
