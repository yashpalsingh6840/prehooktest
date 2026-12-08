using System.Runtime.CompilerServices;
using System.Text.Json;
using Etl.Core.Abstractions;
using Etl.Core.Data;
using Microsoft.Data.SqlClient;

namespace Etl.Core.Tests.Data;

[Collection("EnvVar")]
public class LookupStrategyTests
{
    // ---- 1. DictionaryLookupCache ------------------------------------------------------

    [Fact]
    public void DictionaryLookupCache_IndexerThrowsKeyNotFoundOnMiss()
    {
        var cache = new DictionaryLookupCache<string, string>(new() { ["a"] = "1" });
        Assert.Equal("1", cache["a"]);
        Assert.Throws<KeyNotFoundException>(() => cache["missing"]);
    }

    [Fact]
    public void DictionaryLookupCache_TryGetValueAndContainsKey()
    {
        var cache = new DictionaryLookupCache<string, string>(new() { ["a"] = "1" });
        Assert.True(cache.TryGetValue("a", out var hit));
        Assert.Equal("1", hit);
        Assert.False(cache.TryGetValue("b", out _));
        Assert.True(cache.ContainsKey("a"));
        Assert.False(cache.ContainsKey("b"));
    }

    // ---- 2. KeySetLookup ---------------------------------------------------------------

    [Fact]
    public void KeySetLookup_ContainsIsOrdinal()
    {
        var keys = new KeySetLookup<string, string>(new() { "Canada" });
        Assert.True(keys.ContainsKey("Canada"));
        Assert.False(keys.ContainsKey("canada"));
        Assert.False(keys.TryGetValue("canada", out _));
        Assert.Throws<KeyNotFoundException>(() => keys["canada"]);
    }

    // ---- 3. BatchedLookupPrefetchSource (fake fetch, no SQL) ----------------------------

    private sealed class FakeRowSource<T>(string name, IReadOnlyList<T> rows) : IRowSource<T>
    {
        public string Name => name;

        public async IAsyncEnumerable<T> ReadAsync([EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var r in rows)
            {
                ct.ThrowIfCancellationRequested();
                yield return r;
            }
            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task BatchedPrefetch_FetchesDistinctKeysPerBatch_AndKeysResolveWhileYielded()
    {
        // 10 rows, 6 distinct keys overall; batch size 3 => batches [A,B,A] [C,D,E] [F,A,B] [C].
        string[] keysInOrder = ["A", "B", "A", "C", "D", "E", "F", "A", "B", "C"];
        var rows = keysInOrder.Select((k, i) => (Id: i, Key: k)).ToList();

        var fetchCalls = new List<string[]>();
        Task<IReadOnlyList<(string Key, string Value)>> Fetch(IReadOnlyCollection<string> keys, CancellationToken ct)
        {
            fetchCalls.Add(keys.ToArray());
            IReadOnlyList<(string, string)> result = keys.Select(k => (k, "v-" + k)).ToList();
            return Task.FromResult(result);
        }

        var cache = new BatchedLookupCache<string, string>();
        var source = new BatchedLookupPrefetchSource<(int Id, string Key), string, string>(
            "LKP", new FakeRowSource<(int Id, string Key)>("in", rows), r => r.Key, Fetch, cache, batchSize: 3);

        var yieldedResolvable = new List<bool>();
        await foreach (var row in source.ReadAsync(CancellationToken.None))
        {
            yieldedResolvable.Add(cache.TryGetValue(row.Key, out var v) && v == "v-" + row.Key);
        }

        Assert.Equal(4, fetchCalls.Count);
        Assert.Equal(new[] { "A", "B" }, fetchCalls[0]);
        Assert.Equal(new[] { "C", "D", "E" }, fetchCalls[1]);
        Assert.Equal(new[] { "F", "A", "B" }, fetchCalls[2]);
        Assert.Equal(new[] { "C" }, fetchCalls[3]);
        Assert.Equal(10, yieldedResolvable.Count);
        Assert.All(yieldedResolvable, ok => Assert.True(ok));
    }

    [Fact]
    public async Task BatchedPrefetch_OrdinalRecheck_ReferenceKeyCaseMismatchDoesNotMatch()
    {
        // Reference table holds "canada". CacheType 0 semantics: fetch returns the REFERENCE key,
        // so the cache is published under "canada" and incoming "Canada" misses (ordinal).
        var cache = new BatchedLookupCache<string, string>();
        Task<IReadOnlyList<(string Key, string Value)>> FetchReferenceKey(IReadOnlyCollection<string> keys, CancellationToken ct)
        {
            IReadOnlyList<(string, string)> result = keys
                .Where(k => string.Equals(k, "canada", StringComparison.OrdinalIgnoreCase))
                .Select(_ => ("canada", "CA"))
                .ToList();
            return Task.FromResult(result);
        }

        var source = new BatchedLookupPrefetchSource<string, string, string>(
            "LKP", new FakeRowSource<string>("in", ["Canada"]), r => r, FetchReferenceKey, cache, batchSize: 5);

        var seen = new List<bool>();
        await foreach (var row in source.ReadAsync(CancellationToken.None))
            seen.Add(cache.ContainsKey(row));

        Assert.Equal(new[] { false }, seen);
    }

    [Fact]
    public async Task BatchedPrefetch_IncomingKeyMode_SqlCollationMatchCounts()
    {
        // CacheType 1/2 semantics: fetch returns the INCOMING key (OPENJSON k.k), so the match
        // is decided by SQL collation, and "Canada" resolves.
        var cache = new BatchedLookupCache<string, string>();
        Task<IReadOnlyList<(string Key, string Value)>> FetchIncomingKey(IReadOnlyCollection<string> keys, CancellationToken ct)
        {
            IReadOnlyList<(string, string)> result = keys
                .Where(k => string.Equals(k, "canada", StringComparison.OrdinalIgnoreCase))
                .Select(k => (k, "CA"))
                .ToList();
            return Task.FromResult(result);
        }

        var source = new BatchedLookupPrefetchSource<string, string, string>(
            "LKP", new FakeRowSource<string>("in", ["Canada"]), r => r, FetchIncomingKey, cache, batchSize: 5);

        var seen = new List<bool>();
        await foreach (var row in source.ReadAsync(CancellationToken.None))
            seen.Add(cache.ContainsKey(row));

        Assert.Equal(new[] { true }, seen);
    }

    private static async Task DrainAsync<T>(IRowSource<T> source)
    {
        await foreach (var _ in source.ReadAsync(CancellationToken.None)) { }
    }

    [Fact]
    public async Task BatchedPrefetch_DuplicateReferenceKeyInOneBatch_ReferenceKeyMode_ThrowsNamingLookupKeyAndSetting()
    {
        // The fetch returns key "A" twice in one batch. Batched cannot reproduce which row SSIS keeps, so it refuses.
        var cache = new BatchedLookupCache<string, string>();
        Task<IReadOnlyList<(string Key, string Value)>> Fetch(IReadOnlyCollection<string> keys, CancellationToken ct)
        {
            IReadOnlyList<(string, string)> result = [("A", "first"), ("A", "second"), ("B", "b-only")];
            return Task.FromResult(result);
        }

        var source = new BatchedLookupPrefetchSource<string, string, string>(
            "CountryLookup", new FakeRowSource<string>("in", ["A", "B"]), r => r, Fetch, cache, batchSize: 5);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DrainAsync(source));
        Assert.Contains("'CountryLookup'", ex.Message);
        Assert.Contains("'A'", ex.Message);
        Assert.Contains("FullCache", ex.Message);
        Assert.Contains("Lookups:CountryLookup:Strategy = FullCache", ex.Message);
    }

    [Fact]
    public async Task BatchedPrefetch_DuplicateReferenceKeyInOneBatch_IncomingKeyMode_ThrowsNamingLookupKeyAndSetting()
    {
        // CacheType 1/2 shape: the fetch publishes under the incoming key, and two rows arrive under "A".
        var cache = new BatchedLookupCache<string, string>();
        Task<IReadOnlyList<(string Key, string Value)>> Fetch(IReadOnlyCollection<string> keys, CancellationToken ct)
        {
            IReadOnlyList<(string, string)> result = [("A", "first"), ("A", "second")];
            return Task.FromResult(result);
        }

        var source = new BatchedLookupPrefetchSource<string, string, string>(
            "CountryLookup", new FakeRowSource<string>("in", ["A"]), r => r, Fetch, cache, batchSize: 5);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DrainAsync(source));
        Assert.Contains("'CountryLookup'", ex.Message);
        Assert.Contains("'A'", ex.Message);
        Assert.Contains("Lookups:CountryLookup:Strategy = FullCache", ex.Message);
    }

    [Fact]
    public async Task BatchedPrefetch_DuplicateReferenceKeyInOneBatch_ThrowsOnTheFirstBatchThatContainsIt()
    {
        // Batch size 1: every row is its own fetch. Only the fetch that returns the duplicate throws.
        var cache = new BatchedLookupCache<string, string>();
        var calls = 0;
        Task<IReadOnlyList<(string Key, string Value)>> Fetch(IReadOnlyCollection<string> keys, CancellationToken ct)
        {
            calls++;
            IReadOnlyList<(string, string)> result = keys.Single() == "A"
                ? [("A", "first"), ("A", "second")]
                : [("B", "b-only")];
            return Task.FromResult(result);
        }

        var source = new BatchedLookupPrefetchSource<string, string, string>(
            "CountryLookup", new FakeRowSource<string>("in", ["B", "A", "B"]), r => r, Fetch, cache, batchSize: 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() => DrainAsync(source));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task BatchedPrefetch_SameKeyInTwoBatches_IsNotADuplicate()
    {
        // Duplicate detection is per fetched batch. The same key in two different batches resolves normally.
        var cache = new BatchedLookupCache<string, string>();
        Task<IReadOnlyList<(string Key, string Value)>> Fetch(IReadOnlyCollection<string> keys, CancellationToken ct)
        {
            IReadOnlyList<(string, string)> result = [("A", "only")];
            return Task.FromResult(result);
        }

        var source = new BatchedLookupPrefetchSource<string, string, string>(
            "CountryLookup", new FakeRowSource<string>("in", ["A", "A", "A"]), r => r, Fetch, cache, batchSize: 1);

        var seen = new List<string>();
        await foreach (var row in source.ReadAsync(CancellationToken.None))
            seen.Add(cache[row]);

        Assert.Equal(new[] { "only", "only", "only" }, seen);
    }
    // ---- 4. LookupStrategySelector.Choose ----------------------------------------------

    private static readonly LookupOptions Defaults = new();

    [Fact]
    public void Choose_SmallFullCache_IsFullCache()
    {
        Assert.Equal(LookupStrategy.FullCache,
            LookupStrategySelector.Choose(0, 100, Defaults, copiesNothing: false, batchedSupported: true));
    }

    [Fact]
    public void Choose_LargeCache_IsBatched()
    {
        Assert.Equal(LookupStrategy.Batched,
            LookupStrategySelector.Choose(0, 5000, Defaults, copiesNothing: false, batchedSupported: true));
    }

    [Theory]
    [InlineData(1, 1.0)]
    [InlineData(2, 1.0)]
    [InlineData(1, 99999.0)]
    public void Choose_CacheTypeOneOrTwo_IsBatched(int cacheType, double mb)
    {
        Assert.Equal(LookupStrategy.Batched,
            LookupStrategySelector.Choose(cacheType, mb, Defaults, copiesNothing: false, batchedSupported: true));
    }

    [Fact]
    public void Choose_CopiesNothing_IsKeySet()
    {
        Assert.Equal(LookupStrategy.KeySet,
            LookupStrategySelector.Choose(0, 100, Defaults, copiesNothing: true, batchedSupported: true));
    }

    [Fact]
    public void Choose_ForcedFullCache_BeatsAuto()
    {
        var forced = new LookupOptions { Strategy = "FullCache" };
        Assert.Equal(LookupStrategy.FullCache,
            LookupStrategySelector.Choose(1, 5000, forced, copiesNothing: false, batchedSupported: true));
    }

    [Fact]
    public void Choose_ForcedBatched_WhenUnsupported_Throws()
    {
        var forced = new LookupOptions { Strategy = "Batched" };
        Assert.Throws<InvalidOperationException>(() =>
            LookupStrategySelector.Choose(0, 1, forced, copiesNothing: false, batchedSupported: false));
    }

    // ---- 5. OPENJSON query builder against a real server (Integration) -----------------

    // Mirrors the E.3 CacheType-0 template, with a #ref temp table standing in for the
    // Lookup's own SqlCommand. Temp tables are per-connection, so no database state is touched.
    private const string BatchQuery =
        "SELECT r.* FROM (SELECT RefKey, Name FROM #ref) AS r " +
        "WHERE r.[RefKey] IN (SELECT k FROM OPENJSON(@keys) WITH (k nvarchar(4000) '$'));";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OpenJsonBatchQuery_ReturnsTheRightRows_ForThreeKeys()
    {
        var connectionString =
            "Data Source=.\\SQLFORPOC_2022;Integrated Security=True;TrustServerCertificate=True;Initial Catalog=tempdb;";

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();

        await using (var setup = conn.CreateCommand())
        {
            setup.CommandText = """
                CREATE TABLE #ref (RefKey nvarchar(50) NOT NULL, Name nvarchar(50) NOT NULL);
                INSERT INTO #ref VALUES (N'CA', N'Canada'), (N'IN', N'India'), (N'FR', N'France'), (N'JP', N'Japan');
                """;
            await setup.ExecuteNonQueryAsync();
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = BatchQuery;
        cmd.Parameters.AddWithValue("@keys", JsonSerializer.Serialize(new[] { "CA", "FR", "XX" }));

        var found = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            found.Add(reader.GetString(0));

        found.Sort(StringComparer.Ordinal);
        Assert.Equal(new[] { "CA", "FR" }, found); // XX has no reference row; IN and JP were not requested
    }
}
