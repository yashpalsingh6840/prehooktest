using Ssis.Extract.Codegen;
using Xunit;

namespace Ssis.Extract.Codegen.Tests;

public class ConsumedAttributeLedgerTests
{
    [Fact]
    public void Literals_IncludePropertyNamesTheReaderAndGeneratorUse()
    {
        var literals = ConsumedAttributeLedger.ReaderAndGeneratorLiterals();
        Assert.Contains("JoinType", literals);        // read by the generator
        Assert.Contains("NoMatchBehavior", literals); // read by the reader
        Assert.DoesNotContain("ThisPropertyIsNeverRead_xyz", literals);
    }

    [Fact]
    public void Markdown_ForNoFindings_SaysNone()
    {
        Assert.Contains("None.", ConsumedAttributeLedger.RenderMarkdown([]));
    }

    [Fact]
    public void Markdown_EscapesPipesAndTruncates()
    {
        var md = ConsumedAttributeLedger.RenderMarkdown(
        [
            new ConsumedAttributeLedger.Finding("P", "Microsoft.X", "Prop", 2, ["A", "B"], "a|b" + new string('x', 100)),
        ]);
        Assert.Contains(@"a\|b", md);
        Assert.Contains("...", md);
        Assert.Contains("| Microsoft.X | Prop | A, B |", md);
    }
}
