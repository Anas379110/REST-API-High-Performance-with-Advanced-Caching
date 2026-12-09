using Dapper;
using HighPerf.Api.Caching;
using HighPerf.Api.Data;

namespace HighPerf.Api.Jobs;

public sealed class CacheWarmerJob(Database db, MultiLayerCache cache, ILogger<CacheWarmerJob> log)
{
    public async Task WarmAsync(CancellationToken ct = default)
    {
        await using var conn = db.Open();
        var ids = (await conn.QueryAsync<int>("SELECT id FROM products ORDER BY updated_at DESC LIMIT 50")).ToArray();
        foreach (var id in ids)
            await cache.GetOrSetAsync($"product:{id}", TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(5), async _ =>
            {
                await using var c2 = db.Open();
                return await c2.QuerySingleOrDefaultAsync<HighPerf.Api.Endpoints.ProductEndpoints.ProductDto>(
                    "SELECT p.id, p.sku, p.name, c.name AS category, p.price, p.stock, p.updated_at AS updatedat FROM products p JOIN categories c ON c.id=p.category_id WHERE p.id=@id", new { id });
            }, ct);
        log.LogInformation("cache warmer refreshed {n} hot products", ids.Length);
    }
}

public sealed class StatsRollupJob(Database db, CacheMetrics cache, Middleware.RequestMetrics req, ILogger<StatsRollupJob> log)
{
    public Task RollupAsync()
    {
        var c = cache.Snapshot(); var r = req.Snapshot();
        log.LogInformation("rollup: requests={req} avgMs={avg:0.0} cache l1={l1} l2={l2} miss={miss} inv={inv}",
            r.count, r.count == 0 ? 0 : r.totalMs / r.count, c.l1, c.l2, c.miss, c.inv);
        return Task.CompletedTask;
    }
}
