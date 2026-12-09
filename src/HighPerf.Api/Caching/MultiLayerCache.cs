using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;

namespace HighPerf.Api.Caching;

/// <summary>L1 in-process memory + L2 Redis (cache-aside), with counters for /metrics.</summary>
public sealed class MultiLayerCache(IMemoryCache l1, IDistributedCache l2, CacheMetrics metrics)
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public async Task<T> GetOrSetAsync<T>(string key, TimeSpan l1Ttl, TimeSpan l2Ttl, Func<CancellationToken, Task<T>> factory, CancellationToken ct = default)
    {
        if (l1.TryGetValue(key, out T? hit1) && hit1 is not null)
        {
            metrics.L1Hit();
            return hit1;
        }

        var bytes = await l2.GetAsync(key, ct);
        if (bytes is not null)
        {
            metrics.L2Hit();
            var val = JsonSerializer.Deserialize<T>(bytes, JsonOpts)!;
            l1.Set(key, val, l1Ttl);
            return val;
        }

        metrics.Miss();
        var fresh = await factory(ct);
        l1.Set(key, fresh, l1Ttl);
        await l2.SetAsync(key, JsonSerializer.SerializeToUtf8Bytes(fresh, JsonOpts),
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = l2Ttl }, ct);
        metrics.Set();
        return fresh;
    }

    public async Task InvalidateAsync(string key, CancellationToken ct = default)
    {
        l1.Remove(key);
        await l2.RemoveAsync(key, ct);
        metrics.Invalidated();
    }
}

public sealed class CacheMetrics
{
    private long _l1, _l2, _miss, _set, _inv;
    public void L1Hit() => Interlocked.Increment(ref _l1);
    public void L2Hit() => Interlocked.Increment(ref _l2);
    public void Miss() => Interlocked.Increment(ref _miss);
    public void Set() => Interlocked.Increment(ref _set);
    public void Invalidated() => Interlocked.Increment(ref _inv);
    public (long l1, long l2, long miss, long set, long inv) Snapshot() =>
        (Interlocked.Read(ref _l1), Interlocked.Read(ref _l2), Interlocked.Read(ref _miss), Interlocked.Read(ref _set), Interlocked.Read(ref _inv));
}
