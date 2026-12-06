using System.Text;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Analysis;
using Ssis.Extract.Model.Package;
using Ssis.Extract.Model.Pipeline;

namespace Svk.Core;

/// <summary>Phase 7.5 of the independent-review fix plan: a blocking/advisory gap count for one
/// package, read from a prior `ssisx generate` run's own gaps.json (plain JSON, no dependency on
/// Ssis.Extract.Codegen types -- see WalkthroughCommand's own parsing). Null when no gaps.json
/// was supplied at all, in which case the "At a glance" header omits the row rather than showing
/// a false "0 gaps".</summary>
public sealed record WalkthroughGapCounts(int Blocking, int Advisory);

/// <summary>
/// Renders one package's execution-order walkthrough: real SSIS order (ExecutionOrderBuilder),
/// parallel-execution call-outs, and -- per Data Flow Task -- a table of each component's
/// inputs/outputs/lineage source plus its matching `ssisx conformance` DataFlow rule ID and
/// current claim. Pure string building; the caller (SvkCli) owns all file I/O.
/// </summary>
public static class WalkthroughBuilder
{
    public static string BuildMarkdown(PackageSpec package, List<ExecutionStep> steps, List<ConformanceRuleSpec> dataFlowRules, IReadOnlyDictionary<string, WalkthroughClaim> claims, WalkthroughGapCounts? gapCounts = null)
    {
        var ruleByComponentRefId = dataFlowRules.ToDictionary(r => r.Location);
        var sb = new StringBuilder();
        sb.AppendLine($"# {package.ObjectName} -- execution-order walkthrough");
        sb.AppendLine();
        sb.AppendLine("Regenerated on every `svk walkthrough` run. Validation status lives in the sibling `claims/` file and survives regeneration -- never hand-edit this file directly.");

        AppendAtAGlance(sb, package, steps, gapCounts);

        var rootDiagram = ControlFlowDiagramBuilder.BuildMermaid(package.Executables, package.PrecedenceConstraints);
        if (rootDiagram is not null)
        {
            sb.AppendLine();
            sb.AppendLine("## Control flow -- package root");
            sb.AppendLine();
            sb.AppendLine("Who runs after whom, and under what condition. An unlabeled arrow runs unconditionally once its predecessor succeeds (SSIS's own schema default); every other label is the real constraint. A box with no arrows at all ran independently of every other box shown here.");
            sb.AppendLine();
            sb.AppendLine("```mermaid");
            sb.Append(rootDiagram);
            sb.AppendLine("```");
        }

        // Phase 7.4: this note used to repeat verbatim once per Data Flow Task section (×4 on a
        // 4-DFT package) -- said once here, up front, if the package has any DFT at all.
        if (steps.Any(s => s.Executable.DataFlowTask is not null))
        {
            sb.AppendLine();
            sb.AppendLine("> Every Data Flow Task below lists its own components in real data-flow order (Seq). Two rows sharing the same Seq have no dependency on each other (e.g. parallel branches off a Conditional Split/Multicast) -- neither runs \"before\" the other. Detail is computed from the component's own configuration (query/table, join type, case expressions, ...), not its Description property -- SSIS leaves that at its own default boilerplate on every component checked so far.");
        }

        RenderSteps(sb, steps, ruleByComponentRefId, claims);

        // Phase 7.4: event handlers were entirely absent from the walkthrough before this --
        // a package-root OnError handler (the one real evidenced shape, RBC's own
        // Package_Advanced.dtsx) rendered nowhere at all, even though it is real, translated
        // control flow (see PackagePlanner.ResolveErrorEventHandler). Reuses the exact same
        // per-step renderer as the main control flow -- an EventHandlerSpec is structurally a
        // container just like ExecutableSpec (see its own doc comment).
        if (package.EventHandlers.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Event handlers");
            sb.AppendLine();
            sb.AppendLine("SSIS fires the nearest ancestor's own handler for an event an executable doesn't handle itself -- shown here at the PACKAGE level since that is the one shape this tool translates (see `PackagePlanner.ResolveErrorEventHandler`'s own doc comment for the measured propagation rule and its scope).");
            foreach (var handler in package.EventHandlers)
            {
                sb.AppendLine();
                sb.AppendLine($"### {handler.EventName}" + (handler.Disabled == true ? " _(disabled)_" : ""));
                if (!string.IsNullOrEmpty(handler.Description))
                {
                    sb.AppendLine();
                    sb.AppendLine($"> **Note:** {handler.Description}");
                }
                var handlerSteps = ExecutionOrderBuilder.Build(handler);
                if (handlerSteps.Count == 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("_Declares no children that run._");
                }
                else
                {
                    // depthOffset: 2 -- "### {EventName}" is itself rendered at level 3 (one
                    // level deeper than a package-root step's own base level 2), so a child step
                    // needs base level 4 to render strictly deeper than its own "### OnError"
                    // parent. Caught by actually reading the rendered output, not assumed correct
                    // from the code: an offset of 1 first produced a SIBLING-level "### SQL_..."
                    // heading right next to "### OnError", not a child of it.
                    RenderSteps(sb, handlerSteps, ruleByComponentRefId, claims, depthOffset: 2);
                }
            }
        }

        return sb.ToString();
    }

    /// <summary>Phase 7.4: a compact summary up top -- component count, concurrency, dead-end
    /// RowCounts, coercion points (Data Conversion components), and, when a prior `ssisx generate`
    /// run's gaps.json was supplied, that package's own blocking/advisory gap count -- so a
    /// reviewer gets the shape of the package before reading through every section.</summary>
    private static void AppendAtAGlance(StringBuilder sb, PackageSpec package, List<ExecutionStep> steps, WalkthroughGapCounts? gapCounts)
    {
        var allComponents = steps
            .Where(s => s.Executable.DataFlowTask is not null)
            .SelectMany(s => s.Executable.DataFlowTask!.Pipeline.Components)
            .ToList();

        var maxConcurrency = MaxConcurrency(package.Dag, package.Executables);

        // A dead-end RowCount is one whose own output feeds no further component -- it only
        // writes a variable and the branch ends there. Computed per Data Flow Task via
        // PipelineFlowOrder's own physical-path edges, the same source the diagrams use.
        var deadEndRowCounts = steps
            .Where(s => s.Executable.DataFlowTask is not null)
            .SelectMany(s =>
            {
                var pipeline = s.Executable.DataFlowTask!.Pipeline;
                var flow = PipelineFlowOrder.Compute(pipeline);
                var hasOutgoing = flow.Edges.Select(e => e.FromRefId).ToHashSet();
                return pipeline.Components.Where(c => c.RowCount is not null && !hasOutgoing.Contains(c.RefId));
            })
            .Count();

        var coercionPoints = allComponents.Count(c => c.DataConvert is not null);

        sb.AppendLine();
        sb.AppendLine("## At a glance");
        sb.AppendLine();
        sb.AppendLine($"- **{steps.Count}** executable(s), **{allComponents.Count}** pipeline component(s) across **{steps.Count(s => s.Executable.DataFlowTask is not null)}** Data Flow Task(s)");
        sb.AppendLine(maxConcurrency > 1
            ? $"- Up to **{maxConcurrency}** executables ran concurrently at some point (no ordering constraint between them)"
            : "- No concurrent execution -- every executable is fully ordered relative to its siblings");
        sb.AppendLine($"- **{deadEndRowCounts}** dead-end Row Count component(s) (writes a variable, feeds nothing further)");
        sb.AppendLine($"- **{coercionPoints}** Data Conversion component(s) (a known coercion point -- verify the target type/rounding rule)");
        if (gapCounts is { } g)
        {
            sb.AppendLine($"- From the last `ssisx generate` run: **{g.Blocking}** blocking gap(s), **{g.Advisory}** advisory gap(s)");
        }
    }

    private static int MaxConcurrency(ControlFlowDagSpec dag, List<ExecutableSpec> children)
    {
        var max = dag.ParallelLevels.Count == 0 ? 0 : dag.ParallelLevels.Max(l => l.Count);
        foreach (var child in children)
        {
            if (child.Children.Count > 0)
                max = Math.Max(max, MaxConcurrency(child.Dag, child.Children));
        }
        return max;
    }

    private static void RenderSteps(StringBuilder sb, List<ExecutionStep> steps, Dictionary<string, ConformanceRuleSpec> ruleByComponentRefId, IReadOnlyDictionary<string, WalkthroughClaim> claims, int depthOffset = 0)
    {
        var reportedGroups = new HashSet<int>();
        foreach (var step in steps)
        {
            var headingLevel = Math.Min(2 + step.Depth + depthOffset, 6);
            var heading = new string('#', headingLevel);
            var ex = step.Executable;

            sb.AppendLine();
            sb.AppendLine($"{heading} {ex.ObjectName ?? ex.RefId} ({ex.ExecutableType})");

            if (step.ParallelGroupIndex is { } gi && step.ParallelGroupSize > 1 && reportedGroups.Add(gi))
            {
                sb.AppendLine();
                sb.AppendLine($"> **Parallel:** SSIS ran {step.ParallelGroupSize} executables concurrently at this point in the control flow (no ordering constraint between them). Confirm the rewrite's own sequencing here is acceptable, or flag it for redesign.");
            }

            if (ex.Disabled == true)
            {
                sb.AppendLine();
                sb.AppendLine("_Disabled in the source package._");
            }

            foreach (var insightLine in ExecutableInsight.Describe(ex))
            {
                sb.AppendLine();
                sb.AppendLine($"> {insightLine}");
            }

            var containerDiagram = ControlFlowDiagramBuilder.BuildMermaid(ex.Children, ex.PrecedenceConstraints);
            if (containerDiagram is not null)
            {
                sb.AppendLine();
                sb.AppendLine($"**Control flow inside `{ex.ObjectName ?? ex.RefId}`:**");
                sb.AppendLine();
                sb.AppendLine("```mermaid");
                sb.Append(containerDiagram);
                sb.AppendLine("```");
            }

            if (ex.DataFlowTask is { } dft)
            {
                var dataFlowDiagram = DataFlowDiagramBuilder.BuildMermaid(dft.Pipeline);
                if (dataFlowDiagram is not null)
                {
                    sb.AppendLine();
                    sb.AppendLine("**Data flow -- which component feeds which:**");
                    sb.AppendLine();
                    sb.AppendLine("```mermaid");
                    sb.Append(dataFlowDiagram);
                    sb.AppendLine("```");
                }

                // Same order (and the same per-component Seq number) the diagram above numbers
                // its nodes with -- PipelineFlowOrder is the one shared computation both read --
                // not dft.Pipeline.Components' own declaration order, which spec.json sorts
                // alphabetically by name, unrelated to which component actually runs before which.
                var flow = PipelineFlowOrder.Compute(dft.Pipeline);
                var compByRefId = dft.Pipeline.Components.ToDictionary(c => c.RefId);

                sb.AppendLine();
                sb.AppendLine("| Seq | Component | Type | Detail | Inputs | Outputs | Lineage source | Rule | Status | Reviewer | Note |");
                sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");
                foreach (var refId in flow.OrderedComponentRefIds)
                {
                    var comp = compByRefId[refId];
                    var detail = ComponentInsight.Describe(comp);
                    var inputs = Truncate(string.Join("; ", comp.Inputs.SelectMany(i => i.Columns).Select(c => $"{c.CachedName}:{c.CachedDataType}")));
                    var outputs = Truncate(string.Join("; ", comp.Outputs.Where(o => o.IsErrorOut != true).SelectMany(o => o.Columns).Select(c => $"{c.Name}:{c.DataType}")));
                    var lineage = Truncate(string.Join("; ", dft.Lineage.Edges.Where(e => e.ToComponentRefId == comp.RefId).Select(e => $"{e.FromComponentName}.{e.FromColumnName}").Distinct()));

                    ruleByComponentRefId.TryGetValue(comp.RefId, out var rule);
                    var ruleId = rule?.RuleId ?? "";
                    claims.TryGetValue(ruleId, out var claim);

                    sb.AppendLine($"| {flow.LevelByRefId[refId]} | {Md(comp.Name)} | {Md(comp.ComponentClassId)} | {Md(detail)} | {Md(inputs)} | {Md(outputs)} | {Md(lineage)} | {Md(ruleId)} | {claim?.Status.ToString() ?? "NotValidated"} | {Md(claim?.Reviewer)} | {Md(Truncate(claim?.Note))} |");
                }
            }
        }
    }

    private static string Md(string? s) => (s ?? string.Empty).Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
    private static string Truncate(string? s, int max = 80) => string.IsNullOrEmpty(s) ? "" : (s.Length > max ? s[..max] + "…" : s);
}
