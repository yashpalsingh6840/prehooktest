using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Analysis;
using Ssis.Extract.Model.Pipeline;
using Ssis.Extract.Model.Shared;

namespace Ssis.Extract.Codegen;

/// <summary>
/// Emits a Script Component used as a SOURCE (no input -- the "Footer Row" of an export package,
/// say): the row type for its output columns, and the generated half of an
/// <c>IRowSource&lt;TRow&gt;</c> whose rows come from a single hand-written seam,
/// <c>private partial IEnumerable&lt;TRow&gt; {Name}(PackageVariables variables)</c>.
///
/// Same Tier-2 contract as every other Script Component port: the script's logic is never
/// translated (it is written against the SSIS object model -- <c>Output0Buffer.AddRow()</c>,
/// <c>Variables.X</c>), the project does not compile (CS8795) until a fill supplies the seam, and
/// the work packet carries the verbatim source. The seam takes the shared
/// <c>PackageVariables</c> because a source script commonly reads a variable another task set
/// (a footer reading the row count a Row Count component stored).
/// </summary>
public static class ScriptSourceEmitter
{
    public static string ClassName(string componentName) =>
        PackageGenerator.SanitizeIdentifier(componentName) + "ScriptSource";

    public static string SeamName(string componentName) => PackageGenerator.SanitizeIdentifier(componentName);

    public static EmitResult Emit(string ns, string rowClassName, PipelineComponentSpec source)
    {
        var output = source.Outputs.FirstOrDefault(o => o.IsErrorOut != true);
        if (output is null)
            return new EmitResult([], [new GenerationGap(rowClassName, $"Script Component source '{source.Name}' has no main (non-error) output")]);

        // A script source's output has no external metadata columns (nothing outside the pipeline
        // to join against), so types come straight from each output column's own dataType --
        // the same reason AggregateRowEmitter and MergeJoinEmitter do not use PipelineResolver.
        var gaps = new List<GenerationGap>();
        var identifierOf = PackageGenerator.MakeColumnIdentifierResolver();

        var props = new List<string>();
        foreach (var column in output.Columns)
        {
            var type = column.DataType is null ? null : SsisPipelineTypeMap.Resolve(column.DataType);
            if (type is null)
            {
                gaps.Add(new GenerationGap($"{rowClassName}.{column.Name}",
                    $"unmapped pipeline data type '{column.DataType}' -- add it to SsisPipelineTypeMap before this column can be generated"));
                continue;
            }
            var init = type.ClrTypeName == "string" ? " = \"\";" : "";
            props.Add($"    public {type.ClrTypeName} {identifierOf(column.Name)} {{ get; set; }}{init}");
        }        if (props.Count == 0)
        {
            if (gaps.Count == 0) gaps.Add(new GenerationGap(rowClassName, "no columns could be generated"));
            return new EmitResult([], gaps);
        }

        var className = ClassName(source.Name);
        var seam = SeamName(source.Name);
        var entityLocation = rowClassName;

        var rowFile = new List<string> { $"namespace {ns};", "", $"public sealed class {rowClassName}", "{" };
        rowFile.AddRange(props);
        rowFile.Add("}");

        var cls = new List<string>
        {
            "using System.Runtime.CompilerServices;",
            "using Etl.Core.Abstractions;",
            "",
            $"namespace {ns};",
            "",
            "/// <summary>",
            $"/// Ported SSIS Script Component source '{source.Name}'. The logic is NOT generated -- it lives in a",
            $"/// hand-written second part of this class implementing <see cref=\"{seam}\"/>. Until one exists the",
            "/// project does not compile (CS8795), deliberately: a source silently omitted would leave a package",
            "/// that looks complete and writes less than the original.",
            "/// </summary>",
            $"public sealed partial class {className}(PackageVariables variables) : IRowSource<{rowClassName}>",
            "{",
            $"    public string Name => \"{source.Name.Replace("\\", "\\\\").Replace("\"", "\\\"")}\";",
            "",
            $"    public async IAsyncEnumerable<{rowClassName}> ReadAsync([EnumeratorCancellation] CancellationToken ct)",
            "    {",
            "        await Task.CompletedTask;",
            $"        foreach (var row in {seam}(variables))",
            "        {",
            "            ct.ThrowIfCancellationRequested();",
            "            yield return row;",
            "        }",
            "    }",
            "",
            $"    /// <summary>Port of '{source.Name}': yield the rows its script added with Output0Buffer.AddRow().</summary>",
            $"    private partial IEnumerable<{rowClassName}> {seam}(PackageVariables variables);",
            "}",
        };

        // A source with no ScriptComponent payload is an UNRECOGNIZED (typically third-party)
        // component, not a script: there is no source to port, so the gap is a ComponentPort
        // (Tier-2 mechanics, always unverified) and its wording says so rather than claiming a
        // script exists. Everything else about the seam is identical.
        var isPort = source.ScriptComponent is null;
        var what = isPort
            ? $"unrecognized source component '{source.Name}' ({source.ComponentClassId})"
            : $"Script Component source '{source.Name}'";
        var follow = isPort
            ? "implement the documented behaviour of this component only if you actually know it (see this gap's work packet; it is recorded as UNVERIFIED) and apply it with `ssisx apply-fills`."
            : "port the source carried in this gap's work packet and apply it with `ssisx apply-fills`.";
        gaps.Add(new GenerationGap($"{rowClassName}.{seam}",
            $"{what} is emitted as a single `private partial IEnumerable<{rowClassName}> {seam}(PackageVariables variables)` seam on '{ns}.{className}'. " +
            $"The project will not compile (CS8795) until a second part of '{className}' implements it; {follow}",
            Kind: isPort ? GapKind.ComponentPort : GapKind.ScriptComponentColumn,
            EvidenceRefId: source.RefId,
            TransformClassName: className));
        gaps.Add(new GenerationGap($"{rowClassName}.{seam}",
            $"{what} ({seam}) has no generated test at all (a filled seam is human logic -- write one that calls the ported seam through `new {className}(variables)` and checks the rows it yields).",
            IsBlocking: false, Kind: GapKind.TestOracle, EvidenceRefId: source.RefId));

        return new EmitResult(
            [new GeneratedFile($"Script/{rowClassName}.cs", Rendering.JoinLines(rowFile)),
             new GeneratedFile($"Script/{className}.cs", Rendering.JoinLines(cls))],
            gaps);
    }
}
