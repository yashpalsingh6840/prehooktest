namespace Etl.Core.Abstractions;

/// <summary>
/// Per-row ambient data handed to an <see cref="IRowTransform{TRow,TEntity}"/>.
/// <see cref="LoadedAtUtc"/> is stamped once per load (not once per row, unlike SSIS's
/// per-row GETUTCDATE()) so every row in a run shares one deterministic instant.
/// </summary>
public readonly record struct RowContext(long RowNumber, DateTime LoadedAtUtc, string SourceName, DateTime LoadedAtLocal)
{
    /// <summary>X4 (D9): three-argument form for construction sites that predate the local stamp
    /// (hand-written and generated test code). <see cref="LoadedAtLocal"/> equals <see cref="LoadedAtUtc"/>
    /// there, which is correct whenever the package's zone is UTC. Production steps always pass it.</summary>
    public RowContext(long RowNumber, DateTime LoadedAtUtc, string SourceName) : this(RowNumber, LoadedAtUtc, SourceName, LoadedAtUtc) { }

    /// <summary>The package's variable bag, so a Derived Column can read <c>@[User::X]</c>. Null when the
    /// step that built this context was not given one (hand-written or test construction).</summary>
    public PackageVariables? Variables { get; init; }
}
