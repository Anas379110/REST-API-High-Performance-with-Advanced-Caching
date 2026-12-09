using System.Threading.RateLimiting;
using Hangfire;
using Hangfire.PostgreSql;
using HighPerf.Api.Caching;
using HighPerf.Api.Data;
using HighPerf.Api.Endpoints;
using HighPerf.Api.Jobs;
using HighPerf.Api.Middleware;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

static async Task EnsureDatabaseAsync(string connStr)
{
    // Creates the app database inside the shared Neon project when missing, using the
    // project's default "neondb" database for the control connection (neondb_owner may
    // create databases). Local/dev setups without a maintenance DB simply skip this.
    var csb = new NpgsqlConnectionStringBuilder(connStr);
    var targetDb = csb.Database;
    if (string.IsNullOrWhiteSpace(targetDb) || targetDb == "neondb") return;
    try
    {
        var maint = new NpgsqlConnectionStringBuilder(connStr) { Database = "neondb" };
        await using var conn = new NpgsqlConnection(maint.ConnectionString);
        await conn.OpenAsync();
        await using var check = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @d", conn);
        check.Parameters.AddWithValue("d", targetDb);
        if (await check.ExecuteScalarAsync() is null)
        {
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{targetDb.Replace("\"", "\"\"")}\"", conn);
            await create.ExecuteNonQueryAsync();
            Console.WriteLine($"[bootstrap] created database {targetDb}");
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[bootstrap] database ensure skipped: {ex.Message}");
    }
}

static string ResolveConnString(IConfiguration cfg)
{
    var raw = cfg["DB_URL"] ?? cfg["ConnectionStrings:Db"] ?? "Host=localhost;Database=highperf;Username=postgres";
    var pw = cfg["DB_PASSWORD"];
    if (!string.IsNullOrEmpty(pw) && !raw.Contains("Password", StringComparison.OrdinalIgnoreCase))
        raw = raw.TrimEnd(';') + $";Password={pw}";
    return raw;
}

var connStr = ResolveConnString(builder.Configuration);
builder.Services.AddSingleton(new NpgsqlDataSourceBuilder(connStr).Build());
builder.Services.AddSingleton<Database>();
if (!builder.Environment.IsEnvironment("Testing"))
    await EnsureDatabaseAsync(connStr);

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new()
    {
        Title = "High-Performance REST API with Advanced Caching",
        Version = "v1",
        Description = "Read-heavy product-catalog API served through three cache layers (in-memory, Redis, HTTP ETag) before PostgreSQL."
    });
});
builder.Services.AddMemoryCache();
var redisConf = builder.Configuration["REDIS_URL"];
if (!string.IsNullOrWhiteSpace(redisConf))
    builder.Services.AddStackExchangeRedisCache(o =>
{
    o.Configuration = redisConf;
    o.InstanceName = "hpapi:"; // shared Upstash instance: keep keys namespaced per app
});
else
    builder.Services.AddDistributedMemoryCache(); // local dev fallback; compose/production use Redis
builder.Services.AddSingleton<CacheMetrics>();
builder.Services.AddSingleton<MultiLayerCache>();
builder.Services.AddSingleton<RequestMetrics>();

// Hangfire manages its own connections; a single shared NpgsqlConnection is not
// thread-safe and breaks its lock transactions under concurrent workers.
builder.Services.AddHangfire(cfg => cfg.UsePostgreSqlStorage(o => o.UseNpgsqlConnection(connStr)));
var isTesting = builder.Environment.IsEnvironment("Testing");
if (!isTesting)
    builder.Services.AddHangfireServer();
builder.Services.AddTransient<CacheWarmerJob>();
builder.Services.AddTransient<StatsRollupJob>();

builder.Services.AddResponseCompression(o => o.EnableForHttps = true);
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("fixed", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "anon",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 600, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

var app = builder.Build();

app.UseResponseCompression();
app.UseMiddleware<RequestMetricsMiddleware>();

// The bundled Swagger UI only accepts openapi: 3.0.0-3.0.3; rewrite the patch
// version in the served document (3.0.4 -> 3.0.1) so the UI renders it.
// Runs before UseSwagger: SwaggerMiddleware writes into the swapped buffer.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/swagger/v1/swagger.json"))
    {
        var original = ctx.Response.Body;
        await using var buffer = new MemoryStream();
        ctx.Response.Body = buffer;
        await next();
        buffer.Position = 0;
        var json = await new StreamReader(buffer).ReadToEndAsync();
        json = json.Replace("\"openapi\": \"3.0.4\"", "\"openapi\": \"3.0.1\"")
                   .Replace("\"openapi\":\"3.0.4\"", "\"openapi\":\"3.0.1\"");
        ctx.Response.Body = original;
        ctx.Response.ContentLength = null;
        await ctx.Response.WriteAsync(json);
        return;
    }
    await next();
});
app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "High-Performance REST API v1");
    c.RoutePrefix = "swagger";
    c.DocumentTitle = "HighPerf API - Interactive Docs";
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api", () => Results.Json(new
{
    service = "High-Performance REST API with Advanced Caching",
    endpoints = new
    {
        products = "/api/products",
        categories = "/api/categories",
        health = "/health",
        metrics = "/metrics",
        jobs = "/hangfire",
        docs = "/swagger"
    },
    repository = "https://github.com/Anas379110/REST-API-High-Performance-with-Advanced-Caching"
}));

app.MapGet("/health", async (Database db, CancellationToken ct) =>
{
    try
    {
        await using var conn = db.Open();
        await conn.OpenAsync(ct);
        return Results.Json(new { status = "ok", db = "ok" });
    }
    catch (Exception ex)
    {
        return Results.Json(new { status = "degraded", db = "down", error = ex.Message }, statusCode: 503);
    }
});

app.MapGet("/metrics", (CacheMetrics cache, RequestMetrics req) =>
{
    var c = cache.Snapshot(); var r = req.Snapshot();
    return Results.Json(new
    {
        requests = r.count,
        errors = r.err,
        avgMs = r.count == 0 ? 0 : Math.Round(r.totalMs / r.count, 2),
        cache = new { l1Hits = c.l1, l2Hits = c.l2, misses = c.miss, sets = c.set, invalidations = c.inv }
    });
});

if (!app.Environment.IsEnvironment("Testing"))
    app.MapHangfireDashboard("/hangfire");
ProductEndpoints.Map(app);

// gateway-first: bind before slow init so host health checks pass during DB migration/seed
_ = Task.Run(async () =>
{
    try
    {
        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<Database>().InitializeAsync();
        if (app.Environment.IsEnvironment("Testing")) return;
        // A crashed or replaced instance can leave a stale recurring-job lock for a few
        // minutes; retry until the storage lets us register instead of losing the jobs.
        var recur = app.Services.GetRequiredService<IRecurringJobManager>();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                recur.AddOrUpdate<CacheWarmerJob>("cache-warmer", j => j.WarmAsync(default), "*/5 * * * *");
                recur.AddOrUpdate<StatsRollupJob>("stats-rollup", j => j.RollupAsync(), "* * * * *");
                break;
            }
            catch (Exception ex) when (attempt < 12)
            {
                app.Logger.LogWarning("recurring job registration attempt {Attempt} failed: {Message}", attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(30));
            }
        }
        app.Logger.LogInformation("database initialized and recurring jobs registered");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "background initialization failed");
    }
});

app.Run();

public partial class Program { }
