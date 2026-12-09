using System.Security.Cryptography;
using System.Text;
using Dapper;
using HighPerf.Api.Caching;
using HighPerf.Api.Data;

namespace HighPerf.Api.Endpoints;

public static class ProductEndpoints
{
    private static readonly TimeSpan L1 = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan L2 = TimeSpan.FromMinutes(5);

    public record ProductDto(int Id, string Sku, string Name, string Category, decimal Price, int Stock, DateTime UpdatedAt);

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/products", async (Database db, MultiLayerCache cache, HttpContext ctx, int page = 1, int pageSize = 20, string? category = null, CancellationToken ct = default) =>
        {
            page = Math.Max(1, page); pageSize = Math.Clamp(pageSize, 1, 100);
            var key = $"products:{category ?? "all"}:p{page}:s{pageSize}";
            var items = await cache.GetOrSetAsync(key, L1, L2, async c =>
            {
                await using var conn = db.Open();
                var rows = await conn.QueryAsync<ProductDto>("""
                    SELECT p.id, p.sku, p.name, c.name AS category, p.price, p.stock, p.updated_at AS updatedat
                    FROM products p JOIN categories c ON c.id = p.category_id
                    WHERE (@cat IS NULL OR c.slug = @cat)
                    ORDER BY p.id OFFSET @off LIMIT @lim
                    """, new { cat = category, off = (page - 1) * pageSize, lim = pageSize });
                return rows.ToArray();
            }, ct);
            return EtagJson(ctx, items, maxAgeSeconds: 30);
        });

        api.MapGet("/products/{id:int}", async (int id, Database db, MultiLayerCache cache, HttpContext ctx, CancellationToken ct) =>
        {
            var item = await cache.GetOrSetAsync($"product:{id}", L1, L2, async c =>
            {
                await using var conn = db.Open();
                return await conn.QuerySingleOrDefaultAsync<ProductDto?>("""
                    SELECT p.id, p.sku, p.name, c.name AS category, p.price, p.stock, p.updated_at AS updatedat
                    FROM products p JOIN categories c ON c.id = p.category_id WHERE p.id = @id
                    """, new { id });
            }, ct);
            return item is null ? Results.NotFound() : EtagJson(ctx, item, maxAgeSeconds: 30);
        });

        api.MapGet("/categories", async (Database db, MultiLayerCache cache, HttpContext ctx, CancellationToken ct) =>
        {
            var cats = await cache.GetOrSetAsync("categories:all", TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), async c =>
            {
                await using var conn = db.Open();
                return (await conn.QueryAsync<(int id, string slug, string name)>("SELECT id, slug, name FROM categories ORDER BY id"))
                    .Select(x => new { x.id, x.slug, x.name }).ToArray();
            }, ct);
            return EtagJson(ctx, cats, maxAgeSeconds: 300);
        });

        api.MapPost("/products", async (Database db, MultiLayerCache cache, HttpContext ctx, CancellationToken ct) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<Dictionary<string, object>>(ct);
            if (body is null || !body.TryGetValue("name", out var name) || !body.TryGetValue("price", out var price))
                return Results.BadRequest(new { error = "name and price are required" });
            await using var conn = db.Open();
            var id = await conn.ExecuteScalarAsync<int>(
                "INSERT INTO products(sku,name,category_id,price,stock) VALUES(@sku,@name,1,@price,0) RETURNING id",
                new { sku = $"custom-{Guid.NewGuid():N}"[..20], name = name.ToString(), price = decimal.Parse(price.ToString()!) });
            await InvalidateLists(cache, id, ct);
            return Results.Created($"/api/products/{id}", new { id });
        });

        api.MapPut("/products/{id:int}/price", async (int id, Database db, MultiLayerCache cache, HttpContext ctx, CancellationToken ct) =>
        {
            var body = await ctx.Request.ReadFromJsonAsync<Dictionary<string, object>>(ct);
            if (body is null || !body.TryGetValue("price", out var price)) return Results.BadRequest(new { error = "price is required" });
            await using var conn = db.Open();
            var n = await conn.ExecuteAsync("UPDATE products SET price=@p, updated_at=now() WHERE id=@id", new { p = decimal.Parse(price.ToString()!), id });
            if (n == 0) return Results.NotFound();
            await cache.InvalidateAsync($"product:{id}", ct);
            await InvalidateLists(cache, id, ct);
            return Results.NoContent();
        });
    }

    private static async Task InvalidateLists(MultiLayerCache cache, int id, CancellationToken ct)
    {
        await cache.InvalidateAsync($"product:{id}", ct);
        // catalog lists are short-TTL (60s/5min); bump them all by clearing the common pages
        foreach (var key in new[] { "products:all:p1:s20", "products:all:p1:s50", "products:all:p1:s100", "categories:all" })
            await cache.InvalidateAsync(key, ct);
    }

    private static IResult EtagJson(HttpContext ctx, object payload, int maxAgeSeconds)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        var etag = "\"" + Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(json)))[..16] + "\"";
        ctx.Response.Headers.CacheControl = $"public, max-age={maxAgeSeconds}";
        ctx.Response.Headers.ETag = etag;
        // Response compression weakens strong ETags (W/ prefix), so accept both forms.
        var inm = ctx.Request.Headers.IfNoneMatch.ToString();
        if (inm == etag || inm == "W/" + etag)
            return Results.StatusCode(StatusCodes.Status304NotModified);
        return Results.Text(json, "application/json");
    }
}
