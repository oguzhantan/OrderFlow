# Stage 6 — Asynchronous payments

Order and Payment keep their own SQL databases. The public POST /api/orders/{id}/payments still calls Payment Service over HTTP. POST /api/orders/{id}/payments/async accepts the same outcome and returns 202 with orderId, paymentKey and a Location for confirmed history after RabbitMQ confirms routing. This says nothing about approval. Poll GET /api/orders/{id} and GET /api/orders/{id}/payments. History still requires Payment Service over HTTP.

```mermaid
sequenceDiagram
    participant O as Order Service
    participant B as RabbitMQ
    participant P as Payment Service
    participant S as Simulator
    O->>O: Commit order key and scenario
    O->>B: PaymentRequested
    B-->>O: Publisher confirm, return 202
    B->>P: Deliver request
    P->>P: Reserve or replay unique key
    P->>S: Charge using same key
    S-->>P: Confirmed decision
    P->>P: Commit receipt
    P->>B: PaymentSucceeded or PaymentFailed
    B-->>P: Publisher confirm
    P->>B: ACK request
    B->>O: Deliver result
    O->>O: Commit matching order transition
    O->>B: ACK result
```

## Topology

All names below use the prefix `orderflow.v1.payments`. All exchanges and queues are durable. The four queues are quorum queues on a single local node. The stable hostname and named volume preserve broker data across container restarts.

| Exchange suffix | Type | Routing key | Queue suffix | Consumer |
|---|---|---|---|---|
| (base) | direct | payment.requested | .requests | PaymentRequestHandler |
| (base) | direct | payment.succeeded, payment.failed | .results | PaymentResultHandler |
| .retry | direct | All three keys | .delay | 2 s TTL, dead-letter back to base preserving the key |
| .dead | fanout | Any | .dlq | Manual investigation |

OrderFlow.Messaging owns the wire records, topology and PaymentBus. Each process uses a long-lived connection, one consumer channel with prefetch one and a separate tracked confirm channel per publication. Messages are persistent and mandatory. A returned unroutable publication fails even if the exchange exists. Explicit manual ACK follows a committed effect, ignored duplicate, or confirmed handoff. Connections are rebuilt after a two-second delay. Creating a channel per publication favors simple concurrency management over peak throughput.

## Failure and recovery

- Delivery is at least once. The same key and SQL order total flow through HTTP and RabbitMQ. A repeated request returns the stored decision or reuses the reservation and provider key. SQL uniqueness protects against competing keys. The order consumer ignores results for a key that is no longer pending and rejects mismatched amounts. Only a confirmed decline produces PaymentFailed. A decline clears the key and keeps stock reserved.
- Each delivery gets a fresh DI scope. The existing provider policy runs inside the payment processor. An unknown provider outcome or transient handler error schedules up to three delayed message retries after the initial delivery. The retry copy must be confirmed before the prior delivery is ACKed. Exhausted attempts, malformed payloads and conflicts are rejected without requeue and routed to the DLQ. Quorum dead-lettering uses at-least-once mode with reject-publish overflow. The broker delivery limit of 10 is separate from the application retry counter.
- If publication of a result or retry cannot be confirmed, the worker closes the consumer channel without ACK. Redelivery can repeat a publication. A crash during a provider call can leave a provider receipt and a pending payment row. Replaying that key retrieves the same receipt. A crash after order commit but before ACK leaves a duplicate that cannot change the completed state.
- **SQL and RabbitMQ do not commit together.** The process can stop after saving the order reservation and before sending PaymentRequested. There is no durable outgoing message or automatic scan in this gap. Conversely, a missing confirm may mean the message was already accepted. Expect 503 or a lost connection. Inspect order and history, then repeat the original outcome on the same pending order. A different scenario gets 409 while the key is reserved. After a confirmed decline a fresh POST can create a new attempt. There is no permanent client-request deduplication.
- On the payment side, redelivery of the original request normally repairs the gap between receipt commit and result publication. If retries stop, inspect the DLQ, payment history and both service logs. Resolve the dependency problem, then resubmit the original outcome via HTTP or the async route for the still-reserved order. Avoid blind replay of a stale decline. A dead letter is not proof of declined payment. A pending order can require manual recovery indefinitely.

## Local lab

Follow the [README](../README.md) setup instructions. Open [Management](http://127.0.0.1:15672/). Keep the generated account secret private. For this local lab the same privileged RabbitMQ user runs both services and the UI. Broker publishers are trusted. Anyone with those credentials can inject messages. Keep the ports local, do not share credentials, and use separate identities, ACLs and encrypted transports before deployment outside the lab. Single-node quorum queues do not tolerate losing the node's storage.

1. Stop only Payments with `docker compose --profile apps stop payments`. Submit the async example from the HTTP file. Observe a ready request and a pending order. Start Payments with `docker compose --profile apps start payments`, then poll both GETs.
2. Use a fresh order with outcome outage. The first three provider calls simulate 503. Watch the delay queue before the next delivery obtains the confirmed receipt. Stop the simulator for an extended outage to see the DLQ. Restart the simulator and reconcile using the same order and outcome.
3. Run `dotnet test -c Release --filter FullyQualifiedName~MessagingTests` after sourcing local.ps1 Admin. Tests use unique broker prefixes and disposable SQL catalogs. One test kills its own child Payment process after the simulator receipt appears. A second closes an unacknowledged channel after SQL commit and checks the redelivery flag. Other tests cover lost bindings, duplicates, delayed retry, stale results, DLQ and an unreachable endpoint.
4. Run `pwsh -File tests/broker-restart.ps1` from the repository root. It starts a temporary broker with a random loopback port, runs the publisher restart test with an extra stop_app / start_app cycle and stops only the disposable container. The original confirmed request must complete after recovery.

The public API does not change transport automatically. HTTP remains available during broker downtime. Redis is still confined to product snapshots. There is no Kafka, Saga or transactional outbox in this stage.
