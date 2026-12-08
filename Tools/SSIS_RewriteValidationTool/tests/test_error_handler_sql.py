from ssis_validator.codegen.csharp_sql import extract

_SRC = '''
class P {
    void Run() {
        try {
            await uow.ExecuteSqlWithoutTransactionAsync(
                "INSERT INTO dbo.Log (A, B) VALUES "
                    + "(N'x', N'y');",
                CancellationToken.None
            );
            handlersRun.Add("SQL_LogOnError");
        } catch { }
    }
}
'''


def test_multiline_concatenated_failure_handler_sql_is_extracted(tmp_path):
    (tmp_path / "P.cs").write_text(_SRC, encoding="utf-8")
    items = [i for i in extract(tmp_path).sql_items if i.shape == "ErrorHandlerSql"]
    assert [i.object_name for i in items] == ["SQL_LogOnError"]
    assert items[0].sql_text == "INSERT INTO dbo.Log (A, B) VALUES (N'x', N'y');"
