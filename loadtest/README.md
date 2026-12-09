# Load test
Measured numbers only. Local full-stack run:
```
docker compose up --build -d
bombardier -c 100 -d 60s http://localhost:8080/api/products?page=1
# then read GET /metrics for per-layer cache hit ratios
```
Results of the first measured run will be recorded here with date, hardware, and command.
