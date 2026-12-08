using Etl.Core.Ssis;

namespace Etl.Core.Tests.Ssis;

public class WidthGuardTests
{
    [Fact]
    public void Wstr_ReturnsValue_WhenWithinDeclaredWidth()
    {
        var result = WidthGuard.Wstr("ABC", 3, "Col", rowNumber: 1);

        Assert.Equal("ABC", result);
    }

    [Fact]
    public void Wstr_Throws_WhenValueExceedsDeclaredWidth()
    {
        var ex = Assert.Throws<SsisTruncationException>(() => WidthGuard.Wstr("ABCD", 3, "EmployeeKey", rowNumber: 7));

        Assert.Equal("EmployeeKey", ex.ColumnName);
        Assert.Equal(3, ex.DeclaredWidth);
        Assert.Equal(4, ex.ActualLength);
        Assert.Equal(7, ex.RowNumber);
    }

    [Fact]
    public void Wstr_DoesNotTruncate_ItErrorsInstead()
    {
        // The whole point of WidthGuard: SSIS's errorRowDisposition/truncationRowDisposition are
        // both FailComponent, so an overflowing value must never come back shortened.
        var ex = Assert.Throws<SsisTruncationException>(() => WidthGuard.Wstr("TOOLONG", 3, "Col", rowNumber: 1));

        Assert.Contains("TOOLONG", ex.Message);
    }
}
