namespace Etl.Core.Pipeline;

/// <summary>
/// Package-wide pipeline behaviour, bound from the <c>Pipeline</c> configuration section.
/// <see cref="FailOnEmptySource"/> decides whether a step whose source produced zero rows throws
/// (the pre-P1.10 behaviour, now opt-in) or logs a warning and completes normally, matching SSIS,
/// which reports a zero-row Data Flow as success.
/// </summary>
public sealed class PipelineOptions
{
    public bool FailOnEmptySource { get; init; }

    public int BranchFlushRows { get; init; } = 100_000;
}