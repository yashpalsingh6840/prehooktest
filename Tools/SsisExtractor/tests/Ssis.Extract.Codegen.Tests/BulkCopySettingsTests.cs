using Ssis.Extract.Model.Pipeline;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>P2.1: parsing an OLE DB Destination's FastLoadOptions into SqlBulkCopy settings.</summary>
public class BulkCopySettingsTests
{
    private static OleDbDestinationPayload Payload(string? options, int? commit = null) =>
        new() { FastLoadOptions = options, FastLoadMaxInsertCommitSize = commit };

    [Fact]
    public void EmptyOptions_TurnEveryFlagOff()
    {
        var s = BulkCopySettings.Parse(Payload(""));
        Assert.False(s.TableLock);
        Assert.False(s.CheckConstraints);
        Assert.False(s.FireTriggers);
        Assert.Equal(0, s.BatchSize);
        Assert.Empty(s.IgnoredTokens);
    }

    [Fact]
    public void Tablock_SetsOnlyTableLock()
    {
        var s = BulkCopySettings.Parse(Payload("TABLOCK"));
        Assert.True(s.TableLock);
        Assert.False(s.CheckConstraints);
    }

    [Fact]
    public void TablockAndCheckConstraints_SetBoth()
    {
        var s = BulkCopySettings.Parse(Payload("TABLOCK,CHECK_CONSTRAINTS"));
        Assert.True(s.TableLock);
        Assert.True(s.CheckConstraints);
    }

    [Fact]
    public void TokensAreTrimmedAndCaseInsensitive()
    {
        var s = BulkCopySettings.Parse(Payload(" tablock , fire_triggers "));
        Assert.True(s.TableLock);
        Assert.True(s.FireTriggers);
        Assert.Empty(s.IgnoredTokens);
    }

    [Fact]
    public void RowsPerBatch_IsAcceptedSilently()
    {
        var s = BulkCopySettings.Parse(Payload("ROWS_PER_BATCH = 5000"));
        Assert.Empty(s.IgnoredTokens);
    }

    [Fact]
    public void UnknownToken_IsReportedAsIgnored()
    {
        var s = BulkCopySettings.Parse(Payload("KILOBYTES_PER_BATCH=10"));
        Assert.Equal(["KILOBYTES_PER_BATCH=10"], s.IgnoredTokens);
    }

    [Fact]
    public void MaxCommitSizeOfIntMaxValue_MeansSingleBatch()
    {
        Assert.Equal(0, BulkCopySettings.Parse(Payload("", int.MaxValue)).BatchSize);
    }

    [Fact]
    public void FiniteMaxCommitSize_BecomesBatchSize()
    {
        Assert.Equal(1000, BulkCopySettings.Parse(Payload("", 1000)).BatchSize);
    }

    [Fact]
    public void NullPayload_TurnsEverythingOff()
    {
        var s = BulkCopySettings.Parse(null);
        Assert.False(s.TableLock);
        Assert.False(s.CheckConstraints);
        Assert.False(s.FireTriggers);
        Assert.False(s.KeepIdentity);
        Assert.False(s.KeepNulls);
        Assert.Equal(0, s.BatchSize);
        Assert.Empty(s.IgnoredTokens);
    }
}
