using System.Text.RegularExpressions;
using Ssis.Extract.Model.Pipeline;

namespace Ssis.Extract.Codegen;

/// <summary>P2.2b (D10b): whether a destination can be rerun after a failed run without duplicating
/// data. <see cref="Safe"/> means the destination is truncated, deleted, compared against, or
/// overwritten on every run; <see cref="Unsafe"/> means a rerun appends again.</summary>
public enum RerunVerdict
{
    Safe,
    Unsafe,
}

/// <summary>One destination's rerun verdict and the reason for it. <paramref name="Target"/> is the
/// table (bracket form) or file connection the destination writes to, for display.</summary>
public sealed record DestinationRerunSafety(string DestinationName, string Target, RerunVerdict Verdict, string Reason);

/// <summary>
/// P2.2b (D10b): decides, per SQL/Flat File destination, whether a rerun is safe. Used by
/// <see cref="PackagePlanner"/> to demote a <c>PerTask</c> package to <c>WholePackage</c> when any
/// destination is unsafe. Append-only destinations keep SSIS semantics on purpose (user decision,
/// 2026-12-06): they are reported as Unsafe, never deduplicated.
/// </summary>
internal static class RerunSafety
{
    private static readonly Regex StatementSeparator = new(@"(?im)^\s*GO\s*$|;", RegexOptions.Compiled);
    // TRUNCATE is matched per line: T-SQL control flow (BEGIN TRY ... TRUNCATE) puts it on its own line inside a
    // segment with no ";" before it. Matched in any line of a segment, never as a substring of a longer statement.
    private static readonly Regex TruncateLine = new(@"(?im)^[ \t]*TRUNCATE[ \t]+TABLE[ \t]+(\S+)[ \t]*$", RegexOptions.Compiled);
    private static readonly Regex DeleteStatement = new(@"^DELETE\s+(?:FROM\s+)?(\S+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>"[dbo].[X]" / "dbo.X" / "X" -> "dbo.x" (schema defaults to dbo; quotes stripped;
    /// lower-cased so comparisons are case-insensitive). Null for an empty name.</summary>
    internal static string? NormalizeTable(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var cleaned = raw.Replace("[", "", StringComparison.Ordinal)
            .Replace("]", "", StringComparison.Ordinal)
            .Replace("\"", "", StringComparison.Ordinal)
            .Trim();
        var parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        var table = parts[^1];
        var schema = parts.Length >= 2 ? parts[^2] : "dbo";
        return $"{schema}.{table}".ToLowerInvariant();
    }

    /// <summary>The normalized tables fully reset by this SQL text: a whole-table
    /// <c>TRUNCATE TABLE x</c> or an unfiltered <c>DELETE [FROM] x</c>. Statements are split on
    /// ';' and GO lines. A DELETE with any WHERE clause resets nothing.</summary>
    internal static IReadOnlySet<string> ResetTables(string sql)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var segment in StatementSeparator.Split(sql ?? string.Empty))
        {
            foreach (Match truncate in TruncateLine.Matches(segment))
                AddIfResolved(result, truncate.Groups[1].Value);

            // DELETE must span the whole statement, so a WHERE on a later line still disqualifies it.
            var delete = DeleteStatement.Match(segment.Trim());
            if (delete.Success) AddIfResolved(result, delete.Groups[1].Value);
        }
        return result;
    }

    private static void AddIfResolved(HashSet<string> result, string rawName)
    {
        var name = NormalizeTable(rawName);
        if (name is not null) result.Add(name);
    }

    /// <summary>Classifies every destination of every step in execution order. A reset seen earlier in
    /// the walk makes a later destination of the same table Safe.</summary>
    internal static List<DestinationRerunSafety> Analyze(IReadOnlyList<PackageStep> steps)
    {
        var results = new List<DestinationRerunSafety>();
        // Normalized table -> the task that resets it, first one wins (execution order).
        var resetBy = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var step in steps)
        {
            switch (step)
            {
                case SqlStep sql:
                    foreach (var table in ResetTables(sql.Sql)) resetBy.TryAdd(table, sql.TaskName);
                    break;
                case FlowStep flowStep:
                    AnalyzeFlow(flowStep.Flow, resetBy, insideLoop: false, results);
                    break;
                case ForEachDataFlowLoopStep loop:
                    AnalyzeFlow(loop.Loop.Flow, resetBy, insideLoop: true, results);
                    break;
                case ForLoopStep loop:
                    AnalyzeFlow(loop.Loop.Flow, resetBy, insideLoop: true, results);
                    break;
            }
        }
        return results;
    }

    private static void AnalyzeFlow(
        DataFlowPlan flow, Dictionary<string, string> resetBy, bool insideLoop, List<DestinationRerunSafety> results)
    {
        if (flow.OleDbCommand is not null)
        {
            // A per-row command: its rerun effect is unknown, so it is never treated as Safe.
            results.Add(new DestinationRerunSafety(
                flow.OleDbCommand.Component.Name, "(OLE DB Command)", RerunVerdict.Unsafe,
                "per-row command; rerun effect unknown"));
            return;
        }

        foreach (var destination in DestinationsOf(flow))
            results.Add(Classify(flow, destination, resetBy, insideLoop));
    }

    /// <summary>Every destination component this flow writes to, de-duplicated by RefId, in a fixed
    /// order: primary (or every live branch), then the error-redirect destinations.</summary>
    private static IEnumerable<PipelineComponentSpec> DestinationsOf(DataFlowPlan flow)
    {
        var all = new List<PipelineComponentSpec?>();

        if (flow.Scd is not null)
            all.AddRange(flow.Scd.LiveBranches().Select(b => b.Branch.Destination));
        else if (flow.ConditionalSplit is not null)
            all.AddRange(flow.ConditionalSplit.Branches.Where(b => !b.Discarded).Select(b => b.Destination));
        else if (flow.Multicast is not null)
            all.AddRange(flow.Multicast.Branches.Where(b => !b.Discarded).Select(b => b.Destination));
        else if (flow.PctSampling is not null)
        {
            all.Add(flow.PctSampling.Sampled.Destination);
            all.Add(flow.PctSampling.NotSampled.Destination);
        }
        else
            all.Add(flow.DestinationComponent);

        if (flow.ErrorRedirect is not null) all.Add(flow.ErrorRedirect.ErrorDestinationComponent);
        if (flow.FlatFileErrorOutput is not null) all.Add(flow.FlatFileErrorOutput.ErrorDestination);

        return all.Where(d => d is not null).Select(d => d!).DistinctBy(d => d.RefId);
    }

    private static DestinationRerunSafety Classify(
        DataFlowPlan flow, PipelineComponentSpec destination, Dictionary<string, string> resetBy, bool insideLoop)
    {
        if (flow.Scd is not null)
            return Safe(destination, TargetOf(destination), "SCD compares against the dimension");

        if (destination.ComponentClassId == "Microsoft.FlatFileDestination")
        {
            return destination.FlatFileDestination?.Overwrite == true
                ? Safe(destination, TargetOf(destination), "flat file with overwrite on")
                : Unsafe(destination, TargetOf(destination), "appends to the file");
        }

        var table = NormalizeTable(DestinationInfo.TableName(destination));
        if (table is null)
            return Unsafe(destination, TargetOf(destination), "destination table could not be resolved, so its rerun behaviour is unknown");

        if (resetBy.TryGetValue(table, out var resetTask))
            return Safe(destination, TargetOf(destination), $"truncated by '{resetTask}' earlier in this package");

        if (insideLoop)
            return Unsafe(destination, TargetOf(destination),
                "inside a ForEach/For loop body and not truncated before the loop; appends on every iteration");

        if (LookupInsertsIntoItsOwnTarget(flow, destination, table))
            return Safe(destination, TargetOf(destination), "insert-if-new Lookup against its own target table");

        return Unsafe(destination, TargetOf(destination), "appends without truncating");
    }

    /// <summary>True when the destination is fed directly by the Lookup's no-match output AND the
    /// Lookup's own SQL text names the destination table -- the classic insert-if-new dimension
    /// pattern.</summary>
    private static bool LookupInsertsIntoItsOwnTarget(DataFlowPlan flow, PipelineComponentSpec destination, string table)
    {
        var lookup = flow.Lookup;
        var payload = lookup?.Lookup;
        if (lookup is null || payload?.NoMatchOutputName is null) return false;

        var noMatch = lookup.Outputs.FirstOrDefault(o => o.Name == payload.NoMatchOutputName);
        if (noMatch is null) return false;

        var destinationInputIds = destination.Inputs.Select(i => i.RefId).ToHashSet(StringComparer.Ordinal);
        var routedHere = flow.Pipeline.Paths.Any(p => p.StartId == noMatch.RefId && destinationInputIds.Contains(p.EndId));
        if (!routedHere) return false;

        var bare = table.Split('.')[^1];
        var cleaned = (payload.SqlCommand ?? string.Empty)
            .Replace("[", "", StringComparison.Ordinal)
            .Replace("]", "", StringComparison.Ordinal)
            .Replace("\"", "", StringComparison.Ordinal);
        return cleaned.Contains(table, StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(cleaned, $@"\b{Regex.Escape(bare)}\b", RegexOptions.IgnoreCase);
    }

    private static string TargetOf(PipelineComponentSpec destination) =>
        DestinationInfo.TableName(destination) ?? destination.Name;

    private static DestinationRerunSafety Safe(PipelineComponentSpec destination, string target, string reason) =>
        new(destination.Name, target, RerunVerdict.Safe, reason);

    private static DestinationRerunSafety Unsafe(PipelineComponentSpec destination, string target, string reason) =>
        new(destination.Name, target, RerunVerdict.Unsafe, reason);
}
