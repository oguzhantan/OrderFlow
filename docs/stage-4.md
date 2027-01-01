# Stage 4 — Payment reliability

> Historical guide. For Stage 5 use the [two-service setup](stage-5.md). Payment Service now owns the provider adapter, circuit breaker and payment database. The scenario table still applies.

Run `dotnet run --project tools/OrderFlow.PaymentSimulator` from the repository root in its own terminal. Then follow the [API startup instructions](../README.md). Use the existing orders HTTP file with a fresh order for each scenario. The simulator listens on 127.0.0.1:5287. The API accepts a loopback HTTP override via `PaymentProvider__Url`. No payment credentials are involved.

```mermaid
sequenceDiagram
    participant API as PaymentService
    participant SQL as SQL Server
    participant HTTP as PaymentProvider
    participant Sim as Local simulator
    API->>SQL: Load order items and commit pending key + scenario
    API->>HTTP: Key, order ID, snapshot total, scenario
    HTTP->>Sim: POST /charges with Idempotency-Key
    Sim->>Sim: Create or replay local receipt
    Sim-->>HTTP: Receipt or transport error
    HTTP-->>API: Approved, Declined or Unknown
    alt Confirmed
        API->>SQL: Save payment, clear reservation, update status atomically
    else Unknown
        API-->>API: Keep reservation and return 503
    end
```

## Failure lab

POST `/api/orders/{id}/payments` with one outcome. The table assumes a closed circuit and one caller. Simulator request counters are per key and restart with the simulator.

| outcome | Simulator | API |
|---|---|---|
| success | 200 and approved receipt | 201, Paid |
| failure | 200 and declined receipt | 201, unsuccessful attempt, retry allowed |
| permanent | 422 with matching explicit decline | 201, unsuccessful attempt, no HTTP retry |
| transient | First request 503, next approved | 201 after retry |
| slow | Record approval first, delay first three responses by 2 s each | 503 after timeouts, repeat same outcome to replay approval |
| outage | First three requests 503, then recovery | 503, repeat same outcome after recovery |

Use the simulator console to count calls. To see the circuit open, start a fresh API and send outage on two separate orders within 15 seconds. An immediate third request returns 503 without reaching the simulator. Wait over four seconds and repeat the original outcome for a recovery probe. To simulate a longer outage, stop the simulator and restart it with the same working directory and ledger.

## Policy and boundaries

- Infrastructure registers a typed HttpClient with Microsoft.Extensions.Http.Resilience. From outside in, a circuit breaker counts exhausted logical calls (75% failures, minimum two over 15 s, four-second break), then up to two retries with exponential backoff from 100 ms and jitter, then a 750 ms per-attempt timeout. HttpClient caps the whole call at five seconds including response buffering. Retries cover transport failures, policy timeouts, 408, 429 and 5xx. The replayable POST body and header stay fixed. Redirects are disabled.
- A receipt must match key, order ID and SQL-derived amount. Only a confirmed decline or approval becomes a payment. Unrecognized responses, connection failures, exhausted retries and open circuits never imply a successful charge. Unknown responses may not count as transport errors for the breaker.
- SQL rowversion protects the initial reservation and final save. Only the winner of a new reservation may initiate that key. A concurrent caller that sees a committed key can replay it. The simulator serializes receipt creation and rejects changed payloads. The final payment insert, key removal and order update use one SaveChanges call. A filtered SQL index still enforces one approval per order. Neither SQL locks nor an application transaction span HTTP.
- On 503, disconnect, 409 or an interrupted final save, check GET order and payment history. Stop if Paid. A confirmed decline permits a new attempt. With no confirmed result, retry the same POST body. A different outcome during an unresolved attempt gets 409. GET payments lists confirmed attempts only. A lost decline response followed by a new POST can create another declined attempt. Idempotency covers the pending provider operation, not a general client request history.
- Redis is outside payment processing. Product cache fallback remains SQL-only. There is no synthetic payment fallback, background reconciliation or automatic expiration of unresolved keys. Without a caller retry, a pending order can require manual investigation.
- Local receipts live under the simulator working directory in ignored `.payment-ledger/`. Preserve this directory across restarts. Deleting receipts, restoring inconsistent SQL backups or launching providers with different ledgers breaks replay guarantees. The file store models a single local provider and is unsuitable for real payments. Do not downgrade the migration or run older writers with pending operations.

## Verification

With both Compose services healthy and local.ps1 sourced, run `dotnet test --filter FullyQualifiedName~ReliabilityTests`. Tests host the actual simulator on ephemeral loopback ports with isolated SQL databases and ignored receipt files. Inspect PaymentService.PayAsync, PaymentProvider.ChargeAsync and Ledger.GetOrCreate. The mismatched receipt test reads the committed reservation from another SQL connection during the provider call.
