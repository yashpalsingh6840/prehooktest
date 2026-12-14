using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Pipeline;
using Ssis.Extract.Model.Shared;
using Ssis.Runtime.Expressions;

using Ssis.Extract.Model.Analysis;

namespace Ssis.Extract.Codegen;

/// <summary>Everything TransformEmitter needs to name and locate one Data Flow Task's pieces.
/// A parameter object rather than a long positional parameter list -- not a shared
/// abstraction, just this one emitter's own inputs.</summary>
public sealed record TransformRequest(
    string MappingNamespace,
    string TransformClassName,
    string RowTypeNamespace,
    string RowTypeName,
    string EntityNamespace,
    string EntityName,
    string SsisFnNamespace,
    PipelineSpec Pipeline,
    IReadOnlyList<PipelineComponentSpec> DerivedColumns,
    PipelineComponentSpec DestinationComponent,
    IReadOnlySet<string>? NullableColumnNames = null,
    IReadOnlyList<PipelineComponentSpec>? DataConversions = null,
    // Phase 1 of the unsupported-component-types plan: Microsoft.CopyMap ("Copy Column"). Kept
    // as its own list, parallel to DataConversions, rather than folded into it -- a CopyMap
    // column resolves to a plain `row.{SourceColumnName}` passthrough with no SsisFn.* wrapper
    // (no conversion/cast involved at all, unlike Data Conversion), so it needs its own
    // resolution dictionary (copiedByName) even though the wiring shape is identical.
    IReadOnlyList<PipelineComponentSpec>? CopyMaps = null,
    // True only for a Merge Join flow's own call (GenerateMergeJoinFlow): MergeJoinEmitter
    // builds RowTypeName as its OWN combined row type, already resolving every output column's
    // true value itself (including through a Data Conversion, via its own SourceColumnLineageId
    // walk) -- independent of, and not threaded through, this request's own DerivedColumns/
    // DataConversions. The unrecognized-producer gate below has no way to know that, so it must
    // be skipped entirely for this one caller rather than misidentifying an already-resolved
    // Data Conversion column as unsupported (found real 2026-08-30 testing the gate against
    // RBC_Demo_ETL's own DFT_SortAndMergeJoin).
    bool TrustAllPassthroughColumns = false,
    LookupJoinSpec? LookupJoin = null,
    // --seams. When true, a column produced by a Script Component becomes a `private partial`
    // Fill_{Column} seam a human implements in a second part of this partial class, instead of
    // being silently omitted. Opt-in because it deliberately makes the generated project FAIL to
    // build (CS8795) until every seam is filled -- which is the point: today a package missing
    // six Script-Component columns still builds clean, so "it compiles" means less than it looks.
    // Scoped to Script Components only (Tier 2, source present in the .dtsx). Any OTHER
    // unrecognized producer keeps its plain gap: that is missing TOOL support, and offering a
    // per-package hand-patch there would hide one systemic emitter gap behind N patches.
    bool EmitSeams = false,
    // 1-to-1 component-to-function mapping round (2026-09). One registry SHARED across every
    // TransformEmitter.Emit call for the whole package (PackageGenerator creates exactly one, in
    // Generate() itself, and threads it into every call site) -- this is what lets DER_Enrich (a
    // Derived Column shared upstream of a Conditional Split, or reused across a Union-All-remerge
    // pair of branches) get exactly ONE static holder class, referenced identically from every
    // branch that needs it, instead of the SAME method bodies emitted byte-for-byte into each
    // branch's own transform class. Null (the default) keeps every OTHER caller -- direct unit
    // tests constructing a TransformRequest in isolation -- on the OLD behavior (a Derived
    // Column's own compute method lives on the transform class itself), so this is purely
    // additive: nothing about existing TransformEmitterTests needed to change for this round.
    ComponentHolderRegistry? Holders = null);

/// <summary>See <see cref="TransformRequest.Holders"/>. Keyed by the owning component's own
/// <c>RefId</c> (a real .dtsx identity), never its display NAME -- two different Derived Column
/// components can share SSIS's own schema-default name ("Derived Column 1") across different Data
/// Flow Tasks in one package, and this guarantees each still gets its own reserved, package-wide
/// unique class name via <see cref="ReserveName"/> rather than silently colliding.</summary>
public sealed class ComponentHolderRegistry
{
    /// <summary>P3.9a (Appendix F.6). Null keeps ssis names for Derived Column holders (DER_*) and Data
    /// Conversion holders (DCONV_*); non-null (--naming domain) derives them via F.6.1 and F.2. Set once by
    /// <c>PackageGenerator.Generate</c>, the registry's only constructor site.</summary>
    public NamingService? Naming { get; init; }

    /// <summary>Package <c>User::</c> variables a Derived Column may read via <c>ctx.Variables</c>.</summary>
    public IReadOnlyDictionary<string, PackagePlanner.PackageVariableType>? PackageVariables { get; init; }

    private readonly HashSet<string> _usedNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _reservedNameByRefId = new(StringComparer.Ordinal);
    private readonly HashSet<string> _emittedRefIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _emittedTestRefIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _methodsByRefId = new(StringComparer.Ordinal);
    private readonly List<(string SsisName, string Unit)> _units = [];
    private readonly Dictionary<string, int> _unitIndexByRefId = new(StringComparer.Ordinal);

    /// <summary>Returns this component's own reserved static-class name, deterministically the
    /// same on every call for the same <paramref name="refId"/> -- the first caller to ask picks
    /// the name (uniquified against every other holder AND against nothing else, since a
    /// Mapping/ file's own class name lives in a separate namespace from the package class's own
    /// method names); every later caller (a second branch referencing the same shared component)
    /// gets that identical name back, so its own generated call site (<c>{Name}.{Method}(...)</c>)
    /// agrees with whichever branch's call actually caused the file to be written.</summary>
    public string ReserveName(string refId, string desiredName)
    {
        if (_reservedNameByRefId.TryGetValue(refId, out var existing)) return existing;
        var name = desiredName;
        var n = 2;
        while (!_usedNames.Add(name)) name = $"{desiredName}_{n++}";
        _reservedNameByRefId[refId] = name;
        return name;
    }

    /// <summary>True only the FIRST time this is called for a given <paramref name="refId"/> --
    /// the caller should build and return the holder's own GeneratedFile exactly then. Every
    /// subsequent call (a second, third, ... branch referencing the same shared component) skips
    /// re-emitting it: <see cref="ReserveName"/> already guarantees they compute the identical
    /// call site regardless.</summary>
    public bool ShouldEmit(string refId) => _emittedRefIds.Add(refId);

    /// <summary>True once a holder file for <paramref name="refId"/> has been emitted by any flow
    /// in the package (U3, Wave U). Test emitters check this before referencing a holder class.</summary>
    public bool IsEmitted(string refId) => _emittedRefIds.Contains(refId);

    /// <summary>First caller only: gates a holder's own starter-test file (U3). Kept separate from
    /// <see cref="ShouldEmit"/> so the holder file and its test file can be decided independently.</summary>
    public bool ShouldEmitTests(string refId) => _emittedTestRefIds.Add(refId);

    /// <summary>Records that a holder class carries a public static method named
    /// <paramref name="methodName"/> (U3). Test emitters only call methods recorded here.</summary>
    public void RecordMethod(string refId, string methodName)
    {
        if (!_methodsByRefId.TryGetValue(refId, out var set)) _methodsByRefId[refId] = set = new HashSet<string>(StringComparer.Ordinal);
        set.Add(methodName);
    }

    public bool HasMethod(string refId, string methodName) =>
        _methodsByRefId.TryGetValue(refId, out var set) && set.Contains(methodName);

    /// <summary>README "C# unit" entry (U3): the class that holds this component's methods. A direct
    /// class name always replaces an earlier folded entry for the same component.</summary>
    public void RecordDirectUnit(string refId, string ssisName, string className)
    {
        if (_unitIndexByRefId.TryGetValue(refId, out var index)) _units[index] = (ssisName, className);
        else
        {
            _unitIndexByRefId[refId] = _units.Count;
            _units.Add((ssisName, className));
        }
    }

    /// <summary>README "C# unit" entry (U3) for a component whose converted columns all fold into an
    /// inline expression: no class of its own. Never overwrites a direct entry.</summary>
    public void RecordFoldedUnit(string refId, string ssisName)
    {
        if (_unitIndexByRefId.ContainsKey(refId)) return;
        _unitIndexByRefId[refId] = _units.Count;
        _units.Add((ssisName, "folded"));
    }

    public IReadOnlyList<(string SsisName, string Unit)> Units => _units;
}

/// <summary>
/// How a full-cache Lookup's added columns are resolved, once a human has confirmed the join key
/// SSIS does not persist (see <c>GapDecisionSpec</c>). <see cref="OutputToReferenceColumn"/> maps
/// each of the Lookup's own output column names to the reference-table column it copies from --
/// read from the output column's own <c>CopyFromReferenceColumn</c> custom property, which IS
/// persisted (unlike the join key), so only the key itself ever needed deciding.
/// </summary>
public sealed record LookupJoinSpec(
    string CacheClassName,
    string CacheParameterName,
    string InputColumnName,
    string KeyClrTypeName,
    IReadOnlyDictionary<string, string> OutputToReferenceColumn,
    // U5 (plan Wave U): the Lookup unit class (Mapping/{UnitClassName}.cs, see LookupUnitEmitter) the
    // transform receives in its constructor. Its Match(row) is the only join access a transform uses.
    string UnitClassName);

/// <summary>
/// Emits one Data Flow Task's Derived Column transform, e.g.
/// LoadEmployees.Mapping.EmployeeTransform. A destination column is treated as COMPUTED when
/// its name matches one of <see cref="TransformRequest.DerivedColumns"/>' own output columns
/// (its Expression gets translated via ExpressionTranslator); every other destination column
/// is a plain passthrough (<c>row.ColumnName</c>) -- this mirrors CLAUDE.md's own
/// passthrough-lineage finding (a synchronous transform's untouched columns are never
/// re-emitted as its own output columns) and matches the hand-written EmployeeTransform/
/// DepartmentTransform/DesignationTransform exactly (both call sites there pass a single-
/// element list). A Conditional Split branch that passes through its own "tag" Derived Column
/// after the split (see PackagePlanner.ResolveBranch) passes that column here too, alongside
/// any Derived Column shared upstream of the split -- computed columns are merged across every
/// list entry, first-registered wins on a name collision (not evidenced in any real package;
/// each Derived Column step normally adds distinct new columns).
/// </summary>
public static class TransformEmitter
{
    public sealed record TransformEmitResult(EmitResult Result, IReadOnlySet<string> SsisFunctionsUsed);

    public static TransformEmitResult Emit(TransformRequest request)
    {
        var gaps = new List<GenerationGap>();
        var functionsUsed = new HashSet<string>();
        var lineage = LineageBuilder.Build(request.Pipeline);
        var columnTypes = BuildColumnTypeLookup(request.Pipeline);

        var computedByName = new Dictionary<string, DerivedExpression>();
        var replacedByName = new Dictionary<string, DerivedExpression>();
        foreach (var derivedColumn in request.DerivedColumns)
        {
            foreach (var column in derivedColumn.Outputs
                .Where(o => o.IsErrorOut != true)
                .SelectMany(o => o.Columns)
                .Where(c => c.Expression is not null))
            {
                computedByName.TryAdd(column.Name, new DerivedExpression(column.Name, column.RefId, column.Expression, column.FriendlyExpression, derivedColumn.Name, derivedColumn.RefId));
            }

            // "Replace <column>" mode: the expression lives on the readWrite INPUT column and no
            // output column is declared, so the column keeps its upstream lineageId and used to
            // resolve straight back to the true source -- generating a plain passthrough of the
            // RAW value while real SSIS applied the expression. Silently wrong data, zero gaps.
            foreach (var input in derivedColumn.Inputs)
            {
                foreach (var column in input.Columns.Where(c => c.Expression is not null))
                {
                    replacedByName.TryAdd(column.CachedName, new DerivedExpression(column.CachedName, column.RefId, column.Expression, column.FriendlyExpression, derivedColumn.Name, derivedColumn.RefId));
                }
            }
        }

        // A Data Conversion output column has no Expression (see DataConvertPayload's own doc
        // comment) -- it's keyed separately here rather than folded into computedByName, since
        // it needs a different translation path (a SsisFn.To*() call against the RAW source
        // column, resolved via the "DataConversion" lineage edge LineageBuilder emits, not
        // ExpressionTranslator).
        var convertedByName = new Dictionary<string, DataConversionColumnSpec>();
        foreach (var dataConversion in request.DataConversions ?? [])
        {
            foreach (var column in dataConversion.DataConvert?.Columns ?? [])
                convertedByName.TryAdd(column.OutputColumnName, column);
        }

        // A Copy Column output column has no Expression either (see CopyMapPayload's own doc
        // comment) -- keyed separately here, same shape as convertedByName above, but resolved
        // via TranslateCopyMap (a plain passthrough, no SsisFn.* wrapper) rather than
        // TranslateDataConversion.
        // U3 (Wave U): output column name -> the Data Conversion component that produces it, so a
        // direct column can be routed to that component's own static holder class.
        var convertedOwnerByName = new Dictionary<string, PipelineComponentSpec>(StringComparer.Ordinal);
        foreach (var dataConversion in request.DataConversions ?? [])
            foreach (var column in dataConversion.DataConvert?.Columns ?? [])
                convertedOwnerByName.TryAdd(column.OutputColumnName, dataConversion);
        var pendingDataConvertFiles = new List<GeneratedFile>();

        var copiedByName = new Dictionary<string, CopyMapColumnSpec>();
        foreach (var copyMap in request.CopyMaps ?? [])
        {
            foreach (var column in copyMap.CopyMap?.Columns ?? [])
                copiedByName.TryAdd(column.OutputColumnName, column);
        }

        var resolved = PipelineResolver.ResolveDestinationInput(request.DestinationComponent);
        foreach (var unresolved in resolved.Unresolved)
            gaps.Add(new GenerationGap($"{request.EntityName}.{unresolved.ColumnName}", unresolved.Reason));

        // Independently reproduces EntityEmitter's own identifier mapping for THIS destination
        // (same PipelineResolver.ResolveDestinationInput list, same order) -- see
        // PackageGenerator.MakeColumnIdentifierResolver's own doc comment. Every DESTINATION-side
        // identifier below (the LHS of each object-initializer assignment, a compute-method name
        // keyed off the column, a Script Component seam's own record property) is resolved
        // through this so it always agrees with the entity property EntityEmitter actually
        // declared. A SOURCE-side reference (row.{X}) is a different list (the source row type's
        // own declared columns) and uses bare PackageGenerator.SanitizeIdentifier instead -- see
        // that method's own doc comment for the one accepted, unevidenced limitation this implies.
        var destinationIdentifierOf = PackageGenerator.MakeColumnIdentifierResolver();

        // The destination's own input column CACHES the SOURCE's buffer type (e.g. "r8"),
        // independent of the destination's own EXTERNAL (real table) column type resolved.Type
        // already carries (e.g. "i4") -- these normally agree, but an Excel Source's own output
        // is ALWAYS typed r8/wstr regardless of the real intended column type (Excel/ACE OLEDB
        // has no narrower numeric types at all), first hit real 2026-08-28 by RBC_Demo_ETL's own
        // DFT_ExcelImport (CustomerID: r8 from the worksheet, i4 at the destination table). SSIS
        // itself accepts this pairing (the OLE DB provider does its own implicit conversion at
        // insert time); a plain `row.ColumnName` PASSTHROUGH in GENERATED C# does not, and
        // double->int is not an implicit C# conversion -- confirmed as a real CS0266 compile
        // error, not assumed, by actually building a fixture reproducing this exact real
        // pairing.
        // A Flat File Destination has no real narrowing risk at all -- every column it writes is
        // fundamentally text (its own connection manager types EVERY column DT_WSTR regardless of
        // what feeds it, confirmed real from this destination type's own connection-manager
        // builder), unlike an OLE DB Destination's binary/typed columns where a genuine coercion
        // decision (round/truncate/checked) is needed. So a Flat File Destination never GAPS a
        // type mismatch -- it widens via ToString() instead (flatFileStringConversionColumns,
        // consumed by the plain-passthrough case below). Confirmed as a real, previously-latent
        // gap (this check originally reported it, then a raw `row.ID` assignment still failed
        // CS0029 int->string once the gap was merely suppressed) by actually generating and
        // building this exact pairing: a Multicast branch's own int ID column feeding a Flat File
        // Destination.
        // The one evidenced OLE DB/ADO NET numeric pairing (r8 source -> i4 destination) is
        // resolved via SsisFn.NarrowR8ToI4 instead of gapping (2026-08-28) -- measured empirically
        // against a real dtexec run (synthetic-numeric-coercion-tables.sql) rather than guessed:
        // SSIS's own OLE DB Destination rounds to the nearest integer, ties-to-EVEN, exactly
        // matching .NET's own default Math.Round rule. A second evidenced pairing (string source
        // -> int destination, e.g. Package_Exports' own DFT_AdoNetRoundTrip: CustomerID read as
        // wstr,20 from a text-typed staging column, i4 at CustomerExportLog) is resolved via
        // SsisFn.ParseWstrToI4 the same way (2026-08-30) -- measured empirically against a real
        // dtexec run (synthetic-string-to-int-coercion-tables.sql): the string parses as a
        // number then rounds ties-to-even, the same rule, but unlike r8->i4 this pairing's
        // FAILURE mode is ALSO measured (non-numeric/empty/whitespace-only/out-of-range text
        // makes the real probe fail hard), so the generated helper throws to match rather than
        // nulling out. Three more pairings (i8->i4, numeric->i4, r4->i4) were named as candidates
        // with no real evidenced instance anywhere in the tracked portfolio, and measured
        // speculatively 2026-08-30 (synthetic-int-numeric-coercion-tables.sql): a real dtexec run
        // confirmed the SAME round-to-nearest-ties-to-even rule as r8->i4/wstr->i4 for both
        // float-shaped pairings (numeric, r4); i8->i4 has no rounding question at all (both sides
        // are already integers). A sixth pairing, int source -> decimal destination
        // (i4 -> numeric), was added 2026-09-18 with NO dtexec probe at all -- unlike every
        // pairing above, it is a strictly WIDENING, lossless C#-native implicit conversion (a
        // decimal has far more precision than a 32-bit int could ever need), so there is no
        // rounding/truncation/overflow question to measure. Real, evidenced instance:
        // sql-server-samples' DailyETLMain.dtsx, StockHolding_Staging's own "Last Cost Price"
        // (an OLE DB Source buffers it as i4 from a SqlCommand's own `int` result-set column,
        // the real destination table's column is decimal(18,2)). Any OTHER numeric pairing still
        // gaps rather than guessing the same rule applies -- a wrong guess would silently corrupt
        // data instead of failing loudly.
        var isFlatFileDestination = request.DestinationComponent.ComponentClassId == "Microsoft.FlatFileDestination";
        var inputColumnsByRefId = request.DestinationComponent.Inputs.FirstOrDefault()?.Columns
            .ToDictionary(c => c.RefId) ?? [];
        var mismatchedTypeColumns = new HashSet<string>();
        var flatFileStringConversionColumns = new HashSet<string>();
        var narrowedR8ToI4Columns = new HashSet<string>();
        var narrowedI8ToI4Columns = new HashSet<string>();
        var narrowedNumericToI4Columns = new HashSet<string>();
        var narrowedR4ToI4Columns = new HashSet<string>();
        var widenedI4ToNumericColumns = new HashSet<string>();
        var formattedI4AsStrColumns = new HashSet<string>();
        // Precomputed via the shared detector (not inline) because PackageGenerator's
        // ResolveNullableColumnNames needs the SAME answer before EntityEmitter runs --
        // ParseWstrToI4 always returns int? (string/string? are the same runtime type, unlike
        // double/double?, so there's no non-nullable overload to fall back on), so the
        // destination entity property must already be nullable-inferred by the time
        // EntityEmitter sees it. Computing this twice would risk the two answers drifting apart.
        var parsedWstrToI4Columns = DetectParsedWstrToI4Columns(request.DestinationComponent);
        foreach (var column in resolved.Columns)
        {
            if (column.Type is null) continue;
            if (!inputColumnsByRefId.TryGetValue(column.PipelineColumnRefId, out var inputColumn)) continue;
            var sourceType = SsisPipelineTypeMap.Resolve(inputColumn.CachedDataType);
            if (sourceType is null || sourceType.ClrTypeName == column.Type.ClrTypeName) continue;

            if (isFlatFileDestination)
            {
                flatFileStringConversionColumns.Add(column.PipelineColumnName);
                continue;
            }

            var coercion = ResolveNumericCoercion(sourceType.ClrTypeName, column.Type.ClrTypeName);
            if (coercion is { } kind)
            {
                switch (kind)
                {
                    case NumericCoercionKind.NarrowR8ToI4: narrowedR8ToI4Columns.Add(column.PipelineColumnName); break;
                    case NumericCoercionKind.NarrowI8ToI4: narrowedI8ToI4Columns.Add(column.PipelineColumnName); break;
                    case NumericCoercionKind.NarrowNumericToI4: narrowedNumericToI4Columns.Add(column.PipelineColumnName); break;
                    case NumericCoercionKind.NarrowR4ToI4: narrowedR4ToI4Columns.Add(column.PipelineColumnName); break;
                    case NumericCoercionKind.WidenI4ToNumeric: widenedI4ToNumericColumns.Add(column.PipelineColumnName); break;
                    case NumericCoercionKind.Str: formattedI4AsStrColumns.Add(column.PipelineColumnName); break;
                }
                continue;
            }

            if (parsedWstrToI4Columns.Contains(column.PipelineColumnName)) continue;

            mismatchedTypeColumns.Add(column.PipelineColumnName);
            gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                $"source column '{column.PipelineColumnName}' is buffered as {sourceType.ClrTypeName} but the destination column is {column.Type.ClrTypeName} -- a numeric coercion on a plain passthrough column is not generated yet (SSIS's own OLE DB provider performs this implicitly at insert time; this tool has no evidence for which rounding/truncation rule to reproduce)"));
        }

        // A real, previously-SILENT bug (RBC_Demo_ETL's own Package.dtsx/DFT_LoadCustomers,
        // found 2026-08-30): the "everything not computed/converted is a genuine passthrough"
        // assumption below is only true when the column's actual producer is a real source or a
        // known structural pass-through -- it breaks the moment SOME OTHER pipeline component
        // (a Script Component being the concrete evidenced case: SCR_CleanseCustomerRow adds
        // FullName/CleanEmail/IsValidRow/LoadDateTime, none of which exist on the raw CSV row
        // type) genuinely SYNTHESIZES a new column with that name. The report showed ZERO gaps
        // for this flow; only actually building the generated project surfaced the CS1061s. Not
        // lineage-traced (Sort/Merge/UnionAll's own output columns get a FRESH lineageId,
        // confirmed by reading Package_Transforms.dtsx's own MRG_SortedUnion input->output
        // OutputColumnLineageID reference directly -- tracing lineage back from the destination
        // would misidentify Sort/Merge themselves as "the producer" and wrongly gap every
        // already-working Sort/Merge/UnionAll remerge flow). Instead: any component in this
        // flow's pipeline whose type ISN'T recognized as a real source, a known structural
        // pass-through, or one of the two types already resolved above (Derived Column, Data
        // Conversion) has its own output columns collected here; a destination column matching
        // one of those names by NAME is flagged as a gap instead of guessed at.
        var unrecognizedComponentColumns = new Dictionary<string, PipelineComponentSpec>();
        if (!request.TrustAllPassthroughColumns)
        {
            foreach (var comp in request.Pipeline.Components)
            {
                if (IsRecognizedPassthroughComponent(comp)) continue;
                foreach (var output in comp.Outputs.Where(o => o.IsErrorOut != true))
                    foreach (var col in output.Columns)
                        unrecognizedComponentColumns.TryAdd(col.Name, comp);

                // IN-PLACE MODIFICATION, the structural blind spot this gate was missing. A
                // component that REWRITES an existing column declares no output column for it --
                // it marks its own input column usageType="readWrite" and the column keeps its
                // upstream lineageId. Collecting only output columns above therefore left such a
                // column looking exactly like an untouched passthrough. Any readWrite input
                // column on a component this tool does not understand is now named as a gap.
                // Derived Column is excluded because replacedByName resolves it properly (it is
                // not in RecognizedPassthroughComponentClassIds, so it would otherwise land
                // here); Character Map and anything else unmodelled correctly does land here,
                // because no MapFlags semantics have ever been measured.
                if (comp.ComponentClassId == "Microsoft.DerivedColumn") continue;
                foreach (var input in comp.Inputs)
                    foreach (var col in input.Columns.Where(c => string.Equals(c.UsageType, "readWrite", StringComparison.OrdinalIgnoreCase)))
                        unrecognizedComponentColumns.TryAdd(col.CachedName, comp);
            }
        }

        var assignments = new List<string>();
        // One entry per Derived-Column-computed destination column: a small, named, independently
        // callable function (see AddComputeMethod's own doc comment for why this is scoped to
        // Derived Column only, not every non-passthrough branch).
        var computeMethods = new List<string>();
        // Tier-2 combined-seam declarations (--seams), one per Script Component (not per column
        // -- see ScriptComponentGroup's own doc comment). Empty unless EmitSeams and a Script
        // Component genuinely produces one of this destination's columns.
        var seams = new List<string>();
        // Every column a Script Component produces, grouped by the component's own RefId --
        // populated during the main loop below, consolidated into one seam/gap per component
        // AFTER the loop, once every one of that component's columns reaching this destination is
        // known. Dictionary iteration order matches insertion order here (no removals), matching
        // this project's own established determinism convention elsewhere.
        var scriptComponentGroups = new Dictionary<string, ScriptComponentGroup>();
        // Cache per producer RefId so a multi-column component (the evidenced shape only ever
        // produces 2, but nothing requires that of the cache itself) is only pattern-matched
        // once. See FlatFileErrorScriptComponentRecognizer's own doc comment for the one exact
        // shape this promotes out of the human-reviewed seam below.
        var autoRecognizedByRefId = new Dictionary<string, IReadOnlyDictionary<string, string>?>();
        // 1-to-1 component-to-function mapping round (2026-09): one entry per Derived Column
        // component actually referenced by THIS destination's own resolved columns, keyed by that
        // component's own RefId -- see TransformRequest.Holders' own doc comment for why a shared,
        // per-package ComponentHolderRegistry is what lets two branches sharing one upstream
        // Derived Column (e.g. a Conditional Split's own shared "enrich" step) reference the SAME
        // static holder class instead of each emitting a byte-identical private copy of it.
        var holderMethodsByRefId = new Dictionary<string, (string ClassName, List<string> Lines)>();
        var variableReferences = BuildVariableReferences(request.Holders?.PackageVariables);
        foreach (var column in resolved.Columns)
        {
            // The C# identifier EntityEmitter declared for this SAME raw external column name --
            // every identifier-position use below routes through this, never the raw name
            // directly; every diagnostic/gap-message use below keeps the raw name (more honest
            // for a human reading it, and this project's own established convention).
            var destId = destinationIdentifierOf(column.ExternalColumnName);

            // A replaced column has the SAME name as the upstream column it rewrites, whereas a
            // computed one introduces a new name, so these two lookups cannot collide.
            if (computedByName.TryGetValue(column.PipelineColumnName, out var derivedColumn) ||
                replacedByName.TryGetValue(column.PipelineColumnName, out derivedColumn))
            {
                var translated = TranslateDerivedColumn(derivedColumn, request.EntityName, destId, lineage, columnTypes, request.NullableColumnNames, convertedByName, copiedByName, variableReferences);
                if (translated is NotTranslatable notTranslatable)
                {
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}", notTranslatable.Reason));
                    continue;
                }

                var expr = ((TranslatedOk)translated).CSharpExpression;
                CollectSsisFunctions(expr, functionsUsed);
                var isNullable = request.NullableColumnNames?.Contains(column.PipelineColumnName) ?? false;
                var returnType = column.Type is null ? "object" : column.Type.ClrTypeName + (isNullable ? "?" : "");
                var friendlyComment = derivedColumn.FriendlyExpression ?? derivedColumn.Expression;

                if (request.Holders is { } holders)
                {
                    // Named after the real SSIS Derived Column component ("DER_Enrich"), not the
                    // transform class -- see PackageClassEmitter/ComponentManifestEmitter's own
                    // naming table. The method itself keeps the destination's own external column
                    // name (no "Compute" prefix, matching the plan's own worked example --
                    // "DER_Enrich.FullName(row, ctx)").
                    var ownerClassName = holders.ReserveName(derivedColumn.OwnerComponentRefId, holders.Naming is null ? PackageGenerator.SanitizeIdentifier(derivedColumn.OwnerComponentName) : NamingService.DerivationClass(derivedColumn.OwnerComponentName));
                    if (!holderMethodsByRefId.TryGetValue(derivedColumn.OwnerComponentRefId, out var holder))
                        holderMethodsByRefId[derivedColumn.OwnerComponentRefId] = holder = (ownerClassName, []);
                    AddComputeMethod(holder.Lines, destId, returnType, request.RowTypeName, expr, friendlyComment);
                    holders.RecordMethod(derivedColumn.OwnerComponentRefId, destId);
                    holders.RecordDirectUnit(derivedColumn.OwnerComponentRefId, derivedColumn.OwnerComponentName, ownerClassName);
                    assignments.Add($"        {destId} = {ownerClassName}.{destId}(row, ctx),");
                }
                else
                {
                    var methodName = $"Compute{destId}";
                    AddComputeMethod(computeMethods, methodName, returnType, request.RowTypeName, expr, friendlyComment);
                    assignments.Add($"        {destId} = {methodName}(row, ctx),");
                }
            }
            else if (convertedByName.TryGetValue(column.PipelineColumnName, out var conversion))
            {
                // U3 (Wave U): a direct Data Conversion column is a call to its own component's static
                // holder method (Mapping/<DCONV>.cs), not an inline SsisFn wrapper. A folded column (its
                // source is a Derived Column) has no method and falls through to the inline path below.
                if (request.Holders is { } dcHolders
                    && convertedOwnerByName.TryGetValue(column.PipelineColumnName, out var dcOwner)
                    && PlanDataConvertHolder(dcHolders, request.Pipeline, dcOwner, lineage, request.MappingNamespace,
                        request.RowTypeNamespace, request.RowTypeName, request.SsisFnNamespace) is { } dcPlan
                    && dcPlan.Methods.FirstOrDefault(m => m.OutputColumnName == column.PipelineColumnName) is { } dcMethod)
                {
                    if (dcPlan.NewFile is { } newDcFile)
                    {
                        pendingDataConvertFiles.Add(newDcFile);
                        // The holder file calls EVERY one of its methods, used by this flow or not, so every
                        // SsisFn helper any of them needs must be emitted -- not only the one this flow calls.
                        foreach (var holderMethod in dcPlan.Methods) CollectSsisFunctions(holderMethod.Expression, functionsUsed);
                    }
                    CollectSsisFunctions(dcMethod.Expression, functionsUsed);
                    assignments.Add($"        {destId} = {dcPlan.ClassName}.{dcMethod.MethodName}(row),");
                    continue;
                }

                var converted = TranslateDataConversion(conversion, column.PipelineColumnName, lineage);

                // TranslateDataConversion always resolves the "DataConversion" lineage edge to
                // SOME producing column name and blindly emits a bare row.{name} passthrough for
                // it -- it has no way to know whether that name is a real row property. It might
                // instead be a Derived Column's OWN computed output (the real evidenced shape: a
                // static-literal Derived Column feeding a Data Conversion, e.g. dimcustomer.dtsx's
                // "ssc" -> "Copy of ssc"). Checked here, after the call, by seeing whether the
                // SAME lineage edge's own source name is ALSO a key in computedByName -- reusing
                // TranslateDerivedColumn (the mirror-image mechanism used a few lines up for a
                // Derived Column referencing a Data Conversion output) to resolve that expression
                // first, then wrapping the result the same way TranslateDataConversion itself
                // wraps a plain row reference.
                if (converted is TranslatedOk)
                {
                    var conversionEdge = lineage.Edges.FirstOrDefault(e => e.Kind == "DataConversion" && e.ToColumnName == column.PipelineColumnName);
                    if (conversionEdge is not null && computedByName.TryGetValue(conversionEdge.FromColumnName, out var derivedSource))
                    {
                        var derivedTranslated = TranslateDerivedColumn(
                            derivedSource, request.EntityName, column.ExternalColumnName, lineage, columnTypes,
                            request.NullableColumnNames, convertedByName, copiedByName, variableReferences);
                        converted = derivedTranslated is TranslatedOk derivedOk
                            ? TranslateDataConversionFromRawExpression(conversion, derivedOk.CSharpExpression)
                            : derivedTranslated;
                    }
                }

                if (converted is NotTranslatable notTranslatable)
                {
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}", notTranslatable.Reason));
                    continue;
                }

                var expr = ((TranslatedOk)converted).CSharpExpression;
                CollectSsisFunctions(expr, functionsUsed);
                assignments.Add($"        {destId} = {expr},");
            }
            else if (copiedByName.TryGetValue(column.PipelineColumnName, out var copyMapColumn))
            {
                // TranslateCopyMap resolves the column's TRUE originating producer via its own
                // "CopyMap" lineage edge -- a genuinely different pipeline buffer type than what
                // the main mismatch-detection loop above saw (it only ever compares the
                // DESTINATION's own immediate cached input-column type, which can disagree once a
                // Copy Column sits behind a Union All/Sort/Merge boundary whose own buffer
                // re-declares the type). A real client bug, found 2026-10-16: a DateTime-typed
                // column reaching a string-typed destination through exactly this path compiled
                // broken (CS0029) because this branch never consulted the mismatch machinery at
                // all. Re-check here against the TRUE source type -- same "resolve through the
                // lineage edge, don't trust the immediate buffer" discipline
                // TranslateDerivedColumn's own Copy-Column-reference branch already applies.
                var copyEdge = lineage.Edges.FirstOrDefault(e => e.Kind == "CopyMap" && e.ToColumnName == column.PipelineColumnName);
                var trueSourceType = copyEdge is not null && columnTypes.TryGetValue(copyEdge.FromColumnRefId, out var copySourceColumn)
                    ? SsisPipelineTypeMap.Resolve(copySourceColumn.DataType)
                    : null;

                if (!isFlatFileDestination && trueSourceType is not null && column.Type is not null
                    && trueSourceType.ClrTypeName != column.Type.ClrTypeName)
                {
                    var sourceIdentifier = PackageGenerator.SanitizeIdentifier(copyEdge!.FromColumnName);
                    var coercionKind = ResolveNumericCoercion(trueSourceType.ClrTypeName, column.Type.ClrTypeName);
                    if (coercionKind is { } kind)
                    {
                        var coercedExpr = NumericCoercionExpressionBuilder.Build(kind, sourceIdentifier);
                        CollectSsisFunctions(coercedExpr, functionsUsed);
                        assignments.Add($"        {destId} = {coercedExpr},");
                        continue;
                    }

                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                        $"source column '{copyEdge.FromColumnName}' (via Copy Column) is buffered as {trueSourceType.ClrTypeName} but the destination column is {column.Type.ClrTypeName} -- a numeric/string coercion on a Copy Column passthrough column is not generated yet"));
                    continue;
                }

                if (isFlatFileDestination && trueSourceType is not null && column.Type is not null
                    && trueSourceType.ClrTypeName != column.Type.ClrTypeName)
                {
                    // Every column a Flat File Destination writes is fundamentally text -- same
                    // widen-via-ToString() rule the main loop already applies, just reached
                    // through the Copy Column's own true source identifier instead.
                    var isNullable = request.NullableColumnNames?.Contains(copyEdge!.FromColumnName) == true;
                    var flatFileExpr = FlatFileStringConversionExpressionBuilder.Build(PackageGenerator.SanitizeIdentifier(copyEdge!.FromColumnName), isNullable);
                    assignments.Add($"        {destId} = {flatFileExpr},");
                    continue;
                }

                var copied = TranslateCopyMap(copyMapColumn, column.PipelineColumnName, lineage);
                if (copied is NotTranslatable notTranslatable)
                {
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}", notTranslatable.Reason));
                    continue;
                }

                var expr = ((TranslatedOk)copied).CSharpExpression;
                assignments.Add($"        {destId} = {expr},");
            }
            else if (request.LookupJoin is { } join
                     && join.OutputToReferenceColumn.TryGetValue(column.PipelineColumnName, out var referenceColumn))
            {
                // Indexer, not TryGetValue: a full-cache Lookup whose no-match output is not
                // routed anywhere FAILS the component on a miss (SSIS's own default), so throwing
                // KeyNotFoundException is the faithful translation. A Lookup that redirects
                // no-match rows is a different, unsupported shape -- PackageGenerator gaps it
                // rather than reaching here.
                assignments.Add($"        {destId} = {LookupJoinExpressionBuilder.Build(join, referenceColumn)},");
            }
            else if (flatFileStringConversionColumns.Contains(column.PipelineColumnName))
            {
                // A nullable-inferred source column needs a null-conditional ToString() (empty
                // string for a genuine NULL) rather than a plain one, which would NullReferenceException.
                var isNullable = request.NullableColumnNames?.Contains(column.PipelineColumnName) == true;
                var expr = FlatFileStringConversionExpressionBuilder.Build(PackageGenerator.SanitizeIdentifier(column.PipelineColumnName), isNullable);
                assignments.Add($"        {destId} = {expr},");
            }
            else if (narrowedR8ToI4Columns.Contains(column.PipelineColumnName))
            {
                // SsisFn.NarrowR8ToI4 has both a double and a double? overload -- the same call
                // shape works whether or not this column is nullable-inferred, unlike the Flat
                // File string-conversion case above (which needs the null-conditional `?`
                // operator itself, not just an overload).
                var expr = NumericCoercionExpressionBuilder.Build(NumericCoercionKind.NarrowR8ToI4, PackageGenerator.SanitizeIdentifier(column.PipelineColumnName));
                CollectSsisFunctions(expr, functionsUsed);
                assignments.Add($"        {destId} = {expr},");
            }
            else if (narrowedI8ToI4Columns.Contains(column.PipelineColumnName))
            {
                var expr = NumericCoercionExpressionBuilder.Build(NumericCoercionKind.NarrowI8ToI4, PackageGenerator.SanitizeIdentifier(column.PipelineColumnName));
                CollectSsisFunctions(expr, functionsUsed);
                assignments.Add($"        {destId} = {expr},");
            }
            else if (narrowedNumericToI4Columns.Contains(column.PipelineColumnName))
            {
                var expr = NumericCoercionExpressionBuilder.Build(NumericCoercionKind.NarrowNumericToI4, PackageGenerator.SanitizeIdentifier(column.PipelineColumnName));
                CollectSsisFunctions(expr, functionsUsed);
                assignments.Add($"        {destId} = {expr},");
            }
            else if (narrowedR4ToI4Columns.Contains(column.PipelineColumnName))
            {
                var expr = NumericCoercionExpressionBuilder.Build(NumericCoercionKind.NarrowR4ToI4, PackageGenerator.SanitizeIdentifier(column.PipelineColumnName));
                CollectSsisFunctions(expr, functionsUsed);
                assignments.Add($"        {destId} = {expr},");
            }
            else if (widenedI4ToNumericColumns.Contains(column.PipelineColumnName))
            {
                // SsisFn.WidenI4ToNumeric has both an int and an int? overload -- the same call
                // shape works whether or not this column is nullable-inferred, same reasoning as
                // every other coercion helper above.
                var expr = NumericCoercionExpressionBuilder.Build(NumericCoercionKind.WidenI4ToNumeric, PackageGenerator.SanitizeIdentifier(column.PipelineColumnName));
                CollectSsisFunctions(expr, functionsUsed);
                assignments.Add($"        {destId} = {expr},");
            }
            else if (formattedI4AsStrColumns.Contains(column.PipelineColumnName))
            {
                // SsisFn.Str has no nullable overload (ErrorCode/ErrorColumn are never
                // nullable-inferred) -- a nullable-inferred int source reaching this branch would
                // need one added; unevidenced for this feature, so not built speculatively.
                var expr = NumericCoercionExpressionBuilder.Build(NumericCoercionKind.Str, PackageGenerator.SanitizeIdentifier(column.PipelineColumnName));
                CollectSsisFunctions(expr, functionsUsed);
                assignments.Add($"        {destId} = {expr},");
            }
            else if (parsedWstrToI4Columns.Contains(column.PipelineColumnName))
            {
                var expr = NumericCoercionExpressionBuilder.Build(NumericCoercionKind.ParseWstrToI4, PackageGenerator.SanitizeIdentifier(column.PipelineColumnName));
                CollectSsisFunctions(expr, functionsUsed);
                assignments.Add($"        {destId} = {expr},");
            }
            else if (unrecognizedComponentColumns.TryGetValue(column.PipelineColumnName, out var producer))
            {
                if (producer.ScriptComponent is null && !SourceInfo.IsPortableUnknownTransform(producer))
                {
                    // Any OTHER unrecognized producer (not a Script Component) stays Unclassified,
                    // per-column, unchanged -- that is missing TOOL support, and grouping/hand-
                    // patching it per package would hide one systemic emitter gap behind N patches.
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                        $"column '{column.PipelineColumnName}' is produced by '{producer.Name}' ({producer.ComponentClassId}), a component type this tool does not translate -- cannot safely generate a passthrough reference.",
                        Kind: GapKind.Unclassified));
                    continue;
                }

                // Promote the one narrow, measured, repeating shape (a Flat File Source error
                // output's Script Component -- see FlatFileErrorScriptComponentRecognizer's own
                // doc comment) straight to a deterministic assignment, bypassing the seam/gap
                // mechanism below entirely. Cached per producer so a component with more than one
                // deferred column here is only pattern-matched once.
                if (!autoRecognizedByRefId.TryGetValue(producer.RefId, out var autoRecognized))
                    autoRecognizedByRefId[producer.RefId] = autoRecognized = FlatFileErrorScriptComponentRecognizer.TryRecognize(producer);
                if (autoRecognized is not null && autoRecognized.TryGetValue(column.ExternalColumnName, out var autoExpr))
                {
                    assignments.Add($"        {destId} = {autoExpr},");
                    continue;
                }

                // The destination entity's own property type, resolved by EXACTLY the rule
                // EntityEmitter uses -- a seam whose return type disagreed with the property it
                // feeds would turn a clear CS8795 ("fill this in") into a confusing CS0029.
                var seamIsNullable = request.NullableColumnNames?.Contains(column.PipelineColumnName) ?? false;
                var seamType = column.Type is null
                    ? null
                    : seamIsNullable ? column.Type.ClrTypeName + "?" : column.Type.ClrTypeName;

                if (seamType is null)
                {
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                        $"column '{column.PipelineColumnName}' is produced by {(producer.ScriptComponent is null ? "unrecognized component" : "Script Component")} '{producer.Name}' but its own destination type could not be resolved -- cannot generate a seam for it.",
                        Kind: producer.ScriptComponent is null ? GapKind.Unclassified : GapKind.ScriptComponentColumn, EvidenceRefId: producer.RefId));
                    continue;
                }

                // Deferred, not emitted here -- every column this same Script Component produces
                // (reaching this destination) needs to be known before its ONE combined seam/gap
                // can be built. See the post-loop consolidation below and ScriptComponentGroup's
                // own doc comment for why this replaced a per-column Fill_{Column} seam. Stores
                // the RAW external name (human-readable text in the consolidated gap message) --
                // the consolidation loop below independently sanitizes it into the same record
                // property/method-call identifier this column's own LHS (destId) already uses.
                if (!scriptComponentGroups.TryGetValue(producer.RefId, out var group))
                    scriptComponentGroups[producer.RefId] = group = new ScriptComponentGroup(producer);
                group.Columns.Add(new ScriptComponentGroupColumn(column.ExternalColumnName, seamType));

                if (request.EmitSeams)
                {
                    var localVar = PackageGenerator.LowerFirst(PackageGenerator.SanitizeIdentifier(producer.Name)) + "Result";
                    assignments.Add($"        {destId} = {localVar}.{PackageGenerator.SanitizeIdentifier(column.ExternalColumnName)},");
                }
                // else: EmitSeams off -- the column is simply omitted from the object initializer,
                // same as today; the group's own consolidated gap below explains why.
            }
            else if (!mismatchedTypeColumns.Contains(column.PipelineColumnName))
            {
                assignments.Add($"        {destId} = row.{PackageGenerator.SanitizeIdentifier(column.PipelineColumnName)},");
            }
        }

        // Consolidate every deferred Script-Component group into ONE seam/gap per component --
        // see ScriptComponentGroup's own doc comment. "var x = Method(row, ctx);" lines are
        // prepended to Map()'s own body (which becomes block-bodied instead of a single
        // expression the moment any exist) so a component producing several columns is computed
        // exactly once per row, not once per column.
        var scriptComponentLocals = new List<string>();
        var scriptComponentRecords = new List<string>();
        foreach (var group in scriptComponentGroups.Values)
        {
            var sanitizedName = PackageGenerator.SanitizeIdentifier(group.Producer.Name);
            // Prefixed with the TRANSFORM CLASS name, not just the component's own display
            // name: this record is declared at NAMESPACE scope (see BuildFile below), and a
            // package with more than one Data Flow Task can easily have two Script Components
            // both left at SSIS's default display name ("Script Component", never renamed) --
            // the exact same "component left at its schema default" collision class this tool
            // has already hit for other component types (OLE DB destinations, etc.), just never
            // before for a namespace-level type. TransformClassName is already guaranteed unique
            // per flow within the package (PackageGenerator disambiguates it), so prefixing with
            // it is sufficient and needs no new uniqueness machinery of its own.
            var resultTypeName = $"{request.TransformClassName}{sanitizedName}Result";
            var columnList = string.Join(", ", group.Columns.Select(c => c.ExternalColumnName));
            // An UNRECOGNIZED synchronous component (SourceInfo.IsPortableUnknownTransform) rides
            // the exact same seam mechanism as a Script Component, but there is no script to port:
            // its gap is a ComponentPort (Tier-2 mechanics, always unverified) and the wording says
            // so instead of claiming a script exists.
            var isPort = group.Producer.ScriptComponent is null;
            var portKind = isPort ? GapKind.ComponentPort : GapKind.ScriptComponentColumn;
            var portWhat = isPort
                ? $"unrecognized component '{group.Producer.Name}' ({group.Producer.ComponentClassId})"
                : $"Script Component '{group.Producer.Name}'";

            if (request.EmitSeams)
            {
                var localVar = PackageGenerator.LowerFirst(sanitizedName) + "Result";
                scriptComponentLocals.Add($"        var {localVar} = {sanitizedName}(row, ctx);");

                // Own resolver, scoped to this one group's own column list -- guards against two
                // columns THIS Script Component produces sanitizing to the same identifier
                // (unevidenced, but a duplicate record-struct property would fail to compile).
                var recordIdentifierOf = PackageGenerator.MakeColumnIdentifierResolver();
                var recordParams = group.Columns.Select(c => $"{c.SeamType} {recordIdentifierOf(c.ExternalColumnName)}").ToList();
                var recordSingle = $"internal readonly record struct {resultTypeName}({string.Join(", ", recordParams)});";
                scriptComponentRecords.Add(recordSingle.Length <= 160
                    ? recordSingle
                    : $"internal readonly record struct {resultTypeName}(\n" + string.Join(",\n", recordParams.Select(p => "    " + p)) + "\n);");

                if (seams.Count > 0) seams.Add("");
                seams.Add($"    /// <summary>{portWhat}, producing {group.Columns.Count} column(s)");
                seams.Add($"    /// together: {columnList}. Work packet: {(isPort ? "COMPONENT-PORT" : "SCRIPT-COLUMN")} {request.EntityName}.{sanitizedName}.</summary>");
                seams.Add($"    private partial {resultTypeName} {sanitizedName}({request.RowTypeName} row, in RowContext ctx);");

                // Still a BLOCKING gap, and still reported: a seam is outstanding work, not a
                // resolution. generation-readiness.md must keep saying this package is not
                // generatable until the fill exists -- which is literally true, it won't build.
                gaps.Add(new GenerationGap($"{request.EntityName}.{sanitizedName}",
                    $"{portWhat} produces {group.Columns.Count} column(s) ({columnList}) -- emitted as a single `private partial {resultTypeName} {sanitizedName}({request.RowTypeName} row, in RowContext ctx)` seam. The project will not compile (CS8795) until a second part of '{request.TransformClassName}' implements it; apply one with `ssisx apply-fills`.",
                    Kind: portKind,
                    EvidenceRefId: group.Producer.RefId,
                    TransformClassName: request.TransformClassName));

                // Companion "Script Task / Script Component seam" taxonomy row
                // (Docs/Generated-Tests-Plan.md): a filled seam is human logic, and a test for it
                // is a test-oracle packet, not something the deterministic emitter can derive --
                // a separate, non-blocking work item from the port itself, sharing its own
                // Location so both land under the same component in `gaps.json`.
                gaps.Add(new GenerationGap($"{request.EntityName}.{sanitizedName}",
                    $"{portWhat} ({sanitizedName}) has no generated test at all (a filled seam is human logic -- " +
                    $"write one exercising the ported {sanitizedName} once its seam is filled, e.g. " +
                    $"`new {request.TransformClassName}().Map(row, ctx)` on a representative `{request.RowTypeName}`).",
                    IsBlocking: false, Kind: GapKind.TestOracle, EvidenceRefId: group.Producer.RefId));
            }
            else
            {
                gaps.Add(new GenerationGap($"{request.EntityName}.{sanitizedName}",
                    $"{portWhat} produces {group.Columns.Count} column(s) ({columnList}) -- cannot safely generate a passthrough reference; its transform logic must be ported by hand, the same limitation as a Script Task. Re-run with --seams for a fillable partial-method seam instead of this plain gap.",
                    Kind: portKind,
                    EvidenceRefId: group.Producer.RefId,
                    TransformClassName: request.TransformClassName));
            }
        }

        if (assignments.Count == 0)
        {
            gaps.Add(new GenerationGap(request.TransformClassName, "no destination columns could be generated"));
            return new TransformEmitResult(new EmitResult([], gaps), functionsUsed);
        }

        var files = new List<GeneratedFile>();
        // Emit each Derived Column's own static holder class ONLY the first time this package-wide
        // registry has seen its RefId -- a second branch referencing the SAME shared component
        // (DER_Enrich) already resolved the identical class/method names via ReserveName above, so
        // its own generated call site agrees with whichever branch's call caused the file to exist,
        // without emitting a second, redundant copy of the file itself.
        if (request.Holders is { } holderRegistry)
        {
            foreach (var (refId, holder) in holderMethodsByRefId)
            {
                if (!holderRegistry.ShouldEmit(refId)) continue;
                var holderLines = BuildComponentHolderFile(request, holder.ClassName, holder.Lines);
                files.Add(new GeneratedFile($"Mapping/{holder.ClassName}.cs", Rendering.JoinLines(holderLines)));
            }
        }

        files.AddRange(pendingDataConvertFiles);
        var lines = BuildFile(request, assignments, functionsUsed, seams, computeMethods, scriptComponentLocals, scriptComponentRecords);
        files.Add(new GeneratedFile($"Mapping/{request.TransformClassName}.cs", Rendering.JoinLines(lines)));
        return new TransformEmitResult(new EmitResult(files, gaps), functionsUsed);
    }

    /// <summary>Builds one Derived Column's own static holder class file (e.g. <c>Mapping/
    /// DER_Enrich.cs</c>) -- a plain, dependency-free static class, one public static method per
    /// destination column this component computes, named after the destination's own external
    /// column name (matching <see cref="AddComputeMethod"/>'s per-transform convention exactly,
    /// just hoisted out to its own file/class so more than one transform can call it). Needs its
    /// own minimal `using` set rather than reusing <see cref="BuildFile"/>'s -- a holder never
    /// declares a Script-Component seam/record and is never itself an <c>IRowTransform</c>, so it
    /// has no need for those usings, but DOES need <c>Etl.Core.Ssis</c> whenever a WidthGuard call
    /// landed in one of its own methods (the same check <see cref="BuildFile"/> already makes), and
    /// the entity namespace too in that same case -- a truncation call embeds
    /// <c>nameof({Entity}.{Column})</c> in its own diagnostic (see ExpressionTranslator's own
    /// WidthGuard.Wstr construction), the one place a holder method still names the destination
    /// entity type despite never constructing one.</summary>
    private static List<string> BuildComponentHolderFile(TransformRequest request, string className, List<string> methodLines)
    {
        var usesWidthGuard = methodLines.Any(l => l.Contains("WidthGuard.Wstr("));
        var usesFunctions = methodLines.Any(l => l.Contains("SsisFn."));
        var lines = new List<string> { "using Etl.Core.Abstractions;" };
        if (usesWidthGuard) lines.Add("using Etl.Core.Ssis;");
        lines.Add($"using {request.RowTypeNamespace};");
        if (usesWidthGuard) lines.Add($"using {request.EntityNamespace};");
        if (usesFunctions) lines.Add($"using {request.SsisFnNamespace};");
        lines.Add("");
        lines.Add($"namespace {request.MappingNamespace};");
        lines.Add("");
        lines.Add($"internal static class {className}");
        lines.Add("{");
        lines.AddRange(methodLines);
        lines.Add("}");
        return lines;
    }

    /// <summary>Appends one Derived-Column-computed value as its own named, callable, public
    /// static function -- called from Map() instead of having its expression inlined into the
    /// object initializer -- so a developer can call e.g. <c>EmployeeTransform.ComputeEmployeeKey(row, ctx)</c>
    /// directly in a focused unit test, without building a whole entity via Map() first, and can
    /// read the originating SSIS expression right above it.
    ///
    /// <para>Deliberately scoped to Derived Column outputs only -- NOT every non-passthrough
    /// branch in <see cref="Emit"/>. A Data Conversion/Lookup-join/numeric-coercion assignment is
    /// already exactly one call to an already-named, already-independently-unit-tested helper
    /// (<c>SsisFn.*</c>, <c>LookupJoinExpressionBuilder</c>, <c>NumericCoercionExpressionBuilder</c>,
    /// <c>FlatFileStringConversionExpressionBuilder</c>) -- wrapping that single call in a second,
    /// per-column function would add a layer of indirection with nothing new to test, working
    /// against "as simple as possible". A Derived Column's own expression, by contrast, can be an
    /// arbitrarily complex nested tree (string concatenation, casts, ternaries, several SsisFn
    /// calls chained together) unique to this one package -- exactly the shape worth naming and
    /// isolating.</para>
    /// </summary>
    private static void AddComputeMethod(List<string> computeMethods, string methodName, string returnType,
        string rowTypeName, string expression, string? ssisExpressionComment)
    {
        if (computeMethods.Count > 0) computeMethods.Add("");
        if (ssisExpressionComment is not null)
            computeMethods.Add($"    // {ssisExpressionComment}");
        computeMethods.Add(CodeWriter.ExpressionMember($"    public static {returnType} {methodName}({rowTypeName} row, in RowContext ctx)", expression));
    }

    private static List<string> BuildFile(TransformRequest request, List<string> assignments, HashSet<string> functionsUsed,
        List<string> seams, List<string> computeMethods, List<string> scriptComponentLocals, List<string> scriptComponentRecords)
    {
        // WidthGuard.Wstr(...) calls can live in either assignments (a plain, uncomputed
        // truncation -- not evidenced anywhere today, but not ruled out either) or computeMethods
        // (the normal case now that a Derived Column's expression moved into its own function) --
        // scan both, or a Derived-Column-computed truncation silently loses its using line.
        var usesWidthGuard = assignments.Any(a => a.Contains("WidthGuard.Wstr(")) || computeMethods.Any(a => a.Contains("WidthGuard.Wstr("));

        var lines = new List<string>
        {
            "using Etl.Core.Abstractions;",
        };
        if (request.LookupJoin is not null) lines.Add("using Etl.Core.Data;");
        if (usesWidthGuard) lines.Add("using Etl.Core.Ssis;");
        lines.Add($"using {request.RowTypeNamespace};");
        lines.Add($"using {request.EntityNamespace};");
        if (functionsUsed.Count > 0) lines.Add($"using {request.SsisFnNamespace};");
        lines.Add("");
        lines.Add($"namespace {request.MappingNamespace};");
        lines.Add("");
        // One small record per Script-Component seam, declared ahead of the transform class --
        // its own combined method returns this. Empty unless EmitSeams and at least one Script
        // Component genuinely produces a column reaching this destination.
        if (scriptComponentRecords.Count > 0)
        {
            lines.AddRange(scriptComponentRecords);
            lines.Add("");
        }
        // A Lookup flow's transform takes its preloaded reference cache as a primary-constructor
        // parameter -- Program.cs awaits the load at top level and constructs this directly (see
        // ProgramEmitter's LookupPreload), so there is nothing for DI to resolve here.
        // `partial` only when there is actually a seam to implement -- so a flow with no Script
        // Component keeps byte-identical output to before --seams existed.
        var partial = seams.Count > 0 ? "partial " : "";
        if (seams.Count > 0)
        {
            var seamCount = seams.Count(s => s.Contains("private partial "));
            var seamOwner = seams.Any(s => s.Contains("COMPONENT-PORT")) ? "an unrecognized component (unverified port)" : "a Script Component";
            lines.Add($"/// <summary>Has {seamCount} unimplemented Tier-2 seam(s): each is {seamOwner}, computing");
            lines.Add("/// one or more columns together, whose logic this tool does not translate. Implement each");
            lines.Add("/// one in a SECOND PART of this partial class -- a class part, not just a method body, so");
            lines.Add("/// the port can declare its own fields (a compiled Regex, a lookup table). Until then this");
            lines.Add("/// project deliberately does NOT compile: CS8795, one error per unfilled seam. Put the");
            lines.Add($"/// part in fills/&lt;Package&gt;/{request.TransformClassName}.Fills.cs and run `ssisx apply-fills`.</summary>");
        }
        var declaration = request.LookupJoin is { } join
            ? $"public sealed {partial}class {request.TransformClassName}({join.UnitClassName} {join.CacheParameterName}) : IRowTransform<{request.RowTypeName}, {request.EntityName}>"
            : $"public sealed {partial}class {request.TransformClassName} : IRowTransform<{request.RowTypeName}, {request.EntityName}>";
        lines.Add(declaration);
        lines.Add("{");
        // A Lookup whose copied columns this flow never writes leaves the primary-constructor parameter
        // unread (CS9113, an error under TreatWarningsAsErrors). Keep the constructor shape the caller uses.
        if (request.LookupJoin is { } unusedCheck
            && !assignments.Concat(computeMethods).Any(a => a.Contains(unusedCheck.CacheParameterName, StringComparison.Ordinal)))
        {
            lines.Add($"    // No column this flow writes comes from the Lookup, so nothing reads it here.");
            lines.Add($"    internal {unusedCheck.UnitClassName} UnusedLookup => {unusedCheck.CacheParameterName};");
            lines.Add("");
        }
        // Block-bodied only when at least one Script-Component seam feeds this Map() -- one local
        // variable per component, computed exactly once per row, then referenced by every one of
        // that component's own properties in the object initializer below (indented one level
        // deeper than the plain expression form, hence the "    " + a). Every transform with no
        // Script Component seam keeps the original single-expression form, byte-identical to
        // before this round.
        if (scriptComponentLocals.Count > 0)
        {
            lines.Add($"    public {request.EntityName} Map({request.RowTypeName} row, in RowContext ctx)");
            lines.Add("    {");
            lines.AddRange(scriptComponentLocals);
            lines.Add("        return new()");
            lines.Add("        {");
            lines.AddRange(assignments.Select(a => "    " + a));
            lines.Add("        };");
            lines.Add("    }");
        }
        else
        {
            lines.Add($"    public {request.EntityName} Map({request.RowTypeName} row, in RowContext ctx) => new()");
            lines.Add("    {");
            lines.AddRange(assignments);
            lines.Add("    };");
        }
        if (computeMethods.Count > 0)
        {
            lines.Add("");
            lines.AddRange(computeMethods);
        }
        if (seams.Count > 0)
        {
            lines.Add("");
            lines.AddRange(seams);
        }
        lines.Add("}");
        return lines;
    }

    /// <summary>The three things <see cref="TranslateDerivedColumn"/> actually needs from a
    /// Derived Column column, so that an OUTPUT column (a newly computed column) and a readWrite
    /// INPUT column (a "Replace &lt;column&gt;" in-place rewrite) can share one translation path
    /// instead of the in-place case having none at all.</summary>
    /// <param name="OwnerComponentName">The real SSIS Derived Column component's own display
    /// name (e.g. "DER_Enrich") -- added for the 1-to-1 component-to-function mapping round, used
    /// to name/dedupe a <see cref="ComponentHolderRegistry"/> holder class.</param>
    /// <param name="OwnerComponentRefId">The same component's own RefId -- <see cref="ComponentHolderRegistry"/>
    /// is keyed by this, never by name, since two Derived Columns in one package can share SSIS's
    /// own schema-default display name.</param>
    /// <remarks>Internal, not private -- <c>PackageGenerator.GenerateScdFlow</c> constructs one
    /// directly for the "Data Conversion's own raw source is itself a Derived Column's computed
    /// output" case (see <see cref="TranslateDerivedColumn"/>'s own doc comment), the same sharing
    /// precedent as <see cref="TranslateDataConversion(DataConversionColumnSpec,string,LineageSpec)"/>
    /// itself.</remarks>
    internal readonly record struct DerivedExpression(string Name, string RefId, string? Expression, string? FriendlyExpression,
        string OwnerComponentName, string OwnerComponentRefId);

    /// <summary>One destination column a Script Component produces, deferred until every column
    /// in the same group is known -- see <see cref="ScriptComponentGroup"/>.</summary>
    private readonly record struct ScriptComponentGroupColumn(string ExternalColumnName, string SeamType);

    /// <summary>Every column ONE Script Component produces, reaching THIS destination -- grouped
    /// by <see cref="PipelineComponentSpec.RefId"/> so the component gets ONE combined seam method
    /// (returning one small record with all its columns) instead of an independent
    /// <c>Fill_{Column}</c> seam per column. Before this grouping existed, a 4-column Script
    /// Component (RBC_Demo_ETL's own real SCR_CleanseCustomerRow) generated 4 separate seams, 4
    /// separate blocking gaps, and 4 separate work packets each telling the reader "port only
    /// this one column, do not fold them together" -- even though all 4 come from one script and
    /// are naturally ported together. See CLAUDE.md's own account of this round.</summary>
    private sealed class ScriptComponentGroup(PipelineComponentSpec producer)
    {
        public PipelineComponentSpec Producer { get; } = producer;
        public List<ScriptComponentGroupColumn> Columns { get; } = [];
    }

    /// <remarks>Internal, not private -- <c>PackageGenerator.GenerateScdFlow</c> reuses this
    /// directly to resolve an SCD attribute whose feeding Data Conversion's own raw source is
    /// ITSELF a Derived Column's computed output (not a real row property), the real evidenced
    /// shape in Sales-DataWarehouse-with-Incremental-Load-SSIS-ETL-Pipeline's own dimcustomer.dtsx
    /// (a static-literal "ssc" Derived Column feeding "Copy of ssc"'s Data Conversion) -- the
    /// mirror image of the case this method already handles (a Derived Column referencing a Data
    /// Conversion output), reusing the SAME expression-translation machinery rather than
    /// re-deriving it, same sharing precedent as <see cref="TranslateDataConversion(DataConversionColumnSpec,string,LineageSpec)"/>.</remarks>
    internal static TranslatedExpression TranslateDerivedColumn(
        DerivedExpression derivedColumn, string entityName, string destinationColumnName,
        LineageSpec lineage, Dictionary<string, PipelineOutputColumnSpec> columnTypes,
        IReadOnlySet<string>? nullableColumnNames, Dictionary<string, DataConversionColumnSpec> convertedByName,
        Dictionary<string, CopyMapColumnSpec>? copiedByName = null,
        IReadOnlyDictionary<string, ColumnReference>? variableReferences = null)
    {
        var expressionText = derivedColumn.FriendlyExpression ?? derivedColumn.Expression;
        if (expressionText is null)
            return new NotTranslatable($"'{derivedColumn.Name}' has no Expression/FriendlyExpression to translate");

        ExprNode ast;
        try
        {
            ast = SsisExpression.Parse(expressionText);
        }
        catch (SsisExpressionError ex)
        {
            return new NotTranslatable($"could not parse expression '{expressionText}': {ex.Message}");
        }

        var references = new Dictionary<string, ColumnReference>();
        foreach (var edge in lineage.Edges.Where(e => e.Kind == "ExpressionDerived" && e.ToColumnRefId == derivedColumn.RefId))
        {
            if (references.ContainsKey(edge.FromColumnName)) continue;

            // A reference to a Data Conversion's own output column (e.g. DER_Enrich.TenureDays
            // referencing DCONV_Types.SignupDate_dt) has no row-type property of its own to read
            // -- unlike every other producer here, it's computed inline from its RAW source
            // column via the same SsisFn.ToNullable* helper TranslateDataConversion uses for the
            // direct-to-destination case. Always nullable (IgnoreFailure's own guarantee, see
            // DataConvertPayload's doc comment), independent of nullableColumnNames evidence.
            if (convertedByName.TryGetValue(edge.FromColumnName, out var conversion))
            {
                var convertedExpr = TranslateDataConversion(conversion, edge.FromColumnName, lineage);
                if (convertedExpr is NotTranslatable convertedGap) return convertedGap;

                var convertedType = MapPipelineTypeToSsisType(conversion.TargetDataType)
                    ?? throw new InvalidOperationException($"Data Conversion column '{edge.FromColumnName}' translated successfully but its target type '{conversion.TargetDataType}' has no SsisType mapping -- TranslateDataConversion and MapPipelineTypeToSsisType have drifted out of sync.");
                references[edge.FromColumnName] = new ColumnReference(((TranslatedOk)convertedExpr).CSharpExpression, convertedType, IsNullable: true);
                continue;
            }

            // A reference to a Copy Column output column (e.g. a later Derived Column reading
            // the copy rather than the original) resolves to the same plain `row.{source}`
            // passthrough TranslateCopyMap emits for the direct-to-destination case -- there is
            // no SsisFn.* wrapper to carry nullability the way Data Conversion's does, so this
            // just reuses whichever type/nullability the TRUE source column already has.
            if (copiedByName is not null && copiedByName.TryGetValue(edge.FromColumnName, out var copyMapColumn))
            {
                var copiedExpr = TranslateCopyMap(copyMapColumn, edge.FromColumnName, lineage);
                if (copiedExpr is NotTranslatable copiedGap) return copiedGap;

                var copySourceEdge = lineage.Edges.FirstOrDefault(e => e.Kind == "CopyMap" && e.ToColumnName == edge.FromColumnName);
                var copiedType = copySourceEdge is not null && columnTypes.TryGetValue(copySourceEdge.FromColumnRefId, out var copySourceCol)
                    ? MapPipelineTypeToSsisType(copySourceCol.DataType)
                    : null;
                if (copiedType is null)
                    return new NotTranslatable($"referenced column '{edge.FromColumnName}' (a Copy Column output) has unmapped pipeline data type");

                var copiedIsNullable = nullableColumnNames?.Contains(copySourceEdge!.FromColumnName) ?? false;
                references[edge.FromColumnName] = new ColumnReference(((TranslatedOk)copiedExpr).CSharpExpression, copiedType.Value, copiedIsNullable);
                continue;
            }

            if (!columnTypes.TryGetValue(edge.FromColumnRefId, out var producerColumn))
                return new NotTranslatable($"referenced column '{edge.FromColumnName}' has no resolvable producer in this pipeline");

            var mapped = MapPipelineTypeToSsisType(producerColumn.DataType);
            if (mapped is null)
                return new NotTranslatable($"referenced column '{edge.FromColumnName}' has unmapped pipeline data type '{producerColumn.DataType}'");

            var isNullable = nullableColumnNames?.Contains(edge.FromColumnName) ?? false;
            references[edge.FromColumnName] = new ColumnReference($"row.{PackageGenerator.SanitizeIdentifier(edge.FromColumnName)}", mapped.Value, isNullable);
        }

        if (variableReferences is not null)
            foreach (var kv in variableReferences) references.TryAdd(kv.Key, kv.Value);

        return ExpressionTranslator.TranslateColumn(ast, entityName, destinationColumnName, references);
    }

    /// <summary>How a Derived Column reads a package variable: <c>@[User::X]</c> through
    /// <c>ctx.Variables</c> (seeded with the design-time default, read with GetRequired so a missing
    /// or mistyped value fails loudly), and <c>@[System::StartTime]</c> as the load's local start.</summary>
    internal static Dictionary<string, ColumnReference> BuildVariableReferences(
        IReadOnlyDictionary<string, PackagePlanner.PackageVariableType>? variables)
    {
        var map = new Dictionary<string, ColumnReference>(StringComparer.Ordinal)
        {
            ["System::StartTime"] = new ColumnReference("ctx.LoadedAtLocal", SsisType.DbTimeStamp),
        };
        if (variables is not null)
            foreach (var kv in variables)
                map[kv.Key] = new ColumnReference($"ctx.Variables!.GetRequired<{kv.Value.ClrTypeName}>(\"{kv.Key}\")", kv.Value.Type);
        return map;
    }

    /// <summary>
    /// Resolves a Data Conversion column's own RAW source column (via the "DataConversion"
    /// lineage edge <c>LineageBuilder</c> emits -- see that method's own doc comment) and wraps
    /// it in the <c>SsisFn.To*</c> helper matching this generator's empirically-observed
    /// IgnoreFailure semantics (see <see cref="DataConvertPayload"/>'s own doc comment: a
    /// failing/NULL/empty conversion yields NULL, never drops the row). Only the two evidenced
    /// target types are supported -- anything else is a named gap, not a guess, same "gaps not
    /// guesses" rule as everywhere else in this tool. Internal (not private) so RouterEmitter
    /// can reuse it for a Conditional Split condition referencing a Data Conversion column --
    /// same sharing precedent as CollectSsisFunctions/MapPipelineTypeToSsisType below.
    /// </summary>
    internal static TranslatedExpression TranslateDataConversion(
        DataConversionColumnSpec conversion, string outputColumnName, LineageSpec lineage)
    {
        var edge = lineage.Edges.FirstOrDefault(e => e.Kind == "DataConversion" && e.ToColumnName == outputColumnName);
        if (edge is null)
            return new NotTranslatable($"Data Conversion column '{outputColumnName}' has no resolvable source column");

        return WrapDataConversion(conversion, $"row.{PackageGenerator.SanitizeIdentifier(edge.FromColumnName)}");
    }

    /// <summary>Same wrapping as <see cref="TranslateDataConversion(DataConversionColumnSpec,string,LineageSpec)"/>,
    /// but for a caller that has ALREADY resolved the raw source column expression itself rather
    /// than through a global <see cref="LineageSpec"/> edge search -- needed by Merge Join's own
    /// emitter (<c>MergeJoinProjectionEmitter</c>), where two Data Conversion components in the
    /// SAME pipeline can produce a column with the identical NAME on each side (e.g. both
    /// DCONV_CustId_L/DCONV_CustId_R produce "CustomerID_i4"), which would make the edge-based
    /// lookup above genuinely ambiguous (it matches by bare column name only, with no
    /// per-component scoping) -- Merge Join's planner already resolves each side's own
    /// <see cref="DataConversionColumnSpec"/> unambiguously via <c>MergeJoinSideSource</c>, so
    /// there is no need to re-derive it through the shared, name-only lineage edge search.</summary>
    internal static TranslatedExpression TranslateDataConversionFromRawExpression(DataConversionColumnSpec conversion, string rawColumnExpression) =>
        WrapDataConversion(conversion, rawColumnExpression);

    /// <summary>
    /// Resolves a Copy Column output column's own RAW source column (via the "CopyMap" lineage
    /// edge <c>LineageBuilder</c> emits) and returns it as a PLAIN passthrough reference -- no
    /// <c>SsisFn.*</c> wrapper at all, unlike <see cref="TranslateDataConversion(DataConversionColumnSpec,string,LineageSpec)"/>,
    /// since a Copy Column component performs no conversion/cast whatsoever (the new column is
    /// identically typed to its source, confirmed via a real object-model round trip -- see
    /// <see cref="Ssis.Extract.Model.Pipeline.CopyMapPayload"/>'s own doc comment). Internal (not
    /// private) so <c>RouterEmitter</c> can reuse it for a Conditional Split condition
    /// referencing a Copy Column column -- same sharing precedent as
    /// <see cref="TranslateDataConversion(DataConversionColumnSpec,string,LineageSpec)"/> itself.
    /// </summary>
    internal static TranslatedExpression TranslateCopyMap(
        CopyMapColumnSpec copyMap, string outputColumnName, LineageSpec lineage)
    {
        var edge = lineage.Edges.FirstOrDefault(e => e.Kind == "CopyMap" && e.ToColumnName == outputColumnName);
        if (edge is null)
            return new NotTranslatable($"Copy Column column '{outputColumnName}' has no resolvable source column");

        return new TranslatedOk($"row.{PackageGenerator.SanitizeIdentifier(edge.FromColumnName)}");
    }

    /// <summary>One converted column of a Data Conversion component as a static holder method (U3,
    /// Wave U). <see cref="OutputColumnName"/> is the raw SSIS name the transform matches on;
    /// <see cref="MethodName"/> is its sanitized C# identifier.</summary>
    internal sealed record DataConvertMethod(string OutputColumnName, string MethodName, string ReturnType,
        string RawSourceName, DataConversionColumnSpec Conversion, string Expression);

    /// <summary>What a caller needs to use a Data Conversion's holder class (U3): its reserved class
    /// name, the methods it can call, and the holder file -- non-null only on the first call that
    /// emits it (<see cref="ComponentHolderRegistry.ShouldEmit"/>).</summary>
    internal sealed record DataConvertHolderPlan(string ClassName, IReadOnlyList<DataConvertMethod> Methods, GeneratedFile? NewFile);

    /// <summary>The CLR return type of each target type's SsisFn.ToNullable*/ToWstr helper (U3). Null
    /// for a target type WrapDataConversion does not translate.</summary>
    internal static string? DataConvertReturnClrType(string? targetDataType) =>
        targetDataType?.ToLowerInvariant() switch
        {
            "i4" => "int?",
            "i2" => "short?",
            "i8" => "long?",
            "r8" => "double?",
            "bool" => "bool?",
            "dbdate" => "DateOnly?",
            "dbtimestamp" => "DateTime?",
            "wstr" or "str" => "string?",
            _ => null,
        };

    /// <summary>Every converted column of one Data Conversion component that can be a holder method
    /// (U3). Depends only on the component and the whole pipeline -- never on a destination -- so the
    /// holder file is complete whichever flow emits it first. A column whose source is a Derived
    /// Column output is folded (no method); so is any column WrapDataConversion cannot translate.</summary>
    internal static List<DataConvertMethod> ComputeDataConvertMethods(PipelineSpec pipeline, PipelineComponentSpec dataConversion, LineageSpec lineage)
    {
        var computedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var component in pipeline.Components)
            foreach (var output in component.Outputs)
                foreach (var col in output.Columns.Where(c => c.Expression is not null))
                    computedNames.Add(col.Name);

        // A column produced by a component this tool does not translate (a Script Component, say) is not a
        // property of the flow's row type, so a holder method reading `row.X` for it would not compile.
        var untranslatedProducerNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var component in pipeline.Components.Where(c => !IsRecognizedPassthroughComponent(c)
                     && c.ComponentClassId is not ("Microsoft.DerivedColumn" or "Microsoft.DataConvert" or "Microsoft.CopyMap")))
            foreach (var output in component.Outputs.Where(o => o.IsErrorOut != true))
                foreach (var col in output.Columns) untranslatedProducerNames.Add(col.Name);

        var methods = new List<DataConvertMethod>();
        foreach (var col in dataConversion.DataConvert?.Columns ?? [])
        {
            var edge = lineage.Edges.FirstOrDefault(e => e.Kind == "DataConversion" && e.ToColumnName == col.OutputColumnName);
            if (edge is null || computedNames.Contains(edge.FromColumnName) || untranslatedProducerNames.Contains(edge.FromColumnName)) continue;
            if (DataConvertReturnClrType(col.TargetDataType) is not { } returnType) continue;
            if (WrapDataConversion(col, $"row.{PackageGenerator.SanitizeIdentifier(edge.FromColumnName)}") is not TranslatedOk wrapped) continue;
            methods.Add(new DataConvertMethod(col.OutputColumnName, PackageGenerator.SanitizeIdentifier(col.OutputColumnName),
                returnType, edge.FromColumnName, col, wrapped.CSharpExpression));
        }
        return methods;
    }

    /// <summary>Plans one Data Conversion component's holder class (U3): reserves its name, records
    /// its methods and README unit, and builds the holder file the first time it is needed. Null when
    /// no column can be a method (every column folded or untranslatable).</summary>
    internal static DataConvertHolderPlan? PlanDataConvertHolder(ComponentHolderRegistry holders, PipelineSpec pipeline,
        PipelineComponentSpec dataConversion, LineageSpec lineage, string mappingNamespace,
        string rowTypeNamespace, string rowTypeName, string ssisFnNamespace)
    {
        var methods = ComputeDataConvertMethods(pipeline, dataConversion, lineage);
        if (methods.Count == 0)
        {
            if ((dataConversion.DataConvert?.Columns.Count ?? 0) > 0)
                holders.RecordFoldedUnit(dataConversion.RefId, dataConversion.Name);
            return null;
        }

        var className = holders.ReserveName(dataConversion.RefId, holders.Naming is null ? PackageGenerator.SanitizeIdentifier(dataConversion.Name) : NamingService.Conversion(dataConversion.Name));
        holders.RecordDirectUnit(dataConversion.RefId, dataConversion.Name, className);
        foreach (var method in methods) holders.RecordMethod(dataConversion.RefId, method.MethodName);
        GeneratedFile? newFile = null;
        if (holders.ShouldEmit(dataConversion.RefId))
        {
            var lines = BuildDataConvertHolderFile(mappingNamespace, className, rowTypeNamespace, rowTypeName, ssisFnNamespace, methods);
            newFile = new GeneratedFile($"Mapping/{className}.cs", Rendering.JoinLines(lines));
        }
        return new DataConvertHolderPlan(className, methods, newFile);
    }

    private static List<string> BuildDataConvertHolderFile(string mappingNamespace, string className, string rowTypeNamespace,
        string rowTypeName, string ssisFnNamespace, IReadOnlyList<DataConvertMethod> methods)
    {
        var lines = new List<string>
        {
            $"using {rowTypeNamespace};",
            $"using {ssisFnNamespace};",
            "",
            $"namespace {mappingNamespace};",
            "",
            "// One static method per converted column of the Data Conversion component this class is named",
            "// after. Each is exactly the SsisFn.ToNullable*/ToWstr call the inline expression used to be.",
            $"internal static class {className}",
            "{",
        };
        foreach (var method in methods)
        {
            lines.Add($"    // {method.OutputColumnName}: Data Conversion to {method.Conversion.TargetDataType} from {method.RawSourceName}");
            lines.Add(CodeWriter.ExpressionMember($"    public static {method.ReturnType} {method.MethodName}({rowTypeName} row)", method.Expression));
        }
        lines.Add("}");
        return lines;
    }

    private static TranslatedExpression WrapDataConversion(DataConversionColumnSpec conversion, string sourceRef) =>
        conversion.TargetDataType?.ToLowerInvariant() switch
        {
            "i4" => new TranslatedOk($"SsisFn.ToNullableI4({sourceRef})"),
            "dbdate" => new TranslatedOk($"SsisFn.ToNullableDate({sourceRef})"),
            "r8" => new TranslatedOk($"SsisFn.ToNullableR8({sourceRef})"),
            "bool" => new TranslatedOk($"SsisFn.ToNullableBool({sourceRef})"),
            // i2/i8/dbtimestamp built speculatively 2026-08-30 (synthetic-data-conversion-types2-
            // tables.sql) -- no real package needs any of the three yet; measured via a real
            // dtexec run to follow the same "NULL on any failure" convention as i4/dbdate/r8/bool.
            "i2" => new TranslatedOk($"SsisFn.ToNullableI2({sourceRef})"),
            "i8" => new TranslatedOk($"SsisFn.ToNullableI8({sourceRef})"),
            "dbtimestamp" => new TranslatedOk($"SsisFn.ToNullableDateTime({sourceRef})"),
            // DT_WSTR is a genuinely different shape from every other target above -- measured
            // against a real dtexec run (synthetic-data-conversion-types-tables.sql), an overlong
            // source string TRUNCATES to fit under IgnoreFailure rather than nulling out, so the
            // helper needs the declared target width, not just the raw value. No declared Length
            // is a named gap, never a guessed default width.
            //
            // DT_STR ("str", non-Unicode/ANSI) added 2026-09-18 closing an SCD gap
            // (Sales-DataWarehouse-with-Incremental-Load-SSIS-ETL-Pipeline's own dimcustomer.dtsx
            // -- a "Copy of ssc" attribute column converting a wstr input to str) -- NOT
            // independently re-measured via a fresh dtexec probe: this project's own
            // SsisPipelineTypeMap/MapPipelineTypeToSsisType already treat "str" and "wstr"
            // identically everywhere else (both resolve to a plain C# string; a Unicode-vs-ANSI
            // codepage distinction has no observable effect once the value is a .NET string), so
            // reusing DT_WSTR's already-measured truncate-not-null rule here is applying an
            // existing, proven unification, not guessing at a new one.
            "wstr" or "str" => conversion.Length is int maxLength
                ? new TranslatedOk($"SsisFn.ToWstr({sourceRef}, {maxLength})")
                : new NotTranslatable($"Data Conversion to DT_WSTR/DT_STR has no declared target width to truncate to"),
            _ => new NotTranslatable($"Data Conversion to target type '{conversion.TargetDataType}' is not supported yet"),
        };

    /// <summary>Component types whose own output columns are safe to assume an unresolved
    /// destination column can reference via a plain `row.ColumnName` passthrough -- real
    /// sources, recognized structural pass-throughs (a component that reorders/routes/merges
    /// rows without ever synthesizing a genuinely NEW value), and the two destination shapes.
    /// Derived Column and Data Conversion are deliberately NOT here -- those are resolved
    /// explicitly above (computedByName/convertedByName), not via this passthrough gate.
    /// Anything NOT in this set (a Script Component being the concrete real-evidenced case --
    /// see Emit's own call site -- but this also covers Aggregate/Lookup/any future unmodeled
    /// type) is treated as unsafe to guess at.</summary>
    private static readonly HashSet<string> RecognizedPassthroughComponentClassIds =
    [
        "Microsoft.FlatFileSource",
        "Microsoft.ExcelSource",
        "Microsoft.Sort",
        "Microsoft.Merge",
        "Microsoft.UnionAll",
        "Microsoft.RowCount",
        "Microsoft.ConditionalSplit",
        "Microsoft.Multicast",
        "Microsoft.MergeJoin",
        "Microsoft.OLEDBCommand",
        "Microsoft.OLEDBDestination",
        "Microsoft.FlatFileDestination",
    ];

    /// <summary>Internal (not private) so PackagePlanner's own top-level "every pipeline
    /// component must be something this tool understands" check (Phase 2.3 of the
    /// independent-review fix plan) can reuse the identical recognition list -- one set, not
    /// two that could drift apart.</summary>
    internal static bool IsRecognizedPassthroughComponent(PipelineComponentSpec component) =>
        IsRecognizedBeforePorts(component)
        || SourceInfo.IsScriptSource(component);

    /// <summary>Recognition by class id/payload only, EXCLUDING script and portable-unknown
    /// sources. Split out so <see cref="SourceInfo.IsPortableUnknownSource"/> can ask "is this
    /// already understood?" without recursing through <see cref="SourceInfo.IsScriptSource"/>,
    /// which itself calls it.</summary>
    internal static bool IsRecognizedBeforePorts(PipelineComponentSpec component) =>
        RecognizedPassthroughComponentClassIds.Contains(component.ComponentClassId)
        || SourceInfo.IsSqlSource(component)
        || component.AdoNetDestination is not null
        // XML Source (Phase 5 of the unsupported-component-types plan) shares Script Component's
        // own generic "Microsoft.ManagedComponentHost" ComponentClassId, so it can never be
        // recognized by class id alone -- checked by payload presence instead, the same
        // discrimination XmlSourcePayload's own doc comment establishes everywhere else.
        || component.XmlSource is not null;

    /// <summary>Internal (not private) so PackageGenerator's ResolveNullableColumnNames can
    /// detect the same string(wstr)-source/int(i4)-destination passthrough mismatch BEFORE
    /// EntityEmitter runs -- see this method's own call site in Emit for why the entity property
    /// must be nullable-inferred structurally rather than by ISNULL evidence.</summary>
    internal static HashSet<string> DetectParsedWstrToI4Columns(PipelineComponentSpec destinationComponent)
    {
        var result = new HashSet<string>();
        var resolved = PipelineResolver.ResolveDestinationInput(destinationComponent);
        var inputColumnsByRefId = destinationComponent.Inputs.FirstOrDefault()?.Columns
            .ToDictionary(c => c.RefId) ?? [];
        foreach (var column in resolved.Columns)
        {
            if (column.Type is null) continue;
            if (!inputColumnsByRefId.TryGetValue(column.PipelineColumnRefId, out var inputColumn)) continue;
            var sourceType = SsisPipelineTypeMap.Resolve(inputColumn.CachedDataType);
            if (sourceType?.ClrTypeName == "string" && column.Type.ClrTypeName == "int")
                result.Add(column.PipelineColumnName);
        }
        return result;
    }

    /// <summary>Internal (not private) so RouterEmitter can reuse the exact same SsisFn.*
    /// detection for Conditional Split condition translation instead of duplicating it -- same
    /// sharing precedent as MapPipelineTypeToSsisType below.</summary>
    internal static void CollectSsisFunctions(string csharpExpression, HashSet<string> functionsUsed)
    {
        if (csharpExpression.Contains("SsisFn.Upper(")) functionsUsed.Add("Upper");
        if (csharpExpression.Contains("SsisFn.Trim(")) functionsUsed.Add("Trim");
        if (csharpExpression.Contains("SsisFn.Substring(")) functionsUsed.Add("Substring");
        if (csharpExpression.Contains("SsisFn.FindString(")) functionsUsed.Add("FindString");
        if (csharpExpression.Contains("SsisFn.Len(")) functionsUsed.Add("Len");
        if (csharpExpression.Contains("SsisFn.Left(")) functionsUsed.Add("Left");
        if (csharpExpression.Contains("SsisFn.Right(")) functionsUsed.Add("Right");
        if (csharpExpression.Contains("SsisFn.Replace(")) functionsUsed.Add("Replace");
        if (csharpExpression.Contains("SsisFn.DateDiffDays(")) functionsUsed.Add("DateDiffDays");
        if (csharpExpression.Contains("SsisFn.Str(")) functionsUsed.Add("Str");
        if (csharpExpression.Contains("SsisFn.ToNullableI4(")) functionsUsed.Add("ToNullableI4");
        if (csharpExpression.Contains("SsisFn.ToNullableDate(")) functionsUsed.Add("ToNullableDate");
        if (csharpExpression.Contains("SsisFn.NarrowR8ToI4(")) functionsUsed.Add("NarrowR8ToI4");
        if (csharpExpression.Contains("SsisFn.NarrowI8ToI4(")) functionsUsed.Add("NarrowI8ToI4");
        if (csharpExpression.Contains("SsisFn.NarrowNumericToI4(")) functionsUsed.Add("NarrowNumericToI4");
        if (csharpExpression.Contains("SsisFn.NarrowR4ToI4(")) functionsUsed.Add("NarrowR4ToI4");
        if (csharpExpression.Contains("SsisFn.ParseWstrToI4(")) functionsUsed.Add("ParseWstrToI4");
        if (csharpExpression.Contains("SsisFn.WidenI4ToNumeric(")) functionsUsed.Add("WidenI4ToNumeric");
        if (csharpExpression.Contains("SsisFn.ToNullableR8(")) functionsUsed.Add("ToNullableR8");
        if (csharpExpression.Contains("SsisFn.ToNullableBool(")) functionsUsed.Add("ToNullableBool");
        if (csharpExpression.Contains("SsisFn.ToWstr(")) functionsUsed.Add("ToWstr");
        if (csharpExpression.Contains("SsisFn.ToNullableI2(")) functionsUsed.Add("ToNullableI2");
        if (csharpExpression.Contains("SsisFn.ToNullableI8(")) functionsUsed.Add("ToNullableI8");
        if (csharpExpression.Contains("SsisFn.ToNullableDateTime(")) functionsUsed.Add("ToNullableDateTime");
        if (csharpExpression.Contains("SsisFn.DatePartMillisecond(")) functionsUsed.Add("DatePartMillisecond");
        if (csharpExpression.Contains("SsisFn.DateAddMillisecond(")) functionsUsed.Add("DateAddMillisecond");
    }

    /// <summary>Same evidenced surface as SsisPipelineTypeMap, mapped into the expression
    /// evaluator's own (smaller, oracle-pinned) SsisType enum instead -- the two are
    /// deliberately separate type spaces, see SsisPipelineTypeMap's own doc comment for why.
    /// Internal (not private) so RouterEmitter can reuse the exact same buffer-type mapping for
    /// Conditional Split condition translation instead of duplicating this switch.</summary>
    internal static SsisType? MapPipelineTypeToSsisType(string? dataType) => dataType?.ToLowerInvariant() switch
    {
        "wstr" or "str" => SsisType.WStr,
        // Unsigned/small integers have no SsisType of their own; each maps to the narrowest signed
        // type that holds every value, matching SsisPipelineTypeMap's CLR choices (ui1 -> byte,
        // ui2 -> int, ui4/ui8 -> long), so expression typing agrees with the generated row type.
        "i1" or "ui1" or "i2" => SsisType.I2,
        "ui2" or "i4" => SsisType.I4,
        "i8" or "ui4" or "ui8" => SsisType.I8,
        "r4" => SsisType.R4,
        "r8" => SsisType.R8,
        "numeric" or "decimal" or "currency" => SsisType.Numeric,
        "bool" => SsisType.Bool,
        "dbtimestamp" or "dbtimestamp2" or "dbtimestampoffset" => SsisType.DbTimeStamp,
        "dbdate" => SsisType.DbDate,
        _ => null,
    };

    /// <summary>The single source of truth for which evidenced numeric-passthrough-coercion
    /// pairing (if any) closes a plain-passthrough type mismatch between a source buffer type and
    /// a non-Flat-File destination column type -- extracted 2026-10-16 so the main mismatch-
    /// detection loop above and the CopyMap branch's own re-check (a Copy Column's TRUE source
    /// type, resolved through its own lineage edge, can disagree with what the destination's
    /// immediate cached input type suggests -- see that branch's own doc comment) can never
    /// silently diverge about which pairings are supported. Returns null for an unevidenced
    /// pairing (e.g. DateTime -> string) -- a real client bug (CopyMap's own branch used to emit
    /// a bare passthrough for exactly this pairing with no gap at all, producing a CS0029 in the
    /// generated code) is what this null case now correctly surfaces as a named gap instead.
    /// Internal, not private, so TransformTestEmitter can ask the identical question when
    /// deciding a starter test's own representative literal for a Copy-Column-produced column.</summary>
    internal static NumericCoercionKind? ResolveNumericCoercion(string sourceClrTypeName, string destinationClrTypeName)
    {
        if (sourceClrTypeName == "double" && destinationClrTypeName == "int") return NumericCoercionKind.NarrowR8ToI4;
        if (sourceClrTypeName == "long" && destinationClrTypeName == "int") return NumericCoercionKind.NarrowI8ToI4;
        if (sourceClrTypeName == "decimal" && destinationClrTypeName == "int") return NumericCoercionKind.NarrowNumericToI4;
        if (sourceClrTypeName == "float" && destinationClrTypeName == "int") return NumericCoercionKind.NarrowR4ToI4;
        if (sourceClrTypeName == "int" && destinationClrTypeName == "decimal") return NumericCoercionKind.WidenI4ToNumeric;
        if (sourceClrTypeName == "int" && destinationClrTypeName == "string") return NumericCoercionKind.Str;
        return null;
    }

    /// <summary>Internal, not private -- TransformTestEmitter reuses this exact producer-column
    /// lookup (RefId -> its own output column, the same one lineage edges resolve against) so a
    /// starter test's referenced-column type resolution matches this emitter's own exactly,
    /// rather than re-deriving it.</summary>
    internal static Dictionary<string, PipelineOutputColumnSpec> BuildColumnTypeLookup(PipelineSpec pipeline)
    {
        var map = new Dictionary<string, PipelineOutputColumnSpec>();
        foreach (var component in pipeline.Components)
            foreach (var output in component.Outputs)
                foreach (var column in output.Columns)
                    map.TryAdd(column.RefId, column);
        return map;
    }
}
