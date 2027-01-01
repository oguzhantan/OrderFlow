# Stage 8 — Distributed consistency

This stage supersedes the publication and manual recovery rules in Stages 5–7. Service ownership, HTTP charging, RabbitMQ routes, Kafka partition keys and the simulator ledger stay intact.

## Order-owned orchestration

Orders already owns stock and serializes payment reservations. Keeping orchestration there lets a single SQL transaction arbitrate cancellation, a new charge and inventory restoration. Choreography would require another way to coordinate these decisions across services. Payment owns provider attempts. Kafka consumers never decide payment state.

```mermaid
stateDiagram-v2
    [*] --> Reserved
    Reserved --> Pending : HTTP or queued charge
    Pending --> Pending : unknown / retry same key
    Pending --> Paid : approved
    Pending --> Declined : definitive rejection
    Declined --> Pending : new explicit attempt
    Declined --> Cancelled : cancel and restore
    Reserved --> Cancelled : cancel and restore
    Cancelled --> Cancelled : repeat without restocking
```

These are logical states on Orders. The public PendingPayment status covers Reserved, Pending and Declined. PendingPaymentKey and PendingScenario identify an open attempt. LastDeclinedKey records the most recent rejection. PaymentQueued marks a durable request for the current attempt. Paid and Cancelled are terminal.

- POST /api/orders/{id}/payments/async returns 202 after reservation and RabbitMQ Outbox insertion commit together. Repeating an open request reuses the durable key. Broker availability and payment success are independent of acceptance.
- The HTTP route still waits for a receipt. Every open attempt becomes eligible for reconciliation after 60 seconds. Order replicas conditionally move ReconcileAt forward for that exact key, then call Payment over HTTP outside the transaction. An existing receipt is returned directly. An unresolved attempt reuses the original provider key. A worker crash leaves an expiring deadline. Older open reservations without a deadline are eligible immediately.
- A delayed Rabbit request and HTTP recovery can overlap. Payment validates immutable inputs, uses a unique key, a filtered unique active-order index, row versions and the simulator's durable idempotency ledger. An uncertain result remains open, including after Rabbit retries reach the DLQ. Reconciliation continues every minute without a terminal timeout. Do not delete the provider ledger.
- POST /api/orders/{id}/cancel accepts no body. An untouched or conclusively declined order can be cancelled. The order row version and product row versions guard a single atomic stock restoration. After commit, invalidate affected product cache entries. Repetition returns the cancelled order. Concurrent writes may return 409. Paid or uncertain orders return 409. A cache eviction failure can leave read-only snapshots stale until TTL.

## Delivery boundaries

Each service migrates its own Inbox and Outbox. An explicit transaction covers the generated order ID, stock and OrderCreated. Other transitions use one EF SaveChanges transaction. Payment stores a reservation before contacting the provider. Finalizing a Rabbit charge writes the final state, request Inbox ID, result Outbox and Kafka fact together. If HTTP already finalized the charge, only the request Inbox and Rabbit result are needed. Orders records result consumption with the matching transition and OrderPaid. Stale result keys cannot release a newer reservation.

Rabbit IDs use attempt key plus routing key. Unique Inbox keys handle races. Successful delivery is acknowledged after commit. Unknown responses follow confirmed delayed retries and dead lettering. Analytics keeps its existing per-event file deduplication and commits Kafka offsets after durable processing.

OutboxPublisher runs separate pumps for RabbitMQ and Kafka. An atomic SQL update leases the oldest unpublished row per destination and order for 30 seconds. A token fences late completions. Publishers wait for mandatory Rabbit publisher confirms or Kafka persistence with all in-sync acknowledgements. Failures retry with capped exponential delay up to 64 seconds. A crash before publication leaves recoverable work. A crash after confirmation can replay the same ID. Delivery is at least once under eventual recovery. Lease expiry can also produce late duplicates. No distributed commit or end-to-end exactly-once guarantee exists.

PublishedAt excludes completed rows from polling. Keep Inbox IDs, published rows and analytics files for this lab. Storage grows without pruning. A poison row blocks later rows for that order and destination. Monitor pending age, attempts and DLQs. Keep topic and exchange names stable across restarts. Single-node brokers and local files still have storage-loss risks. Historical missing events cannot be reconstructed from these migrations.

## Verification

Use README setup before upgrading application containers. Avoid running old writers during migration. Keep the existing volumes. Inspect each database separately with its own runtime account.

```sql
SELECT Destination, Route, Attempts, Due, PublishedAt FROM dbo.Outbox ORDER BY Id DESC;
SELECT MessageId, ProcessedAt FROM dbo.Inbox ORDER BY ProcessedAt DESC;
```

ConsistencyTests kills a child publisher before delivery and during a delayed completion update, races five SQL claimants, advances individual deadlines and checks compensation. MessagingTests covers consumer loss, redelivery and discarded success results. StreamingTests verifies replay and offsets. The two PowerShell fault labs use disposable brokers. The Kafka lab reserves loopback port 29092.
