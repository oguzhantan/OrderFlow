# Stage 3 local comparison

Measured on 2027-01-01 UTC. Windows 10.0.26300, .NET 10.0.16 Release, 24 logical CPUs, loopback HTTP Kestrel, Docker Desktop SQL Server 2022 Developer and Redis 7.4.12. Stage 2 ran before Redis was added. All Stage 3 modes used the same build with both services running. Each run used a fresh SQL catalog, a new API process, warning logging and the [same client](Baseline.cs). Stage 3 TTL was 60 seconds.

Two concurrent clients, 20 products, 40 warm-up and 400 measured requests per operation. GET by ID ran before POST orders. The read set fits in cache and warm-up visits every key. Orders consume one unit and invalidate one key each. All times are milliseconds. One pass per mode. No measured errors.

| Start UTC | Version / mode | Operation | Mean | P50 | P95 | P99 | req/s | Error % |
|---|---|---|---:|---:|---:|---:|---:|---:|
| 09:59:25 | Stage 2 (90ba014) | GET | 2.039 | 1.946 | 2.494 | 3.052 | 978.30 | 0.00 |
| 09:59:25 | Stage 2 (90ba014) | POST | 6.263 | 6.186 | 7.149 | 8.743 | 319.30 | 0.00 |
| 10:02:42 | Stage 3 Off | GET | 2.297 | 2.212 | 2.883 | 4.523 | 868.82 | 0.00 |
| 10:02:42 | Stage 3 Off | POST | 7.294 | 7.030 | 9.500 | 10.554 | 274.16 | 0.00 |
| 10:02:51 | Stage 3 Memory | GET | 0.446 | 0.427 | 0.573 | 0.664 | 4427.89 | 0.00 |
| 10:02:51 | Stage 3 Memory | POST | 6.953 | 6.622 | 8.591 | 12.838 | 287.61 | 0.00 |
| 10:03:01 | Stage 3 Redis | GET | 1.098 | 1.072 | 1.349 | 1.575 | 1811.19 | 0.00 |
| 10:03:01 | Stage 3 Redis | POST | 7.349 | 7.148 | 8.831 | 9.792 | 272.11 | 0.00 |

Against Stage 3 Off, mean GET latency fell 80.6% with Memory and 52.2% with Redis. Memory was fastest on one process. Redis can share entries across processes at the cost of network and serialization work. Redis POST averaged 0.055 ms above Off. The uncached runs also differ materially across versions. Small write differences cannot be attributed to invalidation alone. These short warm-cache samples do not establish capacity, production hit rates or cold-read latency.

[Stage 1 measurements](results.md) provide historical context. [Repeat the procedure](README.md) on the same machine with comparable background load.
