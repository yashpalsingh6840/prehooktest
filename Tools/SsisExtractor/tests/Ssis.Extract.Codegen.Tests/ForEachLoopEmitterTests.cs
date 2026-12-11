namespace Ssis.Extract.Codegen.Tests;

public class ForEachLoopEmitterTests
{
    [Fact]
    public void TranslateSqlTemplate_TranslatesTheRealFELSampleFilesExpression()
    {
        // The exact real evidenced expression from RBC_Demo_ETL's own
        // FEL_SampleFiles/SQL_LogFileName -- confirmed via a direct read of Package_Advanced.dtsx.
        const string raw = "\"INSERT INTO dbo.EtlRunLog (PackageName, SourceName, EventType, MessageText) VALUES " +
            "(N'Package_Advanced', N'FEL_SampleFiles', N'FileFound', N'\" + @[User::CurrentFile] + \"');\"";

        var result = ForEachLoopEmitter.TranslateSqlTemplate(raw, "User::CurrentFile", "currentFile");

        var ok = Assert.IsType<TranslatedOk>(result);
        WrappedText.Equal(
            "\"INSERT INTO dbo.EtlRunLog (PackageName, SourceName, EventType, MessageText) VALUES " +
            "(N'Package_Advanced', N'FEL_SampleFiles', N'FileFound', N'\" + currentFile + \"');\"",
            ok.CSharpExpression);
    }

    [Fact]
    public void TranslateSqlTemplate_DegradesToAGap_WhenTheExpressionReferencesADifferentVariable()
    {
        const string raw = "\"x\" + @[User::SomeOtherVariable]";

        var result = ForEachLoopEmitter.TranslateSqlTemplate(raw, "User::CurrentFile", "currentFile");

        var gap = Assert.IsType<NotTranslatable>(result);
        Assert.Contains("User::SomeOtherVariable", gap.Reason);
        Assert.Contains("not this loop's own mapped variable", gap.Reason);
    }

    [Fact]
    public void TranslateSqlTemplate_DegradesToAGap_ForAnUnsupportedExpressionShape()
    {
        // A function call has no representation in this deliberately narrow translator --
        // only string literals, the loop's own variable, and '+' concatenation are supported.
        const string raw = "UPPER(@[User::CurrentFile])";

        var result = ForEachLoopEmitter.TranslateSqlTemplate(raw, "User::CurrentFile", "currentFile");

        var gap = Assert.IsType<NotTranslatable>(result);
        Assert.Contains("unsupported expression shape", gap.Reason);
    }

    [Fact]
    public void TranslateSqlTemplate_ReturnsJustTheVariable_WhenTheWholeExpressionIsTheVariable()
    {
        var result = ForEachLoopEmitter.TranslateSqlTemplate("@[User::CurrentFile]", "User::CurrentFile", "currentFile");

        var ok = Assert.IsType<TranslatedOk>(result);
        Assert.Equal("currentFile", ok.CSharpExpression);
    }

    // -----------------------------------------------------------------------
    // Phase 2.7 (R7/S2) of the independent-review fix plan.
    // -----------------------------------------------------------------------

    [Fact]
    public void IsSplicedInsideAQuotedSqlLiteral_IsTrue_ForTheRealFELSampleFilesShape()
    {
        // The exact real evidenced shape: "... N'" + currentFile + "');" -- the leading string
        // literal ends with a single, unmatched quote (N'), so the variable lands INSIDE an
        // already-open SQL string literal.
        const string raw = "\"INSERT INTO dbo.SyntheticForEachFileLoopLog (FileName) VALUES (N'\" + @[User::CurrentFile] + \"');\"";

        Assert.True(ForEachLoopEmitter.IsSplicedInsideAQuotedSqlLiteral(raw, "User::CurrentFile"));
    }

    [Fact]
    public void IsSplicedInsideAQuotedSqlLiteral_IsFalse_WhenTheVariableSitsBetweenCompleteTokens()
    {
        // Every quote before the variable is already matched (0 total, even), so the variable
        // sits cleanly between two complete SQL tokens -- not inside an open literal.
        const string raw = "\"INSERT INTO dbo.Log (FileName) VALUES ('placeholder', \" + @[User::CurrentFile] + \")\"";

        Assert.False(ForEachLoopEmitter.IsSplicedInsideAQuotedSqlLiteral(raw, "User::CurrentFile"));
    }

    [Fact]
    public void IsSplicedInsideAQuotedSqlLiteral_IsFalse_WhenTheWholeExpressionIsJustTheVariable()
    {
        Assert.False(ForEachLoopEmitter.IsSplicedInsideAQuotedSqlLiteral("@[User::CurrentFile]", "User::CurrentFile"));
    }

    private const string RealSpliceRaw =
        "\"INSERT INTO dbo.EtlRunLog (PackageName, SourceName, EventType, MessageText) VALUES " +
        "(N'Package_Advanced', N'FEL_SampleFiles', N'FileFound', N'\" + @[User::CurrentFile] + \"');\"";

    [Fact]
    public void TranslateSqlStatement_PassesTheVariableAsAParameter_WhenItIsSplicedInsideAQuotedLiteral()
    {
        var result = ForEachLoopEmitter.TranslateSqlStatement(RealSpliceRaw, "User::CurrentFile", "currentFile");

        var parameterized = Assert.IsType<ParameterizedForEachSql>(result);
        Assert.Equal(
            "INSERT INTO dbo.EtlRunLog (PackageName, SourceName, EventType, MessageText) VALUES " +
            "(N'Package_Advanced', N'FEL_SampleFiles', N'FileFound', {0});",
            parameterized.SqlTemplate);
        Assert.Equal(["currentFile"], parameterized.ParameterExpressions);
        Assert.DoesNotContain("currentFile", parameterized.SqlTemplate);
    }

    [Fact]
    public void TranslateSqlStatement_EscapesTheValue_WhenTheSurroundingLiteralShapeCannotBeParameterised()
    {
        // LIKE '%' + var + '%': the literal before the variable ends in %, not a quote, so the
        // exact `'` + var + `'` shape is absent and the value is escaped instead of parameterised.
        const string raw = "\"SELECT 1 WHERE Name LIKE '%\" + @[User::CurrentFile] + \"%'\"";

        var result = ForEachLoopEmitter.TranslateSqlStatement(raw, "User::CurrentFile", "currentFile");

        var concatenated = Assert.IsType<ConcatenatedForEachSql>(result);
        Assert.Contains("currentFile.Replace(\"'\", \"''\")", concatenated.CSharpExpression);
    }

    [Fact]
    public void TranslateSqlStatement_KeepsTheVariableBare_WhenItSitsBetweenCompleteTokens()
    {
        // No quote before the variable: it is not inside a literal at all, so today's plain
        // concatenation is kept unchanged (no escape, no parameter).
        const string raw = "\"SELECT * FROM dbo.Log WHERE 1=1 \" + @[User::CurrentFile]";

        var result = ForEachLoopEmitter.TranslateSqlStatement(raw, "User::CurrentFile", "currentFile");

        var concatenated = Assert.IsType<ConcatenatedForEachSql>(result);
        Assert.DoesNotContain("Replace", concatenated.CSharpExpression);
        Assert.EndsWith("+ currentFile", concatenated.CSharpExpression);
    }

    [Fact]
    public void TranslateSqlStatement_DoublesLiteralBraces_WhenTheVariableIsParameterised()
    {
        // ExecuteSqlRawAsync treats {n} as a format placeholder whenever parameters are supplied, so
        // a literal { or } in the author's own SQL must be doubled to survive as text.
        const string raw = "\"CREATE TABLE dbo.T (id int) -- {note} N'\" + @[User::CurrentFile] + \"'\"";

        var result = ForEachLoopEmitter.TranslateSqlStatement(raw, "User::CurrentFile", "currentFile");

        var parameterized = Assert.IsType<ParameterizedForEachSql>(result);
        Assert.Equal("CREATE TABLE dbo.T (id int) -- {{note}} {0}", parameterized.SqlTemplate);
    }

    [Fact]
    public void SqlStatementBuilderEmitter_EmitsATupleWithTheFileNameAsAParameter_ForAParameterisedBody()
    {
        var translation = ForEachLoopEmitter.TranslateSqlStatement(RealSpliceRaw, "User::CurrentFile", "currentFile");

        var emitted = SqlStatementBuilderEmitter.EmitParameterized("Ssis.Test.Mapping", "FEL_Body", "FEL_Body", "currentFile", translation);

        var content = emitted.Files.Single().Content;
        Assert.Contains("public static (string Sql, object?[] Params) BuildStatement(string currentFile)", content);
        Assert.Contains("new object?[] { currentFile }", content);
        Assert.DoesNotContain("+ currentFile", content);
    }
}