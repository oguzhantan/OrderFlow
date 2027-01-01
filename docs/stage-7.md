# Stage 7 — Business events

```text
Order Service  <-- HTTP or RabbitMQ --> Payment Service --> Simulator
    | Orders SQL commit                     | Payments SQL commit
    | OrderCreated / OrderPaid              | PaymentSucceeded / PaymentFailed
    +------------------ Kafka --------------+
                         |
                   Analytics Worker --> local files and log totals
```

RabbitMQ handles payment requests and results with the Stage 6 retry and acknowledgement rules. Kafka carries observations only. Neither service consumes Kafka to make business decisions. Unknown charges emit no result. A decline followed by a successful retry can produce both payment outcomes for one order. Reusing a completed payment key returns its receipt without publishing again.

## Reading the stream

Follow the [setup steps](../README.md). Existing containers need rebuilding and recreation to emit new events. Historical rows are not backfilled. Use the HTTP examples to create and pay an order, then inspect [Kafbat](http://127.0.0.1:18080) and run `docker compose --profile apps logs -f analytics`. The UI is read-only. The development broker uses plaintext on loopback port 19092 and kafka:9092 inside Compose.

- setup.ps1 creates orderflow.business.v1 with three partitions, replication factor one and seven-day delete retention. Kafka removes eligible segments asynchronously. Verify settings separately if reusing an existing topic.
- BusinessEvent.cs defines JSON fields EventId, EventType, Timestamp (UTC), CorrelationId (order scope), SchemaVersion (1), OrderId and Amount. Both producers use the invariant decimal OrderId string and Murmur2. Keep the partition count fixed to preserve routing.
- Each partition has its own increasing offsets. Consumers observe append order. Independent producers can race, so OrderPaid can arrive before PaymentSucceeded. No global, cross-topic or SQL commit ordering is implied.
- Stores.cs and PaymentProcessor.cs call EventPublisher.cs after SQL commits. The idempotent producer requests all in-sync acknowledgements and retries internally within a five-second delivery window. A missing bootstrap setting disables publication. Requests do not wait for delivery.

## Restart and replay

AnalyticsWorker.cs uses group orderflow.analytics.v1. EventTotals.cs flushes one file per EventId and renames it before the consumer commits the next offset. Restart with the same volume and group to restore counts and resume. Redelivery after rename is safe for identical IDs and payloads. Invalid records or conflicting IDs stop processing before commit and require investigation. Transient Kafka failures trigger reconnection.

For a separate replay from the earliest retained offsets, run in PowerShell and stop with Ctrl+C after catching up. This follows live traffic too.

```powershell
$group = "replay-$([guid]::NewGuid())"
docker compose --profile apps run --rm --no-deps -e Analytics__GroupId=$group -e Analytics__Directory=/tmp/replay analytics
```

Use one worker per state directory and one instance for these aggregate totals. State grows without pruning. Losing the volume while keeping offsets loses earlier counts. A fresh group can recover only retained events.

## Failure boundaries

SQL commit and Kafka publication are separate. A crash in between, a full 1,000-message queue or an extended outage can lose events. Delivery errors are logged. Producer idempotence covers transport retries within a session. It cannot repair missing events or identify equivalent facts with new IDs. The single KRaft broker has no redundancy. Analytics totals are unsuitable for financial reconciliation.

StreamingTests.cs exercises HTTP outcomes, a closed broker endpoint, duplicate IDs, committed offsets, worker restart and fresh-group replay. MessagingTests.cs checks RabbitMQ delivery against Kafka. Tests use temporary topics and leave the development stream alone.
