namespace Ssis.Extract.Codegen;

/// <summary>
/// Emits <c>{PackageName}.cs</c> -- the ported package itself, one generated method per SSIS
/// task/pipeline component, container nesting preserved. This is the emitter rewrite
/// (<c>Docs/Emitter-Rewrite-Plan.md</c>): the previous design (still in source control history)
/// built one giant top-level-statement <c>Program.cs</c> where every component was constructed
/// inside a <c>builder.Services.AddScoped&lt;IRowSource&lt;T&gt;&gt;(sp =&gt; {...})</c>
/// DI-registration lambda far from where it actually ran, a Sequence Container like
/// <c>SEQ_Prepare</c> left no trace in the code at all (its children were silently hoisted into a
/// package-global pre-load list), and three components run concurrently under real SSIS were
/// three indistinguishable <c>results.Add(await ...)</c> lines. None of that made the generated
/// code reviewable against a human-authored walkthrough, which is the whole point of this tool.
///
/// Every SSIS task and pipeline component here becomes its own <c>internal</c> method
/// (<c>SQL_TruncateTargets</c>, <c>DFT_ExcelImport</c>, ...), a Sequence Container becomes a
/// method that calls its own children in order (<c>SEQ_Prepare</c>), and every source/sink is
/// constructed DIRECTLY inside the method that uses it -- no DI factory lambda, no
/// <c>sp.GetRequiredService&lt;IRowSource&lt;T&gt;&gt;()</c> indirection between where a thing is
/// registered and where it runs.
///
/// <b>This phase (phase 3 of the plan) is deliberately SEQUENTIAL ONLY</b> -- every step still
/// runs one after another inside the ONE shared <c>IUnitOfWork</c>/transaction
/// <see cref="ProgramEmitter"/>'s bootstrap resolves, exactly like the design this replaces. Real
/// concurrency (a per-branch transaction, <c>Task.WhenAll</c> for genuinely parallel SSIS
/// branches) is a later phase -- see that section of the plan for why per-branch transactions are
/// a real, deliberate atomicity trade-off and not something to add casually here.
/// </summary>
/// <summary>One generated <c>internal</c> method PackageClassEmitter emitted for a single SSIS
/// task/pipeline component -- the exact (name, signature) pair actually written, not a
/// re-derivation of it. <see cref="PackageReadmeEmitter"/> is the reason this exists: rebuilding
/// the same name-collision-avoiding (<c>Reserve</c>) pass a second time to describe the README's
/// own "generated method" column would risk the two silently drifting apart the moment two
/// components share a default SSIS name (e.g. two untouched "OLE DB Source" components across
/// different Data Flow Tasks) -- returning what was actually decided, once, is the only way the
/// README can promise byte-for-byte correspondence with <c>{Package}.cs</c>.</summary>
/// <param name="RowTypeName">Only ever set for <c>Kind == "Source"</c> -- the exact row type the
/// method returns an <c>IRowSource&lt;T&gt;</c> of. <see cref="PackageGenerator"/>'s own Tier-A
/// "Source -- CSV" starter test matches back to its own <see cref="CsvSampleCandidate"/> through
/// THIS, never <see cref="SsisName"/> (a Flat File Source's own SSIS object name is free text and
/// routinely left at the schema default across every Data Flow Task in a package, so two different
/// flows' sources can and do share one -- confirmed the hard way, by a real cross-flow starter test
/// that compiled a WRONG row type into a RIGHT-looking method call before this field existed). A
/// row type name is comparably far more likely to be unique, since it's derived from the flow's own
/// destination entity name.</param>
/// <param name="EntityName">Only ever set for <c>Kind == "Sink"</c>, added for the 1-to-1
/// component-to-function mapping round (2026-09) alongside <see cref="SsisName"/> switching from
/// the destination's ENTITY name to its real SSIS component name. Several joins in
/// <c>PackageGenerator</c> (the Sink-SQL/Sink-FlatFile/direct-invocation starter tests) used to key
/// off <see cref="SsisName"/> back when it WAS the entity name -- this field lets them keep doing
/// exactly that without caring what <see cref="SsisName"/> now means.</param>
/// <param name="FakeOverrideNamespaceSuffix">Only ever set for <c>Kind == "Source"</c>, and only
/// when <see cref="PackageClassEmitter.EmitSourceMethod"/> actually emitted a
/// <c>{MethodName}FakeOverride</c> testability seam next to it -- a direct (non-secondary-
/// connection) SQL source or an Excel source, the two shapes <see cref="RunAsyncFailureTestEmitter"/>'s
/// own happy-path test (phase 6.9) now knows how to fake with no real connectivity at all. The
/// value is the row type's own namespace suffix ("Sql" or "Excel", matching the folder its row-type
/// emitter writes into -- <c>SqlRowEmitter</c>/<c>ExcelRowEmitter</c>'s own doc comments) so a
/// caller can build the fully-qualified <c>{Namespace}.{suffix}.{RowTypeName}</c> reference without
/// re-deriving which folder a given source kind lands in a second time. Null for every other source
/// kind (CSV/fixed-width already has a real, working fallback; Lookup/secondary-connection/the
/// composite sources -- Merge Join, Union, Aggregate, a filtered Lookup no-match -- have none).</param>
public sealed record ComponentMethodEntry(string Kind, string SsisName, string MethodName, string Signature, string? RowTypeName = null, string? EntityName = null, string? FakeOverrideNamespaceSuffix = null,
    // U5: only set for Kind == "Lookup" -- the cache preload this entry's {MethodName} field is
    // assigned from, carried so RunAsyncFailureTestEmitter can seed its {MethodName}FakeOverride seam.
    LookupPreload? Lookup = null);

/// <summary>The three method-signature templates <see cref="PackageClassEmitter"/> emits,
/// extracted so <see cref="PackageReadmeEmitter"/> renders the identical text in its own
/// "Generated method" column rather than hand-typing the same three shapes a second time.</summary>
public static class MethodSignatures
{
    public static string ForStepOrContainer(string methodName) =>
        $"internal async Task {methodName}(IUnitOfWork uow, CancellationToken ct)";

    public static string ForSource(string methodName, string rowTypeName, bool needsUow, string? concreteReturnTypeName = null) =>
        $"internal {concreteReturnTypeName ?? $"IRowSource<{rowTypeName}>"} {methodName}({(needsUow ? "IUnitOfWork uow" : "")})";

    public static string ForSink(string methodName, string entityName) =>
        $"internal IBulkSink<{entityName}> {methodName}()";
}

public static class PackageClassEmitter
{
    public static string ClassName(string packageName) => $"{packageName}Package";

    /// <summary>Whether a source method declares a <c>uow</c> parameter (single source of truth shared
    /// with the starter-test emitters, so a test never calls a source with the wrong arguments).
    /// Only a SQL source on the package's own connection binds to the transaction; file/Excel sources and
    /// a secondary-connection SQL source never touch it.</summary>
    /// <summary>P2.5 (Appendix E.4): the Batched prefetch sits INSIDE any filter (a no-match filter, or an
    /// Aggregate's Lookup filter), so the rows a batch publishes are in place before anything tests them.</summary>
    internal static FlowSourceSpec WrapForBatchedLookup(FlowSourceSpec source, LookupPreload lookup) => source switch
    {
        LookupNoMatchFilteredFlowSource noMatch => noMatch with { InnerSource = WrapForBatchedLookup(noMatch.InnerSource, lookup) },
        AggregateFlowSource agg => agg with { InnerSource = WrapForBatchedLookup(agg.InnerSource, lookup) },
        _ => new BatchedLookupPrefetchFlowSource(source.ComponentName, source, lookup, lookup.JoinInputColumn),
    };

    internal static bool SourceNeedsUow(FlowSourceSpec source) => source switch
    {
        // A secondary-connection source never receives uow at all (see SqlFlowSource's own
        // doc comment) -- declaring the parameter anyway would be the same unused-uow wart
        // File/Excel/CSV sources are already spared.
        SqlFlowSource sql => sql.SecondaryConnectionManagerName is null,
        MergeJoinFlowSource mj => SourceNeedsUow(mj.LeftSource) || SourceNeedsUow(mj.RightSource),
        UnionFlowSource union => union.Sides.Any(SourceNeedsUow),
        NestedUnionSideFlowSource nested => SourceNeedsUow(nested.Inner),
        AggregateFlowSource agg => SourceNeedsUow(agg.InnerSource),
        LookupNoMatchFilteredFlowSource noMatch => SourceNeedsUow(noMatch.InnerSource),
        BatchedLookupPrefetchFlowSource prefetch => SourceNeedsUow(prefetch.InnerSource),
        _ => false,
    };


    /// <summary>Escapes the three characters that are significant in XML element text, for a
    /// <c>/// &lt;summary&gt;</c> line generated into a C# file.</summary>
    private static string XmlEscape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>The SSIS component kind for a source, only where the spec type alone identifies it.
    /// <see cref="SqlFlowSource"/> serves both OLE DB and ADO NET sources, and <see cref="UnionFlowSource"/>
    /// both Union All and Merge, so neither gets a kind rather than a guessed one.</summary>
    private static string? SourceComponentKind(FlowSourceSpec source) => source switch
    {
        CsvFlowSource or FixedWidthFlowSource => "FlatFileSource",
        ExcelFlowSource => "ExcelSource",
        MergeJoinFlowSource => "MergeJoin",
        AggregateFlowSource => "Aggregate",
        _ => null,
    };

    /// <summary>The SSIS component kind for a sink, only where the spec type alone identifies it (an
    /// OLE DB and an ADO NET destination share <see cref="SqlFlowSink"/>, so that one gets no kind).</summary>
    private static string? SinkComponentKind(FlowSinkSpec sink) => sink switch
    {
        FlatFileFlowSink => "FlatFileDestination",
        _ => null,
    };
    public static EmitResult Emit(ProgramRequest request, out IReadOnlyList<ComponentMethodEntry> methodInventory) =>
        Emit(request, out methodInventory, out _, out _, out _);

    /// <param name="supportsFakeHappyPath">Whether a fakes-only, no-real-connectivity RunAsync
    /// happy-path test (Docs/Generated-Tests-Plan.md's "RunAsync -- happy path" row) is safe to
    /// generate for this package. False the instant ANY source or step could reach out to
    /// something FakeUnitOfWork/PackageHarness cannot fake: a Lookup preload (LookupCache.LoadAsync
    /// takes a raw connection STRING, never IUnitOfWork, so it is never faked regardless of what
    /// the rest of the flow does), a secondary-connection SQL source/step (same reason -- it never
    /// gets the <c>{Method}FakeOverride</c> seam below, see <c>SourceNeedsUow</c>'s own doc
    /// comment), an XML source (reads a real .xml file -- no writer for that format in this stack,
    /// and unlike SQL/Excel it has never been given a fake-override seam), a Script Task (an
    /// arbitrary, hand-ported fill -- e.g. the real Package.dtsx's own SCR_NotifyAndLogProgress
    /// fill genuinely calls ctx.Uow.Context.Set&lt;T&gt;().CountAsync(), which WOULD try to open
    /// FakeUnitOfWork's fake connection string for real), a File System Task (FileSystemActionRunner.RunAsync
    /// always calls the real System.IO.File.Copy/Move/..., no IUnitOfWork/interface indirection at
    /// all -- PackageHarness's own FileSourceOptions wiring for a File System Task key gives it a
    /// real, resolvable path, but not a SOURCE FILE WITH CONTENT ALREADY ON DISK, which only the
    /// dedicated "File System Task" starter test itself writes before calling the step directly;
    /// see ComponentTestEmitter.EmitFileSystemTaskTest's own doc comment), an SCD (its own OLE DB
    /// Command branch can bind a Derived-Column-computed parameter this test has no evidence for),
    /// a ForEach Loop/ForEach-Data-Flow-Loop (each enumerates a real folder on disk), or any
    /// COMPOSITE source -- Merge Join, Union, Aggregate, a filtered Lookup no-match -- since none
    /// of those ever gets its own top-level <c>EmitSourceMethod</c> call (their own left/right/inner
    /// sides are emitted as LOCAL FUNCTIONS inside the owning flow's one method, see
    /// <c>EmitSource</c>'s own composite cases below), so there is no single seam to override.
    ///
    /// Phase 6.9 (2026-10): a direct, PRIMARY-connection SQL source and an Excel source are no
    /// longer disqualifiers -- <see cref="EmitSourceMethod"/> gives each its own
    /// <c>{Method}FakeOverride</c> property (a <c>Func&lt;IRowSource&lt;TRow&gt;&gt;?</c>), checked
    /// FIRST inside the method body, before anything that would open a real connection/file. A
    /// test sets it to a <c>FakeRowSource&lt;TRow&gt;</c> (TestDoublesEmitter) yielding one
    /// default-initialized row; production code (the override left null) is byte-for-byte
    /// unaffected. A CSV/fixed-width source writing to a SQL or Flat File sink was the one shape
    /// proven safe before this; SQL and Excel are now proven safe the same way (see
    /// RunAsyncFailureTestEmitterTests and the real portfolio verification in this project's own
    /// CLAUDE.md).</param>
    /// <param name="usesLookupPreload">Whether this package has any Lookup at all -- exposed
    /// separately from <paramref name="supportsFakeHappyPath"/> (which folds it in among several
    /// other disqualifiers) because a Lookup-bearing package's RunAsync failure-path starter test
    /// needs a genuinely different shape: its own reference-table preload now runs inside RunAsync's
    /// try block (see this method's own emitted bootstrap) and always attempts a real connection
    /// PackageHarness can never make succeed, so that -- not the ThrowOnGetBindToken fault injection
    /// every other package's test relies on -- is the failure such a package's test actually
    /// exercises.</param>
    /// <param name="firstWaveIsConcurrent">Whether this package's very first thing to run (root
    /// wave 0, see <c>PackageStep.Wave</c>) is itself a concurrent run of width &gt; 1 -- i.e.
    /// nothing sequential runs before the first <c>Task.WhenAll</c> at all. When true, RunAsync's
    /// own bootstrap below skips opening the ambient transaction (and fetching its bind token)
    /// before that wave, since it would otherwise be opened and immediately committed with no work
    /// ever done inside it -- a real, measurable round trip wasted for no behavioral benefit. See
    /// <c>RunAsyncFailureTestEmitter</c>'s own doc comment for how its generated failure-injection
    /// test adapts to this shape (the fault moves from the ambient uow to each concurrent branch's
    /// own).</param>
    public static EmitResult Emit(
        ProgramRequest request, out IReadOnlyList<ComponentMethodEntry> methodInventory, out bool supportsFakeHappyPath,
        out bool usesLookupPreload, out bool firstWaveIsConcurrent)
    {
        var inventory = new List<ComponentMethodEntry>();
        var flows = request.Steps.OfType<ProgramFlowStep>().Select(s => s.Flow).ToList();
        var splits = request.Steps.OfType<ProgramConditionalSplitStep>().ToList();
        var multicasts = request.Steps.OfType<ProgramMulticastStep>().ToList();
        var oleDbCommands = request.Steps.OfType<ProgramOleDbCommandStep>().ToList();
        var scds = request.Steps.OfType<ProgramScdStep>().ToList();
        var dataFlowLoops = request.Steps.OfType<ProgramForEachDataFlowLoopStep>().ToList();
        var forLoops = request.Steps.OfType<ProgramForLoopStep>().ToList();
        if (flows.Count == 0 && splits.Count == 0 && multicasts.Count == 0 && oleDbCommands.Count == 0 && scds.Count == 0 && dataFlowLoops.Count == 0 && forLoops.Count == 0)
        {
            methodInventory = inventory;
            supportsFakeHappyPath = false;
            usesLookupPreload = false;
            firstWaveIsConcurrent = false;
            return new EmitResult([], [new GenerationGap(request.PackageName, "no Data Flow Task could be planned for this package")]);
        }

        var allSources = new List<FlowSourceSpec>();
        foreach (var source in flows.Select(f => f.Source).Concat(splits.Select(s => s.Source))
                     .Concat(multicasts.Select(m => m.Source)).Concat(oleDbCommands.Select(c => c.Source))
                     .Concat(scds.Select(s => s.Source)))
        {
            allSources.Add(source);
            if (source is MergeJoinFlowSource mj) { allSources.Add(mj.LeftSource); allSources.Add(mj.RightSource); }
            if (source is AggregateFlowSource agg) allSources.Add(agg.InnerSource);
            if (source is UnionFlowSource union) allSources.AddRange(union.Sides);
        }
        var includeNotifications = request.IncludeNotifications;
        var usesCsv = allSources.Any(s => s is CsvFlowSource or FixedWidthFlowSource) || dataFlowLoops.Count > 0 || forLoops.Count > 0;
        var usesExcel = allSources.Any(s => s is ExcelFlowSource);
        var usesXml = allSources.Any(s => s is XmlFlowSource);
        var usesScriptSource = allSources.Any(s => s is ScriptFlowSource);
        var usesSql = allSources.Any(s => s is SqlFlowSource or MergeJoinFlowSource or AggregateFlowSource or UnionFlowSource or LookupNoMatchFilteredFlowSource);
        // SqlBulkSink<T>/BulkCopyOptions (both Etl.Core.Data) are now constructed DIRECTLY inside
        // whatever method needs them -- unlike the old DI-registration-lambda design, where
        // AddBulkSink<T>() (an Etl.Core.Hosting extension method) meant Program.cs never had to
        // name SqlBulkSink itself. A Conditional Split's own branches are always SQL-sunk (no
        // Sink field at all on ProgramConditionalSplitBranch -- see its own doc comment), and a
        // ForEach-Data-Flow-Loop is likewise always SQL-sunk (PlanForEachDataFlowLoop's own gate
        // requires it), and so is a For Loop Container's own body (PlanForLoop's own gate
        // requires a fast-load-configured, non-Flat-File destination).
        var usesSqlSink = flows.Any(f => f.Sink is SqlFlowSink or RedirectingSqlFlowSink || f.ErrorOutputRoute?.ErrorSink is SqlFlowSink) || splits.Count > 0
            || multicasts.Any(m => m.Branches.Any(b => b.Sink is SqlFlowSink)) || dataFlowLoops.Count > 0 || forLoops.Count > 0
            || scds.Any(s => s.Branches.Any(b => b.Sink is SqlFlowSink));
        usesLookupPreload = flows.Any(f => f.Lookup is not null);
        // Phase 5 (2026-09-17): a Data Flow source can be secondary-connection too, not just an
        // Execute SQL Task's own write side -- allSources is already flattened through Merge
        // Join/Aggregate/Union's own nested sides, so this single check covers one hiding inside
        // any of them too, the same reasoning supportsFakeHappyPath's own check below relies on.
        var secondaryConnectionNames = request.Steps.OfType<ProgramSecondaryConnectionSqlStep>()
            .Select(s => s.ConnectionManagerName)
            .Concat(allSources.OfType<SqlFlowSource>().Select(s => s.SecondaryConnectionManagerName).OfType<string>())
            .Distinct().ToList();
        var usesFlatFileSink = flows.Any(f => f.Sink is FlatFileFlowSink) || multicasts.Any(m => m.Branches.Any(b => b.Sink is FlatFileFlowSink));
        var usesRowCount = flows.Any(f => f.RowCountVariableNames is { Count: > 0 });
        var usesExcelWhereFilter = allSources.Any(s => s is ExcelFlowSource { WhereFilter: not null });
        var usesStandaloneSort = flows.Any(f => f.SortKey is not null);
        var usesMapping = flows.Count > 0 || splits.Count > 0 || multicasts.Count > 0 || scds.Count > 0 || dataFlowLoops.Count > 0 || forLoops.Count > 0
            || request.Steps.OfType<ProgramSqlStep>().Any() || request.Steps.OfType<ProgramSecondaryConnectionSqlStep>().Any()
            || request.Steps.OfType<ProgramForEachFileLoopStep>().Any() || oleDbCommands.Any(c => !c.DrainOnly);
        var usesScriptTasks = request.Steps.Any(s => s is ProgramScriptTaskStep);
        // Phase 6.9: a direct SQL or an Excel source is no longer a disqualifier on its own -- each
        // gets its own {Method}FakeOverride seam from EmitSourceMethod below. U1 (Wave U): a composite
        // source's own sides are separate source methods too (see PreEmitNestedSources), each with
        // its own seam, so a composite is no longer a disqualifier either. What's still unfakeable
        // is everything the overload's own doc comment already names (Lookup preload, secondary
        // connection, XML, Script Task, SCD, a ForEach/ForEach-Data-Flow loop).
        // U5: a Lookup preload is fakeable too (its {Field}FakeOverride seam, see the preload loop), so it
        // no longer disqualifies the happy path.
        supportsFakeHappyPath = secondaryConnectionNames.Count == 0
            && !usesScriptTasks && dataFlowLoops.Count == 0 && forLoops.Count == 0;

        var ns = request.RootNamespace;
        var className = ClassName(request.PackageName);
        string Str(string value) => ProgramEmitter.CSharpStringLiteral(value);
        // Wraps a branch expression in one CountingBranch per Row Count variable on its chain.
        string WrapCounting(string rowType, string branchExpr, List<string>? variables)
        {
            if (variables is null) return branchExpr;
            foreach (var v in variables) branchExpr = $"new CountingBranch<{rowType}>({branchExpr}, packageVariables, {Str(v)})";
            return branchExpr;
        }

        // Every method AND field name on the generated class shares one identifier namespace --
        // a container named the same as an infra helper (vanishingly unlikely, SSIS object names
        // look like "SQL_Foo"/"DFT_Bar") is defended against rather than assumed away.
        var usedNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "packageVariables", "_results", "_load", "Log", "Opt", "Db", "File", "Config", "RunAsync", "RunBranchAsync", "RunFailureHandlersAsync", "PreloadLookupsAsync", "RunStepsAsync", "FailRunAsync", "CompleteRunAsync", "CompleteRun", "_uowActive",
        };
        string Reserve(string desired)
        {
            var name = desired;
            var n = 2;
            while (!usedNames.Add(name)) name = $"{desired}_{n++}";
            return name;
        }

        // P3.4: Appendix F member names under --naming domain. Each helper returns null when its rule
        // does not apply (or the mode is ssis), so the caller keeps the ssis name. Reserve() above still
        // makes every result unique within the package class.
        string? DomainTaskName(string componentName)
        {
            if (request.Naming is null) return null;
            // P3.7: an applied naming.json identifier wins over the derived name.
            if (request.Naming.OverrideFor(componentName) is { } overridden) return PackageGenerator.SanitizeIdentifier(overridden);
            var stripped = NamingService.Stripped(componentName).TrimStart('@');
            return stripped.Length == 0 ? null : PackageGenerator.SanitizeIdentifier(stripped);
        }
        string DomainDestinationName(string componentName, string entityName)
        {
            if (request.Naming?.OverrideFor(componentName) is { } overridden) return PackageGenerator.SanitizeIdentifier(overridden);
            var stripped = NamingService.Stripped(componentName).TrimStart('@');
            return PackageGenerator.SanitizeIdentifier("Write" + (stripped.Length == 0 ? entityName : stripped));
        }
        string? DomainSourceName(FlowSourceSpec source)
        {
            if (request.Naming is null) return null;
            if (source is not (CsvFlowSource or ExcelFlowSource or XmlFlowSource or FixedWidthFlowSource or SqlFlowSource)) return null;
            if (request.Naming.OverrideFor(source.ComponentName) is { } overridden) return PackageGenerator.SanitizeIdentifier(overridden);
            var stripped = NamingService.Stripped(source.ComponentName).TrimStart('@');
            if (stripped.Length > 0) return PackageGenerator.SanitizeIdentifier("Read" + stripped);
            if (source is SqlFlowSource sql && NamingService.SqlCommandSingleTable(sql.CommandText) is { } table)
                return PackageGenerator.SanitizeIdentifier("Read" + NamingService.Pascal(table));
            return null;
        }

        // Lookup cache fields -- reserved up front (before any step/container claims a name) so
        // every reference to a lookup's own field, wherever it's used, can go through this map.
        var lookups = flows.Where(f => f.Lookup is not null).Select(f => f.Lookup!)
            .DistinctBy(l => l.VariableName).ToList();
        var lookupFieldNames = lookups.ToDictionary(l => l.VariableName, l => Reserve(request.Naming is null ? l.VariableName : NamingService.LookupField(l.LookupName)));
        // U5: the Lookup unit (IsMatch/Match over the cache field above), one field per Lookup.
        var lookupUnitFieldNames = lookups.ToDictionary(l => l.VariableName, l => Reserve(l.VariableName + "Unit"));
        // U5: one inventory entry per Lookup cache, carrying its preload, so the starter RunAsync test
        // can seed {field}FakeOverride with a single reference row without re-deriving any name here.
        foreach (var lookup in lookups)
            inventory.Add(new ComponentMethodEntry("Lookup", lookup.LookupName, lookupFieldNames[lookup.VariableName], lookup.CacheClassName,
                lookup.RowTypeName, Lookup: lookup));

        // One "reached" field per dual-position failure handler (Completion/Expression-only/
        // Failure-OR-expression) -- set true the instant execution reaches that step's own call
        // site (independent of whatever its guard then decides), read in the catch block to
        // avoid re-running work that already ran in-line. See FailureHandlerPlan's own doc
        // comment.
        var reachedFlagFieldNames = request.FailureHandlers
            .Where(h => h.IsDualPosition)
            .ToDictionary(h => h.TaskName, h => Reserve(PackageGenerator.SanitizeIdentifier(h.TaskName) + "Reached"));

        // ----- shared source/sink construction, recursive for Merge Join/Union/Aggregate -----

        // fn.SourcePropertyName is a raw source-row column name -- see
        // PackageGenerator.SanitizeIdentifier's own doc comment (a SOURCE-side reference, sanitized
        // bare at each use, same convention as every other row.{X}/r.{X} reference in this file).
        // Set by EmitSourceMethod while it emits a plain (non-Lookup-keyed) Aggregate source, so the
        // Aggregate case in EmitSource refers to the internal static helper methods by name.
        string? aggregateHelperBase = null;
        string? mergeJoinHelperBase = null;

        // U1 (Wave U): every nested side of a composite source is emitted as its own internal source
        // method, memoised by object identity so a side is never emitted twice. NestedCall is how a
        // composite refers to one of its sides; PreEmitNestedSources (below) guarantees the side's
        // method already exists before the composite's own call site is written.
        var nestedSourceMethodNames = new Dictionary<FlowSourceSpec, string>(ReferenceEqualityComparer.Instance);
        string NestedCall(FlowSourceSpec child) => $"{nestedSourceMethodNames[child]}({SourceCallArgs(child)})";

        // P2.1: a destination with a known component name reads its own fast-load settings through
        // the generated Destination(name) helper; a sink with no name stays on the shared default.
        string BulkOptionsExpr(string? destinationName) =>
            destinationName is null ? "Opt<BulkCopyOptions>()" : $"Destination({Str(destinationName)})";

        // The argument list of a FlatFileBulkSink<T> construction, in constructor order. The column
        // array stays on one line unless the whole call would overrun the 160-column budget, in which
        // case it is spread one column per line (relative indent; CallWithArgs places it).
        IReadOnlyList<string> FlatFileSinkArgs(string entityName, FlatFileFlowSink sink, int baseIndent, string prefix, string suffix)
        {
            var columns = sink.Columns.Select(c =>
                $"new FlatFileColumnFormat({Str(c.PropertyName)}, {(c.FixedWidth is { } w ? w.ToString() : "null")}, {Str(c.Delimiter)})").ToList();
            var header = sink.HeaderLine is null ? "null" : Str(sink.HeaderLine);
            var args = new List<string>
            {
                $"File({Str(sink.FileSourceKey)})",
                sink.Overwrite ? "true" : "false",
                header,
                $"[{string.Join(", ", columns)}]",
                $"Log<FlatFileBulkSink<{entityName}>>()",
                "Files()",
                sink.CodePage == 1252 ? "CodePage1252" : $"{sink.CodePage}",
                sink.Unicode ? "true" : "false",
            };
            var singleCall = prefix + "(" + string.Join(", ", args) + ")" + suffix;
            if (baseIndent + singleCall.Length > 160)
                args[3] = "[\n" + string.Join(",\n", columns.Select(c => "    " + c)) + "\n]";
            return args;
        }

        // The FlatFileBulkSink<T> construction as text for a caller's own Line(): continuation lines
        // carry ABSOLUTE indentation (baseIndent + relative), because the caller's Line() indents only
        // the first line. Single-line whenever it fits.
        string FlatFileSinkText(string entityName, FlatFileFlowSink sink, int baseIndent)
        {
            var prefix = $"new FlatFileBulkSink<{entityName}>";
            var args = FlatFileSinkArgs(entityName, sink, baseIndent, prefix, "");
            var tmp = new CodeWriter();
            tmp.CallWithArgs(prefix, args, "", 160 - baseIndent);
            return string.Join("\n" + new string(' ', baseIndent), tmp.Lines);
        }

        // An SqlSourceOptions initializer. A long command text is wrapped; a wrapped initializer spans
        // several lines, which the caller's CallWithArgs places. A short one stays on one line.
        static string SqlSourceOptionsText(string connectionExpr, string commandText)
        {
            var command = ProgramEmitter.CSharpSqlLiteral(commandText, "        ");
            var single = $"new SqlSourceOptions {{ ConnectionString = {connectionExpr}, CommandText = {command} }}";
            if (!command.Contains('\n') && single.Length <= 100)
                return single;
            return "new SqlSourceOptions\n{\n    ConnectionString = " + connectionExpr + ",\n    CommandText = " + command + "\n}";
        }

        void EmitSinkConstruction(CodeWriter w, string entityName, FlowSinkSpec sink, string assignPrefix)
        {
            if (sink is FlatFileFlowSink ffs)
            {
                var prefix = assignPrefix + $"new FlatFileBulkSink<{entityName}>";
                w.CallWithArgs(prefix, FlatFileSinkArgs(entityName, ffs, w.IndentColumns, prefix, ";"), ";", 160);
                return;
            }
            var expr = $"new SqlBulkSink<{entityName}>({BulkOptionsExpr(sink.ComponentName)}, Log<SqlBulkSink<{entityName}>>())";
            w.Line($"{assignPrefix}{expr};");
        }

        void EmitSource(CodeWriter w, string rowTypeName, FlowSourceSpec source, string assignPrefix, bool divertErrorsToErrorRows = false)
        {
            switch (source)
            {
                case CsvFlowSource csv:
                {
                    var opts = csv.SkipRows == 0
                        ? $"new CsvSourceOptions {{ FilePath = File({Str(csv.FileSourceKey)}) }}"
                        : $"new CsvSourceOptions {{ FilePath = File({Str(csv.FileSourceKey)}), SkipRows = {csv.SkipRows} }}";
                    var csvArgs = new List<string> { Str(csv.ComponentName), opts, $"new {rowTypeName}Map()", "Files()" };
                    if (divertErrorsToErrorRows) csvArgs.Add("divertErrorsToErrorRows: true");
                    w.CallWithArgs($"{assignPrefix}new CsvRowSource<{rowTypeName}>", csvArgs, ";", 160);
                    break;
                }
                case FixedWidthFlowSource fw:
                {
                    w.Line("var columns = new FixedWidthColumnFormat[]");
                    w.Line("{");
                    w.Indent();
                    foreach (var col in fw.Columns)
                    {
                        var widthArg = col.FixedWidth is int cw ? cw.ToString() : "null";
                        w.Line($"new FixedWidthColumnFormat({Str(col.PropertyName)}, {widthArg}),");
                    }
                    w.Dedent();
                    w.Line("};");
                    var opts = $"new FixedWidthSourceOptions {{ FilePath = File({Str(fw.FileSourceKey)}), SkipRows = {fw.SkipRows} }}";
                    w.CallWithArgs($"{assignPrefix}new FixedWidthRowSource<{rowTypeName}>", [Str(fw.ComponentName), opts, "columns", $"{rowTypeName}Reader.Read", "Files()"], ";", 160);
                    break;
                }
                case SqlFlowSource sql:
                {
                    if (sql.SecondaryConnectionManagerName is { } secondaryCm)
                    {
                        // Mirrors the ProgramSecondaryConnectionSqlStep case below exactly (same
                        // config section, same "throw if missing" guard) -- see SqlFlowSource's
                        // own doc comment for why no uow is passed (skip sp_bindsession, fall back
                        // to READ UNCOMMITTED, the same already-accepted tradeoff as a Lookup
                        // preload's own unbound read).
                        w.Line($"var connectionString = SqlConnectionStringFactory.Build(Config().GetSection({Str($"SecondaryConnections:{secondaryCm}")}).Get<DatabaseOptions>()");
                        w.Line($"    ?? throw new InvalidOperationException({Str($"The SecondaryConnections:{secondaryCm} configuration section is missing.")}));");
                        var secondaryOpts = SqlSourceOptionsText("connectionString", sql.CommandText);
                        w.CallWithArgs($"{assignPrefix}new SqlRowSource<{rowTypeName}>", [Str(sql.ComponentName), secondaryOpts, $"{rowTypeName}Reader.Read"], ";", 160);
                        break;
                    }
                    var opts = SqlSourceOptionsText("SqlConnectionStringFactory.Build(Db())", sql.CommandText);
                    // uow is passed through so this source can bind its own connection to the
                    // package's active transaction (see SqlRowSource's own doc comment) --
                    // without it, a later flow reading a table an earlier flow in the same run
                    // just wrote (still uncommitted) deadlocks.
                    w.CallWithArgs($"{assignPrefix}new SqlRowSource<{rowTypeName}>", [Str(sql.ComponentName), opts, $"{rowTypeName}Reader.Read", "_wholePackage ? uow : null", "ReadIsolation.ReadCommitted"], ";", 160);
                    break;
                }
                case ExcelFlowSource excel:
                {
                    var opts = $"new ExcelSourceOptions {{ FilePath = File({Str(excel.FileSourceKey)}), WorksheetName = {Str(excel.WorksheetName)}, HasHeaderRow = {(excel.HasHeaderRow ? "true" : "false")} }}";
                    if (excel.WhereFilter is { } filter)
                        w.CallWithArgs($"{assignPrefix}new FilteringRowSource<{rowTypeName}>", [Str(excel.ComponentName), $"new ExcelRowSource<{rowTypeName}>({Str(excel.ComponentName)}, {opts}, {rowTypeName}Reader.Read, Files())", $"row => {filter}"], ";", 160);
                    else
                        w.CallWithArgs($"{assignPrefix}new ExcelRowSource<{rowTypeName}>", [Str(excel.ComponentName), opts, $"{rowTypeName}Reader.Read", "Files()"], ";", 160);
                    break;
                }
                case XmlFlowSource xmlSource:
                {
                    var opts = $"new XmlSourceOptions {{ FilePath = File({Str(xmlSource.FileSourceKey)}), RowElementName = {Str(xmlSource.RowElementName)} }}";
                    w.Line($"{assignPrefix}new XmlRowSource<{rowTypeName}>({Str(xmlSource.ComponentName)}, {opts}, {rowTypeName}Reader.Read, Files());");
                    break;
                }
                case NestedUnionSideFlowSource nestedSide:
                {
                    var sorted = nestedSide.Distinct
                        ? $"new DistinctRowSource<{nestedSide.InnerRowTypeName}, {nestedSide.KeyClrType}>({Str(nestedSide.ComponentName)}, {NestedCall(nestedSide.Inner)}, row => row.{PackageGenerator.SanitizeIdentifier(nestedSide.KeyProperty)}, Comparer<{nestedSide.KeyClrType}>.Default)"
                        : $"new SortingRowSource<{nestedSide.InnerRowTypeName}, {nestedSide.KeyClrType}>({Str(nestedSide.ComponentName)}, {NestedCall(nestedSide.Inner)}, row => row.{PackageGenerator.SanitizeIdentifier(nestedSide.KeyProperty)}, Comparer<{nestedSide.KeyClrType}>.Default)";
                    var assignments = string.Join(", ", nestedSide.ColumnMap.Select(m =>
                        $"{PackageGenerator.SanitizeIdentifier(m.OuterProperty)} = row.{PackageGenerator.SanitizeIdentifier(m.InnerProperty)}"));
                    var mapped = $"new MappedRowSource<{nestedSide.InnerRowTypeName}, {nestedSide.OuterRowTypeName}>({Str(nestedSide.ComponentName)}, {sorted}, row => new {nestedSide.OuterRowTypeName} {{ {assignments} }})";
                    var counted = nestedSide.CountVariableName is { } countVariable
                        ? $"new CountingRowSource<{nestedSide.OuterRowTypeName}>({Str(nestedSide.ComponentName + ".RowCount")}, {mapped}, packageVariables, {Str(countVariable)})"
                        : mapped;
                    w.Line($"{assignPrefix}{counted};");
                    break;
                }
                case ScriptFlowSource scriptSource:
                {
                    w.Line($"{assignPrefix}new {scriptSource.ClassName}(packageVariables);");
                    break;
                }
                case MergeJoinFlowSource mj:
                {
                    var joinHelper = mergeJoinHelperBase;
                    mergeJoinHelperBase = null; // the two sides are sibling source methods (U1), see NestedCall
                    if (joinHelper is not null)
                    {
                        // The join itself lives in an internal static helper (emitted right after this
                        // source method) so a test can feed it its own left/right rows and exercise the
                        // PRODUCTION join type and mapper.
                        w.Line($"{assignPrefix}{joinHelper}_Join({NestedCall(mj.LeftSource)}, {NestedCall(mj.RightSource)});");
                        break;
                    }

                    w.Line($"{assignPrefix}new {(mj.Streaming ? "StreamingMergeJoinRowSource" : "MergeJoinRowSource")}<{mj.LeftRowTypeName}, {mj.RightRowTypeName}, {mj.KeyClrType}, {rowTypeName}>(");
                    w.Indent();
                    w.Line($"{Str(mj.ComponentName)}, {NestedCall(mj.LeftSource)}, {NestedCall(mj.RightSource)},");
                    w.Line($"{mj.MapperClassName}.LeftKey, {mj.MapperClassName}.RightKey,");
                    w.Line($"Comparer<{mj.KeyClrType}>.Default,");
                    w.Line($"MergeJoinType.{mj.JoinType},");
                    w.Line($"{mj.MapperClassName}.Map);");
                    w.Dedent();
                    break;
                }
                case UnionFlowSource union:
                {
                    w.Line(union.IsSortedInterleave
                        ? $"{assignPrefix}new MergeInterleaveRowSource<{union.RowTypeName}, {union.KeyClrType}>({Str(union.ComponentName)}, {NestedCall(union.Sides[0])}, {NestedCall(union.Sides[1])}, row => row.{PackageGenerator.SanitizeIdentifier(union.KeyPropertyName!)}, Comparer<{union.KeyClrType}>.Default);"
                        : $"{assignPrefix}new ConcatenatingRowSource<{union.RowTypeName}>({Str(union.ComponentName)}, [{string.Join(", ", union.Sides.Select(side => NestedCall(side)))}]);");
                    break;
                }
                case AggregateFlowSource agg:
                {
                    // The inner side is its own method (U1, see NestedCall); a Lookup-filtered Aggregate
                    // wraps that call in a FilteringRowSource inline, right here.
                    var aggregateSourceExpr = agg.LookupFilter is { } lookupFilter
                        ? $"new FilteringRowSource<{agg.SourceRowTypeName}>({Str(agg.ComponentName)}, {NestedCall(agg.InnerSource)}, row => {lookupUnitFieldNames[lookupFilter.LookupVariableName]}.IsMatch(row))"
                        : NestedCall(agg.InnerSource);
                    w.Blank();
                    // A single GroupBy column keeps the ORIGINAL shape byte-for-byte (a plain
                    // TKey, a plain `row => row.X`/`key` selector/projection) -- the only shape a
                    // Lookup-derived key (agg.LookupKey) ever appears with, since
                    // GenerateLookupThenAggregateFlow's own composed shape stays scoped to
                    // exactly one GroupBy column (see AggregatePlan's own doc comment). More than
                    // one uses a named C# tuple as TKey instead -- ValueTuple already implements
                    // structural equality/GetHashCode, so no new generated key type is needed.
                    var isCompositeKey = agg.GroupByColumns.Count > 1;
                    // agg.GroupByColumns[].OutputPropertyName is a raw column name, used in TWO
                    // roles here: a tuple ELEMENT name / this Aggregate row's own DECLARED
                    // property (destination side, matching AggregateRowEmitter's own resolver in
                    // the common non-collision case) and a SOURCE row reference (row.{X}, since a
                    // GroupBy column keeps the same name through the aggregation -- see
                    // AggregateGroupByFieldSpec's own construction). Both routes sanitize bare, at
                    // each use, per PackageGenerator.SanitizeIdentifier's own doc comment.
                    // No GroupBy column (2026-12): the whole input is one group, keyed by a constant
                    // int 0, and the source emits that one group even for an empty input.
                    var noGroupBy = agg.GroupByColumns.Count == 0;
                    var keyClrType = noGroupBy ? "int" : isCompositeKey
                        ? $"({string.Join(", ", agg.GroupByColumns.Select(g => $"{g.ClrType} {PackageGenerator.SanitizeIdentifier(g.OutputPropertyName)}"))})"
                        : agg.GroupByColumns[0].ClrType;
                    var keySelector = noGroupBy ? "0" : agg.LookupKey is { } lk
                        ? $"{lookupFieldNames[lk.LookupVariableName]}[row.{PackageGenerator.SanitizeIdentifier(lk.JoinInputPropertyName)}].{PackageGenerator.SanitizeIdentifier(lk.ReferenceColumnName)}"
                        : isCompositeKey
                            ? $"({string.Join(", ", agg.GroupByColumns.Select(g => $"row.{PackageGenerator.SanitizeIdentifier(g.OutputPropertyName)}"))})"
                            : $"row.{PackageGenerator.SanitizeIdentifier(agg.GroupByColumns[0].OutputPropertyName)}";
                    var accumulatorName = AggregateAccumulatorEmitter.ClassNameFor(rowTypeName);
                    w.Line($"{assignPrefix}new AccumulatingAggregateRowSource<{agg.SourceRowTypeName}, {keyClrType}, {accumulatorName}, {rowTypeName}>(");
                    w.Indent();
                    w.Line($"{Str(agg.ComponentName)},");
                    w.Line($"{aggregateSourceExpr},");
                    if (aggregateHelperBase is { } helperBase && agg.LookupKey is null)
                    {
                        // The key selector lives in an internal static method (emitted right after this
                        // source method, see EmitSourceMethod) so a test can call the production logic.
                        w.Line($"{helperBase}_GroupKey,");
                    }
                    else
                    {
                        w.Line($"row => {keySelector},");
                    }
                    w.Line($"() => new {accumulatorName}(),");
                    w.Line("(acc, r) => { acc.Add(r); return acc; },");
                    w.Line(noGroupBy ? "(key, acc) => acc.ToRow(key),"  : "(key, acc) => acc.ToRow(key));");
                    if (noGroupBy) w.Line("emitWhenEmpty: true);");
                    w.Dedent();
                    break;
                }
                case BatchedLookupPrefetchFlowSource prefetch:
                {
                    // P2.5 (Appendix E.4): the prefetch wraps the raw source, so every batch's reference
                    // rows are published before that batch's rows reach a filter or transform. The
                    // runtime check keeps FullCache/KeySet runs on the inner source unchanged.
                    var cacheField = lookupFieldNames[prefetch.Lookup.VariableName];
                    var batchedName = prefetch.Lookup.VariableName + "Batched";
                    var cacheClass = prefetch.Lookup.CacheClassName;
                    var keyType = prefetch.Lookup.KeyClrType;
                    w.OpenBlock($"IRowSource<{rowTypeName}> BuildPrefetchInner()");
                    w.Line($"return {NestedCall(prefetch.InnerSource)};");
                    w.CloseBlock();
                    w.Blank();
                    w.Line($"{assignPrefix}{cacheField} is BatchedLookupCache<{keyType}, {cacheClass}.ReferenceRow> {batchedName}");
                    w.Indent();
                    w.Line($"? new BatchedLookupPrefetchSource<{rowTypeName}, {keyType}, {cacheClass}.ReferenceRow>({Str(prefetch.Lookup.LookupName)}, BuildPrefetchInner(),");
                    w.Line($"    r => r.{PackageGenerator.SanitizeIdentifier(prefetch.JoinInputPropertyName)},");
                    w.Line($"    (keys, c) => {cacheClass}.FetchAsync(SqlConnectionStringFactory.Build(Db()), keys, c), {batchedName},");
                    w.Line($"    Config().GetValue<int>({Str("Lookups:" + prefetch.Lookup.LookupName + ":BatchSize")}, BatchedLookupDefaultBatchSize))");
                    w.Line(": BuildPrefetchInner();");
                    w.Dedent();
                    break;
                }
                case LookupNoMatchFilteredFlowSource noMatch:
                {
                    w.Line($"{assignPrefix}new FilteringRowSource<{rowTypeName}>({Str(noMatch.ComponentName)}, {NestedCall(noMatch.InnerSource)}, row => !{lookupUnitFieldNames[noMatch.LookupVariableName]}.IsMatch(row));");
                    break;
                }
            }
        }

        // Phase 6: a path resolved from a connection manager (the evidenced shape) is read from
        // appsettings.json at runtime via File(key) instead of an embedded, client-machine-
        // specific absolute literal; the object-model-confirmed-but-never-evidenced literal form
        // (no connection manager behind it at all) still falls back to the literal text.
        string FileSystemPathExpr(string path, string? connectionName) =>
            connectionName is null ? Str(path) : $"File({Str(connectionName)})";

        string FileSystemActionExpr(FileSystemActionPlan action) =>
            $"new FileSystemPreLoadAction(FileSystemOperation.{action.Operation}, {FileSystemPathExpr(action.SourcePath, action.SourceConnectionName)}, {(action.DestinationPath is null ? "null" : FileSystemPathExpr(action.DestinationPath, action.DestinationConnectionName))}, {(action.Overwrite ? "true" : "false")})";

        string StepDisplayName(ProgramStep step) => step switch
        {
            ProgramFlowStep f => f.Flow.StepName,
            ProgramSqlStep s => s.StepName,
            ProgramSecondaryConnectionSqlStep s => s.StepName,
            ProgramScriptTaskStep s => s.StepName,
            ProgramFileSystemStep s => s.StepName,
            ProgramForEachFileLoopStep s => s.StepName,
            ProgramForEachDataFlowLoopStep s => s.StepName,
            ProgramForLoopStep s => s.StepName,
            ProgramConditionalSplitStep s => s.StepName,
            ProgramMulticastStep s => s.StepName,
            ProgramScdStep s => s.StepName,
            ProgramOleDbCommandStep s => s.StepName,
            ProgramExpressionStep s => s.StepName,
            _ => throw new InvalidOperationException($"Unhandled ProgramStep type {step.GetType().Name}"),
        };

        // ----- the container tree -----

        var methods = new CodeWriter();
        methods.Indent(); // one level in, matching "inside the class body"

        // Phase 4: every pipeline component -- not just every task -- gets its own INTERNAL
        // method, so it's independently constructible (and later, testable) in isolation. Written
        // into a SEPARATE writer from `methods` because a component method is discovered and
        // emitted WHILE its owning task method is still open (e.g. while writing DFT_ExcelImport's
        // own body) -- interleaving into the same writer would corrupt DFT_ExcelImport's own
        // indent/brace nesting. Spliced in after every task method once the whole tree is walked.
        var componentMethods = new CodeWriter();
        componentMethods.Indent();

        // U1 (Wave U): every nested side of a composite source is emitted as its own method BEFORE the
        // composite that calls it -- a method cannot open inside another method's block, so this runs
        // ahead of the composite's own OpenBlock. Depth-first, so a composite side gets its own sides
        // first. A Batched Lookup prefetch stays an inline wrapper, but a composite inside it still
        // gets its sides emitted here.
        void PreEmitNestedSources(FlowSourceSpec source, string rowTypeName)
        {
            switch (source)
            {
                case MergeJoinFlowSource mj:
                    EnsureNestedSourceMethod(mj.LeftSource, mj.LeftRowTypeName);
                    EnsureNestedSourceMethod(mj.RightSource, mj.RightRowTypeName);
                    break;
                case UnionFlowSource union:
                    foreach (var side in union.Sides)
                        EnsureNestedSourceMethod(side, union.RowTypeName);
                    break;
                case NestedUnionSideFlowSource nestedSide:
                    EnsureNestedSourceMethod(nestedSide.Inner, nestedSide.InnerRowTypeName);
                    break;
                case AggregateFlowSource agg:
                    EnsureNestedSourceMethod(agg.InnerSource, agg.SourceRowTypeName);
                    break;
                case LookupNoMatchFilteredFlowSource noMatch:
                    EnsureNestedSourceMethod(noMatch.InnerSource, rowTypeName);
                    break;
                case BatchedLookupPrefetchFlowSource prefetch:
                    // U5: the inner source is its own method (so it gets the Phase 6.9 {Method}FakeOverride seam),
                    // called from the prefetch wrapper below rather than inlined.
                    EnsureNestedSourceMethod(prefetch.InnerSource, rowTypeName);
                    break;
            }
        }

        void EnsureNestedSourceMethod(FlowSourceSpec child, string childRowTypeName)
        {
            if (!nestedSourceMethodNames.ContainsKey(child))
                EmitSourceMethod(childRowTypeName, child);
        }

        // Only a SqlFlowSource (or a composite that nests one -- Merge Join/Union/Aggregate can
        // all have a SQL side) needs `uow`, to bind its own connection to the package's active
        // transaction (see SqlRowSource's own doc comment). Csv/FixedWidth/Excel read from a file
        // and never touch it -- declaring an unused `uow` parameter on every source method
        // regardless would be a real, visible wart in generated code meant to be read and reviewed.
        // concreteReturnTypeName/divertErrorsToErrorRows: only ever set by the ProgramFlowStep
        // case below, when flow.ErrorOutputRoute is configured -- a flow's own buffered error
        // rows (CsvRowSource<T>.ErrorRows) are only reachable from the CALL SITE if the method's
        // own DECLARED return type is the concrete CsvRowSource<T>, not the IRowSource<T>
        // interface every other source method keeps (var takes a method's DECLARED return type,
        // never its runtime type). Every other caller leaves both null/false, so this is a no-op
        // for every existing fixture/real package.
        // P3.6: the XML summary and the domain-mode trace tag go directly above the member they
        // describe. The summary is written in both naming modes; the tag only in domain mode.
        void EmitTrace(CodeWriter target, string? summary, string? ssisName, string? kind)
        {
            if (summary is not null) target.DocSummary(XmlEscape(summary));
            if (request.Naming is not null && ssisName is not null)
                target.Line(kind is null ? $"[SsisComponent({Str(ssisName)})]" : $"[SsisComponent({Str(ssisName)}, {Str(kind)})]");
        }
        // One failure or event handler as an isolated try/catch, run after the rollback. A long SQL
        // statement is wrapped; the catch keeps a throwing handler from replacing the original failure.
        void EmitHandlerTryCatch(CodeWriter target, FailureHandlerPlan handler)
        {
            target.OpenBlock("try");
            target.CallWithArgs("await uow.ExecuteSqlWithoutTransactionAsync", [ProgramEmitter.CSharpSqlLiteral(handler.Sql, "    "), "CancellationToken.None"], ";", 160);
            target.Line($"handlersRun.Add({Str(handler.TaskName)});");
            target.CloseBlock();
            target.OpenBlock("catch (Exception hEx)");
            target.CallWithArgs("Logger.LogError", ["hEx", "\"{Package}: failure handler {Handler} itself failed; the original failure stands\"", "PackageName", Str(handler.TaskName)], ";", 160);
            target.CloseBlock();
        }

        string EmitSourceMethod(string rowTypeName, FlowSourceSpec source, string? concreteReturnTypeName = null, bool divertErrorsToErrorRows = false)
        {
            // A component's own SSIS object name is free text ("OLE DB Source" -- the exact
            // schema default nobody renames, per PackageGenerator.SanitizeIdentifier's own doc
            // comment) and not necessarily a valid C# identifier.
            var name = Reserve(DomainSourceName(source) ?? PackageGenerator.SanitizeIdentifier(source.ComponentName));
            var needsUow = SourceNeedsUow(source);
            var signature = MethodSignatures.ForSource(name, rowTypeName, needsUow, concreteReturnTypeName);
            // Phase 6.9: a direct (non-secondary-connection) SQL source or an Excel source gets a
            // test-only override seam -- checked FIRST inside the method body, before anything
            // that would open a real connection/file, so a happy-path test can substitute a
            // FakeRowSource<T> with zero production-path change when the seam is left null (see
            // ComponentMethodEntry.FakeOverrideNamespaceSuffix's own doc comment for why exactly
            // these two shapes and not the others).
            var fakeOverrideNamespace = source switch
            {
                SqlFlowSource { SecondaryConnectionManagerName: null } => "Sql",
                ExcelFlowSource => "Excel",
                XmlFlowSource => "Xml",
                _ => (string?)null,
            };
            // U1: registered BEFORE this source's own nested sides are emitted, so a composite is
            // listed ahead of its sides in the inventory (PackageGenerator's per-row-type lookups take
            // the first match, which must be the composite). The memo entry lets its parent call it.
            nestedSourceMethodNames[source] = name;
            inventory.Add(new ComponentMethodEntry("Source", source.ComponentName, name, signature, rowTypeName, FakeOverrideNamespaceSuffix: fakeOverrideNamespace));
            PreEmitNestedSources(source, rowTypeName);
            if (fakeOverrideNamespace is not null)
            {
                componentMethods.Line($"/// <summary>Test-only seam -- when set, <c>{name}()</c> returns this instead of");
                componentMethods.Line("/// constructing the real row source, so a fakes-only happy-path RunAsync test can");
                componentMethods.Line("/// exercise this flow with no real connectivity at all. Always null in production.</summary>");
                componentMethods.Line($"internal Func<IRowSource<{rowTypeName}>>? {name}FakeOverride {{ get; set; }}");
                componentMethods.Blank();
            }
            EmitTrace(componentMethods, null, source.ComponentName, SourceComponentKind(source));
            componentMethods.OpenBlock(signature);
            if (fakeOverrideNamespace is not null)
            {
                componentMethods.Line($"if ({name}FakeOverride is {{ }} fake) return fake();");
                componentMethods.Blank();
            }
            var plainAggregate = source as AggregateFlowSource is { LookupKey: null } ? (AggregateFlowSource)source : null;
            aggregateHelperBase = plainAggregate is not null ? name : null;
            var topMergeJoin = source as MergeJoinFlowSource;
            mergeJoinHelperBase = topMergeJoin is not null ? name : null;
            EmitSource(componentMethods, rowTypeName, source, "return ", divertErrorsToErrorRows);
            aggregateHelperBase = null;
            mergeJoinHelperBase = null;
            componentMethods.CloseBlock();
            componentMethods.Blank();
            if (topMergeJoin is not null)
            {
                var joinHeader = $"internal static IRowSource<{rowTypeName}> {name}_Join(IRowSource<{topMergeJoin.LeftRowTypeName}> left, IRowSource<{topMergeJoin.RightRowTypeName}> right)";
                if (componentMethods.IndentColumns + joinHeader.Length <= 160)
                    componentMethods.OpenBlock(joinHeader);
                else
                {
                    componentMethods.Line($"internal static IRowSource<{rowTypeName}> {name}_Join(");
                    componentMethods.Indent();
                    componentMethods.Line($"IRowSource<{topMergeJoin.LeftRowTypeName}> left,");
                    componentMethods.Line($"IRowSource<{topMergeJoin.RightRowTypeName}> right)");
                    componentMethods.Dedent();
                    componentMethods.Line("{");
                    componentMethods.Indent();
                }
                componentMethods.Line($"return new {(topMergeJoin.Streaming ? "StreamingMergeJoinRowSource" : "MergeJoinRowSource")}<{topMergeJoin.LeftRowTypeName}, {topMergeJoin.RightRowTypeName}, {topMergeJoin.KeyClrType}, {rowTypeName}>(");
                componentMethods.Indent();
                componentMethods.Line($"{Str(topMergeJoin.ComponentName)}, left, right,");
                componentMethods.Line($"{topMergeJoin.MapperClassName}.LeftKey, {topMergeJoin.MapperClassName}.RightKey,");
                componentMethods.Line($"Comparer<{topMergeJoin.KeyClrType}>.Default,");
                componentMethods.Line($"MergeJoinType.{topMergeJoin.JoinType},");
                componentMethods.Line($"{topMergeJoin.MapperClassName}.Map);");
                componentMethods.Dedent();
                componentMethods.CloseBlock();
                componentMethods.Blank();
            }
            if (plainAggregate is not null)
            {
                var isComposite = plainAggregate.GroupByColumns.Count > 1;
                var helperNoGroupBy = plainAggregate.GroupByColumns.Count == 0;
                var keyClr = helperNoGroupBy ? "int" : isComposite
                    ? $"({string.Join(", ", plainAggregate.GroupByColumns.Select(g => $"{g.ClrType} {PackageGenerator.SanitizeIdentifier(g.OutputPropertyName)}"))})"
                    : plainAggregate.GroupByColumns[0].ClrType;
                var keyExpr = helperNoGroupBy ? "0" : isComposite
                    ? $"({string.Join(", ", plainAggregate.GroupByColumns.Select(g => $"row.{PackageGenerator.SanitizeIdentifier(g.OutputPropertyName)}"))})"
                    : $"row.{PackageGenerator.SanitizeIdentifier(plainAggregate.GroupByColumns[0].OutputPropertyName)}";
                componentMethods.OpenBlock($"internal static {keyClr} {name}_GroupKey({plainAggregate.SourceRowTypeName} row)");
                componentMethods.Line($"return {keyExpr};");
                componentMethods.CloseBlock();
                componentMethods.Blank();
            }
            return name;
        }

        // Mirrors SourceNeedsUow's own decision at the CALL site -- a source method that declared
        // no `uow` parameter must be called with no argument either, or it won't compile.
        string SourceCallArgs(FlowSourceSpec source) => SourceNeedsUow(source) ? "uow" : "";

        // Every destination component now carries its own real SSIS object name all the way
        // through FlowSinkSpec.ComponentName (added for the 1-to-1 component-to-function mapping
        // round), so the generated sink method is named after the real component
        // ("OLEDST_CustomerEnriched") rather than "{Entity}Destination" -- the same traceability a
        // source method already had. RedirectingSqlFlowSink still needs special handling because
        // it names TWO components (primary + error) from one FlowSinkSpec value, which is why it's
        // still checked first.
        // U2 (Wave U): one generated sink method per SQL destination component, memoised by its
        // component name, so a destination reached through several branches (a Conditional Split,
        // Multicast, SCD or loop body alike) is ONE method that every branch calls.
        var sqlSinkMethodByComponent = new Dictionary<string, string>(StringComparer.Ordinal);
        string EmitSinkMethod(string entityName, FlowSinkSpec sink)
        {
            if (sink is RedirectingSqlFlowSink redirect)
            {
                var primaryName = Reserve(request.Naming is null ? PackageGenerator.SanitizeIdentifier(redirect.PrimaryComponentName) : DomainDestinationName(redirect.PrimaryComponentName, entityName));
                var primarySignature = MethodSignatures.ForSink(primaryName, entityName);
                EmitTrace(componentMethods, null, redirect.PrimaryComponentName, null);
                componentMethods.OpenBlock(primarySignature);
                componentMethods.Line($"return new RedirectingSqlSink<{entityName}, {redirect.ErrorEntityName}>(");
                componentMethods.Indent();
                var errorName = Reserve(request.Naming is null ? PackageGenerator.SanitizeIdentifier(redirect.ErrorComponentName) : DomainDestinationName(redirect.ErrorComponentName, redirect.ErrorEntityName));
                componentMethods.Line($"{errorName}(), {redirect.ErrorMapClassName}.Map, Log<RedirectingSqlSink<{entityName}, {redirect.ErrorEntityName}>>());");
                componentMethods.Dedent();
                componentMethods.CloseBlock();
                componentMethods.Blank();
                inventory.Add(new ComponentMethodEntry("Sink", redirect.PrimaryComponentName, primaryName, primarySignature, EntityName: entityName));

                var errorSignature = MethodSignatures.ForSink(errorName, redirect.ErrorEntityName);
                EmitTrace(componentMethods, null, redirect.ErrorComponentName, null);
                componentMethods.OpenBlock(errorSignature);
                componentMethods.Line($"return new SqlBulkSink<{redirect.ErrorEntityName}>({BulkOptionsExpr(redirect.ErrorComponentName)}, Log<SqlBulkSink<{redirect.ErrorEntityName}>>());");
                componentMethods.CloseBlock();
                componentMethods.Blank();
                inventory.Add(new ComponentMethodEntry("Sink", redirect.ErrorComponentName, errorName, errorSignature, EntityName: redirect.ErrorEntityName));

                return primaryName;
            }

            var isSqlSink = sink is SqlFlowSink;
            // Keyed by component name AND entity: the same destination reached through several
            // branches shares one method, but two different flows that each keep SSIS's default
            // "OLE DB Destination" name write DIFFERENT tables and must not share one (2026-12 --
            // the first flow's table would silently win and the second would not compile).
            var sinkKey = sink.ComponentName + "\u0001" + entityName;
            if (isSqlSink && sqlSinkMethodByComponent.TryGetValue(sinkKey, out var existingName)) return existingName;
            var name = Reserve(request.Naming is null ? PackageGenerator.SanitizeIdentifier(sink.ComponentName) : DomainDestinationName(sink.ComponentName, entityName));
            var signature = MethodSignatures.ForSink(name, entityName);
            EmitTrace(componentMethods, null, sink.ComponentName, SinkComponentKind(sink));
            componentMethods.OpenBlock(signature);
            EmitSinkConstruction(componentMethods, entityName, sink, "return ");
            componentMethods.CloseBlock();
            componentMethods.Blank();
            inventory.Add(new ComponentMethodEntry("Sink", sink.ComponentName, name, signature, EntityName: entityName));
            if (isSqlSink) sqlSinkMethodByComponent[sinkKey] = name;
            return name;
        }

        // U2: a call expression for a SQL destination's own generated sink method, or -- when the
        // component has no name to key a method by -- the inline construction it replaces.
        string SqlSinkExpr(string entityName, string? destinationName) =>
            destinationName is null
                ? $"new SqlBulkSink<{entityName}>({BulkOptionsExpr(null)}, Log<SqlBulkSink<{entityName}>>())"
                : $"{EmitSinkMethod(entityName, new SqlFlowSink(destinationName))}()";

        string EmitStepMethod(ProgramStep step)
        {
            // StepDisplayName is the raw SSIS task/component display name (e.g. "DFT - Load
            // Customers") -- free text a designer author can type anything into, not a valid C#
            // method name. Sanitized here the same way PackageGenerator.SanitizeIdentifier already
            // sanitizes an entity/component name everywhere else in this emitter; the raw name is
            // still used, unsanitized, wherever this step's own runtime label string is emitted
            // (Str(flow.StepName) etc., below) -- only the IDENTIFIER position needs this.
            var methodName = Reserve(DomainTaskName(StepDisplayName(step)) ?? PackageGenerator.SanitizeIdentifier(StepDisplayName(step)));
            var signature = MethodSignatures.ForStepOrContainer(methodName);
            EmitTrace(methods, step.Trace?.Summary, step.Trace?.SsisName, step.Trace?.ComponentKind);
            methods.OpenBlock(signature);

            switch (step)
            {
                case ProgramFlowStep { Flow: var flow }:
                {
                    // P2.5: a Batched-capable Lookup flow's source gets the prefetch wrapper.
                    var flowSource = flow.Lookup is { BatchSupported: true } batchLookup
                        ? WrapForBatchedLookup(flow.Source, batchLookup)
                        : flow.Source;
                    string sourceMethodName;
                    if (flow.ErrorOutputRoute is not null)
                    {
                        // The concrete CsvRowSource<T> return type is what makes .ErrorRows
                        // visible at the call site below -- var takes a method's DECLARED return
                        // type, never its runtime type, and every other source method keeps the
                        // interface (IRowSource<T>) for every other flow.
                        sourceMethodName = EmitSourceMethod(flow.RowTypeName, flowSource,
                            concreteReturnTypeName: $"CsvRowSource<{flow.RowTypeName}>", divertErrorsToErrorRows: true);
                        methods.Line($"var csvSource = {sourceMethodName}({SourceCallArgs(flowSource)});");
                        methods.Line($"IRowSource<{flow.RowTypeName}> source = csvSource;");
                    }
                    else
                    {
                        sourceMethodName = EmitSourceMethod(flow.RowTypeName, flowSource);
                        methods.Line($"var source = {sourceMethodName}({SourceCallArgs(flowSource)});");
                    }
                    if (flow.SortKey is { } sortKey)
                        methods.Line($"source = new SortingRowSource<{flow.RowTypeName}, {sortKey.KeyClrType}>({Str(flow.StepName + ".Sort")}, source, row => row.{PackageGenerator.SanitizeIdentifier(sortKey.KeyColumnName)}, Comparer<{sortKey.KeyClrType}>.Default);");
                    foreach (var variableName in flow.RowCountVariableNames ?? [])
                        methods.Line($"source = new CountingRowSource<{flow.RowTypeName}>({Str(flow.StepName + ".RowCount")}, source, packageVariables, {Str(variableName)});");
                    var transformExpr = flow.Lookup is { } flowLookup && flow.TransformNeedsLookupCache
                        ? $"new {flow.TransformClassName}({lookupUnitFieldNames[flowLookup.VariableName]})"
                        : $"new {flow.TransformClassName}()";
                    methods.Line($"var transform = {transformExpr};");
                    var sinkMethodName = EmitSinkMethod(flow.EntityName, flow.Sink);
                    methods.Line($"var sink = {sinkMethodName}();");
                    methods.Blank();
                    methods.CallWithArgs($"var step = new DataFlowStep<{flow.RowTypeName}, {flow.EntityName}>", [Str(flow.StepName), "source", "transform", "sink", $"Log<DataFlowStep<{flow.RowTypeName}, {flow.EntityName}>>()", "failOnEmptySource: Pipeline().FailOnEmptySource"], ";");
                    methods.Line("_results.Add(await step.RunAsync(uow, _load, ct));");

                    if (flow.ErrorOutputRoute is { } errorRoute)
                    {
                        // Safe to read only NOW -- DataFlowStep.RunAsync enumerates source.ReadAsync()
                        // to completion internally before returning, the same timing
                        // MulticastStep's own buffer-then-flush branches already rely on.
                        methods.Blank();
                        var errorSinkMethodName = EmitSinkMethod(errorRoute.ErrorEntityName, errorRoute.ErrorSink);
                        methods.Line($"var errorTransform = new {errorRoute.ErrorTransformClassName}();");
                        methods.Line($"var errorSink = {errorSinkMethodName}();");
                        methods.Line($"var errorBranch = new ConditionalSplitBranch<{errorRoute.ErrorRowTypeName}, {errorRoute.ErrorEntityName}>({Str(flow.StepName + ".ErrorOutput")}, errorTransform, errorSink);");
                        methods.Line("var errorRowNumber = 0L;");
                        methods.OpenBlock("foreach (var raw in csvSource.ErrorRows)");
                        methods.Line($"var errorRow = new {errorRoute.ErrorRowTypeName}(raw.RawRow, raw.ErrorCode, raw.ErrorColumn);");
                        methods.Line("var errorCtx = new RowContext(++errorRowNumber, _load.StartedAtUtc, csvSource.Name, _load.StartedAtLocal) { Variables = packageVariables };");
                        methods.Line("errorBranch.Add(errorRow, in errorCtx);");
                        methods.CloseBlock();
                        methods.Line("var errorWritten = await errorBranch.FlushAsync(uow, ct);");
                        methods.Line($"_results.Add(new StepResult({Str(flow.StepName + ".ErrorOutput")}, errorRowNumber, errorWritten, TimeSpan.Zero));");
                    }
                    break;
                }
                case ProgramSqlStep sqlStep:
                    methods.Line($"var step = new ExecuteSqlStep({Str(sqlStep.StepName)}, {sqlStep.StatementClassName}.BuildStatement(), Log<ExecuteSqlStep>());");
                    methods.Line("_results.Add(await step.RunAsync(uow, _load, ct));");
                    break;
                case ProgramExpressionStep exprStep:
                    // The assignment lambda closes over the class-level `packageVariables` field
                    // directly (see Etl.Core.Pipeline.ExpressionTaskStep's own doc comment for why
                    // this type takes a plain Action, not Action<PackageVariables>).
                    methods.Line($"var step = new ExpressionTaskStep({Str(exprStep.StepName)}, () => packageVariables.Set({Str(exprStep.SsisVariableName)}, {exprStep.CSharpValueExpression}), Log<ExpressionTaskStep>());");
                    methods.Line("_results.Add(await step.RunAsync(uow, _load, ct));");
                    break;
                case ProgramSecondaryConnectionSqlStep secStep:
                    methods.Line($"var connectionString = SqlConnectionStringFactory.Build(Config().GetSection({Str($"SecondaryConnections:{secStep.ConnectionManagerName}")}).Get<DatabaseOptions>()");
                    methods.Line($"    ?? throw new InvalidOperationException({Str($"The SecondaryConnections:{secStep.ConnectionManagerName} configuration section is missing.")}));");
                    methods.CallWithArgs("var step = new SecondaryConnectionSqlStep", [Str(secStep.StepName), Str(secStep.ConnectionManagerName), "connectionString", $"{secStep.StatementClassName}.BuildStatement()", "Log<SecondaryConnectionSqlStep>()"], ";", 160);
                    methods.Line("_results.Add(await step.RunAsync(uow, _load, ct));");
                    break;
                case ProgramScriptTaskStep scriptStep:
                    methods.Line($"var step = new {scriptStep.ClassName}(packageVariables, services);");
                    methods.Line("_results.Add(await step.RunAsync(uow, _load, ct));");
                    break;
                case ProgramFileSystemStep fsStep:
                    methods.CallWithArgs("var step = new FileSystemStep", [Str(fsStep.StepName), FileSystemActionExpr(fsStep.Action), "Log<FileSystemStep>()", "Files()"], ";", 160);
                    methods.Line("_results.Add(await step.RunAsync(uow, _load, ct));");
                    break;
                case ProgramForEachFileLoopStep loopStep:
                    methods.Line("var step = new ForEachLoopStep(");
                    methods.Indent();
                    methods.Line($"{Str(loopStep.StepName)},");
                    methods.Line($"new ForEachFileLoopAction(File({Str(loopStep.FileSourceKey)}), {Str(loopStep.FileSpec)}, {(loopStep.Recurse ? "true" : "false")}, ForEachFileNameMode.{loopStep.NameMode}),");
                    methods.Line($"{loopStep.CurrentFileParamName} => {loopStep.StatementClassName}.BuildStatement({loopStep.CurrentFileParamName}),");
                    methods.Line("Log<ForEachLoopStep>(), Files(), Pipeline().LogParameterValues);");
                    methods.Dedent();
                    methods.Line("_results.Add(await step.RunAsync(uow, _load, ct));");
                    break;
                case ProgramForEachDataFlowLoopStep dfStep:
                    methods.Line($"var step = new ForEachFileDataFlowStep<{dfStep.RowTypeName}, {dfStep.EntityName}>(");
                    methods.Indent();
                    methods.Line($"{Str(dfStep.StepName)},");
                    methods.Line($"new ForEachFileLoopAction(File({Str(dfStep.FileSourceKey)}), {Str(dfStep.FileSpec)}, {(dfStep.Recurse ? "true" : "false")}, ForEachFileNameMode.{dfStep.NameMode}),");
                    methods.Line($"{dfStep.CurrentFileParamName} => new CsvRowSource<{dfStep.RowTypeName}>({Str(dfStep.SourceComponentName)}, new CsvSourceOptions {{ FilePath = {dfStep.FilePathExpression} }}, new {dfStep.RowTypeName}Map(), Files()),");
                    methods.Line($"new {dfStep.TransformClassName}(),");
                    // A ForEach-Data-Flow-Loop is always SQL-sunk -- PlanForEachDataFlowLoop's own
                    // gate requires it, matching the old emitter's usesSql-detection comment.
                    methods.Line($"{SqlSinkExpr(dfStep.EntityName, dfStep.DestinationComponentName)},");
                    methods.Line($"Log<DataFlowStep<{dfStep.RowTypeName}, {dfStep.EntityName}>>(),");
                    methods.Line("Files(),");
                    methods.Line("failOnEmptySource: Pipeline().FailOnEmptySource);");
                    methods.Dedent();
                    methods.Line("_results.Add(await step.RunAsync(uow, _load, ct));");
                    break;
                case ProgramForLoopStep forStep:
                {
                    // Init/Eval/Assign are plain parameterless delegates closing over the
                    // class-level packageVariables field directly (see
                    // Etl.Core.Pipeline.ForLoopStep<TRow,TEntity>'s own doc comment, mirroring
                    // ExpressionTaskStep's own established shape) -- Init is omitted entirely
                    // when the container declared none (ForLoopPlan.InitCSharpExpression is
                    // null), leaving the counter's own already-seeded design-time default as-is.
                    var setCounter = $"packageVariables.Set({Str(forStep.CounterVariableName)}, {{0}})";
                    methods.Line($"var step = new ForLoopStep<{forStep.RowTypeName}, {forStep.EntityName}>(");
                    methods.Indent();
                    methods.Line($"{Str(forStep.StepName)},");
                    methods.Line(forStep.InitCSharpExpression is { } init
                        ? "() => " + string.Format(setCounter, init) + ","
                        : "null,");
                    methods.Line($"() => {forStep.EvalCSharpPredicate},");
                    methods.Line($"() => {string.Format(setCounter, forStep.AssignCSharpValueExpression)},");
                    methods.Line($"() => new CsvRowSource<{forStep.RowTypeName}>({Str(forStep.SourceComponentName)}, new CsvSourceOptions {{ FilePath = {forStep.FilePathExpression} }}, new {forStep.RowTypeName}Map(), Files()),");
                    methods.Line($"new {forStep.TransformClassName}(),");
                    // A For Loop Container's own body is always SQL-sunk -- PlanForLoop's own
                    // gate requires a fast-load-configured, non-Flat-File destination.
                    methods.Line($"{SqlSinkExpr(forStep.EntityName, forStep.DestinationComponentName)},");
                    methods.Line($"Log<DataFlowStep<{forStep.RowTypeName}, {forStep.EntityName}>>(),");
                    methods.Line("failOnEmptySource: Pipeline().FailOnEmptySource);");
                    methods.Dedent();
                    methods.Line("_results.Add(await step.RunAsync(uow, _load, ct));");
                    break;
                }
                case ProgramConditionalSplitStep splitStep:
                {
                    var splitSourceMethodName = EmitSourceMethod(splitStep.RowTypeName, splitStep.Source);
                    methods.Line($"var source = {splitSourceMethodName}({SourceCallArgs(splitStep.Source)});");
                    var splitBranches = new CodeWriter();
                    splitBranches.Line("[");
                    splitBranches.Indent();
                    for (var i = 0; i < splitStep.Branches.Count; i++)
                    {
                        var branch = splitStep.Branches[i];
                        var comma = i < splitStep.Branches.Count - 1 ? "," : "";
                        if (branch.Discarded)
                        {
                            // An unconnected split output: SSIS drops these rows. Kept in the list so
                            // the router's branch index still lines up.
                            splitBranches.Line($"{WrapCounting(splitStep.RowTypeName, $"new DiscardBranch<{splitStep.RowTypeName}>({Str(branch.OutputName)})", branch.RowCountVariables)}{comma}");
                            continue;
                        }
                        // Constructed directly, not resolved by type -- two or more branches CAN
                        // share EntityName (a Union All remerge), in which case they'd all close
                        // over the same generic transform registration if this were DI-resolved;
                        // a generated transform class never has constructor dependencies, so
                        // `new` is always safe and simpler.
                        var splitCountOpen = string.Concat((branch.RowCountVariables ?? []).Select(v => $"new CountingBranch<{splitStep.RowTypeName}>("));
                        var splitCountClose = string.Concat((branch.RowCountVariables ?? []).AsEnumerable().Reverse().Select(v => $", packageVariables, {Str(v)})"));
                        splitBranches.Line($"{splitCountOpen}new ConditionalSplitBranch<{splitStep.RowTypeName}, {branch.EntityName}>(");
                        splitBranches.Indent();
                        splitBranches.Line($"{Str(branch.OutputName)},");
                        splitBranches.Line($"new {branch.TransformClassName}(),");
                        splitBranches.Line($"{SqlSinkExpr(branch.EntityName, branch.DestinationComponentName)}){splitCountClose}{comma}");
                        splitBranches.Dedent();
                    }
                    splitBranches.Dedent();
                    splitBranches.Line("]");
                    methods.CallWithArgs($"var step = new ConditionalSplitStep<{splitStep.RowTypeName}>",
                        [Str(splitStep.StepName), "source", $"new {splitStep.RouterClassName}()", string.Join("\n", splitBranches.Lines),
                         $"Log<ConditionalSplitStep<{splitStep.RowTypeName}>>()", "flushThreshold: Pipeline().BranchFlushRows", "failOnEmptySource: Pipeline().FailOnEmptySource"], ";");
                    methods.Line("_results.Add(await step.RunAsync(uow, _load, ct));");
                    break;
                }
                case ProgramMulticastStep multicastStep:
                {
                    var multicastSourceMethodName = EmitSourceMethod(multicastStep.RowTypeName, multicastStep.Source);
                    methods.Line($"var source = {multicastSourceMethodName}({SourceCallArgs(multicastStep.Source)});");
                    var multicastBranches = new CodeWriter();
                    multicastBranches.Line("[");
                    multicastBranches.Indent();
                    for (var i = 0; i < multicastStep.Branches.Count; i++)
                    {
                        var branch = multicastStep.Branches[i];
                        var comma = i < multicastStep.Branches.Count - 1 || multicastStep.CountOnlyBranches is { Count: > 0 } ? "," : "";
                        var sinkExpr = branch.Sink is FlatFileFlowSink ffs
                            ? FlatFileSinkText(branch.EntityName, ffs, multicastBranches.IndentColumns)
                            : SqlSinkExpr(branch.EntityName, branch.Sink.ComponentName);
                        // A leaf of a Conditional Split behind this Multicast: wrapped so it only gets
                        // the rows the split's router selects for it (RoutedBranch, Etl.Core).
                        var routed = branch.RouteIndex >= 0 && multicastStep.RouterClassName is not null;
                        var mcCountOpen = string.Concat((branch.RowCountVariables ?? []).Select(v => $"new CountingBranch<{multicastStep.RowTypeName}>("));
                        var mcCountClose = string.Concat((branch.RowCountVariables ?? []).AsEnumerable().Reverse().Select(v => $", packageVariables, {Str(v)})"));
                        multicastBranches.Line(routed
                            ? $"new RoutedBranch<{multicastStep.RowTypeName}>({mcCountOpen}new ConditionalSplitBranch<{multicastStep.RowTypeName}, {branch.EntityName}>("
                            : $"{mcCountOpen}new ConditionalSplitBranch<{multicastStep.RowTypeName}, {branch.EntityName}>(");
                        multicastBranches.Indent();
                        multicastBranches.Line($"{Str(branch.OutputName)},");
                        multicastBranches.Line($"new {branch.TransformClassName}(),");
                        multicastBranches.Line(routed
                            ? $"{sinkExpr}){mcCountClose}, new {multicastStep.RouterClassName}(), {branch.RouteIndex}){comma}"
                            : $"{sinkExpr}){mcCountClose}{comma}");
                        multicastBranches.Dedent();
                    }
                    var countOnlyList = multicastStep.CountOnlyBranches ?? [];
                    for (var ci = 0; ci < countOnlyList.Count; ci++)
                    {
                        var countOnly = countOnlyList[ci];
                        multicastBranches.Line($"{WrapCounting(multicastStep.RowTypeName, $"new DiscardBranch<{multicastStep.RowTypeName}>({Str(countOnly.OutputName)})", countOnly.RowCountVariables)}{(ci < countOnlyList.Count - 1 ? "," : "")}");
                    }
                    multicastBranches.Dedent();
                    multicastBranches.Line("]");
                    methods.CallWithArgs($"var step = new MulticastStep<{multicastStep.RowTypeName}>",
                        [Str(multicastStep.StepName), "source", string.Join("\n", multicastBranches.Lines),
                         $"Log<MulticastStep<{multicastStep.RowTypeName}>>()", "flushThreshold: Pipeline().BranchFlushRows", "failOnEmptySource: Pipeline().FailOnEmptySource"], ";");
                    methods.Line("_results.Add(await step.RunAsync(uow, _load, ct));");
                    break;
                }
                case ProgramScdStep scdStep:
                {
                    var scdSourceMethodName = EmitSourceMethod(scdStep.RowTypeName, scdStep.Source);
                    methods.Line($"var source = {scdSourceMethodName}({SourceCallArgs(scdStep.Source)});");

                    // Each branch's sink gets its own method, exactly like every other flow shape --
                    // emitted BEFORE the step construction so the reader sees them in the order they
                    // are used. A converged destination (two branches through one Union All) yields
                    // the same method name twice; EmitSinkMethod's own Reserve() already guarantees
                    // one method per distinct component name, so the second call just reuses it.
                    var sinkMethodNames = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var branch in scdStep.Branches)
                    {
                        if (branch.Sink is null || branch.EntityName is null) continue;
                        if (sinkMethodNames.ContainsKey(branch.Sink.ComponentName)) continue;
                        sinkMethodNames[branch.Sink.ComponentName] = EmitSinkMethod(branch.EntityName, branch.Sink);
                    }

                    // Phase 4: a composite business key (more than one declared ColumnType=1
                    // column) becomes a plain, unnamed C# tuple -- ValueTuple already implements
                    // structural equality/GetHashCode for free, so no new generated key type is
                    // needed, and this is byte-identical to the original single-column shape
                    // whenever there is exactly one key column.
                    var scdIsCompositeKey = scdStep.BusinessKeyColumns.Count > 1;
                    var scdKeyClrType = scdIsCompositeKey
                        ? $"({string.Join(", ", scdStep.BusinessKeyClrTypes)})"
                        : scdStep.BusinessKeyClrTypes[0];
                    var scdKeySelector = scdIsCompositeKey
                        ? $"({string.Join(", ", scdStep.BusinessKeyColumns.Select(c => $"row.{PackageGenerator.SanitizeIdentifier(c)}"))})"
                        : $"row.{PackageGenerator.SanitizeIdentifier(scdStep.BusinessKeyColumns[0])}";
                    var scdStepType = $"SlowlyChangingDimensionStep<{scdStep.RowTypeName}, {scdKeyClrType}>";
                    // P4.4: the reference loader is overridable so a happy-path test can supply an empty
                    // dictionary. RowTypeName carries the key CLR type for Kind == "ScdReference" (not a row type).
                    inventory.Add(new ComponentMethodEntry("ScdReference", scdStep.StepName, $"{methodName}ReferenceFakeOverride", "", scdKeyClrType));
                    componentMethods.Line($"internal Func<System.Collections.Generic.Dictionary<{scdKeyClrType}, object?[]>>? {methodName}ReferenceFakeOverride {{ get; set; }}");
                    componentMethods.Blank();
                    var scdClassifier = new CodeWriter();
                    scdClassifier.Line("new ScdClassifier(");
                    scdClassifier.Indent();
                    scdClassifier.Line($"[{string.Join(", ", scdStep.AttributeRoles.Select(r => $"ScdColumnRole.{r}"))}],");
                    scdClassifier.Line($"failOnFixedAttributeChange: {(scdStep.FailOnFixedAttributeChange ? "true" : "false")},");
                    scdClassifier.Line($"updateChangingAttributeHistory: {(scdStep.UpdateChangingAttributeHistory ? "true" : "false")})");
                    scdClassifier.Dedent();
                    var scdBranches = new CodeWriter();
                    scdBranches.Line($"new ScdBranches<{scdStep.RowTypeName}>");
                    scdBranches.Line("{");
                    scdBranches.Indent();
                    for (var i = 0; i < scdStep.Branches.Count; i++)
                    {
                        var branch = scdStep.Branches[i];
                        var comma = i < scdStep.Branches.Count - 1 ? "," : "";
                        scdBranches.Line($"{branch.Slot} = new ScdBranch<{scdStep.RowTypeName}>(");
                        scdBranches.Indent();
                        scdBranches.Line($"{Str(branch.OutputName)},");
                        var sinkExpr = branch.Sink is null || branch.EntityName is null || branch.TransformClassName is null
                            ? "null"
                            : $"new ConditionalSplitBranch<{scdStep.RowTypeName}, {branch.EntityName}>({Str(branch.OutputName)}, new {branch.TransformClassName}(), {sinkMethodNames[branch.Sink.ComponentName]}())";
                        scdBranches.Line($"{sinkExpr},");
                        scdBranches.Line(branch.SqlTemplate is null ? "null," : $"{Str(branch.SqlTemplate)},");
                        scdBranches.Line(branch.SqlTemplate is null
                            ? $"null){comma}"
                            : $"row => new object?[] {{ {string.Join(", ", branch.CommandParameterColumns.Select(c => $"row.{PackageGenerator.SanitizeIdentifier(c)}"))} }}){comma}");
                        scdBranches.Dedent();
                    }
                    scdBranches.Dedent();
                    scdBranches.Line("}");
                    methods.CallWithArgs($"var step = new {scdStepType}",
                        [Str(scdStep.StepName), "source",
                         $"loadCt => {methodName}ReferenceFakeOverride is null ? {scdStep.CacheClassName}.LoadAsync(SqlConnectionStringFactory.Build(Db()), loadCt) : Task.FromResult({methodName}ReferenceFakeOverride!())",
                         // U7: the key and attribute selectors are units when the flow built them (see
                         // CommandScdUnitEmitter); a null unit name keeps the inline selectors unchanged.
                         scdStep.ScdUnitClassName is null ? $"row => {scdKeySelector}" : $"row => {scdStep.ScdUnitClassName}.Key(row)",
                         scdStep.ScdUnitClassName is not null && scdStep.ScdAttributesInUnit
                            ? $"row => {scdStep.ScdUnitClassName}.Attributes(row)"
                            : $"row => new object?[] {{ {string.Join(", ", scdStep.AttributeExpressions)} }}",
                         string.Join("\n", scdClassifier.Lines),
                         string.Join("\n", scdBranches.Lines),
                         $"Log<{scdStepType}>()", "flushThreshold: Pipeline().BranchFlushRows", "failOnEmptySource: Pipeline().FailOnEmptySource"], ";");
                    methods.Line("_results.Add(await step.RunAsync(uow, _load, ct));");
                    break;
                }
                case ProgramOleDbCommandStep cmdStep:
                    var cmdSourceMethodName = EmitSourceMethod(cmdStep.RowTypeName, cmdStep.Source);
                    methods.Line($"var source = {cmdSourceMethodName}({SourceCallArgs(cmdStep.Source)});");
                    if (cmdStep.DrainOnly)
                    {
                        foreach (var countVariable in cmdStep.RowCountVariableNames ?? [])
                            methods.Line($"source = new CountingRowSource<{cmdStep.RowTypeName}>({Str(cmdStep.StepName + ".RowCount")}, source, packageVariables, {Str(countVariable)});");
                        methods.Line($"var step = new DrainStep<{cmdStep.RowTypeName}>({Str(cmdStep.StepName)}, source, Log<DrainStep<{cmdStep.RowTypeName}>>());");
                        methods.Line("_results.Add(await step.RunAsync(uow, _load, ct));");
                        break;
                    }
                    methods.Line($"var step = new OleDbCommandStep<{cmdStep.RowTypeName}>(");
                    methods.Indent();
                    methods.Line($"{Str(cmdStep.StepName)},");
                    methods.Line("source,");
                    // U7: SQL text and parameter selector come from the command's unit when present.
                    methods.Line(cmdStep.UnitClassName is null ? $"{Str(cmdStep.SqlTemplate)}," : $"{cmdStep.UnitClassName}.Sql,");
                    methods.Line(cmdStep.UnitClassName is null
                        ? $"row => new object?[] {{ {string.Join(", ", cmdStep.ParameterColumnNames.Select(c => $"row.{PackageGenerator.SanitizeIdentifier(c)}"))} }},"
                        : $"row => {cmdStep.UnitClassName}.Parameters(row),");
                    methods.Line($"Log<OleDbCommandStep<{cmdStep.RowTypeName}>>(),");
                    methods.Line("failOnEmptySource: Pipeline().FailOnEmptySource);");
                    methods.Dedent();
                    methods.Line("_results.Add(await step.RunAsync(uow, _load, ct));");
                    break;
            }

            methods.CloseBlock();
            methods.Blank();
            inventory.Add(new ComponentMethodEntry("Step", StepDisplayName(step), methodName, signature));
            return methodName;
        }

        void EmitGuardedCall(CodeWriter w, ProgramStep step, string methodName, string uowArg = "uow")
        {
            var stepName = StepDisplayName(step);
            // "Reached" is set unconditionally, before the guard is even evaluated -- everything
            // before this call site having succeeded is what the failure-path copy in the catch
            // block needs to know, independent of whatever the guard itself then decides.
            if (reachedFlagFieldNames.TryGetValue(stepName, out var reachedFlag))
                w.Line($"{reachedFlag} = true;");

            if (step.Guard is { } guard)
            {
                w.Line($"// Guard: {guard.SsisExpression}");
                w.OpenBlock($"if ({guard.CSharpPredicate})");
                EmitTimedStepCall(w, stepName, methodName, uowArg);
                w.CloseBlock();
                w.OpenBlock("else");
                w.CallWithArgs("Logger.LogInformation", ["\"{Step}: skipped -- its precedence constraint's condition ({Condition}) evaluated false\"", Str(stepName), Str(guard.SsisExpression)], ";", 160);
                w.Line($"_results.Add(new StepResult({Str(stepName)}, 0, 0, TimeSpan.Zero) {{ Skipped = true }});");
                w.CloseBlock();
            }
            else
            {
                EmitTimedStepCall(w, stepName, methodName, uowArg);
            }
        }

        // Logs "Step X starting" / "Step X finished in N ms" around the awaited step call, and
        // "Step X failed after N ms" on an exception before rethrowing it unchanged (the outer
        // catch in RunAsync logs the exception itself, so this line carries the message only).
        // Uses the class-level Logger property (not a RunAsync-local) so it compiles inside container
        // methods and concurrent-branch lambdas, where that local is not in scope.
        void EmitTimedStepCall(CodeWriter w, string stepName, string methodName, string uowArg)
        {
            var timer = $"stepTimer_{methodName}";
            w.Line($"Logger.LogInformation(\"Step {{Step}} starting\", {Str(stepName)});");
            w.Line($"var {timer} = Stopwatch.StartNew();");
            w.OpenBlock("try");
            w.Line($"await {methodName}({uowArg}, ct);");
            w.Line($"Logger.LogInformation(\"Step {{Step}} finished in {{Ms}} ms\", {Str(stepName)}, {timer}.ElapsedMilliseconds);");
            w.CloseBlock();
            w.OpenBlock("catch (Exception)");
            w.Line($"Logger.LogError(\"Step {{Step}} failed after {{Ms}} ms\", {Str(stepName)}, {timer}.ElapsedMilliseconds);");
            w.Line("throw;");
            w.CloseBlock();
        }

        string EmitNode(Node node)
        {
            switch (node)
            {
                case StepNode sn:
                    return EmitStepMethod(sn.Step);
                case ContainerNode cn:
                {
                    var body = new CodeWriter();
                    // `body`'s own lines get spliced into `methods` via RawLine, which bypasses
                    // `methods`'s CURRENT indent rather than adding to it -- so `body` has to bake
                    // in its own absolute indent up front. `methods` sits at level 1 ("inside the
                    // class body") right up until its own OpenBlock call below pushes it to level 2
                    // for this container method's body -- so `body` needs level 2 baked in too, the
                    // same two-Indent() shape `run` uses for its own method-body content.
                    body.Indent();
                    body.Indent();
                    foreach (var child in cn.Children)
                    {
                        var childName = EmitNode(child);
                        if (child is StepNode csn) EmitGuardedCall(body, csn.Step, childName);
                        else body.Line($"await {childName}(uow, ct);");
                    }
                    var name = Reserve(DomainTaskName(cn.Name) ?? PackageGenerator.SanitizeIdentifier(cn.Name));
                    var signature = MethodSignatures.ForStepOrContainer(name);
                    EmitTrace(methods, $"Runs the steps of SSIS container {cn.Name}, in order.", cn.Name, null);
                    methods.OpenBlock(signature);
                    foreach (var line in body.Lines) methods.RawLine(line);
                    methods.CloseBlock();
                    methods.Blank();
                    inventory.Add(new ComponentMethodEntry("Container", cn.Name, name, signature));
                    return name;
                }
                default:
                    throw new InvalidOperationException("unreachable Node type");
            }
        }

        int FirstFlowGroup(Node node) => node switch
        {
            StepNode sn => sn.Step.FlowGroup,
            ContainerNode cn => FirstFlowGroup(cn.Children[0]),
            _ => 0,
        };
        // A Sequence Container's own children all inherit ITS wave wholesale (see
        // PackageStep.Wave's own doc comment), so every descendant agrees on the value -- reading
        // just the first one is exact, not an approximation, the same reasoning FirstFlowGroup
        // already relies on.
        int FirstWave(Node node) => node switch
        {
            StepNode sn => sn.Step.Wave,
            ContainerNode cn => FirstWave(cn.Children[0]),
            _ => 0,
        };
        string NodeDisplayName(Node node) => node switch
        {
            StepNode sn => StepDisplayName(sn.Step),
            ContainerNode cn => cn.Name,
            _ => "",
        };

        var rootNodes = BuildTree(request.Steps, 0);

        // Emitter rewrite phase 7 (Docs/Emitter-Rewrite-Plan.md §4): group the package's own
        // root-level executables into contiguous runs sharing one PackageStep.Wave value -- two
        // siblings in the SAME run have no precedence constraint between them and ran CONCURRENTLY
        // under real SSIS. A run of width 1 is executed exactly as before (sequentially, inside the
        // one ambient transaction); a run of width > 1 becomes a genuine Task.WhenAll, each branch
        // in its OWN transaction (RunBranchAsync below) -- the ambient transaction is committed
        // immediately before such a wave and a fresh one begun immediately after, so no branch's own
        // independent connection can be blocked by a schema-modification lock the ambient
        // transaction still holds (the same hazard sp_bindsession exists to work around for a single
        // shared transaction; two genuinely separate transactions have no such bridge available at
        // all, so the ambient one simply must not be open while a wave runs).
        var waveGroups = new List<List<Node>>();
        foreach (var node in rootNodes)
        {
            if (waveGroups.Count == 0 || FirstWave(waveGroups[^1][0]) != FirstWave(node))
                waveGroups.Add([node]);
            else
                waveGroups[^1].Add(node);
        }
        var hasConcurrency = waveGroups.Any(g => g.Count > 1);
        // 8.6: nothing sequential runs before a concurrent wave 0 -- the ambient transaction's own
        // open/close pair below is skipped entirely in that case (see this method's own doc comment
        // on this parameter), since it would otherwise do nothing but open and immediately commit.
        firstWaveIsConcurrent = waveGroups.Count > 0 && waveGroups[0].Count > 1;
        // Every constructor call that hands _results to a PackageResult needs a stable snapshot
        // when it's a ConcurrentBag (no indexer, and enumeration order is unspecified) -- a plain
        // List<StepResult> already satisfies IReadOnlyList<StepResult> directly, so this is a
        // no-op cast there, keeping every already-verified non-concurrent package's generated text
        // byte-for-byte unchanged.
        var resultsExpr = hasConcurrency ? "_results.ToList()" : "_results";

        // The part of a failed (or cancelled) run that follows its rollback and outcome log line:
        // every failure handler (each isolated, after the rollback), the notifier, and the exit
        // code. Shared by the cancelled and the failed catch so a cancellation behaves exactly like
        // a failure apart from its log line -- exVar names the caught exception variable.
        void EmitFailureTail(CodeWriter w, string exVar)
        {
            w.Blank();
            if (request.FailureHandlers.Count == 0)
            {
                if (includeNotifications)
                    w.Line($"await notifier.NotifyAsync(new PackageResult(PackageName, false, {resultsExpr}, stopwatch.Elapsed, {exVar}), CancellationToken.None);");
            }
            else
            {
                // The handlers live in one generated method (RunFailureHandlersAsync) shared by the
                // cancelled and failed catch arms; it runs strictly after the rollback above.
                w.Line("var handlersRun = await RunFailureHandlersAsync(uow);");
                w.Blank();
                if (includeNotifications)
                    w.Line($"await notifier.NotifyAsync(new PackageResult(PackageName, false, {resultsExpr}, stopwatch.Elapsed, {exVar}) {{ FailureHandlersRun = handlersRun }}, CancellationToken.None);");
            }
            w.Line("return ExitCode.LoadFailed;");
        }

        // The failure-handler block, emitted once as a method (only when the package has handlers).
        var failureHandlersWriter = new CodeWriter();
        if (request.FailureHandlers.Count > 0)
        {
            var w = failureHandlersWriter;
            w.Indent();
            w.OpenBlock("private async Task<List<string>> RunFailureHandlersAsync(IUnitOfWork uow)");
            // IUnitOfWork.ExecuteSqlWithoutTransactionAsync itself throws while a transaction is
                // still active, so this strictly follows the rollback above -- a handler can never
                // silently enlist in a transaction about to be discarded. Each isolated in its own
                // try/catch so a throwing handler never replaces the original exception.
                w.Line("var handlersRun = new List<string>();");
                foreach (var handler in request.FailureHandlers)
                {
                    if (!handler.IsDualPosition)
                    {
                        EmitHandlerTryCatch(w, handler);
                        continue;
                    }

                    // Also runs from its own normal position on the success path -- only attempted
                    // here if execution never reached that position at all, so a later, UNRELATED
                    // failure after it already ran in-line does not run it a second time.
                    w.OpenBlock($"if (!{reachedFlagFieldNames[handler.TaskName]})");
                    if (handler.Guard is { } failureGuard)
                    {
                        w.Line($"// Guard: {failureGuard.SsisExpression}");
                        w.OpenBlock($"if ({failureGuard.CSharpPredicate})");
                        EmitHandlerTryCatch(w, handler);
                        w.CloseBlock();
                    }
                    else
                    {
                        EmitHandlerTryCatch(w, handler);
                    }
                    w.CloseBlock();
                }
            w.Line("return handlersRun;");
            w.CloseBlock();
        }

        // ----- RunAsync's own body -----

        var run = new CodeWriter();
        run.Indent();
        run.Indent(); // inside the method body, one level deeper than the class body
        run.Line("_wholePackage = Config()[\"Package:TransactionMode\"] is not \"PerTask\";");
        run.Line("await using var scope = services.CreateAsyncScope();");
        run.Line("var sp = scope.ServiceProvider;");
        run.Line("var uow = sp.GetRequiredService<IUnitOfWork>();");
        if (includeNotifications) run.Line("var notifier = sp.GetRequiredService<IPackageResultNotifier>();");
        run.Blank();

        foreach (var seed in request.VariableSeeds)
            run.Line($"packageVariables.Set({Str(seed.SsisName)}, {seed.CSharpLiteral}); // design-time default from the .dtsx");
        if (request.VariableSeeds.Count > 0) run.Blank();

        run.Line("var startedAtUtc = LoadClock.UtcNowToMillisecond(sp.GetRequiredService<TimeProvider>());");
        run.Line("var tzId = Config()[\"Package:TimeZoneId\"];");
        run.Line("var tz = string.IsNullOrWhiteSpace(tzId) ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(tzId);");
        run.Line("var startedAtLocal = TimeZoneInfo.ConvertTimeFromUtc(startedAtUtc, tz);");
        run.Line("_load = new LoadContext(Guid.NewGuid(), startedAtUtc, PackageName, startedAtLocal) { Variables = packageVariables };");
        run.Line("var stopwatch = Stopwatch.StartNew();");
        // Every log line from here to the end of RunAsync carries Package and RunId as scope
        // properties (a using declaration: the scope ends with the method, so no re-indent needed).
        // Message-template form, not a Dictionary: the console formatter prints a dictionary scope as
        // its ToString() (the type name) and drops the values; a template scope renders as
        // "Package=X RunId=Y" and is exposed as named properties by the JSON formatter.
        run.Line("using var runScope = Logger.BeginScope(\"Package={Package} RunId={RunId}\", PackageName, _load.RunId);");
        run.Blank();

        run.Line("Logger.LogInformation(\"Run started: {Package} RunId={RunId} at {StartedAtUtc:o}\", PackageName, _load.RunId, startedAtUtc);");
        // X6: integrated security works on Linux only through a Kerberos ticket, which this
        // generated code never acquires. Warn at startup rather than fail: the ticket may already
        // exist (kinit/keytab in the pod), so the decision stays with the operator.
        run.Line("if (Db().AuthMode == SqlAuthMode.Windows && !OperatingSystem.IsWindows())");
        run.Indent();
        run.CallWithArgs("Logger.LogWarning", [ProgramEmitter.CSharpStringLiteralWrapped("Integrated security on Linux needs a Kerberos ticket (kinit/keytab); prefer AuthMode=SqlServer with the password from an OCP Secret.", "    ")], ";", 160);
        run.Dedent();
        // Declared OUTSIDE the try block (a `var` scoped to `try` is not visible from a sibling
        // `catch`), and unconditionally -- a Lookup's own reference-table preload runs first
        // inside the try below, before BeginAsync, so a real connectivity failure there must be
        // caught the same as any other failure without attempting a RollbackAsync on a
        // transaction that was never opened (RollbackAsync throws when none is active, which
        // would mask the real exception). A concurrent wave later commits and re-begins the
        // ambient transaction mid-run for the identical reason -- both cases share one flag.
        // C02: the flag is now a class field (_uowActive) because the wave/step sequence lives in
        // its own method (RunStepsAsync) and an async method cannot hand a local back by ref. It is
        // still reset here, before the try, so the catches below see it exactly as the local was.
        run.Line("_uowActive = false;");
        run.OpenBlock("try");
        if (lookups.Count > 0) run.Line("await PreloadLookupsAsync(ct);");
        run.Line("await RunStepsAsync(uow, ct);");
        run.CloseBlock();
        run.OpenBlock("catch (OperationCanceledException oce)");
        run.Line(includeNotifications ? "return await FailRunAsync(sp, uow, notifier, stopwatch, oce);" : "return await FailRunAsync(sp, uow, stopwatch, oce);");
        run.CloseBlock();
        run.OpenBlock("catch (Exception ex)");
        run.Line(includeNotifications ? "return await FailRunAsync(sp, uow, notifier, stopwatch, ex);" : "return await FailRunAsync(sp, uow, stopwatch, ex);");
        run.CloseBlock();
        run.Blank();
        run.Line(includeNotifications ? "await CompleteRunAsync(sp, notifier, stopwatch, ct);" : "CompleteRun(sp, stopwatch);");
        run.Line("return ExitCode.Success;");

        // ----- PreloadLookupsAsync: every Lookup's reference table, before the transaction begins -----
        // Every Lookup's reference table is loaded here, before the transaction even begins --
        // IRowTransform.Map is synchronous, so a full cache has to be fully materialized before
        // any row is read regardless. Called from inside RunAsync's try (not before it) so a real
        // connectivity failure here is rolled back/notified/exits cleanly like any other failure,
        // rather than propagating out of RunAsync unhandled.
        var preload = new CodeWriter();
        preload.Indent();
        if (lookups.Count > 0) preload.OpenBlock("private async Task PreloadLookupsAsync(CancellationToken ct)");
        var steps = new CodeWriter();
        steps.Indent();
        steps.OpenBlock("private async Task RunStepsAsync(IUnitOfWork uow, CancellationToken ct)");
        foreach (var lookup in lookups)
        {

            // P2.5 (Appendix E.4): choose the strategy from the real reference row count, then build
            // the cache for that strategy. Options come from appsettings.json "Lookups:<name>".
            var field = lookupFieldNames[lookup.VariableName];
            var cacheRef = lookup.CacheClassName;
            var conn = "SqlConnectionStringFactory.Build(Db())";
            // U5 (plan Wave U): the {field}FakeOverride seam is checked BEFORE LookupStrategySelector (which
            // needs a real connection to count the reference rows). Production leaves it null, so the
            // else branch -- the real strategy selection, unchanged -- always runs.
            preload.Line($"if ({field}FakeOverride is {{ }} {field}Fake) {field} = {field}Fake();");
            preload.OpenBlock("else");
            preload.Line($"var {field}Options = Config().GetSection({Str("Lookups:" + lookup.LookupName)}).Get<LookupOptions>() ?? new LookupOptions();");
            preload.Line($"var {field}Rows = await LookupStrategySelector.CountAsync({conn}, {cacheRef}.Query, ct);");
            preload.CallWithArgs($"var {field}Strategy = LookupStrategySelector.Choose", [$"{lookup.CacheTypeRaw}", $"{field}Rows * {cacheRef}.EstimatedBytesPerRow / BytesPerMiB", $"{field}Options", $"copiesNothing: {(lookup.CopiesNothing ? "true" : "false")}", $"batchedSupported: {(lookup.BatchSupported ? "true" : "false")}"], ";", 160);
            preload.CallWithArgs("Logger.LogInformation", [Str(lookup.LookupName + ": {Strategy} ({Rows:N0} reference rows)"), $"{field}Strategy", $"{field}Rows"], ";", 160);
            preload.Line($"{field} = {field}Strategy switch");
            preload.Line("{");
            preload.Indent();
            if (lookup.BatchSupported)
                preload.Line($"LookupStrategy.Batched => new BatchedLookupCache<{lookup.KeyClrType}, {cacheRef}.ReferenceRow>(),");
            if (lookup.CopiesNothing)
                preload.Line($"LookupStrategy.KeySet => new KeySetLookup<{lookup.KeyClrType}, {cacheRef}.ReferenceRow>(await {cacheRef}.LoadKeysAsync({conn}, ct)),");
            else
                {
                    preload.Line("LookupStrategy.KeySet => throw new InvalidOperationException(");
                    preload.Indent();
                    preload.Line($"{Str("Strategy=KeySet needs a Lookup that copies no columns, and '" + lookup.LookupName + "' copies some")}),");
                    preload.Dedent();
                }
            preload.Line($"_ => new DictionaryLookupCache<{lookup.KeyClrType}, {cacheRef}.ReferenceRow>(");
            preload.Indent();
            preload.Line($"await {cacheRef}.LoadAsync<{lookup.KeyClrType}>({conn}, r => r.{PackageGenerator.SanitizeIdentifier(lookup.ReferenceKeyColumn)}, ct)),");
            preload.Dedent();
            preload.Dedent();
            preload.Line("};");
            preload.CloseBlock();
            preload.Line($"{lookupUnitFieldNames[lookup.VariableName]} = new {lookup.UnitClassName}({field});");
        }
        if (lookups.Count > 0) preload.CloseBlock();
        // 8.6: when the very first thing this package runs IS a concurrent wave, opening the
        // ambient transaction here would just be committed again immediately below with nothing
        // ever done inside it -- skipped entirely; the wave's own reopen logic (below) opens it
        // for whatever runs after, and the final uow.CommitAsync still applies to that reopened one.
        if (!firstWaveIsConcurrent)
        {
            // P2.2: a PerTask run opens no transaction here at all; each statement and bulk batch then
            // autocommits, as SSIS's own per-task commit did.
            steps.OpenBlock("if (_wholePackage)");
            steps.Line("await uow.BeginAsync(IsolationLevel.ReadCommitted, ct);");
            steps.Line("_uowActive = true;");
            steps.Line("// Fetched once, here, while this transaction's connection is guaranteed idle -- a lazy fetch");
            steps.Line("// from inside a step reproduced a real deadlock (SqlRowSource reading while SqlBulkCopy streams).");
            steps.Line("await uow.GetBindTokenAsync(ct);");
            steps.CloseBlock();
            steps.Blank();
        }

        var rootFlowGroups = rootNodes.Select(FirstFlowGroup).Distinct().ToList();
        var showHeaders = rootFlowGroups.Count > 1;
        // Numbered in the order headers are actually PRINTED (a flow group that only ever runs
        // inside a concurrent wave never gets a header, so numbering by group index left gaps such
        // as a lone "Flow 3") -- and REUSED, not reassigned, if the same flow group reappears in a
        // later, separate contiguous run of singleton waves (its branch didn't restart, it was just
        // interrupted by an unrelated wave in between).
        var displayNum = new Dictionary<int, int>();

        // 8.6: a flow group's own nodes can be split across more than one contiguous run of
        // singleton waves -- e.g. a 3-deep chain A->B->C where some OTHER, shallower branch shares
        // A's and B's own wave with it (so both run inside a "Concurrent (...)" block) but has
        // nothing left by C's wave, leaving C alone. Joining ALL of a group's root nodes
        // (regardless of position) into one header, as before, printed a MISLEADING header
        // ("Flow N: A -> B -> C") directly above a lone `await C(...)` -- A and B already ran
        // earlier, inside that concurrent block, not here. The header printed for a run must
        // therefore only ever name the nodes that actually execute under it: just the nodes in
        // THIS contiguous run, looking forward from the node currently starting it.
        string SegmentDisplayName(int startIndex, int group)
        {
            var names = new List<string> { NodeDisplayName(waveGroups[startIndex][0]) };
            var look = startIndex + 1;
            while (look < waveGroups.Count && waveGroups[look].Count == 1 && FirstFlowGroup(waveGroups[look][0]) == group)
            {
                names.Add(NodeDisplayName(waveGroups[look][0]));
                look++;
            }
            return string.Join(" -> ", names);
        }

        int? lastPrintedFlowGroup = null;
        var isFirstSegment = true;
        for (var waveIndex = 0; waveIndex < waveGroups.Count; waveIndex++)
        {
            var wave = waveGroups[waveIndex];
            if (wave.Count == 1)
            {
                var node = wave[0];
                var group = FirstFlowGroup(node);
                if (lastPrintedFlowGroup != group)
                {
                    if (!isFirstSegment) steps.Blank();
                    if (showHeaders)
                    {
                        if (!displayNum.TryGetValue(group, out var flowNumber))
                            displayNum[group] = flowNumber = displayNum.Count + 1;
                        steps.Line($"// Flow {flowNumber}: {SegmentDisplayName(waveIndex, group)}");
                    }
                    lastPrintedFlowGroup = group;
                }

                var callName = EmitNode(node);
                if (node is StepNode sn) EmitGuardedCall(steps, sn.Step, callName);
                else steps.Line($"await {callName}(uow, ct);");
            }
            else
            {
                if (!isFirstSegment) steps.Blank();
                lastPrintedFlowGroup = null; // force the next singleton run's own header to reprint
                steps.Line($"// Concurrent ({wave.Count} executables -- SSIS ran these with no ordering constraint between them):");
                foreach (var node in wave) steps.Line($"//   - {NodeDisplayName(node)}");
                // 8.6: only the ambient transaction actually opened above needs closing first --
                // when this IS wave 0 and it's concurrent, nothing opened it (see above), so there
                // is nothing here to commit/mark inactive.
                if (!(isFirstSegment && firstWaveIsConcurrent))
                {
                    // P2.2: guarded -- in PerTask mode nothing ever opened the ambient transaction.
                    steps.OpenBlock("if (_uowActive)");
                    steps.Line("await uow.CommitAsync(ct);");
                    steps.Line("_uowActive = false;");
                    steps.CloseBlock();
                }
                var waveTimer = $"wave{waveIndex}Timer";
                steps.Line($"Logger.LogInformation(\"Wave {{Wave}}: starting {{Count}} concurrent step(s): {{Steps}}\", {waveIndex}, {wave.Count}, {Str(string.Join(", ", wave.Select(NodeDisplayName)))});");
                steps.Line($"var {waveTimer} = Stopwatch.StartNew();");
                steps.Line("await Task.WhenAll(");
                steps.Indent();
                for (var wi = 0; wi < wave.Count; wi++)
                {
                    var node = wave[wi];
                    var comma = wi < wave.Count - 1 ? "," : "";
                    var callName = EmitNode(node);
                    steps.OpenBlock("RunBranchAsync(async branchUow =>");
                    if (node is StepNode sn) EmitGuardedCall(steps, sn.Step, callName, uowArg: "branchUow");
                    else steps.Line($"await {callName}(branchUow, ct);");
                    steps.CloseBlock($"}}, ct, _wholePackage){comma}");
                }
                steps.Dedent();
                steps.Line(");");
                steps.Line($"Logger.LogInformation(\"Wave {{Wave}} finished in {{Ms}} ms\", {waveIndex}, {waveTimer}.ElapsedMilliseconds);");
                // P2.2: a PerTask run never reopens a transaction after a wave.
                steps.OpenBlock("if (_wholePackage)");
                steps.Line("await uow.BeginAsync(IsolationLevel.ReadCommitted, ct);");
                steps.Line("_uowActive = true;");
                steps.Line("await uow.GetBindTokenAsync(ct);");
                steps.CloseBlock();
            }
            isFirstSegment = false;
        }
        steps.Blank();

        steps.Line("if (_uowActive) await uow.CommitAsync(ct);");
        steps.CloseBlock();

        // ----- FailRunAsync: the catch-side handling (rollback, outcome log, handlers, notifier, exit code) -----
        // Shared by the cancelled and the failed catch in RunAsync. Cancellation is still caught
        // first (it derives from Exception). Rollback and the failure tail use CancellationToken.None:
        // a cancelled run still needs its rollback, its failure handlers and its notifier, exactly
        // like a failed one. RollbackAsync throws when no transaction is active, so it only rolls
        // back when there is something to roll back -- a Lookup preload failure or a concurrent
        // wave's own commit-before-run both leave _uowActive false here.
        var fail = new CodeWriter();
        fail.Indent();
        fail.OpenBlock(includeNotifications
            ? "private async Task<int> FailRunAsync(IServiceProvider sp, IUnitOfWork uow, IPackageResultNotifier notifier, Stopwatch stopwatch, Exception ex)"
            : "private async Task<int> FailRunAsync(IServiceProvider sp, IUnitOfWork uow, Stopwatch stopwatch, Exception ex)");
        fail.OpenBlock("if (_uowActive)");
        fail.Line("await uow.RollbackAsync(CancellationToken.None);");
        fail.CloseBlock();
        fail.OpenBlock("if (ex is OperationCanceledException)");
        fail.Line("Logger.LogWarning(ex, \"Run cancelled: {Package} RunId={RunId} finished at {FinishedAtUtc:o}, took {Duration} after {Steps} step(s); transaction rolled back\", PackageName, _load.RunId, LoadClock.UtcNowToMillisecond(sp.GetRequiredService<TimeProvider>()), stopwatch.Elapsed, _results.Count);");
        fail.CloseBlock();
        fail.OpenBlock("else");
        fail.Line("Logger.LogError(ex, \"Run failed: {Package} RunId={RunId} finished at {FinishedAtUtc:o}, took {Duration} after {Steps} step(s); transaction rolled back\", PackageName, _load.RunId, LoadClock.UtcNowToMillisecond(sp.GetRequiredService<TimeProvider>()), stopwatch.Elapsed, _results.Count);");
        fail.CloseBlock();
        EmitFailureTail(fail, "ex");
        fail.CloseBlock();

        // ----- CompleteRun: success notification + summary logging -----
        var complete = new CodeWriter();
        complete.Indent();
        complete.OpenBlock(includeNotifications
            ? "private async Task CompleteRunAsync(IServiceProvider sp, IPackageResultNotifier notifier, Stopwatch stopwatch, CancellationToken ct)"
            : "private void CompleteRun(IServiceProvider sp, Stopwatch stopwatch)");
        if (includeNotifications)
            complete.Line($"await notifier.NotifyAsync(new PackageResult(PackageName, true, {resultsExpr}, stopwatch.Elapsed, null), ct);");
        complete.Line("Logger.LogInformation(\"Step summary:\");");
        complete.Line("foreach (var step in _results) Logger.LogInformation(\"{Step}: {Rows:N0} rows loaded\", step.Name, step.RowsWritten);");
        complete.Line("Logger.LogInformation(\"Run succeeded: {Package} RunId={RunId} finished at {FinishedAtUtc:o}, took {Duration}\", PackageName, _load.RunId, LoadClock.UtcNowToMillisecond(sp.GetRequiredService<TimeProvider>()), stopwatch.Elapsed);");
        complete.CloseBlock();

        // ----- assemble the whole file -----

        // Files() is only emitted when some step/source/sink actually reads or writes a file --
        // a pure-SQL package stays free of the storage types entirely.
        var usesFiles = methods.Lines.Concat(componentMethods.Lines).Any(l => l.Contains("Files()"));
        var w2 = new CodeWriter();
        if (hasConcurrency) w2.Line("using System.Collections.Concurrent;");
        w2.Line("using System.Data;");
        w2.Line("using System.Diagnostics;");
        w2.Line("using Etl.Core.Abstractions;");
        if (usesCsv) w2.Line("using Etl.Core.Csv;");
        if (usesSql || usesSqlSink || usesFlatFileSink || usesLookupPreload || usesRowCount || usesExcelWhereFilter || usesStandaloneSort) w2.Line("using Etl.Core.Data;");
        if (usesExcel) w2.Line("using Etl.Core.Excel;");
        if (usesXml) w2.Line("using Etl.Core.Xml;");
        w2.Line("using Etl.Core.Hosting;");
        if (includeNotifications) w2.Line("using Etl.Core.Notifications;");
        w2.Line("using Etl.Core.Pipeline;");
        if (request.Naming is not null) w2.Line("using Etl.Core.Ssis;");
        if (usesFiles) w2.Line("using Etl.Core.Storage;");
        if (usesCsv) w2.Line($"using {ns}.Csv;");
        if (usesSql) w2.Line($"using {ns}.Sql;");
        if (usesExcel) w2.Line($"using {ns}.Excel;");
        if (usesXml) w2.Line($"using {ns}.Xml;");
        if (usesScriptSource) w2.Line($"using {ns}.Script;");
        if (usesMapping) w2.Line($"using {ns}.Mapping;");
        if (usesScriptTasks) w2.Line($"using {ns}.ScriptTasks;");
        w2.Line($"using {ns}.Model;");
        // P2.2: always imported -- RunAsync reads Package:TransactionMode through Config() unconditionally.
        w2.Line("using Microsoft.Extensions.Configuration;");
        w2.Line("using Microsoft.Extensions.DependencyInjection;");
        w2.Line("using Microsoft.Extensions.Logging;");
        w2.Line("using Microsoft.Extensions.Options;");
        w2.Blank();
        w2.Line($"namespace {ns};");
        w2.Blank();
        w2.Line("/// <summary>Ported from SSIS package '" + request.PackageName + "'.</summary>");
        w2.OpenBlock($"internal sealed partial class {className}(IServiceProvider services)");

        w2.Line($"private const string PackageName = {Str(request.PackageName)};");
        // Named constants for magic numbers, emitted only when this package's code actually uses them.
        var allBodyLines = run.Lines.Concat(preload.Lines).Concat(steps.Lines).Concat(fail.Lines).Concat(complete.Lines)
            .Concat(failureHandlersWriter.Lines).Concat(methods.Lines).Concat(componentMethods.Lines).ToList();
        if (allBodyLines.Any(l => l.Contains("CodePage1252"))) w2.Line("private const int CodePage1252 = 1252;");
        if (allBodyLines.Any(l => l.Contains("BytesPerMiB"))) w2.Line("private const double BytesPerMiB = 1048576.0;");
        if (allBodyLines.Any(l => l.Contains("BatchedLookupDefaultBatchSize"))) w2.Line("private const int BatchedLookupDefaultBatchSize = 10000;");
        w2.Line("private readonly PackageVariables packageVariables = new();");
        // A ConcurrentBag only when this package actually runs a concurrent wave -- Add() is
        // thread-safe there but the type has no indexer, so every PackageResult constructor call
        // above snapshots it via resultsExpr instead of handing the bag itself to an
        // IReadOnlyList<StepResult> parameter.
        w2.Line(hasConcurrency
            ? "private readonly ConcurrentBag<StepResult> _results = [];"
            : "private readonly List<StepResult> _results = [];");
        w2.Line("private LoadContext _load = null!;");
        // Testability seam: _load is otherwise only set by RunAsync, so a test could not call a
        // step method such as DFT_X(uow, ct) directly. internal, so only the .Tests project sees it.
        w2.Line("internal void SetLoadContextForTests(LoadContext load) => _load = load;");
        // P2.2: true = the whole-package transaction (also the default for direct-call tests, which
        // never pass through RunAsync). RunAsync sets it from Package:TransactionMode; tests can pin it.
        w2.Line("private bool _wholePackage = true;");
        // True while the ambient (whole-package) transaction is open; read by RunAsync's catches via FailRunAsync.
        w2.Line("private bool _uowActive;");
        w2.Line("internal void SetTransactionModeForTests(bool wholePackage) => _wholePackage = wholePackage;");
        foreach (var lookup in lookups)
        {
            w2.Line($"private ILookupCache<{lookup.KeyClrType}, {lookup.CacheClassName}.ReferenceRow> {lookupFieldNames[lookup.VariableName]} = null!;");
            // U5 (plan Wave U): the cache loader's testability seam, and the Lookup unit over it.
            w2.Line($"internal Func<ILookupCache<{lookup.KeyClrType}, {lookup.CacheClassName}.ReferenceRow>>? {lookupFieldNames[lookup.VariableName]}FakeOverride {{ get; set; }}");
            w2.Line($"private {lookup.UnitClassName} {lookupUnitFieldNames[lookup.VariableName]} = null!;");
        }
        foreach (var flagName in reachedFlagFieldNames.Values)
            w2.Line($"private bool {flagName};");
        w2.Blank();

        // internal, not private -- a "Data Flow Task -- direct invocation" starter test
        // (ComponentTestEmitter.EmitConditionalSplitDataFlowTest) reconstructs a Conditional
        // Split's own per-branch SqlBulkSink<TEntity> from outside this class (its real
        // construction, inline inside DFT_X() below, is not independently callable the way a
        // single-destination flow's own {Entity}Destination() method is), and needs these two
        // exactly like DFT_X() itself does. Still invisible outside this compiled assembly (and
        // its InternalsVisibleTo'd .Tests project) -- no change to the package's own public API.
        w2.Line("internal ILogger<T> Log<T>() => services.GetRequiredService<ILogger<T>>();");
        w2.Line($"internal ILogger<{className}> Logger => Log<{className}>();");
        w2.Line("internal IOptions<T> Opt<T>() where T : class => services.GetRequiredService<IOptions<T>>();");
        // P2.1: per-destination BulkCopyOptions from appsettings.json "Destinations:<name>", falling
        // back to the shared default for a destination the .dtsx never configured.
        if (usesSqlSink)
        {
            w2.Line("internal IOptions<BulkCopyOptions> Destination(string name) =>");
            w2.Indent();
            w2.Line("Options.Create(services.GetService<IConfiguration>()?.GetSection($\"Destinations:{name}\").Get<BulkCopyOptions>()");
            w2.Line("    ?? Opt<BulkCopyOptions>().Value);");
            w2.Dedent();
        }
        w2.Line("private PipelineOptions Pipeline() => Opt<PipelineOptions>().Value;");
        w2.Line("private DatabaseOptions Db() => Opt<DatabaseOptions>().Value;");
        w2.Line("private string File(string key) => Opt<FileSourceOptions>().Value[key].ResolvedPath;");
        // Local filesystem or S3, per how Program.cs registered IFileStore (see --storage).
        if (usesFiles) w2.Line("internal IFileStore Files() => services.GetRequiredService<IFileStore>();");
        // P2.2: always emitted -- RunAsync reads Package:TransactionMode through it.
        w2.Line("private IConfiguration Config() => services.GetRequiredService<IConfiguration>();");
        // No `Step(task, uow, ct)` helper any more (removed 2026-09-11): it hid exactly one line --
        // `_results.Add(await task.RunAsync(uow, _load, ct))` -- behind a name that revealed neither
        // that the result was being recorded nor that _load was passed, and it had to be reserved
        // against every SSIS task name for the privilege. Each generated task method now says
        // literally what it does instead. Unlike ExecuteSqlStep/DataFlowStep (real runtime
        // behaviour: timing, logging, lazy streaming, the zero-row guard), this one bought nothing.
        if (hasConcurrency)
        {
            // One independent scope/connection/transaction per concurrent branch -- a SqlTransaction
            // is bound to a single connection, so genuinely parallel branches (SSIS ran them with no
            // ordering constraint between them, see PackageStep.Wave) cannot share the package's one
            // ambient IUnitOfWork the way every sequential step still does. `body` never sees `ct`
            // as a parameter -- it closes over the caller's own `ct` directly, so a step method's
            // existing "(uow, ct)" signature needs no change to be called from here.
            w2.Blank();
            w2.OpenBlock("private async Task RunBranchAsync(Func<IUnitOfWork, Task> body, CancellationToken ct, bool wholePackage)");
            w2.Line("await using var scope = services.CreateAsyncScope();");
            w2.Line("var branchUow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();");
            // P2.2: a PerTask branch runs with no transaction at all, like a PerTask sequential step.
            w2.OpenBlock("if (wholePackage)");
            w2.Line("await branchUow.BeginAsync(IsolationLevel.ReadCommitted, ct);");
            w2.Line("await branchUow.GetBindTokenAsync(ct);");
            w2.CloseBlock();
            w2.OpenBlock("try");
            w2.Line("await body(branchUow);");
            w2.Line("if (wholePackage) await branchUow.CommitAsync(ct);");
            w2.CloseBlock();
            w2.OpenBlock("catch");
            w2.Line("if (wholePackage) await branchUow.RollbackAsync(CancellationToken.None);");
            w2.Line("throw;");
            w2.CloseBlock();
            w2.CloseBlock();
        }
        w2.Blank();

        w2.OpenBlock("public async Task<int> RunAsync(CancellationToken ct)");
        foreach (var line in run.Lines) w2.RawLine(line);
        w2.CloseBlock();
        w2.Blank();

        foreach (var part in new[] { preload, steps, fail, complete })
        {
            if (part.Lines.Count == 0) continue;
            foreach (var line in part.Lines) w2.RawLine(line);
            w2.Blank();
        }
        if (request.FailureHandlers.Count > 0)
        {
            foreach (var line in failureHandlersWriter.Lines) w2.RawLine(line);
            w2.Blank();
        }

        foreach (var line in methods.Lines) w2.RawLine(line);
        foreach (var line in componentMethods.Lines) w2.RawLine(line);

        w2.CloseBlock();

        methodInventory = inventory;
        return new EmitResult([new GeneratedFile($"{request.PackageName}.cs", w2.Render())], []);
    }

    // ----- the container tree, built from PackageStep.ContainerPath -----

    private abstract class Node;
    private sealed class StepNode(ProgramStep step) : Node { public ProgramStep Step { get; } = step; }
    private sealed class ContainerNode(string name, List<Node> children) : Node
    {
        public string Name { get; } = name;
        public List<Node> Children { get; } = children;
    }

    /// <summary>Groups a flat, already-topologically-ordered step list into a tree by
    /// <see cref="ProgramStep.ContainerPath"/> -- every step sharing a common path prefix is
    /// CONTIGUOUS in the list (a Sequence Container's own recursion fully completes before its
    /// siblings continue, see <c>PackagePlanner.WalkContainer</c>), so a single left-to-right
    /// grouping pass (not a hash-map grouping across the whole list) is correct and preserves
    /// order.</summary>
    private static List<Node> BuildTree(IReadOnlyList<ProgramStep> steps, int depth)
    {
        var result = new List<Node>();
        var i = 0;
        while (i < steps.Count)
        {
            var step = steps[i];
            if (step.ContainerPath.Count <= depth)
            {
                result.Add(new StepNode(step));
                i++;
                continue;
            }

            var containerName = step.ContainerPath[depth];
            var group = new List<ProgramStep>();
            var j = i;
            while (j < steps.Count && steps[j].ContainerPath.Count > depth && steps[j].ContainerPath[depth] == containerName)
            {
                group.Add(steps[j]);
                j++;
            }
            result.Add(new ContainerNode(containerName, BuildTree(group, depth + 1)));
            i = j;
        }
        return result;
    }
}
