using Ssis.Extract.Model.Analysis;
using Ssis.Extract.Model.Pipeline;
using Ssis.Extract.Model.Shared;
using Ssis.Runtime.Expressions;

namespace Ssis.Extract.Codegen;

/// <summary>
/// "Router -- Conditional Split" taxonomy row (Docs/Generated-Tests-Plan.md). <c>SelectBranch</c>
/// is a pure function -- no fake, no PackageHarness needed at all, just a constructed row and a
/// fixed <c>RowContext</c>, mirroring <see cref="TransformTestEmitter"/>'s own "compute the
/// expected value, don't guess it" discipline: the expected branch index is computed by
/// INDEPENDENTLY evaluating each case's own FriendlyExpression via
/// <see cref="Ssis.Runtime.Expressions.SsisExpression"/> (the same oracle library gate 2/
/// <c>ssisx testgen</c> already uses) against the SAME representative values
/// <see cref="TransformTestEmitter.RepresentativeLiteral"/>/<c>RepresentativeOracleValue</c>
/// assign to the row -- never a hand-guessed index. This proves the generated router's own C#
/// translation agrees with the oracle's evaluation of the ORIGINAL SSIS expression, for at least
/// one real input, not merely that <c>SelectBranch</c> can be called.
///
/// <para><b>Pilot scope, stated plainly:</b> a case whose FriendlyExpression cannot be parsed, or
/// evaluates to NULL/a non-boolean against the representative row (three-valued logic genuinely
/// can produce this), or references a Conditional Split input column with no resolvable CLR type,
/// skips the whole test with a non-blocking gap -- the same per-flow "this pilot doesn't cover it,
/// add one by hand" convention <see cref="TransformTestEmitter"/> already uses, never a guess at
/// what SelectBranch "probably" returns. A Data-Conversion-produced input column (nullable,
/// computed inline rather than a real row property -- see <see cref="RouterEmitter"/>'s own doc
/// comment) is likewise out of this pilot's scope, for the identical reason
/// <see cref="TransformTestEmitter"/> already states for its own Derived-Column case.</para>
/// </summary>
public static class RouterTestEmitter
{
    public static EmitResult Emit(
        string testNamespace, string routerNamespace, string routerClassName,
        string rowTypeNamespace, string rowTypeName, ConditionalSplitPlan split,
        PipelineComponentSpec? derivedColumn = null, PipelineComponentSpec? dataConversion = null,
        PipelineComponentSpec? copyMap = null)
    {
        var splitComponent = split.Component;
        // RouterEmitter itself already reports a hard gap for anything other than exactly one
        // input -- nothing new to add here.
        if (splitComponent.Inputs.Count != 1) return new EmitResult([], []);

        // A column produced by the flow's own SHARED, upstream Derived Column/Data Conversion is
        // a real buffer column RouterEmitter itself is happy to reference as `row.{name}` (it
        // makes no distinction -- a condition simply never happens to reference one in any
        // fixture built so far), but it is NOT a real property on the generated row TYPE at all:
        // a Derived Column's own output exists only via `ctx.LoadedAtUtc`/an inline expression at
        // Map() time, never as a raw source column. Caught for real, not guessed: constructing a
        // representative row with every split input column unconditionally (the first version of
        // this emitter) failed CS0117 the moment a shared "LoadedAtUtc <- GETUTCDATE()" Derived
        // Column fed a Conditional Split whose OWN condition never even referenced it --
        // SyntheticConditionalSplit.dtsx's real shape. Excluded here rather than specially routed
        // through ctx (unlike TransformTestEmitter, which DOES special-case GETUTCDATE()) --
        // simpler, and correct: if a case's condition genuinely referenced an excluded column,
        // SsisExpression.Evaluate throws "unresolved reference", caught below as the same
        // graceful "this pilot doesn't cover it" gap every other unresolvable shape already uses.
        var excludedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var output in derivedColumn?.Outputs.Where(o => o.IsErrorOut != true) ?? [])
            foreach (var col in output.Columns.Where(c => c.Expression is not null))
                excludedNames.Add(col.Name);
        foreach (var col in dataConversion?.DataConvert?.Columns ?? [])
            excludedNames.Add(col.OutputColumnName);
        // Phase 1 of the unsupported-component-types plan: same reasoning as Data Conversion
        // above -- a Copy Column output is a real buffer column RouterEmitter is happy to
        // reference, but not a raw property on the generated row type (it resolves via
        // `row.{trueSourceColumn}` instead), so it must be excluded from the representative row
        // built here the same way.
        foreach (var col in copyMap?.CopyMap?.Columns ?? [])
            excludedNames.Add(col.OutputColumnName);

        var rowLiterals = new Dictionary<string, string>(StringComparer.Ordinal);
        var rowLiteralOrder = new List<string>();
        var columnInfo = new Dictionary<string, (SsisType Type, string Clr)>(StringComparer.Ordinal);
        var env = new Dictionary<string, SsisValue>();
        foreach (var inputColumn in splitComponent.Inputs[0].Columns)
        {
            if (excludedNames.Contains(inputColumn.CachedName)) continue;
            var mapped = TransformEmitter.MapPipelineTypeToSsisType(inputColumn.CachedDataType);
            if (mapped is null) continue; // unmapped buffer type -- simply unavailable, same as RouterEmitter's own resolution
            if (SsisPipelineTypeMap.Resolve(inputColumn.CachedDataType) is not { } clrType) continue;

            env[inputColumn.CachedName] = TransformTestEmitter.RepresentativeOracleValue(mapped.Value, inputColumn.CachedName);
            rowLiterals[inputColumn.CachedName] = TransformTestEmitter.RepresentativeLiteral(clrType.ClrTypeName, inputColumn.CachedName);
            rowLiteralOrder.Add(inputColumn.CachedName);
            columnInfo[inputColumn.CachedName] = (mapped.Value, clrType.ClrTypeName);
        }

        if (rowLiteralOrder.Count == 0) return new EmitResult([], []); // nothing resolvable to build a row from

        // split.Branches[^1] is always the default (see PackagePlanner.PlanConditionalSplit);
        // every earlier entry is a case, already in EvaluationOrder -- the identical walk
        // RouterEmitter's own SelectBranch if/else-if chain performs, just evaluated through the
        // oracle instead of translated to C#.
        EmitResult? gapResult = null;
        int? ExpectedBranch(Dictionary<string, SsisValue> environment, bool reportGap)
        {
            for (var i = 0; i < split.Branches.Count - 1; i++)
            {
                var branch = split.Branches[i];
                if (branch.FriendlyExpression is null)
                {
                    if (reportGap) gapResult = new EmitResult([], []); // RouterEmitter already reports this
                    return null;
                }

                SsisValue evaluated;
                try
                {
                    evaluated = SsisExpression.Evaluate(branch.FriendlyExpression, environment);
                }
                catch (SsisExpressionError ex)
                {
                    if (reportGap)
                        gapResult = new EmitResult([], [new GenerationGap(routerClassName,
                            $"starter test not generated -- case '{branch.OutputName}' could not be evaluated against a representative row: {ex.Message}. " +
                            $"Add one by hand: construct a `{rowTypeName}` and assert `new {routerClassName}().SelectBranch(row, ctx)` lands in the branch you expect.",
                            IsBlocking: false, Kind: GapKind.TestOracle, EvidenceRefId: splitComponent.RefId)]);
                    return null;
                }

                if (evaluated.IsNull || evaluated.Type != SsisType.Bool)
                {
                    if (reportGap)
                        gapResult = new EmitResult([], [new GenerationGap(routerClassName,
                            $"starter test not generated -- case '{branch.OutputName}' evaluated to {(evaluated.IsNull ? "NULL" : "a non-boolean value")} against a representative row, which this pilot does not assert. " +
                            $"Add one by hand: construct a `{rowTypeName}` and assert `new {routerClassName}().SelectBranch(row, ctx)` lands in the branch you expect.",
                            IsBlocking: false, Kind: GapKind.TestOracle, EvidenceRefId: splitComponent.RefId)]);
                    return null;
                }

                if (evaluated.AsBool) return i;
            }

            return split.Branches.Count - 1;
        }

        var baseExpected = ExpectedBranch(env, reportGap: true);
        if (baseExpected is null) return gapResult ?? new EmitResult([], []);

        // Phase 6.6: more than one row. Candidate values for each column a case references are
        // harvested from the case expressions' own literals (an equality literal, and either side
        // of a numeric comparison boundary), so every case gets a row that should hit it and a
        // row that should just miss it. The expected branch of every candidate row is computed by
        // the oracle, never guessed.
        var referenced = new List<string>();
        var stringLiterals = new List<string>();
        var numberLiterals = new List<double>();
        void Harvest(ExprNode node)
        {
            switch (node)
            {
                case StringLiteral sl: if (!stringLiterals.Contains(sl.Value)) stringLiterals.Add(sl.Value); break;
                case IntLiteral il: if (!numberLiterals.Contains(il.Value)) numberLiterals.Add(il.Value); break;
                case FloatLiteral fl: if (!numberLiterals.Contains(fl.Value)) numberLiterals.Add(fl.Value); break;
                case Reference r: if (columnInfo.ContainsKey(r.Name) && !referenced.Contains(r.Name)) referenced.Add(r.Name); break;
                case FunctionCall fc: foreach (var a in fc.Args) Harvest(a); break;
                case Cast c: Harvest(c.Operand); break;
                case UnaryExpr u: Harvest(u.Operand); break;
                case BinaryExpr bx: Harvest(bx.Left); Harvest(bx.Right); break;
                case Conditional cn: Harvest(cn.Condition); Harvest(cn.WhenTrue); Harvest(cn.WhenFalse); break;
            }
        }

        for (var i = 0; i < split.Branches.Count - 1; i++)
        {
            try { Harvest(SsisExpression.Parse(split.Branches[i].FriendlyExpression!)); }
            catch (SsisExpressionError) { /* base evaluation already succeeded, so this cannot happen */ }
        }

        static string NumberLiteral(string clr, double n) => clr switch
        {
            "short" => $"(short){(long)n}",
            "int" => $"{(long)n}",
            "long" => $"{(long)n}L",
            "float" => $"{n.ToString("0.0###", System.Globalization.CultureInfo.InvariantCulture)}f",
            "double" => n.ToString("0.0###", System.Globalization.CultureInfo.InvariantCulture),
            "decimal" => $"{n.ToString("0.0###", System.Globalization.CultureInfo.InvariantCulture)}m",
            _ => throw new NotSupportedException(clr),
        };

        var candidates = new Dictionary<string, List<(SsisValue Value, string Literal)>>(StringComparer.Ordinal);
        foreach (var name in referenced)
        {
            var (type, clr) = columnInfo[name];
            var list = new List<(SsisValue, string)> { (env[name], rowLiterals[name]) };
            switch (type)
            {
                case SsisType.WStr or SsisType.Str:
                    foreach (var lit in stringLiterals.Take(3))
                    {
                        list.Add((SsisValue.OfString(lit, type), ProgramEmitter.CSharpStringLiteral(lit)));
                        list.Add((SsisValue.OfString("a" + lit + "b", type), ProgramEmitter.CSharpStringLiteral("a" + lit + "b")));
                    }
                    list.Add((SsisValue.OfString("", type), "\"\""));
                    break;
                case SsisType.I2 or SsisType.I4 or SsisType.I8 or SsisType.R4 or SsisType.R8 or SsisType.Numeric:
                    foreach (var n in numberLiterals.Take(3))
                        foreach (var v in new[] { n - 1, n, n + 1 })
                        {
                            SsisValue sv = type switch
                            {
                                SsisType.R4 => SsisValue.OfFloat((float)v),
                                SsisType.R8 => SsisValue.OfDouble(v),
                                SsisType.Numeric => SsisValue.OfDecimal((decimal)v),
                                _ => SsisValue.OfInt((long)v, type),
                            };
                            list.Add((sv, NumberLiteral(clr, v)));
                        }
                    break;
                case SsisType.Bool:
                    list.Add((SsisValue.OfBool(false), "false"));
                    break;
            }
            // drop duplicates (same literal text)
            candidates[name] = list.GroupBy(x => x.Item2).Select(g => g.First()).ToList();
        }

        // Enumerate combinations in mixed-radix order (capped), keep those the oracle can evaluate.
        var combos = new List<(int[] Pick, int Expected)>();
        var radix = referenced.Select(n => candidates[n].Count).ToArray();
        long total = 1;
        foreach (var r in radix) total = Math.Min(total * r, 100_000);
        for (long idx = 0; idx < Math.Min(total, 512); idx++)
        {
            var pick = new int[referenced.Count];
            var rem = idx;
            for (var k = referenced.Count - 1; k >= 0; k--) { pick[k] = (int)(rem % radix[k]); rem /= radix[k]; }
            var environment = new Dictionary<string, SsisValue>(env);
            for (var k = 0; k < referenced.Count; k++) environment[referenced[k]] = candidates[referenced[k]][pick[k]].Value;
            if (ExpectedBranch(environment, reportGap: false) is { } expected) combos.Add((pick, expected));
        }

        // Greedy cover: every (column, candidate) pair appears in a chosen row, and every branch
        // reachable by some candidate row appears at least once. Row 0 is always the base row.
        var chosen = new List<(int[] Pick, int Expected)>();
        var covered = new HashSet<(int, int)>();
        var coveredBranches = new HashSet<int>();
        var basePick = new int[referenced.Count];
        chosen.Add((basePick, baseExpected.Value));
        for (var k = 0; k < referenced.Count; k++) covered.Add((k, 0));
        coveredBranches.Add(baseExpected.Value);
        foreach (var combo in combos)
        {
            if (chosen.Count >= 24) break;
            var fresh = false;
            for (var k = 0; k < referenced.Count; k++) fresh |= covered.Add((k, combo.Pick[k]));
            if (fresh) { chosen.Add(combo); coveredBranches.Add(combo.Expected); }
        }
        foreach (var combo in combos)
        {
            if (chosen.Count >= 24) break;
            if (coveredBranches.Add(combo.Expected)) chosen.Add(combo);
        }

        // rowLiterals/rowLiteralOrder/env are all keyed by the RAW buffer column name (matching
        // the AST's own Reference nodes -- see PackageGenerator.SanitizeIdentifier's own doc
        // comment); only this one emission point (the constructed row's own object initializer)
        // needs the sanitized identifier.
        string RowInit(int[] pick)
        {
            var literals = new Dictionary<string, string>(rowLiterals, StringComparer.Ordinal);
            for (var k = 0; k < referenced.Count; k++) literals[referenced[k]] = candidates[referenced[k]][pick[k]].Literal;
            return string.Join(", ", rowLiteralOrder.Select(name => $"{PackageGenerator.SanitizeIdentifier(name)} = {literals[name]}"));
        }

        var lines = new List<string>
        {
            "// <auto-generated>",
            $"// Generated by `ssisx generate` -- a STARTER unit test for {routerClassName}.SelectBranch,",
            "// asserting a representative row lands in the branch the SAME oracle library (gate 2/",
            "// ssisx testgen) independently evaluates its own case expression to. Regenerating this",
            "// file freely discards any hand edits -- move those into a second file instead.",
            "// </auto-generated>",
            "#nullable enable",
            "using Etl.Core.Abstractions;",
            $"using {rowTypeNamespace};",
            $"using {routerNamespace};",
            "using Xunit;",
            "",
            $"namespace {testNamespace};",
            "",
            $"public class {routerClassName}Tests",
            "{",
            "    [Fact]",
            "    public void SelectBranch_RoutesEachRow_ToTheBranchTheOracleExpects()",
            "    {",
            $"        var ctx = new RowContext(RowNumber: 1, LoadedAtUtc: new DateTime(2020, 6, 15, 12, 0, 0, DateTimeKind.Utc), SourceName: {ProgramEmitter.CSharpStringLiteral(routerClassName)});",
            $"        var router = new {routerClassName}();",
            "",
        };
        foreach (var (pick, expected) in chosen)
        {
            lines.Add($"        // Expected via the oracle: branch {expected} (\"{split.Branches[expected].OutputName}\").");
            lines.Add($"        Assert.Equal({expected}, router.SelectBranch(new {rowTypeName} {{ {RowInit(pick)} }}, ctx));");
        }
        lines.Add("    }");
        lines.Add("}");

        return new EmitResult([new GeneratedFile($"{routerClassName}Tests.cs", Rendering.JoinLines(lines))], []);
    }
}
