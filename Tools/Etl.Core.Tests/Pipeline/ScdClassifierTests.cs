using Etl.Core.Abstractions;
using Etl.Core.Pipeline;

namespace Etl.Core.Tests.Pipeline;

/// <summary>
/// Pins every measured <c>Microsoft.SCD</c> classification rule independently of any database or
/// SSIS involvement -- mirroring <c>MergeJoinRowSourceTests</c>' own precedent of proving a pure
/// routing/join algorithm with plain unit tests. See <see cref="ScdClassifier"/>'s own doc comment
/// for the real dtexec evidence each of these rules was measured against; nothing here is guessed.
/// </summary>
public class ScdClassifierTests
{
    private static ScdClassifier MakeClassifier(bool failOnFixedAttributeChange = false, bool updateChangingAttributeHistory = false) =>
        new([ScdColumnRole.Changing, ScdColumnRole.Historical, ScdColumnRole.Fixed],
            failOnFixedAttributeChange, updateChangingAttributeHistory);

    private static readonly object?[] Reference = ["Fahmy", "Analyst", "Aziz"];

    [Fact]
    public void Classify_RoutesToNew_WhenNoReferenceRowExists()
    {
        var classifier = MakeClassifier();

        var routing = classifier.Classify(["Fahmy", "Analyst", "Aziz"], reference: null, "103");

        Assert.Equal(ScdRouting.New, routing);
    }

    [Fact]
    public void Classify_RoutesToUnchanged_WhenNothingDiffers()
    {
        var classifier = MakeClassifier();

        var routing = classifier.Classify(["Fahmy", "Analyst", "Aziz"], Reference, "100");

        Assert.Equal(ScdRouting.Unchanged, routing);
    }

    [Fact]
    public void Classify_RoutesToHistorical_WhenOnlyAHistoricalColumnChanges()
    {
        var classifier = MakeClassifier();

        var routing = classifier.Classify(["Fahmy", "Manager", "Aziz"], Reference, "101");

        Assert.Equal(ScdRouting.HistoricalAttributeInserts, routing);
    }

    [Fact]
    public void Classify_RoutesToFixed_WhenOnlyAFixedColumnChanges()
    {
        var classifier = MakeClassifier();

        var routing = classifier.Classify(["Fahmy", "Analyst", "Ibrahim"], Reference, "102");

        Assert.Equal(ScdRouting.FixedAttribute, routing);
    }

    [Fact]
    public void Classify_RoutesToChanging_WhenOnlyAChangingColumnChanges()
    {
        var classifier = MakeClassifier();

        var routing = classifier.Classify(["Ali", "Analyst", "Aziz"], Reference, "104");

        Assert.Equal(ScdRouting.ChangingAttributeUpdates, routing);
    }

    [Fact]
    public void Classify_RoutesToHistoricalOnly_WhenBothHistoricalAndChangingChange_AndUpdateChangingAttributeHistoryIsOff()
    {
        var classifier = MakeClassifier(updateChangingAttributeHistory: false);

        var routing = classifier.Classify(["Ali", "Manager", "Aziz"], Reference, "105");

        Assert.Equal(ScdRouting.HistoricalAttributeInserts, routing);
        Assert.False(routing.HasFlag(ScdRouting.ChangingAttributeUpdates));
    }

    [Fact]
    public void Classify_RoutesToBothHistoricalAndChanging_WhenBothChange_AndUpdateChangingAttributeHistoryIsOn()
    {
        var classifier = MakeClassifier(updateChangingAttributeHistory: true);

        var routing = classifier.Classify(["Ali", "Manager", "Aziz"], Reference, "105");

        Assert.Equal(ScdRouting.HistoricalAttributeInserts | ScdRouting.ChangingAttributeUpdates, routing);
    }

    [Fact]
    public void Classify_RoutesToFixedOnly_WhenFixedAndHistoricalBothChange()
    {
        var classifier = MakeClassifier();

        var routing = classifier.Classify(["Fahmy", "Manager", "Ibrahim"], Reference, "107");

        Assert.Equal(ScdRouting.FixedAttribute, routing);
    }

    [Fact]
    public void Classify_RoutesToFixedOnly_WhenFixedAndChangingBothChange()
    {
        var classifier = MakeClassifier();

        var routing = classifier.Classify(["Ali", "Analyst", "Ibrahim"], Reference, "108");

        Assert.Equal(ScdRouting.FixedAttribute, routing);
    }

    [Fact]
    public void Classify_Throws_WhenAFixedAttributeChanges_AndFailOnFixedAttributeChangeIsSet()
    {
        var classifier = MakeClassifier(failOnFixedAttributeChange: true);

        var ex = Assert.Throws<ScdFixedAttributeChangeException>(() =>
            classifier.Classify(["Fahmy", "Analyst", "Ibrahim"], Reference, "102"));

        Assert.Equal("102", ex.BusinessKeyDescription);
    }

    [Fact]
    public void Classify_DoesNotThrow_ForANonFixedChange_EvenWhenFailOnFixedAttributeChangeIsSet()
    {
        var classifier = MakeClassifier(failOnFixedAttributeChange: true);

        var routing = classifier.Classify(["Ali", "Analyst", "Aziz"], Reference, "104");

        Assert.Equal(ScdRouting.ChangingAttributeUpdates, routing);
    }

    [Fact]
    public void Classify_TreatsACaseOnlyDifference_OnAChangingColumn_AsAGenuineChange()
    {
        // Measured: SSIS compares ordinally, not with SQL Server's own case-insensitive default
        // collation -- a rewrite pushing this into a SQL MERGE would silently miss this row.
        // Both this and the trailing-space case below are measured against a single CHANGING
        // column (see ScdClassifier's own doc comment: EmpId 109/110 both route to Changing
        // Attribute Updates Output), not the 3-attribute Reference this file's other tests share.
        var classifier = new ScdClassifier([ScdColumnRole.Changing], failOnFixedAttributeChange: false, updateChangingAttributeHistory: false);

        var routing = classifier.Classify(["FAHMY"], ["Fahmy"], "109");

        Assert.Equal(ScdRouting.ChangingAttributeUpdates, routing);
    }

    [Fact]
    public void Classify_TreatsATrailingSpaceOnlyDifference_OnAChangingColumn_AsAGenuineChange()
    {
        // Measured: SQL Server's default collation is also trailing-space-insensitive; SSIS's own
        // buffer comparison is not.
        var classifier = new ScdClassifier([ScdColumnRole.Changing], failOnFixedAttributeChange: false, updateChangingAttributeHistory: false);

        var routing = classifier.Classify(["Aziz "], ["Aziz"], "110");

        Assert.Equal(ScdRouting.ChangingAttributeUpdates, routing);
    }

    [Fact]
    public void Classify_TreatsNullEqualsNull_AsUnchanged()
    {
        var classifier = new ScdClassifier([ScdColumnRole.Changing], failOnFixedAttributeChange: false, updateChangingAttributeHistory: false);

        var routing = classifier.Classify([null], [null], "200");

        Assert.Equal(ScdRouting.Unchanged, routing);
    }

    [Fact]
    public void Classify_TreatsNullVersusAValue_AsAChange()
    {
        var classifier = new ScdClassifier([ScdColumnRole.Changing], failOnFixedAttributeChange: false, updateChangingAttributeHistory: false);

        var routing = classifier.Classify(["Ali"], [null], "201");

        Assert.Equal(ScdRouting.ChangingAttributeUpdates, routing);
    }

    [Fact]
    public void Constructor_Throws_WhenAttributeRolesIncludesTheBusinessKey()
    {
        Assert.Throws<ArgumentException>(() =>
            new ScdClassifier([ScdColumnRole.BusinessKey], failOnFixedAttributeChange: false, updateChangingAttributeHistory: false));
    }

    [Fact]
    public void Classify_Throws_WhenIncomingAttributeCountDoesNotMatch()
    {
        var classifier = MakeClassifier();

        Assert.Throws<ArgumentException>(() => classifier.Classify(["only-one"], Reference, "300"));
    }

    [Fact]
    public void Classify_Throws_WhenReferenceAttributeCountDoesNotMatch()
    {
        var classifier = MakeClassifier();

        Assert.Throws<ArgumentException>(() =>
            classifier.Classify(["Fahmy", "Analyst", "Aziz"], ["only-one"], "301"));
    }
}
