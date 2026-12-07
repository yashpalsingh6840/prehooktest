using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Pipeline;
using Ssis.Runtime.Expressions;

namespace Ssis.Extract.Codegen;

/// <summary>
/// Emits one Conditional Split's routing decision, e.g. LoadX.Mapping.CustomerSplitRouter --
/// an IRowRouter&lt;TRow&gt; implementation, an if/else-if chain in EvaluationOrder ending in the
/// default branch's index.
///
/// References are resolved directly from the Conditional Split component's OWN single input
/// column list (<c>CachedName</c>/<c>CachedDataType</c>) rather than via LineageBuilder --
/// unlike TransformEmitter's Derived Column translation (which resolves a computed VALUE from
/// upstream columns feeding it), a routing condition runs on the flow's own source row exactly
/// as the Conditional Split sees it, and CachedName/CachedDataType are that buffer's own
/// column identity at this point, already resolved by the reader with no join needed. This is
/// also the source of scope decision 1 (CLAUDE.md, "Three new component types"): a case whose
/// FriendlyExpression references a value only a Derived Column computes (never a real, named
/// buffer column at the Conditional Split's own input) has no entry in this dictionary and
/// degrades to a translation gap rather than being guessed.
/// </summary>
public static class RouterEmitter
{
    /// <summary>Mirrors TransformEmitter.TransformEmitResult -- a condition can reference an
    /// SsisFn.* helper (e.g. FINDSTRING/TRIM) exactly like a Derived Column expression can, so
    /// the caller needs the same "which functions did this emit actually use" signal to pass
    /// through to SsisFnEmitter.</summary>
    public sealed record RouterEmitResult(EmitResult Result, IReadOnlySet<string> SsisFunctionsUsed);

    public static RouterEmitResult Emit(
        string ns, string routerClassName, string rowTypeNamespace, string rowTypeName, string ssisFnNamespace,
        ConditionalSplitPlan split, PipelineSpec? pipeline = null, PipelineComponentSpec? dataConversion = null,
        PipelineComponentSpec? copyMap = null,
        ComponentHolderRegistry? holders = null)
    {
        var splitComponent = split.Component;
        if (splitComponent.Inputs.Count != 1)
        {
            return new RouterEmitResult(new EmitResult([], [new GenerationGap(routerClassName,
                $"Conditional Split '{splitComponent.Name}' has {splitComponent.Inputs.Count} input(s), expected exactly 1")]), new HashSet<string>());
        }

        var references = ResolveReferences(splitComponent, pipeline, dataConversion, copyMap);

        // U3 (Wave U): a Data Conversion column a condition references calls its component's own static
        // holder method instead of inlining the SsisFn wrapper (see TransformEmitter.PlanDataConvertHolder).
        var holderFiles = new List<GeneratedFile>();
        var holderFunctions = new HashSet<string>();
        if (holders is not null && dataConversion is not null && pipeline is not null)
        {
            var routerLineage = LineageBuilder.Build(pipeline);
            if (TransformEmitter.PlanDataConvertHolder(holders, pipeline, dataConversion, routerLineage, ns,
                    rowTypeNamespace, rowTypeName, ssisFnNamespace) is { } plan)
            {
                if (plan.NewFile is { } planFile) holderFiles.Add(planFile);
                foreach (var inputColumn in splitComponent.Inputs[0].Columns)
                {
                    var method = plan.Methods.FirstOrDefault(m => m.OutputColumnName == inputColumn.CachedName);
                    if (method is null || !references.TryGetValue(inputColumn.CachedName, out var inline)) continue;
                    references[inputColumn.CachedName] = new ColumnReference($"{plan.ClassName}.{method.MethodName}(row)", inline.Type, IsNullable: true);
                    TransformEmitter.CollectSsisFunctions(method.Expression, holderFunctions);
                }
            }
        }

        // split.Branches[^1] is always the default (no condition of its own, see
        // PackagePlanner.PlanConditionalSplit); every earlier entry is a case, already in
        // EvaluationOrder.
        var conditions = new List<string>();
        var functionsUsed = new HashSet<string>();
        for (var i = 0; i < split.Branches.Count - 1; i++)
        {
            var branch = split.Branches[i];
            if (branch.FriendlyExpression is null)
            {
                return new RouterEmitResult(new EmitResult([], [new GenerationGap(routerClassName,
                    $"case '{branch.OutputName}' has no FriendlyExpression to translate")]), new HashSet<string>());
            }

            ExprNode ast;
            try
            {
                ast = SsisExpression.Parse(branch.FriendlyExpression);
            }
            catch (SsisExpressionError ex)
            {
                return new RouterEmitResult(new EmitResult([], [new GenerationGap(routerClassName,
                    $"case '{branch.OutputName}': could not parse expression '{branch.FriendlyExpression}': {ex.Message}")]), new HashSet<string>());
            }

            var translated = ExpressionTranslator.TranslateCondition(ast, references);
            if (translated is NotTranslatable notTranslatable)
            {
                return new RouterEmitResult(new EmitResult([], [new GenerationGap(routerClassName,
                    $"case '{branch.OutputName}': {notTranslatable.Reason}")]), new HashSet<string>());
            }

            var conditionExpr = ((TranslatedOk)translated).CSharpExpression;
            TransformEmitter.CollectSsisFunctions(conditionExpr, functionsUsed);
            conditions.Add(conditionExpr);
        }

        var defaultIndex = split.Branches.Count - 1;
        var lines = new List<string>
        {
            $"using {rowTypeNamespace};",
            "using Etl.Core.Abstractions;",
        };
        if (functionsUsed.Count > 0) lines.Add($"using {ssisFnNamespace};");
        lines.Add("");
        lines.Add($"namespace {ns};");
        lines.Add("");
        lines.Add($"public sealed class {routerClassName} : IRowRouter<{rowTypeName}>");
        lines.Add("{");
        lines.Add($"    public int SelectBranch({rowTypeName} row, in RowContext ctx)");
        lines.Add("    {");
        for (var i = 0; i < conditions.Count; i++)
            lines.Add($"        if ({conditions[i]}) return {i};");
        lines.Add($"        return {defaultIndex}; // {split.Branches[defaultIndex].OutputName}");
        lines.Add("    }");
        lines.Add("}");

        functionsUsed.UnionWith(holderFunctions);
        return new RouterEmitResult(
            new EmitResult([.. holderFiles, new GeneratedFile($"Mapping/{routerClassName}.cs", Rendering.JoinLines(lines))], []),
            functionsUsed);
    }

    /// <summary>
    /// Resolves every one of a Conditional Split's own single input column to the C# expression
    /// (and <see cref="SsisType"/>) the GENERATED router actually uses to reference it -- a plain
    /// `row.{Name}` passthrough for an ordinary buffer column, or `SsisFn.ToNullable*(row.{RawName})`
    /// for one produced by an upstream Data Conversion/Copy Map, exactly the resolution
    /// <see cref="Emit"/> itself performs. Extracted (Phase 4.3, G4/d of the independent-review
    /// fix plan) so <c>AiPacketEmitter</c>'s own TEST-ORACLE evidence can list a router's inputs
    /// from what the GENERATED ROW TYPE actually exposes, not from raw pipeline buffer names/types
    /// that may not even resolve to a real row property -- the real, previously-shipped bug this
    /// closes: a Conditional Split condition referencing a Data-Conversion-produced column showed
    /// its BUFFER name/type (e.g. <c>CustomerID_i4 : int</c>) in the packet's own evidence table,
    /// while the actual generated router reads `SsisFn.ToNullableI4(row.CustomerID)` off a
    /// `string`-typed row property named `CustomerID` -- nothing a reader could have guessed from
    /// the table shown.
    /// </summary>
    internal static Dictionary<string, ColumnReference> ResolveReferences(
        PipelineComponentSpec splitComponent, PipelineSpec? pipeline,
        PipelineComponentSpec? dataConversion, PipelineComponentSpec? copyMap)
    {
        // A Conditional Split input column produced by a Data Conversion component (e.g.
        // RBC_Demo_ETL's CSPLIT_Validity referencing CustomerID_i4) has no row-type property of
        // its own -- same "computed inline from its RAW source column" shape TransformEmitter's
        // own TranslateDerivedColumn resolves for a Derived Column referencing the same kind of
        // column, reusing that exact translation rather than duplicating it. Always nullable
        // (IgnoreFailure's own guarantee), independent of any ISNULL(x) usage evidence --
        // unlike NullabilityInference (which stays scoped to Derived Column expressions, see its
        // own doc comment), this recognition is structural, not usage-based, so it needs no
        // separate "Conditional Split condition nullability" inference step at all.
        var convertedByName = new Dictionary<string, DataConversionColumnSpec>();
        foreach (var column in dataConversion?.DataConvert?.Columns ?? [])
            convertedByName.TryAdd(column.OutputColumnName, column);

        // Phase 1 of the unsupported-component-types plan: the same cross-reference recognition
        // as convertedByName above, but for a Conditional Split condition referencing a Copy
        // Column ("Microsoft.CopyMap") output -- resolves to a plain `row.{trueSourceColumn}`
        // passthrough (TranslateCopyMap), never nullable on its own (unlike Data Conversion,
        // Copy Column performs no conversion that could fail).
        var copiedByName = new Dictionary<string, CopyMapColumnSpec>();
        foreach (var column in copyMap?.CopyMap?.Columns ?? [])
            copiedByName.TryAdd(column.OutputColumnName, column);

        var lineage = pipeline is null ? null : LineageBuilder.Build(pipeline);

        var references = new Dictionary<string, ColumnReference>();
        foreach (var inputColumn in splitComponent.Inputs[0].Columns)
        {
            if (lineage is not null && convertedByName.TryGetValue(inputColumn.CachedName, out var conversion))
            {
                var convertedExpr = TransformEmitter.TranslateDataConversion(conversion, inputColumn.CachedName, lineage);
                if (convertedExpr is TranslatedOk ok)
                {
                    var convertedType = TransformEmitter.MapPipelineTypeToSsisType(conversion.TargetDataType);
                    if (convertedType is not null)
                    {
                        references[inputColumn.CachedName] = new ColumnReference(ok.CSharpExpression, convertedType.Value, IsNullable: true);
                        continue;
                    }
                }
                // Unresolvable Data Conversion column -- fall through to the plain mapping below
                // rather than failing the whole router; if a condition actually references it,
                // TranslateCondition's own "no resolvable producing column" gap fires naturally.
            }

            if (lineage is not null && copiedByName.TryGetValue(inputColumn.CachedName, out var copyMapColumn))
            {
                var copiedExpr = TransformEmitter.TranslateCopyMap(copyMapColumn, inputColumn.CachedName, lineage);
                if (copiedExpr is TranslatedOk copiedOk)
                {
                    var copiedType = TransformEmitter.MapPipelineTypeToSsisType(copyMapColumn.TargetDataType);
                    if (copiedType is not null)
                    {
                        references[inputColumn.CachedName] = new ColumnReference(copiedOk.CSharpExpression, copiedType.Value);
                        continue;
                    }
                }
                // Unresolvable Copy Column column -- same fall-through reasoning as Data
                // Conversion above.
            }

            var mapped = TransformEmitter.MapPipelineTypeToSsisType(inputColumn.CachedDataType);
            if (mapped is null) continue; // unmapped buffer type -- simply unavailable as a reference, not a gap on its own
            // Dictionary KEY stays the raw name (matches the AST's own Reference node exactly, as
            // written in the FriendlyExpression); the C# expression VALUE routes through the
            // sanitized identifier -- see PackageGenerator.SanitizeIdentifier's own doc comment.
            references[inputColumn.CachedName] = new ColumnReference($"row.{PackageGenerator.SanitizeIdentifier(inputColumn.CachedName)}", mapped.Value);
        }

        return references;
    }
}
