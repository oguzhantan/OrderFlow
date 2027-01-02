# Stage 10 — Local observability

## Start and access

Use the [repository setup](../README.md) to generate ignored secrets and migrate both SQL databases. Stop old writers before upgrading. Keep all named volumes. The observability profile is optional. Starting Seq accepts its EULA for this single-user environment.

```powershell
docker compose --profile observability up -d --no-deps seq jaeger prometheus grafana
docker compose --profile apps up -d --no-deps --build simulator payments orders analytics
```

| Component | Local access | Notes |
| --- | --- | --- |
| [Seq](http://127.0.0.1:15341) | admin | Fresh volume uses SEQ_PASSWORD in .env and requires a first-login change. This lab stores the changed password under SEQ_ADMIN_PASSWORD. |
| [Jaeger](http://127.0.0.1:16686) | No login | Choose orders, payments or analytics. API v3 exposes traces by ID. |
| [Prometheus](http://127.0.0.1:19090/alerts) | No login | Inspect rules and PromQL. Metrics retention is two days. |
| [Grafana](http://127.0.0.1:13000) | admin | GRAFANA_PASSWORD in .env. Open the OrderFlow folder. |

Credentials stay on the local machine. Do not publish .env, expanded Compose configuration, Docker inspection output or exported telemetry. Host ports bind to loopback. Ingestion on 15342 (Seq), 14318 (OTLP traces) and 19090 (Prometheus OTLP HTTP) is for trusted local processes only. Stop the tools with `docker compose --profile observability stop seq prometheus grafana jaeger`.

## Signal paths

- OrderFlow.Telemetry configures Serilog.AspNetCore 10.0.0 and Serilog.Sinks.Seq 9.2.0. Application log categories emit JSON to stdout and batch to [Seq 2026.2.17959](https://datalust.co/download) using the free Individual license. The MediatR behaviors own request logging and timing. Infrastructure emits state transitions and delivery results. ServiceName and Environment identify the process. TraceId, SpanId and CorrelationId are added within an activity. CorrelationId uses the trace ID. Use OrderId across independent traces.
- The Rabbit MessageId contains a provider key. Search by the first 24 uppercase hex characters of SHA-256 of its UTF-8 representation. Never paste payment keys into the UI. EventId identifies Kafka facts. Neither value is a metric label.
- OpenTelemetry .NET 1.22.0 sends OTLP HTTP directly to [Jaeger 2.23.0](https://www.jaegertracing.io/) and [Prometheus 3.13.7](https://prometheus.io/docs/guides/opentelemetry/). No collector is required. ASP.NET Core, HttpClient and SqlClient cover HTTP and EF-issued SQL. Manual spans cover MediatR, Redis operations, saga writes, reconciliation, Rabbit deliveries and Kafka processing. Query strings, full URLs and SQL text attributes are removed before export.
- Outbox migrations add nullable TraceParent and TraceState plus SQL EnqueuedAt. Existing rows receive migration time as an age baseline. Each dispatch resumes W3C context and starts a short span. Rabbit retries and Kafka headers carry the current producer context. Consumers start a new child for each delivery. This lab has one causal predecessor per delivery. Links would fit fan-in or a separate trace for delayed replay. Reconciliation starts a fresh trace using OrderId for lookup. A span ends when the attempt finishes, before any wait for a future retry.
- [Grafana OSS 13.0.16](https://grafana.com/grafana/download?edition=oss) provisions the Prometheus datasource and four dashboards from observability/grafana. System Overview shows heartbeat age, CPU, memory and GC. API Performance shows rates, response classes and latency quantiles. Order & Payment Operations shows outcomes, cache, retries and saga states. Messaging & Distributed Consistency shows backlog, age, delivery counts, duplicates and lag.

The local stack uses the free Individual terms for [Seq](https://datalust.co/pricing) and [Grafana OSS under AGPLv3](https://grafana.com/licensing/). [Serilog.AspNetCore](https://github.com/serilog/serilog-aspnetcore), [OpenTelemetry .NET](https://github.com/open-telemetry/opentelemetry-dotnet), [Jaeger](https://github.com/jaegertracing/jaeger) and [Prometheus](https://github.com/prometheus/prometheus) use Apache-2.0. Review terms before shared use or redistribution.

## Health and alert semantics

Both HTTP processes expose /health/live and /health/ready. Each readiness query reads its own Outbox with a two-second budget. Docker runs the app's --probe mode internally. Payment business routes still require the service token. Readiness permits Redis fallback, delayed messaging through SQL and an unavailable payment provider with safe pending attempts. A healthy probe does not guarantee immediate fulfillment.

Edit [alerts.yml](../observability/prometheus/alerts.yml) and restart Prometheus. Rules evaluate every ten seconds. The lab flags 5xx above 5% and p95 above one second for one minute, missing or stale heartbeats, backlog above 20 or age above 45 seconds, and lag above ten for 30 seconds. Rules appear in Prometheus. No external notification channel is configured. Heartbeats reflect exporter availability. A scrape gap or stopped exporter can also trigger a missing-service alert.

## Verification

After the Release build run `pwsh -File tests/observe.ps1`. The test starts three child processes with isolated databases, Rabbit topology, Kafka topic, consumer group and a disposable Redis. It supplies one W3C trace ID for the client journey, checks payment success, interrupts Redis, restarts analytics and exercises decline and compensation. Follow the printed Jaeger link. In Seq filter by CorrelationId and compare the MessageId fingerprints across publisher and consumer. A new run produces a new trace. Jaeger uses volatile storage.

Run the [existing broker labs](../README.md#verification) in separate shells. Set Telemetry__Seq to http://127.0.0.1:15342, Telemetry__Endpoint to http://127.0.0.1:14318/v1/traces and Telemetry__Metrics to http://127.0.0.1:19090/api/v1/otlp/v1/metrics to export their signals. The broker restart test queues a second order during the outage and checks SQL acceptance before restoring the broker. The standard suite includes unavailable exporters, SQL readiness and a provider-independent liveness check.

Runtime counters are process-local. Shared lab services can include test traffic. Group lag is estimated from librdkafka partition statistics. Unknown values and short spikes can be missed. Outbox and saga gauges sample SQL separately from business transactions. Restarting a process resets counters. Telemetry delivery is best effort, independent of durable business delivery. Local retention and resource limits are unsuitable for long-running shared deployments.
