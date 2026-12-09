# High-Performance REST API with Advanced Caching
**High-Performance REST API with Advanced Caching** · Category: Backend

## Project overview
Read-heavy product-catalog API designed for very high request rates. The read path is served through three cache layers before PostgreSQL is touched, and every layer's hit/miss counters are exposed on `/metrics` so the effect is measurable, not asserted.

## Caching layers
- **L1 — in-process memory (`IMemoryCache`, 60s):** sub-millisecond reads for hot keys.
- **L2 — Redis (`IDistributedCache`, 5 min, cache-aside):** shared across replicas; writes invalidate both layers immediately.
- **L3 — HTTP (`ETag` + `Cache-Control`):** repeat clients get `304 Not Modified` instead of a body.

## Highlights
- Multi-layer caching: IMemoryCache + Redis + HTTP
- Nginx load balancing across two API replicas (docker-compose)
- Background jobs with Hangfire (cache warmer every 5 min, stats rollup every minute) and its dashboard at `/hangfire`
- Dapper + PostgreSQL, fixed-window rate limiting (600 req/min/IP), gzip/br response compression
- Gateway-first startup: the process binds the port before database migrations/seed run, so host health checks pass during slow starts

## Role
Backend Developer: design and build backend services and APIs, manage databases and caching, implement authentication and security, and perform performance tuning.

## Technologies used
ASP.NET Core, Dapper, Redis, PostgreSQL, Nginx, Docker, Hangfire

## Run locally (full architecture)
```
docker compose up --build
# nginx load balancer on http://localhost:8080 -> two API replicas, PostgreSQL, Redis
```

## Run the all-in-one image
```
docker run -p 8080:8080 \
  -e DB_URL="Host=...;Database=highperf;Username=...;SSL Mode=Require" \
  -e DB_PASSWORD="..." \
  -e REDIS_URL="host:port,password=...,ssl=True" \
  ghcr.io/anas379110/highperf-caching-api:latest
```
`DB_PASSWORD` is a separate env var on purpose: it is appended to the connection string at startup so the secret never sits inside config values.

## Endpoints
- `GET /api/products?page=1&pageSize=20&category=electronics` — cached list (L1 60s / L2 5min / HTTP 30s)
- `GET /api/products/{id}` — cached single item with ETag (304 on repeat)
- `GET /api/categories`
- `POST /api/products`, `PUT /api/products/{id}/price` — writes invalidate affected cache keys immediately
- `GET /health` — liveness + database check (503 when DB down)
- `GET /metrics` — request counts, average latency, per-layer cache hits/misses/invalidations
- `/hangfire` — background jobs dashboard

## Live
Production instance on Render (free tier): https://rest-cache-api.onrender.com
  (service name chosen as a neutral, short hostname for maximum network reachability)
- Health: https://rest-cache-api.onrender.com/health
- Metrics: https://rest-cache-api.onrender.com/metrics
- Jobs dashboard: https://rest-cache-api.onrender.com/hangfire
- Data: shared Neon PostgreSQL (us-east-2), shared Upstash Redis as L2 (`hpapi:` key prefix)

## Performance
Measured against the live Render instance (December 9, 2026). Latency is end-to-end from an external client, so it includes internet round-trip to Render's Ohio region; the cache-layer comparison is the meaningful part.

| Path | Samples | Avg | p95 | Min |
|---|---|---|---|---|
| L1 cache hit (`GET /api/products`) | 15 | 186 ms | 284 ms | 124 ms |
| Cache miss down to PostgreSQL | 3 | 336 ms | 338 ms | 331 ms |

Cached reads were ~1.8x faster than database reads in this run. A full load test from a client in the same region is planned; figures will be updated when measured.

## CI/CD
GitHub Actions: build + tests on every push (`ci.yml`), Docker image published to `ghcr.io/anas379110/highperf-caching-api` on main (`publish-image.yml`).

Details in [TECHSTACK.md](./TECHSTACK.md), [ARCHITECTURE.md](./ARCHITECTURE.md), [DECISIONS.md](./DECISIONS.md).
