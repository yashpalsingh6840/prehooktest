using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;
using Ssis.Extract.Model.Pipeline;

namespace Ssis.Extract.Codegen;

/// <summary>
/// The trace tag and XML summary for one task method in the generated package class (P3.6). Built
/// once, from the extracted SSIS model, by <see cref="StepTraceBuilder"/> and carried on the step, so
/// the emitter never re-reads the .dtsx. <see cref="SsisName"/> is the exact SSIS object name;
/// <see cref="ComponentKind"/> is the executable type with its "Microsoft." prefix removed (for example
/// "Pipeline" or "ExecuteSQLTask"); <see cref="Summary"/> is the one-line description placed in the
/// method's doc comment.
/// </summary>
public sealed record StepTrace(string SsisName, string ComponentKind, string Summary);

/// <summary>Builds <see cref="StepTrace"/> values. Pure: the same executable always yields the same text.</summary>
internal static class StepTraceBuilder
{
    public static StepTrace Build(ExecutableSpec executable, PackageStep step)
    {
        var name = executable.ObjectName ?? executable.RefId;
        var kind = ShortKind(executable.ExecutableType);

        // A Data Flow Task gets one sentence per component that has one, from the same
        // ComponentInsight text the README's data-flow table already shows. Any other task has no
        // ComponentInsight sentence (ComponentInsight describes pipeline components only), so it
        // gets a minimal sentence naming the task -- the pre-approved fallback for the P3.6 chunk.
        var flowSentence = step is FlowStep && executable.DataFlowTask?.Pipeline is { } pipeline
            ? DescribeFlow(pipeline)
            : "";
        var sentence = flowSentence.Length > 0 ? flowSentence : $"SSIS {kind} `{name}`.";

        var description = Collapse(executable.Description);
        var summary = description.Length == 0 ? sentence : $"{sentence} {description}";
        return new StepTrace(name, kind, summary);
    }

    /// <summary>The short component kind: the executable type with a leading "Microsoft." removed.</summary>
    internal static string ShortKind(string executableType) =>
        executableType.StartsWith("Microsoft.", StringComparison.Ordinal)
            ? executableType["Microsoft.".Length..]
            : executableType;

    private static string DescribeFlow(PipelineSpec pipeline)
    {
        var parts = new List<string>();
        foreach (var component in pipeline.Components)
        {
            var sentence = ComponentInsight.Describe(component);
            if (sentence.Length == 0) continue;
            parts.Add($"{component.Name}: {EnsurePeriod(sentence)}");
        }
        return string.Join(" ", parts);
    }

    private static string EnsurePeriod(string text)
    {
        var trimmed = Collapse(text);
        return trimmed.EndsWith('.') ? trimmed : trimmed + ".";
    }

    /// <summary>Collapses every run of whitespace (including line breaks) to one space and trims. The
    /// ellipsis <see cref="ComponentInsight"/> appends when it truncates is written as ASCII "..."
    /// here, so generated comments stay ASCII; the README keeps ComponentInsight's own text unchanged.</summary>
    private static string Collapse(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? ""
            : string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace("\u2026", "...");
}