using Etl.Core.Abstractions;

namespace Etl.Core.Tests.Abstractions;

/// <summary>
/// PackageVariables exists for one evidenced reason: a ported SSIS Script Task reading a variable
/// a DIFFERENT ported Script Task wrote (RBC_Demo_ETL's Package does exactly this with
/// User::BatchStartTime). The behaviour worth pinning is what happens when a read does NOT line up
/// with the write -- loose typing is where a cross-task hand-off actually goes wrong.
/// </summary>
public class PackageVariablesTests
{
    [Fact]
    public void Set_ThenGet_RoundTripsTheValue_UnderItsFullSsisName()
    {
        var variables = new PackageVariables();

        variables.Set("User::BatchStartTime", "2026-08-31T10:00:00.0000000+01:00");

        Assert.Equal("2026-08-31T10:00:00.0000000+01:00", variables.Get<string>("User::BatchStartTime"));
        Assert.True(variables.Contains("User::BatchStartTime"));
        Assert.Contains("User::BatchStartTime", variables.Names);
    }

    [Fact]
    public void Get_ReturnsTheFallback_ForAnUnsetVariable()
    {
        var variables = new PackageVariables();

        Assert.Null(variables.Get<string>("User::Missing"));
        Assert.Equal(-1, variables.Get("User::Missing", -1));
        Assert.False(variables.Contains("User::Missing"));
    }

    [Fact]
    public void Get_ReturnsTheFallback_OnATypeMismatch_RatherThanThrowing()
    {
        // The realistic failure: one task stores a formatted string, another reads it as the value
        // it represents. Returning the fallback keeps the reading task's own tolerance intact --
        // the real VB task this models does exactly that via DateTime.TryParse -- where throwing
        // would turn a soft mismatch into a failed run.
        var variables = new PackageVariables();
        variables.Set("User::RowsLoaded", "42");

        Assert.Equal(0, variables.Get<int>("User::RowsLoaded"));
        Assert.Equal("42", variables.Get<string>("User::RowsLoaded"));
    }

    [Fact]
    public void TryGet_DistinguishesAMissingVariable_FromOneSetToTheFallbackValue()
    {
        // Get<int> alone cannot tell "never set" from "set to 0", which matters when a port has to
        // decide whether an upstream task ran at all.
        var variables = new PackageVariables();
        variables.Set("User::RowsLoaded", 0);

        Assert.True(variables.TryGet<int>("User::RowsLoaded", out var rows));
        Assert.Equal(0, rows);
        Assert.False(variables.TryGet<int>("User::NeverSet", out _));
        Assert.False(variables.TryGet<int>("User::RowsLoaded".ToLowerInvariant(), out _)); // names are case-sensitive, as SSIS's are
    }

    [Fact]
    public void Set_OverwritesSilently_AsSsisDoes()
    {
        var variables = new PackageVariables();

        variables.Set("User::Marker", "first");
        variables.Set("User::Marker", "second");

        Assert.Equal("second", variables.Get<string>("User::Marker"));
        Assert.Single(variables.Names);
    }

    [Fact]
    public void Contains_IsTrue_ForAVariableSetToNull()
    {
        // "set to null" and "never set" are different facts; a port checking Contains must see the
        // first as present, or an explicit null written by one task reads as a missing hand-off.
        var variables = new PackageVariables();
        variables.Set("User::Marker", null);

        Assert.True(variables.Contains("User::Marker"));
        Assert.Null(variables.Get<string>("User::Marker"));
        Assert.False(variables.TryGet<string>("User::Marker", out _));
    }
}
