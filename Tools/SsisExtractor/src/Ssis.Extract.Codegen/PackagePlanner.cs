using Ssis.Runtime.Expressions;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;
using Ssis.Extract.Model.Pipeline;
using Ssis.Extract.Model.Shared;

using Ssis.Extract.Model.Analysis;

namespace Ssis.Extract.Codegen;

/// <summary>One Data Flow Task, in execution order, with the components the other emitters
/// need already located. Exactly one of <see cref="FlatFileSource"/>/<see cref="OleDbSource"/>
/// is populated for a flow PackageGenerator can wire up (both null is possible too -- an
/// unsupported/absent source is a gate PackageGenerator reports, not this planner).
/// <see cref="ConditionalSplit"/> is populated instead of a single destination being the whole
/// story when this flow fans out to N destinations -- <see cref="DestinationComponent"/> still
/// points at the split's own DEFAULT branch's destination in that case (kept non-null so
/// existing single-destination code paths that only look at it stay harmless; PackageGenerator
/// checks <see cref="ConditionalSplit"/> first and branches before ever relying on that for
/// real in the split case).</summary>
public sealed record DataFlowPlan(
    string TaskName,
    PipelineSpec Pipeline,
    PipelineComponentSpec? FlatFileSource,
    PipelineComponentSpec? OleDbSource,
    PipelineComponentSpec? DerivedColumn,
    PipelineComponentSpec? Lookup,
    ConditionalSplitPlan? ConditionalSplit,
    PipelineComponentSpec DestinationComponent,
    PipelineComponentSpec? DataConversion = null,
    /// <summary>Added for Phase 1 of the unsupported-component-types plan -- a
    /// <c>Microsoft.CopyMap</c> ("Copy Column") in this flow's own pipeline, resolved the same
    /// way <see cref="DataConversion"/> is (single-destination shape only; a Conditional
    /// Split/Multicast branch's own Copy Column is out of scope for this round, same reasoning
    /// as every other single-destination-only field here).</summary>
    PipelineComponentSpec? CopyMap = null,
    MergeJoinPlan? MergeJoin = null,
    /// <summary>Added 2026-08-28 testing this tool against a real third-party portfolio
    /// (SSIS_From_Sandeep's Package_Advanced.dtsx, DFT_ExcelImport) -- a
    /// <c>Microsoft.ExcelSource</c>, kept as its own field rather than folded into
    /// <see cref="OleDbSource"/> since it needs a completely different runtime read path
    /// (ExcelDataReader, not a SQL connection) and so its own dispatch in
    /// <see cref="PackageGenerator.ResolveFlowSource"/>.</summary>
    PipelineComponentSpec? ExcelSource = null,
    /// <summary>Added 2026-08-28 testing this tool against a real third-party portfolio
    /// (SSIS_From_Sandeep's Package_Advanced.dtsx, DFT_FlagCustomers) -- a
    /// <c>Microsoft.OLEDBCommand</c> with no destination component at all; the command itself is
    /// the flow's sink, run once per source row. When this is populated,
    /// <see cref="DestinationComponent"/> is a placeholder pointing at the command component
    /// itself (never actually treated as a destination -- <see cref="PackageGenerator"/>
    /// branches on this field before ever consulting <see cref="DestinationComponent"/> for
    /// real, the same convention <see cref="Lookup"/>'s own doc comment already established).</summary>
    OleDbCommandPlan? OleDbCommand = null,
    /// <summary>Added 2026-08-28 testing this tool against a real third-party portfolio
    /// (SSIS_From_Sandeep's Package_Legacy.dtsx, DFT_FixedWidthImport) -- a
    /// <c>Microsoft.Multicast</c> fanning one row to every branch unconditionally. Populated
    /// instead of <see cref="ConditionalSplit"/> when this flow's fan-out has no routing
    /// decision at all; the two are mutually exclusive in one flow.
    /// <see cref="DestinationComponent"/> points at the LAST branch's destination, same
    /// non-authoritative-placeholder convention <see cref="ConditionalSplit"/> already
    /// established.</summary>
    MulticastPlan? Multicast = null,
    /// <summary>Added 2026-08-30, built speculatively (RBC_Demo_ETL's own real instance,
    /// <c>DFT_LookupAndAggregate\AGG_ByRegion</c>, sits downstream of a Lookup that already
    /// blocks the whole flow regardless -- confirmed twice by re-surveying the portfolio; built
    /// on the user's own explicit request, not to close a real gap). A <c>Microsoft.Aggregate</c>
    /// component sitting between the flow's source and its destination -- when populated, the
    /// destination's own row type is the AGGREGATE's own output shape, not the flow's raw
    /// source row shape, so <see cref="PackageGenerator"/> checks this field before
    /// <see cref="ConditionalSplit"/>/<see cref="MergeJoin"/>/etc., the same "must win first"
    /// convention <see cref="Lookup"/>'s own doc comment already established.</summary>
    AggregatePlan? Aggregate = null,
    /// <summary>Added 2026-09-02 (gap-audit Phase 3.2). Every <c>Microsoft.RowCount</c> in this
    /// flow's own pipeline, resolved to its target variable name -- scoped to the
    /// single-source/single-destination shape only (a Conditional Split/Multicast branch's own
    /// mid-chain RowCount, as opposed to the already-handled discarded-dead-end case, remains
    /// unevidenced and unsupported). A RowCount is a pure synchronous passthrough (see
    /// <c>RowCountPayload</c>'s own doc comment), so it needs no chain-walking or column
    /// resolution here at all -- <see cref="PackageGenerator"/> wraps the flow's row source in
    /// one <c>CountingRowSource&lt;TRow&gt;</c> per entry, reproducing the side effect a plain
    /// passthrough-column resolution would otherwise silently drop.</summary>
    IReadOnlyList<RowCountPlan>? RowCounts = null,
    /// <summary>Added 2026-09-02 (gap-audit Phase 3.5). A standalone <c>Microsoft.Sort</c> in the
    /// plain single-source/single-destination flow shape only (a Conditional Split/Multicast
    /// branch's own Sort, and a Sort feeding a Merge Join, are each already handled separately --
    /// <see cref="PackagePlanner.ResolveBranch"/>'s own pass-through widening and
    /// <see cref="PackagePlanner.PlanMergeJoin"/> respectively). Before this field existed, a
    /// standalone Sort was silently INVISIBLE to <see cref="PackagePlanner.PlanDataFlow"/> --
    /// confirmed real, not assumed, by generating a fixture with this exact shape before the fix
    /// and reading the emitted Program.cs: a plain unconditional read, no ordering applied at
    /// all, Sort's own reordering effect silently dropped. Populated only when the Sort's own
    /// single ascending key resolves AND its output provably reaches this flow's own resolved
    /// <see cref="DestinationComponent"/> -- either condition failing is a generation gap, never
    /// a silent no-op (repeating that would be the exact bug this field exists to close).</summary>
    SortKeyPlan? SortKey = null,
    /// <summary>Added 2026-09-02 (gap-audit Phase 3.6). A genuinely multi-independent-source
    /// <c>Microsoft.Merge</c>/<c>Microsoft.UnionAll</c> -- see <see cref="UnionPlan"/>'s own doc
    /// comment for exactly how this is told apart from the already-closed "diverge-then-
    /// reconverge from one shared source" UnionAll shape. When populated,
    /// <see cref="FlatFileSource"/>/<see cref="OleDbSource"/>/<see cref="DerivedColumn"/> are all
    /// null -- the flow's own row source is built entirely from <see cref="UnionSideSource"/>
    /// instead, mirroring <see cref="MergeJoin"/>'s own convention.</summary>
    UnionPlan? Union = null,
    /// <summary>Added closing a real silent-drop bug found reviewing RBC_Demo_ETL's own real
    /// Package.dtsx: <see cref="DestinationComponent"/>'s own input configured
    /// <c>ErrorRowDisposition=RedirectRow</c>, resolved to the second destination its error output
    /// leads to (<see cref="ResolveErrorRedirect"/>). Before this field existed, that second
    /// destination was invisible to <see cref="PackagePlanner"/> entirely -- not gapped, not
    /// generated, just absent -- because <see cref="DestinationComponent"/>'s own resolution
    /// (a bare <c>FirstOrDefault</c>) never counted how many destination components existed in the
    /// pipeline. Scoped to the plain single-source/single-destination shape only (Conditional
    /// Split/Multicast branch + error-redirect combined is unevidenced and stays a named gap if
    /// ever encountered, not guessed at).</summary>
    ErrorRedirectPlan? ErrorRedirect = null,
    /// <summary>Added for Phase 4 of the unsupported-component-types plan --
    /// <c>Microsoft.PctSampling</c> ("Percentage Sampling"), see <see cref="PctSamplingPlan"/>'s
    /// own doc comment. Mutually exclusive with <see cref="ConditionalSplit"/>/
    /// <see cref="Multicast"/> the same way those two are mutually exclusive with each other --
    /// no real evidenced package has more than one of the three in a single flow.
    /// <see cref="DestinationComponent"/> points at the Sampled branch's destination, same
    /// non-authoritative-placeholder convention <see cref="ConditionalSplit"/>/
    /// <see cref="Multicast"/> already established.</summary>
    PctSamplingPlan? PctSampling = null,
    /// <summary>Added for Phase 5 of the unsupported-component-types plan (ETL-SSIS-Real-Scenarios'
    /// own UseCase_73, "XML Source") -- a <c>Microsoft.XmlSourceAdapter</c>, kept as its own field
    /// rather than folded into <see cref="OleDbSource"/>/<see cref="ExcelSource"/> since it needs
    /// its own runtime read path (<c>Etl.Core.Xml.XmlRowSource</c>, no connection manager or SQL
    /// query involved at all) and so its own dispatch in
    /// <see cref="PackageGenerator.ResolveFlowSource"/>.</summary>
    PipelineComponentSpec? XmlSource = null,
    /// <summary>A Script Component acting as the flow's source (no input) -- see
    /// <see cref="SourceInfo.IsScriptSource"/>.</summary>
    PipelineComponentSpec? ScriptSource = null,
    /// <summary>Added for Phase 7 of the unsupported-component-types plan --
    /// <c>Microsoft.SCD</c> ("Slowly Changing Dimension"), see <see cref="ScdPlan"/>'s own doc
    /// comment. Mutually exclusive with <see cref="ConditionalSplit"/>/<see cref="Multicast"/>/
    /// <see cref="PctSampling"/> the same way those three already are with each other -- an SCD is
    /// a fourth routing mechanism, and no evidenced flow carries two.
    /// <see cref="DestinationComponent"/> points at whichever live branch destination resolved
    /// first (or, for an update-only SCD, at the component itself), the same
    /// non-authoritative-placeholder convention <see cref="ConditionalSplit"/>/
    /// <see cref="Multicast"/>/<see cref="OleDbCommand"/> already established --
    /// <see cref="PackageGenerator"/> branches on this field long before consulting it.</summary>
    ScdPlan? Scd = null,
    /// <summary>Added for a Flat File Source's own error output, routed through zero or one Script
    /// Component into a second destination -- a real client shape (MFDBUpdate.dtsx), structurally
    /// unlike <see cref="ErrorRedirect"/> (a DESTINATION's own insert-failure redirect): this is a
    /// SOURCE-level routing of rows the Flat File Source itself could not parse/fit into its
    /// declared column types/widths. See <see cref="PackagePlanner.ResolveFlatFileErrorOutput"/>
    /// for exactly what shape is recognized. Independent of <see cref="FlatFileSource"/>'s own
    /// main-output routing -- both fields can be (and, whenever this one is non-null, always are)
    /// populated together, since they describe the SAME physical source's two different output
    /// streams.</summary>
    FlatFileErrorOutputPlan? FlatFileErrorOutput = null);

/// <summary>Resolved once <see cref="PackagePlanner.ResolveErrorRedirect"/> confirms
/// <see cref="DataFlowPlan.DestinationComponent"/>'s own error output leads somewhere real.</summary>
public sealed record ErrorRedirectPlan(PipelineComponentSpec ErrorDestinationComponent);

/// <summary>Resolved once <see cref="PackagePlanner.ResolveFlatFileErrorOutput"/> confirms a Flat
/// File Source's own error output leads somewhere real. <see cref="ScriptComponent"/> is null when
/// the error output feeds <see cref="ErrorDestination"/> directly (no evidenced instance of this
/// shape yet, but not guessed at as unsupported either, since nothing about generating it would
/// differ) -- non-null for the one evidenced real shape, a Script Component synthesizing
/// additional columns (e.g. ErrorDescription via <c>ComponentMetaData.GetErrorDescription</c>)
/// before the row reaches <see cref="ErrorDestination"/>.</summary>
public sealed record FlatFileErrorOutputPlan(PipelineComponentSpec FlatFileSource, PipelineComponentSpec ErrorDestination, PipelineComponentSpec? ScriptComponent);

/// <summary>One <c>Microsoft.RowCount</c> resolved for <see cref="DataFlowPlan.RowCounts"/> --
/// see <see cref="Ssis.Extract.Model.Pipeline.RowCountPayload"/>'s own doc comment for what's
/// evidenced and what's measured.</summary>
public sealed record RowCountPlan(PipelineComponentSpec Component, string VariableName);

/// <summary>A standalone Sort's own single ascending key, resolved for <see cref="DataFlowPlan.SortKey"/>
/// -- <see cref="KeyColumnName"/> names a buffer column already reachable by plain name (Sort
/// never renames/retypes a column, confirmed real since the 2026-08-28 Conditional-Split/Sort/
/// Merge round), <see cref="KeyClrType"/> is its resolved CLR type (needed for the generated
/// <c>SortingRowSource&lt;TRow,TKey&gt;</c>'s own type argument). Only a single-key, ascending
/// sort is supported -- multi-key or descending is a separate, currently-unevidenced probe, per
/// this round's own stated scope (matching <c>SortKeySpec</c>'s own doc comment: a negative
/// <c>Position</c>, which SSIS's docs suggest means descending, has never been independently
/// confirmed and is deliberately not decoded).</summary>
public sealed record SortKeyPlan(PipelineComponentSpec Sort, string KeyColumnName, SsisPipelineType KeyClrType);

/// <summary>A resolved <c>Microsoft.OLEDBCommand</c> flow -- <see cref="SqlTemplate"/> has every
/// <c>?</c> placeholder rewritten to EF Core's own "{0}", "{1}", ... raw-SQL parameter syntax,
/// positionally matching <see cref="ParameterColumnNames"/>. Resolved 2026-09-02 (gap-audit
/// Phase 3.1) from each bound external column's own INDEX within the input's
/// <c>&lt;externalMetadataColumns&gt;</c> list -- NOT from <c>&lt;inputColumns&gt;</c>
/// declaration order, and NOT from parsing a <c>Param_N</c> numeric suffix (a real EXEC-
/// stored-procedure call names its external columns after the procedure's own parameters, e.g.
/// <c>"@CustomerID"</c>, with no embedded number at all) -- see
/// <see cref="OleDbCommandPayload"/>'s own doc comment for the two live probes this was
/// corrected against. A column with no resolvable external-column binding, or a non-empty
/// <c>ParameterMapping</c> property (never observed populated, but checked defensively), is a
/// named gap in <see cref="PackagePlanner"/>, never guessed.</summary>
public sealed record OleDbCommandPlan(
    PipelineComponentSpec Component,
    string SqlTemplate,
    IReadOnlyList<string> ParameterColumnNames);

/// <summary>One non-GroupBy output column of an Aggregate, resolved back to the real SOURCE
/// column it aggregates (via <c>Ssis.Extract.Dtsx.LineageBuilder</c>'s "Aggregate" edge kind) --
/// e.g. <c>CustomerCount</c> counting non-NULL values of the source's own <c>CustomerID</c>
/// column. <see cref="SourceColumnName"/> is null exactly for a raw AggregationType 2 (CountAll)
/// column with no <c>AggregationColumnId</c> at all -- confirmed real via a live object-model
/// probe (gap-audit Phase 3.3, 2026-09-02): CountAll is the one function SSIS accepts with no
/// column reference whatsoever, a genuine <c>COUNT(*)</c>. Every other raw type requires one.
/// <see cref="AggregationTypeRaw"/> is carried through (not resolved to an enum -- there is no
/// managed CLR enum for this native COM property, confirmed by reflection, see
/// <c>AggregatePayload</c>'s own doc comment) so <see cref="Ssis.Extract.Codegen.ProgramEmitter"/>
/// knows which LINQ aggregation to emit.</summary>
public sealed record AggregateFunctionSpec(string OutputColumnName, string? SourceColumnName, int AggregationTypeRaw, string? SourceClrType = null, string? OutputClrType = null);

/// <summary>One GroupBy column, resolved back to its own real source column via lineage --
/// widened from a single column to a list (closing DWH_DimGeolocation's real 3-column GroupBy,
/// found scanning a genuine client portfolio) since a composite key is exactly as sound as a
/// single one: two rows agreeing on every GroupBy column's own value are the same group, whether
/// there is one such column or several. .NET's own ValueTuple already implements structural
/// equality/GetHashCode, so <c>PackageClassEmitter</c> needs no new generated key TYPE for this --
/// only a tuple key selector/projection instead of a plain one when there's more than one.</summary>
public sealed record AggregateGroupByColumn(string OutputColumnName, string SourceColumnName);

/// <summary>A resolved <c>Microsoft.Aggregate</c> flow, built speculatively 2026-08-30, widened
/// 2026-09-02 (gap-audit Phase 3.3) from Count-only to every measured AggregationType, widened
/// again to N GroupBy columns (see <see cref="AggregateGroupByColumn"/>'s own doc comment) -- see
/// <c>Ssis.Extract.Model.Pipeline.AggregatePayload</c>'s own doc comment for the full raw-value
/// mapping and how each was measured. Scoped deliberately to exactly the evidenced/measured
/// shape: one or more GroupBy columns plus one or more function columns (Count/CountAll/
/// CountDistinct/Sum/Average/Minimum/Maximum). Any other AggregationType, zero GroupBy columns,
/// or an unresolvable source reference (for anything other than a column-less CountAll) is a
/// generation gap, not a guess -- see <see cref="PackagePlanner"/>'s own <c>PlanAggregate</c>.
/// <see cref="GenerateLookupThenAggregateFlow"/>'s own composed shape (a GroupBy value resolved
/// through a Lookup's own reference cache) remains scoped to exactly one GroupBy column,
/// deliberately -- see that method's own doc comment for why the real evidenced multi-GroupBy
/// case (5 independent Lookups feeding one Aggregate) is a materially bigger, separate effort,
/// not attempted here.</summary>
public sealed record AggregatePlan(
    PipelineComponentSpec Component,
    List<AggregateGroupByColumn> GroupByColumns,
    List<AggregateFunctionSpec> Functions);

/// <summary>One side (Left or Right) of a Merge Join, resolved back through its own Sort and
/// (if present) Data Conversion to the true source component -- mirrors
/// <see cref="ConditionalSplitBranchPlan"/>'s own "resolve by walking forward through known
/// pass-through component types" philosophy, just walking BACKWARD from a two-source flow's own
/// join instead of forward from a split.</summary>
public sealed record MergeJoinSideSource(
    PipelineComponentSpec SourceComponent,
    PipelineComponentSpec Sort,
    PipelineComponentSpec? DataConversion);

/// <summary>A <c>Microsoft.MergeJoin</c> flow: two independent source chains (each
/// [Flat File Source|OLE DB Source] -&gt; [Data Conversion] -&gt; Sort, confirmed real from
/// RBC_Demo_ETL's own DFT_SortAndMergeJoin), merged by <see cref="Component"/> straight into
/// one destination (<see cref="DataFlowPlan.DestinationComponent"/>) -- no Derived
/// Column/Conditional Split after the join is evidenced or supported yet.</summary>
public sealed record MergeJoinPlan(
    PipelineComponentSpec Component,
    MergeJoinSideSource Left,
    MergeJoinSideSource Right,
    string JoinType);

/// <summary>One side (input) of a genuinely multi-independent-source <c>Microsoft.Merge</c>/
/// <c>Microsoft.UnionAll</c>, resolved back through an optional Sort and optional Data
/// Conversion to the true source component -- gap-audit Phase 3.6 (2026-09-02), the same
/// backward-walk shape as <see cref="MergeJoinSideSource"/>, generalized: <see cref="Sort"/> is
/// non-null only for a <c>Microsoft.Merge</c> side (SSIS requires sorted input there; a
/// <c>Microsoft.UnionAll</c> side needs no Sort at all, confirmed via the component's own
/// official "combines... without sorting" description text) and carries the resolved single
/// ascending key <c>Microsoft.Merge</c> needs to interleave correctly.</summary>
public sealed record UnionSideSource(
    PipelineComponentSpec SourceComponent,
    PipelineComponentSpec? Sort,
    PipelineComponentSpec? DataConversion,
    SortKeyPlan? SortKey,
    IReadOnlyDictionary<string, string> ColumnAliases,
    // A side that is itself Sort(Distinct) over ANOTHER Union -- e.g. Union(Header, Sort-distinct(Union(A, B))).
    // When set, SourceComponent is that inner Union component (a placeholder, never a real source).
    UnionPlan? NestedUnion = null,
    // The nested Sort's "Remove rows with duplicate sort values" setting.
    bool Distinct = false,
    // A Row Count sitting directly between the nested Sort and this Union input.
    RowCountPlan? RowCount = null);

/// <summary>A genuinely multi-independent-source <c>Microsoft.Merge</c> or <c>Microsoft.UnionAll</c>
/// flow -- gap-audit Phase 3.6 (2026-09-02), distinct from the "diverge-then-reconverge from one
/// shared upstream source" UnionAll shape <see cref="PackagePlanner.ResolveBranch"/>'s own
/// pass-through walk already closed (2026-08-27/28) -- that shape always has a Conditional
/// Split/Multicast upstream feeding this component; this one never does (see
/// <see cref="PackagePlanner.PlanDataFlow"/>'s own gating comment for exactly how the two are
/// told apart). <see cref="IsSortedInterleave"/> is true for <c>Microsoft.Merge</c> (a REAL
/// dtexec-confirmed true sort-preserving interleave, not concatenation -- see
/// <c>Etl.Core.Data.MergeInterleaveRowSource{TRow,TKey}</c>'s own doc comment for the exact
/// probe) and false for <c>Microsoft.UnionAll</c> (plain concatenation -- NOT independently
/// dtexec-confirmed, a real left-unresolved object-model construction quirk, see
/// <c>Etl.Core.Data.ConcatenatingRowSource{TRow}</c>'s own doc comment). Scoped deliberately to
/// the one evidenced/measured shape: every side directly SQL-sourced (OLE DB/ADO NET), no Data
/// Conversion on any side, matching the exact probe fixtures this round was built and verified
/// against -- a Flat File/Excel-sourced side, or a Data-Conversion-fed side, is a named gap for a
/// future round, not guessed at.</summary>
public sealed record UnionPlan(
    PipelineComponentSpec Component,
    bool IsSortedInterleave,
    IReadOnlyList<UnionSideSource> Sides);

/// <summary>One non-default, non-error branch of a Conditional Split resolves to a
/// <see cref="FriendlyExpression"/> (case) or null (the default, no condition of its own) plus
/// the OLE DB Destination this branch's own rows eventually reach -- <see cref="Destination"/>
/// is resolved by walking the pipeline's own &lt;paths&gt; forward from the output's RefId
/// (the same evidenced StartId/EndId pattern RulesEngine.cs already uses for wiring checks),
/// through any chain of Derived Column and/or Union All components, until an OLE DB
/// Destination is reached. <see cref="DerivedColumns"/> is every Derived Column encountered
/// along that walk, in order -- e.g. a per-branch "tag" transform applied after the split but
/// before a Union All remerges two or more branches back to one shared destination. Empty when
/// the branch connects straight to its destination (the original, still-most-common shape).
/// Two or more branches CAN resolve to the same <see cref="Destination"/> instance (a Union
/// All remerge) -- PackageGenerator, not this planner, is what dedupes the resulting
/// entity/table emission and disambiguates the per-branch transform class names.
///
/// <see cref="Destination"/> is null exactly when <see cref="Discarded"/> is true -- added
/// 2026-09-02 for a Multicast branch (only; ResolveBranch gates this on componentKind ==
/// "Multicast", so a Conditional Split branch can never resolve this way) that dead-ends at a
/// Microsoft.RowCount with no path of its own: RBC_Demo_ETL's own DFT_LookupAndAggregate fans
/// one live branch (through an Aggregate) alongside a second branch that only counts rows into
/// a package variable nothing else in the package ever reads. A discarded branch generates no
/// code at all -- ResolveBranch already recorded a non-blocking advisory naming the variable
/// being dropped, so this is never silent.</summary>
public sealed record ConditionalSplitBranchPlan(string OutputName, string? FriendlyExpression, List<PipelineComponentSpec> DerivedColumns, PipelineComponentSpec? Destination, bool Discarded = false,
    /// <summary>Added for Phase 7 of the unsupported-component-types plan (<c>Microsoft.SCD</c>).
    /// Every <c>Microsoft.OLEDBCommand</c> found on this branch's own chain, in walk order -- a
    /// per-row parameterized statement the branch runs BEFORE its destination insert (if it has
    /// one). Only ever populated for <c>componentKind: "SCD"</c>; empty for every other caller,
    /// whose own <see cref="PackagePlanner.ResolveBranch"/> walk still treats an OLE DB Command
    /// mid-chain as an unsupported component exactly as before.
    ///
    /// <para>Both real evidenced SCD shapes need it: <c>Changing Attribute Updates Output</c>
    /// terminates in one (a Type 1 in-place <c>UPDATE</c>, <see cref="Destination"/> null), and
    /// <c>Historical Attribute Inserts Output</c> passes THROUGH one (closing the outgoing
    /// dimension row) before reaching the shared destination its <c>New Output</c> sibling also
    /// feeds.</para>
    ///
    /// <para><paramref name="DataConversions"/> (2026-12): every <c>Microsoft.DataConvert</c> found
    /// on this branch's own chain (a split branch that converts types before its destination, ~3
    /// real client packages). Resolved by the branch's own transform exactly like the flow's shared
    /// upstream Data Conversion.</para></summary>
    List<PipelineComponentSpec>? Commands = null,
    List<PipelineComponentSpec>? DataConversions = null,
    /// <summary>A leaf of a Conditional Split that sits BEHIND one Multicast output (2026-12, a real
    /// client package: Multicast -> {Conditional Split -> destination, plain destination}). Set only
    /// by <see cref="PackagePlanner.PlanMulticast"/>, which expands the nested split into one branch
    /// per split output; <see cref="NestedIndex"/> is that output's index in the split's own branch
    /// list (cases in evaluation order, default last), i.e. the value the split's router returns.
    /// The Multicast sends every row to every branch, so a leaf only receives the rows the router
    /// selects for it.</summary>
    ConditionalSplitPlan? NestedSplit = null,
    int NestedIndex = -1,
    /// <summary>Package variables written by every <c>Microsoft.RowCount</c> on this branch's chain
    /// (mid-chain, or the dead end of a count-only branch). The generated branch is wrapped in
    /// Etl.Core's <c>CountingBranch</c> so the count is reproduced -- Script Tasks / Derived Columns
    /// read these variables later (confirmed in several client packages).</summary>
    List<string>? RowCountVariables = null);

/// <summary>One Conditional Split, fully resolved: every case in EvaluationOrder, THEN the
/// default branch last (<see cref="Branches"/>[^1]) -- this ordering is what RouterEmitter and
/// ProgramEmitter both rely on to build the if/else-if chain and the branch-index list without
/// re-deriving which entry is the default.</summary>
public sealed record ConditionalSplitPlan(PipelineComponentSpec Component, List<ConditionalSplitBranchPlan> Branches);

/// <summary>One Multicast, fully resolved: every output is an unconditional branch (no
/// evaluation order, no default -- every row goes to every branch). Reuses
/// <see cref="ConditionalSplitBranchPlan"/> for the branch shape (destination + any per-branch
/// Derived Column/Union-All/Sort/Merge/Aggregate chain, via the same <c>ResolveBranch</c>
/// walker) with <c>FriendlyExpression</c> always null -- there is no condition to translate, so
/// <see cref="PackageGenerator"/>'s Multicast emission never calls RouterEmitter at all.
///
/// A branch may also be <see cref="ConditionalSplitBranchPlan.Discarded"/> (a dead-end
/// RowCount) -- <see cref="PackageGenerator.GenerateMulticastFlow"/> skips those; whichever
/// Lookup/Aggregate composition consumes this Multicast directly (see
/// <see cref="DataFlowPlan.Lookup"/>'s own doc comment) is what actually generates the one real
/// evidenced shape (a live branch through an Aggregate).</summary>
public sealed record MulticastPlan(PipelineComponentSpec Component, List<ConditionalSplitBranchPlan> Branches);

/// <summary>Phase 4 of the unsupported-component-types plan. One <c>Microsoft.PctSampling</c>
/// ("Percentage Sampling"), fully resolved -- structurally the mutually-exclusive-branch sibling
/// of Conditional Split, not the unconditional-fan-out sibling of Multicast: exactly two
/// branches, resolved via the SAME <c>ResolveBranch</c> walker (<c>componentKind: "PctSampling"</c>,
/// no <c>FriendlyExpression</c> -- there is nothing to translate, since the routing decision is a
/// random percentage, not a value comparison). <see cref="Sampled"/> is always the "Sampling
/// Selected Output" branch, <see cref="NotSampled"/> the "Sampling Unselected Output" branch --
/// confirmed via a live object-model probe (<c>Ssis.Extract.FixtureBuilder</c>'s own
/// <c>ProbePctSampling</c>) that the component always declares its two outputs in exactly this
/// order, right after <c>ProvideComponentProperties()</c>, with no dangling/spare-output quirk
/// the way Multicast/Merge have. <see cref="PackageGenerator"/>'s own PctSampling emission
/// reuses <c>ProgramConditionalSplitStep</c>/<c>ConditionalSplitStep&lt;TRow&gt;</c> verbatim,
/// with branch 0 = Sampled and branch 1 = NotSampled -- the router class
/// (<see cref="PctSamplingRouterEmitter"/>) decides the branch index directly from
/// <see cref="Component"/>'s own <c>PctSampling</c> payload, with no expression translation at
/// all.</summary>
public sealed record PctSamplingPlan(PipelineComponentSpec Component, ConditionalSplitBranchPlan Sampled, ConditionalSplitBranchPlan NotSampled);

/// <summary>The raw <c>ColumnType</c> integers <c>Microsoft.SCD</c> persists on each of its input
/// columns. Mirrors <c>Etl.Core.Abstractions.ScdColumnRole</c> exactly, and is declared separately
/// only because this project deliberately does not reference the runtime library (nothing in
/// <c>Ssis.Extract.Codegen</c> does -- it EMITS code that references it). The meanings were measured
/// via a real dtexec run, not reflected or read from documentation; see that type's own doc comment
/// and <c>ScdPayload</c>'s for the evidence.</summary>
public enum ScdColumnRoleRaw
{
    BusinessKey = 1,
    Changing = 2,
    Historical = 3,
    Fixed = 4,
}

/// <summary>One compared (non-business-key) <c>Microsoft.SCD</c> input column and its measured
/// role.</summary>
public sealed record ScdAttributePlan(string ColumnName, ScdColumnRoleRaw Role);

/// <summary>
/// A resolved <c>Microsoft.SCD</c> ("Slowly Changing Dimension") flow -- Phase 7 of the
/// unsupported-component-types plan. See <see cref="PackagePlanner"/>'s own <c>PlanScd</c> for what
/// is supported and, just as importantly, which unmeasured shapes are named gaps instead.
///
/// <para><see cref="ReferenceSql"/> is the package's own dimension query composed with its own
/// current-row filter (a wrapping subquery, never an edit to the author's SQL text). Its result set
/// must expose the business key and every compared attribute under their SSIS column names -- the
/// same stated assumption an OLE DB Source in SqlCommand mode already carries.</para>
///
/// <para>Each branch is an ordinary <see cref="ConditionalSplitBranchPlan"/>, resolved by the shared
/// <see cref="PackagePlanner.ResolveBranch"/> walker. A branch may carry a destination
/// (insert-shaped), one or more <see cref="ConditionalSplitBranchPlan.Commands"/> (per-row
/// update-shaped), both, or be <see cref="ConditionalSplitBranchPlan.Discarded"/> (the output is
/// unwired -- the normal case for at least one of the six).</para>
/// </summary>
public sealed record ScdPlan(
    PipelineComponentSpec Component,
    IReadOnlyList<string> BusinessKeyColumns,
    IReadOnlyList<SsisPipelineType> BusinessKeyTypes,
    IReadOnlyList<ScdAttributePlan> Attributes,
    string ReferenceSql,
    bool FailOnFixedAttributeChange,
    bool UpdateChangingAttributeHistory,
    ScdBranchPlan Unchanged,
    ScdBranchPlan New,
    ScdBranchPlan FixedAttribute,
    ScdBranchPlan ChangingAttributeUpdates,
    ScdBranchPlan HistoricalAttributeInserts)
{
    /// <summary>Every branch that actually generates something, in the order the generated code
    /// declares them -- a discarded (unwired) output contributes nothing at all.</summary>
    public IEnumerable<ScdBranchPlan> LiveBranches()
    {
        if (!Unchanged.Branch.Discarded) yield return Unchanged;
        if (!New.Branch.Discarded) yield return New;
        if (!FixedAttribute.Branch.Discarded) yield return FixedAttribute;
        if (!ChangingAttributeUpdates.Branch.Discarded) yield return ChangingAttributeUpdates;
        if (!HistoricalAttributeInserts.Branch.Discarded) yield return HistoricalAttributeInserts;
    }
}

/// <summary>
/// One <c>Microsoft.SCD</c> output's fully-resolved chain: the shared
/// <see cref="ConditionalSplitBranchPlan"/> <see cref="PackagePlanner.ResolveBranch"/> produced, plus
/// its own per-row <see cref="Command"/> already resolved through the SAME
/// <c>ResolveOleDbCommand</c> a standalone OLE DB Command flow uses (so placeholder binding order is
/// derived identically, from each bound external column's own position, never guessed).
/// <see cref="Slot"/> names which of the five routable outputs this is, in
/// <c>Etl.Core.Pipeline.ScdBranches{TRow}</c>'s own property terms.
/// </summary>
public sealed record ScdBranchPlan(string Slot, ConditionalSplitBranchPlan Branch, OleDbCommandPlan? Command);

/// <summary>One resolved File System Task action -- <see cref="Operation"/> is one of the
/// <c>Etl.Core.Abstractions.FileSystemOperation</c> enum names this generator supports
/// (Copy/Move/Delete/Rename/CreateDirectory), never the raw SSIS enum name verbatim.
/// <see cref="SourcePath"/>/<see cref="DestinationPath"/> are already-resolved literal paths --
/// a FILE connection manager's own <c>ConnectionString</c> when the task referenced one (the
/// evidenced RBC_Demo_ETL shape), or the task's own raw path text otherwise. A variable-driven
/// source/destination is a gate <see cref="PackagePlanner"/> reports, not something this record
/// represents -- there is no runtime-config mapping for an SSIS variable to resolve against.</summary>
/// <see cref="SourceConnectionName"/>/<see cref="DestinationConnectionName"/> (emitter rewrite
/// phase 6) is the FILE connection manager name a path was resolved from, when it was resolved
/// from one -- carried alongside the already-resolved literal so the generated code can read the
/// path from appsettings.json (<c>File(key)</c>) instead of embedding a client-machine-specific
/// absolute path straight into the source. Null when the task's own raw path text had no
/// connection manager behind it at all (the object-model-confirmed but never-evidenced literal
/// form <see cref="ResolveFileSystemPath"/>'s own doc comment already names) -- that case still
/// falls back to the literal <see cref="SourcePath"/>/<see cref="DestinationPath"/> text.</summary>
public sealed record FileSystemActionPlan(
    string Operation, string SourcePath, string? DestinationPath, bool Overwrite,
    string? SourceConnectionName = null, string? DestinationConnectionName = null);

/// <summary>One <c>STOCK:FOREACHLOOP</c> container using a <c>Microsoft.ForEachFileEnumerator</c>,
/// whose body is a single Execute SQL Task -- the real evidenced shape (RBC_Demo_ETL's own
/// Package_Advanced.dtsx FEL_SampleFiles) -- entirely driven by a PropertyExpression referencing
/// the loop's own mapped variable (confirmed real: <c>"..." + @[User::CurrentFile] + "..."</c>).
/// See <see cref="ForEachFileDataFlowPlan"/> for the OTHER supported body shape (a Data Flow
/// Task, built speculatively). A File System Task body, more than one child, or a nested
/// container is still a generation gap, not something either record can represent.
/// <see cref="SqlTemplate"/>'s own C# translation happens in
/// <see cref="ForEachLoopEmitter"/>, not here -- this record only carries the resolved, still-SSIS
/// facts (folder/mask/variable/raw expression text), the same "planner resolves facts, emitter
/// produces code" split every other plan record in this file already follows.</summary>
public sealed record ForEachFileLoopPlan(
    string TaskName,
    string Folder,
    string FileSpec,
    bool Recurse,
    int? NameRetrievalTypeRaw,
    string VariableName,
    string InnerTaskName,
    string SqlTemplate);

/// <summary>One <c>STOCK:FOREACHLOOP</c> container whose body is a Data Flow Task, re-run once
/// per enumerated file -- built speculatively 2026-08-30 (see CLAUDE.md's "ForEach Loop over a
/// Data Flow Task" section for the sign-off): zero real evidenced package anywhere in the
/// tracked portfolio has this shape (the one real ForEach Loop, RBC_Demo_ETL's own
/// FEL_SampleFiles, uses the single-Execute-SQL-Task body <see cref="ForEachFileLoopPlan"/>
/// already models). <see cref="Flow"/> is resolved via the SAME <c>PlanDataFlow</c> every
/// ordinary Data Flow Task goes through -- a per-iteration Data Flow Task is structurally
/// identical to an ordinary one (Derived Column, destination, etc. all resolve the same way);
/// only its own SOURCE FILE PATH varies per iteration, which is why
/// <see cref="FilePathExpression"/> (the source's own Flat File connection manager's
/// <c>ConnectionString</c> PropertyExpression, raw SSIS text -- translated to C# in
/// <c>PackageGenerator</c>, reusing <see cref="ForEachLoopEmitter"/> verbatim, since a
/// connection-manager ConnectionString expression and an Execute SQL Task's SqlStatementSource
/// expression are both just "build a string from <c>@[Namespace::Variable]</c> references", the
/// identical AST shape) is threaded separately rather than folded into <see cref="Flow"/>
/// itself. Scoped deliberately narrow: only a plain single-destination SQL flow sourced from a
/// Flat File Source is supported -- Lookup/Conditional Split/Merge Join/Multicast/OLE DB
/// Command/Excel/ADO NET/Flat File Destination inside a loop body are each a generation gap,
/// never attempted, since combining any of them with this already-speculative feature would
/// stack one unevidenced shape on top of another.</summary>
public sealed record ForEachFileDataFlowPlan(
    string TaskName,
    string Folder,
    string FileSpec,
    bool Recurse,
    int? NameRetrievalTypeRaw,
    string VariableName,
    DataFlowPlan Flow,
    string FilePathExpression);

/// <summary>One <c>STOCK:FORLOOP</c> (For Loop Container) whose body is a single Data Flow Task,
/// re-run once per iteration -- Phase 3 of the unsupported-component-types plan, deliberately the
/// smallest evidenced/verifiable shape (mirroring <see cref="ForEachFileDataFlowPlan"/>'s own
/// narrowing precedent). <see cref="InitCSharpExpression"/>/<see cref="EvalCSharpPredicate"/>/
/// <see cref="AssignCSharpValueExpression"/> are already-translated C# (see
/// <see cref="ForLoopEmitter"/>); <see cref="InitCSharpExpression"/> is null exactly when the
/// container declared no <c>InitExpression</c> at all (the counter's own design-time default is
/// used as-is, matching what SSIS itself does when Init is omitted). <see cref="CounterVariableName"/>
/// is the namespace-qualified name (e.g. "User::Part") every generated
/// <c>packageVariables.Get/Set</c> call reads/writes; <see cref="CounterClrTypeName"/> is its
/// resolved CLR type (only <c>int</c>/<c>short</c>/<c>long</c> are evidenced/supported, via the
/// same <see cref="MapVariantType"/> table a conditional-constraint guard already uses).
///
/// <see cref="Flow"/>/<see cref="FilePathExpression"/> reuse the EXACT same "a Flat File Source
/// whose own connection manager's ConnectionString carries a PropertyExpression referencing the
/// loop's own variable" shape <see cref="ForEachFileDataFlowPlan"/> already established for
/// ForEach Loop -- generalized here from "the enumerator's current file" to "the For Loop's own
/// counter", translated by the SAME <see cref="ForEachLoopEmitter.TranslateSqlTemplate"/> (a
/// plain string substitution, so it works unchanged whether the substituted C# expression reads a
/// <c>string</c> or an <c>int</c>). Every other loop-body shape (Lookup/Conditional Split/Merge
/// Join/Multicast/OLE DB Command/a non-Flat-File source, more than one child, a nested container)
/// is a named generation gap, never guessed -- see <see cref="PlanForLoop"/>.</summary>
public sealed record ForLoopPlan(
    string TaskName,
    string CounterVariableName,
    string CounterClrTypeName,
    string? InitCSharpExpression,
    string EvalCSharpPredicate,
    string AssignCSharpValueExpression,
    DataFlowPlan Flow,
    string FilePathExpression);

/// <summary>One step after pre-load: a Data Flow Task, an Execute SQL Task, a File System
/// Task, or a ForEach File Loop that runs AFTER at least one Data Flow Task has already run (a
/// pre-load SQL/File System one never appears here -- it only ever lands in
/// <see cref="PackagePlan.PreLoadStatements"/>/<see cref="PackagePlan.PreLoadFileActions"/>).
/// A ForEach Loop is ALWAYS a Steps entry, regardless of its own position relative to a Data
/// Flow Task -- unlike a one-shot SQL/File System task, a repeating loop has no one-shot
/// "pre-load" equivalent list to be hoisted into, the same reasoning <see cref="FlowStep"/>
/// itself is never hoisted either.</summary>
public abstract record PackageStep
{
    /// <summary>Non-null when a conditional precedence constraint gates this step -- see
    /// <see cref="PackagePlanner.ResolveConditionalConstraints"/>. An init property on the base
    /// record rather than a wrapper record or a per-kind field: a guard is orthogonal to what the
    /// step does (SSIS puts the condition on the EDGE, not the task), and every existing
    /// construction site stays unchanged because it defaults to null.</summary>
    public StepGuard? Guard { get; init; }

    /// <summary>Which independent, weakly-connected SSIS branch this step belongs to, at the
    /// TOP-LEVEL of the package's own control flow -- see <see cref="PackagePlanner.WalkContainer"/>'s
    /// own flow-group computation. Zero-based, assigned in order of each branch's earliest member's
    /// topological position, so a repeated build always assigns the same numbers. A step generated
    /// from inside a nested Sequence Container inherits the group the CONTAINER itself was assigned
    /// at its own parent's level, rather than being grouped again on its own -- a Sequence has no
    /// execution semantics of its own beyond ordering, so its children are still "the same branch"
    /// from the top-level package's point of view. <see cref="ProgramEmitter"/> uses this purely to
    /// decide where to print a "// Flow N:" heading; it has no effect on execution order, which is
    /// still the plain topological order every step was already emitted in.</summary>
    public int FlowGroup { get; init; }

    /// <summary>The P3.6 trace tag and XML summary for this step's own method -- the SSIS name, the
    /// component kind and a one-line description built from <see cref="ComponentInsight"/>. Set once, in
    /// <c>WalkContainer</c>'s <c>Gated</c> helper, the one place every step passes through.</summary>
    public StepTrace? Trace { get; init; }

    /// <summary>The ordered names of every <c>STOCK:SEQUENCE</c> container this step is nested
    /// inside, root-first, empty for a package-root step. Added for the emitter rewrite (see
    /// <c>Docs/Emitter-Rewrite-Plan.md</c>) so generated code can preserve the SSIS package's own
    /// container structure (e.g. a `SEQ_Prepare` block) instead of flattening every step into one
    /// undifferentiated list -- before this field existed a step's own container left NO trace in
    /// the plan at all once <see cref="PackagePlanner.WalkContainer"/> folded it into the flat
    /// <see cref="PackagePlan.Steps"/> list. Stamped in <see cref="PackagePlanner.WalkContainer"/>'s
    /// own <c>Gated</c> helper, the same single choke point <see cref="Guard"/>/<see cref="FlowGroup"/>
    /// already go through.</summary>
    public IReadOnlyList<string> ContainerPath { get; init; } = [];

    /// <summary>This step's 0-based topological level within its OWN container (i.e. among its
    /// siblings sharing the same <see cref="ContainerPath"/>) -- the emitter rewrite's phase 7
    /// concurrency signal (<c>Docs/Emitter-Rewrite-Plan.md</c> §4). Two steps sharing a Wave value
    /// have no precedence constraint between them and ran CONCURRENTLY under real SSIS (up to
    /// <c>MaxConcurrentExecutables</c>); <see cref="PackageClassEmitter"/> groups contiguous
    /// same-Wave siblings and, when such a group has more than one member, runs them via
    /// <c>Task.WhenAll</c>, each in its OWN transaction -- see that type for why a shared ambient
    /// transaction cannot be used across genuinely concurrent branches. Computed the same way as
    /// <see cref="FlowGroup"/> (fresh at the outermost call, inherited wholesale by every
    /// descendant of a Sequence Container, since the container itself -- not its children
    /// independently -- occupies one slot in its PARENT's own level layering) -- see
    /// <see cref="PackagePlanner.ComputeWaves"/>.</summary>
    public int Wave { get; init; }
}

/// <summary>
/// A translated conditional precedence constraint: the raw SSIS expression (carried so generated
/// code can log what it evaluated) and the C# predicate body, referencing the top-level
/// <c>packageVariables</c> local directly (see <see cref="PackagePlanner.GuardVariableAccess"/>),
/// plus the design-time defaults of every variable it reads.
/// </summary>
public sealed record StepGuard(
    string SsisExpression, string CSharpPredicate, IReadOnlyList<PackageVariableSeed> Seeds);

/// <summary>One package variable's design-time default, so generated code starts from the same
/// value SSIS would have before anything assigns it. Without this a guard reading a variable no
/// ported Script Task has set yet would silently get <c>default(T)</c> instead of the value
/// declared in the .dtsx.</summary>
public sealed record PackageVariableSeed(string SsisName, string ClrTypeName, string CSharpLiteral);

/// <summary>What ResolveConditionalConstraints found: per-step guards, and Failure-constraint
/// successors resolved into failure handlers. Both keyed by the target executable-s refId.</summary>
internal sealed record ConditionalConstraints(
    Dictionary<string, StepGuard> Guards,
    Dictionary<string, FailureHandlerPlan> FailureHandlers);

/// <summary>One resolved outcome-based precedence constraint's failure-path successor: the SQL
/// that runs after the package transaction is rolled back. <paramref name="RefId"/> is carried so
/// the walk can EXCLUDE this executable from the ordinary step list when it is FAILURE-ONLY
/// (<paramref name="IsDualPosition"/> false) -- generating it in both places would run it on every
/// successful run too.
///
/// <para><paramref name="IsDualPosition"/> is true for a constraint form measured to fire on BOTH
/// the success and the failure path (Completion, Expression-only, Failure-OR-expression) -- the
/// SAME task then ALSO becomes an ordinary (possibly guarded) step in its normal position, and
/// <c>ProgramEmitter</c> generates a runtime "reached" flag so this failure-path copy only runs
/// when the normal-position copy never got a chance to (i.e. something upstream of it threw)
/// rather than unconditionally on every failure.</para>
///
/// <para><paramref name="Guard"/> is this handler's OWN failure-path condition, independent of
/// whatever guard the same task's normal-position step carries -- null means unconditional on the
/// failure path (Completion always; Failure-OR-expression too, since the OR's Failure half is
/// unconditionally true once the predecessor has actually failed), non-null re-evaluates the same
/// expression the success-side step's own guard uses (Expression-only, whose outcome half is
/// measured to be ignored entirely).</para>
/// </summary>
public sealed record FailureHandlerPlan(
    string TaskName, string Sql, string RefId, StepGuard? Guard = null, bool IsDualPosition = false);

/// <summary>One pre-load Execute SQL Task's own SQL text, carrying its task name so
/// <c>PackageGenerator</c> can emit a named, independently-testable <c>{TaskName}Statement</c>
/// class for it (<see cref="SqlStatementBuilderEmitter"/>) -- the exact same treatment a
/// post-flow <see cref="SqlStep"/> already gets.
///
/// <para><b>Deprecated, always empty as of the emitter rewrite's phase 2 (see
/// <c>Docs/Emitter-Rewrite-Plan.md</c>).</b> A pre-flow Execute SQL/File System Task is no longer
/// hoisted ahead of every step -- <see cref="PackagePlanner.WalkContainer"/> now emits it as an
/// ordinary <see cref="SqlStep"/>/<see cref="FileSystemStep"/> at its real topological position,
/// same as a post-flow one, so it can carry a container path and a conditional-constraint guard
/// like every other step. This type and <see cref="PackagePlan.PreLoadStatements"/>/
/// <see cref="PackagePlan.PreLoadFileActions"/> are kept only so <c>ProgramEmitter"/>/
/// <c>PackageGenerator</c> (rewritten in phase 3) keep compiling in the meantime; they are removed
/// once that phase lands.</para></summary>
public sealed record PreLoadSqlStatementPlan(string TaskName, string Sql);

public sealed record FlowStep(DataFlowPlan Flow) : PackageStep;

/// <summary><paramref name="ConnectionManagerName"/> is the SSIS connection manager this task's
/// own SqlStatementSource actually runs against (<c>ExecuteSqlTaskPayload.ConnectionName</c>,
/// resolved from its DTSID reference) -- carried through unconditionally, whether or not it
/// turns out to be the package's primary one. Deciding that, and so whether this becomes an
/// ordinary <c>ProgramSqlStep</c> (runs inside the shared package transaction) or a
/// <c>ProgramSecondaryConnectionSqlStep</c> (its own independent, autocommitted connection --
/// see that type's own doc comment for why), needs the package's own resolved target
/// server/database, which <see cref="PackagePlanner"/> does not know at plan time -- that
/// happens in <c>PackageGenerator</c>, after every flow's own destination has been resolved.
/// Null when the raw DTSID reference didn't resolve to a known connection manager at all (a
/// dangling reference) -- unchanged from before this field existed: such a task is still
/// generated as an ordinary <c>ProgramSqlStep</c>, since there is no evidence to say
/// otherwise.</summary>
public sealed record SqlStep(string TaskName, string Sql, string? ConnectionManagerName = null) : PackageStep;
public sealed record FileSystemStep(string TaskName, FileSystemActionPlan Action) : PackageStep;
public sealed record ForEachFileLoopStep(ForEachFileLoopPlan Loop) : PackageStep;
public sealed record ForEachDataFlowLoopStep(ForEachFileDataFlowPlan Loop) : PackageStep;
public sealed record ForLoopStep(ForLoopPlan Loop) : PackageStep;
public sealed record ScriptTaskStep(ExecutableSpec Task) : PackageStep;

/// <summary>One resolved <c>Microsoft.ExpressionTask</c> assignment -- <paramref name="TaskName"/>
/// for the generated method's own name/logging, <paramref name="SsisVariableName"/> the raw
/// target variable (e.g. "User::TargetETLCutoffTime", passed straight to
/// <c>PackageVariables.Set</c> at run time), and <paramref name="CSharpValueExpression"/> the
/// already-translated RHS (see <see cref="ExpressionTaskEmitter"/>).</summary>
public sealed record ExpressionStep(string TaskName, string SsisVariableName, string CSharpValueExpression) : PackageStep;

/// <summary><see cref="Flows"/> is kept alongside <see cref="Steps"/>, duplicating every
/// FlowStep's own DataFlowPlan, purely so callers that only ever cared about "all the flows,
/// in order" (most existing tests and emitters) don't need to migrate to pattern-matching
/// Steps.</summary>
public sealed record PackagePlan(
    /// <summary>Always empty as of the emitter rewrite's phase 2 -- see
    /// <see cref="PreLoadSqlStatementPlan"/>'s own doc comment. Kept only so phase-2-unaware
    /// consumers keep compiling until phase 3.</summary>
    List<PreLoadSqlStatementPlan> PreLoadStatements,
    /// <summary>Always empty as of the emitter rewrite's phase 2 -- see
    /// <see cref="PreLoadSqlStatementPlan"/>'s own doc comment.</summary>
    List<FileSystemActionPlan> PreLoadFileActions,
    List<DataFlowPlan> Flows,
    List<PackageStep> Steps,
    List<GenerationGap> Gaps)
{
    /// <summary>Design-time defaults of every package variable a step guard reads, so generated
    /// code starts from the same value SSIS would have before anything assigns it. Deduplicated
    /// and ordinal-sorted, so repeated builds emit identical text.</summary>
    public IReadOnlyList<PackageVariableSeed> VariableSeeds { get; init; } = [];

    /// <summary>Failure-precedence-constraint successors, ordinal-sorted by refId so repeated
    /// builds emit identical text. These are deliberately NOT in <see cref="Steps"/>: they run only
    /// after the package transaction is rolled back.</summary>
    public IReadOnlyList<FailureHandlerPlan> FailureHandlers { get; init; } = [];

    /// <summary>P2.2 (D2): how the generated RunAsync scopes its transaction. See
    /// <see cref="PackageTransactionMode"/>.</summary>
    public PackageTransactionMode TransactionMode { get; init; } = PackageTransactionMode.PerTask;

    /// <summary>P2.2b (D10b): one verdict per SQL/Flat File destination, in execution order, so the
    /// README "Rerun safety" table and the review packet can read it. See <see cref="RerunSafety"/>.</summary>
    public IReadOnlyList<DestinationRerunSafety> RerunSafety { get; init; } = [];
}

/// <summary>P2.2 (D2): <c>WholePackage</c> keeps today's single ambient transaction across the whole
/// run; <c>PerTask</c> runs with no package transaction at all, so each statement/bulk batch commits
/// on its own, as SSIS's own per-task commit did. The generated code reads
/// <c>Package:TransactionMode</c> from appsettings.json and supports both at runtime.</summary>
public enum PackageTransactionMode
{
    WholePackage,
    PerTask,
}

/// <summary>
/// Walks one package's whole control-flow tree (<c>package.Executables</c>/<c>package.Dag</c>,
/// recursing into any Sequence Container's own <c>Children</c>/<c>Dag</c>) into the ordered
/// facts <see cref="ProgramEmitter"/> and friends need: each Data Flow Task's key components,
/// and every Execute SQL/File System Task, each as a step in <see cref="PackagePlan.Steps"/> at
/// its real topological position, in the exact order SSIS would run them.
///
/// <para><b>Nothing is hoisted (emitter rewrite phase 2, <c>Docs/Emitter-Rewrite-Plan.md</c>).</b>
/// Earlier, a pre-flow Execute SQL/File System Task (one with no Data Flow Task anywhere among
/// its transitive predecessors) was hoisted into a flat, position-losing
/// <c>PreLoadStatements</c>/<c>PreLoadFileActions</c> list run ahead of every step -- which meant
/// such a task could carry no container, no conditional-constraint guard, and needed its own
/// "did this get inverted relative to a Script Task" safety check
/// (<c>ReportHoistingInversion</c>, since removed as unreachable). Now every Execute SQL/File
/// System Task becomes an ordinary step regardless of its position relative to any Data Flow
/// Task, stamped with its real <see cref="PackageStep.ContainerPath"/> and (if gated) its
/// <see cref="PackageStep.Guard"/> exactly like any other step -- so the generated code's own
/// transaction runs every statement in the SAME order SSIS's own precedence constraints declare,
/// with no separate "pre-load" concept at all.</para>
///
/// A Sequence Container (<c>STOCK:SEQUENCE</c>) is transparent to ORDERING -- its own children
/// are walked in ITS topological order and folded into the same flat <see cref="PackagePlan.Steps"/>
/// list, at whatever point the container itself falls in its parent's order -- but each child
/// step's own <see cref="PackageStep.ContainerPath"/> records which container(s) it came from,
/// so a consumer that wants to preserve the package's real nesting (e.g. emitting one method per
/// Sequence Container) still can. A Sequence carries no execution semantics of its own beyond
/// grouping and ordering (confirmed via an isolated object-model probe before writing this: a
/// freshly built Sequence Container's own saved XML has no payload, just
/// <c>&lt;DTS:Executables&gt;</c>/<c>&lt;DTS:PrecedenceConstraints&gt;</c>, exactly the shape
/// <c>DtsxPackageReader.ReadContainerBody</c> already reads generically for every container --
/// see the synthetic fixture this was verified against,
/// <c>tests/Ssis.Extract.Tests/Fixtures/SyntheticNestedContainer.dtsx</c>).
///
/// A ForEach/For Loop container (<c>STOCK:FOREACHLOOP</c>) is NOT walked the same way Sequence
/// is (its own children are never flattened into the parent's flat lists -- unlike Sequence, a
/// loop has real per-iteration semantics that change what "run these children" means, and
/// silently flattening them would generate code that runs each exactly once instead of per
/// iteration, wrong rather than just incomplete). Added 2026-08-28: a
/// <c>Microsoft.ForEachFileEnumerator</c> loop whose own single child is an Execute SQL Task
/// entirely driven by a PropertyExpression referencing the loop's own mapped variable resolves
/// via <see cref="PlanForEachFileLoop"/> into one <see cref="ForEachFileLoopStep"/> instead --
/// <c>Etl.Core</c>'s <c>ForEachLoopStep</c> re-runs that ONE SQL statement per matching file,
/// never "the container's children" generically. Extended 2026-08-30, built speculatively (zero
/// real evidenced package has this shape): the same loop can instead resolve to a
/// <see cref="ForEachDataFlowLoopStep"/> when its single child is a Data Flow Task sourced from
/// a Flat File Source whose own connection manager is expression-driven off the loop's mapped
/// variable -- <c>Etl.Core</c>'s new <c>ForEachFileDataFlowStep&lt;TRow,TEntity&gt;</c> re-runs
/// that whole flow once per file instead. Any other enumerator type, or any other loop body
/// shape (a File System Task, more than one child, a nested container), still reports its own
/// explicit gap -- <c>Etl.Core</c> has no per-iteration re-run capability beyond these two
/// evidenced/speculative shapes.
///
/// An executable type that is none of Sequence/ForEach/Data Flow/Execute SQL, or a Data Flow
/// Task with no OLE DB Destination, is reported as a gap rather than silently skipped.
/// </summary>
public static class PackagePlanner
{
    /// <param name="emitSeams">When true a Script Task becomes a <see cref="ScriptTaskStep"/>
    /// whose logic a human supplies through a compile-enforced seam, instead of the plain
    /// "unsupported executable type" gap. Opt-in for the same reason the flag exists at all:
    /// an unfilled seam deliberately BREAKS the build.</param>
    public static PackagePlan Plan(PackageSpec package, bool emitSeams = false)
    {
        var gaps = new List<GenerationGap>();
        var preLoadStatements = new List<PreLoadSqlStatementPlan>();
        var preLoadFileActions = new List<FileSystemActionPlan>();
        var flows = new List<DataFlowPlan>();
        var steps = new List<PackageStep>();

        // Phase 2.4 (C3) of the independent-review fix plan: a legacy Package-Deployment-Model
        // configuration (an external .dtsConfig file, a registry key, a parent variable, or a SQL
        // config table -- see PackageConfigurationSpec's own doc comment) is applied by the SSIS
        // runtime BEFORE the package runs, overriding whatever property/connection-string value it
        // targets. This tool has no access to the referenced source's own contents, so generated
        // code would silently run with the DESIGN-TIME value baked in wherever that source
        // actually overrides something at runtime -- reported as one blocking gap per entry
        // instead of a guess.
        foreach (var config in package.Configurations)
        {
            if (package.AppliedConfigurations.Contains(config.ObjectName ?? "(unnamed)"))
            {
                gaps.Add(new GenerationGap(
                    $"Package.Configuration.{config.ObjectName ?? "(unnamed)"}",
                    $"package configuration '{config.ObjectName}' ('{config.ConfigurationString}') was read and its connection-string/variable overrides applied at generate time; if the file changes, regenerate (values not covered by a supported override type were listed in the generate output)",
                    IsBlocking: false));
                continue;
            }
            gaps.Add(new GenerationGap(
                $"Package.Configuration.{config.ObjectName ?? "(unnamed)"}",
                $"package configuration override ('{config.ObjectName ?? "(unnamed)"}', type {config.ConfigurationType ?? "?"}, source '{config.ConfigurationString ?? config.ConnectionString ?? "?"}') is not applied by generated code -- its target property/connection-string value is whatever this .dtsx's own design-time default says, not what the configuration source would set at runtime. Generated code reads its settings from appsettings.json, so set any overridden values there. For a .dtsConfig file: place it next to the .dtsx or pass --config-dir <folder> and regenerate",
                IsBlocking: config.ConfigurationType != "1"));
        }

        // Resolved BEFORE the walk so each step can be created already carrying its guard --
        // attaching one afterwards would mean matching steps back to executables, which only
        // FlowStep/ScriptTaskStep even retain enough identity to do.
        var resolved = ResolveConditionalConstraints(package, gaps);
        var guards = resolved.Guards;
        var guardsApplied = new HashSet<string>();

        // Reused for Microsoft.ExpressionTask's own assignment RHS (a bare reference to ANOTHER
        // package variable resolves the identical "packageVariables.GetRequired<T>" way a
        // conditional-constraint guard already reads one -- see ResolveExpressionTask) -- built
        // once here rather than per-executable, same as the guard table above.
        var variableTable = BuildGuardVariableTable(package);

        WalkContainer(package.Executables, package.Dag, package.PrecedenceConstraints, package.ConnectionManagers,
            flows, steps, gaps, containerPath: [], emitSeams: emitSeams,
            guards: guards, guardsApplied: guardsApplied,
            // Only FAILURE-ONLY handlers are excluded from the ordinary step walk -- a dual-position
            // one (Completion/Expression-only/Failure-OR-expression) stays in the walk, since it also
            // runs from its normal position on the success path.
            failureHandlerRefIds: resolved.FailureHandlers
                .Where(kv => !kv.Value.IsDualPosition)
                .Select(kv => kv.Key)
                .ToHashSet(),
            inheritedFlowGroup: null,
            variables: variableTable);

        // Resolved separately from precedence-constraint failure handlers above (an event handler
        // lives in a wholly different part of the model, package.EventHandlers, never inside the
        // ordinary executable tree WalkContainer just walked) but lands in the exact same list --
        // see ResolveErrorEventHandler's own doc comment for why that reuse is correct, not just
        // convenient.
        var errorHandler = ResolveErrorEventHandler(package, gaps, out var claimedHandlerRefIds);

        ReportEventHandlers(package, gaps, claimedRefIds: claimedHandlerRefIds);
        ReportUnappliedGuards(package, guards, guardsApplied, gaps);

        // An ExpressionStep can READ a package variable in its own translated RHS (e.g. Phase 6's
        // own "0 - DATEPART(...)" idiom re-reads the SAME variable it's about to overwrite) --
        // that variable needs a design-time seed too, exactly like a guard-read one, or
        // PackageVariables.GetRequired<T> throws "was never set" the first time this step runs
        // before anything else has assigned it. Found the same way the guard-seeding code above
        // already finds ITS OWN referenced variables: a substring match against the exact
        // "packageVariables.GetRequired<T>(...)" text GuardVariableAccess would produce.
        var expressionStepSeeds = steps
            .OfType<ExpressionStep>()
            .SelectMany(es => variableTable
                .Where(kv => es.CSharpValueExpression.Contains(GuardVariableAccess(kv.Key, kv.Value), StringComparison.Ordinal))
                .Select(kv => new PackageVariableSeed(kv.Key, kv.Value.ClrTypeName, kv.Value.CSharpLiteral)));

        // A Derived Column reading @[User::X] gets it from ctx.Variables, so X needs its design-time seed too.
        var derivedColumnSeeds = CollectDerivedColumnVariableRefs(package.Executables)
            .Distinct(StringComparer.Ordinal)
            .Where(variableTable.ContainsKey)
            .Select(n => new PackageVariableSeed(n, variableTable[n].ClrTypeName, variableTable[n].CSharpLiteral));

        var seeds = steps
            .Where(step => step.Guard is not null)
            .SelectMany(step => step.Guard!.Seeds)
            .Concat(expressionStepSeeds)
            .Concat(derivedColumnSeeds)
            .DistinctBy(seed => seed.SsisName)
            .OrderBy(seed => seed.SsisName, StringComparer.Ordinal)
            .ToList();

        var failureHandlers = resolved.FailureHandlers.Values.ToList();
        if (errorHandler is not null) failureHandlers.Add(errorHandler);

        // P2.2 (D2): resolved last, so any advisory it adds is part of the same gap list.
        var transactionMode = ResolveTransactionMode(package, gaps);

        // P2.2b (D10b): PerTask is demoted to WholePackage when any destination is not rerun-safe.
        // Append-only destinations keep SSIS semantics (no key-based dedupe) -- they are reported,
        // and the whole package runs in one transaction so a failed run rolls back completely.
        var rerunSafety = RerunSafety.Analyze(steps);
        if (transactionMode == PackageTransactionMode.PerTask && rerunSafety.Any(r => r.Verdict == RerunVerdict.Unsafe))
        {
            transactionMode = PackageTransactionMode.WholePackage;
            var unsafeNames = rerunSafety
                .Where(r => r.Verdict == RerunVerdict.Unsafe)
                .Select(r => r.DestinationName)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.Ordinal);
            gaps.Add(new GenerationGap($"{package.ObjectName}.RerunSafety",
                "Per-task commits (SSIS behaviour) would leave partial data after a failed run, and a rerun " +
                $"would duplicate rows in: {string.Join(", ", unsafeNames)}. Running as one transaction instead " +
                "(larger transaction log). Set Package:TransactionMode=PerTask to accept SSIS behaviour.",
                IsBlocking: false));
        }

        return new PackagePlan(preLoadStatements, preLoadFileActions, flows, steps, gaps)
        {
            VariableSeeds = seeds,
            TransactionMode = transactionMode,
            RerunSafety = rerunSafety,
            FailureHandlers = failureHandlers
                .OrderBy(h => h.RefId, StringComparer.Ordinal)
                .ToList(),
        };
    }

    /// <summary>
    /// A guard that was translated successfully but never reached a step is a silent correctness
    /// hole, so it is reported rather than dropped. The realistic cause is position, not
    /// translation: an Execute SQL or File System Task in PRE-LOAD position is hoisted into a flat
    /// <c>IReadOnlyList&lt;string&gt;</c>/action list that has nowhere to carry a condition, and a
    /// gated executable inside a ForEach loop body or a disabled subtree never becomes a step at
    /// all. Without this check such a package would generate code that runs the gated work
    /// unconditionally while reporting no gap -- exactly the failure class the disabled-executable
    /// and Script-Component-passthrough bugs both belonged to.
    /// </summary>
    private static void ReportUnappliedGuards(
        PackageSpec package, Dictionary<string, StepGuard> guards, HashSet<string> guardsApplied,
        List<GenerationGap> gaps)
    {
        var packageName = package.ObjectName ?? "package";
        foreach (var (refId, guard) in guards.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (guardsApplied.Contains(refId)) continue;
            var to = LeafName(refId);
            gaps.Add(new GenerationGap($"{packageName}.{to}.Constraint",
                $"'{to}' is gated by a conditional precedence constraint (`{guard.SsisExpression}`) that was " +
                "translated successfully, but it does not become a step the condition can be attached to -- it is " +
                "either hoisted into the flat pre-load list (which carries no condition), or inside a loop body or " +
                "skipped subtree. The condition is NOT applied, so this is reported rather than generated.",
                Kind: GapKind.ConditionalConstraint));
        }
    }

    /// <summary>
    /// A precedence constraint can be conditional: it fires only on a specific outcome
    /// (<c>DTS:Value</c> -- Success/Failure/Completion) and/or only when an expression is true
    /// (<c>DTS:EvalOp</c> + <c>DTS:Expression</c>). Found the same way the disabled-executable bug
    /// was: both attributes have always been extracted and read by nothing in this project.
    ///
    /// <para><b>Exactly one of the seven forms is translated, and which one is a measured
    /// conclusion, not a convenience.</b> A real dtexec run of the extractor's own
    /// <c>SyntheticCondConstraint.dtsx</c> probe (one node carrying all seven successor edge kinds,
    /// run twice with the predecessor forced to succeed and then to fail) measured:</para>
    /// <list type="bullet">
    /// <item><c>Value=Success</c> -- ran on success, skipped on failure. The unconditional default.</item>
    /// <item><c>Value=Failure</c> (1) -- skipped on success, RAN on failure.</item>
    /// <item><c>Value=Completion</c> (2) -- ran on both.</item>
    /// <item><c>EvalOp=Expression</c> (1) -- ran whenever the expression was true, on BOTH paths:
    ///   the outcome constraint really is ignored entirely.</item>
    /// <item><c>EvalOp=ExpressionAndConstraint</c> (3), constraint half Success -- ran only when the
    ///   predecessor succeeded AND the expression was true.</item>
    /// <item><c>EvalOp=ExpressionOrConstraint</c> (4) -- ran when either half held.</item>
    /// <item>and, critically: with the predecessor failing, the package still returned
    ///   <c>DTSER_FAILURE</c> (MaximumErrorCount reached) even though its Failure successor ran,
    ///   and the failing task's own committed work persisted.</item>
    /// </list>
    ///
    /// <para>Only <c>EvalOp=3</c> with the constraint half at Success never asks for work after a
    /// failure, so it is the only form <c>PackageRunner</c>'s single whole-package transaction can
    /// reproduce faithfully -- and it is the real evidenced case (RBC_Demo_ETL's
    /// <c>SCR_NotifyAndLogProgress</c> to <c>DFT_BuildSalesSummary</c>, gated on
    /// <c>@[User::RowsLoaded] &gt; 0</c>). Every other form stays a BLOCKING gap whose reason now
    /// names the measured behaviour rather than a general "not supported".</para>
    ///
    /// <para>Raw enum values are read from the real GAC enums (<c>DTSExecResult</c>,
    /// <c>DTSPrecedenceEvalOp</c>) by reflection rather than guessed -- they use different numbering
    /// bases, so "3" means different things depending on which attribute carries it. Note that
    /// <c>EvalOp=3</c> with the constraint half at Success persists as <c>DTS:EvalOp="3"</c> with NO
    /// <c>DTS:Value</c> at all (Success = 0 being the omitted schema default), confirmed from both
    /// the real package and the probe's own saved XML.</para>
    /// </summary>
    /// <returns>Guards keyed by the refId of the executable each one gates, and failure handlers
    /// keyed the same way -- a handler's refId must be excluded from the ordinary step walk.</returns>
    internal static ConditionalConstraints ResolveConditionalConstraints(
        PackageSpec package, List<GenerationGap> gaps)
    {
        var packageName = package.ObjectName ?? "package";
        var guards = new Dictionary<string, StepGuard>();
        var failureHandlers = new Dictionary<string, FailureHandlerPlan>();
        var variables = BuildGuardVariableTable(package);

        Resolve(package.PrecedenceConstraints);
        foreach (var container in EnumerateContainers(package.Executables))
            Resolve(container.PrecedenceConstraints);

        return new ConditionalConstraints(guards, failureHandlers);

        void Resolve(List<PrecedenceConstraintSpec> constraints)
        {
            foreach (var constraint in constraints)
            {
                // Absent means the schema default, which is the unconditional case for both:
                // DTSExecResult.Success = 0, DTSPrecedenceEvalOp.Constraint = 2.
                var outcomeIsSuccess = constraint.Value is null or "0";
                if (outcomeIsSuccess && constraint.EvalOp is null or "2") continue;

                var from = LeafName(constraint.From);
                var to = LeafName(constraint.To);
                var location = $"{packageName}.{from}-{to}.Constraint";

                // Value=Failure with no expression half: FAILURE-ONLY -- excluded from the ordinary
                // step walk entirely, since it never runs on the success path at all.
                // ResolveFailureHandler reports its own gap for any shape it will not take.
                if (constraint.Value == "1" && constraint.EvalOp is null or "2")
                {
                    var handler = ResolveFailureHandler(package, constraint, from, to, location, failureHandlers, gaps,
                        firesWhen: "only when the preceding executable FAILS (DTSExecResult.Failure)");
                    if (handler is not null) failureHandlers[constraint.To] = handler;
                    continue;
                }

                // Value=Completion, no expression: measured to fire on BOTH the success and the
                // failure path, unconditionally either way. Generated as an ORDINARY (unguarded) step
                // in its normal position for the success half -- reaching that line in program order
                // already means the predecessor succeeded, so no guard is needed there at all -- PLUS
                // a dual-position failure-handler counterpart for the failure half. See
                // ResolveFailureHandler's own doc comment for the shared safety scoping.
                if (constraint.Value == "2" && constraint.EvalOp is null or "2")
                {
                    var handler = ResolveFailureHandler(package, constraint, from, to, location, failureHandlers, gaps,
                        firesWhen: "on completion, pass or fail (DTSExecResult.Completion)", dualPosition: true);
                    if (handler is not null) failureHandlers[constraint.To] = handler;
                    continue;
                }

                // EvalOp=Expression (1): the outcome constraint is measured to be IGNORED entirely --
                // the SAME translated expression gates both the success-path step and the
                // failure-path handler, independent of what the predecessor actually did.
                if (constraint.EvalOp == "1")
                {
                    if (guards.ContainsKey(constraint.To))
                    {
                        gaps.Add(new GenerationGap(location,
                            $"'{to}' is gated by more than one conditional precedence constraint; combining them " +
                            "needs DTS:LogicalAnd's own AND/OR semantics, which is not evidenced anywhere and is " +
                            "not guessed at.",
                            Kind: GapKind.ConditionalConstraint));
                        continue;
                    }

                    var exprOnly = TranslateGuardExpression(constraint.Expression, variables);
                    if (exprOnly is GuardOk exprOnlyOk)
                    {
                        var guard = new StepGuard(constraint.Expression ?? "", exprOnlyOk.CSharpPredicate, exprOnlyOk.Seeds);
                        var rejected = new List<GenerationGap>();
                        var handler = ResolveFailureHandler(package, constraint, from, to, location, failureHandlers, rejected,
                            firesWhen: $"whenever its expression is true (`{constraint.Expression}`), regardless of " +
                                       "the preceding executable's outcome",
                            dualPosition: true, failureGuard: guard);
                        if (handler is not null)
                        {
                            guards[constraint.To] = guard;
                            failureHandlers[constraint.To] = handler;
                        }
                        else
                        {
                            // The failure-path counterpart needs a terminal single Execute SQL Task, which
                            // this target is not. The success path (predecessor passed AND expression true)
                            // is the case that matters: apply the guard there, and say plainly what differs.
                            guards[constraint.To] = guard;
                            gaps.Add(new GenerationGap(location,
                                $"the precedence constraint '{from}' to '{to}' is expression-only (`{constraint.Expression}`): SSIS runs '{to}' " +
                                $"whenever the expression is true, EVEN IF '{from}' failed. Generated code runs it only when '{from}' succeeded " +
                                "and the expression is true; a failure of the predecessor aborts the package instead (this rewrite's whole-package rollback).",
                                IsBlocking: false, Kind: GapKind.ConditionalConstraint));
                        }
                        continue;
                    }

                    gaps.Add(new GenerationGap(location,
                        $"the precedence constraint '{from}' to '{to}' fires whenever its expression is true " +
                        $"(`{constraint.Expression}`), regardless of outcome, but that expression " +
                        $"{((GuardNotTranslatable)exprOnly).Reason}.",
                        Kind: GapKind.ConditionalConstraint));
                    continue;
                }

                // EvalOp=ExpressionOrConstraint (4), scoped to the ONE evidenced Value: Failure OR
                // expression. Measured (SyntheticCondConstraint.dtsx, Value=Failure/expr=false):
                // success path -> the Failure half is false, so the whole thing reduces to the
                // expression alone; failure path -> the Failure half is true, so the OR is
                // unconditionally true regardless of the expression. Any OTHER Value combined with
                // EvalOp=4 (Completion OR expr, Success OR expr) is unevidenced and stays a gap,
                // falling through to UnsupportedFormReason below.
                if (constraint.EvalOp == "4" && constraint.Value == "1")
                {
                    if (guards.ContainsKey(constraint.To))
                    {
                        gaps.Add(new GenerationGap(location,
                            $"'{to}' is gated by more than one conditional precedence constraint; combining them " +
                            "needs DTS:LogicalAnd's own AND/OR semantics, which is not evidenced anywhere and is " +
                            "not guessed at.",
                            Kind: GapKind.ConditionalConstraint));
                        continue;
                    }

                    var orExpr = TranslateGuardExpression(constraint.Expression, variables);
                    if (orExpr is GuardOk orExprOk)
                    {
                        var successGuard = new StepGuard(constraint.Expression ?? "", orExprOk.CSharpPredicate, orExprOk.Seeds);
                        var handler = ResolveFailureHandler(package, constraint, from, to, location, failureHandlers, gaps,
                            firesWhen: $"when the preceding executable fails OR its expression is true " +
                                       $"(`{constraint.Expression}`)",
                            dualPosition: true, failureGuard: null); // the OR's Failure half is unconditionally true
                        if (handler is not null)
                        {
                            guards[constraint.To] = successGuard;
                            failureHandlers[constraint.To] = handler;
                        }
                        continue;
                    }

                    gaps.Add(new GenerationGap(location,
                        $"the precedence constraint '{from}' to '{to}' fires when the preceding executable fails OR " +
                        $"its expression is true (`{constraint.Expression}`), but that expression " +
                        $"{((GuardNotTranslatable)orExpr).Reason}.",
                        Kind: GapKind.ConditionalConstraint));
                    continue;
                }

                if (constraint.EvalOp != "3" || !outcomeIsSuccess)
                {
                    gaps.Add(new GenerationGap(location, UnsupportedFormReason(from, to, constraint),
                        Kind: GapKind.ConditionalConstraint));
                    continue;
                }

                // Two conditional edges into one executable would need DTS:LogicalAnd's own AND/OR
                // combination semantics, which nothing evidenced exercises and which is not guessed at.
                if (guards.ContainsKey(constraint.To))
                {
                    gaps.Add(new GenerationGap(location,
                        $"'{to}' is gated by more than one conditional precedence constraint; combining them needs " +
                        "DTS:LogicalAnd's own AND/OR semantics, which is not evidenced anywhere and is not guessed at.",
                        Kind: GapKind.ConditionalConstraint));
                    continue;
                }

                var translated = TranslateGuardExpression(constraint.Expression, variables);
                if (translated is GuardOk ok)
                {
                    guards[constraint.To] = new StepGuard(constraint.Expression ?? "", ok.CSharpPredicate, ok.Seeds);
                    continue;
                }

                gaps.Add(new GenerationGap(location,
                    $"the precedence constraint '{from}' to '{to}' fires only when the preceding executable succeeds " +
                    $"AND its expression is true (`{constraint.Expression}`), but that expression " +
                    $"{((GuardNotTranslatable)translated).Reason}.",
                    Kind: GapKind.ConditionalConstraint));
            }
        }
    }

    /// <summary>
    /// A precedence constraint whose failure-path successor runs after the rollback -- see
    /// <c>Etl.Core</c>'s <c>FailureHandlerAction</c>. A FAILURE-ONLY constraint (<paramref
    /// name="dualPosition"/> false, the default) is keyed out of the ordinary step walk entirely:
    /// the same task must NOT also become a step, or it would run on every successful run too. A
    /// DUAL-POSITION constraint (Completion/Expression-only/Failure-OR-expression, measured to fire
    /// on both paths) leaves the task in the ordinary step walk as well -- see
    /// <see cref="FailureHandlerPlan"/>'s own doc comment for why that is safe and how
    /// <c>ProgramEmitter</c> avoids running it twice.
    /// </summary>
    private static FailureHandlerPlan? ResolveFailureHandler(
        PackageSpec package, PrecedenceConstraintSpec constraint, string from, string to, string location,
        Dictionary<string, FailureHandlerPlan> alreadyResolved, List<GenerationGap> gaps,
        string firesWhen, bool dualPosition = false, StepGuard? failureGuard = null)
    {
        void Reject(string why)
        {
            gaps.Add(new GenerationGap(location,
                $"the precedence constraint '{from}' to '{to}' fires {firesWhen}, which needs a failure-handler " +
                $"position -- but {why}. Not guessed at.",
                Kind: GapKind.ConditionalConstraint));
        }

        if (alreadyResolved.ContainsKey(constraint.To))
        {
            Reject($"'{to}' is already the target of another Failure constraint");
            return null;
        }

        var executable = EnumerateAllExecutables(package.Executables)
            .FirstOrDefault(e => e.RefId == constraint.To);

        if (executable is null)
        {
            Reject($"'{to}' could not be resolved to an executable in this package");
            return null;
        }

        if (executable.Disabled == true)
        {
            Reject($"'{to}' is disabled, so it would never have run at all");
            return null;
        }

        // The one evidenced handler shape: a single Execute SQL Task (RBC_Demo_ETL's own
        // SQL_LogLoadFailure, whose author even documented it as "Runs only when DFT_LoadCustomers
        // fails"). A Data Flow Task or container here would need a whole second execution position
        // with its own connection and sinks, which nothing real asks for.
        if (executable.ExecuteSqlTask is not { SqlStatementSource: { Length: > 0 } sql })
        {
            Reject($"'{to}' is a {executable.ExecutableType ?? "container"} rather than an Execute SQL Task with " +
                   "a statement; only a single SQL statement is generated in the failure-handler position");
            return null;
        }

        // Every incoming edge must be THIS one. A task also reachable on the success path is not a
        // handler at all -- excluding it from the step walk would silently drop work SSIS runs.
        var allConstraints = AllPrecedenceConstraints(package).ToList();
        var incoming = allConstraints.Where(c => c.To == constraint.To).ToList();
        if (incoming.Count != 1)
        {
            Reject($"'{to}' has {incoming.Count} incoming precedence constraints, so it is also reachable other " +
                   "than on failure");
            return null;
        }

        // And it must be terminal. A successor of a handler would itself only ever run on the
        // failure path, and chaining is not modelled.
        if (allConstraints.Any(c => c.From == constraint.To))
        {
            Reject($"'{to}' has its own successors, and a chain of failure-path work is not modelled");
            return null;
        }

        return new FailureHandlerPlan(executable.ObjectName ?? to, sql, constraint.To,
            Guard: failureGuard, IsDualPosition: dualPosition);
    }

    /// <summary>
    /// A package-root <c>OnError</c> event handler translated into the SAME
    /// <see cref="FailureHandlerAction"/> position a Failure precedence constraint already uses --
    /// a generated <c>Program.cs</c>'s own catch block already runs every FAILURE-ONLY entry
    /// unconditionally on ANY exception, which turns out not to be a coincidence: under the
    /// precondition checked below,
    /// "the package as a whole fails" and "some task raised OnError" are the SAME event.
    ///
    /// <para><b>Measured via a real dtexec probe first, not assumed</b> (SyntheticEventHandlerProbe,
    /// built specifically to answer this before writing any of this method): OnError fires ONCE PER
    /// FAILING TASK, not once per run -- raising the package's own MaximumErrorCount let two
    /// independent failures both happen and the handler ran twice (2 rows logged). It also
    /// propagates from a child container that declares no handler of its own up to the nearest
    /// ancestor that does (a Sequence Container's own failure, with no handler on the Sequence
    /// itself, fired the PACKAGE-level handler). And reflecting the live object model directly
    /// confirmed <c>MaximumErrorCount</c> defaults to exactly 1 on a Package, a Sequence, AND a
    /// plain Task alike, with <c>FailParentOnFailure</c>/<c>FailPackageOnFailure</c> both defaulting
    /// to false -- so a failing task's own container hits its OWN threshold and becomes Failure,
    /// but that does NOT automatically fail an ancestor (the probe's own package returned
    /// DTSER_SUCCESS despite two real task failures underneath it, precisely because nothing raised
    /// either container's MaximumErrorCount past 1... except in that probe, the PACKAGE's own count
    /// was deliberately raised to 10 to let both branches run, which is exactly the condition that
    /// makes the "runs once" assumption unsafe).</para>
    ///
    /// <para><b>The precondition this rests on:</b> at the schema default of 1, the FIRST failure
    /// anywhere in the tree immediately exhausts its own container's threshold -- and because this
    /// rewrite's own <c>PackageRunner</c> already aborts the WHOLE run the instant any ONE step
    /// throws, "some task failed" and "the whole package failed" collapse into the same event here
    /// too, with no possibility of a second, independent failure ever occurring. So translation is
    /// safe ONLY when every container in the tree (package included) leaves MaximumErrorCount at
    /// that default; anywhere it is raised, a task could fail while the package still overall
    /// succeeds -- a state this rewrite's all-or-nothing step loop cannot represent -- and that is
    /// reported as a gap rather than guessed.</para>
    ///
    /// <para>Scoping to the package root is not a special case under that same precondition: with
    /// every threshold at 1, a handler on some deeper container could only ever fire if nothing
    /// above it also failed on the same run, which is precisely the case the whole-package-abort
    /// model already treats as "the run succeeded" -- so a non-root handler is a genuinely
    /// different, unevidenced shape, not a generalization of this one, and stays a reported gap.</para>
    /// </summary>
    private static FailureHandlerPlan? ResolveErrorEventHandler(
        PackageSpec package, List<GenerationGap> gaps, out HashSet<string> claimedRefIds)
    {
        claimedRefIds = [];
        var packageName = package.ObjectName ?? "package";
        var location = $"{packageName}.EventHandlers[OnError]";

        var live = package.ExecutionSemantics?.DisableEventHandlers == true
            ? []
            : package.EventHandlers
                .Where(h => string.Equals(h.EventName, "OnError", StringComparison.OrdinalIgnoreCase))
                .Where(h => h.Disabled != true)
                .ToList();
        if (live.Count == 0) return null;

        // Claimed the moment a live package-root OnError handler exists to examine, regardless of
        // outcome -- Reject already adds this method's own, more precise gap for the SAME
        // location, so ReportEventHandlers must not also add its generic one right behind it.
        claimedRefIds = [.. live.Select(h => h.RefId)];

        void Reject(string why) => gaps.Add(new GenerationGap(location,
            $"OnError event handler on '{packageName}' would be generated as a failure handler, but {why}. " +
            "Not guessed at.",
            Kind: GapKind.ConditionalConstraint));

        if (live.Count > 1)
        {
            Reject($"'{packageName}' declares {live.Count} live OnError handlers at the package root, and only " +
                   "one is evidenced; combining more than one is not guessed at");
            return null;
        }

        // The precondition: MaximumErrorCount left at the schema default (absent, or ==1)
        // everywhere in the tree -- see doc comment above.
        var badMec = EnumerateAllExecutables(package.Executables)
            .FirstOrDefault(e => e.MaximumErrorCount is not null and not 1);
        if (badMec is not null)
        {
            Reject($"'{badMec.ObjectName ?? badMec.RefId}' sets MaximumErrorCount={badMec.MaximumErrorCount} " +
                   "(the default is 1) -- a task could then fail while the package as a whole still succeeds, " +
                   "which this generator's single whole-package transaction cannot represent");
            return null;
        }
        if (package.ExecutionSemantics?.MaximumErrorCount is not null and not 1)
        {
            Reject($"'{packageName}' itself sets MaximumErrorCount={package.ExecutionSemantics!.MaximumErrorCount} " +
                   "(the default is 1) -- a task could then fail while the package as a whole still succeeds, " +
                   "which this generator's single whole-package transaction cannot represent");
            return null;
        }

        var handler = live[0];
        var liveChildren = handler.Children.Where(c => c.Disabled != true).ToList();
        if (liveChildren.Count == 0) return null; // declares nothing that runs -- silent, matching ReportEventHandlers
        if (liveChildren.Count != 1)
        {
            Reject($"it contains {liveChildren.Count} live executable(s); only a single one is generated");
            return null;
        }

        var executable = liveChildren[0];
        if (executable.ExecuteSqlTask is not { SqlStatementSource: { Length: > 0 } sql })
        {
            Reject($"its one child is a {executable.ExecutableType ?? "container"} rather than an Execute SQL " +
                   "Task with a statement; only a single SQL statement is generated in the failure-handler position");
            return null;
        }

        return new FailureHandlerPlan(executable.ObjectName ?? executable.RefId, sql, handler.RefId);
    }

    /// <summary>Every precedence constraint in the package, at any container depth.</summary>
    private static IEnumerable<PrecedenceConstraintSpec> AllPrecedenceConstraints(PackageSpec package) =>
        package.PrecedenceConstraints.Concat(
            EnumerateContainers(package.Executables).SelectMany(c => c.PrecedenceConstraints));

    /// <summary>Every executable in the tree, at any depth -- a Failure constraint's target may sit
    /// inside a Sequence Container while the constraint itself is declared there too.</summary>
    private static IEnumerable<ExecutableSpec> EnumerateAllExecutables(List<ExecutableSpec> children)
    {
        foreach (var child in children)
        {
            yield return child;
            foreach (var descendant in EnumerateAllExecutables(child.Children))
                yield return descendant;
        }
    }

    /// <summary>The fallback reason for whichever forms remain genuinely unsupported once Failure
    /// (handler-only), Completion, Expression-only, and Failure-OR-expression are all generated
    /// above -- reached only for a Value/EvalOp combination none of those cover, e.g. EvalOp=4
    /// (ExpressionOrConstraint) paired with anything other than Value=Failure, which is the only
    /// combination measured (SyntheticCondConstraint.dtsx). Not guessed at for the untested
    /// combinations: an OR's other half could plausibly need a different dual-position shape (e.g.
    /// Completion OR expression fires unconditionally regardless of the expression, the same way
    /// Completion alone does -- but that has not been measured, so it is not assumed here).</summary>
    private static string UnsupportedFormReason(string from, string to, PrecedenceConstraintSpec constraint)
    {
        var head = $"the precedence constraint '{from}' to '{to}' fires ";
        const string Tail =
            " Measured against real SSIS (dtexec, SyntheticCondConstraint.dtsx). Failure, Completion, " +
            "Expression-only, and Failure-OR-expression are all generated (the last three as an ordinary step " +
            "AND a failure-handler counterpart); this exact Value/EvalOp combination is not evidenced and is not " +
            "guessed at.";

        return constraint switch
        {
            { EvalOp: "4" } =>
                head + $"when DTS:Value={constraint.Value ?? "(absent)"} holds OR its expression is true " +
                $"(`{constraint.Expression}`) -- only Value=Failure paired with EvalOp=4 is generated." + Tail,
            _ =>
                head + $"conditionally on DTS:Value={constraint.Value ?? "(absent)"}/DTS:EvalOp=" +
                $"{constraint.EvalOp ?? "(absent)"} with expression `{constraint.Expression}`." + Tail,
        };
    }

    private abstract record GuardTranslation;
    private sealed record GuardOk(string CSharpPredicate, IReadOnlyList<PackageVariableSeed> Seeds) : GuardTranslation;
    private sealed record GuardNotTranslatable(string Reason) : GuardTranslation;

    /// <summary>
    /// Translates a constraint expression into a C# predicate that reads the top-level
    /// <c>packageVariables</c> local directly.
    ///
    /// <para><b>Reuses <see cref="ExpressionTranslator.TranslateCondition"/> rather than adding a
    /// third translator</b> -- unlike <see cref="ForEachLoopEmitter"/>, which genuinely could not
    /// (its expression is a STRING-building one with no boolean surface at all). The whole
    /// comparison surface needed here (ordinal <c>==</c>/<c>!=</c> versus culture-aware
    /// <c>&lt;</c>/<c>&gt;</c>, numeric-versus-string operand dispatch, and
    /// <c>&amp;&amp;</c>/<c>||</c>/<c>!</c>) is already oracle-verified against measured SSIS
    /// behaviour, and re-deriving it for variables would be a second copy of semantics that must
    /// not drift. The only difference is what a <c>Reference</c> resolves to: a package VARIABLE
    /// lookup instead of a pipeline buffer column.</para>
    ///
    /// <para>A translation that reaches for an <c>SsisFn.*</c> helper or a null test is refused
    /// rather than emitted. Neither is evidenced in any real constraint expression, and emitting
    /// either would need wiring this round does not do: an <c>SsisFn</c> call needs
    /// <c>SsisFnEmitter</c> to emit that helper and <c>Program.cs</c> to carry the using -- exactly
    /// the latent half-wired hazard that bit <c>RouterEmitter</c> once already -- and a null test
    /// cannot compile against a non-nullable <c>Get&lt;T&gt;</c> result.</para>
    /// </summary>
    private static GuardTranslation TranslateGuardExpression(
        string? expression, IReadOnlyDictionary<string, GuardVariable> variables)
    {
        if (string.IsNullOrWhiteSpace(expression)) return new GuardNotTranslatable("is empty");

        ExprNode root;
        try
        {
            root = Parser.Parse(expression);
        }
        catch (Exception ex)
        {
            return new GuardNotTranslatable($"could not be parsed ({ex.Message})");
        }

        var references = variables.ToDictionary(
            kv => kv.Key,
            kv => new ColumnReference(GuardVariableAccess(kv.Key, kv.Value), kv.Value.Type));

        var translated = ExpressionTranslator.TranslateCondition(root, references);
        if (translated is not TranslatedOk ok)
            return new GuardNotTranslatable(((NotTranslatable)translated).Reason);

        if (ok.CSharpExpression.Contains("SsisFn.") || ok.CSharpExpression.Contains(" is null"))
            return new GuardNotTranslatable(
                "needs an SsisFn helper or a null test, neither of which is wired up for a constraint expression");

        var used = variables
            .Where(kv => ok.CSharpExpression.Contains(GuardVariableAccess(kv.Key, kv.Value), StringComparison.Ordinal))
            .Select(kv => new PackageVariableSeed(kv.Key, kv.Value.ClrTypeName, kv.Value.CSharpLiteral))
            .OrderBy(s => s.SsisName, StringComparer.Ordinal)
            .ToList();

        return new GuardOk(ok.CSharpExpression, used);
    }

    /// <summary>How a guard reads one variable, directly against the top-level <c>packageVariables</c>
    /// local every generated Program.cs declares (see <c>ProgramEmitter</c>) -- there is no lambda
    /// wrapping the predicate any more (a guarded step becomes a real <c>if</c>/<c>else</c> in the
    /// flat script, not a <c>ConditionalStep</c> decorator), so the predicate text can reference the
    /// variable directly rather than through a parameter.</summary>
    private static string GuardVariableAccess(string ssisName, GuardVariable variable) =>
        // GetRequired, not Get: a guard decides whether a step RUNS, so a variable that is
        // missing or holds a different type must fail loudly rather than fall back to default(T)
        // and silently pick a branch -- e.g. a guard reading int against a value some ported
        // Script Task stored as long would have seen 0 and skipped the step, reporting success.
        // See PackageVariables.GetRequired.
        $"packageVariables.GetRequired<{variable.ClrTypeName}>(\"{ssisName}\")";

    private sealed record GuardVariable(SsisType Type, string ClrTypeName, string CSharpLiteral);

    /// <summary>A package <c>User::</c> variable's expression type and CLR type, as a Derived Column
    /// reads it through <c>ctx.Variables</c>. Same mapping table a guard uses.</summary>
    public readonly record struct PackageVariableType(SsisType Type, string ClrTypeName, string CSharpLiteral);

    internal static Dictionary<string, PackageVariableType> BuildPackageVariableTypes(PackageSpec package) =>
        BuildGuardVariableTable(package).ToDictionary(kv => kv.Key, kv => new PackageVariableType(kv.Value.Type, kv.Value.ClrTypeName, kv.Value.CSharpLiteral), StringComparer.Ordinal);

    private static readonly System.Text.RegularExpressions.Regex DerivedColumnVariableRef =
        new(@"@\[(User::[^\]]+)\]", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Every <c>@[User::X]</c> named by a Derived Column output expression anywhere in the
    /// package, so each can be seeded with its design-time default before any row is read.</summary>
    private static IEnumerable<string> CollectDerivedColumnVariableRefs(IEnumerable<ExecutableSpec> executables)
    {
        foreach (var exe in executables)
        {
            foreach (var child in CollectDerivedColumnVariableRefs(exe.Children)) yield return child;
            if (exe.Disabled == true) continue;
            var pipeline = exe.DataFlowTask?.Pipeline;
            if (pipeline is null) continue;
            foreach (var column in pipeline.Components.SelectMany(c => c.Outputs).SelectMany(o => o.Columns))
            {
                var text = column.FriendlyExpression ?? column.Expression;
                if (text is null) continue;
                foreach (System.Text.RegularExpressions.Match m in DerivedColumnVariableRef.Matches(text))
                    yield return m.Groups[1].Value;
            }
        }
    }

    /// <summary>
    /// Every package-scoped <c>User::</c> variable a guard could reference, keyed by the qualified
    /// name the expression parser produces for <c>@[User::X]</c>. A variable whose declared variant
    /// type has no unambiguous mapping is simply absent, so a guard referencing it degrades to a
    /// named gap through the ordinary unresolved-reference path rather than a guessed type.
    /// </summary>
    private static Dictionary<string, GuardVariable> BuildGuardVariableTable(PackageSpec package)
    {
        var table = new Dictionary<string, GuardVariable>(StringComparer.Ordinal);
        foreach (var variable in package.Variables)
        {
            if (variable.Namespace != "User") continue;
            var mapped = MapVariantType(variable.DeclaredDataTypeName, variable.Value);
            if (mapped is not null) table[$"{variable.Namespace}::{variable.ObjectName}"] = mapped;
        }
        return table;
    }

    /// <summary>
    /// A variable's declared variant type (<c>DTS:VariableValue/@DataType</c>, already resolved to a
    /// name by <c>SsisTypeCodeMaps.VariantDeclaredTypeName</c>) mapped to the CLR type
    /// <c>PackageVariables.Get&lt;T&gt;</c> is called with, the expression type the shared condition
    /// translator dispatches on, and a C# literal for the design-time default.
    ///
    /// <b>"DateTime" (VT_DATE, code 7) added 2026-09-17, Phase 6 of the unsupported-component-types
    /// plan</b> -- the real evidenced need, closing the ONLY reason DailyETLMain.dtsx's own "Trim
    /// Any Milliseconds" Expression Task (<c>@[User::TargetETLCutoffTime] = DATEADD("Millisecond",
    /// 0 - DATEPART("Millisecond", @[User::TargetETLCutoffTime]), @[User::TargetETLCutoffTime])</c>)
    /// couldn't translate even once DATEADD/DATEPART/'-' themselves supported "Millisecond": the
    /// variable it reads and writes has no resolvable declared type without this case. The design-
    /// time default's own round-trip format concern this type's own doc comment used to cite is
    /// resolved by round-tripping through DateTime's own "o" (round-trip) format string, which
    /// needs no locale/culture decision at all -- every other type here (Int16/Int32/Int64/String/
    /// Boolean) still has an unambiguous literal form, unchanged.
    /// </summary>
    private static GuardVariable? MapVariantType(string? declaredTypeName, string? designTimeValue) =>
        declaredTypeName switch
        {
            "Int16" => IntegralGuard(SsisType.I2, "short", designTimeValue),
            "Int32" => IntegralGuard(SsisType.I4, "int", designTimeValue),
            "Int64" => IntegralGuard(SsisType.I8, "long", designTimeValue),
            "String" => new GuardVariable(SsisType.WStr, "string",
                ProgramEmitter.CSharpStringLiteral(designTimeValue ?? "")),
            "Boolean" => new GuardVariable(SsisType.Bool, "bool", BooleanLiteral(designTimeValue)),
            "DateTime" => DateTimeGuard(designTimeValue),
            _ => null,
        };

    /// <summary>
    /// SSIS persists a Boolean variable's design-time default as the string "True"/"False" in
    /// SOME contexts, but as the raw OLE Automation VARIANT_BOOL numeral (<c>-1</c> for true,
    /// <c>0</c> for false) in others -- confirmed real, not assumed, from a checked-in fixture
    /// (<c>Package_Advanced.dtsx</c>'s own <c>DTS:VariableValue</c> for a Boolean variable is
    /// literally <c>-1</c>). Before this, only the literal string "True" (case-insensitive) was
    /// ever recognized as true, so a "-1"-persisted variable silently guarded as false.
    /// </summary>
    private static string BooleanLiteral(string? designTimeValue) =>
        designTimeValue is "-1" or "1" || string.Equals(designTimeValue, "True", StringComparison.OrdinalIgnoreCase)
            ? "true"
            : "false";

    /// <summary>
    /// Parses per the variable's own CLR width rather than always through <c>long.TryParse</c> --
    /// the earlier version accepted any value that fits in a <c>long</c> regardless of whether
    /// the variable is actually declared <c>Int16</c>/<c>Int32</c>, so a design-time default that
    /// overflows the real declared type (e.g. 40000 for an Int16) would still emit a literal that
    /// doesn't compile against the narrower type. A value that genuinely doesn't fit degrades to
    /// the existing "no resolvable declared type" gap path (returning null) rather than being
    /// guessed at or silently truncated.
    /// </summary>
    private static GuardVariable? IntegralGuard(SsisType type, string clrTypeName, string? designTimeValue) =>
        clrTypeName switch
        {
            "short" => short.TryParse(designTimeValue, out var s) ? new GuardVariable(type, clrTypeName, $"{s}") : null,
            "int" => int.TryParse(designTimeValue, out var i) ? new GuardVariable(type, clrTypeName, $"{i}") : null,
            "long" => long.TryParse(designTimeValue, out var l) ? new GuardVariable(type, clrTypeName, $"{l}L") : null,
            _ => null,
        };

    private static GuardVariable? DateTimeGuard(string? designTimeValue) =>
        DateTime.TryParse(designTimeValue, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var parsed)
            ? new GuardVariable(SsisType.DbTimeStamp, "DateTime",
                $"DateTime.Parse({ProgramEmitter.CSharpStringLiteral(parsed.ToString("o", System.Globalization.CultureInfo.InvariantCulture))}, System.Globalization.CultureInfo.InvariantCulture)")
            : null;

    /// <summary>"Package\DFT_LoadCustomers" -> "DFT_LoadCustomers". A constraint's From/To are
    /// package-qualified refId paths; only the leaf reads usefully in a gap message.</summary>
    private static string LeafName(string refIdPath)
    {
        var slash = refIdPath.LastIndexOf('\\');
        return slash >= 0 && slash < refIdPath.Length - 1 ? refIdPath[(slash + 1)..] : refIdPath;
    }

    /// <summary>Every executable that owns children, at any depth -- the containers whose own
    /// <see cref="ExecutableSpec.Dag"/> describes a separate ordering problem from its parent's.</summary>
    /// <summary>
    /// Reports every <c>DTS:EventHandler</c> that actually contains work.
    ///
    /// <para>Event handlers were extracted all along -- <c>PackageSpec.EventHandlers</c> and
    /// <c>ExecutableSpec.EventHandlers</c> -- and <b>nothing in Ssis.Extract.Codegen referenced
    /// them at all</b> (grep-confirmed: zero hits before the 2026-09-02 gap audit). So a package
    /// with an OnError handler generated as though it had none, silently, and still reported as
    /// generatable. Exactly the same bug shape as codegen ignoring
    /// <c>ExecutableSpec.Disabled</c>, and equally live: the third-party
    /// Package_Advanced.dtsx has an OnError handler containing an Execute SQL Task
    /// (<c>SQL_LogOnError</c>), so real SSIS writes a log row on any error and the generated job
    /// does not.</para>
    ///
    /// <para><b>Superseded in part 2026-09-03.</b> This method used to say the OnError-vs-Failure-
    /// handler equivalence had not been measured, and that it was deliberately never translated.
    /// It has now been measured (a real dtexec probe, <c>SyntheticEventHandlerProbe.dtsx</c>) and
    /// the one real evidenced shape -- a package-root OnError handler with a single Execute SQL
    /// Task, under the schema-default MaximumErrorCount everywhere -- IS translated, by
    /// <see cref="ResolveErrorEventHandler"/>, into the exact same <c>FailureHandlerAction</c>
    /// position. This method now only reports what that one does not attempt: a non-root owner, a
    /// non-OnError event, more than one live handler, or (the measured reason a general "any event
    /// handler" translation is NOT safe) a MaximumErrorCount raised anywhere in the tree, which is
    /// what actually lets OnError fire more than once in a single run.</para>
    ///
    /// <para>A handler holding no executables (only the stock <c>Propagate</c> variable, which is
    /// what SSDT creates the moment you click into the handler tab) runs nothing, so it is not
    /// reported at all -- reporting it would be the noise that trains people to ignore gaps. One
    /// that is disabled, or whose owner sets <c>DisableEventHandlers</c>, is reported as a
    /// non-blocking advisory instead: it declares work, but SSIS does not run it either.</para>
    /// </summary>
    /// <summary>P2.2 (D2): WholePackage if the package or any executable at any depth declares
    /// TransactionOption Required (SSIS stores it as "2"; the name is accepted too), otherwise PerTask.
    /// A nested Required executable under a non-Required package gets a non-blocking advisory, since
    /// running the whole package in one transaction is stronger than SSIS's container-scoped one.</summary>
    private static PackageTransactionMode ResolveTransactionMode(PackageSpec package, List<GenerationGap> gaps)
    {
        // P2.2b: the PerTask -> WholePackage demotion for a rerun-unsafe package is applied by Plan()
        // (see RerunSafety.Analyze). The mode below is the P2.2 answer only.
        if (IsRequiredTransaction(package.ExecutionSemantics.TransactionOption))
            return PackageTransactionMode.WholePackage;

        var requiredExecutables = EnumerateAllExecutables(package.Executables)
            .Where(e => IsRequiredTransaction(e.TransactionOption))
            .OrderBy(e => e.RefId, StringComparer.Ordinal)
            .ToList();
        foreach (var executable in requiredExecutables)
            gaps.Add(new GenerationGap($"{package.ObjectName}.TransactionMode",
                $"'{executable.ObjectName ?? executable.RefId}' requires a transaction; the whole package runs in one transaction (stronger than SSIS's container-scoped transaction)",
                IsBlocking: false));

        return requiredExecutables.Count > 0 ? PackageTransactionMode.WholePackage : PackageTransactionMode.PerTask;
    }

    private static bool IsRequiredTransaction(string? transactionOption) =>
        transactionOption == "2" || string.Equals(transactionOption, "Required", StringComparison.OrdinalIgnoreCase);

    private static void ReportEventHandlers(PackageSpec package, List<GenerationGap> gaps, HashSet<string> claimedRefIds)
    {
        var owners = new List<(string Owner, bool HandlersDisabled, List<EventHandlerSpec> Handlers)>
        {
            (package.ObjectName, package.ExecutionSemantics?.DisableEventHandlers == true, package.EventHandlers),
        };
        foreach (var executable in EnumerateContainers(package.Executables))
            owners.Add((executable.ObjectName ?? executable.RefId, false, executable.EventHandlers));

        foreach (var (owner, handlersDisabled, handlers) in owners)
        {
            foreach (var handler in handlers)
            {
                if (claimedRefIds.Contains(handler.RefId)) continue; // ResolveErrorEventHandler already reported (or resolved) this one

                var live = handler.Children.Where(c => c.Disabled != true).ToList();
                if (live.Count == 0) continue; // declares nothing that runs

                var what = string.Join(", ", live.Select(c => $"'{c.ObjectName ?? c.RefId}' ({c.ExecutableType})"));
                var location = $"{owner}.EventHandlers[{handler.EventName}]";

                if (handlersDisabled || handler.Disabled == true)
                {
                    gaps.Add(new GenerationGap(location,
                        $"{handler.EventName} event handler on '{owner}' contains {what}, but it is disabled -- SSIS does not run it either, so generated code omitting it matches. Reported only so the difference between the package and the generated job is never silent.",
                        IsBlocking: false));
                    continue;
                }

                // A live package-root OnError handler is claimed by ResolveErrorEventHandler and
                // never reaches this line (see claimedRefIds above) -- so getting here means this
                // handler is a different, unevidenced shape: a non-root owner, or an event other
                // than OnError. Neither is guessed at.
                gaps.Add(new GenerationGap(location,
                    $"{handler.EventName} event handler on '{owner}' contains {what} -- SSIS runs this when that event fires and generated code does not run it at all. Only a package-root OnError handler with a single Execute SQL Task is translated (see ResolveErrorEventHandler); this is a different, unevidenced shape."));
            }
        }
    }

    private static IEnumerable<ExecutableSpec> EnumerateContainers(List<ExecutableSpec> executables)
    {
        foreach (var executable in executables)
        {
            if (executable.Children.Count == 0) continue;
            // A disabled container ran nothing at all, so neither it nor anything nested inside
            // it describes an ordering problem the generated code has to answer for.
            if (executable.Disabled == true) continue;
            yield return executable;
            foreach (var nested in EnumerateContainers(executable.Children))
                yield return nested;
        }
    }

    /// <summary>
    /// One non-blocking advisory per skipped executable. Skipping is CORRECT -- it is what SSIS
    /// itself did -- so this is not a gap in the "we could not translate this" sense and gets no
    /// work packet. It exists because silence about a real difference between the .dtsx and the
    /// generated output is this tool's own recurring failure mode: a reader comparing the two
    /// would otherwise find a task in the package with no counterpart anywhere in the code and
    /// have no way to tell whether it was handled deliberately or dropped by a bug.
    /// </summary>
    private static void ReportDisabledSkip(ExecutableSpec executable, List<GenerationGap> gaps)
    {
        var name = executable.ObjectName ?? executable.RefId;
        var children = executable.Children.Count > 0
            ? $" and its {executable.Children.Count} child executable(s)"
            : "";
        gaps.Add(new GenerationGap($"{name}.Disabled",
            $"'{name}' ({executable.ExecutableType}) is disabled in the package, so it{children} " +
            "generated nothing -- matching SSIS, which skips a disabled executable while still " +
            "running everything ordered after it. Nothing to do; re-enable it in the .dtsx and " +
            "regenerate if it was disabled by accident.",
            IsBlocking: false));
    }

    /// <summary>
    /// Which independent, weakly-connected branch each of this container's own children belongs
    /// to -- built for the generated Program.cs's own "// Flow N:" headings (plan: "Make generated
    /// Program.cs a flat, readable script"), so a package whose control flow genuinely has several
    /// unrelated branches (the real client package MFDBUpdate.dtsx: four independent columns of
    /// Create-temp-table -> load -> load -> UpdateDates) reads that way in the emitted file instead
    /// of collapsing into one undifferentiated list.
    ///
    /// <c>ParallelLevels</c> cannot be reused for this -- it is the TRANSPOSE of what's needed: for
    /// a 4-branch package, level 0 holds all four branches' own first steps, so grouping by level
    /// would interleave branches rather than separate them. This instead unions every edge in
    /// <paramref name="constraints"/> (vertices = <paramref name="children"/>'s own refIds, treated
    /// as UNDIRECTED -- the documented invariant is that a constraint never crosses a container
    /// boundary, so this is always a complete picture for this container) via a plain Union-Find,
    /// then orders the resulting components by the topological index of each one's EARLIEST member
    /// -- deterministic, so a repeated build always assigns the same numbers to the same branches.
    /// </summary>
    private static Dictionary<string, int> ComputeFlowGroups(
        List<ExecutableSpec> children, List<PrecedenceConstraintSpec> constraints, List<string> order)
    {
        var parent = children.ToDictionary(e => e.RefId, e => e.RefId, StringComparer.Ordinal);

        string Find(string x)
        {
            while (!string.Equals(parent[x], x, StringComparison.Ordinal))
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        void Union(string a, string b)
        {
            var rootA = Find(a);
            var rootB = Find(b);
            if (!string.Equals(rootA, rootB, StringComparison.Ordinal)) parent[rootA] = rootB;
        }

        foreach (var c in constraints)
        {
            if (!parent.ContainsKey(c.From) || !parent.ContainsKey(c.To)) continue;
            Union(c.From, c.To);
        }

        var indexInOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < order.Count; i++) indexInOrder[order[i]] = i;

        var earliestIndexByRoot = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var refId in children.Select(e => e.RefId))
        {
            var root = Find(refId);
            var idx = indexInOrder.TryGetValue(refId, out var i) ? i : int.MaxValue;
            if (!earliestIndexByRoot.TryGetValue(root, out var current) || idx < current)
                earliestIndexByRoot[root] = idx;
        }

        var groupIndexByRoot = earliestIndexByRoot
            .OrderBy(kv => kv.Value)
            .Select((kv, i) => (Root: kv.Key, Group: i))
            .ToDictionary(x => x.Root, x => x.Group, StringComparer.Ordinal);

        return children.ToDictionary(e => e.RefId, e => groupIndexByRoot[Find(e.RefId)], StringComparer.Ordinal);
    }

    /// <summary>Which 0-based topological level each of this container's own children occupies --
    /// <see cref="PackageStep.Wave"/>'s own source of truth. Reuses <c>dag.ParallelLevels</c>
    /// directly (already the right per-container level layering; unlike <see cref="ComputeFlowGroups"/>,
    /// which explicitly rejects it as the wrong shape for GROUPING unrelated branches, level index
    /// IS exactly what's needed here). Falls back to each child's own position in <paramref
    /// name="order"/> when <c>ParallelLevels</c> is empty (0-1 children, or a cyclic container no
    /// generation ever reaches) -- every step gets a distinct index, i.e. fully sequential, which
    /// is the same behaviour as before this field existed.</summary>
    private static Dictionary<string, int> ComputeWaves(ControlFlowDagSpec dag, List<string> order)
    {
        var waves = new Dictionary<string, int>(StringComparer.Ordinal);
        if (dag.ParallelLevels.Count == 0)
        {
            for (var i = 0; i < order.Count; i++) waves[order[i]] = i;
            return waves;
        }

        for (var level = 0; level < dag.ParallelLevels.Count; level++)
            foreach (var refId in dag.ParallelLevels[level])
                waves[refId] = level;
        return waves;
    }

    /// <param name="containerPath">The names of every Sequence Container this call is nested
    /// inside, root-first, empty at the package-root call -- stamped onto each generated step's
    /// own <see cref="PackageStep.ContainerPath"/> via <c>Gated</c> below.</param>
    /// <param name="inheritedFlowGroup">Null exactly once: the outermost call, for the package's
    /// own top-level <c>Executables</c>. There, this container computes its own flow-group
    /// assignment fresh (weakly-connected components over its own children/constraints -- see
    /// <see cref="ComputeFlowGroups"/>). A non-null value means this call is a recursive one for a
    /// Sequence Container's own children -- every step generated here inherits that single group
    /// wholesale rather than being grouped again on its own, since a Sequence Container has no
    /// execution semantics of its own beyond ordering (see <see cref="PackageStep.FlowGroup"/>'s
    /// own doc comment).</param>
    private static void WalkContainer(
        List<ExecutableSpec> children, ControlFlowDagSpec dag, List<PrecedenceConstraintSpec> constraints,
        List<ConnectionManagerSpec> connectionManagers,
        List<DataFlowPlan> flows, List<PackageStep> steps,
        List<GenerationGap> gaps, IReadOnlyList<string> containerPath, bool emitSeams,
        Dictionary<string, StepGuard> guards, HashSet<string> guardsApplied,
        HashSet<string> failureHandlerRefIds,
        int? inheritedFlowGroup,
        Dictionary<string, GuardVariable> variables,
        int? inheritedWave = null)
    {
        // A cyclic precedence-constraint graph (including a self-loop, which BuildDag counts
        // as an in-edge with no matching topological-order entry) has no valid execution order
        // at all -- SSIS's own designer prevents authoring one, but a hand-edited/corrupted
        // .dtsx can still contain it. Before this check, WalkContainer fell through to
        // declaration order below and silently generated the WRONG order with no gap at all.
        // (Measured against a real cyclic fixture via DTExec: it did NOT reject the package at
        // validation -- it ran, and failed later on an unrelated task's own missing database
        // connection, which never exercised the cyclic pair specifically. Reported here anyway,
        // independent of what dtexec's own runtime engine tolerates: SSDT's designer refuses to
        // author this shape at all, and this tool has no evidence for what execution order a
        // real cyclic package's own two mutually-constrained tasks would run in, so generating
        // an order this tool invented would be a guess, not a translation.)
        // Reported once per container, at the exact point that container's own walk would
        // otherwise begin -- nothing in it (or nested inside it) is generated.
        if (dag.HasCycle)
        {
            var cyclicContainerName = containerPath.Count > 0 ? containerPath[^1] : "Package";
            gaps.Add(new GenerationGap(
                $"{cyclicContainerName}.PrecedenceConstraints",
                "precedence constraints form a cycle -- SSIS rejects this at validation; not generated"));
            return;
        }

        // A precedence constraint whose own From/To refId doesn't match any child in THIS
        // container was excluded from the graph by BuildDag (so it can't corrupt the topological
        // order/levels) but is reported here rather than silently dropped -- before this, the
        // orphaned node kept in-degree 0 and was treated as a genuinely independent, concurrent
        // root (a Task.WhenAll wave) with no gap at all, even though the .dtsx itself declares an
        // ordering relationship for it that just can't be resolved. Same refusal shape as the
        // HasCycle check above, and for the identical reason: this tool has no evidence for what
        // ordering the author actually intended for the dangling side, so treating the node as
        // either "ordered as declared" or "independent/concurrent" would both be guesses -- the
        // whole container is refused rather than picking one.
        if (dag.DanglingConstraints.Count > 0)
        {
            var owningContainerName = containerPath.Count > 0 ? containerPath[^1] : "Package";
            foreach (var dangling in dag.DanglingConstraints)
            {
                gaps.Add(new GenerationGap(
                    $"{owningContainerName}.{dangling.ObjectName ?? dangling.RefId ?? $"{dangling.From}->{dangling.To}"}",
                    $"precedence constraint references unknown executable (From='{dangling.From}', To='{dangling.To}') -- container not generated"));
            }
            return;
        }

        var byRefId = children.ToDictionary(e => e.RefId);

        // dag.TopologicalOrder is empty by design for 0-1 children (that type's own doc
        // comment) -- fall back to declaration order in that case.
        var order = dag.TopologicalOrder.Count > 0
            ? dag.TopologicalOrder
            : children.Select(e => e.RefId).ToList();

        // Computed once, fresh, only at the outermost call -- see the parameter's own doc
        // comment. A nested Sequence Container's own recursive call always has
        // inheritedFlowGroup set, so this is null there and every step just uses the inherited
        // value instead (see FlowGroupFor below).
        var localFlowGroups = inheritedFlowGroup is null
            ? ComputeFlowGroups(children, constraints, order)
            : null;
        int FlowGroupFor(string refId) => inheritedFlowGroup ?? localFlowGroups![refId];

        // Same inherit-once-then-pass-down shape as FlowGroup -- see PackageStep.Wave's own doc
        // comment for why a Sequence Container's descendants all inherit ITS wave rather than
        // being leveled again on their own.
        var localWaves = inheritedWave is null ? ComputeWaves(dag, order) : null;
        int WaveFor(string refId) => inheritedWave ?? (localWaves!.TryGetValue(refId, out var w) ? w : 0);

        // Attaches the conditional-constraint guard gating this executable, if any, and records
        // that the guard actually reached a step -- ReportUnappliedGuards turns one that never did
        // into a gap rather than letting the gated work run unconditionally in silence. Also
        // stamps the step's own FlowGroup and ContainerPath, unconditionally -- every
        // steps.Add(...) call site goes through this helper.
        PackageStep Gated(string refId, PackageStep step)
        {
            step = step with { FlowGroup = FlowGroupFor(refId), ContainerPath = containerPath, Wave = WaveFor(refId), Trace = byRefId.TryGetValue(refId, out var tracedExecutable) ? StepTraceBuilder.Build(tracedExecutable, step) : null };
            if (!guards.TryGetValue(refId, out var guard)) return step;
            guardsApplied.Add(refId);
            return step with { Guard = guard };
        }

        foreach (var refId in order)
        {
            if (!byRefId.TryGetValue(refId, out var executable))
            {
                gaps.Add(new GenerationGap(refId, "topological order references an executable not found in its own container"));
                continue;
            }

            // A Failure-constraint successor is generated in the failure-handler position instead
            // (PackagePlan.FailureHandlers), so it must NOT also become a step -- doing both would
            // run it on every successful run, which is the exact bug this handling exists to fix.
            if (failureHandlerRefIds.Contains(refId)) continue;

            // A disabled executable is skipped outright -- and skipping exactly this node, and
            // NOTHING else, is the faithful translation. That was measured against the real SSIS
            // runtime rather than reasoned about (SyntheticDisabledTask.dtsx under dtexec): the
            // disabled task did not run; a disabled CONTAINER's children did not run either
            // (this one `continue` covers that too, by never reaching the STOCK:SEQUENCE branch
            // below); and its SUCCESSORS DID run -- SSIS treats a disabled node as satisfied for
            // precedence purposes, so the ordering it imposes on everything else is unchanged,
            // which is exactly why nothing downstream needs skipping with it.
            if (executable.Disabled == true)
            {
                ReportDisabledSkip(executable, gaps);
                continue;
            }

            if (executable.ExecutableType == "STOCK:SEQUENCE")
            {
                WalkContainer(executable.Children, executable.Dag, executable.PrecedenceConstraints, connectionManagers,
                    flows, steps, gaps, containerPath: [.. containerPath, executable.ObjectName ?? refId], emitSeams: emitSeams,
                    guards: guards, guardsApplied: guardsApplied, failureHandlerRefIds: failureHandlerRefIds,
                    inheritedFlowGroup: FlowGroupFor(refId), variables: variables, inheritedWave: WaveFor(refId));
                continue;
            }

            if (executable.ExecutableType == "STOCK:FOREACHLOOP")
            {
                var loopStep = PlanForEachFileLoop(executable, connectionManagers, gaps);
                if (loopStep is not null) steps.Add(Gated(refId, loopStep));
                continue;
            }

            if (executable.ExecutableType == "STOCK:FORLOOP")
            {
                var forLoopStep = PlanForLoop(executable, connectionManagers, variables, gaps);
                if (forLoopStep is not null) steps.Add(Gated(refId, forLoopStep));
                continue;
            }

            // Emitter rewrite phase 2 (Docs/Emitter-Rewrite-Plan.md): an Execute SQL/File System
            // Task is no longer hoisted ahead of every step when it happens to run before the
            // first Data Flow Task -- it becomes an ordinary step at its own real topological
            // position regardless, exactly like a post-flow one, so it carries its own container
            // path and conditional-constraint guard like everything else.
            if (executable.ExecuteSqlTask is { } sqlTask)
            {
                if (string.IsNullOrWhiteSpace(sqlTask.SqlStatementSource))
                {
                    gaps.Add(new GenerationGap(executable.ObjectName ?? refId, "Execute SQL Task has no SqlStatementSource"));
                    continue;
                }

                steps.Add(Gated(refId, new SqlStep(executable.ObjectName ?? refId, sqlTask.SqlStatementSource, sqlTask.ConnectionName)));
                continue;
            }

            if (executable.FileSystemTask is { } fileSystemTask)
            {
                var action = ResolveFileSystemAction(executable.ObjectName ?? refId, fileSystemTask, connectionManagers, gaps);
                if (action is null) continue; // ResolveFileSystemAction already added the gap

                steps.Add(Gated(refId, new FileSystemStep(executable.ObjectName ?? refId, action)));
                continue;
            }

            if (executable.ExpressionTask is { } exprTask)
            {
                var expressionStep = ResolveExpressionTask(executable, exprTask, variables, gaps);
                if (expressionStep is null) continue; // ResolveExpressionTask already added the gap

                steps.Add(Gated(refId, expressionStep));
                continue;
            }

            if (executable.DataFlowTask is { } dataFlowTask)
            {
                var dataFlowTaskName = executable.ObjectName ?? refId;

                // A Data Flow Task holding several INDEPENDENT source -> ... -> destination chains
                // (2026-12, a real client pattern: "OLE DB Source" and "OLE DB Source 1" each feeding
                // their own Flat File Destination) is planned as one flow per chain. SSIS runs the
                // chains concurrently inside the task and none reads another's output, so each is an
                // ordinary single-chain flow sharing this task's position.
                var parts = SplitIndependentChains(dataFlowTask.Pipeline);
                if (parts is not null)
                {
                    gaps.Add(new GenerationGap(dataFlowTaskName,
                        $"Data Flow Task '{dataFlowTaskName}' holds {parts.Count} independent source-to-destination chains ({string.Join(", ", parts.Select(p => p.Name))}) -- generated as {parts.Count} separate flows, one per chain",
                        IsBlocking: false));
                    foreach (var (partName, partPipeline) in parts)
                    {
                        var partFlow = PlanDataFlow($"{dataFlowTaskName}_{partName}", partPipeline, gaps);
                        if (partFlow is null) continue;
                        flows.Add(partFlow);
                        steps.Add(Gated(refId, new FlowStep(partFlow)));
                    }
                    continue;
                }

                var flow = PlanDataFlow(dataFlowTaskName, dataFlowTask.Pipeline, gaps);
                if (flow is not null)
                {
                    flows.Add(flow);
                    steps.Add(Gated(refId, new FlowStep(flow)));
                }
                continue;
            }

            // A Script Task always becomes a step at its own TRUE position, same as every other
            // step kind now that nothing is hoisted.
            if (emitSeams && executable.ScriptTask is not null)
            {
                steps.Add(Gated(refId, new ScriptTaskStep(executable)));
                continue;
            }

            // Recognized explicitly rather than falling through to the generic "unsupported
            // executable type" message below: package-to-package invocation is a genuine,
            // deferred ARCHITECTURAL decision (in-process reference vs. shell-out vs.
            // macro-flatten -- see ExecutePackageTaskPayload's own doc comment), not a
            // translation failure this planner merely hasn't gotten to yet. Stating what the
            // task actually references (mode, child package, connection) up front is what lets a
            // human size that decision without opening the .dtsx.
            if (executable.ExecutePackageTask is { } execPkg)
            {
                var mode = execPkg.UseProjectReference == true ? "project reference" : "file/legacy reference";
                var target = execPkg.PackageName is { Length: > 0 } pn ? $"'{pn}'" : "(no package name recorded)";
                var connectionDetail = execPkg.UseProjectReference != true && execPkg.ConnectionName is { Length: > 0 } cn
                    ? $", via connection manager '{cn}'"
                    : "";
                gaps.Add(new GenerationGap(executable.ObjectName ?? refId,
                    $"Execute Package Task ({mode}) targets {target}{connectionDetail} -- running one generated package from inside another is a deferred architectural decision (in-process reference vs. shell-out vs. macro-flatten), not yet implemented by this tool. The child package is extracted independently; nothing here composes the two.",
                    Kind: GapKind.Unclassified));
                continue;
            }

            // Recognized explicitly, same treatment as ExecutePackageTask immediately above and
            // for the same reason: this is a documented, deliberate scope boundary, not a
            // translation this planner merely hasn't gotten to. A Transfer SQL Server Objects
            // Task wraps SQL Server's own SMO Transfer object -- copying schema/data for an
            // explicit table list between two SQL Server instances/databases is a job for a real
            // DDL/DACPAC/SMO script (or the DBA tooling already used for that purpose), not
            // something this tool attempts to reproduce as generated C#. See
            // TransferSqlServerObjectsTaskPayload's own doc comment for the real evidenced shape
            // this is built against.
            if (executable.TransferSqlServerObjectsTask is { } transferTask)
            {
                var sourceDb = transferTask.SourceDatabase is { Length: > 0 } sdb ? sdb : "(unknown source database)";
                var sourceServer = transferTask.SourceConnectionName is { Length: > 0 } scn ? $" on '{scn}'" : "";
                var destDb = transferTask.DestinationDatabase is { Length: > 0 } ddb ? ddb : "(unknown destination database)";
                var destServer = transferTask.DestinationConnectionName is { Length: > 0 } dcn ? $" on '{dcn}'" : "";
                var tableList = transferTask.Tables.Count > 0
                    ? string.Join(", ", transferTask.Tables)
                    : (transferTask.TablesListRaw is { Length: > 0 } ? "(TablesList present but not decoded)" : "(no TablesList recorded -- transfers every object in the source database)");
                var flags = string.Join(", ", new[]
                {
                    transferTask.DropObjectsFirst == true ? "DropObjectsFirst" : null,
                    transferTask.IncludeDependentObjects == true ? "IncludeDependentObjects" : null,
                    transferTask.CopyData == true ? "CopyData" : null,
                    transferTask.CopyIndexes == true ? "CopyIndexes" : null,
                    transferTask.CopyPrimaryKeys == true ? "CopyPrimaryKeys" : null,
                    transferTask.CopyForeignKeys == true ? "CopyForeignKeys" : null,
                }.Where(f => f is not null));
                var flagsDetail = flags.Length > 0 ? flags : "(no flags set)";

                gaps.Add(new GenerationGap(executable.ObjectName ?? refId,
                    $"Transfer SQL Server Objects Task copies {tableList} from database '{sourceDb}'{sourceServer} to '{destDb}'{destServer} (flags: {flagsDetail}) -- this wraps SQL Server's own SMO Transfer object and is not translated by this tool. Reproduce it with a hand-written DDL/DACPAC/SMO script instead; this task is extracted for visibility only, never composed into generated code.",
                    Kind: GapKind.Unclassified));
                continue;
            }

            // A Script Task is classified rather than left Unclassified: its real source IS present
            // in the .dtsx (ScriptTaskPayload.ProjectItems), so it is a translation job a human
            // working with AI can close, not missing tool support. Every OTHER unsupported
            // executable type stays Unclassified and therefore lands in GapTier.MissingToolSupport.
            var isScriptTask = executable.ScriptTask is not null;
            gaps.Add(new GenerationGap(executable.ObjectName ?? refId,
                $"executable type '{executable.ExecutableType}' is not supported by this planner yet -- only Data Flow Task, Execute SQL Task, File System Task, Script Task, Expression Task, Sequence Container, ForEach Loop and For Loop are",
                Kind: isScriptTask ? GapKind.ScriptTask : GapKind.Unclassified,
                EvidenceRefId: isScriptTask ? executable.RefId : null));
        }
    }

    /// <summary>
    /// Resolves a <c>STOCK:FOREACHLOOP</c> executable to a <see cref="ForEachFileLoopStep"/> or
    /// <see cref="ForEachDataFlowLoopStep"/>, or reports exactly why it can't be generated --
    /// fatal for just this loop, not the whole package, matching every other single-executable
    /// gap in <see cref="WalkContainer"/>. Deliberately narrow: only a
    /// <c>Microsoft.ForEachFileEnumerator</c> whose loop body is EXACTLY one child, either an
    /// Execute SQL Task entirely driven by a PropertyExpression referencing the loop's own
    /// mapped variable (the shape evidenced from RBC_Demo_ETL's own <c>FEL_SampleFiles</c>) or a
    /// Data Flow Task sourced from an expression-driven Flat File Source (built speculatively --
    /// see <see cref="ForEachFileDataFlowPlan"/>'s own doc comment), is supported. See either
    /// plan record's own doc comment for why every other shape is a gap rather than a guess.
    /// </summary>
    private static PackageStep? PlanForEachFileLoop(ExecutableSpec loop, List<ConnectionManagerSpec> connectionManagers, List<GenerationGap> gaps)
    {
        var taskName = loop.ObjectName ?? loop.RefId;
        var payload = loop.ForEachLoop;
        if (payload?.EnumeratorCreationName != "Microsoft.ForEachFileEnumerator" || payload.FileEnumerator is not { } fileEnum)
        {
            gaps.Add(new GenerationGap(taskName,
                $"ForEach Loop uses enumerator '{payload?.EnumeratorCreationName ?? "(unknown)"}' -- only Microsoft.ForEachFileEnumerator is supported"));
            return null;
        }

        if (string.IsNullOrEmpty(fileEnum.Folder) || string.IsNullOrEmpty(fileEnum.FileSpec))
        {
            gaps.Add(new GenerationGap(taskName, "ForEach File Enumerator has no Folder/FileSpec -- not supported"));
            return null;
        }

        var mapping = payload.VariableMappings.FirstOrDefault();
        if (mapping is null)
        {
            gaps.Add(new GenerationGap(taskName, "ForEach Loop has no variable mapping -- not supported"));
            return null;
        }

        if (loop.Children.Count != 1)
        {
            gaps.Add(new GenerationGap(taskName,
                $"ForEach Loop has {loop.Children.Count} child executable(s) -- only a single Execute SQL Task or Data Flow Task body is supported"));
            return null;
        }

        var inner = loop.Children[0];

        // The loop would iterate real files and do nothing on each. Not evidenced in any real
        // package, but it costs one check to be right rather than emit a loop whose body runs a
        // statement SSIS never ran.
        if (inner.Disabled == true)
        {
            ReportDisabledSkip(inner, gaps);
            return null;
        }

        if (inner.DataFlowTask is { } dataFlowTask)
        {
            var dataFlowPlan = PlanForEachDataFlowLoop(taskName, fileEnum, mapping.VariableName, inner, dataFlowTask, connectionManagers, gaps);
            return dataFlowPlan is null ? null : new ForEachDataFlowLoopStep(dataFlowPlan);
        }

        if (inner.ExecuteSqlTask is not { } sqlTask)
        {
            gaps.Add(new GenerationGap(taskName,
                $"ForEach Loop's own body is '{inner.ExecutableType}', not an Execute SQL Task or a Data Flow Task -- not supported"));
            return null;
        }

        var expr = inner.PropertyExpressions.FirstOrDefault(p => p.PropertyName == "SqlStatementSource")?.Expression;
        if (string.IsNullOrEmpty(expr))
        {
            // A static SqlStatementSource with no per-iteration expression would run the exact
            // SAME statement on every iteration -- technically runnable via WalkContainer's own
            // ordinary Execute SQL Task handling, but almost certainly not the intended
            // semantics of putting it inside a loop at all. Reported explicitly rather than
            // silently generating N identical inserts.
            var reason = string.IsNullOrWhiteSpace(sqlTask.SqlStatementSource)
                ? "ForEach Loop's own Execute SQL Task has neither a SqlStatementSource nor a PropertyExpression -- not supported"
                : "ForEach Loop's own Execute SQL Task has a static SqlStatementSource with no per-iteration expression -- every iteration would run identical SQL, which is very likely not intended; not supported";
            gaps.Add(new GenerationGap(taskName, reason));
            return null;
        }

        return new ForEachFileLoopStep(new ForEachFileLoopPlan(taskName, fileEnum.Folder!, fileEnum.FileSpec!, fileEnum.Recurse ?? false,
            fileEnum.FileNameRetrievalTypeRaw, mapping.VariableName, inner.ObjectName ?? inner.RefId, expr));
    }

    /// <summary>Resolves a ForEach Loop's body when it's a Data Flow Task rather than the single
    /// Execute SQL Task shape above -- built speculatively 2026-08-30, see
    /// <see cref="ForEachFileDataFlowPlan"/>'s own doc comment. Reuses <see cref="PlanDataFlow"/>
    /// verbatim for the flow's own internals (Derived Column, destination, etc. all resolve
    /// exactly like an ordinary Data Flow Task); the only new fact resolved here is which
    /// connection manager's own <c>ConnectionString</c> PropertyExpression drives the
    /// per-iteration file path -- the same "must be an expression, not a static default" check
    /// <see cref="PlanForEachFileLoop"/>'s own Execute SQL Task branch already makes for
    /// <c>SqlStatementSource</c>.</summary>
    private static ForEachFileDataFlowPlan? PlanForEachDataFlowLoop(
        string taskName, ForEachFileEnumeratorSpec fileEnum, string variableName,
        ExecutableSpec inner, DataFlowTaskPayload dataFlowTask, List<ConnectionManagerSpec> connectionManagers, List<GenerationGap> gaps)
    {
        var innerTaskName = inner.ObjectName ?? inner.RefId;
        var flow = PlanDataFlow(innerTaskName, dataFlowTask.Pipeline, gaps);
        if (flow is null) return null; // PlanDataFlow already added the reason

        if (flow.FlatFileSource is not { } flatFileSource || flatFileSource.FlatFileSource?.ConnectionName is not { } csvCmName)
        {
            gaps.Add(new GenerationGap(taskName,
                $"{innerTaskName}: ForEach Loop's own Data Flow Task body has no Flat File Source with a resolvable connection manager -- only a per-iteration Flat File Source is supported inside a loop body"));
            return null;
        }

        var connectionManager = connectionManagers.FirstOrDefault(cm => cm.ObjectName == csvCmName);
        var expr = connectionManager?.PropertyExpressions.FirstOrDefault(p => p.PropertyName == "ConnectionString")?.Expression;
        if (string.IsNullOrEmpty(expr))
        {
            gaps.Add(new GenerationGap(taskName,
                $"{innerTaskName}: connection manager '{csvCmName}' has a static ConnectionString with no per-iteration expression -- every iteration would read the identical file, which is very likely not intended; not supported"));
            return null;
        }

        return new ForEachFileDataFlowPlan(taskName, fileEnum.Folder!, fileEnum.FileSpec!, fileEnum.Recurse ?? false,
            fileEnum.FileNameRetrievalTypeRaw, variableName, flow, expr);
    }

    /// <summary>
    /// Resolves a <c>STOCK:FORLOOP</c> executable into a <see cref="ForLoopStep"/>, or reports
    /// exactly why it can't be generated -- fatal for just this loop, matching every other
    /// single-executable gap in <see cref="WalkContainer"/>. Deliberately narrow, mirroring
    /// <see cref="PlanForEachDataFlowLoop"/>'s own scoping precedent: only a body of EXACTLY one
    /// Data Flow Task, sourced from a Flat File Source whose own connection manager's
    /// ConnectionString carries a PropertyExpression referencing the SAME counter variable this
    /// container's own Init/Eval/Assign expressions declare, is supported. <paramref name="variables"/>
    /// is the same <c>Dictionary&lt;string, GuardVariable&gt;</c> a conditional-constraint guard
    /// and <see cref="ResolveExpressionTask"/> already read from -- the loop's own counter is an
    /// ordinary <c>User::</c> package variable, resolved identically.
    /// </summary>
    private static ForLoopStep? PlanForLoop(
        ExecutableSpec loop, List<ConnectionManagerSpec> connectionManagers,
        Dictionary<string, GuardVariable> variables, List<GenerationGap> gaps)
    {
        var taskName = loop.ObjectName ?? loop.RefId;
        var payload = loop.ForLoop;

        if (string.IsNullOrWhiteSpace(payload?.EvalExpression))
        {
            gaps.Add(new GenerationGap(taskName, "For Loop Container has no EvalExpression -- not supported"));
            return null;
        }

        if (string.IsNullOrWhiteSpace(payload.AssignExpression))
        {
            gaps.Add(new GenerationGap(taskName, "For Loop Container has no AssignExpression -- not supported"));
            return null;
        }

        if (loop.Children.Count != 1)
        {
            gaps.Add(new GenerationGap(taskName,
                $"For Loop Container has {loop.Children.Count} child executable(s) -- only a single Data Flow Task body is supported"));
            return null;
        }

        var inner = loop.Children[0];

        // The loop would iterate correctly and do nothing useful on each pass. Not evidenced in
        // any real package, but the identical check ForEach Loop already makes for its own body.
        if (inner.Disabled == true)
        {
            ReportDisabledSkip(inner, gaps);
            return null;
        }

        if (inner.DataFlowTask is not { } dataFlowTask)
        {
            gaps.Add(new GenerationGap(taskName,
                $"For Loop Container's own body is '{inner.ExecutableType}', not a Data Flow Task -- not supported"));
            return null;
        }

        var references = variables.ToDictionary(
            kv => kv.Key, kv => new ColumnReference(GuardVariableAccess(kv.Key, kv.Value), kv.Value.Type));

        var evalTranslated = ForLoopEmitter.TranslateCondition(payload.EvalExpression, references);
        if (evalTranslated is not TranslatedOk evalOk)
        {
            gaps.Add(new GenerationGap(taskName,
                $"For Loop Container's own EvalExpression (`{payload.EvalExpression}`) {((NotTranslatable)evalTranslated).Reason}"));
            return null;
        }

        string? initCSharpExpression = null;
        string? initVariableName = null;
        if (!string.IsNullOrWhiteSpace(payload.InitExpression))
        {
            var initTranslated = ForLoopEmitter.TranslateAssignment(payload.InitExpression, references, out initVariableName);
            if (initTranslated is not TranslatedOk initOk)
            {
                gaps.Add(new GenerationGap(taskName,
                    $"For Loop Container's own InitExpression (`{payload.InitExpression}`) {((NotTranslatable)initTranslated).Reason}"));
                return null;
            }
            initCSharpExpression = initOk.CSharpExpression;
        }

        var assignTranslated = ForLoopEmitter.TranslateAssignment(payload.AssignExpression, references, out var assignVariableName);
        if (assignTranslated is not TranslatedOk assignOk)
        {
            gaps.Add(new GenerationGap(taskName,
                $"For Loop Container's own AssignExpression (`{payload.AssignExpression}`) {((NotTranslatable)assignTranslated).Reason}"));
            return null;
        }

        // InitExpression and AssignExpression must agree on which variable they're driving --
        // not evidenced to ever disagree, but a real For Loop Container has exactly one counter,
        // and silently trusting whichever one happened to translate would risk generating a loop
        // that assigns one variable while a DIFFERENT one is what EvalExpression actually reads.
        if (initVariableName is not null && !string.Equals(initVariableName, assignVariableName, StringComparison.Ordinal))
        {
            gaps.Add(new GenerationGap(taskName,
                $"For Loop Container's own InitExpression assigns '{initVariableName}' but AssignExpression assigns '{assignVariableName}' -- not supported"));
            return null;
        }

        var counterVariableName = assignVariableName!;
        if (!variables.TryGetValue(counterVariableName, out var counterVariable))
        {
            gaps.Add(new GenerationGap(taskName,
                $"For Loop Container's own counter variable '@[{counterVariableName}]' has no resolvable declared type"));
            return null;
        }

        var innerTaskName = inner.ObjectName ?? inner.RefId;
        var flow = PlanDataFlow(innerTaskName, dataFlowTask.Pipeline, gaps);
        if (flow is null) return null; // PlanDataFlow already added the reason

        if (flow.FlatFileSource is not { } flatFileSource || flatFileSource.FlatFileSource?.ConnectionName is not { } csvCmName)
        {
            gaps.Add(new GenerationGap(taskName,
                $"{innerTaskName}: For Loop Container's own Data Flow Task body has no Flat File Source with a resolvable connection manager -- only a per-iteration Flat File Source is supported inside a loop body"));
            return null;
        }

        var connectionManager = connectionManagers.FirstOrDefault(cm => cm.ObjectName == csvCmName);
        var filePathExpression = connectionManager?.PropertyExpressions.FirstOrDefault(p => p.PropertyName == "ConnectionString")?.Expression;
        if (string.IsNullOrEmpty(filePathExpression))
        {
            gaps.Add(new GenerationGap(taskName,
                $"{innerTaskName}: connection manager '{csvCmName}' has a static ConnectionString with no per-iteration expression referencing the loop's own counter -- every iteration would read the identical file, which is very likely not intended; not supported"));
            return null;
        }

        return new ForLoopStep(new ForLoopPlan(taskName, counterVariableName, counterVariable.ClrTypeName,
            initCSharpExpression, evalOk.CSharpExpression, assignOk.CSharpExpression, flow, filePathExpression));
    }

    /// <summary>
    /// Resolves one <c>Microsoft.ExpressionTask</c> executable into an <see cref="ExpressionStep"/>,
    /// or reports why it can't be generated. <paramref name="variables"/> is the SAME
    /// <c>Dictionary&lt;string, GuardVariable&gt;</c> a conditional-constraint guard already reads
    /// from (<see cref="BuildGuardVariableTable"/>) -- reused here purely so a bare reference to
    /// ANOTHER package variable on the assignment's RHS resolves identically, not because this task
    /// has anything to do with a precedence constraint.
    /// </summary>
    private static ExpressionStep? ResolveExpressionTask(
        ExecutableSpec executable, ExpressionTaskPayload payload,
        IReadOnlyDictionary<string, GuardVariable> variables, List<GenerationGap> gaps)
    {
        var name = executable.ObjectName ?? executable.RefId;

        if (string.IsNullOrWhiteSpace(payload.Expression))
        {
            gaps.Add(new GenerationGap(name, "Expression Task has no Expression"));
            return null;
        }

        var references = variables.ToDictionary(
            kv => kv.Key,
            kv => new ColumnReference(GuardVariableAccess(kv.Key, kv.Value), kv.Value.Type));

        var translated = ExpressionTaskEmitter.TranslateAssignment(payload.Expression, references, out var ssisVariableName);
        if (translated is not TranslatedOk ok)
        {
            gaps.Add(new GenerationGap(name,
                $"Expression Task's own Expression (`{payload.Expression}`) {((NotTranslatable)translated).Reason}"));
            return null;
        }

        return new ExpressionStep(name, ssisVariableName!, ok.CSharpExpression);
    }

    /// <summary>
    /// Resolves one File System Task's operation and paths, or reports why it can't be
    /// generated. <see cref="FileSystemTaskPayload.SourceIsVariable"/>/<c>DestinationIsVariable</c>
    /// is always fatal -- no runtime-config mapping exists for an SSIS variable's value. A path
    /// that resolves to neither a variable nor a connection manager is used as a literal
    /// (matches an object-model-confirmed shape, see FileSystemTaskPayload's own doc comment),
    /// though no real evidenced package uses this form yet.
    /// </summary>
    private static FileSystemActionPlan? ResolveFileSystemAction(
        string taskName, FileSystemTaskPayload payload, List<ConnectionManagerSpec> connectionManagers, List<GenerationGap> gaps)
    {
        var operation = payload.OperationRaw switch
        {
            null => "Copy", // schema default, omitted from the XML when unset
            "CopyFile" => "Copy",
            "MoveFile" => "Move",
            "DeleteFile" => "Delete",
            "RenameFile" => "Rename",
            "CreateDirectory" => "CreateDirectory",
            _ => null,
        };
        if (operation is null)
        {
            gaps.Add(new GenerationGap(taskName,
                $"File System Task operation '{payload.OperationRaw}' is not supported yet -- only Copy/Move/Delete/Rename/CreateDirectory File are"));
            return null;
        }

        var source = ResolveFileSystemPath(taskName, "source", payload.SourcePathRaw, payload.SourceIsVariable, payload.SourceConnectionName, connectionManagers, gaps);
        if (source is null) return null; // ResolveFileSystemPath already added the gap

        (string Path, string? ConnectionName)? destination = null;
        if (operation is "Copy" or "Move" or "Rename")
        {
            destination = ResolveFileSystemPath(taskName, "destination", payload.DestinationPathRaw, payload.DestinationIsVariable, payload.DestinationConnectionName, connectionManagers, gaps);
            if (destination is null) return null; // ResolveFileSystemPath already added the gap
        }

        return new FileSystemActionPlan(operation, source.Value.Path, destination?.Path, payload.OverwriteDestination ?? false,
            source.Value.ConnectionName, destination?.ConnectionName);
    }

    private static (string Path, string? ConnectionName)? ResolveFileSystemPath(
        string taskName, string role, string? pathRaw, bool? isVariable, string? connectionName,
        List<ConnectionManagerSpec> connectionManagers, List<GenerationGap> gaps)
    {
        if (isVariable == true)
        {
            gaps.Add(new GenerationGap(taskName,
                $"File System Task's {role} path is driven by a variable ('{pathRaw}') -- not supported yet, no runtime-config mapping for an SSIS variable exists"));
            return null;
        }

        if (connectionName is not null)
        {
            var cm = connectionManagers.FirstOrDefault(c => c.ObjectName == connectionName);
            if (cm?.ConnectionString is { } path) return (path, connectionName);

            gaps.Add(new GenerationGap(taskName,
                $"File System Task's {role} connection manager '{connectionName}' has no design-time default path -- not supported"));
            return null;
        }

        if (string.IsNullOrEmpty(pathRaw))
        {
            gaps.Add(new GenerationGap(taskName, $"File System Task has no {role} path"));
            return null;
        }

        return (pathRaw, null);
    }

    /// <summary>Component types this tool models with dedicated planner logic elsewhere in this
    /// method (each resolved via its own Plan* helper, not TransformEmitter's passthrough gate)
    /// -- Phase 2.3 (C2/C4) of the independent-review fix plan needs the FULL recognized set,
    /// which is this list plus <see cref="TransformEmitter.IsRecognizedPassthroughComponent"/>'s
    /// own (sources/destinations/structural pass-throughs).</summary>
    internal static readonly HashSet<string> ModelledTransformComponentClassIds =
    [
        "Microsoft.DerivedColumn",
        "Microsoft.DataConvert",
        "Microsoft.Lookup",
        "Microsoft.Aggregate",
        "Microsoft.SCD",
        "Microsoft.CopyMap",
        "Microsoft.PctSampling",
    ];

    /// <summary>
    /// Phase 2.3 (C2/C4) of the independent-review fix plan. TransformEmitter's own per-column
    /// "unrecognized component" gate (<c>unrecognizedComponentColumns</c>) only ever fires when a
    /// DESTINATION column happens to share a name with something the unrecognized component
    /// itself produced or rewrote -- it has NO way to notice a component that declares no output
    /// columns at all. Confirmed real from SyntheticScriptComponent.dtsx: a pure-passthrough
    /// Script Component (<c>synchronousInputId</c> set, an empty
    /// <c>&lt;outputColumns/&gt;</c> -- no NEW column, and its INPUT columns are all plain
    /// <c>usageType="readOnly"</c>, not <c>readWrite</c> either) is completely invisible to that
    /// gate, so this tool generates 13 clean files with zero gaps about it, and whatever that
    /// script's own per-row logic actually does (filter rows, mutate a value some other way, a
    /// side-effect write) silently vanishes.
    ///
    /// <para>Deliberately scoped to a component that is BOTH unrecognized AND has nothing at all
    /// for the existing per-column gate to key off (no non-error output column, no readWrite
    /// input column) -- a Script Component that DOES synthesize new columns (RBC_Demo_ETL's own
    /// SCR_CleanseCustomerRow/SCR_ComputeCustomerTier, the real, heavily-tested Tier-2-seam case)
    /// is left entirely alone here: it already gets a precise per-column gap from the existing
    /// mechanism, plus a compile-enforced seam once <c>--seams</c> is used, and this new check
    /// must not double-report or otherwise disturb that.</para>
    /// </summary>
    private static void ReportInvisibleUnrecognizedComponents(string taskName, PipelineSpec pipeline, List<GenerationGap> gaps)
    {
        foreach (var comp in pipeline.Components)
        {
            if (TransformEmitter.IsRecognizedPassthroughComponent(comp)) continue;
            if (ModelledTransformComponentClassIds.Contains(comp.ComponentClassId)) continue;

            var hasOwnOutputColumns = comp.Outputs.Any(o => o.IsErrorOut != true && o.Columns.Count > 0);
            var hasReadWriteInputColumn = comp.Inputs.Any(i => i.Columns.Any(c => string.Equals(c.UsageType, "readWrite", StringComparison.OrdinalIgnoreCase)));
            if (hasOwnOutputColumns || hasReadWriteInputColumn) continue; // already named by TransformEmitter's own per-column gate, if anything downstream actually references it

            gaps.Add(new GenerationGap(
                $"{taskName}.{comp.Name}",
                $"component '{comp.Name}' ({comp.ComponentClassId}) is not translated and declares no output column or in-place modification this tool can detect -- its per-row behaviour (row count changes, filtering, in-place mutation, or side effects) is not reproduced by generated code at all",
                // Tier-2-eligible only for a Script Component -- its real source is present
                // (SourceFiles), so a human can actually port the logic; any OTHER unrecognized
                // type has no source this tool can hand to a work packet at all.
                Kind: comp.ScriptComponent is not null ? GapKind.ScriptComponentColumn : GapKind.Unclassified,
                EvidenceRefId: comp.RefId));
        }
    }

    /// <summary>
    /// Splits a pipeline into its weakly-connected chains (components linked by any path, error
    /// outputs included). Returns null -- leaving the pipeline whole -- unless there are at least two
    /// chains AND every chain contains a source component: a chain with no source (an orphan
    /// component) would otherwise be dropped silently, so that case stays with the existing gates.
    /// A single chain holding several sources (Union, Merge Join, Lookup) is one connected part and
    /// is never split. The name is the chain's first source component, used to keep flow names unique.
    /// </summary>
    private static List<(string Name, PipelineSpec Pipeline)>? SplitIndependentChains(PipelineSpec pipeline)
    {
        if (pipeline.Components.Count < 2) return null;

        var componentOfRef = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < pipeline.Components.Count; i++)
        {
            foreach (var input in pipeline.Components[i].Inputs) componentOfRef[input.RefId] = i;
            foreach (var output in pipeline.Components[i].Outputs) componentOfRef[output.RefId] = i;
        }

        var parent = Enumerable.Range(0, pipeline.Components.Count).ToArray();
        int Find(int x) => parent[x] == x ? x : parent[x] = Find(parent[x]);
        foreach (var path in pipeline.Paths)
        {
            if (componentOfRef.TryGetValue(path.StartId, out var a) && componentOfRef.TryGetValue(path.EndId, out var b))
                parent[Find(a)] = Find(b);
        }

        var groups = Enumerable.Range(0, pipeline.Components.Count)
            .GroupBy(Find)
            .OrderBy(g => g.Min())
            .ToList();
        if (groups.Count < 2) return null;

        bool IsSource(PipelineComponentSpec c) => c.ComponentClassId == "Microsoft.FlatFileSource" || c.ComponentClassId == "Microsoft.ExcelSource"
            || c.XmlSource is not null || SourceInfo.IsSqlSource(c) || SourceInfo.IsScriptSource(c);

        var parts = new List<(string, PipelineSpec)>();
        foreach (var group in groups)
        {
            var members = group.OrderBy(i => i).Select(i => pipeline.Components[i]).ToList();
            var source = members.FirstOrDefault(IsSource);
            if (source is null) return null;

            var refIds = new HashSet<string>(members.SelectMany(c => c.Inputs.Select(i => i.RefId).Concat(c.Outputs.Select(o => o.RefId))), StringComparer.Ordinal);
            parts.Add((source.Name, new PipelineSpec
            {
                Version = pipeline.Version,
                Components = members,
                Paths = pipeline.Paths.Where(p => refIds.Contains(p.StartId)).ToList(),
            }));
        }

        return parts;
    }

    private static DataFlowPlan? PlanDataFlow(string taskName, PipelineSpec pipeline, List<GenerationGap> gaps)
    {
        ReportInvisibleUnrecognizedComponents(taskName, pipeline, gaps);

        // Computed up front (moved ahead of the MergeJoin/Union carve-outs below, which used to
        // return before this was ever consulted) so BOTH of those can check their own resolved
        // input count against the TOTAL source count in the pipeline -- a real, previously-SILENT
        // correctness bug, found 2026-09-06 by a third independent review, one level worse than
        // the Aggregate+Multicast bug fixed earlier the same day: a Merge Join/Union genuinely
        // resolving its own 2 (or N) sources correctly said nothing at all about a THIRD,
        // completely unrelated source/destination pair sitting in the SAME Data Flow Task -- that
        // pair silently vanished (no file, no gap, no mention anywhere), while the flow it WAS
        // wired for reported a clean, complete-looking generation. Confirmed against a disposable
        // fixture built specifically to reproduce it (a genuine 2-source UnionAll plus a wholly
        // separate, unconnected OLE DB Source -> OLE DB Destination pair in one Data Flow Task):
        // the extra pair never appeared anywhere, not even in gaps.json.
        var sourceComponents = pipeline.Components
            .Where(c => c.ComponentClassId == "Microsoft.FlatFileSource" || c.ComponentClassId == "Microsoft.ExcelSource"
                || c.XmlSource is not null || SourceInfo.IsSqlSource(c) || SourceInfo.IsScriptSource(c))
            .ToList();

        // Checked before the multi-source gate below -- a Merge Join is EXACTLY the "something
        // merges them" case that gate's own comment names, so it must resolve its own two
        // sources structurally before that gate ever sees (and rejects) them. A Merge Join is
        // ALWAYS exactly two-sided -- if the pipeline has MORE source components than that, at
        // least one of them cannot be a side of this join at all, so this is gapped explicitly
        // rather than silently generating a flow that accounts for only two of the three-plus
        // real source components in the task.
        var mergeJoinComponent = pipeline.Components.FirstOrDefault(c => c.ComponentClassId == "Microsoft.MergeJoin");
        if (mergeJoinComponent is not null)
        {
            if (sourceComponents.Count > 2)
            {
                var names = string.Join(", ", sourceComponents.Select(c => c.Name));
                gaps.Add(new GenerationGap(taskName,
                    $"this Data Flow Task has {sourceComponents.Count} source components ({names}) but Merge Join '{mergeJoinComponent.Name}' only ever consumes two -- the extra source(s) would otherwise be silently dropped with no file and no gap of their own"));
                return null;
            }
            return PlanMergeJoin(taskName, pipeline, mergeJoinComponent, gaps);
        }

        // Same carve-out, for a genuinely multi-independent-source Microsoft.Merge/UnionAll --
        // gap-audit Phase 3.6 (2026-09-02), widened in Phase 7 (2026-09-16) to also exclude an
        // SCD upstream: the one real evidenced SCD package's own Union All converges its New and
        // (post-command) Historical branches -- a "diverge-then-reconverge from one shared
        // upstream source" shape exactly like Conditional Split/Multicast's own, just with SCD as
        // the diverging component -- and is fully handled by PlanScd/ResolveBranch's own forward
        // walk (reached later, below). Missing this originally made a real SCD flow's Union All
        // get wrongly intercepted here instead of ever reaching PlanScd, caught only by actually
        // generating the real-shape SCD fixture end to end, not by any gap-count report. Gated on
        // there being NO Conditional Split/Multicast/SCD anywhere in this pipeline: every
        // already-closed "diverge-then-reconverge from one shared upstream source" UnionAll shape
        // (2026-08-27/28) always has one of those feeding it, and is already fully handled by
        // ResolveBranch's own forward pass-through walk (reached later, via
        // PlanConditionalSplit/Multicast/PlanScd below) -- letting THIS check fire
        // for that shape too would wrongly intercept it: ResolveUnionSide's own backward walk
        // expects a real source/Sort/Data-Conversion feeding each input, not a Conditional
        // Split's own per-branch output, and would report a confusing, wrong gap instead of
        // falling through to the already-working resolution.
        // The OUTERMOST union: with a Union feeding (via Sort) another Union, only the last one is the
        // flow's own; the inner one is resolved as a nested side by ResolveUnionSide.
        var allUnions = pipeline.Components.Where(c => c.ComponentClassId is "Microsoft.Merge" or "Microsoft.UnionAll").ToList();
        var unionComponent = allUnions.FirstOrDefault(u => !allUnions.Any(o => o.RefId != u.RefId && ComponentReachesForward(pipeline, u, o)))
            ?? allUnions.FirstOrDefault();
        var hasSplitOrMulticastUpstream = pipeline.Components.Any(c => c.ComponentClassId is "Microsoft.ConditionalSplit" or "Microsoft.Multicast" or "Microsoft.SCD");
        if (unionComponent is not null && !hasSplitOrMulticastUpstream)
        {
            var unionPlan = PlanUnion(taskName, pipeline, unionComponent, gaps);
            if (unionPlan?.Union is null) return null; // PlanUnion already added the reason
            // A Union's own Sides only ever account for the source components it actually
            // resolved a backward walk to -- if the pipeline has MORE source components than
            // that, at least one is unrelated to this Union entirely and would otherwise vanish
            // silently, exactly like the disposable fixture built to prove this.
            var accountedSources = CountLeafSources(unionPlan.Union);
            if (sourceComponents.Count > accountedSources)
            {
                var names = string.Join(", ", sourceComponents.Select(c => c.Name));
                gaps.Add(new GenerationGap(taskName,
                    $"this Data Flow Task has {sourceComponents.Count} source components ({names}) but Merge/UnionAll '{unionComponent.Name}' only accounts for {accountedSources} of them -- the extra source(s) would otherwise be silently dropped with no file and no gap of their own"));
                return null;
            }
            return unionPlan;
        }

        // More than one source component in a single Data Flow Task means something merges them
        // (Merge/Merge Join/Union All feeding a single destination directly, not via a
        // Conditional Split -- that shape has its own chain-walking gate in ResolveBranch) --
        // discovered as a real, previously-SILENT failure: RBC_Demo_ETL's own
        // DFT_SortAndMergeJoin (a Merge Join over two Flat File Sources) used to pick just the
        // FIRST source found here, generate a row type from only ITS columns, and report no gap
        // at all -- only failing at BUILD time with a confusing "row type has no definition for
        // 'Email'" once Data Conversion support (2026-08-28) removed the ONE OTHER reason this
        // flow used to fail to translate. Caught by actually building the regenerated real
        // package's whole solution, not by the gap-count report alone. A single Data Flow Task
        // with two UNRELATED source/destination pairs (SyntheticParallelShapes.dtsx's own
        // DFT_DirectCopy) is also caught here, one step earlier than its pre-existing
        // "no Derived Column found" gate -- still correctly gapped, just with a clearer reason.
        if (sourceComponents.Count > 1)
        {
            var names = string.Join(", ", sourceComponents.Select(c => c.Name));
            gaps.Add(new GenerationGap(taskName,
                $"this Data Flow Task has {sourceComponents.Count} source components ({names}) -- a merge/join across multiple sources (or multiple independent source/destination pairs) is not supported yet"));
            return null;
        }

        var flatFileSource = pipeline.Components.FirstOrDefault(c => c.ComponentClassId == "Microsoft.FlatFileSource");
        var excelSource = pipeline.Components.FirstOrDefault(c => c.ComponentClassId == "Microsoft.ExcelSource");
        var xmlSourceComponent = pipeline.Components.FirstOrDefault(c => c.XmlSource is not null);
        if (xmlSourceComponent is not null)
        {
            // Deliberately scoped to the one evidenced flat, single-rowset shape (see
            // XmlSourcePayload's own doc comment) -- more than one non-error output means a
            // hierarchical/multi-rowset XML schema this tool's own XmlRowSource has no way to
            // represent (it reads exactly one repeating element into exactly one row type).
            var nonErrorOutputs = xmlSourceComponent.Outputs.Where(o => o.IsErrorOut != true).ToList();
            if (nonErrorOutputs.Count > 1)
            {
                gaps.Add(new GenerationGap(taskName,
                    $"XML Source '{xmlSourceComponent.Name}' declares {nonErrorOutputs.Count} non-error outputs -- a hierarchical/multi-rowset XML schema is not supported yet, only one flat, single-repeating-element rowset"));
                return null;
            }
            if (xmlSourceComponent.XmlSource!.AccessModeRaw is not (null or 0))
            {
                gaps.Add(new GenerationGap(taskName,
                    $"XML Source '{xmlSourceComponent.Name}' has AccessMode={xmlSourceComponent.XmlSource!.AccessModeRaw} -- only a literal design-time XMLData path (AccessMode=0/Default) is supported yet, not a variable-driven path/document"));
                return null;
            }
            if (string.IsNullOrEmpty(xmlSourceComponent.XmlSource!.XmlDataPath))
            {
                gaps.Add(new GenerationGap(taskName,
                    $"XML Source '{xmlSourceComponent.Name}' has no XMLData (literal file path) to read from -- XMLDataVariable ('{xmlSourceComponent.XmlSource!.XmlDataVariable}') is driven by a variable, which has no runtime-config mapping yet"));
                return null;
            }
        }
        // OLE DB Source or ADO NET Source (Microsoft.DataReaderSourceAdapter, discriminated by
        // payload not ComponentClassId -- see AdoNetSourcePayload's own doc comment) -- either
        // way, a SQL-based source BuildSqlFlowSource resolves generically from here.
        var oleDbSource = pipeline.Components.FirstOrDefault(SourceInfo.IsSqlSource);
        var derivedColumn = pipeline.Components.FirstOrDefault(c => c.ComponentClassId == "Microsoft.DerivedColumn");
        var dataConversion = pipeline.Components.FirstOrDefault(c => c.ComponentClassId == "Microsoft.DataConvert");
        var copyMap = pipeline.Components.FirstOrDefault(c => c.ComponentClassId == "Microsoft.CopyMap");
        var lookup = pipeline.Components.FirstOrDefault(c => c.ComponentClassId == "Microsoft.Lookup");
        var conditionalSplitComponent = pipeline.Components.FirstOrDefault(c => c.ComponentClassId == "Microsoft.ConditionalSplit");

        AggregatePlan? aggregate = null;
        var aggregateComponent = pipeline.Components.FirstOrDefault(c => c.ComponentClassId == "Microsoft.Aggregate");
        if (aggregateComponent is not null)
        {
            aggregate = PlanAggregate(taskName, pipeline, aggregateComponent, gaps);
            if (aggregate is null) return null; // PlanAggregate already added the gap
        }

        ConditionalSplitPlan? conditionalSplit = null;
        // A split fed straight from a Multicast output is planned by PlanMulticast as a nested split.
        if (conditionalSplitComponent is not null && !IsSplitBehindMulticast(pipeline, conditionalSplitComponent))
        {
            conditionalSplit = PlanConditionalSplit(taskName, pipeline, conditionalSplitComponent, gaps);
            if (conditionalSplit is null) return null; // PlanConditionalSplit already added the gap
        }

        // Mutually exclusive with Conditional Split -- only looked for when no split was found,
        // matching every real evidenced flow (each has one or the other, never both).
        MulticastPlan? multicast = null;
        if (conditionalSplit is null)
        {
            // The ROOT Multicast: one not fed by another Multicast's output (chained ones are flattened).
            var allMulticasts = pipeline.Components.Where(c => c.ComponentClassId == "Microsoft.Multicast").ToList();
            var multicastComponent = allMulticasts.FirstOrDefault(m => !allMulticasts.Any(o => o != m
                    && o.Outputs.Any(out1 => FindDirectMulticast(pipeline, out1)?.RefId == m.RefId)))
                ?? allMulticasts.FirstOrDefault();
            if (multicastComponent is not null)
            {
                multicast = PlanMulticast(taskName, pipeline, multicastComponent, gaps);
                if (multicast is null) return null; // PlanMulticast already added the gap
            }
        }

        // Phase 7 of the unsupported-component-types plan. Mutually exclusive with Conditional
        // Split/Multicast the same way they are with each other -- an SCD is a fourth routing
        // mechanism, and no evidenced flow carries two. Resolved BEFORE PctSampling purely to keep
        // this chain in the order the fields are declared; the three never co-occur anyway.
        ScdPlan? scd = null;
        if (conditionalSplit is null && multicast is null)
        {
            var scdComponent = pipeline.Components.FirstOrDefault(c => c.ComponentClassId == "Microsoft.SCD");
            if (scdComponent is not null)
            {
                scd = PlanScd(taskName, pipeline, scdComponent, gaps);
                if (scd is null) return null; // PlanScd already added the gap
            }
        }

        // Mutually exclusive with both Conditional Split and Multicast, same reasoning -- no real
        // evidenced package has more than one of the three routing mechanisms in a single flow.
        PctSamplingPlan? pctSampling = null;
        if (conditionalSplit is null && multicast is null && scd is null)
        {
            var pctSamplingComponent = pipeline.Components.FirstOrDefault(c => c.ComponentClassId == "Microsoft.PctSampling");
            if (pctSamplingComponent is not null)
            {
                pctSampling = PlanPctSampling(taskName, pipeline, pctSamplingComponent, gaps);
                if (pctSampling is null) return null; // PlanPctSampling already added the gap
            }
        }

        // Scoped to the plain single-source/single-destination shape only -- a Conditional
        // Split/Multicast/PctSampling branch's own mid-chain RowCount (as opposed to the
        // already-handled discarded-dead-end case) is left to ResolveBranch's existing generic
        // "not supported" fallthrough, unevidenced and unchanged by this round.
        List<RowCountPlan>? rowCounts = null;
        if (conditionalSplit is null && multicast is null && pctSampling is null && scd is null)
        {
            rowCounts = ResolveRowCounts(taskName, pipeline, gaps);
            if (rowCounts is null) return null; // ResolveRowCounts already added the gap
        }

        var destination = scd is not null
            // The first live branch that actually has one. An SCD whose every live branch is
            // update-only (all OLE DB Commands, no destination at all -- legal, and exactly what a
            // pure Type-1 dimension load looks like) leaves this null and falls through to the
            // placeholder below, the same convention an OLE DB Command flow already uses.
            ? scd.LiveBranches().Select(b => b.Branch.Destination).FirstOrDefault(d => d is not null) ?? scd.Component

            : conditionalSplit is not null
            // The default branch (resolved last) unless it is discarded (an unconnected split
            // output) -- then the last branch that actually has a destination.
            ? conditionalSplit.Branches.LastOrDefault(b => b.Destination is not null)?.Destination
            : multicast is not null
                // Not simply [^1] any more -- a discarded (RowCount-dead-end) branch's own
                // Destination is null, and for the one real evidenced shape (LKP_Country's own
                // Multicast) that discarded branch IS the last one declared. Picking the first
                // NON-null destination is behaviorally identical to [^1] for every flow that
                // predates discard support (every branch there already had a real destination).
                ? multicast.Branches.Select(b => b.Destination).FirstOrDefault(d => d is not null)
                : pctSampling is not null
                    ? pctSampling.Sampled.Destination // never null -- PlanPctSampling requires a real destination for both branches
                    : SelectPrimaryDestination(pipeline, pipeline.Components.Where(c => c.ComponentClassId == "Microsoft.OLEDBDestination").ToList())
                        ?? SelectPrimaryDestination(pipeline, pipeline.Components.Where(c => c.AdoNetDestination is not null).ToList())
                        ?? SelectPrimaryDestination(pipeline, pipeline.Components.Where(c => c.ComponentClassId == "Microsoft.FlatFileDestination").ToList());

        if (destination is null)
        {
            // No bulk-insert-shaped destination -- before giving up, check for the OTHER real
            // evidenced flow terminus: an OLE DB Command, which IS its own sink (one parameterized
            // SQL execution per row, no destination table at all). Only tried when the ordinary
            // destination search already failed, so every existing destination-based flow is
            // completely unaffected.
            var commandComponents = pipeline.Components.Where(c => c.ComponentClassId == "Microsoft.OLEDBCommand").ToList();
            // multicast must also be checked null here now -- a Multicast whose every branch is
            // discarded (no live branch at all) leaves `destination` null without implying no
            // Multicast was found, unlike before discard support existed. pctSampling is checked
            // for the identical reason, added Phase 4 of the unsupported-component-types plan --
            // though a PctSampling flow never leaves `destination` null in practice (both its
            // branches always resolve to a real destination, unlike Multicast's discard case),
            // this keeps the guard symmetric rather than relying on that.
            //
            // aggregate is null was added 2026-09-06 by the same third independent review that
            // found the Merge Join/Union bug above -- without it, an Aggregate co-present with a
            // destination-less OLE DB Command produced a DataFlowPlan carrying BOTH Aggregate and
            // OleDbCommand, and PackageGenerator's dispatch (which checks Aggregate first) would
            // build an Aggregate flow with a stray flow.OleDbCommand it never reads. This
            // currently fails SAFELY only by accident (DestinationInfo.IsFastLoadConfigured
            // happens to always return false for an OLE DB Command component, since it has no
            // destination side at all) -- confirmed via a disposable fixture reproducing this
            // exact shape. Explicit now, not relying on that incidental behavior: this shape
            // falls through to the generic "no destination found" gap below instead.
            // scd is null added Phase 7: an SCD flow's own branches routinely terminate in OLE DB
            // Commands (a Type 1 in-place UPDATE has no destination table at all), and those are
            // already fully accounted for by PlanScd's own branch resolution -- letting them also
            // be picked up here as a standalone command-only flow would build a DataFlowPlan
            // carrying both, and PackageGenerator's dispatch would generate the wrong one.
            if (commandComponents.Count == 1 && conditionalSplit is null && multicast is null && pctSampling is null && aggregate is null && scd is null)
            {
                var oleDbCommandPlan = ResolveOleDbCommand(taskName, commandComponents[0], gaps);
                if (oleDbCommandPlan is null) return null; // ResolveOleDbCommand already added the gap
                // Multicast/PctSampling are never populated here -- destination being null
                // already implies neither was found, per the mutual-exclusion checks above.
                return new DataFlowPlan(taskName, pipeline, flatFileSource, oleDbSource, derivedColumn, lookup,
                    conditionalSplit, commandComponents[0], dataConversion, CopyMap: copyMap, ExcelSource: excelSource, OleDbCommand: oleDbCommandPlan, Aggregate: aggregate, RowCounts: rowCounts, XmlSource: xmlSourceComponent);
            }

            // A flow with no sink whose only job is counting: Source -> Row Count (-> Row Count ...). Read
            // the source, count the rows into the variable(s), discard. Only when the pipeline is exactly one
            // source plus Row Counts, so a count can never sit behind a filter/transform this tool skipped.
            if (commandComponents.Count == 0 && conditionalSplit is null && multicast is null && pctSampling is null && aggregate is null && scd is null
                && rowCounts is { Count: > 0 }
                && pipeline.Components.Count(c => c.ComponentClassId != "Microsoft.RowCount") == 1
                && pipeline.Components.Single(c => c.ComponentClassId != "Microsoft.RowCount").Inputs.Count == 0)
            {
                var terminal = rowCounts.Select(r => r.Component).FirstOrDefault(c => !pipeline.Paths.Any(p => c.Outputs.Any(o => o.RefId == p.StartId)))
                    ?? rowCounts[0].Component;
                return new DataFlowPlan(taskName, pipeline, flatFileSource, oleDbSource, derivedColumn, lookup,
                    conditionalSplit, terminal, dataConversion, CopyMap: copyMap, ExcelSource: excelSource,
                    OleDbCommand: new OleDbCommandPlan(terminal, "", []), Aggregate: aggregate, RowCounts: rowCounts, XmlSource: xmlSourceComponent);
            }

            gaps.Add(new GenerationGap(taskName,
                "no OLE DB Destination, ADO NET Destination, Flat File Destination, or OLE DB Command found in this Data Flow Task -- only [Flat File Source|OLE DB Source|ADO NET Source|Excel Source] -> [Derived Column] -> [OLE DB Destination|ADO NET Destination|Flat File Destination|OLE DB Command] is supported yet"));
            return null;
        }

        // Scoped to the plain single-source/single-destination shape only -- a Conditional
        // Split/Multicast branch's own Sort is a different, already-handled shape
        // (ResolveBranch's own pass-through widening), and a Lookup/Aggregate flow's own
        // destination-row-type resolution is different enough (RBC_Demo_ETL has no evidenced
        // Lookup/Aggregate+Sort combination) that a stray Sort there is left alone rather than
        // guessed at.
        SortKeyPlan? sortKey = null;
        if (conditionalSplit is null && multicast is null && pctSampling is null && aggregate is null && lookup is null && scd is null)
        {
            var (hasGap, resolvedSort) = ResolveStandaloneSort(taskName, pipeline, destination, gaps);
            if (hasGap) return null; // ResolveStandaloneSort already added the gap
            sortKey = resolvedSort;
        }

        // Scoped to the plain single-source/single-destination shape only, same reasoning as
        // SortKey above -- a Conditional Split/Multicast branch's own error-redirect destination
        // is unevidenced and left alone rather than guessed at.
        ErrorRedirectPlan? errorRedirect = null;
        if (conditionalSplit is null && multicast is null && pctSampling is null && scd is null)
        {
            var (hasGap, resolved) = ResolveErrorRedirect(taskName, pipeline, destination, gaps);
            if (hasGap) return null; // ResolveErrorRedirect already added the gap
            errorRedirect = resolved;
        }

        // Real client shape (MFDBUpdate.dtsx), scoped the same way as SortKey/ErrorRedirect above
        // -- a Conditional Split/Multicast/PctSampling/SCD branch's own Flat File Source error
        // output is unevidenced and left as a named gap rather than guessed at if ever
        // encountered, not resolved here.
        FlatFileErrorOutputPlan? flatFileErrorOutput = null;
        if (flatFileSource is not null && conditionalSplit is null && multicast is null && pctSampling is null && scd is null)
        {
            var (hasGap, resolved) = ResolveFlatFileErrorOutput(taskName, pipeline, flatFileSource, gaps);
            if (hasGap) return null; // ResolveFlatFileErrorOutput already added the gap
            flatFileErrorOutput = resolved;
        }

        // General defensive check, closing the bug CLASS this whole feature exists to fix, not
        // just the one shape above: a destination component in this pipeline that is neither the
        // resolved primary destination nor its own error-redirect destination would otherwise
        // silently vanish with no file and no gap -- exactly what happened to the real
        // OLEDST_StagingErrors before this round existed. Mirrors the wording/placement of the
        // existing multi-SOURCE gates earlier in this method. Scoped the same way as the two
        // checks above -- Conditional Split/Multicast/PctSampling already account for every one
        // of their own branch destinations individually.
        if (conditionalSplit is null && multicast is null && pctSampling is null && scd is null)
        {
            var allDestinations = pipeline.Components.Where(c =>
                c.ComponentClassId is "Microsoft.OLEDBDestination" or "Microsoft.FlatFileDestination"
                || c.AdoNetDestination is not null).ToList();
            var accountedRefIds = new HashSet<string> { destination.RefId };
            if (errorRedirect is not null) accountedRefIds.Add(errorRedirect.ErrorDestinationComponent.RefId);
            if (flatFileErrorOutput is not null) accountedRefIds.Add(flatFileErrorOutput.ErrorDestination.RefId);
            var unaccounted = allDestinations.Where(c => !accountedRefIds.Contains(c.RefId)).ToList();
            if (unaccounted.Count > 0)
            {
                // Name the chain feeding each unaccounted destination, not just its own name --
                // found necessary from a real client report: this exact gap fired correctly for
                // a Flat File Source's own Error Output -> Script Component -> second OLE DB
                // Destination (a source-level error-row branch, structurally unlike the
                // destination-level ErrorRowDisposition=RedirectRow shape ResolveErrorRedirect
                // models above), but the bare "OLE DB Destination 1 left unresolved" wording gave
                // no hint a Script Component was involved at all -- read as "the tool silently
                // skipped the script task" rather than "the tool correctly refused this shape and
                // said so". DescribeUnresolvedDestinationChain makes that chain explicit in the
                // message itself, at no cost to every existing single-destination fixture (it
                // returns "" whenever the unaccounted destination's own input isn't fed by
                // anything this walk can resolve).
                var names = string.Join(", ", unaccounted.Select(c => $"'{c.Name}'{DescribeUnresolvedDestinationChain(pipeline, c)}"));
                gaps.Add(new GenerationGap(taskName,
                    $"this Data Flow Task has {allDestinations.Count} destination components but only {accountedRefIds.Count} are accounted for ({names} left unresolved) -- not supported"));
                return null;
            }
        }

        return new DataFlowPlan(taskName, pipeline, flatFileSource, oleDbSource, derivedColumn, lookup, conditionalSplit, destination, dataConversion, CopyMap: copyMap, ExcelSource: excelSource, Multicast: multicast, Aggregate: aggregate, RowCounts: rowCounts, SortKey: sortKey, ErrorRedirect: errorRedirect, PctSampling: pctSampling, XmlSource: xmlSourceComponent, Scd: scd, FlatFileErrorOutput: flatFileErrorOutput, ScriptSource: pipeline.Components.FirstOrDefault(SourceInfo.IsScriptSource));
    }

    /// <summary>Walks backward from an "unaccounted for" destination's own first input, through
    /// <see cref="PipelineSpec.Paths"/>, one component at a time, to describe what actually feeds
    /// it -- e.g. <c>" (fed from 'Flat File Source''s Error Output -> 'Script Component' -- a
    /// source's own error-row branch, not the main data path)"</c>. Capped at 8 hops, the same
    /// bound every other chain-walk in this file uses (see <see cref="ResolveBranch"/>), and gives
    /// up quietly -- returning <c>""</c> -- on a dangling/unresolvable input rather than guessing
    /// past it. Named explicitly so the gap this builds for is self-explanatory without reading
    /// this file: see the general defensive check immediately above for why the bare destination
    /// name alone was not enough.</summary>
    private static string DescribeUnresolvedDestinationChain(PipelineSpec pipeline, PipelineComponentSpec destination)
    {
        var upstream = new List<(PipelineComponentSpec Component, bool FedByErrorOutput)>();
        var current = destination;
        for (var hop = 0; hop < 8; hop++)
        {
            var input = current.Inputs.FirstOrDefault();
            if (input is null) break; // a source -- nothing further upstream to walk

            var path = pipeline.Paths.FirstOrDefault(p => p.EndId == input.RefId);
            if (path is null) break; // dangling input, nothing more to report

            var producer = pipeline.Components.FirstOrDefault(c => c.Outputs.Any(o => o.RefId == path.StartId));
            if (producer is null) break;

            var producingOutput = producer.Outputs.First(o => o.RefId == path.StartId);
            upstream.Add((producer, producingOutput.IsErrorOut == true));
            current = producer;
        }

        if (upstream.Count == 0) return "";

        upstream.Reverse(); // source-first order, matching how a reader would trace the diagram
        var sawErrorOutput = upstream.Any(u => u.FedByErrorOutput);
        var names = string.Join(" -> ", upstream.Select(u =>
            u.FedByErrorOutput ? $"'{u.Component.Name}''s Error Output" : $"'{u.Component.Name}'"));
        return sawErrorOutput
            ? $" (fed from {names} -- a source's own error-row branch, not the main data path)"
            : $" (fed from {names})";
    }

    /// <summary>Picks the primary destination among candidates of the SAME destination type --
    /// the one whose own input is NOT itself fed by another destination's error output. A bare
    /// <c>FirstOrDefault</c> here (what this method replaced) picks whichever component happens
    /// to sort first alphabetically -- <c>PipelineSpec.Components</c>'s own deterministic-output
    /// convention, confirmed by reading <see cref="PipelineFlowOrder"/>'s own doc comment, not
    /// XML document order. Confirmed to matter for real, not hypothetical: the real evidenced
    /// case (<c>OLEDST_StagingCustomers</c>/<c>OLEDST_StagingErrors</c>) only ever "worked" by
    /// alphabetical coincidence ("StagingC" sorts before "StagingE") -- a fixture built to prove
    /// this feature, named the other way round (<c>OLEDST_Target</c>/<c>OLEDST_Errors</c>),
    /// picked the ERROR table as "the" destination instead, caught immediately by the general
    /// multi-destination gap this same round added. Falls back to a bare
    /// <c>FirstOrDefault</c>-equivalent when candidates can't be distinguished this way (0 or 1
    /// candidate, or 2+ with neither redirect-fed -- an unevidenced shape this method does not
    /// try to arbitrate) -- every existing single-destination fixture/real package is completely
    /// unaffected.</summary>
    private static PipelineComponentSpec? SelectPrimaryDestination(PipelineSpec pipeline, List<PipelineComponentSpec> candidates)
    {
        if (candidates.Count <= 1) return candidates.FirstOrDefault();

        var errorOutputRefIds = new HashSet<string>(pipeline.Components
            .SelectMany(c => c.Outputs.Where(o => o.IsErrorOut == true))
            .Select(o => o.RefId));
        var redirectTargetInputRefIds = new HashSet<string>(pipeline.Paths
            .Where(p => errorOutputRefIds.Contains(p.StartId))
            .Select(p => p.EndId));

        return candidates.FirstOrDefault(c => !c.Inputs.Any(i => redirectTargetInputRefIds.Contains(i.RefId)))
            ?? candidates[0];
    }

    /// <summary>Resolves a destination's own error-redirect target
    /// (<c>ErrorRowDisposition=RedirectRow</c> on its input), if any -- RBC_Demo_ETL's own real
    /// DFT_LoadCustomers shape (<c>OLEDST_StagingCustomers -&gt; OLEDST_StagingErrors</c>),
    /// silently dropped before this round existed (see CLAUDE.md's own account). Returns
    /// <c>(false, null)</c> when the destination has no redirect configured at all -- every
    /// existing, already-verified single-destination fixture is completely unaffected. Returns
    /// <c>(true, null)</c> -- a gap already added -- when redirect IS configured but cannot be
    /// safely resolved: no error output on the destination, no downstream path from it, or the
    /// resolved target is not itself a supported destination type. Never guesses a target.
    ///
    /// Resolution needs no new model/reader work at all: an error-output path is modeled through
    /// the exact same generic <c>PipelineOutputSpec</c>/<c>PipelinePathSpec</c> structures as any
    /// other path (confirmed by reading <c>PipelineReader.Read</c> directly -- every &lt;path&gt;
    /// is read unconditionally, with no special-casing for one that happens to start at an error
    /// output). This is the same two-step lookup <see cref="ResolveBranch"/> already uses for a
    /// Conditional Split/Multicast case output, just walked forward from an ERROR output instead
    /// -- no existing call site in this file ever did that before now; every prior
    /// <c>IsErrorOut</c> check only EXCLUDES it when picking a component's main output.</summary>
    private static (bool HasGap, ErrorRedirectPlan? Plan) ResolveErrorRedirect(
        string taskName, PipelineSpec pipeline, PipelineComponentSpec destination, List<GenerationGap> gaps)
    {
        var input = destination.Inputs.FirstOrDefault();
        if (input?.ErrorRowDisposition != "RedirectRow") return (false, null);

        var errorOutput = destination.Outputs.FirstOrDefault(o => o.IsErrorOut == true);
        if (errorOutput is null)
        {
            gaps.Add(new GenerationGap(taskName,
                $"'{destination.Name}' has ErrorRowDisposition=RedirectRow but no error output of its own -- not supported"));
            return (true, null);
        }

        var path = pipeline.Paths.FirstOrDefault(p => p.StartId == errorOutput.RefId);
        var errorDestination = path is null ? null : pipeline.Components.FirstOrDefault(c => c.Inputs.Any(i => i.RefId == path.EndId));
        if (errorDestination is null)
        {
            gaps.Add(new GenerationGap(taskName,
                $"'{destination.Name}' has ErrorRowDisposition=RedirectRow but its error output has no downstream path -- not supported"));
            return (true, null);
        }

        var isSupportedDestinationType = errorDestination.ComponentClassId is "Microsoft.OLEDBDestination" or "Microsoft.FlatFileDestination"
            || errorDestination.AdoNetDestination is not null;
        if (!isSupportedDestinationType)
        {
            gaps.Add(new GenerationGap(taskName,
                $"'{destination.Name}' redirects its error output to '{errorDestination.Name}' ({errorDestination.ComponentClassId}), which is not a supported destination type -- not supported"));
            return (true, null);
        }

        return (false, new ErrorRedirectPlan(errorDestination));
    }

    /// <summary>Resolves a Flat File Source's own error output -- a real client shape
    /// (MFDBUpdate.dtsx): at least one main-output column configured for
    /// ErrorRowDisposition/TruncationRowDisposition=RedirectRow, routed (directly, or through
    /// exactly one Script Component) into a second destination. Returns <c>(false, null)</c> when
    /// NOTHING on the main output is configured this way -- every existing, already-verified
    /// fixture with no error-output redirect is completely unaffected. Returns <c>(true, null)</c>
    /// -- a gap already added -- when redirect IS configured but cannot be safely resolved.
    ///
    /// <para>Deliberately scoped to EXACTLY "zero or one intermediate component, and if one, it
    /// must be a Script Component" -- the only evidenced shape. A general multi-hop chain-walk
    /// (the way <see cref="ResolveBranch"/> walks through Derived Column/Sort/Merge/UnionAll for a
    /// Conditional Split/Multicast branch) is NOT attempted here: nothing evidences a Derived
    /// Column or Sort sitting between a Flat File Source's error output and its destination, and
    /// guessing that shape works the same way would be exactly the kind of unevidenced
    /// generalization this tool's own "gaps not guesses" discipline refuses. Any OTHER intermediate
    /// component type, or a chain longer than one hop, is a named gap instead.</para></summary>
    private static (bool HasGap, FlatFileErrorOutputPlan? Plan) ResolveFlatFileErrorOutput(
        string taskName, PipelineSpec pipeline, PipelineComponentSpec flatFileSource, List<GenerationGap> gaps)
    {
        var errorOutput = flatFileSource.Outputs.FirstOrDefault(o => o.IsErrorOut == true);
        if (errorOutput is null) return (false, null);

        var mainOutput = flatFileSource.Outputs.FirstOrDefault(o => o.IsErrorOut != true);
        var anyColumnConfiguredForRedirect = mainOutput?.Columns.Any(c =>
            c.ErrorRowDisposition == "RedirectRow" || c.TruncationRowDisposition == "RedirectRow") ?? false;
        if (!anyColumnConfiguredForRedirect) return (false, null);

        var firstPath = pipeline.Paths.FirstOrDefault(p => p.StartId == errorOutput.RefId);
        var firstHop = firstPath is null ? null : pipeline.Components.FirstOrDefault(c => c.Inputs.Any(i => i.RefId == firstPath.EndId));
        if (firstHop is null)
        {
            gaps.Add(new GenerationGap(taskName,
                $"Flat File Source '{flatFileSource.Name}' has at least one column configured for error-row redirection but its error output has no downstream path -- not supported"));
            return (true, null);
        }

        bool IsSupportedDestinationType(PipelineComponentSpec c) =>
            c.ComponentClassId is "Microsoft.OLEDBDestination" or "Microsoft.FlatFileDestination" || c.AdoNetDestination is not null;

        if (IsSupportedDestinationType(firstHop))
            return (false, new FlatFileErrorOutputPlan(flatFileSource, firstHop, ScriptComponent: null));

        if (firstHop.ScriptComponent is not null)
        {
            var scriptMainOutput = firstHop.Outputs.FirstOrDefault(o => o.IsErrorOut != true);
            var secondPath = scriptMainOutput is null ? null : pipeline.Paths.FirstOrDefault(p => p.StartId == scriptMainOutput.RefId);
            var secondHop = secondPath is null ? null : pipeline.Components.FirstOrDefault(c => c.Inputs.Any(i => i.RefId == secondPath.EndId));
            if (secondHop is not null && IsSupportedDestinationType(secondHop))
                return (false, new FlatFileErrorOutputPlan(flatFileSource, secondHop, ScriptComponent: firstHop));

            gaps.Add(new GenerationGap(taskName,
                $"Flat File Source '{flatFileSource.Name}''s error output routes through Script Component '{firstHop.Name}' to {(secondHop is null ? "no further downstream path" : $"'{secondHop.Name}' ({secondHop.ComponentClassId}), which is not a supported destination type")} -- not supported"));
            return (true, null);
        }

        gaps.Add(new GenerationGap(taskName,
            $"Flat File Source '{flatFileSource.Name}''s error output routes to '{firstHop.Name}' ({firstHop.ComponentClassId}) -- only a direct route to a destination, or one through a single Script Component, is supported yet"));
        return (true, null);
    }

    /// <summary>Detects a standalone <c>Microsoft.Sort</c> in the plain (non-Conditional-Split,
    /// non-Multicast, non-Lookup, non-Aggregate, non-Merge-Join) single-destination flow shape
    /// and resolves its single ascending sort key -- gap-audit Phase 3.5 (2026-09-02). Returns
    /// <c>(false, null)</c> (no gap, nothing to apply) when no Sort exists in this pipeline at
    /// all, so every existing, already-verified fixture with no Sort is completely unaffected.
    /// Returns <c>(true, null)</c> -- a gap already added to <paramref name="gaps"/> -- when a
    /// Sort exists but cannot be safely reproduced: more than one Sort, an unresolvable/
    /// multi-column key, or a Sort whose own output does not provably reach the resolved
    /// destination. Silently proceeding in any of those cases would repeat the exact silent-drop
    /// bug this round fixes (confirmed real by generating a fixture with this shape BEFORE this
    /// method existed: a plain unconditional read, no ordering applied, no gap reported).</summary>
    private static (bool HasGap, SortKeyPlan? Sort) ResolveStandaloneSort(
        string taskName, PipelineSpec pipeline, PipelineComponentSpec destination, List<GenerationGap> gaps)
    {
        var sorts = pipeline.Components.Where(c => c.ComponentClassId == "Microsoft.Sort").ToList();
        if (sorts.Count == 0) return (false, null);

        if (sorts.Count > 1)
        {
            gaps.Add(new GenerationGap(taskName,
                $"this Data Flow Task has {sorts.Count} Sort components -- only exactly one, applying to the flow's own destination, is supported"));
            return (true, null);
        }

        var sort = sorts[0];
        if (!ComponentReachesForward(pipeline, sort, destination))
        {
            gaps.Add(new GenerationGap(taskName,
                $"Sort '{sort.Name}' does not lead to this flow's own resolved destination '{destination.Name}' -- not supported"));
            return (true, null);
        }

        // EliminateDuplicates=true makes the Sort drop duplicate rows. The standalone sorting
        // wrapper only orders, so generating it would silently keep rows SSIS removes.
        if (sort.Properties.Any(pr => pr.Name == "EliminateDuplicates"
                && string.Equals(pr.Value, "true", StringComparison.OrdinalIgnoreCase)))
        {
            gaps.Add(new GenerationGap(taskName,
                $"Sort '{sort.Name}' has EliminateDuplicates=true -- a standalone distinct Sort is not supported (only ordering is reproduced); generating it would keep duplicate rows SSIS removes"));
            return (true, null);
        }

        return ResolveSortKeyForComponent(taskName, sort, gaps);
    }

    /// <summary>Resolves ONE <c>Microsoft.Sort</c> component's own single ascending key --
    /// extracted from <see cref="ResolveStandaloneSort"/> (gap-audit Phase 3.5) so
    /// <see cref="ResolveUnionSide"/> (gap-audit Phase 3.6, a <c>Microsoft.Merge</c> side's own
    /// upstream Sort) can reuse the identical resolution rather than duplicating it. Callers
    /// that need a reachability check first (e.g. <see cref="ResolveStandaloneSort"/>'s own
    /// "does this Sort lead to the resolved destination") do that BEFORE calling this -- this
    /// method only ever resolves the key itself.</summary>
    private static (bool HasGap, SortKeyPlan? Sort) ResolveSortKeyForComponent(
        string taskName, PipelineComponentSpec sort, List<GenerationGap> gaps)
    {
        var keys = sort.Sort?.Keys ?? [];
        if (keys.Count != 1)
        {
            gaps.Add(new GenerationGap(taskName,
                $"Sort '{sort.Name}' has {keys.Count} sort key(s) -- only exactly one (ascending) is supported"));
            return (true, null);
        }

        var keyColumn = sort.Outputs.SelectMany(o => o.Columns).FirstOrDefault(c => c.Name == keys[0].ColumnName);
        var keyClrType = keyColumn?.DataType is null ? null : SsisPipelineTypeMap.Resolve(keyColumn.DataType);
        if (keyColumn is null || keyClrType is null)
        {
            gaps.Add(new GenerationGap(taskName,
                $"Sort '{sort.Name}''s own key column '{keys[0].ColumnName}' could not be resolved to a known CLR type"));
            return (true, null);
        }

        return (false, new SortKeyPlan(sort, keys[0].ColumnName, keyClrType));
    }

    /// <summary>Breadth-first walk forward from <paramref name="from"/>'s own non-error output(s)
    /// through the pipeline's <c>&lt;paths&gt;</c> to see whether <paramref name="target"/> is
    /// reachable, hopping through any number of intermediate components (Derived Column, Data
    /// Conversion, another Sort, etc.) -- deliberately generic rather than special-cased to a
    /// known list of "pass-through" component types, since this only answers a structural
    /// reachability question, never a value-resolution one (that stays with the existing,
    /// unmodified name-based column resolution every destination emitter already uses).</summary>
    private static bool ComponentReachesForward(PipelineSpec pipeline, PipelineComponentSpec from, PipelineComponentSpec target)
    {
        var visited = new HashSet<string> { from.RefId };
        var queue = new Queue<string>(from.Outputs.Where(o => o.IsErrorOut != true).Select(o => o.RefId));

        while (queue.Count > 0)
        {
            var outputRefId = queue.Dequeue();
            foreach (var path in pipeline.Paths.Where(p => p.StartId == outputRefId))
            {
                var next = pipeline.Components.FirstOrDefault(c => c.Inputs.Any(i => i.RefId == path.EndId));
                if (next is null || !visited.Add(next.RefId)) continue;
                if (next.RefId == target.RefId) return true;

                foreach (var output in next.Outputs.Where(o => o.IsErrorOut != true)) queue.Enqueue(output.RefId);
            }
        }

        return false;
    }

    /// <summary>Resolves every <c>Microsoft.RowCount</c> in this flow's own pipeline into a
    /// <see cref="RowCountPlan"/> -- see <see cref="DataFlowPlan.RowCounts"/>'s own doc comment
    /// for the scope this is deliberately limited to. A RowCount with no (or empty)
    /// <c>VariableName</c> fails the whole flow, never silently dropping the side effect --
    /// unevidenced (every real instance seen so far declares one), but this tool never guesses a
    /// variable name.</summary>
    private static List<RowCountPlan>? ResolveRowCounts(string taskName, PipelineSpec pipeline, List<GenerationGap> gaps)
    {
        var rowCounts = new List<RowCountPlan>();
        foreach (var component in pipeline.Components.Where(c => c.ComponentClassId == "Microsoft.RowCount"))
        {
            var variableName = component.RowCount?.VariableName;
            if (string.IsNullOrEmpty(variableName))
            {
                gaps.Add(new GenerationGap(taskName, $"RowCount '{component.Name}' has no VariableName -- not supported"));
                return null;
            }

            rowCounts.Add(new RowCountPlan(component, variableName));
        }

        return rowCounts;
    }

    /// <summary>
    /// Resolves a <c>Microsoft.Aggregate</c> component into an <see cref="AggregatePlan"/> --
    /// built speculatively 2026-08-30 (Count only), widened 2026-09-02 (gap-audit Phase 3.3) to
    /// every measured AggregationType. Deliberately narrow: exactly one GroupBy column
    /// (AggregationType=0) plus one or more function columns (1=Count, 2=CountAll, 3=CountDistinct,
    /// 4=Sum, 5=Average, 6=Minimum, 7=Maximum -- see <c>AggregatePayload</c>'s own doc comment for
    /// how every raw value was measured), each resolved back to its own real source column name
    /// via <see cref="LineageBuilder"/>'s "Aggregate" edge kind -- except CountAll (2), which SSIS
    /// itself accepts with no <c>AggregationColumnId</c> at all (a genuine <c>COUNT(*)</c>,
    /// confirmed via a live object-model probe) and so is the one function column allowed to
    /// resolve with a null source. Any other raw AggregationType value, zero or more than one
    /// GroupBy column, or an unresolvable source reference for anything else is a generation gap,
    /// never a guess.
    /// </summary>
    private static AggregatePlan? PlanAggregate(string taskName, PipelineSpec pipeline, PipelineComponentSpec component, List<GenerationGap> gaps)
    {
        var payload = component.Aggregate;
        if (payload is null || payload.Columns.Count == 0)
        {
            gaps.Add(new GenerationGap(taskName, $"Aggregate '{component.Name}' has no output columns -- not supported"));
            return null;
        }

        var lineage = LineageBuilder.Build(pipeline);
        // A CountAll (2) column with no AggregationColumnId at all still gets one written by
        // SSIS -- a placeholder lineage reference (e.g. "#{Package\...\0:invalid}") that never
        // matches any real producer (confirmed real, gap-audit Phase 3.3, 2026-09-02: every
        // Aggregate output column persists this property unconditionally). LineageBuilder's own
        // MakeEdge resilience fallback (unrelated to this round) resolves an unmatched lineageId
        // to a sentinel FromComponentName of "(unresolved)" rather than dropping the edge -- so a
        // column-less CountAll's own "source" would otherwise resolve to that bogus placeholder
        // string instead of null. Recognized here, specific to this call site, rather than
        // widened generically -- every OTHER function type still correctly gaps on a genuinely
        // unresolvable reference via the same "(unresolved)" check.
        string? ResolveSourceColumnName(string outputColumnName)
        {
            var edge = lineage.Edges.FirstOrDefault(e =>
                e.Kind == "Aggregate" && e.ToComponentRefId == component.RefId && e.ToColumnName == outputColumnName);
            return edge is null || edge.FromComponentName == "(unresolved)" ? null : edge.FromColumnName;
        }

        var groupByColumns = payload.Columns.Where(c => c.AggregationTypeRaw == 0).ToList();
        var functionColumns = payload.Columns.Where(c => c.AggregationTypeRaw is >= 1 and <= 7).ToList();
        var otherColumns = payload.Columns.Where(c => c.AggregationTypeRaw is null or < 0 or > 7).ToList();

        if (otherColumns.Count > 0)
        {
            var names = string.Join(", ", otherColumns.Select(c => $"{c.OutputColumnName} (AggregationType={(c.AggregationTypeRaw?.ToString() ?? "(unknown)")})"));
            gaps.Add(new GenerationGap(taskName,
                $"Aggregate '{component.Name}' has column(s) using an unrecognized AggregationType: {names} -- only GroupBy (0), Count (1), CountAll (2), CountDistinct (3), Sum (4), Average (5), Minimum (6), and Maximum (7) are supported"));
            return null;
        }

        // Zero GroupBy columns (2026-12, measured against dtexec -- SyntheticAggregateNoGroupBy.dtsx):
        // the whole input is ONE group, so exactly one row is emitted -- including on EMPTY input
        // (CountAll/Count = 0), unlike a grouped Aggregate which emits nothing for no input.
        if (functionColumns.Count == 0)
        {
            gaps.Add(new GenerationGap(taskName,
                $"Aggregate '{component.Name}' has no aggregated column -- a GroupBy with nothing aggregated is not supported"));
            return null;
        }

        var resolvedGroupByColumns = new List<AggregateGroupByColumn>();
        foreach (var groupByCol in groupByColumns)
        {
            var groupBySource = ResolveSourceColumnName(groupByCol.OutputColumnName);
            if (groupBySource is null)
            {
                gaps.Add(new GenerationGap(taskName,
                    $"Aggregate '{component.Name}': GroupBy column '{groupByCol.OutputColumnName}' has no resolvable source column -- not supported"));
                return null;
            }
            resolvedGroupByColumns.Add(new AggregateGroupByColumn(groupByCol.OutputColumnName, groupBySource));
        }

        var functions = new List<AggregateFunctionSpec>();
        foreach (var col in functionColumns)
        {
            var rawType = col.AggregationTypeRaw!.Value;
            var source = ResolveSourceColumnName(col.OutputColumnName);
            if (source is null && rawType != 2) // CountAll (2) is the one function SSIS allows with no AggregationColumnId
            {
                gaps.Add(new GenerationGap(taskName,
                    $"Aggregate '{component.Name}': column '{col.OutputColumnName}' has no resolvable source column -- not supported"));
                return null;
            }
            var sourceClrType = source is null ? null : AggregateSourceClrType(component, source);
            var outputClrType = AggregateOutputClrType(component, col.OutputColumnName, rawType);
            if (outputClrType is null)
            {
                gaps.Add(new GenerationGap(taskName,
                    $"Aggregate '{component.Name}': output column '{col.OutputColumnName}' has no resolvable CLR type -- not supported"));
                return null;
            }
            if (rawType is >= 3 and <= 7)
            {
                // P2.3: the accumulator's own generic helper must accept the source CLR type.
                var allowed = rawType is 4 or 5 ? NumericAggregateClrTypes : rawType is 6 or 7 ? OrderableAggregateClrTypes : null;
                if (sourceClrType is null || (allowed is not null && !allowed.Contains(sourceClrType)))
                {
                    gaps.Add(new GenerationGap(taskName,
                        $"Aggregate '{component.Name}': column '{col.OutputColumnName}' (AggregationType={rawType}) reads a source whose CLR type '{sourceClrType ?? "(unresolved)"}' is not supported by this aggregation -- not supported"));
                    return null;
                }
            }
            functions.Add(new AggregateFunctionSpec(col.OutputColumnName, source, rawType, sourceClrType, outputClrType));
        }

        return new AggregatePlan(component, resolvedGroupByColumns, functions);
    }

    /// <summary>CLR types an accumulator's Sum/Average (P2.3) accepts -- the numeric
    /// <c>Etl.Core.Data.Sum&lt;T&gt;</c>/<c>AverageDouble&lt;T&gt;</c> constraint.</summary>
    internal static readonly HashSet<string> NumericAggregateClrTypes = new(new[] { "int", "long", "short", "byte", "sbyte", "float", "double", "decimal" });

    /// <summary>CLR types an accumulator's Min/Max (P2.3) accepts: the numerics plus the ordered
    /// non-numeric types (string is routed to MinRef/MaxRef by the emitter).</summary>
    internal static readonly HashSet<string> OrderableAggregateClrTypes = new(new[] { "int", "long", "short", "byte", "sbyte", "float", "double", "decimal", "string", "DateTime", "DateOnly" });

    /// <summary>The CLR type of the buffer column an Aggregate reads (its own input column's cached
    /// upstream type), or null when unmapped. Name-matched on the Aggregate's own input columns.</summary>
    private static string? AggregateSourceClrType(PipelineComponentSpec component, string sourceColumnName)
    {
        var input = component.Inputs.SelectMany(i => i.Columns).FirstOrDefault(c => c.CachedName == sourceColumnName);
        if (input?.CachedDataType is null) return null;
        return SsisPipelineTypeMap.Resolve(CsvRowEmitter.ToPipelineTypeKey(input.CachedDataType))?.ClrTypeName;
    }

    /// <summary>The CLR type of an Aggregate output property, exactly as <see cref="AggregateRowEmitter"/>
    /// declares it (nullable for Sum/Average/Min/Max, never for a non-string-nullable Count), or null.</summary>
    private static string? AggregateOutputClrType(PipelineComponentSpec component, string outputColumnName, int rawType)
    {
        var output = component.Outputs.FirstOrDefault(o => o.IsErrorOut != true);
        var column = output?.Columns.FirstOrDefault(c => c.Name == outputColumnName);
        if (column?.DataType is null) return null;
        var clr = SsisPipelineTypeMap.Resolve(column.DataType)?.ClrTypeName;
        if (clr is null) return null;
        var nullable = clr != "string" && AggregateRowEmitter.NullableAggregationTypes.Contains(rawType);
        return nullable ? clr + "?" : clr;
    }

    /// <summary>Resolves one <c>Microsoft.OLEDBCommand</c> component into an <see cref="OleDbCommandPlan"/>
    /// -- rewrites its raw SqlCommand text's <c>?</c> placeholders into EF Core's own "{0}", "{1}",
    /// ... positional raw-SQL syntax, matched against each input column's own bound external
    /// column (<see cref="OleDbCommandPayload.ColumnMappings"/>), ordered by that external
    /// column's own INDEX within the input's declared external-column list -- NOT by
    /// &lt;inputColumns&gt; declaration order, and NOT by parsing a name for an embedded number
    /// (see <see cref="OleDbCommandPlan"/>'s own doc comment for why both were tried and
    /// rejected). A non-empty ParameterMapping, a column with no resolvable external-column
    /// binding, a duplicate binding, non-contiguous positions, or a placeholder count that
    /// doesn't match the resolved binding count, is each a named gap -- none of these shapes is
    /// evidenced in any real package seen so far, and guessing would risk binding the wrong
    /// value to the wrong parameter.</summary>
    private static OleDbCommandPlan? ResolveOleDbCommand(string taskName, PipelineComponentSpec command, List<GenerationGap> gaps)
    {
        var payload = command.OleDbCommand;
        if (string.IsNullOrEmpty(payload?.SqlCommand))
        {
            gaps.Add(new GenerationGap(taskName, $"OLE DB Command '{command.Name}' has no SqlCommand text -- not supported"));
            return null;
        }

        if (!string.IsNullOrEmpty(payload.ParameterMapping))
        {
            gaps.Add(new GenerationGap(taskName,
                $"OLE DB Command '{command.Name}' has a non-empty ParameterMapping ('{payload.ParameterMapping}') -- this property has never been observed populated by real SSIS (a live probe found it absent even under an explicit non-default binding) and its real format is unknown, so it is not supported"));
            return null;
        }

        var placeholderCount = payload.SqlCommand.Count(ch => ch == '?');

        // True binding order is each bound external column's own position within the input's
        // <externalMetadataColumns> list -- confirmed real via two live object-model probes
        // (2026-09-02): a positional "Param_N" case and a real, evidenced named "@ParamName"
        // case (an EXEC stored-procedure call) both preserve true call order there, regardless
        // of <inputColumns> declaration order and regardless of whether the external column's
        // own name encodes a position at all.
        var mainInput = command.Inputs.FirstOrDefault();
        var externalColumnPosition = (mainInput?.ExternalMetadataColumns ?? [])
            .Select((ext, index) => (ext.Name, index))
            .ToDictionary(x => x.Name, x => x.index);

        var ordered = new SortedDictionary<int, string>();
        foreach (var param in payload.Parameters)
        {
            var mapping = payload.ColumnMappings.FirstOrDefault(m => m.ComponentColumnName == param.Name);
            if (mapping is null || !externalColumnPosition.TryGetValue(mapping.ExternalColumnName, out var position))
            {
                gaps.Add(new GenerationGap(taskName,
                    $"OLE DB Command '{command.Name}': input column '{param.Name}' has no resolvable placeholder binding -- not supported"));
                return null;
            }
            if (!ordered.TryAdd(position, param.Name))
            {
                gaps.Add(new GenerationGap(taskName,
                    $"OLE DB Command '{command.Name}': more than one input column is bound to the same placeholder position ({position}) -- not supported"));
                return null;
            }
        }

        if (placeholderCount != ordered.Count)
        {
            gaps.Add(new GenerationGap(taskName,
                $"OLE DB Command '{command.Name}' has {placeholderCount} '?' placeholder(s) but {ordered.Count} resolvably-bound input column(s) -- not supported"));
            return null;
        }

        if (ordered.Count > 0 && (ordered.Keys.First() != 0 || ordered.Keys.Last() != ordered.Count - 1))
        {
            gaps.Add(new GenerationGap(taskName,
                $"OLE DB Command '{command.Name}': resolved placeholder positions ({string.Join(",", ordered.Keys)}) are not a contiguous, 0-based sequence -- not supported"));
            return null;
        }

        var sqlTemplate = payload.SqlCommand;
        for (var i = 0; i < placeholderCount; i++)
        {
            var index = sqlTemplate.IndexOf('?');
            sqlTemplate = sqlTemplate[..index] + "{" + i + "}" + sqlTemplate[(index + 1)..];
        }

        return new OleDbCommandPlan(command, sqlTemplate, ordered.Values.ToList());
    }

    /// <summary>Resolves a genuinely multi-independent-source <c>Microsoft.Merge</c>/
    /// <c>Microsoft.UnionAll</c> -- gap-audit Phase 3.6 (2026-09-02). Every CONNECTED input is
    /// walked BACKWARD via <see cref="ResolveUnionSide"/> (Sort required only for Merge); fatal
    /// for the whole flow if any side or the destination fails to resolve, same "no half-finished
    /// implementations" rule <see cref="PlanMergeJoin"/> already follows.
    ///
    /// <para><b>A dangling, unconnected input is filtered out here, not treated as a gap</b> --
    /// found in Phase 7 of the unsupported-component-types plan (Microsoft.SCD): the one real
    /// evidenced package's own <c>Union All</c> declares a genuine THIRD input
    /// ("Union All Input 3") with zero columns and no incoming path at all, confirmed real by
    /// grepping the saved XML directly (no <c>&lt;path endId="...Union All Input 3"&gt;</c>
    /// anywhere) -- the exact same "component auto-provisions a permanently spare, unconnected
    /// slot" quirk this project already documented for <c>Microsoft.Multicast</c>'s own trailing
    /// output. A synthetic fixture built the same way via the object model reproduces the
    /// identical shape. Filtering by "has an incoming path" (rather than "has columns", which a
    /// genuinely connected-but-empty input could theoretically also have) is what distinguishes a
    /// permanently-unused slot from a real, malformed side.</para>
    /// </summary>
    /// <summary>How many real source components a Union accounts for, counting through nested Unions.</summary>
    private static int CountLeafSources(UnionPlan union) =>
        union.Sides.Sum(s => s.NestedUnion is { } nested ? CountLeafSources(nested) : 1);

    private static (UnionPlan Plan, PipelineOutputSpec MainOutput)? PlanUnionCore(string taskName, PipelineSpec pipeline, PipelineComponentSpec unionComponent, List<GenerationGap> gaps)
    {
        var isMerge = unionComponent.ComponentClassId == "Microsoft.Merge";
        var connectedInputIds = new HashSet<string>(pipeline.Paths.Select(p => p.EndId), StringComparer.Ordinal);
        var inputs = unionComponent.Inputs.Where(i => connectedInputIds.Contains(i.RefId)).ToList();
        if (inputs.Count < 2)
        {
            gaps.Add(new GenerationGap(taskName,
                $"'{unionComponent.Name}' ({unionComponent.ComponentClassId}) has {inputs.Count} input(s) -- at least 2 are required"));
            return null;
        }

        // Microsoft.Merge is hard-capped at exactly 2 inputs by SSIS itself -- confirmed real:
        // attempting a 3rd via the object model crashes the native ReinitializeMetaData() with
        // an AccessViolationException (see BuildSortMergeRemergeFixture's own doc comment). A
        // saved .dtsx that somehow declares a different count is unevidenced, not guessed at.
        if (isMerge && inputs.Count != 2)
        {
            gaps.Add(new GenerationGap(taskName,
                $"Merge '{unionComponent.Name}' has {inputs.Count} inputs -- Microsoft.Merge is only ever evidenced with exactly 2, not supported"));
            return null;
        }

        var sides = new List<UnionSideSource>();
        foreach (var input in inputs)
        {
            var side = ResolveUnionSide(taskName, pipeline, unionComponent, input, sortRequired: isMerge, gaps);
            if (side is null) return null; // ResolveUnionSide already added the gap
            sides.Add(side);
        }

        // A Microsoft.Merge side's own key must resolve to the SAME CLR type on both sides --
        // MergeInterleaveRowSource<TRow,TKey> needs one shared TKey to compare across sides at
        // all, and SSIS itself would refuse to bind two differently-typed key columns together.
        if (isMerge && sides[0].SortKey?.KeyClrType.ClrTypeName != sides[1].SortKey?.KeyClrType.ClrTypeName)
        {
            gaps.Add(new GenerationGap(taskName,
                $"Merge '{unionComponent.Name}''s two sides sort by different CLR types ('{sides[0].SortKey?.KeyClrType.ClrTypeName}' vs '{sides[1].SortKey?.KeyClrType.ClrTypeName}') -- not supported"));
            return null;
        }

        var mainOutput = unionComponent.Outputs.FirstOrDefault(o => o.IsErrorOut != true);
        if (mainOutput is null)
        {
            gaps.Add(new GenerationGap(taskName, $"'{unionComponent.Name}' has no non-error output -- not supported"));
            return null;
        }

        // Resolve each side's own per-input column mapping (OutputColumnLineageID) and check it
        // covers the union's whole output. Before this, the mapping was never read at all and
        // ONE reader keyed on the union's OUTPUT column names was applied to every side's result
        // set -- which is only correct when every side happens to use those same names. A
        // rename produced a GetOrdinal throw at best, and a SWAPPED mapping silently transposed
        // that side's values, since a swap keeps every name resolvable.
        var outputColumnsByLineageId = mainOutput.Columns.ToDictionary(c => c.LineageId, c => c.Name, StringComparer.Ordinal);
        for (var i = 0; i < inputs.Count; i++)
        {
            var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var col in inputs[i].Columns)
            {
                if (col.OutputColumnLineageId is null ||
                    !outputColumnsByLineageId.TryGetValue(col.OutputColumnLineageId, out var outputColumnName))
                {
                    gaps.Add(new GenerationGap(taskName,
                        $"'{unionComponent.Name}' input '{inputs[i].Name}' column '{col.CachedName}' does not resolve to one of the component's own output columns via OutputColumnLineageID -- refusing to assume it maps to an output column of the same name"));
                    return null;
                }
                aliases[col.CachedName] = outputColumnName;
            }

            var mapped = new HashSet<string>(aliases.Values, StringComparer.Ordinal);
            var missing = mainOutput.Columns.Select(c => c.Name).Where(n => !mapped.Contains(n)).ToList();
            if (missing.Count > 0)
            {
                gaps.Add(new GenerationGap(taskName,
                    $"'{unionComponent.Name}' input '{inputs[i].Name}' does not map anything to output column(s) {string.Join(", ", missing)} -- every side must supply every output column"));
                return null;
            }

            sides[i] = sides[i] with { ColumnAliases = aliases };
        }

        return (new UnionPlan(unionComponent, isMerge, sides), mainOutput);
    }

    private static DataFlowPlan? PlanUnion(string taskName, PipelineSpec pipeline, PipelineComponentSpec unionComponent, List<GenerationGap> gaps)
    {
        var core = PlanUnionCore(taskName, pipeline, unionComponent, gaps);
        if (core is null) return null; // PlanUnionCore already added the gap
        var (unionPlan, mainOutput) = core.Value;

        var outPath = pipeline.Paths.FirstOrDefault(p => p.StartId == mainOutput.RefId);
        var destination = outPath is null ? null : pipeline.Components.FirstOrDefault(c => c.Inputs.Any(i => i.RefId == outPath.EndId));
        if (destination is null ||
            (destination.ComponentClassId != "Microsoft.OLEDBDestination" && destination.AdoNetDestination is null && destination.ComponentClassId != "Microsoft.FlatFileDestination"))
        {
            gaps.Add(new GenerationGap(taskName,
                $"'{unionComponent.Name}' does not connect directly to an OLE DB/ADO NET/Flat File Destination -- a transform after a multi-source Merge/UnionAll is not supported yet"));
            return null;
        }

        return new DataFlowPlan(taskName, pipeline, FlatFileSource: null, OleDbSource: null, DerivedColumn: null, Lookup: null,
            ConditionalSplit: null, DestinationComponent: destination, DataConversion: null,
            Union: unionPlan);
    }

    /// <summary>Walks backward from one input of a genuinely multi-independent-source Merge/
    /// UnionAll to the real source feeding it -- mirrors <see cref="ResolveMergeJoinSide"/>'s own
    /// backward-walk shape, generalized: <paramref name="sortRequired"/> requires an immediate
    /// upstream <c>Microsoft.Sort</c> (Merge) or allows a direct/Data-Conversion-only hop
    /// (UnionAll, which SSIS never requires sorted input for). Deliberately does NOT walk through
    /// a Flat File/Excel Source -- see <see cref="UnionPlan"/>'s own doc comment for why that's a
    /// stated scope trim, not an oversight: this round's own dtexec probes are both SQL-sourced,
    /// and a mixed-source-kind side would need its own row-reading machinery this round never
    /// built or verified.</summary>
    private static UnionSideSource? ResolveUnionSide(
        string taskName, PipelineSpec pipeline, PipelineComponentSpec unionComponent, PipelineInputSpec input, bool sortRequired, List<GenerationGap> gaps)
    {
        var sideName = string.IsNullOrEmpty(input.Name) ? input.RefId : input.Name;
        var representative = input.Columns.FirstOrDefault();
        if (representative is null)
        {
            gaps.Add(new GenerationGap(taskName, $"'{unionComponent.Name}''s input '{sideName}' has no columns -- not supported"));
            return null;
        }

        var producer = FindProducerComponent(pipeline, representative.LineageId);

        PipelineComponentSpec? sort = null;
        var afterSortInput = input;
        if (producer?.ComponentClassId == "Microsoft.Sort")
        {
            sort = producer;
            var sortInput = sort.Inputs.FirstOrDefault();
            if (sortInput is null || sortInput.Columns.Count == 0)
            {
                gaps.Add(new GenerationGap(taskName,
                    $"Sort '{sort.Name}' (feeding '{unionComponent.Name}''s input '{sideName}') has no input columns -- not supported"));
                return null;
            }
            afterSortInput = sortInput;
        }
        else if (sortRequired)
        {
            gaps.Add(new GenerationGap(taskName,
                $"'{unionComponent.Name}''s input '{sideName}' is fed by '{producer?.Name ?? "(unresolved)"}' ({producer?.ComponentClassId ?? "?"}), not a Sort -- Merge requires sorted input, only [Source] -> [Data Conversion] -> Sort -> Merge is supported"));
            return null;
        }

        // Same "check every column, not just the representative one" rule ResolveMergeJoinSide
        // already established -- a Data Conversion's own converted column can sit anywhere in
        // the buffer, not necessarily first.
        PipelineComponentSpec? trueSource = null;
        PipelineComponentSpec? dataConversion = null;
        PipelineComponentSpec? nestedUnionComponent = null;
        foreach (var col in afterSortInput.Columns)
        {
            var colProducer = FindProducerComponent(pipeline, col.LineageId);
            if (colProducer is null) continue;
            if (colProducer.ComponentClassId == "Microsoft.FlatFileSource" || SourceInfo.IsSqlSource(colProducer))
                trueSource ??= colProducer;
            else if (colProducer.ComponentClassId == "Microsoft.DataConvert")
                dataConversion ??= colProducer;
            else if (colProducer.ComponentClassId is "Microsoft.UnionAll" or "Microsoft.Merge")
                nestedUnionComponent ??= colProducer;
        }

        // Data Conversion is detected (so a Merge/UnionAll side fed by one gets a precise gap
        // naming it) but NOT resolved through -- unlike ResolveMergeJoinSide, which has real
        // evidence for exactly this shape (RBC_Demo_ETL's own DFT_SortAndMergeJoin). No genuinely
        // multi-independent-source Merge/UnionAll with a Data Conversion on either side has ever
        // been evidenced or probed here -- a stated scope trim (see UnionPlan's own doc comment),
        // not a guess.
        if (dataConversion is not null)
        {
            gaps.Add(new GenerationGap(taskName,
                $"'{unionComponent.Name}''s input '{sideName}' is fed by a Data Conversion ('{dataConversion.Name}') -- not supported yet for a multi-independent-source Merge/UnionAll"));
            return null;
        }

        // Sort(Distinct) over ANOTHER Union -- e.g. Union(Header, Sort-distinct(Union(A, B))).
        // Resolved by recursion: the inner Union becomes its own plan, and this side wraps it.
        if (nestedUnionComponent is not null && sort is not null && trueSource is null)
        {
            var nested = PlanUnionCore(taskName, pipeline, nestedUnionComponent, gaps);
            if (nested is null) return null; // PlanUnionCore already added the gap
            var (nestedKeyGap, nestedKey) = ResolveSortKeyForComponent(taskName, sort, gaps);
            if (nestedKeyGap) return null;

            // A Row Count directly between the Sort and this Union input: the count of what survives Distinct.
            RowCountPlan? rowCount = null;
            var feedingPath = pipeline.Paths.FirstOrDefault(p => p.EndId == input.RefId);
            var feeder = feedingPath is null ? null : pipeline.Components.FirstOrDefault(c => c.Outputs.Any(o => o.RefId == feedingPath.StartId));
            if (feeder?.ComponentClassId == "Microsoft.RowCount" && !string.IsNullOrEmpty(feeder.RowCount?.VariableName))
                rowCount = new RowCountPlan(feeder, feeder.RowCount!.VariableName!);

            var distinct = sort.Properties.Any(pr => pr.Name == "EliminateDuplicates"
                && string.Equals(pr.Value, "true", StringComparison.OrdinalIgnoreCase));
            return new UnionSideSource(nestedUnionComponent, sort, null, nestedKey, new Dictionary<string, string>(StringComparer.Ordinal),
                NestedUnion: nested.Value.Plan, Distinct: distinct, RowCount: rowCount);
        }

        if (trueSource is null || !SourceInfo.IsSqlSource(trueSource))
        {
            var viaLabel = sort is not null ? $"Sort '{sort.Name}'" : $"'{unionComponent.Name}''s input '{sideName}'";
            gaps.Add(new GenerationGap(taskName,
                $"{viaLabel} is not fed by a recognizable SQL source (OLE DB/ADO NET) -- only a SQL-sourced side is supported yet for a multi-independent-source Merge/UnionAll"));
            return null;
        }

        SortKeyPlan? sortKey = null;
        if (sort is not null)
        {
            var (keyHasGap, resolvedKey) = ResolveSortKeyForComponent(taskName, sort, gaps);
            if (keyHasGap) return null; // ResolveSortKeyForComponent already added the gap
            sortKey = resolvedKey;
        }

        // ColumnAliases is filled in by PlanUnion once the union's own output columns are known
        // (this method resolves one side in isolation and has no view of them).
        return new UnionSideSource(trueSource, sort, dataConversion, sortKey, new Dictionary<string, string>(StringComparer.Ordinal));
    }

    /// <summary>Resolves a Merge Join's own two independent source chains (each walked BACKWARD
    /// from the join through its own Sort and, if present, one Data Conversion, to a real
    /// source) plus its single forward destination -- confirmed real shape from RBC_Demo_ETL's
    /// own DFT_SortAndMergeJoin. Fatal for the whole flow if either side or the destination
    /// fails to resolve, same "no half-finished implementations" rule every other multi-part
    /// plan in this file follows.</summary>
    private static DataFlowPlan? PlanMergeJoin(string taskName, PipelineSpec pipeline, PipelineComponentSpec mergeJoin, List<GenerationGap> gaps)
    {
        var leftInput = mergeJoin.Inputs.FirstOrDefault(i => i.Name.Contains("Left", StringComparison.Ordinal));
        var rightInput = mergeJoin.Inputs.FirstOrDefault(i => i.Name.Contains("Right", StringComparison.Ordinal));
        if (leftInput is null || rightInput is null)
        {
            gaps.Add(new GenerationGap(taskName, $"Merge Join '{mergeJoin.Name}' does not have a recognizable Left/Right Input pair -- not supported"));
            return null;
        }

        var left = ResolveMergeJoinSide(taskName, pipeline, mergeJoin, leftInput, "Left", gaps);
        if (left is null) return null; // ResolveMergeJoinSide already added the gap
        var right = ResolveMergeJoinSide(taskName, pipeline, mergeJoin, rightInput, "Right", gaps);
        if (right is null) return null;

        var mainOutput = mergeJoin.Outputs.FirstOrDefault(o => o.IsErrorOut != true);
        if (mainOutput is null)
        {
            gaps.Add(new GenerationGap(taskName, $"Merge Join '{mergeJoin.Name}' has no non-error output -- not supported"));
            return null;
        }

        var outPath = pipeline.Paths.FirstOrDefault(p => p.StartId == mainOutput.RefId);
        var destination = outPath is null ? null : pipeline.Components.FirstOrDefault(c => c.Inputs.Any(i => i.RefId == outPath.EndId));
        if (destination is null ||
            (destination.ComponentClassId != "Microsoft.OLEDBDestination" && destination.AdoNetDestination is null))
        {
            // Flat File Destination is deliberately NOT accepted here even though the rest of
            // this tool supports it: GenerateMergeJoinFlow resolves its entity name via
            // TryResolveEntityName (a TABLE name) and hardcodes new SqlFlowSink(), so a Merge
            // Join landing in a flat file used to generate a SQL bulk-insert into a table that
            // does not exist -- broken code with no gap reported. Gap it until a flat-file sink
            // path exists here (gap-audit Phase 1, 2026-09-02).
            var what = destination is null
                ? "does not connect directly to a destination"
                : $"connects to '{destination.Name}' ({destination.ComponentClassId})";
            gaps.Add(new GenerationGap(taskName, $"Merge Join '{mergeJoin.Name}' {what} -- only a direct OLE DB/ADO NET Destination is supported (a transform after a Merge Join, or a Flat File Destination, is not)"));
            return null;
        }

        var joinType = ResolveMergeJoinType(taskName, mergeJoin, gaps);
        if (joinType is null) return null; // ResolveMergeJoinType already added the gap

        return new DataFlowPlan(taskName, pipeline, FlatFileSource: null, OleDbSource: null, DerivedColumn: null, Lookup: null,
            ConditionalSplit: null, DestinationComponent: destination, DataConversion: null, MergeJoin: new MergeJoinPlan(mergeJoin, left, right, joinType));
    }

    /// <summary>
    /// Maps <c>Microsoft.MergeJoin</c>'s own raw <c>JoinType</c> property to the
    /// <c>Etl.Core.Abstractions.MergeJoinType</c> member name to emit.
    /// <para><b>MEASURED against real SSIS via dtexec (2026-09-02), not inferred.</b> A probe
    /// package joined a left input keyed {1,2,3} to a right input keyed {2,4} (so exactly one
    /// key matches) once per raw value and the output rows were read back:</para>
    /// <list type="bullet">
    /// <item><c>0</c> -> 4 rows: every left row plus the unmatched right row = <b>FULL OUTER</b></item>
    /// <item><c>1</c> -> 3 rows: every left row, unmatched right dropped = <b>LEFT OUTER</b></item>
    /// <item><c>2</c> -> 1 row: the matching key only = <b>INNER</b></item>
    /// </list>
    /// <para><b>Only 1 and 2 are EMITTED.</b> Raw 0 is measured and understood but still
    /// gapped, because <c>MergeJoinEmitter</c> emits left-sourced columns as
    /// <c>left!.Column</c> (it passes <c>mayBeAbsent: isRightSide</c>) and a full outer join
    /// genuinely has no left row for a right-only key -- see the <c>case 0</c> arm below.</para>
    /// <para>Note this is the exact REVERSE of <c>MergeJoinType</c>'s own C# ordinal order
    /// (Inner=0, LeftOuter=1, FullOuter=2), so a naive <c>(MergeJoinType)raw</c> cast is wrong
    /// for 0 and 2 and right only for 1 -- which is why this maps explicitly. Before this
    /// existed, <c>ProgramEmitter</c> hardcoded <c>MergeJoinType.LeftOuter</c> for every Merge
    /// Join regardless of the raw value, so the one real evidenced package
    /// (RBC_Demo_ETL's Package_Transforms.dtsx, MRG_CustomerContacts, JoinType=2 = INNER)
    /// generated code that emitted unmatched left rows with a nulled right side that real SSIS
    /// drops entirely.</para>
    /// <para>The property is ALWAYS persisted, even when left at its designer default -- also
    /// measured: a probe package that never called <c>SetComponentProperty("JoinType", ...)</c>
    /// still saved <c>&lt;property name="JoinType"&gt;2&lt;/property&gt;</c> (and the live
    /// default read back as 2, i.e. Inner, matching SSIS's own documented default). So a null
    /// raw value means the property genuinely is not there, which is a gap rather than a
    /// default to fall back on.</para>
    /// </summary>
    private static string? ResolveMergeJoinType(string taskName, PipelineComponentSpec mergeJoin, List<GenerationGap> gaps)
    {
        var raw = mergeJoin.MergeJoin?.JoinTypeRaw;
        switch (raw)
        {
            case 1: return "LeftOuter";
            case 2: return "Inner";
            case 0:
                // Raw 0 IS full outer -- measured, see this method's own doc comment. It is
                // still gapped because MergeJoinEmitter cannot express it: that emitter passes
                // mayBeAbsent: isRightSide, so every LEFT-sourced column is emitted with a
                // null-forgiving "left!.Column". Under a full outer join the left row genuinely
                // IS absent for a right-only key, so the generated mapper would throw a
                // NullReferenceException on the first such row. Emitting FullOuter here without
                // that work would trade the old silent-wrong-rows bug for a silent crash.
                gaps.Add(new GenerationGap(
                    taskName,
                    $"Merge Join '{mergeJoin.Name}' declares JoinType=0 (FULL OUTER, measured against real SSIS). Etl.Core supports it, but the generated "
                        + "mapper assumes the left row is always present (it emits 'left!.Column'), which a full outer join violates for a right-only key -- "
                        + "so generating it would produce a NullReferenceException at runtime. Needs absent-left nullability in MergeJoinEmitter first."));
                return null;
            default:
                gaps.Add(new GenerationGap(
                    taskName,
                    $"Merge Join '{mergeJoin.Name}' declares JoinType={(raw is null ? "(absent)" : raw.ToString())}, which this tool has not measured against real SSIS -- "
                        + "only 0 (full outer), 1 (left outer) and 2 (inner) are confirmed. Refusing to guess a join type, since the wrong one silently emits or drops rows."));
                return null;
        }
    }

    /// <summary>Walks backward from one of a Merge Join's own inputs to the Sort feeding it
    /// (by matching the input's own representative column's LineageId against every component's
    /// output columns -- the same generic "find the producer by lineageId" resolution
    /// LineageBuilder itself uses, just walked by hand here since this is a component-structural
    /// question, not a column-value one), then one more hop back through the Sort's own input to
    /// either a real source or exactly one Data Conversion.</summary>
    private static MergeJoinSideSource? ResolveMergeJoinSide(
        string taskName, PipelineSpec pipeline, PipelineComponentSpec mergeJoin, PipelineInputSpec input, string sideName, List<GenerationGap> gaps)
    {
        var representative = input.Columns.FirstOrDefault();
        if (representative is null)
        {
            gaps.Add(new GenerationGap(taskName, $"Merge Join '{mergeJoin.Name}''s {sideName} Input has no columns -- not supported"));
            return null;
        }

        var sort = FindProducerComponent(pipeline, representative.LineageId);
        if (sort is null || sort.ComponentClassId != "Microsoft.Sort")
        {
            gaps.Add(new GenerationGap(taskName, $"Merge Join '{mergeJoin.Name}''s {sideName} Input is fed by '{sort?.Name ?? "(unresolved)"}' ({sort?.ComponentClassId ?? "?"}), not a Sort -- only [Source] -> [Data Conversion] -> Sort -> Merge Join is supported yet"));
            return null;
        }

        var sortInput = sort.Inputs.FirstOrDefault();
        if (sortInput is null || sortInput.Columns.Count == 0)
        {
            gaps.Add(new GenerationGap(taskName, $"Sort '{sort.Name}' (feeding Merge Join '{mergeJoin.Name}''s {sideName} Input) has no input columns -- not supported"));
            return null;
        }

        // Sort has exactly ONE upstream connection, but that connection's buffer can carry a MIX
        // of producers: plain passthrough columns whose LineageId traces straight to the real
        // source, and (if a Data Conversion sits between them) one converted column whose
        // LineageId traces to the Data Conversion instead -- both flow through the SAME physical
        // buffer since Data Conversion is synchronous. Checking only the FIRST input column
        // (as an earlier version of this method did) missed the Data Conversion entirely: the
        // real evidenced fixture's own first column happens to be a plain passthrough one. Every
        // column is checked here instead, so either producer is found regardless of column order.
        PipelineComponentSpec? trueSource = null;
        PipelineComponentSpec? dataConversion = null;
        foreach (var col in sortInput.Columns)
        {
            var producer = FindProducerComponent(pipeline, col.LineageId);
            if (producer is null) continue;
            if (producer.ComponentClassId == "Microsoft.FlatFileSource" || SourceInfo.IsSqlSource(producer))
                trueSource ??= producer;
            else if (producer.ComponentClassId == "Microsoft.DataConvert")
                dataConversion ??= producer;
        }

        if (dataConversion is not null)
        {
            var conversionInput = dataConversion.Inputs.FirstOrDefault();
            var conversionRepresentative = conversionInput?.Columns.FirstOrDefault();
            var sourceViaConversion = conversionRepresentative is null ? null : FindProducerComponent(pipeline, conversionRepresentative.LineageId);
            if (sourceViaConversion is not null && trueSource is not null && sourceViaConversion.RefId != trueSource.RefId)
            {
                gaps.Add(new GenerationGap(taskName, $"Sort '{sort.Name}' appears to be fed by two different sources ('{trueSource.Name}' directly and '{sourceViaConversion.Name}' via '{dataConversion.Name}') -- not supported"));
                return null;
            }
            trueSource ??= sourceViaConversion;
        }

        if (trueSource is null)
        {
            gaps.Add(new GenerationGap(taskName, $"Sort '{sort.Name}' is not fed by a recognizable source (directly, or via a single Data Conversion) -- not supported"));
            return null;
        }

        return new MergeJoinSideSource(trueSource, sort, dataConversion);
    }

    /// <summary>Finds whichever component in this pipeline owns an output column with this exact
    /// LineageId -- the generic "who produced this value" lookup every backward walk in
    /// <see cref="ResolveMergeJoinSide"/> needs, independent of whether a &lt;path&gt; directly
    /// connects the two components (same rule <see cref="Ssis.Extract.Dtsx.LineageBuilder"/>'s
    /// own doc comment establishes for column-level lineage).</summary>
    private static PipelineComponentSpec? FindProducerComponent(PipelineSpec pipeline, string lineageId) =>
        pipeline.Components.FirstOrDefault(c => c.Outputs.Any(o => o.Columns.Any(col => col.LineageId == lineageId)));

    /// <summary>Resolves every case (in EvaluationOrder) plus the default output to the OLE DB
    /// Destination directly downstream of it. Fatal for the whole flow if ANY branch fails to
    /// resolve -- no partial split generation, matching the same "no half-finished
    /// implementations" rule Lookup's own gate follows.</summary>
    private static ConditionalSplitPlan? PlanConditionalSplit(
        string taskName, PipelineSpec pipeline, PipelineComponentSpec splitComponent, List<GenerationGap> gaps)
    {
        var payload = splitComponent.ConditionalSplit;
        if (payload?.DefaultOutputName is null)
        {
            gaps.Add(new GenerationGap(taskName,
                $"Conditional Split '{splitComponent.Name}' has no recognizable default output -- not supported"));
            return null;
        }

        var branches = new List<ConditionalSplitBranchPlan>();
        foreach (var @case in payload.Cases)
        {
            var branch = ResolveBranch(pipeline, splitComponent, @case.OutputName, @case.FriendlyExpression, taskName, gaps);
            if (branch is null) return null; // ResolveBranch already added the gap
            branches.Add(branch);
        }

        var defaultBranch = ResolveBranch(pipeline, splitComponent, payload.DefaultOutputName, friendlyExpression: null, taskName, gaps);
        if (defaultBranch is null) return null;
        branches.Add(defaultBranch);

        if (branches.All(b => b.Discarded))
        {
            gaps.Add(new GenerationGap(taskName,
                $"Conditional Split '{splitComponent.Name}' has no connected output -- every branch is discarded, so there is nothing to generate"));
            return null;
        }

        return new ConditionalSplitPlan(splitComponent, branches);
    }

    /// <summary>The Conditional Split whose input is fed directly by <paramref name="output"/>, or null.</summary>
    internal static PipelineComponentSpec? FindDirectSplit(PipelineSpec pipeline, PipelineOutputSpec output)
    {
        var path = pipeline.Paths.FirstOrDefault(p => p.StartId == output.RefId);
        if (path is null) return null;
        return pipeline.Components.FirstOrDefault(c =>
            c.ComponentClassId == "Microsoft.ConditionalSplit" && c.Inputs.Any(i => i.RefId == path.EndId));
    }

    internal static PipelineComponentSpec? FindDirectMulticast(PipelineSpec pipeline, PipelineOutputSpec output)
    {
        var path = pipeline.Paths.FirstOrDefault(p => p.StartId == output.RefId);
        if (path is null) return null;
        return pipeline.Components.FirstOrDefault(c =>
            c.ComponentClassId == "Microsoft.Multicast" && c.Inputs.Any(i => i.RefId == path.EndId));
    }

    /// <summary>True when <paramref name="split"/> is fed directly by one of the Multicast's outputs.</summary>
    private static bool IsSplitBehindMulticast(PipelineSpec pipeline, PipelineComponentSpec split)
    {
        var multicast = pipeline.Components.FirstOrDefault(c => c.ComponentClassId == "Microsoft.Multicast");
        return multicast is not null
            && multicast.Outputs.Any(o => FindDirectSplit(pipeline, o)?.RefId == split.RefId);
    }

    /// <summary>Resolves a Multicast: every non-error output is its own unconditional branch (no
    /// evaluation order, no default -- reuses the exact same forward chain-walk
    /// <see cref="ResolveBranch"/> already uses for Conditional Split, just called once per
    /// output with no condition attached).</summary>
    private static MulticastPlan? PlanMulticast(string taskName, PipelineSpec pipeline, PipelineComponentSpec multicastComponent, List<GenerationGap> gaps)
    {
        // A Multicast auto-provisions a fresh "spare" output the instant an existing one gets a
        // path attached -- confirmed real via an object-model probe (see
        // Ssis.Extract.FixtureBuilder's own BuildMulticastFixture): a component with N real
        // branches always has N+1 outputs, the trailing one permanently unconnected and marked
        // dangling="true" in the saved XML. Skipped here, not treated as a branch to resolve.
        var outputs = multicastComponent.Outputs.Where(o => o.IsErrorOut != true && o.Dangling != true).ToList();
        if (outputs.Count == 0)
        {
            gaps.Add(new GenerationGap(taskName, $"Multicast '{multicastComponent.Name}' has no outputs -- not supported"));
            return null;
        }

        var branches = new List<ConditionalSplitBranchPlan>();
        ConditionalSplitPlan? nestedSplit = null;
        foreach (var output in outputs)
        {
            // A Conditional Split directly behind this output: plan it as a split and expand its
            // outputs into leaf branches (see ConditionalSplitBranchPlan.NestedSplit).
            var splitBehind = FindDirectSplit(pipeline, output);
            if (splitBehind is not null)
            {
                if (nestedSplit is not null)
                {
                    gaps.Add(new GenerationGap(taskName,
                        $"Multicast '{multicastComponent.Name}' has more than one Conditional Split behind its outputs -- only one is supported"));
                    return null;
                }

                nestedSplit = PlanConditionalSplit(taskName, pipeline, splitBehind, gaps);
                if (nestedSplit is null) return null; // PlanConditionalSplit already added the gap
                for (var j = 0; j < nestedSplit.Branches.Count; j++)
                    branches.Add(nestedSplit.Branches[j] with
                    {
                        OutputName = $"{splitBehind.Name} {nestedSplit.Branches[j].OutputName}",
                        NestedSplit = nestedSplit,
                        NestedIndex = j,
                    });
                continue;
            }

            // A Multicast chained straight into a second Multicast (three real client packages): a
            // Multicast only copies every row to every output, so the cascade is equivalent to ONE
            // Multicast whose branches are the leaves of both. Flattened here; the inner one's
            // leaves are added in place of this output.
            var chained = FindDirectMulticast(pipeline, output);
            if (chained is not null)
            {
                var inner = PlanMulticast(taskName, pipeline, chained, gaps);
                if (inner is null) return null; // inner already added the gap
                if (inner.Branches.Any(b => b.NestedSplit is not null) && nestedSplit is not null)
                {
                    gaps.Add(new GenerationGap(taskName,
                        $"Multicast '{multicastComponent.Name}' chains into '{chained.Name}', and both reach a Conditional Split -- only one nested split per flattened Multicast is supported"));
                    return null;
                }
                foreach (var leaf in inner.Branches)
                {
                    if (leaf.NestedSplit is not null) nestedSplit = leaf.NestedSplit;
                    branches.Add(leaf with { OutputName = $"{chained.Name} {leaf.OutputName}" });
                }
                continue;
            }

            var branch = ResolveBranch(pipeline, multicastComponent, output.Name, friendlyExpression: null, taskName, gaps, componentKind: "Multicast");
            if (branch is null) return null; // ResolveBranch already added the gap
            branches.Add(branch);
        }

        return new MulticastPlan(multicastComponent, branches);
    }

    /// <summary>Resolves a Percentage Sampling component: exactly two mutually exclusive
    /// branches ("Sampling Selected Output"/"Sampling Unselected Output", confirmed via a live
    /// object-model probe to always exist in that order right after
    /// <c>ProvideComponentProperties()</c> -- no dangling/spare-output quirk the way
    /// Multicast/Merge have, so no filtering needed here), resolved via the SAME forward
    /// chain-walk <see cref="ResolveBranch"/> already provides for Conditional Split/Multicast --
    /// see <see cref="PctSamplingPlan"/>'s own doc comment for why this is closer to Conditional
    /// Split's shape (a routing DECISION between mutually exclusive branches) than Multicast's
    /// (an unconditional fan-out to every branch).</summary>
    private static PctSamplingPlan? PlanPctSampling(string taskName, PipelineSpec pipeline, PipelineComponentSpec pctSamplingComponent, List<GenerationGap> gaps)
    {
        var selectedOutput = pctSamplingComponent.Outputs.FirstOrDefault(o => o.Name == "Sampling Selected Output");
        var unselectedOutput = pctSamplingComponent.Outputs.FirstOrDefault(o => o.Name == "Sampling Unselected Output");
        if (selectedOutput is null || unselectedOutput is null)
        {
            gaps.Add(new GenerationGap(taskName,
                $"Percentage Sampling '{pctSamplingComponent.Name}' does not declare both its 'Sampling Selected Output' and 'Sampling Unselected Output' outputs -- not supported"));
            return null;
        }

        // A missing SamplingValue is refused rather than guessed at 0 or the schema's own
        // documented default (10) -- see PctSamplingPayload.SamplingValue's own doc comment.
        if (pctSamplingComponent.PctSampling?.SamplingValue is null)
        {
            gaps.Add(new GenerationGap(taskName,
                $"Percentage Sampling '{pctSamplingComponent.Name}' declares no SamplingValue -- not generated (would otherwise be guessed)"));
            return null;
        }

        var sampled = ResolveBranch(pipeline, pctSamplingComponent, selectedOutput.Name, friendlyExpression: null, taskName, gaps, componentKind: "PctSampling");
        if (sampled is null) return null; // ResolveBranch already added the gap

        var notSampled = ResolveBranch(pipeline, pctSamplingComponent, unselectedOutput.Name, friendlyExpression: null, taskName, gaps, componentKind: "PctSampling");
        if (notSampled is null) return null; // ResolveBranch already added the gap

        return new PctSamplingPlan(pctSamplingComponent, sampled, notSampled);
    }

    /// <summary>SSIS's own fixed output names for <c>Microsoft.SCD</c> -- probe-confirmed to exist,
    /// in this exact order and with these exact names, immediately after
    /// <c>ProvideComponentProperties()</c> (see <c>ScdPayload</c>'s own doc comment). Not
    /// user-renamable the way a Conditional Split case is, so matching by name is safe here in the
    /// same way it already is for a Lookup's own Match/No-Match outputs.</summary>
    internal const string ScdUnchangedOutput = "Unchanged Output";
    internal const string ScdNewOutput = "New Output";
    internal const string ScdFixedAttributeOutput = "Fixed Attribute Output";
    internal const string ScdChangingAttributeUpdatesOutput = "Changing Attribute Updates Output";
    internal const string ScdHistoricalAttributeInsertsOutput = "Historical Attribute Inserts Output";
    internal const string ScdInferredMemberUpdatesOutput = "Inferred Member Updates Output";

    /// <summary>
    /// Resolves a <c>Microsoft.SCD</c> ("Slowly Changing Dimension") flow -- Phase 7 of the
    /// unsupported-component-types plan, and the largest component this planner models.
    ///
    /// <para>Each of the five routable outputs is resolved by the SAME forward chain-walk
    /// <see cref="ResolveBranch"/> already provides for Conditional Split/Multicast/Percentage
    /// Sampling, called once per output with <c>componentKind: "SCD"</c> -- which is what enables
    /// that walk's two SCD-only widenings (an unwired output is a non-fatal discard; an OLE DB
    /// Command is a valid terminus or a valid mid-chain hop). Two branches that converge on the same
    /// Union All resolve to the same destination instance with no special-casing, exactly as they
    /// already do for a Conditional Split -- which is precisely the real evidenced package's own
    /// shape, where <c>New Output</c> and <c>Historical Attribute Inserts Output</c> share one
    /// destination through a Union All.</para>
    ///
    /// <para><b>Scope, stated rather than implied.</b> Everything generated here reproduces a
    /// MEASURED rule (see <c>Etl.Core.Pipeline.ScdClassifier</c> for the rule set and its per-rule
    /// dtexec evidence). Everything unmeasured is a named gap:</para>
    /// <list type="bullet">
    /// <item><b>Inferred members</b> (<c>EnableInferredMember</c>) -- off on the one real evidenced
    /// package, so its <c>Inferred Member Updates Output</c> is unreachable and was never exercised
    /// by any run. Turning it on is a blocking gap rather than a guess at an unmeasured code path.</item>
    /// <item><b><c>IncomingRowChangeType</c> other than 1</b> -- 1 is both the schema default
    /// (probe-confirmed) and the only evidenced value, and the property's own description ("Specifies
    /// that all rows in the input are new OR the transformation detects the change type") says the
    /// other value skips detection entirely. The enum is not resolvable by reflection, so anything
    /// else gaps.</item>
    /// <item><b>No <c>SqlCommand</c></b> -- there is nothing to read the dimension with.</item>
    /// </list>
    ///
    /// <para><b>A composite business key IS supported</b> (Phase 4, gap-audit plan
    /// concurrent-whistling-turing.md, 2026-09-16) -- measured via a real dtexec probe (2 key
    /// columns, seeded rows sharing one column but differing on the other, to distinguish "AND of
    /// both" from any other rule): confirmed AND-of-equality across every declared key column,
    /// exactly what a C# <c>ValueTuple</c>'s own structural equality already gives for free. See
    /// <c>ScdCacheEmitter</c>/<c>PackageClassEmitter</c>'s own composite-key handling.</para>
    /// </summary>
    private static ScdPlan? PlanScd(string taskName, PipelineSpec pipeline, PipelineComponentSpec scdComponent, List<GenerationGap> gaps)
    {
        var payload = scdComponent.Scd;
        if (payload is null)
        {
            gaps.Add(new GenerationGap(taskName, $"Slowly Changing Dimension '{scdComponent.Name}' has no SCD payload -- not supported"));
            return null;
        }

        if (string.IsNullOrWhiteSpace(payload.SqlCommand))
        {
            gaps.Add(new GenerationGap(taskName,
                $"Slowly Changing Dimension '{scdComponent.Name}' declares no SqlCommand -- there is no dimension query to read the current rows with"));
            return null;
        }

        if (payload.IncomingRowChangeTypeRaw is not (null or 1))
        {
            gaps.Add(new GenerationGap(taskName,
                $"Slowly Changing Dimension '{scdComponent.Name}' has IncomingRowChangeType={payload.IncomingRowChangeTypeRaw} -- only 1 (the schema default, and the only value evidenced or measured, meaning 'detect the change type per row') is supported; the other value's behaviour has never been measured against real SSIS"));
            return null;
        }

        if (payload.EnableInferredMember == true)
        {
            gaps.Add(new GenerationGap(taskName,
                $"Slowly Changing Dimension '{scdComponent.Name}' has EnableInferredMember=true (InferredMemberIndicator='{payload.InferredMemberIndicator ?? "(none)"}') -- inferred-member detection is off on every evidenced package, so its own Inferred Member Updates Output has never been exercised by a real run and none of its behaviour is measured"));
            return null;
        }

        // Phase 4 (gap-audit plan concurrent-whistling-turing.md, 2026-09-16): a composite
        // business key is now supported, measured via a real dtexec probe (2 key columns, seeded
        // rows sharing one column but differing on the other, to distinguish "AND of both" from
        // any other rule -- confirmed AND-of-equality, matching a ValueTuple's own structural
        // equality with zero new runtime code, see ScdCacheEmitter/PackageClassEmitter). Only the
        // count-zero case remains a gap -- there is nothing to match a dimension row on at all.
        var keyColumns = payload.Columns.Where(c => c.ColumnTypeRaw == (int)ScdColumnRoleRaw.BusinessKey).ToList();
        if (keyColumns.Count == 0)
        {
            gaps.Add(new GenerationGap(taskName,
                $"Slowly Changing Dimension '{scdComponent.Name}' declares no business-key column -- at least one is required to match a dimension row"));
            return null;
        }

        var businessKeyTypes = new List<SsisPipelineType>();
        foreach (var businessKey in keyColumns)
        {
            var keyType = SsisPipelineTypeMap.Resolve(businessKey.DataType);
            if (keyType is null)
            {
                gaps.Add(new GenerationGap(taskName,
                    $"Slowly Changing Dimension '{scdComponent.Name}' business key '{businessKey.ColumnName}' has unmapped pipeline data type '{businessKey.DataType}'"));
                return null;
            }
            businessKeyTypes.Add(keyType);
        }

        // Only the three COMPARED roles -- the key itself is matched on, never compared, and a
        // column declaring no ColumnType at all takes no part in the comparison (see
        // ScdColumnSpec.ColumnTypeRaw's own doc comment for why absence is kept distinct).
        var attributes = new List<ScdAttributePlan>();
        foreach (var column in payload.Columns)
        {
            if (column.ColumnTypeRaw is null || column.ColumnTypeRaw == (int)ScdColumnRoleRaw.BusinessKey) continue;

            if (column.ColumnTypeRaw is not ((int)ScdColumnRoleRaw.Changing or (int)ScdColumnRoleRaw.Historical or (int)ScdColumnRoleRaw.Fixed))
            {
                gaps.Add(new GenerationGap(taskName,
                    $"Slowly Changing Dimension '{scdComponent.Name}' column '{column.ColumnName}' declares ColumnType={column.ColumnTypeRaw} -- only 1 (business key), 2 (changing), 3 (historical) and 4 (fixed) have been measured against real SSIS"));
                return null;
            }

            attributes.Add(new ScdAttributePlan(column.ColumnName, (ScdColumnRoleRaw)column.ColumnTypeRaw.Value));
        }

        if (attributes.Count == 0)
        {
            gaps.Add(new GenerationGap(taskName,
                $"Slowly Changing Dimension '{scdComponent.Name}' declares a business key but no compared attribute columns -- every incoming row would be either New or Unchanged, which is very unlikely to be what the package means"));
            return null;
        }

        // The reference query composes the package's own SqlCommand with its own CurrentRowWhere,
        // as a wrapping subquery rather than by editing the author's SQL text -- this tool never
        // rewrites recorded SQL (the same rule an OLE DB Source's own SqlCommand already follows).
        // Wrapping also works regardless of whether the author's own query already has a WHERE,
        // ORDER BY or anything else, which appending could not. CurrentRowWhere's columns are by
        // construction in that query's own SELECT list (the real evidenced package selects
        // [StartDate]/[EndDate] purely to satisfy its own filter), so the wrapper resolves them.
        var referenceSql = string.IsNullOrWhiteSpace(payload.CurrentRowWhere)
            ? payload.SqlCommand!
            : $"SELECT * FROM ( {payload.SqlCommand} ) AS scd_reference WHERE {payload.CurrentRowWhere}";

        var branches = new Dictionary<string, ConditionalSplitBranchPlan>(StringComparer.Ordinal);
        foreach (var outputName in new[]
        {
            ScdUnchangedOutput, ScdNewOutput, ScdFixedAttributeOutput,
            ScdChangingAttributeUpdatesOutput, ScdHistoricalAttributeInsertsOutput, ScdInferredMemberUpdatesOutput,
        })
        {
            if (scdComponent.Outputs.All(o => o.Name != outputName))
            {
                gaps.Add(new GenerationGap(taskName,
                    $"Slowly Changing Dimension '{scdComponent.Name}' does not declare its own '{outputName}' output -- every Microsoft.SCD component declares all six from construction, so this package's shape is not one this tool recognizes"));
                return null;
            }

            var branch = ResolveBranch(pipeline, scdComponent, outputName, friendlyExpression: null, taskName, gaps, componentKind: "SCD");
            if (branch is null) return null; // ResolveBranch already added the gap
            branches[outputName] = branch;
        }

        // EnableInferredMember is false (checked above), so SSIS can never route a row to this
        // output -- wiring it anyway is legal but dead. Said out loud rather than silently ignored.
        if (!branches[ScdInferredMemberUpdatesOutput].Discarded)
        {
            gaps.Add(new GenerationGap(taskName,
                $"Slowly Changing Dimension '{scdComponent.Name}' wires its Inferred Member Updates Output, but EnableInferredMember is off -- SSIS can never route a row there, so the generated code does not wire it either",
                IsBlocking: false));
        }

        ScdBranchPlan? Resolve(string slot, string outputName)
        {
            var branch = branches[outputName];
            var commandComponents = branch.Commands ?? [];

            if (commandComponents.Count > 1)
            {
                gaps.Add(new GenerationGap(taskName,
                    $"Slowly Changing Dimension '{scdComponent.Name}' output '{outputName}' passes through {commandComponents.Count} OLE DB Commands ({string.Join(", ", commandComponents.Select(c => $"'{c.Name}'"))}) -- only one per branch is evidenced, and nothing measured says what order SSIS runs several in"));
                return null;
            }

            if (commandComponents.Count == 0) return new ScdBranchPlan(slot, branch, Command: null);

            var commandPlan = ResolveOleDbCommand(taskName, commandComponents[0], gaps);
            return commandPlan is null ? null : new ScdBranchPlan(slot, branch, commandPlan);
        }

        var unchanged = Resolve(nameof(ScdPlan.Unchanged), ScdUnchangedOutput);
        var @new = Resolve(nameof(ScdPlan.New), ScdNewOutput);
        var fixedAttribute = Resolve(nameof(ScdPlan.FixedAttribute), ScdFixedAttributeOutput);
        var changing = Resolve(nameof(ScdPlan.ChangingAttributeUpdates), ScdChangingAttributeUpdatesOutput);
        var historical = Resolve(nameof(ScdPlan.HistoricalAttributeInserts), ScdHistoricalAttributeInsertsOutput);
        if (unchanged is null || @new is null || fixedAttribute is null || changing is null || historical is null)
            return null; // Resolve/ResolveOleDbCommand already added the gap

        return new ScdPlan(
            scdComponent, keyColumns.Select(k => k.ColumnName).ToList(), businessKeyTypes, attributes, referenceSql,
            FailOnFixedAttributeChange: payload.FailOnFixedAttributeChange ?? true,
            UpdateChangingAttributeHistory: payload.UpdateChangingAttributeHistory ?? false,
            unchanged, @new, fixedAttribute, changing, historical);
    }

    /// <summary>A branch's own chain to its destination is capped at this many hops so a
    /// malformed/cyclic pipeline graph degrades to a gap instead of an infinite loop -- no real
    /// package evidenced here needs more than 2 (one tag Derived Column, one Union All).</summary>
    private const int MaxBranchChainHops = 8;

    private static ConditionalSplitBranchPlan? ResolveBranch(
        PipelineSpec pipeline, PipelineComponentSpec splitComponent, string outputName, string? friendlyExpression,
        string taskName, List<GenerationGap> gaps, string componentKind = "Conditional Split")
    {
        var output = splitComponent.Outputs.FirstOrDefault(o => o.Name == outputName);
        if (output is null)
        {
            gaps.Add(new GenerationGap(taskName,
                $"{componentKind} output '{outputName}' on '{splitComponent.Name}' was not found among its own outputs"));
            return null;
        }

        // Walk forward from the split's own output, through any chain of Derived Column
        // (recorded, since it may compute a destination column), Union All, Sort, and/or Merge
        // (all three are pure physical/ordering pass-throughs -- confirmed real from
        // RBC_Demo_ETL's own DFT_MergeSortedBranches: Sort's own output columns keep the exact
        // same names as its input, and Merge's own single output likewise keeps the same names
        // as both of its inputs, so neither needs any special value-resolution here -- the
        // eventual destination-column resolution in TransformEmitter/EntityEmitter already
        // matches purely by buffer column NAME, with zero awareness that a Sort/Merge sat in
        // between) until an OLE DB Destination is reached. Two branches that both pass through
        // the SAME Union All/Merge naturally resolve to the SAME destination instance here, with
        // no special-casing needed for that convergence -- Merge's own two distinct inputs
        // ("Merge Input 1"/"Merge Input 2") both belong to the identical component instance, so
        // whichever branch's path ends at either one still resolves `next` to that same instance.
        var derivedColumns = new List<PipelineComponentSpec>();
        var commands = new List<PipelineComponentSpec>();
        var branchDataConversions = new List<PipelineComponentSpec>();
        var rowCountVariables = new List<string>();
        var currentOutputRefId = output.RefId;

        for (var hop = 0; hop < MaxBranchChainHops; hop++)
        {
            var path = pipeline.Paths.FirstOrDefault(p => p.StartId == currentOutputRefId);
            if (path is null)
            {
                // Gated to SCD only (Phase 7). A Slowly Changing Dimension component ALWAYS
                // declares all six of its outputs -- probe-confirmed, they exist immediately after
                // ProvideComponentProperties() with no way to remove one -- so an unwired output is
                // the normal case, not a defect: the one real evidenced package wires four of six
                // and leaves Unchanged/Fixed Attribute/Inferred Member Updates unconnected.
                // Treated exactly like a Multicast's own discarded RowCount dead end: a
                // non-blocking advisory naming what SSIS does with those rows (nothing), and a
                // Discarded branch the generator then skips. Deliberately NOT extended to
                // Conditional Split/Multicast/PctSampling, where an unconnected output genuinely is
                // a flow this tool cannot reproduce.
                // Conditional Split joined it (2026-12): ~10 real client packages leave a split
                // output ("Remove Footer value", "Discard when Empty Rows", "Default Output")
                // unconnected on purpose to drop those rows. Multicast/PctSampling stay gaps.
                if (componentKind is "SCD" or "Conditional Split" && hop == 0)
                {
                    gaps.Add(new GenerationGap(taskName,
                        $"{componentKind} '{splitComponent.Name}' output '{outputName}' is not connected to anything -- SSIS discards the rows routed there, and so does the generated code",
                        IsBlocking: false));
                    return new ConditionalSplitBranchPlan(outputName, friendlyExpression, derivedColumns, Destination: null, Discarded: true);
                }

                gaps.Add(new GenerationGap(taskName,
                    $"{componentKind} output '{outputName}' on '{splitComponent.Name}' does not connect to anything downstream -- not supported"));
                return null;
            }

            var next = pipeline.Components.FirstOrDefault(c => c.Inputs.Any(i => i.RefId == path.EndId));
            if (next is null)
            {
                gaps.Add(new GenerationGap(taskName,
                    $"{componentKind} output '{outputName}' on '{splitComponent.Name}' connects to an input this tool could not resolve to a component -- not supported"));
                return null;
            }

            // Gated to Multicast only (added 2026-09-02, RBC_Demo_ETL's own
            // DFT_LookupAndAggregate): a dead-end Microsoft.RowCount -- one with no outgoing
            // path of its own -- is a valid, non-fatal branch terminus, not a gap. Confirmed
            // real: the one evidenced instance (LKP_Country's Multicast, MCAST_Matched) fans a
            // second output straight to a RowCount that writes User::MatchedRows, a package
            // variable nothing else in the whole 5614-line package ever reads (grepped directly,
            // not assumed). Deliberately NOT extended to Conditional Split -- its own "fatal for
            // the whole flow if ANY branch fails" invariant stays exactly as documented, since
            // this shape is unevidenced there and a split's branches are meant to be mutually
            // exclusive routing decisions, not "some branches are just counters".
            if (next.ComponentClassId == "Microsoft.RowCount" && componentKind is "Conditional Split" or "Multicast")
            {
                var countVariable = next.RowCount?.VariableName ?? next.Properties.FirstOrDefault(p => p.Name == "VariableName")?.Value;
                if (string.IsNullOrEmpty(countVariable))
                {
                    gaps.Add(new GenerationGap(taskName, $"{componentKind} '{splitComponent.Name}' output '{outputName}' passes through RowCount '{next.Name}', which names no variable -- not supported"));
                    return null;
                }
                rowCountVariables.Add(countVariable);

                var countOutput = next.Outputs.FirstOrDefault(o => o.IsErrorOut != true);
                var countOnward = countOutput is null ? null : pipeline.Paths.FirstOrDefault(p => p.StartId == countOutput.RefId);
                if (countOnward is null)
                {
                    // Dead end: the branch only counts. Nothing is written anywhere, the variable is.
                    return new ConditionalSplitBranchPlan(outputName, friendlyExpression, derivedColumns, Destination: null, Discarded: true,
                        RowCountVariables: rowCountVariables);
                }
                currentOutputRefId = countOutput!.RefId;
                continue;
            }

            // Widened to include Flat File Destination for Multicast (added 2026-08-28): the real
            // evidenced shape (RBC_Demo_ETL's own DFT_FixedWidthImport) fans one Multicast to a
            // Flat File Destination AND an OLE DB Destination from the same component -- no
            // Conditional Split fixture ever needed this branch target before, but the check is a
            // strict widening (adds an acceptance case, restricts nothing), so it's safe here too.
            if (next.ComponentClassId is "Microsoft.OLEDBDestination" or "Microsoft.FlatFileDestination" || next.AdoNetDestination is not null)
                return new ConditionalSplitBranchPlan(outputName, friendlyExpression, derivedColumns, next, Commands: commands,
                    DataConversions: branchDataConversions.Count > 0 ? branchDataConversions : null,
                    RowCountVariables: rowCountVariables.Count > 0 ? rowCountVariables : null);

            // Gated to SCD only (Phase 7). An OLE DB Command is a per-row parameterized statement,
            // and a dimension load routinely needs one on a branch: the real evidenced package's
            // own Changing Attribute Updates Output TERMINATES in one (a Type 1 in-place UPDATE,
            // no destination at all) while its Historical Attribute Inserts Output passes THROUGH
            // one (closing the outgoing dimension row) before reaching a destination. Both shapes
            // are handled here by the presence or absence of an outgoing path -- terminal means
            // this branch has no sink; mid-chain means record it and keep walking. Left untouched
            // for every other componentKind, where an OLE DB Command mid-chain remains the
            // unsupported component it has always been.
            if (componentKind == "SCD" && next.ComponentClassId == "Microsoft.OLEDBCommand")
            {
                commands.Add(next);

                var commandOutput = next.Outputs.FirstOrDefault(o => o.IsErrorOut != true);
                var commandOnward = commandOutput is null ? null : pipeline.Paths.FirstOrDefault(p => p.StartId == commandOutput.RefId);
                if (commandOnward is null)
                    return new ConditionalSplitBranchPlan(outputName, friendlyExpression, derivedColumns, Destination: null, Commands: commands);

                currentOutputRefId = commandOutput!.RefId;
                continue;
            }

            // "Microsoft.Aggregate" is gated to Multicast only, added 2026-09-02 alongside the
            // discard recognition above -- purely structural (this walk doesn't inspect column
            // identity, only where the chain eventually connects), so it's deliberately NOT added
            // to derivedColumns the way a real passthrough is: an Aggregate changes the row shape
            // entirely (fewer rows, a new column set), and that value-level resolution is handled
            // entirely by the already-existing, independently-invoked PlanAggregate/
            // AggregateRowEmitter/GenerateAggregateFlow machinery (reused directly by whichever
            // Lookup/Aggregate composition consumes this Multicast -- see DataFlowPlan.Lookup's
            // own doc comment), not reimplemented here. Safe to widen to Conditional Split too by
            // the same reasoning, but kept Multicast-only since it is unevidenced there.
            // "Microsoft.DataConvert" joined the walk for Conditional Split (2026-12): ~3 real client
            // packages convert types on a split branch before its destination. Recorded (like a
            // Derived Column) so the branch's own transform resolves the converted columns.
            if (next.ComponentClassId is "Microsoft.DerivedColumn" or "Microsoft.UnionAll" or "Microsoft.Sort" or "Microsoft.Merge"
                || (componentKind == "Multicast" && next.ComponentClassId == "Microsoft.Aggregate")
                || (componentKind == "Conditional Split" && next.ComponentClassId == "Microsoft.DataConvert"))
            {
                if (next.ComponentClassId == "Microsoft.DerivedColumn")
                    derivedColumns.Add(next);
                else if (next.ComponentClassId == "Microsoft.DataConvert")
                    branchDataConversions.Add(next);

                var nextOutput = next.Outputs.FirstOrDefault(o => o.IsErrorOut != true);
                if (nextOutput is null)
                {
                    gaps.Add(new GenerationGap(taskName,
                        $"{componentKind} output '{outputName}' on '{splitComponent.Name}' passes through '{next.Name}', which has no non-error output -- not supported"));
                    return null;
                }

                currentOutputRefId = nextOutput.RefId;
                continue;
            }

            gaps.Add(new GenerationGap(taskName,
                $"{componentKind} output '{outputName}' on '{splitComponent.Name}' passes through '{next.Name}' ({next.ComponentClassId}) before reaching a destination -- not supported"));
            return null;
        }

        gaps.Add(new GenerationGap(taskName,
            $"{componentKind} output '{outputName}' on '{splitComponent.Name}' does not reach an OLE DB Destination within {MaxBranchChainHops} hops -- not supported"));
        return null;
    }
}
