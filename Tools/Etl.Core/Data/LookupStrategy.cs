using Microsoft.Data.SqlClient;

namespace Etl.Core.Data;

public enum LookupStrategy { Auto, FullCache, KeySet, Batched }

/// <summary>Per-Lookup settings, bound from configuration section <c>Lookups:&lt;Name&gt;</c>.</summary>
public sealed class LookupOptions
{
    public string Strategy { get; init; } = "Auto";
    public int BatchSize { get; init; } = 10_000;
    public int MaxCacheMegabytes { get; init; } = 1024;
}

public static class LookupStrategySelector
{
    public static LookupStrategy Choose(int cacheTypeRaw, double estimatedMegabytes, LookupOptions options, bool copiesNothing, bool batchedSupported)
    {
        if (Enum.TryParse<LookupStrategy>(options.Strategy, ignoreCase: true, out var forced) && forced != LookupStrategy.Auto)
        {
            return forced == LookupStrategy.Batched && !batchedSupported
                ? throw new InvalidOperationException("Strategy=Batched is not supported for this Lookup (composite or unsupported key type).")
                : forced;
        }

        if ((cacheTypeRaw is 1 or 2 || estimatedMegabytes > options.MaxCacheMegabytes) && batchedSupported)
            return LookupStrategy.Batched;

        return copiesNothing ? LookupStrategy.KeySet : LookupStrategy.FullCache;
    }

    public static async Task<long> CountAsync(string connectionString, string lookupQuery, CancellationToken ct)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT COUNT_BIG(*) FROM ({lookupQuery}) AS q";
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }
}
