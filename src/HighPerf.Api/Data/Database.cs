using Dapper;
using Npgsql;

namespace HighPerf.Api.Data;

public sealed class Database(NpgsqlDataSource ds, ILogger<Database> log)
{
    public NpgsqlConnection Open() => ds.CreateConnection();

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = ds.CreateConnection();
        await conn.OpenAsync(ct);
        await conn.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS categories(
              id int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
              slug text NOT NULL UNIQUE,
              name text NOT NULL);
            CREATE TABLE IF NOT EXISTS products(
              id int GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
              sku text NOT NULL UNIQUE,
              name text NOT NULL,
              category_id int NOT NULL REFERENCES categories(id),
              price numeric(12,2) NOT NULL,
              stock int NOT NULL DEFAULT 0,
              updated_at timestamptz NOT NULL DEFAULT now());
            CREATE INDEX IF NOT EXISTS ix_products_category ON products(category_id);
            CREATE INDEX IF NOT EXISTS ix_products_updated ON products(updated_at DESC);
            """);

        var count = await conn.ExecuteScalarAsync<int>("SELECT count(*) FROM categories");
        if (count == 0)
        {
            log.LogInformation("seeding catalog");
            var cats = new[] { ("electronics", "Electronics"), ("home", "Home & Kitchen"), ("books", "Books"), ("sports", "Sports") };
            foreach (var (slug, name) in cats)
                await conn.ExecuteAsync("INSERT INTO categories(slug,name) VALUES(@slug,@name) ON CONFLICT DO NOTHING", new { slug, name });

            var catIds = (await conn.QueryAsync<(int id, string slug)>("SELECT id, slug FROM categories")).ToDictionary(x => x.slug, x => x.id);
            var rnd = new Random(42);
            foreach (var (slug, catId) in catIds)
                for (var i = 1; i <= 250; i++)
                    await conn.ExecuteAsync(
                        "INSERT INTO products(sku,name,category_id,price,stock) VALUES(@sku,@name,@c,@p,@s) ON CONFLICT DO NOTHING",
                        new { sku = $"{slug}-{i:000}", name = $"{slug} product {i}", c = catId, p = 10 + rnd.Next(4000) / 10m, s = rnd.Next(500) });
        }
    }
}
