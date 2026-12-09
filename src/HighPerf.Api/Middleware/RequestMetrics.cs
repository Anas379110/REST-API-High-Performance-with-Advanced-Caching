using System.Diagnostics;

namespace HighPerf.Api.Middleware;

public sealed class RequestMetrics
{
    private long _count, _err, _totalMs;
    public void Observe(long ms, bool error) { Interlocked.Increment(ref _count); Interlocked.Add(ref _totalMs, ms); if (error) Interlocked.Increment(ref _err); }
    public (long count, long err, double totalMs) Snapshot() => (Interlocked.Read(ref _count), Interlocked.Read(ref _err), Interlocked.Read(ref _totalMs));
}

public sealed class RequestMetricsMiddleware(RequestDelegate next, RequestMetrics metrics)
{
    public async Task InvokeAsync(HttpContext ctx)
    {
        var sw = Stopwatch.StartNew();
        await next(ctx);
        sw.Stop();
        metrics.Observe(sw.ElapsedMilliseconds, ctx.Response.StatusCode >= 500);
    }
}
