# OrderFlow

Stage 11 adds an isolated [YARP scaling lab, k6 benchmarks and failover checks](docs/stage-11.md). The normal API remains on port 5276.

Stage 10 adds [local observability, health checks and a live trace lab](docs/stage-10.md). Stage 9 organizes the public API into [MediatR commands and queries](docs/stage-9.md). Stage 8 adds [durable delivery, reconciliation and cancellation](docs/stage-8.md). Stage 7 adds [Kafka analytics and replay](docs/stage-7.md). Stage 6 provides [asynchronous RabbitMQ payments](docs/stage-6.md) alongside the synchronous HTTP path between two independently deployable .NET 10 services. Order Service retains the public API, products, inventory, orders and Redis cache. Payment Service owns charge attempts and communicates with the local payment simulator. See [service boundaries and recovery](docs/stage-5.md).

## Local setup

Use PowerShell 7, the SDK pinned by global.json and Docker Desktop with Linux containers. Run from the repository root. Starting SQL Server accepts the Developer edition license terms. This setup is for a trusted local machine only.

```powershell
dotnet tool restore
dotnet build OrderFlow.slnx
pwsh -File setup.ps1
docker compose --profile apps up -d --build --no-deps orders payments simulator analytics
```

Setup generates local secrets in ignored `.env`, starts SQL Server, Redis, RabbitMQ, Kafka and its read-only UI, migrates the two service databases and provisions separate runtime logins. Keep the file with the SQL and RabbitMQ volumes. Never commit it or publish expanded Compose configuration. The legacy OrderFlow database and its payment history remain separate. Stage 10 retains the Stage 5 databases. Do not point either new migration set at the old database.

Open [OpenAPI](http://127.0.0.1:5276/openapi/v1.json) or run [the HTTP examples](src/OrderFlow.Api/OrderFlow.Api.http). Only the Order Service application port is published. Stop the application containers with `docker compose --profile apps stop orders payments simulator analytics`. Use `docker compose stop sql redis rabbitmq kafka-ui kafka` when finished with local infrastructure.

Inspect events in [Kafbat UI](http://127.0.0.1:18080). To keep Payment stopped, omit payments from the startup command. Run the worker separately with `dotnet run --project src/OrderFlow.Analytics` using a fresh group when switching state directories.

### Run with dotnet instead

After setup, stop the application containers. Run each block in its own terminal. Do not start runtime services from an Admin shell.

```powershell
. .\local.ps1 Order
dotnet run --project src/OrderFlow.Api --launch-profile http
```

```powershell
. .\local.ps1 Payment
dotnet run --project src/OrderFlow.Payments
```

```powershell
dotnet run --project tools/OrderFlow.PaymentSimulator --no-launch-profile
```

The local endpoints use ports 5276, 5288 and 5287 respectively. SQL listens on 14335 and Redis on 16379, both on loopback. Local development trusts the SQL server certificate. Redis and the public API have no user authentication. The internal payment endpoint requires the generated service token. Never send card credentials.

[RabbitMQ Management](http://127.0.0.1:15672/) uses the local orderflow account and RABBIT_PASSWORD from the ignored .env file. AMQP listens on loopback port 15673. Run setup.ps1 when upgrading from Stage 5 to generate the new secret before using Compose.

## Public API

| Method | Path | Behavior |
|---|---|---|
| POST, GET | /api/products | Create or list products |
| GET, PUT | /api/products/{id} | Read or replace, including absolute stock |
| POST, GET | /api/orders | Reserve stock and create a pending order, or list orders |
| GET | /api/orders/{id} | Read items and total |
| POST, GET | /api/orders/{id}/payments | Request payment or list confirmed attempts |
| POST | /api/orders/{id}/cancel | Restore reserved stock once. Paid and unresolved attempts return 409. |
| POST | /api/orders/{id}/payments/async | Same body, 202 after durable SQL acceptance, including during broker outages. Poll order and history for the result. |

Use 1–100 distinct products and positive quantities. Prices have at most two decimal places. Product PUT requires the latest base64 version. Missing versions return 400, stale versions 409. Refresh before retrying. Payment amounts use order item price snapshots. On the synchronous path both `{"outcome":"failure"}` and `{"outcome":"success"}` return 201 when confirmed. A decline retains reserved stock. After an uncertain response, compare the order and payment history, while the Order Service retries the pending key automatically. A new POST after a terminal decline starts a new attempt.

### Local observability

Run `docker compose --profile observability up -d --no-deps seq jaeger prometheus grafana` after setup for the single-user lab. Starting Seq accepts its EULA. See [access and first sign-in](docs/stage-10.md) before starting. The application continues to serve requests without this profile. Check [liveness](http://127.0.0.1:5276/health/live) and [SQL readiness](http://127.0.0.1:5276/health/ready).

## Verification

With SQL, Redis, RabbitMQ and Kafka running, use a dedicated test terminal. Tests create and drop isolated pairs of databases and run real HTTP hosts on ephemeral ports. No running application containers are needed.

```powershell
. .\local.ps1 Admin
dotnet test OrderFlow.slnx -c Release
```

Run `pwsh -File tests/broker-restart.ps1` and `pwsh -File tests/kafka-restart.ps1` in separate processes after a Release build for isolated broker restart tests. See [Stage 8](docs/stage-8.md) for current guarantees.

## Earlier stages

- [Transactional inventory](docs/stage-1.md) and [layered architecture](docs/stage-2.md)
- [Product cache](docs/stage-3.md) and [benchmark procedure](perf/README.md)
- [Provider resilience](docs/stage-4.md)

Earlier guides describe their respective versions. Use this README for current startup and database commands.
