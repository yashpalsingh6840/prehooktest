using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Pipeline;

namespace Svk.Core;

/// <summary>
/// Traces columns and components through one data flow: which source a transform's input
/// ultimately comes from, and which source column a renamed (Data Conversion) column really is.
/// Walks <see cref="PipelineSpec.Paths"/> and the lineage edges directly, without any codegen
/// planner (SvkCore may not reference Ssis.Extract.Codegen).
/// </summary>
internal sealed class PipelineTrace
{
    private readonly PipelineSpec _pipeline;
    private readonly Dictionary<string, PipelineComponentSpec> _ownerByOutputRefId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _startsByEndId = new(StringComparer.Ordinal);

    /// <summary>Data Conversion output column name to (the column it converts, the target type).</summary>
    private readonly Dictionary<string, (string From, string Target)> _conversions = new(StringComparer.Ordinal);

    public PipelineTrace(PipelineSpec pipeline)
    {
        _pipeline = pipeline;
        foreach (var comp in pipeline.Components)
            foreach (var output in comp.Outputs)
                _ownerByOutputRefId[output.RefId] = comp;
        foreach (var path in pipeline.Paths)
        {
            if (!_startsByEndId.TryGetValue(path.EndId, out var list)) _startsByEndId[path.EndId] = list = [];
            list.Add(path.StartId);
        }

        var lineage = LineageBuilder.Build(pipeline);
        foreach (var comp in pipeline.Components.Where(c => c.DataConvert is not null))
        {
            foreach (var column in comp.DataConvert!.Columns)
            {
                if (column.TargetDataType is null) continue;
                var edge = lineage.Edges.FirstOrDefault(e => e.Kind == "DataConversion"
                    && e.ToComponentRefId == comp.RefId && e.ToColumnName == column.OutputColumnName);
                if (edge is not null) _conversions.TryAdd(column.OutputColumnName, (edge.FromColumnName, column.TargetDataType));
            }
        }
    }

    public static bool IsSource(PipelineComponentSpec c) =>
        c.FlatFileSource is not null || c.ExcelSource is not null || c.OleDbSource is not null || c.AdoNetSource is not null;

    /// <summary>Follows Data Conversion renames back to the source column name; returns the
    /// final conversion target when the chain passed through one.</summary>
    public (string Column, string? ParseAs) Resolve(string name)
    {
        string? parseAs = null;
        for (var hops = 0; hops < 8 && _conversions.TryGetValue(name, out var conv); hops++)
        {
            parseAs ??= conv.Target;
            name = conv.From;
        }
        return (name, parseAs);
    }

    /// <summary>Every source reachable by walking the paths backwards from
    /// <paramref name="start"/>, in discovery order; when <paramref name="column"/> is given only
    /// sources that actually expose a column of that name are returned.</summary>
    public List<PipelineComponentSpec> UpstreamSources(PipelineComponentSpec start, string? column = null)
    {
        var found = new List<PipelineComponentSpec>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<PipelineComponentSpec>();
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            var comp = queue.Dequeue();
            if (!seen.Add(comp.RefId)) continue;
            if (!ReferenceEquals(comp, start) && IsSource(comp))
            {
                if (column is null || ExposesColumn(comp, column)) found.Add(comp);
                continue;
            }
            foreach (var input in comp.Inputs)
                foreach (var upstream in OwnersFeeding(input.RefId))
                    queue.Enqueue(upstream);
        }
        return found;
    }

    /// <summary>The component directly feeding one specific input.</summary>
    public PipelineComponentSpec? Feeder(string inputRefId) => OwnersFeeding(inputRefId).FirstOrDefault();

    private IEnumerable<PipelineComponentSpec> OwnersFeeding(string inputRefId)
    {
        if (!_startsByEndId.TryGetValue(inputRefId, out var starts)) yield break;
        foreach (var start in starts)
            if (_ownerByOutputRefId.TryGetValue(start, out var owner)) yield return owner;
    }

    private static bool ExposesColumn(PipelineComponentSpec source, string column)
    {
        var output = source.Outputs.FirstOrDefault(o => o.IsErrorOut != true);
        return output is not null
            && (output.Columns.Any(c => c.Name == column) || output.ExternalMetadataColumns.Any(c => c.Name == column));
    }
}
