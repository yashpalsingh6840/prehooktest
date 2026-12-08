using System.Text;
using Etl.Core.Abstractions;
using Etl.Core.Csv;
using Etl.Core.Data;
using Etl.Core.Excel;
using Etl.Core.Pipeline;
using Etl.Core.Storage;
using Etl.Core.Tests.TestDoubles;
using Etl.Core.Xml;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Etl.Core.Tests.Storage;

/// <summary>
/// Every file-touching Etl.Core type, run against S3FileStore over an in-memory bucket -- proves
/// they all genuinely go through IFileStore (none still reaches System.IO) and that the S3-specific
/// quirks (forward-only read stream, replace-only write, key separators) don't break any of them.
/// </summary>
public sealed class S3ConsumerTests
{
    private static (S3FileStore Store, FakeS3 State) New()
    {
        var (client, state) = FakeS3.Create();
        return (new S3FileStore(client, "b"), state);
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public async Task ExcelRowSource_ReadsARealWorkbook_FromAForwardOnlyS3Stream()
    {
        var (store, state) = New();
        state.Objects["in/DripEligibility.xlsx"] = await File.ReadAllBytesAsync(Fixture("DripEligibility.xlsx"));

        var options = new ExcelSourceOptions { FilePath = "in/DripEligibility.xlsx", WorksheetName = "DripEligibility$", HasHeaderRow = true };
        var source = new ExcelRowSource<double>("EXCEL", options, r => r.GetDouble(0), store);

        var rows = new List<double>();
        await foreach (var row in source.ReadAsync(default)) rows.Add(row);
        Assert.NotEmpty(rows);
    }

    [Fact]
    public async Task FixedWidthRowSource_ReadsByPosition_FromS3()
    {
        var (store, state) = New();
        state.Objects["in/f.txt"] = Encoding.ASCII.GetBytes("HDR\r\n1   Ann\r\n2   Bob\r\n");
        var source = new FixedWidthRowSource<(string Id, string Name)>(
            "FW", new FixedWidthSourceOptions { FilePath = "in/f.txt", SkipRows = 1 },
            [new FixedWidthColumnFormat("Id", 4), new FixedWidthColumnFormat("Name", null)],
            f => (f[0].Trim(), f[1]), store);

        var rows = new List<(string, string)>();
        await foreach (var row in source.ReadAsync(default)) rows.Add(row);
        Assert.Equal(new[] { ("1", "Ann"), ("2", "Bob") }, rows);
    }

    [Fact]
    public async Task XmlRowSource_ReadsRowElements_FromS3()
    {
        var (store, state) = New();
        state.Objects["in/d.xml"] = Encoding.UTF8.GetBytes("<dataset><record><id>1</id></record><record><id>2</id></record></dataset>");
        var source = new XmlRowSource<string>("XML", new XmlSourceOptions { FilePath = "in/d.xml", RowElementName = "record" },
            e => e.Element("id")!.Value, store);

        var rows = new List<string>();
        await foreach (var row in source.ReadAsync(default)) rows.Add(row);
        Assert.Equal(new[] { "1", "2" }, rows);
    }

    [Fact]
    public async Task Readers_ReportAMissingObject_AsFileNotFound()
    {
        var (store, _) = New();
        var source = new XmlRowSource<string>("XML", new XmlSourceOptions { FilePath = "in/none.xml", RowElementName = "r" }, e => "", store);
        await Assert.ThrowsAsync<FileNotFoundException>(async () => { await foreach (var _ in source.ReadAsync(default)) { } });
    }

    public sealed class Entity { public int Id { get; set; } public string Name { get; set; } = ""; }

    [Fact]
    public async Task FlatFileBulkSink_WritesAnObjectToS3_AndReplacesItWhenAppendWasRequested()
    {
        var (store, state) = New();
        var columns = new[] { new FlatFileColumnFormat("Id", null, ","), new FlatFileColumnFormat("Name", null, "\n") };

        async IAsyncEnumerable<Entity> Rows(params Entity[] items) { foreach (var i in items) { yield return i; await Task.Yield(); } }

        var sink = new FlatFileBulkSink<Entity>("out/e.csv", overwrite: true, "Id,Name\n", columns, NullLogger<FlatFileBulkSink<Entity>>.Instance, store);
        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        Assert.Equal(2, await sink.WriteAsync(uow, Rows(new Entity { Id = 1, Name = "a" }, new Entity { Id = 2, Name = "b" }), default));
        Assert.Equal("Id,Name\n1,a\n2,b\n", Encoding.UTF8.GetString(state.Objects["out/e.csv"]));

        // Append requested -- an object cannot be appended to, so the object is replaced, not extended.
        var appendSink = new FlatFileBulkSink<Entity>("out/e.csv", overwrite: false, null, columns, NullLogger<FlatFileBulkSink<Entity>>.Instance, store);
        await appendSink.WriteAsync(uow, Rows(new Entity { Id = 9, Name = "z" }), default);
        Assert.Equal("9,z\n", Encoding.UTF8.GetString(state.Objects["out/e.csv"]));
    }

    [Fact]
    public async Task FileSystemActionRunner_CopyMoveDelete_WorkAgainstS3()
    {
        var (store, state) = New();
        state.Objects["in/a.xlsx"] = [1, 2, 3];

        await FileSystemActionRunner.RunAsync(new FileSystemPreLoadAction(FileSystemOperation.Copy, "in/a.xlsx", "archive/a.xlsx", true), default, store);
        await FileSystemActionRunner.RunAsync(new FileSystemPreLoadAction(FileSystemOperation.Move, "in/a.xlsx", "done/a.xlsx", true), default, store);
        Assert.False(state.Objects.ContainsKey("in/a.xlsx"));
        Assert.Equal(new byte[] { 1, 2, 3 }, state.Objects["done/a.xlsx"]);

        await FileSystemActionRunner.RunAsync(new FileSystemPreLoadAction(FileSystemOperation.Delete, "archive/a.xlsx", null, false), default, store);
        Assert.False(state.Objects.ContainsKey("archive/a.xlsx"));

        // CreateDirectory is a no-op on S3 (no real folders) and must not throw.
        await FileSystemActionRunner.RunAsync(new FileSystemPreLoadAction(FileSystemOperation.CreateDirectory, "newfolder", null, false), default, store);
    }

    [Fact]
    public async Task ForEachLoopStep_EnumeratesS3Keys_InSortedOrder_WithEachNameMode()
    {
        var (store, state) = New();
        foreach (var k in new[] { "in/gamma.csv", "in/alpha.csv", "in/beta.csv", "in/skip.txt" }) state.Objects[k] = [];

        var action = new ForEachFileLoopAction("in", "*.csv", Recurse: false, ForEachFileNameMode.NameAndExtension);
        var step = new ForEachLoopStep("FEL", action, f => $"LOG {f}", NullLogger<ForEachLoopStep>.Instance, store);

        await using var context = new TestDbContext();
        var uow = new FakeUnitOfWork(context);
        var result = await step.RunAsync(uow, new LoadContext(Guid.NewGuid(), DateTime.UtcNow, "P"), default);

        Assert.Equal(3, result.RowsWritten);
        Assert.Equal(new[] { "LOG alpha.csv", "LOG beta.csv", "LOG gamma.csv" }, uow.ExecutedSql);
    }
}
