using Ssis.Extract.Codegen;
using Xunit;

namespace Ssis.Extract.Codegen.Tests;

public class CodeWriterCallWithArgsTests
{
    [Fact]
    public void CallWithArgs_WritesOneLine_WhenItFitsWithinTheLimit()
    {
        var w = new CodeWriter();
        w.CallWithArgs("var step = new Thing", ["\"A\"", "source"], ";");

        Assert.Equal(["var step = new Thing(\"A\", source);"], w.Lines);
    }

    [Fact]
    public void CallWithArgs_BreaksOneArgumentPerLine_WhenThePrefixPlusArgsExceedsTheLimit()
    {
        var w = new CodeWriter();
        var long40 = new string('x', 100);
        w.CallWithArgs("var step = new DataFlowStep<A, B>", [long40, "source", "sink"], ";");

        Assert.Equal(
            [
                "var step = new DataFlowStep<A, B>(",
                "    " + long40 + ",",
                "    source,",
                "    sink",
                ");",
            ],
            w.Lines);
    }

    [Fact]
    public void CallWithArgs_MeasuresTheLimitIncludingTheCurrentIndent()
    {
        // "call(" + 50 + ", " + 50 + ")" + ";" = 109 characters on one line.
        var args = new[] { new string('y', 50), new string('z', 50) };

        var atTwoIndents = new CodeWriter(); // 8 + 109 = 117 <= 120 -> one line
        atTwoIndents.Indent();
        atTwoIndents.Indent();
        atTwoIndents.CallWithArgs("call", args, ";");
        Assert.Single(atTwoIndents.Lines);

        var atThreeIndents = new CodeWriter(); // 12 + 109 = 121 > 120 -> broken
        atThreeIndents.Indent();
        atThreeIndents.Indent();
        atThreeIndents.Indent();
        atThreeIndents.CallWithArgs("call", args, ";");
        Assert.Equal(4, atThreeIndents.Lines.Count);
    }
    [Fact]
    public void CallWithArgs_KeepsAMultiLineArgumentsRelativeIndentation()
    {
        var w = new CodeWriter();
        w.CallWithArgs("var step = new X", ["\"A\"", "[\n    one,\n    two\n]"], ";");

        Assert.Equal(
            [
                "var step = new X(",
                "    \"A\",",
                "    [",
                "        one,",
                "        two",
                "    ]",
                ");",
            ],
            w.Lines);
    }
}
