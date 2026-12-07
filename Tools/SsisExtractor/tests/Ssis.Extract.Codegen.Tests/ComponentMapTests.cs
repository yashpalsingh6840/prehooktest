using System.Runtime.CompilerServices;
using Ssis.Extract.Dtsx;
using Ssis.Extract.Model.Package;

namespace Ssis.Extract.Codegen.Tests;

/// <summary>
/// U8 (Docs/Emitter-Improvement-Plan.md, Wave U): the unit-coverage gate. Every SSIS data-flow
/// component in the ten fixtures the plan names must have a C# unit with at least one starter test,
/// or an honest "no logic" / "folded (reason)" status. Multicast, Row Count and an identity Union All
/// are exempt (no row-level logic by design). A "unit only" or "unclassified" row fails the test
/// unless it is named in <see cref="KnownCoverageGaps"/>, and each allow-list entry must still be a
/// real gap (a stale entry fails too, so the list cannot rot).
/// </summary>
public class ComponentMapTests
{
    private static string ThisFilePath([CallerFilePath] string path = "") => path;

    private const string TrackedIn = "known coverage gap, tracked in Docs/Emitter-Improvement-Progress.md";

    /// <summary>Components with a real coverage gap today. Each is a genuine missing starter test or
    /// missing unit, NOT a legitimate fold; none is faked or weakened. Removing an entry requires the
    /// gap to close (the stale check enforces it).</summary>
    private static readonly (string Fixture, string Component, string Reason)[] KnownCoverageGaps =
    [
        ("SyntheticMulticast.dtsx", "FFDST_AuditTrail_APPEND",
            TrackedIn + ": a Multicast branch flat-file destination has a branch transform class but no unit or starter test"),
        ("SyntheticAggregate.dtsx", "OLE DB Source",
            TrackedIn + ": upstream SQL source of an Aggregate flow has no starter source test"),
        ("SyntheticScd.dtsx", "OLE DB Source",
            TrackedIn + ": upstream SQL source of an SCD flow has no starter source test"),
        ("SyntheticMergeJoin.dtsx", "OLE DB Source Left",
            TrackedIn + ": Merge Join side source has no starter source test"),
        ("SyntheticMergeJoin.dtsx", "OLE DB Source Right",
            TrackedIn + ": Merge Join side source has no starter source test"),
    ];

    private static readonly string[] Fixtures =
    [
        "SyntheticOleDbSourceTransform.dtsx",
        "SyntheticConditionalSplit.dtsx",
        "SyntheticMulticast.dtsx",
        "SyntheticLookupSingle.dtsx",
        "SyntheticAggregate.dtsx",
        "SyntheticMergeJoin.dtsx",
        "SyntheticSortMergeRemerge.dtsx",
        "SyntheticDataConversion.dtsx",
        "SyntheticOleDbCommand.dtsx",
        "SyntheticScd.dtsx",
    ];

    private static PackageSpec LoadSyntheticFixture(string dtsxFileName)
    {
        var fixturesDir = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFilePath())!, "..", "Ssis.Extract.Tests", "Fixtures"));
        return DtsxPackageReader.Read(Path.Combine(fixturesDir, dtsxFileName), noRedact: false);
    }

    private static bool IsUncovered(string status) =>
        status.StartsWith("unit only", StringComparison.Ordinal) || status == "unclassified";

    [Fact]
    public void EveryComponentWithLogic_HasAUnit_ExceptNamedKnownGaps()
    {
        var failures = new List<string>();
        var uncoveredSeen = new HashSet<(string, string)>();
        var total = 0;
        foreach (var fixture in Fixtures)
        {
            var result = PackageGenerator.Generate(LoadSyntheticFixture(fixture), namespacePrefix: null);
            Assert.NotNull(result.ComponentMap);
            var rows = result.ComponentMap!;
            Assert.NotEmpty(rows);
            total += rows.Count;

            foreach (var row in rows)
            {
                if (row.ComponentClassId is "Microsoft.Multicast" or "Microsoft.RowCount") continue;
                if (row.Status.StartsWith("no logic", StringComparison.Ordinal)) continue;
                if (!IsUncovered(row.Status)) continue;

                uncoveredSeen.Add((fixture, row.Component));
                if (KnownCoverageGaps.Any(g => g.Fixture == fixture && g.Component == row.Component)) continue;
                failures.Add($"{fixture} / {row.Flow} / Seq {row.Seq} {row.Component} ({row.ComponentClassId}): {row.Status}");
            }
        }

        Assert.True(total > 0);

        var stale = KnownCoverageGaps
            .Where(g => !uncoveredSeen.Contains((g.Fixture, g.Component)))
            .Select(g => $"{g.Fixture} / {g.Component}")
            .ToList();
        Assert.True(stale.Count == 0,
            "Known-gap allow-list entries are no longer uncovered; remove them: " + string.Join("; ", stale));

        Assert.True(failures.Count == 0,
            $"{failures.Count} component(s) with logic have no unit test and are not on the known-gap list:\n  " + string.Join("\n  ", failures));
    }
}
