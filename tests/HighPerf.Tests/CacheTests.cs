using System.Text.Json;
using HighPerf.Api.Caching;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace HighPerf.Tests;

public sealed class FakeDistributedCache : IDistributedCache
{
    public readonly Dictionary<string, byte[]> Store = new();
    public byte[]? Get(string key) => Store.TryGetValue(key, out var b) ? b : null;
    public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(Get(key));
    public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => Store[key] = value;
    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) { Set(key, value, options); return Task.CompletedTask; }
    public void Refresh(string key) { }
    public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;
    public void Remove(string key) => Store.Remove(key);
    public Task RemoveAsync(string key, CancellationToken token = default) { Store.Remove(key); return Task.CompletedTask; }
}

public class CacheTests
{
    private static (MultiLayerCache cache, FakeDistributedCache l2, CacheMetrics m) Make()
    {
        var m = new CacheMetrics();
        var l2 = new FakeDistributedCache();
        return (new MultiLayerCache(new MemoryCache(new MemoryCacheOptions()), l2, m), l2, m);
    }

    [Fact]
    public async Task Miss_calls_factory_and_populates_both_layers()
    {
        var (cache, l2, m) = Make();
        var calls = 0;
        var v = await cache.GetOrSetAsync("k", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), _ => { calls++; return Task.FromResult(42); });
        Assert.Equal(42, v);
        Assert.Equal(1, calls);
        Assert.True(l2.Store.ContainsKey("k"));
        var s = m.Snapshot();
        Assert.Equal(0, s.l1); Assert.Equal(0, s.l2); Assert.Equal(1, s.miss); Assert.Equal(1, s.set);
    }

    [Fact]
    public async Task Second_read_hits_L1_without_factory_or_L2()
    {
        var (cache, _, m) = Make();
        var calls = 0;
        Task<int> F(CancellationToken _) { calls++; return Task.FromResult(7); }
        await cache.GetOrSetAsync("k", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), F);
        await cache.GetOrSetAsync("k", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), F);
        Assert.Equal(1, calls);
        Assert.Equal(1, m.Snapshot().l1);
    }

    [Fact]
    public async Task L2_hit_deserializes_and_warms_L1()
    {
        var (cache, l2, m) = Make();
        l2.Store["k"] = JsonSerializer.SerializeToUtf8Bytes("hello");
        var v = await cache.GetOrSetAsync<string>("k", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), _ => throw new InvalidOperationException("factory must not run"));
        Assert.Equal("hello", v);
        Assert.Equal(1, m.Snapshot().l2);
        // now remove L2: L1 must still serve
        l2.Store.Clear();
        var v2 = await cache.GetOrSetAsync<string>("k", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), _ => throw new InvalidOperationException("factory must not run"));
        Assert.Equal("hello", v2);
    }

    [Fact]
    public async Task Invalidate_clears_both_layers()
    {
        var (cache, l2, m) = Make();
        await cache.GetOrSetAsync("k", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), _ => Task.FromResult(1));
        await cache.InvalidateAsync("k");
        Assert.False(l2.Store.ContainsKey("k"));
        var calls = 0;
        await cache.GetOrSetAsync("k", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), _ => { calls++; return Task.FromResult(2); });
        Assert.Equal(1, calls); // factory ran again: L1 was really cleared
        Assert.Equal(1, m.Snapshot().inv);
    }
}
