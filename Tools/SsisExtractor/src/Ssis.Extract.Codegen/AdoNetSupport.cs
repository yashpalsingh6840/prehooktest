using Ssis.Extract.Model.Pipeline;

namespace Ssis.Extract.Codegen;

/// <summary>
/// Normalizes an OLE DB or ADO NET Destination/Source's own connection/table-name/fast-load
/// facts into one shape, so the rest of codegen (TryResolveEntityName, DbContextEmitter,
/// BuildSqlFlowSource, the fast-load gate) doesn't need to know which SSIS UI component
/// produced them -- an ADO NET Destination/Source is discriminated by
/// <see cref="PipelineComponentSpec.AdoNetDestination"/>/<see cref="PipelineComponentSpec.AdoNetSource"/>
/// being populated, not <see cref="PipelineComponentSpec.ComponentClassId"/> (that stays the
/// generic "Microsoft.ManagedComponentHost" -- see AdoNetDestinationPayload's own doc comment).
/// Added 2026-08-27 testing this tool against a real third-party portfolio
/// (SSIS_From_Sandeep's Package_Exports.dtsx, DFT_AdoNetRoundTrip).
/// </summary>
internal static class DestinationInfo
{
    public static string? ConnectionName(PipelineComponentSpec dest) =>
        dest.OleDbDestination?.ConnectionName ?? dest.AdoNetDestination?.ConnectionName;

    /// <summary>Bracket form ("[dbo].[Table]") regardless of which UI component produced it --
    /// an ADO NET Destination's own TableOrViewName is double-quoted ("dbo"."Table"),
    /// normalized here once so every existing OpenRowset-format parser (TryResolveEntityName,
    /// DbContextEmitter.ParseOpenRowset) keeps working unchanged.</summary>
    public static string? TableName(PipelineComponentSpec dest) =>
        dest.OleDbDestination?.OpenRowset ?? AdoNetSupport.NormalizeTableName(dest.AdoNetDestination?.TableOrViewName);

    /// <summary>An ADO NET Destination has no FastLoadMaxInsertCommitSize/FastLoadOptions --
    /// its own UseBulkInsertWhenPossible plays the equivalent role (observed true on the one
    /// real evidenced instance).</summary>
    public static bool IsFastLoadConfigured(PipelineComponentSpec dest) =>
        dest.OleDbDestination?.FastLoadMaxInsertCommitSize is not null
        || dest.OleDbDestination?.FastLoadOptions is not null
        || dest.AdoNetDestination?.UseBulkInsertWhenPossible == true;
}

internal static class SourceInfo
{
    /// <summary>True when this component is a SQL-based source of EITHER kind -- the one
    /// check PackagePlanner needs to decide whether a Data Flow Task has a wireable source at
    /// all, without caring which kind until BuildSqlFlowSource does.</summary>
    public static bool IsSqlSource(PipelineComponentSpec component) =>
        component.OleDbSource is not null || component.AdoNetSource is not null;

    public static string? ConnectionName(PipelineComponentSpec source) =>
        source.OleDbSource?.ConnectionName ?? source.AdoNetSource?.ConnectionName;

    /// <summary>A Script Component used as a SOURCE: it has no input at all and produces rows
    /// from its own script (the "Footer Row" of an export package, say). Its logic is a Tier-2
    /// seam, never translated. ALSO true for a <see cref="IsPortableUnknownSource"/> -- an
    /// unrecognized (typically third-party) source with no script at all: the identical
    /// partial-method seam shape, so every flow shape that already handles a script source handles
    /// it unchanged. <see cref="ScriptSourceEmitter"/> tells the two apart (gap kind and wording)
    /// by <c>ScriptComponent is null</c>.</summary>
    public static bool IsScriptSource(PipelineComponentSpec component) =>
        (component.ScriptComponent is not null && component.Inputs.Count == 0)
        || IsPortableUnknownSource(component);

    /// <summary>
    /// A component this tool does not recognize at all (not a modelled transform, not a known
    /// source/destination/pass-through, not a Script Component) that has NO input and at least one
    /// typed non-error output column -- e.g. a ZappySys JSON source or an Attunity CDC source. Its
    /// row shape is fully known from the extracted metadata; only its behaviour is not, which is
    /// exactly what a <c>ComponentPort</c> seam asks an AI to supply (UNVERIFIED -- no source exists
    /// to port). A component with an input, or with no typed output column, is deliberately NOT
    /// portable here and keeps its ordinary gap.
    /// </summary>
    /// <summary>
    /// The transform counterpart of <see cref="IsPortableUnknownSource"/>: an unrecognized
    /// component with exactly one input and exactly one non-error output that is SYNCHRONOUS (its
    /// output rides the input buffer, so every input column passes through and the component only
    /// adds/rewrites a few). That is precisely the shape the existing Script Component column seam
    /// already handles -- one 1:1 result record per row for the columns the destination needs --
    /// so it is routed through the same mechanism as a <c>ComponentPort</c> (unverified: no source
    /// exists). Asynchronous components (row-count-changing, e.g. Unpivot) and multi-output ones are
    /// deliberately NOT portable here and keep their ordinary gap.
    /// </summary>
    public static bool IsPortableUnknownTransform(PipelineComponentSpec component) =>
        component.ScriptComponent is null
        && component.Inputs.Count == 1
        && !TransformEmitter.IsRecognizedBeforePorts(component)
        && !PackagePlanner.ModelledTransformComponentClassIds.Contains(component.ComponentClassId)
        && component.Outputs.Count(o => o.IsErrorOut != true) == 1
        && component.Outputs.First(o => o.IsErrorOut != true).SynchronousInputId is not null;

    public static bool IsPortableUnknownSource(PipelineComponentSpec component) =>
        component.ScriptComponent is null
        && component.Inputs.Count == 0
        && !TransformEmitter.IsRecognizedBeforePorts(component)
        && !PackagePlanner.ModelledTransformComponentClassIds.Contains(component.ComponentClassId)
        && component.Outputs.Any(o => o.IsErrorOut != true && o.Columns.Any(c => c.DataType is not null));
}

internal static class AdoNetSupport
{
    /// <summary>Every spelling of an ADO NET table name -> "[schema].[table]": bare <c>T</c>
    /// (schema defaults to dbo -- an ASSUMPTION, SQL Server's own default schema for most logins, stated
    /// here rather than hidden), <c>schema.T</c>, <c>[schema].[T]</c> and the confirmed real
    /// double-quoted <c>"dbo"."CustomerExportLog"</c> (RBC_Demo_ETL's ADO_DST_ExportLog); parts may mix
    /// quoting styles. Null for an empty part or a 3+ part (cross-database) name -- never a guess.</summary>
    public static string? NormalizeTableName(string? tableOrViewName)
    {
        if (string.IsNullOrWhiteSpace(tableOrViewName)) return null;

        var parts = new List<string>();
        var current = new System.Text.StringBuilder();
        char? closer = null;
        foreach (var c in tableOrViewName.Trim())
        {
            if (closer is { } cl)
            {
                if (c == cl) closer = null; else current.Append(c);
            }
            else if (c == '[') closer = ']';
            else if (c == '"') closer = '"';
            else if (c == '.') { parts.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }
        if (closer is not null) return null; // unterminated quote/bracket
        parts.Add(current.ToString());

        if (parts.Any(p => p.Trim().Length == 0)) return null;
        return parts.Count switch
        {
            1 => $"[dbo].[{parts[0].Trim()}]",
            2 => $"[{parts[0].Trim()}].[{parts[1].Trim()}]",
            _ => null,
        };
    }
}
