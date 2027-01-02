# Stage 11 — Single-host scaling lab

```text
k6 / localhost:15276 -> YARP :8080 -> Order x1..3 -> Orders SQL + Redis
                                         | HTTP via YARP :8081 -> Payment x1..3 -> Payments SQL + simulator
                                         +-- Outbox -> RabbitMQ -> Inbox (both directions)
Both SQL outboxes -> Kafka (3 partitions) -> one file-backed Analytics worker
Lab metrics -> Stage 10 Prometheus -> Grafana /d/of-scaling
```

## Reproduce

Use PowerShell 7 at the repository root after the normal setup and Stage 10 observability stack are running. Keep the ignored .env and obj/s11-id until cleanup. Use one lab at a time. The lab shares the existing Docker network, SQL engine, Redis, Kafka and telemetry infrastructure. It uses separate generated SQL catalogs and restricted logins, database-scoped cache keys, a dedicated topic/group, simulator and RabbitMQ. No public port is mapped for the internal payment listener. Management is on loopback port 25672. Local development only.

```powershell
dotnet build -c Release
./scale/build.ps1
. ./scale/lab.ps1
Initialize-ScaleLab
Set-ScaleLab -Orders 2 -Payments 2 -Policy RoundRobin
# Optional second shell during benchmarks, stop before cleanup
# pwsh -File scale/sql-samples.ps1
./scale/run.ps1
./scale/failure.ps1
./scale/integrity.ps1
# Remove only the temporary lab including its databases and result ledgers
./scale/cleanup.ps1
```

The build copies portable Release publish output into the .NET 10 runtime image. Docker needs no SDK restore. For individual comparisons use `./scale/run.ps1 -Cases baseline,two,three`. Results and diagnostic logs are under tests/OrderFlow.Tests/obj. Start with fresh lab data for the full suite. Failure tests expect seeded data. Leave Analytics and the simulator running throughout the suite to preserve their container-local files. Redis keys expire naturally. The generated lab secrets remain in ignored .env for reuse.

## Routing and limits

The lab starts only the selected fixed DNS destinations. The default is RoundRobin. LeastRequests considers in-flight requests, so equal-duration local calls can give many ties. The X-Replica diagnostic header identifies the Order destination. Readiness probes run every 2 s with a 1 s timeout and two consecutive failures. Passive transport checks use a five-second window, minimum three observations and a 50% threshold, with reactivation after five seconds. HealthyAndUnknown excludes unhealthy targets even when all fail. Requests during detection can fail. The proxy does not replay POSTs.

The optional token bucket covers all public API routes in one process. It replenishes the full budget every second with no queue and returns 429 plus Retry-After in seconds. Health and internal payment traffic are excluded. A 16-token budget stays 16 across three downstream replicas. Three independent limiters could admit 48 initially. GatewayTests exercises two separate instances with independent budgets. Multiple gateways would need coordinated quotas for a fleet-wide ceiling. Fixed windows allow boundary bursts, sliding windows smooth them at additional bookkeeping cost, concurrency limits bound in-flight work without setting an arrival rate. Token buckets allow short bursts with explicit refill. The deliberately small shared limit can starve checkout and is off by default.

## Measurement

The bounded k6 container has one CPU and 192 MiB. Each case warms up for 8 s. Twelve seed products are outside request metrics. Each VU reads its own product five times, reserves one unit, submits an async payment and polls every 150 ms for up to 12 s. A 429 pauses that VU. A rejected submission can leave a reserved unpaid order. RPS includes polls and rejections through the last measured response. Paid/s counts observed completions. Payment latency includes polling. A closed loop reduces offered traffic when responses slow down.

Base limits per Order and Payment container are 0.5 CPU and 256 MiB, large uses 1 CPU and 384 MiB. SQL pool cap is 40 per service process. Default is one of each, Redis, 300 ms idle polling and no quota. Load uses four VUs for 20 s. Smoke uses one for 8 s. Stress ramps to ten over 35 s, spike reaches twelve during 21 s, soak uses two for 120 s. These short single runs include JIT, changing database size, shared disk, Docker networking and scheduling noise. SQL, k6 and all dependencies contend on the same machine with a Docker memory budget of about 7.56 GiB. These are local comparisons only.

## Recorded runs

All latency columns use milliseconds. Errors include throttling. No 503 occurred in these profiles. RPS includes rejected traffic. The 16-token case produced only one observed completion, so its payment percentile is not representative.

| Case | RPS | P50 | P95 | P99 | Error % | 429 % | 503 % | Paid/accepted | Paid/s | Pay P95 | Order 1/2/3 |
|---|---|---|---|---|---|---|---|---|---|---|---|
| baseline | 70.313 | 3.173 | 77.653 | 98.438 | 0 | 0 | 0 | 150/150 | 7.254 | 787.55 | 1454/0/0 |
| two | 77.338 | 3.46 | 70.265 | 95.392 | 0 | 0 | 0 | 167/167 | 8.269 | 667.3 | 781/781/0 |
| three | 80.167 | 3.447 | 49.725 | 87.327 | 0 | 0 | 0 | 174/174 | 8.521 | 637.05 | 546/546/545 |
| pay2 | 84.974 | 3.196 | 18.636 | 32.831 | 0 | 0 | 0 | 181/181 | 8.885 | 633 | 865/866/0 |
| pay3 | 91.464 | 3.016 | 17.242 | 29.097 | 0 | 0 | 0 | 197/197 | 9.782 | 634.4 | 921/921/0 |
| least | 86.079 | 2.972 | 19.159 | 28.176 | 0 | 0 | 0 | 180/180 | 8.972 | 624.05 | 482/1245/0 |
| off | 73.1 | 2.468 | 50.549 | 87.324 | 0 | 0 | 0 | 149/149 | 7.404 | 776 | 1471/0/0 |
| limit | 20.297 | 1.27 | 5.294 | 18.625 | 18.509 | 18.509 | 0 | 1/1 | 0.052 | 315 | 317/0/0 |
| large | 85.448 | 2.173 | 11.71 | 19.104 | 0 | 0 | 0 | 176/176 | 8.738 | 626 | 1721/0/0 |
| fast | 77.389 | 3.2 | 90.567 | 101.111 | 0 | 0 | 0 | 177/177 | 8.708 | 590.2 | 1573/0/0 |
| smoke | 18.218 | 2.557 | 11.649 | 19.703 | 0 | 0 | 0 | 14/14 | 1.723 | 633.75 | 148/0/0 |
| stress | 120.619 | 2.389 | 24.152 | 72.736 | 0 | 0 | 0 | 445/445 | 12.567 | 628.8 | 2136/2135/0 |
| spike | 134.716 | 2.833 | 76.59 | 99.936 | 0 | 0 | 0 | 303/303 | 14.247 | 644.8 | 1433/1432/0 |
| soak | 47.569 | 2.67 | 12.601 | 20.444 | 0 | 0 | 0 | 615/615 | 5.105 | 632.3 | 2865/2866/0 |

Prometheus samples cover startup of the measured k6 process through six seconds after exit. CPU is summed mean cores for instrumented lab processes. MiB, pooled connections, lag and pending outbox rows sum per-series maxima which may occur at different times. Cache counters are sampled deltas. Rabbit is the maximum total queue depth seen by management polls every two seconds. Short peaks can be missed. SQL is the execution-weighted mean from both Query Stores using three-second samples within each interval, including background work. Dashes indicate insufficient samples. Trace histograms only represent sampled SQL spans.

| Case | CPU | MiB | Pool | SQL ms | Hit/miss | Rabbit | Lag | Outbox |
|---|---|---|---|---|---|---|---|---|
| baseline | 0.495 | 537.082 | 9 | — | 552/138 | 2 | 1 | 10 |
| two | 0.667 | 764.453 | 14 | — | 668/167 | 1 | 0 | 13 |
| three | 0.714 | 987.008 | 19 | 1.373 | 676/168 | 2 | 2 | 27 |
| pay2 | 0.724 | 965.961 | 17 | 0.998 | 724/181 | 1 | 0 | 27 |
| pay3 | 0.721 | 1166.367 | 20 | 1.635 | 748/191 | 0 | 0 | 28 |
| least | 0.484 | 759.953 | 12 | 1.196 | 716/178 | 0 | 1 | 21 |
| off | 0.391 | 526.363 | 9 | 0.514 | 0/0 | 1 | 0 | 11 |
| limit | 0.064 | 538.176 | 8 | 1.635 | 294/2 | 0 | 0 | 0 |
| large | 0.441 | 559.059 | 8 | 0.61 | 672/168 | 1 | 1 | 15 |
| fast | 0.602 | 545.773 | 11 | 0.841 | 676/169 | 2 | 1 | 64 |
| smoke | 0.081 | 547.672 | 10 | 0.35 | 56/14 | 0 | 0 | 1 |
| stress | 0.923 | 990.637 | 19 | 1.275 | 1776/444 | 1 | 1 | 58 |
| spike | 0.894 | 1002.02 | 23 | 0.498 | 1206/302 | 4 | 1 | 41 |
| soak | 0.323 | 988.031 | 22 | 0.622 | 2452/613 | 1 | 2 | 20 |

The two and three cases increase only Order count. pay2 and pay3 keep two Orders and increase Payment count. least changes only the policy relative to two. off disables Redis, limit sets 16 tokens, fast reduces idle delay to 50 ms. Stress, spike and soak use two of each. Spike and soak were repeated after wall-clock discontinuities invalidated their first intervals. The table uses only the uninterrupted runs. The final gateway additionally validates Host and rewrites absolute Location on created resources. Failure and integrity checks use that build.

### Interpretation

- Adding a second Order increased paid/s from 7.25 to 8.27. A third reached 8.52 for another process and pool. LeastRequests achieved 8.97 with two, but a single run cannot establish a stable winner. With two Orders, increasing Payments from one to three reached 9.78 at higher memory cost. Larger per-process limits reached 8.74 with only one of each.
- The first actionable constraint was waiting for outbox polling across the two Rabbit hops. Reducing idle time cut payment P95 from 788 to 590 ms and raised paid/s by 20%. More SQL polls, higher CPU, larger sampled backlog and worse HTTP P95 make 50 ms an experiment, not a universal default. The polling client adds up to another observation interval. Removing cache did not slow this mixed workload measurably. Each reservation invalidates the hot key.
- Grafana's six lab panels returned data via the provisioned datasource. Pool and broker samples did not indicate sustained saturation. Cgroup throttling and local network cost were not isolated. Shared SQL, storage, Docker networking and a single gateway prevent extrapolation. No long-term leak or capacity conclusion follows from a two-minute soak.

## Failure and integrity evidence

- During a 100 s, three-VU test, stopping Order 1 left all eight post-detection reads on Order 2. Order 1 reappeared 9.7 s after start. Stopping Payment 1 left one request consumer and five successful payment history reads. Two consumers returned in 8.1 s. Prefetch one bounds unacknowledged work per consumer. Slow handlers shift pressure to queues and durable outboxes.
- With RabbitMQ down the probe returned 202 and three payment requests were pending. The probe was paid 7.1 s after restart. The Order backlog drained. Among 5,187 HTTP calls, 0.251% missed their expected status, with no 429 or 503. k6 observed 505 of 508 accepted payments before its polling deadlines. No automatic retry of a failed client write is assumed.
- Across the lab including warm-ups and interrupted runs, SQL showed 4,557 orders, 4,556 paid and one with no payment request. The final audit found no pending keys, duplicate charges, amount or stock mismatches, missing request/result inbox records, outstanding leases or unpublished rows. The lab-only audit uses admin access across the isolated catalogs. Runtime services retain separate logins.
- Eight concurrent reservations for one unit returned one 201 and seven 409s. Both readers saw stock drop from one to zero. Eight async submissions returned one 202 and seven 409s. Two replays produced two duplicate counts. A separate ten-request burst at one token with two Orders returned one 200 and nine 429 responses with Retry-After of one second.
- One Kafka group member owned partitions 0, 1 and 2. The worker ledger contained 13,669 files matching the Kafka outbox row count. Replicating local ledgers would split deduplication state. Order and Payment replicas can restart without local business data. Redis, SQL Server, RabbitMQ, Kafka, the simulator, Analytics and YARP are single points of failure or degradation. This is single-host recovery, without multi-node HA or exactly-once delivery.
