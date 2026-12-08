using Etl.Core.Data;
using Microsoft.Extensions.Logging.Abstractions;

namespace Etl.Core.Tests.Data;

/// <summary>
/// Proves FlatFileBulkSink's own write-time behaviour -- delimiting, header, padding/truncation,
/// overwrite-vs-append -- against a REAL temp file on disk. Never touches IUnitOfWork at all (a
/// flat file write has no transactional participant, see the type's own doc comment), so every
/// test below deliberately passes null! for it, the strongest possible proof of that decoupling.
/// </summary>
public class FlatFileBulkSinkTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("flat-file-bulk-sink-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Row
    {
        public required string Name { get; init; }
    }

    private static async IAsyncEnumerable<Row> Rows(params string[] names)
    {
        foreach (var name in names)
        {
            yield return new Row { Name = name };
            await Task.Yield();
        }
    }

    [Fact]
    public async Task WriteAsync_WritesDelimitedValues_FollowedByTheRowTerminatorColumn()
    {
        var path = Path.Combine(_dir, "out.csv");
        var columns = new FlatFileColumnFormat[] { new("Name", FixedWidth: null, Delimiter: "\r\n") };
        var sink = new FlatFileBulkSink<Row>(path, overwrite: true, headerLine: null, columns, NullLogger<FlatFileBulkSink<Row>>.Instance);

        var written = await sink.WriteAsync(null!, Rows("Alice", "Bob"), CancellationToken.None);

        Assert.Equal(2, written);
        Assert.Equal("Alice\r\nBob\r\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task WriteAsync_WritesTheHeaderLine_BeforeAnyRow()
    {
        var path = Path.Combine(_dir, "out.csv");
        var columns = new FlatFileColumnFormat[] { new("Name", FixedWidth: null, Delimiter: "\r\n") };
        var sink = new FlatFileBulkSink<Row>(path, overwrite: true, headerLine: "Name\r\n", columns, NullLogger<FlatFileBulkSink<Row>>.Instance);

        await sink.WriteAsync(null!, Rows("Alice"), CancellationToken.None);

        Assert.Equal("Name\r\nAlice\r\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task WriteAsync_PadsAShortValue_AndTruncatesALongOne_ForAFixedWidthColumn()
    {
        var path = Path.Combine(_dir, "out.txt");
        var columns = new FlatFileColumnFormat[] { new("Name", FixedWidth: 5, Delimiter: "") };
        var sink = new FlatFileBulkSink<Row>(path, overwrite: true, headerLine: null, columns, NullLogger<FlatFileBulkSink<Row>>.Instance);

        await sink.WriteAsync(null!, Rows("Al", "Alexandra"), CancellationToken.None);

        // "Al" -> right-padded to 5 ("Al   "); "Alexandra" -> silently truncated to 5 ("Alexa"),
        // never an error -- matches CLAUDE.md's own Flat File Destination evidence exactly.
        Assert.Equal("Al   Alexa", File.ReadAllText(path));
    }

    [Fact]
    public async Task WriteAsync_AppendsToTheExistingFile_WhenOverwriteIsFalse()
    {
        var path = Path.Combine(_dir, "out.csv");
        var columns = new FlatFileColumnFormat[] { new("Name", FixedWidth: null, Delimiter: "\r\n") };
        var firstSink = new FlatFileBulkSink<Row>(path, overwrite: true, headerLine: null, columns, NullLogger<FlatFileBulkSink<Row>>.Instance);
        await firstSink.WriteAsync(null!, Rows("Alice"), CancellationToken.None);

        var secondSink = new FlatFileBulkSink<Row>(path, overwrite: false, headerLine: null, columns, NullLogger<FlatFileBulkSink<Row>>.Instance);
        await secondSink.WriteAsync(null!, Rows("Bob"), CancellationToken.None);

        Assert.Equal("Alice\r\nBob\r\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task WriteAsync_WritesExactBytes_ForADelimitedColumn()
    {
        var path = Path.Combine(_dir, "bytes-delimited.csv");
        var columns = new FlatFileColumnFormat[] { new("Name", FixedWidth: null, Delimiter: "\r\n") };
        var sink = new FlatFileBulkSink<Row>(path, overwrite: true, headerLine: null, columns, NullLogger<FlatFileBulkSink<Row>>.Instance);

        await sink.WriteAsync(null!, Rows("Alice", "Bob"), CancellationToken.None);

        Assert.Equal(
            new byte[] { 0x41, 0x6C, 0x69, 0x63, 0x65, 0x0D, 0x0A, 0x42, 0x6F, 0x62, 0x0D, 0x0A },
            File.ReadAllBytes(path));
    }

    [Fact]
    public async Task WriteAsync_WritesExactBytes_ForAFixedWidthColumn()
    {
        var path = Path.Combine(_dir, "bytes-fixed.txt");
        var columns = new FlatFileColumnFormat[] { new("Name", FixedWidth: 5, Delimiter: "") };
        var sink = new FlatFileBulkSink<Row>(path, overwrite: true, headerLine: null, columns, NullLogger<FlatFileBulkSink<Row>>.Instance);

        await sink.WriteAsync(null!, Rows("Al", "Alexandra"), CancellationToken.None);

        // "Al   " then "Alexa" -- padded and truncated, byte for byte.
        Assert.Equal(
            new byte[] { 0x41, 0x6C, 0x20, 0x20, 0x20, 0x41, 0x6C, 0x65, 0x78, 0x61 },
            File.ReadAllBytes(path));
    }

    [Fact]
    public async Task WriteAsync_WithCodePage1252_WritesEAcuteAsTheSingleByte0xE9()
    {
        var path = Path.Combine(_dir, "cp1252.csv");
        var columns = new FlatFileColumnFormat[] { new("Name", FixedWidth: null, Delimiter: "\r\n") };
        var sink = new FlatFileBulkSink<Row>(path, overwrite: true, headerLine: null, columns, NullLogger<FlatFileBulkSink<Row>>.Instance, codePage: 1252);

        await sink.WriteAsync(null!, Rows("café"), CancellationToken.None);

        Assert.Equal(new byte[] { 0x63, 0x61, 0x66, 0xE9, 0x0D, 0x0A }, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task WriteAsync_WithUnicode_StartsWithAUtf16LeByteOrderMark()
    {
        var path = Path.Combine(_dir, "unicode.txt");
        var columns = new FlatFileColumnFormat[] { new("Name", FixedWidth: null, Delimiter: "\r\n") };
        var sink = new FlatFileBulkSink<Row>(path, overwrite: true, headerLine: null, columns, NullLogger<FlatFileBulkSink<Row>>.Instance, unicode: true);

        await sink.WriteAsync(null!, Rows("A"), CancellationToken.None);

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(new byte[] { 0xFF, 0xFE }, bytes[..2]);
        Assert.Equal("A\r\n", System.Text.Encoding.Unicode.GetString(bytes[2..]));
    }
}
