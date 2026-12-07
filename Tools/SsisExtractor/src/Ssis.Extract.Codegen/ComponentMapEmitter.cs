using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Analysis;
using Ssis.Extract.Model.Pipeline;

namespace Ssis.Extract.Codegen;

/// <summary>One SSIS data-flow component's row in <c>component-map.md</c>.</summary>
public sealed record ComponentMapRow(string Flow, int Seq, string Component, string ComponentClassId, string Unit, string Tests, string Status);

/// <summary>The emitted <c>component-map.md</c> plus the same rows as data, so the report totals and
/// the unit-coverage test read exactly what the file says.</summary>
public sealed record ComponentMapResult(GeneratedFile File, IReadOnlyList<ComponentMapRow> Rows);

/// <summary>
/// U8 (Docs/Emitter-Improvement-Plan.md, Wave U): <c>generate/&lt;Package&gt;/component-map.md</c>.
/// One row per SSIS data-flow component, in the same order as the README's own "Data flow detail"
/// table, with the C# unit that holds its logic, the starter test file(s) that exercise that unit,
/// and an honest status:
/// <list type="bullet">
/// <item><c>unit+test</c> -- a unit exists and at least one starter test file is attributed to it.</item>
/// <item><c>unit only</c> -- a unit exists and no starter test is attributed to it (a real coverage gap).</item>
/// <item><c>no logic (...)</c> -- the component has no row-level logic by design (Multicast, Row Count, identity Union All).</item>
/// <item><c>folded (...)</c> -- its logic is folded into a neighbouring unit or the destination transform (stated reason).</item>
/// <item><c>gap (&lt;GapId&gt;)</c> -- a blocking generation gap names this component.</item>
/// <item><c>unclassified</c> -- nothing above applied; this is a hole and the unit-coverage test fails on it.</item>
/// </list>
/// Pure: reads the already-built inventory, files and gaps; generates no C# and changes no other file.
/// </summary>
public static class ComponentMapEmitter
{
    public static ComponentMapResult Emit(
        string packageName,
        IReadOnlyList<ReadmeFlowSection> flows,
        IReadOnlyList<ComponentMethodEntry> methodInventory,
        IReadOnlyList<GeneratedFile> files,
        IReadOnlyList<GeneratedFile> testFiles,
        IReadOnlyList<GenerationGap> gaps,
        // P3.9a: --naming domain. Null (ssis mode) keeps every name below exactly as before. Non-null maps
        // the F.6 identifiers (Lookup unit, PctSampling router) back to the components they belong to.
        NamingService? naming = null)
    {
        // Same single-queue, first-in-order matching PackageReadmeEmitter uses for its own "C# unit"
        // column, so a duplicate default SSIS name resolves to the same entry in both documents.
        var queues = methodInventory.Where(e => e.Kind is "Source" or "Sink" or "Holder")
            .GroupBy(e => e.SsisName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => new Queue<ComponentMethodEntry>(g), StringComparer.Ordinal);
        var lookups = methodInventory.Where(e => e.Kind == "Lookup")
            .GroupBy(e => e.SsisName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var mappingClassNames = new HashSet<string>(files
            .Where(f => f.RelativePath.StartsWith("Mapping/", StringComparison.Ordinal))
            .Select(f => Path.GetFileNameWithoutExtension(f.RelativePath)), StringComparer.Ordinal);
        var gapIds = GapIdentity.AssignIds(packageName, gaps);

        var rows = new List<ComponentMapRow>();
        var sections = new List<(string Flow, List<ComponentMapRow> Rows)>();
        foreach (var flow in flows)
        {
            var order = PipelineFlowOrder.Compute(flow.Pipeline);
            var byId = flow.Pipeline.Components.ToDictionary(c => c.RefId);
            var flowRows = new List<ComponentMapRow>();
            var hasMergeJoin = flow.Pipeline.Components.Any(c => c.ComponentClassId == "Microsoft.MergeJoin");
            var hasScd = flow.Pipeline.Components.Any(c => c.ComponentClassId == "Microsoft.SCD");
            foreach (var refId in order.OrderedComponentRefIds)
            {
                var comp = byId[refId];
                var seq = order.LevelByRefId[refId];
                var entry = queues.TryGetValue(comp.Name, out var q) && q.Count > 0 ? q.Dequeue() : null;
                var resolved = Resolve(comp, entry, flow, files, mappingClassNames, lookups, methodInventory, hasMergeJoin, hasScd, naming);
                var tests = resolved.Identifiers is { Count: > 0 }
                    ? testFiles.Where(t => MatchesAny(TestStem(t.RelativePath), resolved.Identifiers)).Select(t => Path.GetFileName(t.RelativePath)).ToList()
                    : new List<string>();
                string status;
                var blockingGap = gapIds.FirstOrDefault(g => g.Gap.IsBlocking && g.Gap.Location.Contains(comp.Name, StringComparison.Ordinal));
                if (blockingGap.GapId is not null) status = $"gap ({blockingGap.GapId})";
                else if (resolved.StatusOverride is not null) status = resolved.StatusOverride;
                else status = tests.Count > 0 ? "unit+test" : "unit only";
                flowRows.Add(new ComponentMapRow(flow.TaskName, seq, comp.Name, comp.ComponentClassId, resolved.Unit,
                    tests.Count > 0 ? string.Join(", ", tests) : "—", status));
            }
            sections.Add((flow.TaskName, flowRows));
            rows.AddRange(flowRows);
        }

        return new ComponentMapResult(new GeneratedFile("component-map.md", Render(packageName, sections, rows, ProductionUnits(files, testFiles))), rows);
    }

    private sealed record Resolution(string Unit, IReadOnlyList<string>? Identifiers, string? StatusOverride);

    private static Resolution Resolve(
        PipelineComponentSpec comp,
        ComponentMethodEntry? entry,
        ReadmeFlowSection flow,
        IReadOnlyList<GeneratedFile> files,
        HashSet<string> mappingClassNames,
        Dictionary<string, ComponentMethodEntry> lookups,
        IReadOnlyList<ComponentMethodEntry> methodInventory,
        bool flowHasMergeJoin,
        bool flowHasScd,
        NamingService? naming = null)
    {
        var type = comp.ComponentClassId;

        // Aggregate: the accumulator class holds the per-group logic; it is the unit, not the source
        // method that happens to share the component's name.
        if (type == "Microsoft.Aggregate")
        {
            var destinationEntity = DestinationEntity(flow, methodInventory);
            if (destinationEntity is not null && mappingClassNames.Contains($"{destinationEntity}Accumulator"))
                return new Resolution($"{destinationEntity}Accumulator", [$"{destinationEntity}Accumulator"], null);
        }

        // Lookup: the Lookup unit is generated under the component's own sanitized name.
        if (type == "Microsoft.Lookup" && lookups.TryGetValue(comp.Name, out _))
        {
            var lookupUnit = naming is null ? PackageGenerator.SanitizeIdentifier(comp.Name) : NamingService.LookupUnit(comp.Name); // P3.9a (F.6.3)
            if (mappingClassNames.Contains(lookupUnit)) return new Resolution(lookupUnit, [lookupUnit], null);
        }

        if (entry is not null)
        {
            if (entry.Kind == "Holder")
            {
                var text = entry.MethodName;
                if (text == "folded" || text.StartsWith("folded", StringComparison.Ordinal))
                    return new Resolution("folded", null, "folded (converted inline by the destination transform)");
                if (text.StartsWith("no logic", StringComparison.Ordinal))
                    return new Resolution(text, null, text);
                var identifier = text.Split(" (", 2)[0];
                return new Resolution(text, [identifier], null);
            }
            if (entry.Kind == "Sink")
                return new Resolution(entry.MethodName, [entry.MethodName, (entry.EntityName ?? entry.MethodName) + "Sink"], null);
            return new Resolution(entry.MethodName, [entry.MethodName], null);
        }

        // No recorded unit: the component's logic is either folded by design or genuinely missing.
        switch (type)
        {
            case "Microsoft.RowCount":
                return new Resolution("no logic (row count)", null, "no logic (row count)");
            case "Microsoft.Multicast":
                return new Resolution("no logic (fan-out)", null, "no logic (fan-out)");
            case "Microsoft.UnionAll":
                return new Resolution("—", null, "folded (pass-through)");
            case "Microsoft.Merge":
                return new Resolution("—", null, "folded (pass-through)");
            case "Microsoft.Sort":
                return new Resolution("—", null, flowHasMergeJoin
                    ? "folded (sort order consumed by merge join)"
                    : "folded (pass-through)");
            case "Microsoft.DerivedColumn":
                return new Resolution("—", null, "folded (computed inline by the destination transform)");
            case "Microsoft.DataConvert":
                return new Resolution("—", null, "folded (converted inline by the destination transform)");
            case "Microsoft.OLEDBCommand" when flowHasScd:
                return new Resolution("—", null, "folded (SCD branch command, run inside the SCD step)");
            case "Microsoft.PctSampling" when naming is not null:
            {
                // P3.9a (F.6.7): domain-only. The ssis-mode router name is not mapped here, so ssis output stays identical.
                var sampling = NamingService.SamplingRouterName(comp.Name);
                if (mappingClassNames.Contains(sampling)) return new Resolution(sampling, [sampling], null);
                break;
            }
            case "Microsoft.ConditionalSplit":
            {
                var router = PackageGenerator.SanitizeIdentifier(comp.Name) + "Router";
                if (mappingClassNames.Contains(router)) return new Resolution(router, [router], null);
                break;
            }
        }
        return new Resolution("—", null, "unclassified");
    }

    /// <summary>Entity name of the flow's own OLE DB Destination, the one an Aggregate writes to.</summary>
    private static string? DestinationEntity(ReadmeFlowSection flow, IReadOnlyList<ComponentMethodEntry> methodInventory)
    {
        foreach (var dest in flow.Pipeline.Components.Where(c => c.ComponentClassId == "Microsoft.OLEDBDestination"))
        {
            var sink = methodInventory.FirstOrDefault(m => m.Kind == "Sink" && m.SsisName == dest.Name);
            if (sink?.EntityName is not null) return sink.EntityName;
        }
        return null;
    }

    /// <summary>A test file's own identity: its file name without ".cs" and the "Tests" suffix.</summary>
    private static string TestStem(string relativePath)
    {
        var stem = Path.GetFileNameWithoutExtension(relativePath);
        return stem.EndsWith("Tests", StringComparison.Ordinal) ? stem[..^5] : stem;
    }

    /// <summary>True when the test stem is exactly an identifier, or the identifier followed by a new
    /// capitalised word (so "OLEDBSourceSource" belongs to "OLEDBSource", but "OLEDBSource_2Source" does not).</summary>
    private static bool MatchesAny(string stem, IReadOnlyList<string> identifiers)
    {
        foreach (var id in identifiers)
        {
            if (stem == id) return true;
            if (stem.Length > id.Length && stem.StartsWith(id, StringComparison.Ordinal) && char.IsUpper(stem[id.Length]))
                return true;
        }
        return false;
    }

    private static string Render(string packageName, List<(string Flow, List<ComponentMapRow> Rows)> sections, List<ComponentMapRow> rows, List<(string Class, string Method, string Test)> productionUnits)
    {
        var lines = new List<string>();
        void Line(string text = "") => lines.Add(text);

        Line($"# {packageName} -- component map");
        Line();
        Line("Every SSIS data-flow component, in the same Seq order as the README's \"Data flow detail\"");
        Line("table, with the C# unit that holds its logic and the starter test file(s) that exercise it.");
        Line("Regenerated every run -- do not hand-edit.");
        Line();
        Line("Status key: `unit+test` (unit and at least one starter test), `unit only` (unit, no starter test --");
        Line("a real coverage gap), `no logic (...)` (no row-level logic by design), `folded (...)` (logic lives in");
        Line("a neighbouring unit or the destination transform, reason given), `gap (<GapId>)` (a blocking gap");
        Line("names this component), `unclassified` (a hole -- nothing above applies).");
        Line();
        var counts = rows.GroupBy(r => StatusBucket(r.Status)).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key} {g.Count()}");
        Line($"Totals: {rows.Count} component(s) -- {string.Join(", ", counts)}.");
        Line();

        foreach (var (flow, flowRows) in sections)
        {
            Line($"## {EscapeCell(flow)}");
            Line();
            Line("| Seq | SSIS component | Type | C# unit | Starter test file(s) | Status |");
            Line("|---|---|---|---|---|---|");
            foreach (var r in flowRows)
            {
                var unit = r.Unit == "—" || r.Unit.StartsWith("no logic", StringComparison.Ordinal) || r.Unit == "folded"
                    ? EscapeCell(r.Unit)
                    : $"`{EscapeCell(r.Unit.Split(" (", 2)[0])}`" + (r.Unit.Contains(" (", StringComparison.Ordinal) ? $" ({EscapeCell(r.Unit.Split(" (", 2)[1])}" : "");
                var tests = r.Tests == "—" ? "—" : string.Join(", ", r.Tests.Split(", ").Select(t => $"`{EscapeCell(t)}`"));
                Line($"| {r.Seq} | {EscapeCell(r.Component)} | {EscapeCell(r.ComponentClassId)} | {unit} | {tests} | {EscapeCell(r.Status)} |");
            }
            Line();
        }

        if (productionUnits.Count > 0)
        {
            Line("## Production units (Mapping/)");
            Line();
            Line("Every Transform, branch-transform, error-map and router class, with the method it exposes and");
            Line("its starter test (`_none_` = no starter test was generated for it).");
            Line();
            Line("| C# class | Method | Starter test |");
            Line("|---|---|---|");
            foreach (var (cls, method, test) in productionUnits)
                Line($"| `{EscapeCell(cls)}` | `{method}` | {(test == "_none_" ? "_none_" : $"`{EscapeCell(test)}`")} |");
            Line();
        }

        return Rendering.JoinLines(lines);
    }

    /// <summary>Transform, branch-transform, error-map and router classes under Mapping/, sorted ordinally.
    /// apply-tests rule (f) reads this document, so a Targets= class that exists only as a Mapping/ file
    /// must be named here (or in the README). Pure: depends only on the generated file list.</summary>
    private static List<(string Class, string Method, string Test)> ProductionUnits(IReadOnlyList<GeneratedFile> files, IReadOnlyList<GeneratedFile> testFiles)
    {
        var testNames = new HashSet<string>(testFiles.Select(t => Path.GetFileName(t.RelativePath)), StringComparer.Ordinal);
        var classes = files
            .Where(f => f.RelativePath.StartsWith("Mapping/", StringComparison.Ordinal))
            .Select(f => Path.GetFileNameWithoutExtension(f.RelativePath))
            .Where(n => n.EndsWith("Transform", StringComparison.Ordinal) || n.EndsWith("Router", StringComparison.Ordinal)
                || n.EndsWith("ErrorMap", StringComparison.Ordinal) || n.Contains("_MulticastOutput", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal);
        var result = new List<(string Class, string Method, string Test)>();
        foreach (var cls in classes)
        {
            var method = cls.EndsWith("Router", StringComparison.Ordinal) ? "SelectBranch" : "Map";
            var testName = cls + "Tests.cs";
            result.Add((cls, method, testNames.Contains(testName) ? testName : "_none_"));
        }
        return result;
    }

    /// <summary>Collapses a status to its bucket for the totals line and the report: the text before the first " (".</summary>
    public static string StatusBucket(string status) => status.Split(" (", 2)[0];

    private static string EscapeCell(string text) =>
        text.Replace("\r", " ").Replace("\n", " ").Replace("|", "\\|");
}
