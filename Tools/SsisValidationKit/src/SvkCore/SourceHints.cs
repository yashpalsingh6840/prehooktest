namespace Svk.Core;

/// <summary>
/// What the rest of a data flow needs from one source's sample values, derived from the flow's
/// own components (Phase 7.5 of the independent-review fix plan). Without this, svk fills every
/// column with random letters, so a Data Conversion to a number/date parses nothing and a
/// Conditional Split's cases are never reached.
/// </summary>
public sealed class SourceHints
{
    /// <summary>Source column name to the Data Conversion target type (e.g. <c>i4</c>,
    /// <c>dbdate</c>) it is converted to downstream, so the synthesized text actually parses
    /// (with a deliberate share of unparseable rows, see <see cref="SampleDataBias"/>).</summary>
    public Dictionary<string, string> ParseAs { get; } = new(StringComparer.Ordinal);

    /// <summary>Source column name to values harvested from the literals of a downstream
    /// Conditional Split case (an equality literal, either side of a numeric boundary), so rows
    /// reach every output. Strings and doubles only.</summary>
    public Dictionary<string, List<object>> Preferred { get; } = new(StringComparer.Ordinal);

    public void AddPreferred(string column, object value)
    {
        if (!Preferred.TryGetValue(column, out var list)) Preferred[column] = list = [];
        if (!list.Contains(value)) list.Add(value);
    }
}

/// <summary>One name referenced by a split expression: the alias as the split sees it, the
/// source column it traces back to, and the Data Conversion target type it passes through
/// (null when it is a plain passthrough).</summary>
public sealed record SplitReference(string Alias, string SourceColumn, string? ParseAs);

/// <summary>A Conditional Split to check after the sample rows exist: how many rows reach each
/// of its outputs. <see cref="Evaluable"/> is false when a referenced name could not be traced
/// to one single source (a Derived Column output, a multi-source flow), in which case the report
/// says so instead of guessing.</summary>
public sealed record SplitProbe(
    string ComponentName,
    string SourceComponentName,
    string DefaultOutputName,
    IReadOnlyList<(string Output, string Expression)> Cases,
    IReadOnlyList<SplitReference> References,
    bool Evaluable);

/// <summary>The two source columns a Merge Join (via its Sorts) joins on. Both sides draw from
/// one shared key pool so some keys match and some deliberately do not on each side.</summary>
public sealed record JoinKeyPair(string JoinComponentName, string LeftSource, string LeftColumn, string RightSource, string RightColumn);
