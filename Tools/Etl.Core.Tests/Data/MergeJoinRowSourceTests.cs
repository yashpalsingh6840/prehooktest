using System.Runtime.CompilerServices;
using Etl.Core.Abstractions;
using Etl.Core.Data;

namespace Etl.Core.Tests.Data;

/// <summary>
/// Proves MergeJoinRowSource's own join algorithm directly, in isolation from any real SSIS
/// package -- built alongside the extractor's own Sort/MergeJoin support (2026-08-28) after a
/// hand-authored .dtsx fixture for this feature hit an unresolved SSIS object-model quirk
/// (Microsoft.MergeJoin auto-populating extra output columns from a mechanism not yet
/// root-caused; left unresolved rather than papered over, same discipline as the earlier
/// Union-All-remerge fixture's own unresolved dtexec quirk). This is the tier of verification
/// that remained tractable: the real evidenced package (RBC_Demo_ETL's own
/// Package_Transforms.dtsx) already proves extraction/codegen/build correctness end to end
/// (0 warnings/0 errors regenerating its whole solution); this test proves the actual RUNTIME
/// JOIN LOGIC is correct, which a build alone cannot.
/// </summary>
public class MergeJoinRowSourceTests
{
    private sealed record Left(int Id, string Name);
    private sealed record Right(int Id, string Phone);
    private sealed record Joined(int Id, string Name, string? Phone);

    private sealed class FakeRowSource<T>(string name, IEnumerable<T> rows) : IRowSource<T>
    {
        public string Name => name;

        public async IAsyncEnumerable<T> ReadAsync([EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var row in rows)
            {
                yield return row;
                await Task.Yield();
            }
        }
    }

    private static MergeJoinRowSource<Left, Right, int, Joined> MakeSource(
        IEnumerable<Left> left, IEnumerable<Right> right, MergeJoinType joinType) =>
        new("MRG_Test",
            new FakeRowSource<Left>("Left", left),
            new FakeRowSource<Right>("Right", right),
            l => l.Id, r => r.Id,
            Comparer<int>.Default,
            joinType,
            (l, r) => new Joined(l?.Id ?? r!.Id, l?.Name ?? "", r?.Phone));

    private static async Task<List<Joined>> CollectAsync(IRowSource<Joined> source)
    {
        var results = new List<Joined>();
        await foreach (var row in source.ReadAsync(CancellationToken.None)) results.Add(row);
        return results;
    }

    [Fact]
    public async Task LeftOuter_KeepsAnUnmatchedLeftRow_WithANullRightSide_AndDropsAnUnmatchedRightRow()
    {
        // Left has keys 1,2,3 (1 is left-only); Right has keys 2,3,4 (4 is right-only) --
        // mirrors the real evidenced fixture's own seed data exactly (synthetic-merge-join-tables.sql).
        var left = new[] { new Left(1, "A"), new Left(2, "B"), new Left(3, "C") };
        var right = new[] { new Right(2, "P2"), new Right(3, "P3"), new Right(4, "P4") };

        var results = await CollectAsync(MakeSource(left, right, MergeJoinType.LeftOuter));

        Assert.Equal(3, results.Count); // NOT 4 -- key 4 (right-only) must be dropped entirely
        Assert.Contains(results, r => r is { Id: 1, Name: "A", Phone: null }); // unmatched left: kept, nulled
        Assert.Contains(results, r => r is { Id: 2, Name: "B", Phone: "P2" });
        Assert.Contains(results, r => r is { Id: 3, Name: "C", Phone: "P3" });
        Assert.DoesNotContain(results, r => r.Id == 4);
    }

    [Fact]
    public async Task Inner_KeepsOnlyMatchedRows()
    {
        var left = new[] { new Left(1, "A"), new Left(2, "B") };
        var right = new[] { new Right(2, "P2"), new Right(3, "P3") };

        var results = await CollectAsync(MakeSource(left, right, MergeJoinType.Inner));

        var row = Assert.Single(results);
        Assert.Equal(new Joined(2, "B", "P2"), row);
    }

    [Fact]
    public async Task FullOuter_KeepsBothUnmatchedSides()
    {
        var left = new[] { new Left(1, "A"), new Left(2, "B") };
        var right = new[] { new Right(2, "P2"), new Right(3, "P3") };

        var results = await CollectAsync(MakeSource(left, right, MergeJoinType.FullOuter));

        Assert.Equal(3, results.Count);
        Assert.Contains(results, r => r is { Id: 1, Name: "A", Phone: null });
        Assert.Contains(results, r => r is { Id: 2, Name: "B", Phone: "P2" });
        Assert.Contains(results, r => r is { Id: 3, Name: "", Phone: "P3" }); // unmatched right: Name defaults, per the projection's own left?.Name ?? "" -- proves the row still surfaces
    }

    [Fact]
    public async Task DuplicateKeys_MatchAsAFullCrossProduct_OnBothSides()
    {
        // Two left rows and two right rows sharing key 1 must produce all 4 combinations --
        // the standard sort-merge-join behavior for a non-unique key, not a naive 1:1 zip.
        var left = new[] { new Left(1, "A1"), new Left(1, "A2") };
        var right = new[] { new Right(1, "P1"), new Right(1, "P2") };

        var results = await CollectAsync(MakeSource(left, right, MergeJoinType.Inner));

        Assert.Equal(4, results.Count);
        Assert.Contains(results, r => r is { Name: "A1", Phone: "P1" });
        Assert.Contains(results, r => r is { Name: "A1", Phone: "P2" });
        Assert.Contains(results, r => r is { Name: "A2", Phone: "P1" });
        Assert.Contains(results, r => r is { Name: "A2", Phone: "P2" });
    }

    [Fact]
    public async Task UnsortedInput_IsSortedInternallyBeforeJoining()
    {
        // Fed deliberately out of order -- MergeJoinRowSource must sort both sides itself
        // (SSIS's own Sort component's whole job, folded in here -- see the type's own doc
        // comment for why no separate SortStep abstraction exists) rather than assuming
        // pre-sorted input.
        var left = new[] { new Left(3, "C"), new Left(1, "A"), new Left(2, "B") };
        var right = new[] { new Right(3, "P3"), new Right(2, "P2") };

        var results = await CollectAsync(MakeSource(left, right, MergeJoinType.Inner));

        Assert.Equal(2, results.Count);
        Assert.Contains(results, r => r is { Id: 2, Name: "B", Phone: "P2" });
        Assert.Contains(results, r => r is { Id: 3, Name: "C", Phone: "P3" });
    }
}
