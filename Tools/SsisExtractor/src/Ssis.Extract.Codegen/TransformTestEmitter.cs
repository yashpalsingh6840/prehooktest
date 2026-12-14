using System.Globalization;

using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Pipeline;
using Ssis.Extract.Model.Shared;
using Ssis.Runtime.Expressions;

namespace Ssis.Extract.Codegen;

/// <summary>Everything <see cref="TransformTestEmitter"/> needs to scaffold one starter test
/// class for a Data Flow Task's transform. Deliberately a SUBSET of <see cref="TransformRequest"/>'s
/// own fields, not a shared type -- see this emitter's own doc comment for why its scope is
/// narrower than what <see cref="TransformEmitter"/> itself supports.</summary>
public sealed record TransformTestRequest(
    string TestNamespace,
    string TransformClassName,
    string MappingNamespace,
    string RowTypeNamespace,
    string RowTypeName,
    string EntityNamespace,
    string EntityName,
    PipelineSpec Pipeline,
    IReadOnlyList<PipelineComponentSpec>? DerivedColumns,
    PipelineComponentSpec DestinationComponent,
    IReadOnlyList<PipelineComponentSpec>? DataConversions = null,
    // Phase 1 of the unsupported-component-types plan: Microsoft.CopyMap ("Copy Column"). Not
    // part of this pilot's own coverage scope (see the class doc comment's "Pilot scope"
    // section) -- passed through only so a Copy Column column reaching this destination is
    // recognized and skipped with an explicit gap, rather than silently falling into the
    // plain-passthrough branch below and asserting against a row property that does not exist.
    IReadOnlyList<PipelineComponentSpec>? CopyMaps = null,
    // Phase 6.7 (independent-review fix plan): the EXACT nullableColumnNames set
    // PackageGenerator.ResolveNullableColumnNames computed for THIS flow -- not re-derived here,
    // because a Conditional Split/Multicast branch's own per-branch Derived Column is excluded
    // from that computation (it only ever inspects the flow's single, SHARED DerivedColumn; see
    // that method's own doc comment), so recomputing from this request's own (combined, branch +
    // shared) DerivedColumns list would disagree with what EntityEmitter/SqlRowEmitter actually
    // made nullable for a branch. Used only to decide which referenced column, if any, a NULL
    // input row may safely be built for -- see "Pilot scope" below.
    IReadOnlySet<string>? NullableColumnNames = null,
    // U3 (Wave U): the registry the transform emitter shared with this package, so this emitter only
    // references Derived Column / Data Conversion holder classes that were actually emitted. Null
    // (direct unit tests) keeps the pre-U3 output: no holder-level starter tests.
    ComponentHolderRegistry? Holders = null);

/// <summary>
/// Scaffolds ONE starter xUnit test class per Data Flow Task transform, asserting the exact
/// input -&gt; function -&gt; output shape the original ask for this whole plan was about: given a
/// concrete <c>{RowType}</c> and a fixed <c>RowContext</c>, does <c>{Transform}.Map(row, ctx)</c>
/// produce the expected <c>{Entity}</c>. This is deliberately a STARTER, not a full auto-oracle
/// test generator -- see the "Pilot scope" section below for exactly what is and is not covered,
/// and CLAUDE.md-equivalent plan notes for why the remaining scope was deferred rather than
/// guessed at.
///
/// <para><b>Expected values are computed, not guessed, for every column this pilot covers</b> --
/// the same "gaps not guesses" discipline as everywhere else in this tool. A plain passthrough
/// column's expected value is trivially the same literal used for the row's own property (that
/// is what <see cref="TransformEmitter"/> itself emits: <c>Prop = row.Prop,</c> verbatim). A
/// <c>GETUTCDATE()</c>/<c>GETDATE()</c>-derived column's expected value is the SAME literal
/// <c>RowContext.LoadedAtUtc</c> the test itself constructs (again matching
/// <see cref="TransformEmitter"/>'s own translation, <c>Prop = ctx.LoadedAtUtc,</c> verbatim). A
/// genuinely computed column's expected value is evaluated through
/// <see cref="Ssis.Runtime.Expressions.SsisExpression"/> -- the SAME oracle library
/// <c>ssisx testgen</c>/gate 2 uses, itself independently verified against the real SSIS
/// evaluator (see docs/gate2-schema.md) -- fed the SAME literal values this test assigns to the
/// row's own referenced properties, so the row construction and the expected-value computation
/// can never disagree about what the input actually was.</para>
///
/// <para><b>Pilot scope, stated plainly rather than silently narrowed:</b> a flow needs a Derived
/// Column and/or a Data Conversion to get a starter test at all. This now includes a Conditional
/// Split/Multicast branch's own per-branch Derived Column (see <see cref="TransformTestRequest.DerivedColumns"/>,
/// plural -- a branch can carry both a shared upstream one and its own), called once per branch
/// from <c>PackageGenerator.GenerateConditionalSplitFlow</c>/<c>GenerateMulticastFlow</c> the same
/// way the single-destination path already does. Lookup/Merge Join/numeric-coercion flows still
/// get none -- each is a materially different shape needing its own row-construction strategy,
/// but each of those now surfaces a non-blocking <c>TestOracle</c> gap instead of staying silent
/// when it actually has a Derived Column/Data Conversion to be missing a test for
/// (see <c>PackageGenerator.GenerateMergeJoinFlow</c>/<c>GenerateLookupFlow</c>). Aggregate is the
/// one exception left with no gap at all, and deliberately so: its own row type has only group/
/// aggregated columns, with no clean analog of "the flow's own Derived Column" to gap on the way
/// there is for the other shapes (a pre-aggregation Derived Column, if any, belongs to the
/// SOURCE side, a different question) -- naming that correctly needs its own design work, not a
/// mechanical one-liner, so it is named here as a real follow-up rather than guessed at.
/// Within a Derived-Column-bearing flow, a computed column's expected value is rendered against
/// its OWN destination CLR type (<c>column.Type.ClrTypeName</c> -- <c>string</c>/<c>short</c>/
/// <c>int</c>/<c>long</c>/<c>float</c>/<c>double</c>/<c>decimal</c>/<c>bool</c>/<c>DateOnly</c>/
/// <c>DateTime</c>, see <see cref="TryRenderOracleLiteral"/>) -- Phase 6.7 (independent-review fix
/// plan) dropped the earlier "string-only" restriction, since the oracle itself already computes
/// a typed <see cref="Ssis.Runtime.Expressions.SsisValue"/> regardless of the SSIS-EXPRESSION
/// output type; only the LITERAL RENDERING needed a value-to-literal bridge, not the evaluation.
/// A CLR type this bridge doesn't know (yet) degrades to a gap rather than guessing a literal that
/// might not even compile.
///
/// <para><b>Phase 6.7 also adds two more representative rows, both oracle-computed rather than
/// guessed, for the exact shapes this pilot can predict without re-implementing
/// <c>ExpressionTranslator</c>'s own logic:</b> a NULL-input row for any Derived Column that
/// guards a referenced column with <c>ISNULL(x)</c> (see <see cref="NullabilityInference"/>) --
/// restricted to the one case this pilot can be SURE compiles, a column in
/// <see cref="TransformTestRequest.NullableColumnNames"/> (the authoritative set
/// <c>PackageGenerator</c> itself computed for this exact flow, not re-derived) on a row whose
/// SOURCE is SQL (only <c>SqlRowEmitter</c> honors that set -- a CSV/Excel/XML-sourced row's own
/// property stays non-nullable regardless of ISNULL usage, so assigning <c>null</c> there would
/// not compile); and an exact-width / one-character-over-width pair for the one shape this pilot
/// can predict an EXACT output length for without re-implementing the translator -- a plain
/// linear concatenation of string references/literals under an outer <c>(DT_WSTR/DT_STR,n)</c>
/// cast (e.g. <c>(DT_WSTR,101)(FirstName + " " + LastName)</c>), asserting the measured
/// <c>Etl.Core.Ssis.WidthGuard</c> behaviour: succeeds at exactly <c>n</c> characters, throws
/// <c>SsisTruncationException</c> at <c>n+1</c>. Any other shape (a function call, a nested cast,
/// a numeric operand) is left without these two extra rows rather than guessing a length it might
/// not actually produce -- not a gap, since the main assertion above still covers the column.</para>
///
/// A Data-Conversion-produced
/// column IS covered for every target type <see cref="TransformEmitter"/> itself translates
/// (<c>DT_I4</c>/<c>DT_DBDATE</c>/<c>DT_R8</c>/<c>DT_BOOL</c>/<c>DT_I2</c>/<c>DT_I8</c>/
/// <c>DT_DBTIMESTAMP</c>/<c>DT_WSTR</c>) -- unlike the Derived-Column case, a Data Conversion's
/// non-string targets need no value-to-literal bridge at all, because its whole translation is a
/// single deterministic <c>string.TryParse</c>-family call (see <c>SsisFnEmitter</c>'s own
/// emitted bodies), not the SSIS expression language -- so the expected value is computed by
/// literally invoking the SAME .NET parse call this pilot's own <c>RepresentativeDataConversion</c>
/// uses, on the SAME representative raw string the row is built from, rather than hand-encoding a
/// parsed result that could quietly drift from what the generated code actually does. A Derived
/// Column expression that CROSS-REFERENCES a Data-Conversion-produced column (e.g. <c>ISNULL(
/// SignupDate_dt) ? -1 : DATEDIFF(...)</c>) is deliberately NOT attempted -- that referenced name
/// has no row property of its own (it's a value computed inline via <c>SsisFn.ToNullable*</c> at
/// <c>Map()</c> time), and naively resolving it via <see cref="TransformEmitter.BuildColumnTypeLookup"/>
/// the way an ordinary referenced column resolves would silently emit a row initializer assigning
/// a property that doesn't exist. Detected explicitly (a referenced column whose own producer is
/// a "DataConversion" lineage edge) and reported as a gap instead. A column outside all of this
/// scope is skipped with a non-blocking <see cref="GenerationGap"/> naming exactly what to add by
/// hand -- never silently dropped, and never guessed at.</para>
/// </summary>
public static class TransformTestEmitter
{
    public static EmitResult Emit(TransformTestRequest request)
    {
        var derivedColumns = request.DerivedColumns ?? [];
        var dataConversions = request.DataConversions ?? [];

        var gaps = new List<GenerationGap>();
        var lineage = LineageBuilder.Build(request.Pipeline);
        var columnTypes = TransformEmitter.BuildColumnTypeLookup(request.Pipeline);

        // Phase 6.2 (independent-review fix plan): a flow with NEITHER a Derived Column NOR a
        // Data Conversion can still carry TransformEmitter's own numeric-passthrough-coercion
        // family (NarrowR8ToI4/NarrowI8ToI4/NarrowNumericToI4/NarrowR4ToI4/WidenI4ToNumeric/
        // ParseWstrToI4 -- see that emitter's own doc comment for the measured rounding rules
        // each one reproduces). Before this, such a column fell straight into the plain-
        // passthrough branch below, which asserts `result.X == row.X` -- true but VACUOUS for a
        // coercion, since it never actually exercises the SsisFn.* call at all (row.X and
        // result.X are different CLR types on a coercion column, so a plain passthrough assertion
        // could never even compile there in the first place -- this pilot simply skipped the
        // column with a gap). Detected here, mirroring TransformEmitter's OWN detection exactly
        // (same source/destination CLR type pairing, same DestinationComponent), so the two can
        // never disagree about which columns are coercions.
        var coercionColumns = DetectCoercionColumns(request);

        // Neither a Derived Column, a Data Conversion, nor a coercion column -- nothing for this
        // pilot to compute an expected value against yet (a pure passthrough flow's own "test"
        // would just restate the mapping with no independent check of anything). Not a gap: there
        // is genuinely nothing missing here, this shape is simply out of THIS emitter's pilot
        // scope.
        if (derivedColumns.Count == 0 && dataConversions.Count == 0 && coercionColumns.Count == 0)
            return new EmitResult([], []);

        // A Conditional Split/Multicast branch can carry BOTH a shared upstream Derived Column
        // and its own per-branch one (e.g. SyntheticConditionalSplitRemerge.dtsx) -- first
        // registration wins on a name collision, matching TransformEmitter's own
        // TransformRequest.DerivedColumns merge precedent (no evidenced real package needs a
        // second one to win).
        var computedByName = new Dictionary<string, PipelineOutputColumnSpec>();
        foreach (var derivedColumn in derivedColumns)
            foreach (var output in derivedColumn.Outputs.Where(o => o.IsErrorOut != true))
                foreach (var col in output.Columns.Where(c => c.Expression is not null))
                    computedByName.TryAdd(col.Name, col);

        // A Data Conversion output column has no Expression at all (see DataConvertPayload's own
        // doc comment) -- keyed separately here, same split TransformEmitter itself makes.
        var convertedByName = new Dictionary<string, DataConversionColumnSpec>();
        foreach (var dataConversion in dataConversions)
            foreach (var col in dataConversion.DataConvert?.Columns ?? [])
                convertedByName.TryAdd(col.OutputColumnName, col);

        var copiedByName = new Dictionary<string, CopyMapColumnSpec>();
        foreach (var copyMap in request.CopyMaps ?? [])
            foreach (var col in copyMap.CopyMap?.Columns ?? [])
                copiedByName.TryAdd(col.OutputColumnName, col);

        var resolved = PipelineResolver.ResolveDestinationInput(request.DestinationComponent);

        // The destination's own input column CACHES the SOURCE's buffer type (e.g. a Flat File
        // Source's own output column can override a column's type to DT_DBDATE/DT_DBTIMESTAMP
        // even though its real destination declares plain VARCHAR -- see CsvRowEmitter's own doc
        // comment). TransformEmitter itself detects this and either coerces or gaps a plain
        // passthrough column whose SOURCE buffer type disagrees with `column.Type` (the
        // DESTINATION's own resolved type, used below for both the row literal AND the assert).
        // This emitter used to have no equivalent check at all, so a mismatched column was always
        // treated as a trivial passthrough -- emitting a row-initializer literal typed for the
        // DESTINATION into a row property CsvRowEmitter actually declared with the SOURCE's own
        // (different) type, a real client CS0029 ("string" into "DateOnly"/"DateTime"). Rather
        // than replicate every one of TransformEmitter's own coercion branches here too (this is
        // a deliberately narrower STARTER-test pilot, see the class doc comment), any disagreement
        // at all is skipped with a gap -- consistent with this pilot's own "skip, don't guess"
        // philosophy, and never worse than what TransformEmitter itself would generate.
        var inputColumnsByRefId = request.DestinationComponent.Inputs.FirstOrDefault()?.Columns
            .ToDictionary(c => c.RefId) ?? [];

        // Independently reproduces EntityEmitter's own identifier mapping for THIS destination
        // (same PipelineResolver.ResolveDestinationInput list, same order) -- see
        // PackageGenerator.MakeColumnIdentifierResolver's own doc comment. Every `result.{X}`
        // assertion below routes through this.
        var destinationIdentifierOf = PackageGenerator.MakeColumnIdentifierResolver();

        // The row's own representative literal values, keyed by ROW PROPERTY name -- shared
        // between every column that references or IS a given property, so e.g. EmployeeID (both
        // a plain passthrough destination column AND referenced inside EmployeeKey's own
        // expression) gets exactly one value used consistently everywhere it appears. Order
        // tracked explicitly (not relying on Dictionary's own enumeration order) so repeated
        // generation is byte-identical, the same discipline every other emitter in this tool
        // follows. Callers pass the RAW source column name; sanitized here, uniformly, so every
        // caller's own lookup/assignment agrees regardless of which one ran first.
        var rowLiterals = new Dictionary<string, string>(StringComparer.Ordinal);
        var rowLiteralOrder = new List<string>();
        void AssignRowLiteral(string rawPropertyName, string literal)
        {
            var id = PackageGenerator.SanitizeIdentifier(rawPropertyName);
            if (rowLiterals.TryAdd(id, literal)) rowLiteralOrder.Add(id);
        }

        const string fixedLoadedAtUtc = "new DateTime(2020, 6, 15, 12, 0, 0, DateTimeKind.Utc)";
        var assertions = new List<string>();
        // U3 (Wave U): direct calls to a Derived Column's own static holder method, one per computed
        // column whose expected value this emitter already asserts through the transform.
        var directDerCases = new List<(PipelineComponentSpec Owner, string Method, string Literal)>();
        void AddDirectDerCase(string columnName, string destId, string literal)
        {
            var owner = derivedColumns.FirstOrDefault(dc => dc.Outputs.Any(o => o.Columns.Any(c => c.Name == columnName && c.Expression is not null)));
            if (owner is not null) directDerCases.Add((owner, destId, literal));
        }
        // Second row for the coercion columns: the OTHER midpoint (3.5 -> 4), so the pair 2.5/3.5
        // together pins ties-to-even against truncation and against away-from-zero rounding.
        var altOverrides = new List<(string Id, string Literal)>();
        var altAssertions = new List<string>();

        // Phase 6.7 (independent-review fix plan): collected while walking the computed-by-name
        // branch below, assembled into extra Facts AFTER the loop (once rowLiterals/rowLiteralOrder
        // hold every referenced column's own baseline representative value) -- see this class's
        // own doc comment.
        var nullPropagationCandidates = new List<DerivedColumnNullCase>();
        var widthCandidates = new List<DerivedColumnWidthCase>();

        foreach (var column in resolved.Columns)
        {
            // The C# identifier EntityEmitter declared for this SAME raw external column name --
            // every `result.{X}` assertion below routes through this.
            var destId = destinationIdentifierOf(column.ExternalColumnName);

            if (computedByName.TryGetValue(column.PipelineColumnName, out var derivedCol))
            {
                var friendly = derivedCol.FriendlyExpression ?? derivedCol.Expression;
                if (friendly is null) continue; // unreachable: computedByName only holds columns with Expression is not null

                ExprNode ast;
                try { ast = SsisExpression.Parse(friendly); }
                catch (SsisExpressionError ex)
                {
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                        $"starter test not generated for this column -- its expression could not be parsed: {ex.Message}. Add an assertion by hand.", IsBlocking: false));
                    continue;
                }

                if (ast is FunctionCall { Name: "GETUTCDATE" or "GETDATE", Args.Count: 0 })
                {
                    assertions.Add($"        // {derivedCol.Name} <- {friendly}");
                    assertions.Add($"        Assert.Equal({fixedLoadedAtUtc}, result.{destId});");
                    AddDirectDerCase(derivedCol.Name, destId, fixedLoadedAtUtc);
                    continue;
                }

                var referencedEdges = lineage.Edges.Where(e => e.Kind == "ExpressionDerived" && e.ToColumnRefId == derivedCol.RefId).ToList();
                var referencedNames = referencedEdges.Select(e => e.FromColumnName).Distinct().ToList();

                var env = new Dictionary<string, SsisValue>();
                var referencedSsisTypeByName = new Dictionary<string, SsisType>(StringComparer.Ordinal);
                var unresolved = false;
                foreach (var edge in referencedEdges)
                {
                    if (env.ContainsKey(edge.FromColumnName)) continue;

                    // A reference to a Data-Conversion-PRODUCED column has no row property of its
                    // own (it's a value computed inline via SsisFn.ToNullable* at Map() time, not
                    // a raw source column) -- resolving it the way an ordinary referenced column
                    // resolves below would silently emit a row initializer assigning a property
                    // that doesn't exist. See this emitter's own class doc comment.
                    if (lineage.Edges.Any(de => de.Kind == "DataConversion" && de.ToColumnRefId == edge.FromColumnRefId))
                    {
                        unresolved = true;
                        break;
                    }

                    if (!columnTypes.TryGetValue(edge.FromColumnRefId, out var producer)
                        || TransformEmitter.MapPipelineTypeToSsisType(producer.DataType) is not { } ssisType
                        || SsisPipelineTypeMap.Resolve(producer.DataType) is not { } clrType)
                    {
                        unresolved = true;
                        break;
                    }

                    env[edge.FromColumnName] = RepresentativeOracleValue(ssisType, edge.FromColumnName);
                    referencedSsisTypeByName[edge.FromColumnName] = ssisType;
                    AssignRowLiteral(edge.FromColumnName, RepresentativeLiteral(clrType.ClrTypeName, edge.FromColumnName));
                }

                if (unresolved || referencedNames.Any(n => !env.ContainsKey(n)))
                {
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                        "starter test not generated for this column -- a referenced column's pipeline type could not be resolved (or is itself produced by a Data Conversion, which this pilot does not follow as a cross-reference). Add an assertion by hand.", IsBlocking: false));
                    continue;
                }

                // Phase 6.7 (independent-review fix plan): an exact-width / one-character-over
                // boundary pair, for the one shape this pilot can predict an EXACT output length
                // for without re-implementing ExpressionTranslator -- a plain linear
                // concatenation of string references/literals directly under an outer
                // (DT_WSTR/DT_STR,n) cast (e.g. LoadEmployees' own
                // FullName <- (DT_WSTR,101)(FirstName + " " + LastName)). Computed independently
                // of whether the ordinary representative-row assertion below succeeds -- a
                // column can get a width test even if its own main assertion later degrades to a
                // gap for an unrelated reason. Anything else (a function call, a nested cast, a
                // numeric operand) leaves `leaves` incomplete and is left without this pair
                // rather than guessing a length it might not actually produce.
                if (ast is Cast { Type: SsisType.WStr or SsisType.Str, Arg1: int declaredWidth } widthCast
                    && column.Type?.ClrTypeName == "string")
                {
                    var leaves = new List<ExprNode>();
                    if (TryDecomposeLinearConcat(widthCast.Operand, leaves)
                        && leaves.OfType<Reference>().All(r => referencedSsisTypeByName.ContainsKey(r.Name))
                        && AnalyzeLinearConcat(leaves) is { } plan)
                    {
                        widthCandidates.Add(new DerivedColumnWidthCase(derivedCol.Name, destId, friendly, declaredWidth, plan, referencedSsisTypeByName));
                    }
                }

                if (column.Type is not { } destClrType)
                {
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                        $"starter test not generated for this column -- its external data type ('{column.ExternalDataType ?? "(unknown)"}') has no CLR mapping. Add an assertion by hand.", IsBlocking: false));
                    continue;
                }

                SsisValue evaluated;
                try { evaluated = SsisExpression.Evaluate(friendly, env); }
                catch (SsisExpressionError ex)
                {
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                        $"starter test not generated for this column -- could not evaluate a representative case: {ex.Message}. Add an assertion by hand.", IsBlocking: false));
                    continue;
                }
                if (evaluated.IsNull)
                {
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                        "starter test not generated for this column -- the representative case evaluated to NULL, which this pilot does not assert. Add an assertion by hand.", IsBlocking: false));
                    continue;
                }

                var literal = TryRenderOracleLiteral(evaluated, destClrType.ClrTypeName);
                if (literal is null)
                {
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                        $"starter test not generated for this column -- this pilot has no literal renderer for CLR type '{destClrType.ClrTypeName}'. Add an assertion by hand.", IsBlocking: false));
                    continue;
                }

                assertions.Add($"        // {derivedCol.Name} <- {friendly}");
                assertions.Add($"        Assert.Equal({literal}, result.{destId});");
                AddDirectDerCase(derivedCol.Name, destId, literal);

                // Phase 6.7: a NULL-input row (below, after the loop) is only safe to build for a
                // column whose referenced name is BOTH in NullableColumnNames (the authoritative
                // set PackageGenerator actually computed for this flow) AND genuinely nullable on
                // the row type (SQL-sourced only -- see this class's own doc comment) -- deferred
                // until every column has been walked, since the SQL-sourced check is per-FLOW,
                // not per-column.
                nullPropagationCandidates.Add(new DerivedColumnNullCase(destId, derivedCol.Name, friendly, referencedEdges, destClrType.ClrTypeName));
            }
            else if (convertedByName.TryGetValue(column.PipelineColumnName, out var conversion))
            {
                var edge = lineage.Edges.FirstOrDefault(e => e.Kind == "DataConversion" && e.ToColumnName == column.PipelineColumnName);
                if (edge is null)
                {
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                        "starter test not generated for this column -- its Data Conversion source column could not be resolved. Add an assertion by hand.", IsBlocking: false));
                    continue;
                }

                var representative = RepresentativeDataConversion(conversion.TargetDataType, conversion.Length);
                if (representative is not { } rep)
                {
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                        $"starter test not generated for this column -- this pilot has no representative value for Data Conversion target type '{conversion.TargetDataType ?? "(unknown)"}'. Add an assertion by hand.", IsBlocking: false));
                    continue;
                }

                if (rowLiterals.TryGetValue(PackageGenerator.SanitizeIdentifier(edge.FromColumnName), out var existingLiteral) && existingLiteral != rep.RawLiteral)
                {
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                        $"starter test not generated for this column -- its raw source column '{edge.FromColumnName}' already has a different representative value assigned elsewhere in this row. Add an assertion by hand.", IsBlocking: false));
                    continue;
                }
                AssignRowLiteral(edge.FromColumnName, rep.RawLiteral);

                assertions.Add($"        // {column.ExternalColumnName} <- Data Conversion ({edge.FromColumnName} -> {conversion.TargetDataType})");
                assertions.Add($"        Assert.Equal({rep.ExpectedLiteral}, result.{destId});");
            }
            else if (copiedByName.ContainsKey(column.PipelineColumnName))
            {
                // A Copy Column ("Microsoft.CopyMap") output -- out of this pilot's own scope
                // (see the class doc comment's "Pilot scope" section), reported explicitly rather
                // than silently falling into the plain-passthrough branch below, which would
                // otherwise assign a representative literal keyed by the COPIED column's own
                // name (e.g. "EmployeeID_Copy") -- a row property that does not exist, since
                // TransformEmitter resolves it as `row.{trueSourceColumn}`, not a same-named one.
                gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                    "starter test not generated for this column -- it is produced by a Copy Column (Microsoft.CopyMap) component, which this pilot does not cover yet. Add an assertion by hand.", IsBlocking: false));
            }
            else if (coercionColumns.TryGetValue(column.PipelineColumnName, out var coercion))
            {
                // Phase 6.2: a plain-passthrough numeric/string coercion column -- the row's own
                // literal is the RAW (pre-coercion) value TransformEmitter's own doc comment
                // measured against real SSIS (a midpoint, so the ties-to-even rounding rule is
                // genuinely exercised, not just an ordinary non-midpoint value that any naive
                // rounding would also get right), and the expected result is what SsisFn.* itself
                // is documented to produce for that exact input.
                AssignRowLiteral(column.PipelineColumnName, coercion.RawLiteral);
                assertions.Add($"        // {column.ExternalColumnName} <- {coercion.Description}");
                assertions.Add($"        Assert.Equal({coercion.ExpectedLiteral}, result.{destId});");
                if (coercion.AltRawLiteral is not null && coercion.AltExpectedLiteral is not null)
                {
                    altOverrides.Add((PackageGenerator.SanitizeIdentifier(column.PipelineColumnName), coercion.AltRawLiteral));
                    altAssertions.Add($"        Assert.Equal({coercion.AltExpectedLiteral}, result.{destId}); // {column.ExternalColumnName}: second midpoint");
                }
            }
            else
            {
                if (column.Type is not { } clrType)
                {
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                        $"starter test not generated for this column -- its external data type ('{column.ExternalDataType ?? "(unknown)"}') has no CLR mapping. Add an assertion by hand.", IsBlocking: false));
                    continue;
                }

                if (inputColumnsByRefId.TryGetValue(column.PipelineColumnRefId, out var inputColumn)
                    && SsisPipelineTypeMap.Resolve(inputColumn.CachedDataType) is { } sourceType
                    && sourceType.ClrTypeName != clrType.ClrTypeName)
                {
                    gaps.Add(new GenerationGap($"{request.EntityName}.{column.ExternalColumnName}",
                        $"starter test not generated for this column -- its source buffer type ({sourceType.ClrTypeName}) disagrees with its destination type ({clrType.ClrTypeName}); the generated row type's own property is typed for the SOURCE side, not the destination, so this pilot cannot assume a plain passthrough value here. Add an assertion by hand.", IsBlocking: false));
                    continue;
                }

                var literal = RepresentativeLiteral(clrType.ClrTypeName, column.PipelineColumnName);
                AssignRowLiteral(column.PipelineColumnName, literal);
                assertions.Add($"        Assert.Equal({literal}, result.{destId});");
            }
        }

        // --- Phase 6.7: build the extra NULL-input / width-boundary Facts now that every column
        // has been walked (rowLiterals/rowLiteralOrder hold every referenced column's own
        // baseline representative value, and nullPropagationCandidates/widthCandidates hold
        // everything collected during the loop above). Built as whole Fact-method line blocks
        // BEFORE deciding whether to bail -- a flow can have zero main-assertion columns and
        // still get a width/null Fact (or vice versa), so the "nothing to emit" check below has
        // to see both.
        List<string> BuildFactWithResult(string methodName, IReadOnlyDictionary<string, string> overridesById, IReadOnlyList<string> bodyLines)
        {
            var f = new List<string> { "", "    [Fact]", $"    public void {methodName}()", "    {", $"        var row = new {request.RowTypeName}", "        {" };
            foreach (var name in rowLiteralOrder)
                f.Add($"            {name} = {(overridesById.TryGetValue(name, out var ov) ? ov : rowLiterals[name])},");
            f.Add("        };");
            f.Add(CtxDecl(request, fixedLoadedAtUtc, Literal(request.TransformClassName)));
            f.Add("");
            f.Add($"        var result = new {request.TransformClassName}().Map(row, ctx);");
            f.Add("");
            f.AddRange(bodyLines);
            f.Add("    }");
            return f;
        }

        List<string> BuildThrowsFact(string methodName, IReadOnlyDictionary<string, string> overridesById, string comment, string exceptionTypeName)
        {
            var f = new List<string> { "", "    [Fact]", $"    public void {methodName}()", "    {", $"        var row = new {request.RowTypeName}", "        {" };
            foreach (var name in rowLiteralOrder)
                f.Add($"            {name} = {(overridesById.TryGetValue(name, out var ov) ? ov : rowLiterals[name])},");
            f.Add("        };");
            f.Add(CtxDecl(request, fixedLoadedAtUtc, Literal(request.TransformClassName)));
            f.Add("");
            f.Add($"        // {comment}");
            f.Add($"        Assert.Throws<{exceptionTypeName}>(() => new {request.TransformClassName}().Map(row, ctx));");
            f.Add("    }");
            return f;
        }

        var extraFacts = new List<List<string>>();
        var usesWidthGuardException = false;

        // NULL-input row -- restricted to the one case this pilot can be SURE compiles: a
        // referenced column both in NullableColumnNames (the set PackageGenerator itself
        // computed for THIS flow -- see TransformTestRequest.NullableColumnNames's own doc
        // comment for why it's threaded in rather than re-derived here) and on a row whose
        // SOURCE is SQL (only SqlRowEmitter honors that set).
        {
            var nullableColumnNames = request.NullableColumnNames ?? new HashSet<string>(StringComparer.Ordinal);
            var rowIsSqlSourced = !request.Pipeline.Components.Any(c =>
                c.ComponentClassId is "Microsoft.FlatFileSource" or "Microsoft.ExcelSource" or "Microsoft.XMLSourceAdapter");

            if (rowIsSqlSourced && nullableColumnNames.Count > 0)
            {
                var nullBody = new List<string>();
                var nullOverridesById = new Dictionary<string, string>(StringComparer.Ordinal);

                foreach (var nullCase in nullPropagationCandidates)
                {
                    var guarded = nullCase.ReferencedEdges.Where(e => nullableColumnNames.Contains(e.FromColumnName)).ToList();
                    if (guarded.Count == 0) continue;

                    var overrideEnv = new Dictionary<string, SsisValue>();
                    var resolvable = true;
                    foreach (var edge in nullCase.ReferencedEdges)
                    {
                        if (overrideEnv.ContainsKey(edge.FromColumnName)) continue;
                        if (!columnTypes.TryGetValue(edge.FromColumnRefId, out var producer)
                            || TransformEmitter.MapPipelineTypeToSsisType(producer.DataType) is not { } ssisType)
                        {
                            resolvable = false;
                            break;
                        }
                        overrideEnv[edge.FromColumnName] = nullableColumnNames.Contains(edge.FromColumnName)
                            ? SsisValue.Null(ssisType)
                            : RepresentativeOracleValue(ssisType, edge.FromColumnName);
                    }
                    if (!resolvable) continue;

                    SsisValue? result = null;
                    try { result = SsisExpression.Evaluate(nullCase.Friendly, overrideEnv); }
                    catch (SsisExpressionError) { continue; } // best-effort: skip this column's NULL row rather than guess

                    if (result is not { IsNull: false } ok) continue;
                    var literal = TryRenderOracleLiteral(ok, nullCase.DestClrTypeName);
                    if (literal is null) continue;

                    foreach (var edge in guarded)
                        nullOverridesById[PackageGenerator.SanitizeIdentifier(edge.FromColumnName)] = "null";
                    nullBody.Add($"        Assert.Equal({literal}, result.{nullCase.DestId}); // {nullCase.ColumnName}: ISNULL({string.Join(", ", guarded.Select(e => e.FromColumnName).Distinct())}) branch");
                }

                if (nullBody.Count > 0)
                    extraFacts.Add(BuildFactWithResult("Map_PropagatesNull_ThroughAnIsNullGuardedReference", nullOverridesById, nullBody));
            }
        }

        // Exact-width / one-character-over boundary pair, one per linear-concat width candidate.
        foreach (var candidate in widthCandidates)
        {
            if (TryComputeFlexLength(candidate.Plan, candidate.Width, out var atWidthFlexLen))
            {
                var env = BuildLinearConcatEnv(candidate, atWidthFlexLen);
                SsisValue? evaluated = null;
                try { evaluated = SsisExpression.Evaluate(candidate.Friendly, env); }
                catch (SsisExpressionError) { /* best-effort: skip this boundary row rather than guess */ }

                if (evaluated is { IsNull: false } ok)
                {
                    var overrides = BuildLinearConcatOverrides(candidate, atWidthFlexLen);
                    var body = new List<string>
                    {
                        $"        // {candidate.ColumnName}: exactly at its declared width ({candidate.Width} chars)",
                        $"        Assert.Equal({Literal(ok.ToDisplayString())}, result.{candidate.DestId});",
                    };
                    extraFacts.Add(BuildFactWithResult($"Map_Accepts{candidate.DestId}ExactlyAtItsDeclaredWidth", overrides, body));
                }
            }

            if (TryComputeFlexLength(candidate.Plan, candidate.Width + 1, out var overWidthFlexLen))
            {
                var overrides = BuildLinearConcatOverrides(candidate, overWidthFlexLen);
                extraFacts.Add(BuildThrowsFact($"Map_ThrowsWhen{candidate.DestId}ExceedsItsDeclaredWidth", overrides,
                    $"{candidate.ColumnName}: one character over its declared width ({candidate.Width + 1} chars, limit {candidate.Width})",
                    "SsisTruncationException"));
                usesWidthGuardException = true;
            }
        }

        var rowInitLines = rowLiteralOrder.Select(name => $"            {name} = {rowLiterals[name]},").ToList();
        var u3Files = BuildU3Files(request, directDerCases, fixedLoadedAtUtc, rowInitLines);

        if (assertions.Count == 0 && extraFacts.Count == 0)
        {
            gaps.Add(new GenerationGap(request.EntityName,
                "no starter test generated -- every column fell outside this pilot's scope. See the other gaps reported for this entity.", IsBlocking: false));
            return new EmitResult(u3Files, gaps);
        }

        var lines = new List<string>
        {
            "// <auto-generated>",
            $"// Generated by `ssisx generate` -- a STARTER unit test for {request.TransformClassName}.Map,",
            "// scaffolding the input -> function -> output shape every generated transform follows.",
            "// This is deliberately not full coverage: extend it by hand for edge cases, additional",
            "// rows, or a column this generator's own pilot scope did not cover (see the package's",
            "// own generate-report.md for exactly which columns were skipped and why). Regenerating",
            "// this file freely discards any hand edits -- move those into a second file instead.",
            "// </auto-generated>",
            "using System;",
            "using Etl.Core.Abstractions;",
        };
        if (usesWidthGuardException) lines.Add("using Etl.Core.Ssis;");
        lines.Add($"using {request.RowTypeNamespace};");
        lines.Add($"using {request.MappingNamespace};");
        lines.Add($"using {request.EntityNamespace};");
        lines.Add("using Xunit;");
        lines.Add("");
        lines.Add($"namespace {request.TestNamespace};");
        lines.Add("");
        lines.Add($"public class {request.TransformClassName}Tests");
        lines.Add("{");

        if (assertions.Count > 0)
        {
            lines.Add("    [Fact]");
            lines.Add("    public void Map_ComputesExpectedOutput_ForARepresentativeRow()");
            lines.Add("    {");
            lines.Add($"        var row = new {request.RowTypeName}");
            lines.Add("        {");
            lines.AddRange(rowInitLines);
            lines.Add("        };");
            lines.Add(CtxDecl(request, fixedLoadedAtUtc, Literal(request.TransformClassName)));
            lines.Add("");
            lines.Add($"        var result = new {request.TransformClassName}().Map(row, ctx);");
            lines.Add("");
            lines.AddRange(assertions);
            lines.Add("    }");

            if (altAssertions.Count > 0)
            {
                var altById = altOverrides.ToDictionary(o => o.Id, o => o.Literal);
                lines.AddRange(BuildFactWithResult("Map_RoundsTheOtherMidpoint_ToEven", altById, altAssertions));
            }
        }

        foreach (var fact in extraFacts) lines.AddRange(fact);

        lines.Add("}");

        var files = new List<GeneratedFile> { new GeneratedFile($"{request.TransformClassName}Tests.cs", Rendering.JoinLines(lines)) };
        files.AddRange(u3Files);
        return new EmitResult(files, gaps);
    }

    /// <summary>U3 (Wave U): the direct-call starter tests for every Data Conversion holder and
    /// Derived Column holder this flow's transform actually references. Each file is emitted only when
    /// its holder class is known to exist (<see cref="ComponentHolderRegistry.IsEmitted"/>) and only once
    /// per package (<see cref="ComponentHolderRegistry.ShouldEmitTests"/>).</summary>
    private static List<GeneratedFile> BuildU3Files(TransformTestRequest request,
        List<(PipelineComponentSpec Owner, string Method, string Literal)> directDerCases,
        string fixedLoadedAtUtc, List<string> rowInitLines)
    {
        var files = new List<GeneratedFile>();
        var holders = request.Holders;
        if (holders is null) return files;
        var lineage = LineageBuilder.Build(request.Pipeline);

        foreach (var dataConversion in request.DataConversions ?? [])
        {
            var methods = TransformEmitter.ComputeDataConvertMethods(request.Pipeline, dataConversion, lineage);
            if (methods.Count == 0 || !holders.IsEmitted(dataConversion.RefId) || !holders.ShouldEmitTests(dataConversion.RefId)) continue;
            var className = holders.ReserveName(dataConversion.RefId, PackageGenerator.SanitizeIdentifier(dataConversion.Name));
            files.Add(new GeneratedFile($"{className}Tests.cs", Rendering.JoinLines(BuildDataConvertTests(request, className, methods))));
        }

        foreach (var group in directDerCases.GroupBy(c => c.Owner.RefId, StringComparer.Ordinal))
        {
            var owner = group.First().Owner;
            var cases = group.Where(c => holders.HasMethod(owner.RefId, c.Method)).DistinctBy(c => c.Method).ToList();
            if (cases.Count == 0 || !holders.IsEmitted(owner.RefId) || !holders.ShouldEmitTests(owner.RefId)) continue;
            var className = holders.ReserveName(owner.RefId, PackageGenerator.SanitizeIdentifier(owner.Name));
            files.Add(new GeneratedFile($"{className}Tests.cs", Rendering.JoinLines(BuildDerDirectTests(request, className, cases, fixedLoadedAtUtc, rowInitLines))));
        }
        return files;
    }

    private static List<string> TestFileHeader(TransformTestRequest request, string className, bool usesContext, string[] extraUsings)
    {
        var lines = new List<string>
        {
            "// <auto-generated>",
            $"// Generated by `ssisx generate` -- starter unit tests for the static holder class {className}.",
            "// Each test calls the holder method directly. Regenerating this file discards hand edits;",
            "// move those into a second file instead.",
            "// </auto-generated>",
            "using System;",
        };
        if (usesContext) lines.Add("using Etl.Core.Abstractions;");
        lines.Add($"using {request.RowTypeNamespace};");
        lines.Add($"using {request.MappingNamespace};");
        foreach (var extra in extraUsings) lines.Add(extra);
        lines.Add("using Xunit;");
        lines.Add("");
        lines.Add($"namespace {request.TestNamespace};");
        lines.Add("");
        lines.Add($"public class {className}Tests");
        lines.Add("{");
        return lines;
    }

    private static List<string> BuildDataConvertTests(TransformTestRequest request, string className, IReadOnlyList<TransformEmitter.DataConvertMethod> methods)
    {
        var lines = TestFileHeader(request, className, usesContext: false, extraUsings: []);
        var first = true;
        void Fact(string prop, string name, string value, string assertion)
        {
            if (!first) lines.Add("");
            first = false;
            lines.Add("    [Fact]");
            lines.Add($"    public void {name}()");
            lines.Add("    {");
            lines.Add($"        var row = new {request.RowTypeName} {{ {prop} = {value} }};");
            lines.Add($"        {assertion}");
            lines.Add("    }");
        }
        foreach (var method in methods)
        {
            var prop = PackageGenerator.SanitizeIdentifier(method.RawSourceName);
            var call = $"{className}.{method.MethodName}(row)";
            var isText = method.Conversion.TargetDataType?.ToLowerInvariant() is "wstr" or "str";
            if (isText)
            {
                if (method.Conversion.Length is not { } width) continue;
                var fits = new string('A', width);
                var over = new string('A', width + 1);
                Fact(prop, $"{method.MethodName}_KeepsTextThatFitsItsDeclaredWidth", $"\"{fits}\"", $"Assert.Equal(\"{fits}\", {call});");
                Fact(prop, $"{method.MethodName}_TruncatesTextOneCharacterOverItsDeclaredWidth", $"\"{over}\"", $"Assert.Equal(\"{fits}\", {call});");
            }
            else if (RepresentativeDataConversion(method.Conversion.TargetDataType, method.Conversion.Length) is { } rep)
            {
                Fact(prop, $"{method.MethodName}_ParsesValidText", rep.RawLiteral, $"Assert.Equal({rep.ExpectedLiteral}, {call});");
                Fact(prop, $"{method.MethodName}_InvalidTextIsNull", "\"not-a-value\"", $"Assert.Null({call});");
            }
            else continue;
            Fact(prop, $"{method.MethodName}_NullStaysNull", "null!", $"Assert.Null({call});");
        }
        lines.Add("}");
        return lines;
    }

    private static List<string> BuildDerDirectTests(TransformTestRequest request, string className,
        IReadOnlyList<(PipelineComponentSpec Owner, string Method, string Literal)> cases,
        string fixedLoadedAtUtc, List<string> rowInitLines)
    {
        var lines = TestFileHeader(request, className, usesContext: true, extraUsings: []);
        var first = true;
        foreach (var (_, method, literal) in cases)
        {
            if (!first) lines.Add("");
            first = false;
            lines.Add("    [Fact]");
            lines.Add($"    public void {method}_MatchesTheOracle()");
            lines.Add("    {");
            lines.Add($"        var row = new {request.RowTypeName}");
            lines.Add("        {");
            lines.AddRange(rowInitLines);
            lines.Add("        };");
            lines.Add(CtxDecl(request, fixedLoadedAtUtc, Literal(className)));
            lines.Add($"        Assert.Equal({literal}, {className}.{method}(row, ctx));");
            lines.Add("    }");
        }
        lines.Add("}");
        return lines;
    }

    /// <summary>One representative literal per CLR type this pilot's row/entity properties can
    /// take -- deliberately the SAME small, fixed values <c>ssisx testgen</c>'s own NormalValue
    /// uses (via <see cref="RepresentativeOracleValue"/>) when <paramref name="columnName"/> is
    /// omitted, so a human reading both a testgen file and a starter test recognizes the same
    /// convention. <c>internal</c> (not <c>private</c>) so <see cref="ComponentTestEmitter"/> can
    /// reuse the exact same values for a sink/source starter test's own synthesized rows, rather
    /// than a second, independently-drifting literal set.
    ///
    /// <para><b>Phase 6.1 (independent-review fix plan):</b> when <paramref name="columnName"/> is
    /// supplied, the literal is derived deterministically from the column's OWN name instead of a
    /// single shared constant -- a string becomes <c>"{Col}_1"</c>, a numeric type becomes
    /// <c>1 + StableSeed(columnName)</c>. This is what lets a starter test built from these values
    /// actually notice a swapped assignment (e.g. <c>FirstName</c>/<c>LastName</c> transposed in a
    /// concatenation, or a CSV header mapped to the wrong property) -- with every column carrying
    /// the SAME literal, two columns of the same CLR type were interchangeable and a swap between
    /// them was invisible to every assertion built on top of this method. Omitting the column name
    /// keeps the old, single-shared-value behaviour for a caller (e.g. a synthesized row that has no
    /// real column identity, like a Multicast/OLE DB Command stub) that genuinely has none to key
    /// off, or where two rows/columns being interchangeable is intentional (e.g.
    /// <see cref="ComponentTestEmitter.EmitSqlSinkTest"/>'s two identical synthesized rows).</para>
    /// </summary>
    internal static string RepresentativeLiteral(string clrTypeName, string? columnName = null)
    {
        var seed = columnName is null ? 7 : StableSeed(columnName);
        return clrTypeName switch
        {
            "string" => columnName is null ? "\"Sample\"" : Literal($"{columnName}_1"),
            "short" => $"(short){seed}",
            "int" => $"{seed}",
            "long" => $"{seed}L",
            "float" => $"{seed}.5f",
            "double" => $"{seed}.5",
            "decimal" => $"{seed}.5m",
            "bool" => "true",
            "DateOnly" => $"new DateOnly(2020, 6, {1 + (seed % 28)})",
            "DateTime" => $"new DateTime(2020, 6, {1 + (seed % 28)}, 12, 0, 0)",
            // A varbinary/image-typed destination column, added 2026-09-17: real, evidenced (the
            // real GitHub portfolio wwi-ssis' own DailyETLMain, unblocked by Phase 5's cross-database
            // source fix -- this component-test path had simply never been reached with a byte[]
            // column before, since every earlier flow reaching it either had no such column or was
            // itself blocked by an unrelated gap first). Any literal 3-byte array is representative;
            // this test only ever proves the sink writes it through, not any specific content.
            "byte[]" => "new byte[] { 1, 2, 3 }",
            // The remaining CLR types SsisPipelineTypeMap can produce (DT_I1/DT_UI1/DT_GUID/
            // DT_DBTIME/DT_DBTIME2/DT_DBTIMESTAMPOFFSET) -- added 2026-10-16 after a real client
            // portfolio hit the NotSupportedException fallback below via a Flat File Destination
            // sink column of one of these types. Any literal of the right shape is representative.
            "sbyte" => "(sbyte)7",
            "byte" => "(byte)7",
            "Guid" => "new Guid(\"11111111-1111-1111-1111-111111111111\")",
            "TimeSpan" => "new TimeSpan(12, 0, 0)",
            "TimeOnly" => "new TimeOnly(12, 0, 0)",
            "DateTimeOffset" => "new DateTimeOffset(2020, 6, 15, 12, 0, 0, TimeSpan.Zero)",
            _ => throw new NotSupportedException($"TransformTestEmitter has no representative literal for CLR type '{clrTypeName}' -- add one before relying on it for a starter test."),
        };
    }

    /// <summary>A small, deterministic, positive integer derived from a column's own name --
    /// stable across repeated generation runs (never <c>Random</c>/a GUID), so two columns with
    /// different names get different numeric seeds and two runs of the SAME column get the SAME
    /// seed. Deliberately a plain rolling sum, not a cryptographic hash -- this only needs to be
    /// distinct enough to catch a swap between two named columns, not collision-proof.</summary>
    private static int StableSeed(string columnName)
    {
        unchecked
        {
            var hash = 17;
            foreach (var c in columnName) hash = hash * 31 + c;
            // 1..97, never 0 (so every numeric literal stays non-zero and every DateOnly/DateTime
            // day-of-month stays in 1..28, valid for every month).
            return 1 + (Math.Abs(hash) % 97);
        }
    }

    /// <summary>The SsisValue-typed counterpart of <see cref="RepresentativeLiteral"/>, for
    /// feeding <see cref="Ssis.Runtime.Expressions.SsisExpression.Evaluate"/> the same
    /// representative input a referenced row property was assigned. <c>internal</c> (not
    /// <c>private</c>) so <see cref="RouterTestEmitter"/> can independently evaluate a Conditional
    /// Split case's own FriendlyExpression against the identical representative values, rather
    /// than a second, independently-drifting set.
    ///
    /// <para>Phase 6.1: when <paramref name="columnName"/> is supplied, this uses the EXACT SAME
    /// <see cref="StableSeed"/>-derived value <see cref="RepresentativeLiteral"/> emits as the row's
    /// own C# literal for that column -- necessary, not cosmetic: this value feeds the oracle
    /// evaluator to compute an EXPECTED result, and that expectation must describe the SAME input
    /// the generated row literal actually holds, or a distinct-per-column literal would make every
    /// existing oracle-checked assertion wrong instead of stronger.</para></summary>
    internal static SsisValue RepresentativeOracleValue(SsisType type, string? columnName = null)
    {
        var seed = columnName is null ? 7 : StableSeed(columnName);
        return type switch
        {
            SsisType.WStr or SsisType.Str => SsisValue.OfString(columnName is null ? "Sample" : $"{columnName}_1", type),
            SsisType.I2 or SsisType.I4 or SsisType.I8 => SsisValue.OfInt(seed, type),
            SsisType.R4 => SsisValue.OfFloat(seed + 0.5f),
            SsisType.R8 => SsisValue.OfDouble(seed + 0.5),
            SsisType.Numeric => SsisValue.OfDecimal(seed + 0.5m),
            SsisType.Bool => SsisValue.OfBool(true),
            SsisType.DbTimeStamp or SsisType.DbDate => SsisValue.OfDate(new DateTime(2020, 6, 1 + (seed % 28), 12, 0, 0), type),
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
    }

    /// <summary>A representative raw string value and its C# expected-value literal for one Data
    /// Conversion target type -- one per type <see cref="TransformEmitter.WrapDataConversion"/>
    /// itself translates, mirrored exactly (including <c>null</c> for an unsupported type or a
    /// DT_WSTR with no declared width, matching that method's own <c>NotTranslatable</c> cases).
    /// The expected literal is produced by literally invoking the SAME .NET parse call
    /// <c>SsisFnEmitter</c>'s own emitted <c>SsisFn.ToNullable*</c> body uses (same
    /// <c>NumberStyles</c>/<c>CultureInfo</c> arguments), on the SAME raw string the row's own
    /// property is assigned -- computed, not hand-encoded, so it can never quietly drift from
    /// what the generated code actually does for this input. <c>internal</c> (not <c>private</c>)
    /// so <see cref="ComponentTestEmitter"/> can reuse it for a Merge Join mapper's own
    /// Data-Conversion-derived join key/column starter test, rather than a second,
    /// independently-drifting representative set.</summary>
    internal readonly record struct DataConversionRepresentative(string RawLiteral, string ExpectedLiteral);

    internal static DataConversionRepresentative? RepresentativeDataConversion(string? targetDataType, int? length)
    {
        switch (targetDataType?.ToLowerInvariant())
        {
            case "i4":
            {
                const string raw = "123";
                var value = int.Parse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture);
                return new DataConversionRepresentative(Literal(raw), $"(int?){value.ToString(CultureInfo.InvariantCulture)}");
            }
            case "dbdate":
            {
                const string raw = "2020-06-15";
                var value = DateOnly.Parse(raw, CultureInfo.InvariantCulture);
                return new DataConversionRepresentative(Literal(raw), $"(DateOnly?)new DateOnly({value.Year}, {value.Month}, {value.Day})");
            }
            case "r8":
            {
                const string raw = "7.5";
                var value = double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
                return new DataConversionRepresentative(Literal(raw), $"(double?){value.ToString(CultureInfo.InvariantCulture)}");
            }
            case "bool":
            {
                const string raw = "true";
                var value = bool.Parse(raw);
                return new DataConversionRepresentative(Literal(raw), $"(bool?){(value ? "true" : "false")}");
            }
            case "i2":
            {
                const string raw = "7";
                var value = short.Parse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture);
                return new DataConversionRepresentative(Literal(raw), $"(short?){value.ToString(CultureInfo.InvariantCulture)}");
            }
            case "i8":
            {
                const string raw = "123456789012";
                var value = long.Parse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture);
                return new DataConversionRepresentative(Literal(raw), $"(long?){value.ToString(CultureInfo.InvariantCulture)}L");
            }
            case "dbtimestamp":
            {
                const string raw = "2020-06-15 12:00:00";
                var value = DateTime.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None);
                return new DataConversionRepresentative(Literal(raw), $"(DateTime?)new DateTime({value.Year}, {value.Month}, {value.Day}, {value.Hour}, {value.Minute}, {value.Second})");
            }
            case "wstr":
            {
                // Truncates rather than nulling out -- the one Data Conversion target with a
                // genuinely different failure mode (see WrapDataConversion's own doc comment). No
                // declared width is the same NotTranslatable case that method reports; mirrored
                // here rather than guessed at.
                if (length is not { } maxLength) return null;
                const string candidate = "Sample";
                var expected = candidate.Length <= maxLength ? candidate : candidate[..maxLength];
                return new DataConversionRepresentative(Literal(candidate), Literal(expected));
            }
            default:
                return null;
        }
    }

    private static string Literal(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>Phase 6.2 (independent-review fix plan): mirrors <see cref="TransformEmitter"/>'s
    /// OWN numeric-passthrough-coercion detection exactly (same source/destination CLR type
    /// pairing, resolved from the SAME <see cref="TransformTestRequest.DestinationComponent"/>) so
    /// the two can never disagree about which columns are coercions. Keyed by RAW pipeline column
    /// name; each value is a measured midpoint raw/expected pairing for the ONE <c>SsisFn.*</c>
    /// helper that pairing routes to -- a midpoint (2.5, not e.g. 3.2) deliberately, so the
    /// generated assertion genuinely exercises the round-to-nearest-TIES-TO-EVEN rule
    /// <c>SsisFnEmitter</c>'s own doc comments measured against real dtexec runs, not merely a
    /// value any naive rounding would also get right.</summary>
    private static Dictionary<string, CoercionRepresentative> DetectCoercionColumns(TransformTestRequest request)
    {
        var result = new Dictionary<string, CoercionRepresentative>(StringComparer.Ordinal);
        if (request.DestinationComponent.ComponentClassId == "Microsoft.FlatFileDestination") return result;

        var resolved = PipelineResolver.ResolveDestinationInput(request.DestinationComponent);
        var inputColumnsByRefId = request.DestinationComponent.Inputs.FirstOrDefault()?.Columns
            .ToDictionary(c => c.RefId) ?? [];
        var parsedWstrToI4Columns = TransformEmitter.DetectParsedWstrToI4Columns(request.DestinationComponent);

        foreach (var column in resolved.Columns)
        {
            if (column.Type is null) continue;
            if (!inputColumnsByRefId.TryGetValue(column.PipelineColumnRefId, out var inputColumn)) continue;
            var sourceType = SsisPipelineTypeMap.Resolve(inputColumn.CachedDataType);
            if (sourceType is null || sourceType.ClrTypeName == column.Type.ClrTypeName) continue;

            if (sourceType.ClrTypeName == "double" && column.Type.ClrTypeName == "int")
                result[column.PipelineColumnName] = new CoercionRepresentative("2.5", "2",
                    $"SsisFn.NarrowR8ToI4({column.PipelineColumnName}) (round-to-nearest-ties-to-even)", "3.5", "4");
            else if (sourceType.ClrTypeName == "long" && column.Type.ClrTypeName == "int")
                result[column.PipelineColumnName] = new CoercionRepresentative("42L", "42",
                    $"SsisFn.NarrowI8ToI4({column.PipelineColumnName}) (checked narrowing cast)");
            else if (sourceType.ClrTypeName == "decimal" && column.Type.ClrTypeName == "int")
                result[column.PipelineColumnName] = new CoercionRepresentative("2.5m", "2",
                    $"SsisFn.NarrowNumericToI4({column.PipelineColumnName}) (round-to-nearest-ties-to-even)", "3.5m", "4");
            else if (sourceType.ClrTypeName == "float" && column.Type.ClrTypeName == "int")
                result[column.PipelineColumnName] = new CoercionRepresentative("2.5f", "2",
                    $"SsisFn.NarrowR4ToI4({column.PipelineColumnName}) (round-to-nearest-ties-to-even)", "3.5f", "4");
            else if (sourceType.ClrTypeName == "int" && column.Type.ClrTypeName == "decimal")
                result[column.PipelineColumnName] = new CoercionRepresentative("42", "42m",
                    $"SsisFn.WidenI4ToNumeric({column.PipelineColumnName}) (lossless widening)");
            else if (sourceType.ClrTypeName == "string" && column.Type.ClrTypeName == "int"
                     && parsedWstrToI4Columns.Contains(column.PipelineColumnName))
                result[column.PipelineColumnName] = new CoercionRepresentative("\" 12.5 \"", "12",
                    $"SsisFn.ParseWstrToI4({column.PipelineColumnName}) (round-to-nearest-ties-to-even, whitespace-tolerant)", "\" 13.5 \"", "14");
        }

        return result;
    }

    private readonly record struct CoercionRepresentative(string RawLiteral, string ExpectedLiteral, string Description,
        string? AltRawLiteral = null, string? AltExpectedLiteral = null);

    // --- Phase 6.7 (independent-review fix plan) -----------------------------------------------

    /// <summary>Everything needed to re-evaluate ONE computed-by-name Derived Column's own
    /// expression with a NULL override on one of its referenced columns, after the main
    /// per-column loop has finished (building a NULL row needs to know, per-FLOW, which names are
    /// genuinely nullable -- see <see cref="TransformTestRequest.NullableColumnNames"/>'s own doc
    /// comment -- so this can't be decided column-by-column during the loop itself).</summary>
    private readonly record struct DerivedColumnNullCase(string DestId, string ColumnName, string Friendly, List<LineageEdgeSpec> ReferencedEdges, string DestClrTypeName);

    /// <summary>Everything needed to build an exact-width / one-character-over row for ONE
    /// Derived Column whose expression is a plain linear concatenation of string references/
    /// literals under an outer <c>(DT_WSTR/DT_STR,n)</c> cast.</summary>
    private readonly record struct DerivedColumnWidthCase(string ColumnName, string DestId, string Friendly, int Width,
        LinearConcatPlan Plan, IReadOnlyDictionary<string, SsisType> ReferencedTypes);

    /// <summary>One distinguished "flex" reference name (the first one encountered, by occurrence
    /// order) whose OWN representative string length is solved for to hit an exact total output
    /// length -- every OTHER distinct referenced name is pinned to a fixed 1-character value, so
    /// the whole total becomes a simple linear equation in one unknown. <see cref="FixedContribution"/>
    /// already folds in both the literal text's own fixed length AND one character per occurrence
    /// of every non-flex name, so solving for the flex length is just
    /// <c>(target - FixedContribution) / FlexOccurrences</c> (see <see cref="TryComputeFlexLength"/>).</summary>
    private readonly record struct LinearConcatPlan(string FlexName, int FlexOccurrences, int FixedContribution, IReadOnlyList<string> OtherNames);

    /// <summary>Recognizes the one expression shape this pilot can predict an EXACT output
    /// LENGTH for -- a chain of string <see cref="Reference"/>/<see cref="StringLiteral"/> nodes
    /// joined by <see cref="BinaryOp.Add"/> (plain concatenation), e.g. the inner operand of
    /// <c>(DT_WSTR,101)(FirstName + " " + LastName)</c>. Anything else (a function call, a nested
    /// cast, a numeric operand) returns <see langword="false"/> rather than guessing a length that
    /// might not match what the expression actually produces.</summary>
    private static bool TryDecomposeLinearConcat(ExprNode node, List<ExprNode> leaves)
    {
        switch (node)
        {
            case BinaryExpr { Op: BinaryOp.Add } b:
                return TryDecomposeLinearConcat(b.Left, leaves) && TryDecomposeLinearConcat(b.Right, leaves);
            case StringLiteral or Reference:
                leaves.Add(node);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Turns a decomposed linear-concat leaf list into a <see cref="LinearConcatPlan"/> --
    /// returns <see langword="null"/> only when there is no referenced column at all (the whole
    /// expression is literal text, so there is nothing to vary and no boundary row to build).</summary>
    private static LinearConcatPlan? AnalyzeLinearConcat(List<ExprNode> leaves)
    {
        var fixedLiteralLength = 0;
        var occurrences = new List<string>();
        foreach (var leaf in leaves)
        {
            if (leaf is StringLiteral sl) fixedLiteralLength += sl.Value.Length;
            else if (leaf is Reference r) occurrences.Add(r.Name);
        }
        if (occurrences.Count == 0) return null;

        var distinctNames = occurrences.Distinct().ToList();
        var flexName = distinctNames[0];
        var flexOccurrences = occurrences.Count(n => n == flexName);
        var otherNames = distinctNames.Skip(1).ToList();
        // Every OTHER distinct name is pinned to a fixed 1-character value (see
        // BuildLinearConcatEnv/BuildLinearConcatOverrides) -- one char per OCCURRENCE, not per
        // distinct name, since the same name can appear more than once.
        var otherOccurrences = occurrences.Count(n => n != flexName);

        return new LinearConcatPlan(flexName, flexOccurrences, fixedLiteralLength + otherOccurrences, otherNames);
    }

    /// <summary>Solves <see cref="LinearConcatPlan"/>'s one-unknown equation for the flex
    /// column's own representative string length that makes the WHOLE expression evaluate to
    /// exactly <paramref name="targetTotalLength"/> characters. Returns <see langword="false"/>
    /// (rather than a guessed/negative length) when the target isn't reachable with every other
    /// referenced name pinned at 1 character -- e.g. a declared width smaller than the number of
    /// other referenced columns plus the literal text.</summary>
    private static bool TryComputeFlexLength(LinearConcatPlan plan, int targetTotalLength, out int flexLength)
    {
        var remainder = targetTotalLength - plan.FixedContribution;
        if (plan.FlexOccurrences <= 0 || remainder < 0 || remainder % plan.FlexOccurrences != 0)
        {
            flexLength = 0;
            return false;
        }
        flexLength = remainder / plan.FlexOccurrences;
        return true;
    }

    /// <summary>The <c>var ctx = ...</c> statement(s) every generated transform test starts with. When
    /// the package declares <c>User::</c> variables a Derived Column may read, the context also carries
    /// a <c>PackageVariables</c> seeded with their design-time defaults, as the real package seeds them.</summary>
    private static string CtxDecl(TransformTestRequest request, string fixedLoadedAtUtc, string sourceNameLiteral)
    {
        var declared = request.Holders?.PackageVariables;
        var expressionText = string.Concat((request.DerivedColumns ?? [])
            .SelectMany(d => d.Outputs).SelectMany(o => o.Columns)
            .Select(c => c.FriendlyExpression ?? c.Expression ?? ""));
        var vars = declared?.Where(kv => expressionText.Contains($"@[{kv.Key}]", StringComparison.Ordinal))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        var ctx = $"var ctx = new RowContext(RowNumber: 1, LoadedAtUtc: {fixedLoadedAtUtc}, SourceName: {sourceNameLiteral})";
        if (vars is not { Count: > 0 }) return $"        {ctx};";
        var sets = string.Concat(vars.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"\n        variables.Set(\"{kv.Key}\", {kv.Value.CSharpLiteral});"));
        return $"        var variables = new PackageVariables();{sets}\n        {ctx} {{ Variables = variables }};";
    }

    private static Dictionary<string, SsisValue> BuildLinearConcatEnv(DerivedColumnWidthCase candidate, int flexLength)
    {
        var env = new Dictionary<string, SsisValue>(StringComparer.Ordinal)
        {
            [candidate.Plan.FlexName] = SsisValue.OfString(new string('X', flexLength), candidate.ReferencedTypes[candidate.Plan.FlexName]),
        };
        foreach (var other in candidate.Plan.OtherNames)
            env[other] = SsisValue.OfString("A", candidate.ReferencedTypes[other]);
        return env;
    }

    private static Dictionary<string, string> BuildLinearConcatOverrides(DerivedColumnWidthCase candidate, int flexLength)
    {
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PackageGenerator.SanitizeIdentifier(candidate.Plan.FlexName)] = $"new string('X', {flexLength})",
        };
        foreach (var other in candidate.Plan.OtherNames)
            overrides[PackageGenerator.SanitizeIdentifier(other)] = "\"A\"";
        return overrides;
    }

    /// <summary>Renders an oracle-evaluated <see cref="SsisValue"/> into a C# literal matching
    /// <paramref name="clrTypeName"/> -- the destination property's OWN declared CLR type, not a
    /// type inferred from the SSIS expression itself, since that is what <c>result.{destId}</c>
    /// is actually typed as. Returns <see langword="null"/> (never throws) for a CLR type/value
    /// combination this pilot doesn't know how to render yet, or when the evaluated value's own
    /// underlying type doesn't actually match what was expected -- the caller reports that as a
    /// gap rather than emitting a literal that might not even compile.</summary>
    private static string? TryRenderOracleLiteral(SsisValue evaluated, string clrTypeName)
    {
        try
        {
            return clrTypeName switch
            {
                "string" => Literal(evaluated.ToDisplayString()),
                "short" => $"(short){evaluated.AsInt64.ToString(CultureInfo.InvariantCulture)}",
                "int" => evaluated.AsInt64.ToString(CultureInfo.InvariantCulture),
                "long" => $"{evaluated.AsInt64.ToString(CultureInfo.InvariantCulture)}L",
                "float" => $"{evaluated.AsDouble.ToString(CultureInfo.InvariantCulture)}f",
                "double" => evaluated.AsDouble.ToString(CultureInfo.InvariantCulture),
                "decimal" => $"{evaluated.AsDecimal.ToString(CultureInfo.InvariantCulture)}m",
                "bool" => evaluated.AsBool ? "true" : "false",
                "DateOnly" => $"new DateOnly({evaluated.AsDate.Year}, {evaluated.AsDate.Month}, {evaluated.AsDate.Day})",
                "DateTime" => $"new DateTime({evaluated.AsDate.Year}, {evaluated.AsDate.Month}, {evaluated.AsDate.Day}, {evaluated.AsDate.Hour}, {evaluated.AsDate.Minute}, {evaluated.AsDate.Second})",
                _ => null,
            };
        }
        catch (SsisExpressionError)
        {
            return null;
        }
    }
}
