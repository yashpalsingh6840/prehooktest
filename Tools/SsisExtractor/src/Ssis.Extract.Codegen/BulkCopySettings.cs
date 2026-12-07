using Ssis.Extract.Model.Package;
using Ssis.Extract.Model.Pipeline;

namespace Ssis.Extract.Codegen;

/// <summary>
/// One OLE DB Destination's fast-load settings, read from the .dtsx (P2.1, closes S3/C1 in
/// Docs/Emitter-Improvement-Plan.md). SSIS's own fast-load behaviour is driven by
/// <c>FastLoadOptions</c> (TABLOCK, CHECK_CONSTRAINTS, FIRE_TRIGGERS, ...) plus
/// <c>FastLoadKeepIdentity</c>/<c>FastLoadKeepNulls</c>/<c>FastLoadMaxInsertCommitSize</c>.
/// Before this, the generated code ignored all of them and used one shared
/// <c>BulkCopyOptions</c>, so CHECK constraints were never checked (M2).
/// </summary>
public sealed record BulkCopySettings(bool TableLock, bool CheckConstraints, bool FireTriggers,
    bool KeepIdentity, bool KeepNulls, int BatchSize, IReadOnlyList<string> IgnoredTokens)
{
    /// <summary>A null payload (for example an ADO NET destination, which has no OLE DB
    /// fast-load options at all) parses to every flag false and BatchSize 0.</summary>
    public static BulkCopySettings Parse(OleDbDestinationPayload? p)
    {
        var tokens = (p?.FastLoadOptions ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool Has(string t) => tokens.Any(x => x.Equals(t, StringComparison.OrdinalIgnoreCase));
        // ROWS_PER_BATCH is a server-side hint with no SqlBulkCopy equivalent, so it is accepted
        // silently rather than reported. Every other unrecognised token is reported by the caller.
        var ignored = tokens.Where(x => !(x.Equals("TABLOCK", StringComparison.OrdinalIgnoreCase)
            || x.Equals("CHECK_CONSTRAINTS", StringComparison.OrdinalIgnoreCase)
            || x.Equals("FIRE_TRIGGERS", StringComparison.OrdinalIgnoreCase)
            || x.StartsWith("ROWS_PER_BATCH", StringComparison.OrdinalIgnoreCase))).ToList();
        var commit = p?.FastLoadMaxInsertCommitSize ?? 0;
        var batch = commit is <= 0 or int.MaxValue ? 0 : commit;
        return new(Has("TABLOCK"), Has("CHECK_CONSTRAINTS"), Has("FIRE_TRIGGERS"),
            p?.FastLoadKeepIdentity ?? false, p?.FastLoadKeepNulls ?? false, batch, ignored);
    }

    /// <summary>
    /// Every OLE DB Destination in the package (walking the executable tree, including nested
    /// containers), keyed by its component name -- the same name <c>Destination("...")</c> looks up
    /// at runtime. Also reports each unrecognised FastLoadOptions token as a non-blocking gap,
    /// once per destination. ADO NET destinations are deliberately absent: they carry no
    /// OLE DB fast-load payload, so they keep the generated code's pre-P2.1 default.
    /// </summary>
    public static IReadOnlyList<(string Name, BulkCopySettings Bulk)> CollectDestinations(PackageSpec package, List<GenerationGap> gaps)
    {
        var found = new List<(string Name, BulkCopySettings Bulk)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Visit(IEnumerable<ExecutableSpec> executables)
        {
            foreach (var exe in executables)
            {
                if (exe.DataFlowTask?.Pipeline is { } pipeline)
                {
                    foreach (var component in pipeline.Components.OrderBy(c => c.RefId, StringComparer.Ordinal))
                    {
                        if (component.ComponentClassId != "Microsoft.OLEDBDestination" || component.OleDbDestination is null) continue;
                        if (!seen.Add(component.Name)) continue;
                        var bulk = Parse(component.OleDbDestination);
                        found.Add((component.Name, bulk));
                        foreach (var token in bulk.IgnoredTokens)
                            gaps.Add(new GenerationGap($"{component.Name}.FastLoadOptions",
                                $"token '{token}' has no SqlBulkCopy equivalent; ignored", IsBlocking: false));
                    }
                }
                Visit(exe.Children);
            }
        }
        Visit(package.Executables);
        return found;
    }
}
