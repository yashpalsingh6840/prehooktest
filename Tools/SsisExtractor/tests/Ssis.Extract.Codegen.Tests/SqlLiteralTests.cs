namespace Ssis.Extract.Codegen.Tests;

/// <summary>
/// <c>ProgramEmitter.CSharpSqlLiteral</c>: SQL from a package is shown as a C# raw string literal, line for
/// line, instead of escaped <c>\n</c> and "+" joins. The compiler's value for a raw string is the content lines
/// with the closing delimiter's indent removed and the line break before the closing delimiter dropped; the
/// helper below does exactly that, so each test proves the literal evaluates back to the original SQL.
/// </summary>
public class SqlLiteralTests
{
    private const string Indent = "        ";

    /// <summary>The value C# gives a raw string literal, computed the way the language defines it.</summary>
    private static string ValueOfRawString(string literal)
    {
        var lines = literal.Split('\n');
        var delimiter = lines[0];
        Assert.True(delimiter.Length >= 3 && delimiter.All(c => c == '"'), $"opening delimiter was '{delimiter}'");
        var closing = lines[^1];
        Assert.EndsWith(delimiter, closing);
        var indent = closing[..^delimiter.Length];
        Assert.True(indent.All(char.IsWhiteSpace));
        var content = lines[1..^1].Select(l => l.Trim().Length == 0 && l.Length < indent.Length ? "" : l);
        return string.Join("\n", content.Select(l =>
        {
            if (l.Length == 0) return l;
            Assert.StartsWith(indent, l);
            return l[indent.Length..];
        }));
    }

    [Fact]
    public void ShortSingleLineSql_StaysAnOrdinaryLiteral()
    {
        Assert.Equal("\"SELECT 1\"", ProgramEmitter.CSharpSqlLiteral("SELECT 1", Indent));
    }

    [Fact]
    public void MultiLineSql_IsARawString_WithNoEscapesOrConcatenation()
    {
        const string sql = "INSERT INTO dbo.EtlRunLog (PackageName, SourceName, EventType, MessageText)\n" +
                           "VALUES (N'RBC_Demo_ETL', N'DFT_LoadCustomers', N'OnFailure',\n" +
                           "        N'Customer load failed - staging may be incomplete.');";
        var literal = ProgramEmitter.CSharpSqlLiteral(sql, Indent);

        Assert.StartsWith("\"\"\"\n", literal);
        Assert.DoesNotContain("\\n", literal);
        Assert.DoesNotContain("+", literal.Replace("N'RBC", ""));
        Assert.Equal(sql, ValueOfRawString(literal));
    }

    [Fact]
    public void LongSingleLineSql_IsARawString_NotSplitIntoPieces()
    {
        var sql = "SELECT " + string.Join(", ", Enumerable.Range(1, 40).Select(i => $"Column{i}")) + " FROM dbo.Wide";
        var literal = ProgramEmitter.CSharpSqlLiteral(sql, Indent);

        Assert.Equal(sql, ValueOfRawString(literal));
        Assert.Equal(3, literal.Split('\n').Length);
    }

    [Fact]
    public void BlankLinesAndTrailingNewline_AreKept()
    {
        const string sql = "SELECT 1;\n\n    SELECT 2;\n";
        Assert.Equal(sql, ValueOfRawString(ProgramEmitter.CSharpSqlLiteral(sql, Indent)));
    }

    [Fact]
    public void QuotesInTheSql_GetALongerDelimiter()
    {
        const string sql = "SELECT 'a\"\"\"b'\nFROM t";
        var literal = ProgramEmitter.CSharpSqlLiteral(sql, Indent);

        Assert.StartsWith("\"\"\"\"\n", literal);
        Assert.Equal(sql, ValueOfRawString(literal));
    }

    [Fact]
    public void SqlWithACarriageReturn_FallsBackToTheEscapedForm()
    {
        var literal = ProgramEmitter.CSharpSqlLiteral("SELECT 1\r\nFROM t", Indent);
        Assert.DoesNotContain("\"\"\"", literal);
        Assert.Contains("\\r\\n", literal);
    }
}
