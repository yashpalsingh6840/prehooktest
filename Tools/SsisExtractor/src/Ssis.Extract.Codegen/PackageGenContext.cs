using Ssis.Extract.Model.Analysis;
using Ssis.Extract.Model.Package;
using Ssis.Extract.Model.Pipeline;
using Ssis.Extract.Model.Shared;

namespace Ssis.Extract.Codegen;

/// <summary>
/// Independent-review fix plan item 8.7: the state <see cref="PackageGenerator.Generate"/> used
/// to thread one parameter at a time to every <c>Generate*Flow</c> helper from its own per-flow
/// dispatch chain (an ordered sequence of <c>if (flow.X is {...})</c> branches, each calling its
/// own helper with up to ~20 positional arguments including four <c>ref string?</c> ones).
///
/// <para><b>Deliberately a plain mutable class, not an immutable record</b> -- every collection
/// here is appended to throughout the whole per-flow dispatch loop, and
/// <see cref="AuthMode"/>/<see cref="UserId"/>/<see cref="TargetServer"/>/
/// <see cref="TargetDatabase"/> are reassigned exactly once, the first time some flow resolves a
/// database connection. Those four are plain mutable FIELDS (not auto-properties) specifically so
/// a <c>Generate*Flow</c> helper that still takes <c>ref string?</c> parameters can be called with
/// <c>ref ctx.AuthMode</c> unchanged -- C# allows <c>ref</c> to a mutable field, not to a property,
/// and this is what let every <c>Generate*Flow</c> helper's own signature and body stay completely
/// untouched by this refactor (only their ONE call site, now inside a small per-shape handler
/// method, changed what it passes).</para>
///
/// <para><b>Scoped to exactly the state the per-flow dispatch loop touches</b> -- not
/// <see cref="PackageGenerator.Generate"/>'s whole local-variable surface. A handful of locals
/// that loop never reads or writes (e.g. <c>plan</c> itself, <c>allExecutables</c>,
/// <c>fileSystemTaskKeys</c>, the ForEach-Data-Flow-Loop/For-Loop "wired" dictionaries, which are
/// populated by two SEPARATE small loops over <c>plan.Steps</c> after the per-flow loop, not by
/// any flow-shape handler) deliberately stay as ordinary locals in <c>Generate</c> and were never
/// threaded through a <c>Generate*Flow</c> call in the first place -- confirmed by grepping every
/// one of them against the loop body before this refactor touched anything, not assumed.</para>
///
/// <para><b>Every collection/dictionary field is constructed ONCE by <c>Generate</c> and assigned
/// here by reference</b> (never re-created inside a handler) -- so the exact same list/dictionary
/// instance <c>Generate</c> itself still reads after the per-flow loop ends (e.g. <c>tables</c>
/// for <c>DbContextEmitter.Emit</c>, <c>wiredFlows</c> for the <c>programSteps</c> switch) is the
/// one every handler mutated through <c>ctx</c>. <c>Generate</c>'s own pre-loop and post-loop code
/// was deliberately left referring to the bare local variable names it always used -- there is
/// nothing to "rebind": a <c>List&lt;T&gt;</c>/<c>Dictionary&lt;K,V&gt;</c>/<c>HashSet&lt;T&gt;</c>
/// is a reference type, so mutating it via <c>ctx.Files</c> inside a handler and reading it via the
/// bare <c>files</c> local afterward observe the identical object.</para>
/// </summary>
internal sealed class PackageGenContext
{
    public required PackageSpec Package { get; init; }
    public required string Namespace { get; init; }
    public required bool EmitSeams { get; init; }
    public StorageMode Storage { get; init; } = StorageMode.Local;

    /// <summary>P3.2: the batch naming service for <c>--naming domain</c>, or null in ssis mode (every
    /// migrated site then falls back to its existing name via <c>?? existing</c>).</summary>
    public NamingService? Naming { get; init; }
    public required GapDecisions Decisions { get; init; }
    public required Dictionary<string, PrimaryKeyCandidateSpec> PrimaryKeysByDestination { get; init; }

    public required List<GeneratedFile> Files { get; init; }
    public required List<GenerationGap> Gaps { get; init; }
    public required List<GeneratedFile> TestFiles { get; init; }
    public required List<TestCoverageNote> TestCoverageNotes { get; init; }
    public required List<DbContextEmitter.TableSpec> Tables { get; init; }

    public required Dictionary<DataFlowPlan, ProgramFlowSpec> WiredFlows { get; init; }
    public required Dictionary<DataFlowPlan, ProgramConditionalSplitStep> WiredSplits { get; init; }
    public required Dictionary<DataFlowPlan, ProgramMulticastStep> WiredMulticasts { get; init; }
    public required Dictionary<DataFlowPlan, ProgramOleDbCommandStep> WiredOleDbCommands { get; init; }
    public required Dictionary<DataFlowPlan, ProgramScdStep> WiredScds { get; init; }

    public required List<FileSourceEntryRequest> FileSourceEntries { get; init; }
    public required Dictionary<string, SecondaryConnectionRequest> SecondaryConnections { get; init; }
    public required HashSet<string> FunctionsUsed { get; init; }
    public required ComponentHolderRegistry ComponentHolders { get; init; }
    public required Dictionary<string, PipelineComponentSpec> SqlSinkEntities { get; init; }
    public required HashSet<string> RedirectSinkEntityNames { get; init; }

    public required List<CsvSampleCandidate> CsvSampleCandidates { get; init; }
    public required List<FlatFileSinkCandidate> FlatFileSinkCandidates { get; init; }
    public required List<OleDbCommandTestCandidate> OleDbCommandTestCandidates { get; init; }
    public required List<MulticastTestCandidate> MulticastTestCandidates { get; init; }
    public required List<AggregateSourceTestCandidate> AggregateSourceTestCandidates { get; init; }
    public required List<ComponentTestEmitter.LookupTransformTestCandidate> LookupTransformTestCandidates { get; init; }
    public required List<MergeJoinMapperTestCandidate> MergeJoinMapperTestCandidates { get; init; }

    // Plain mutable fields, not properties -- see the class doc comment above for why `ref` to a
    // property would not work here, and why that is the whole reason these four are fields.
    public string? AuthMode;
    public string? UserId;
    public string? TargetServer;
    public string? TargetDatabase;
}
