# Stage 5 — Service boundaries

Previously the API called the simulator and committed a payment and order status together in OrderFlow. The new deployment has two business services and a local test provider.

```mermaid
flowchart LR
    Client --> O[Order Service]
    O --> Orders[(OrderFlowOrders)]
    O --> R[(Redis)]
    O -->|Authenticated HTTP| P[Payment Service]
    P --> Payments[(OrderFlowPayments)]
    P -->|Idempotency-Key| S[Payment Simulator]
```

| Owner | Project | Storage |
|---|---|---|
| Orders | OrderFlow.Api, Application, Domain, Infrastructure | Products, Orders, OrderItems, pending correlation key and scenario |
| Payments | OrderFlow.Payments, standalone Web SDK project | Payment attempts, payload, confirmation and rowversion |
| Local test provider | tools/OrderFlow.PaymentSimulator | Ignored .payment-ledger shared by host and container runs |

Each runtime login has SELECT, INSERT and UPDATE on its own business tables only. No cross-database foreign keys, joins, shared DbContext or project references between services. The same local SQL Server remains a shared failure domain. Run `pwsh -File setup.ps1 -Service Orders` or `pwsh -File setup.ps1 -Service Payments` to apply just that service's migrations. Setup checks the selected login's access to the other catalog and the legacy database. The old migration sources are archived under archive/Stage4. There is no data copy or reconciliation of pre-cutover orders.

## Synchronous flow

1. Order Service reloads the SQL order and snapshots, checks Paid and commits a GUID and scenario under rowversion. A different scenario while unresolved returns 409. Redis is never consulted for payment decisions.
2. PaymentClient sends the key, order ID, server-calculated amount and scenario to POST /internal/payments. The header X-OrderFlow-Key authenticates the calling service. Payment Service trusts this caller for the amount. Only use the local HTTP network in this lab.
3. PaymentProcessor saves a nullable result before calling the simulator. A unique key binds the payload. A filtered unique index on OrderId permits one active attempt, pending or successful. A check constraint makes a confirmed decline release that slot. Competing replicas can call the simulator with the same key. The simulator deduplicates receipts.
4. Payment Service commits a confirmed decision and returns the persisted receipt. Order Service validates the key, order ID and amount, then clears its reservation and updates status in its own commit. No SQL transaction spans a network call. GET /internal/payments/{orderId} returns confirmed history only.

## Faults and recovery

| Fault | Visible behavior | Recovery |
|---|---|---|
| Payment Service offline | Payment requests and history return 503. Orders and inventory remain available. | Restart Payments and repeat the original POST. |
| Provider times out or circuit opens | Unconfirmed attempt, order stays pending, 503. | Retry the same scenario and key after recovery. |
| Payments committed but response lost or order save failed | History can show approval while the order still says PendingPayment. | Replay the same POST. Payments returns the existing receipt without charging again. |
| Order already Paid or competing key | 409 | Reload state before deciding to retry. |
| Redis outage | SQL fallback for product reads | Payment processing is independent of Redis. |

The Order HTTP client has an eight-second timeout and a circuit breaker (75% failures over 30 seconds, minimum eight calls, five-second break). It does not automatically retry POST. Only the provider adapter retries, avoiding multiplied calls. The simulator scenarios and provider policy are in [Stage 4](stage-4.md). The provider breaker now lives per Payment replica.

There is no atomic commit across stores, automatic repair or guaranteed completion. A caller must retry an unresolved order. A repeated confirmed decline can create another declined attempt. Preserve the simulator ledger and restore both SQL databases consistently. Losing one side or changing the authenticated caller's trust boundary requires manual investigation.

## Deployment and checks

The shared Dockerfile publishes only the selected project into each image. Run these commands from the root after setup.

```powershell
docker compose --profile apps up -d --build --no-deps payments
docker compose --profile apps up -d --no-deps --scale payments=2 payments
docker compose --profile apps stop payments
curl.exe http://127.0.0.1:5276/api/orders
docker compose --profile apps start payments
```

The default order port is fixed. To run two Order replicas, set `$env:ORDER_PORT='5276-5277'` and run `docker compose --profile apps up -d --no-deps --scale orders=2 orders`. Inspect bindings with `docker compose --profile apps ps`. Clients choose a port. Compose DNS and pooled connections do not guarantee balanced traffic. Use Redis for shared invalidation. Memory caches remain local to each process. Keep a single simulator with its persistent receipt directory.

Inspect LostResponseAfterCommitReplaysOnDifferentPaymentReplica, OfflinePaymentsLeaveOrderReadableAndCanResume and PaymentReplicasRejectUnauthenticatedAndCompetingKeys in tests/OrderFlow.Tests/ReliabilityTests.cs. They exercise transport interruption, replay on a second host, unavailable history, token enforcement and competing keys. The test host uses administrative credentials only for disposable test catalogs. Runtime isolation is verified separately by setup.ps1.
