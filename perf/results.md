# Stage 1 local baseline

Release Kestrel over loopback HTTP, warning-level logging, Intel Core i7-14650HX, Docker Desktop SQL Server 2022 Developer, empty OrderFlowPerf database.

SQL image ID `sha256:0ec7739e1c5ec2f57861facbe1f2b74f1d3e147c7c97edf91eeea920c5944d9c`. All latencies in milliseconds.

2026-12-29 10:55:26Z | Microsoft Windows 10.0.26300 | .NET 10.0.16 | 24 logical CPUs

20 products, 2 closed-loop clients, 40 warm-up and 400 measured requests per workload

| Workload | Mean ms | P50 | P95 | P99 | req/s | Error % |
|---|---:|---:|---:|---:|---:|---:|
| GET product by ID | 2.038 | 1.941 | 2.291 | 3.886 | 981.29 | 0.00 |
| POST orders | 6.269 | 6.173 | 6.987 | 8.040 | 319.01 | 0.00 |
