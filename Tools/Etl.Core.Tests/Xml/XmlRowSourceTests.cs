using System.Xml.Linq;
using Etl.Core.Xml;

namespace Etl.Core.Tests.Xml;

/// <summary>
/// Proves XmlRowSource against the REAL checked-in synthetic-xml-source.xml (a small, hand-
/// authored reproduction of ETL-SSIS-Real-Scenarios' own UseCase_73 "XML Source" reading
/// Sellers.xml/Sellers.xsd -- same dataset/record/id/first_name/... shape, a handful of rows).
/// Row content deliberately includes an empty &lt;email&gt;&lt;/email&gt; (row 2), an entirely
/// omitted optional &lt;gender&gt; element (row 2), and a whitespace-padded &lt;first_name&gt;
/// (row 3) -- the same three edge cases the real dtexec probe measured (see this repo's own
/// synthetic-xml-source.xml comment history / the ssisx-side CLAUDE.md "XML Source" section).
/// </summary>
public class XmlRowSourceTests
{
    private static string FixturePath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-xml-source.xml");

    [Fact]
    public async Task ReadAsync_ReadsEveryRecordElement_AtAnyDepth()
    {
        var options = new XmlSourceOptions { FilePath = FixturePath, RowElementName = "record" };
        var source = new XmlRowSource<(int Id, string? FirstName, string? Email, string? Gender)>(
            "XML Source", options,
            element => (
                int.Parse(element.Element("id")!.Value),
                element.Element("first_name")?.Value,
                element.Element("email")?.Value is { Length: > 0 } email ? email : null,
                element.Element("gender")?.Value is { Length: > 0 } gender ? gender : null));

        var rows = new List<(int Id, string? FirstName, string? Email, string? Gender)>();
        await foreach (var row in source.ReadAsync(CancellationToken.None)) rows.Add(row);

        Assert.Equal(3, rows.Count);
        Assert.Equal((1, "Alice", "alice@example.com", "Female"), rows[0]);
        // Row 2: an empty <email></email> and an entirely omitted <gender> -- both null here
        // since the reader delegate above applies the same collapse XmlRowReaderEmitter's own
        // generated ReadNullableText helper does.
        Assert.Equal((2, "Bob", null, null), rows[1]);
        // Row 3: whitespace is preserved verbatim, never trimmed.
        Assert.Equal((3, "  Carol  ", "carol@example.com", "Unknown"), rows[2]);
    }

    [Fact]
    public async Task ReadAsync_Throws_WhenTheFileDoesNotExist()
    {
        var options = new XmlSourceOptions { FilePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "DoesNotExist.xml"), RowElementName = "record" };
        var source = new XmlRowSource<int>("XML Source", options, element => int.Parse(element.Element("id")!.Value));

        await Assert.ThrowsAsync<FileNotFoundException>(async () =>
        {
            await foreach (var _ in source.ReadAsync(CancellationToken.None)) { }
        });
    }

    [Fact]
    public async Task ReadAsync_YieldsNoRows_WhenTheRowElementNameDoesNotAppearAnywhere()
    {
        var options = new XmlSourceOptions { FilePath = FixturePath, RowElementName = "no-such-element" };
        var source = new XmlRowSource<int>("XML Source", options, element => int.Parse(element.Element("id")!.Value));

        var rows = new List<int>();
        await foreach (var row in source.ReadAsync(CancellationToken.None)) rows.Add(row);

        Assert.Empty(rows);
    }

    [Fact]
    public async Task ReadAsync_WrapsAParseFailure_InAnInvalidOperationExceptionNamingTheRecordNumber()
    {
        // A materialize delegate that always throws -- proves the wrapping/record-numbering
        // behavior without needing a second, deliberately-malformed fixture file.
        var options = new XmlSourceOptions { FilePath = FixturePath, RowElementName = "record" };
        var source = new XmlRowSource<int>("XML Source", options, (XElement _) => throw new FormatException("boom"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in source.ReadAsync(CancellationToken.None)) { }
        });
        Assert.Contains("record' #1", ex.Message);
    }
}
