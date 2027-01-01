# Stage 3 — Product caching

```mermaid
flowchart LR
  API --> ProductService
  ProductService -->|GET by ID| Cache[IProductCache]
  Cache --> Memory[MemoryCache]
  Cache --> Redis
  Cache -->|miss or unavailable| Store[ProductStore]
  ProductService -->|list and edits| Store
  Store --> SQL[(SQL Server)]
  API --> OrderService --> OrderStore --> SQL
  ProductService -. after commit .-> Cache
  OrderService -. after reservation .-> Cache
```

The Application project owns the cache contract and immutable ProductSnapshot. Infrastructure selects one singleton backend. Domain and SQL mappings are unchanged. The SQL loader is supplied per call, so the singleton never retains a scoped DbContext.

## Operating modes

Set `$env:ProductCache__Mode` to `Off`, `Memory` or `Redis` before startup. Redis is the local default. Set `$env:ProductCache__TtlSeconds` to an integer from 1 through 3600 (default 60). Restart to change settings. Redis is disposable, limited to 64 MB with LRU eviction and published only on 127.0.0.1:16379. The local instance has no authentication. Use only on a trusted development machine. Override the endpoint with `ConnectionStrings__Redis`.

- Off calls SQL directly. Memory holds up to 4096 entries per API process. Redis shares snapshots across processes using keys scoped by format version, SQL server, database and product ID. Use the same mode, endpoint and TTL on all instances. Switching modes or editing SQL directly can leave an old key until expiration.
- A hit returns a snapshot. A miss loads SQL and caches an existing product for an absolute TTL. Missing products are not cached. To see hits and misses, set `Logging:LogLevel:OrderFlow.Infrastructure.ProductCache` to `Debug` in local configuration and GET the same product twice. Repeat after the TTL or an update.
- 256 striped semaphores bound local lock storage. Requests for the same ID recheck under the gate, including hits. Different IDs can share a stripe. Concurrent cold reads across API processes can still query SQL independently. The tests check 20 local callers with one loader invocation.
- After a successful create, PUT or stock reservation, invalidate each affected ID even if the HTTP caller disconnected. Memory eviction takes the same gate as reads. Redis replaces the key with a unique expiring marker. A conditional transaction publishes only if the original key is unchanged. A normal concurrent invalidation therefore rejects a late fill. The marker costs a write and some storage even on a cold key.
- SQL commits and cache invalidations are separate operations. A racing GET can return an earlier value. Process failure, marker eviction, network loss or other writers can leave stale snapshots. Absolute expiry limits exposure. PUT reloads the SQL row and checks its version. Orders and payments use SQL exclusively, including prices, quantities and payment status.
- A Redis read failure invokes the SQL loader. A failed fill returns its SQL result. A failed invalidation logs a warning and bypasses cache on that process for one TTL. Other instances may still have stale data. Connection setup and timeouts can add latency. The client fails fast on disconnected commands and reconnects independently. No SQL error is converted into a cache hit.

## Scope

The unpaginated list stays on SQL to avoid storing a growing catalog and evicting the whole list on every order. Combining L1 and L2 would require cross-process memory invalidation. Write-through and write-behind would introduce a second write path for authoritative state. Distributed locks and background refresh add coordination without evidence of a cross-instance load problem here.

See [the comparison](../perf/stage-3.md) and [runner instructions](../perf/README.md). Run the cache scenarios with `dotnet test --filter FullyQualifiedName~CacheTests` after starting both containers and sourcing local.ps1. The outage cases use a closed loopback port without stopping the shared Redis service.
