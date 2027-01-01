# OrderFlow

Stage 5 separates ordering and payments into two independently deployable .NET 10 services. Order Service retains the public API, products, inventory, orders and Redis cache. Payment Service owns charge attempts and communicates with the local payment simulator. See [service boundaries and recovery](docs/stage-5.md).

## Local setup

Use PowerShell 7, the SDK pinned by global.json and Docker Desktop with Linux containers. Run from the repository root. Starting SQL Server accepts the Developer edition license terms. This setup is for a trusted local machine only.

```powershell
dotnet tool restore
dotnet build OrderFlow.slnx
pwsh -File setup.ps1
docker compose --profile apps up -d --build --no-deps orders payments simulator
```

Setup generates local secrets in ignored `.env`, starts SQL Server and Redis, migrates the two new databases and provisions separate runtime logins. Keep the file with the SQL volume. Never commit it or publish expanded Compose configuration. The legacy OrderFlow database and its payment history remain separate. Stage 5 starts empty. Do not point either new migration set at the old database.

Open [OpenAPI](http://127.0.0.1:5276/openapi/v1.json) or run [the HTTP examples](src/OrderFlow.Api/OrderFlow.Api.http). Only the Order Service application port is published. Stop the application containers with `docker compose --profile apps stop orders payments simulator`. Use `docker compose stop sql redis` when finished with local infrastructure.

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

## Public API

| Method | Path | Behavior |
|---|---|---|
| POST, GET | /api/products | Create or list products |
| GET, PUT | /api/products/{id} | Read or replace, including absolute stock |
| POST, GET | /api/orders | Reserve stock and create a pending order, or list orders |
| GET | /api/orders/{id} | Read items and total |
| POST, GET | /api/orders/{id}/payments | Request payment or list confirmed attempts |

Use 1–100 distinct products and positive quantities. Prices have at most two decimal places. Product PUT requires the latest base64 version. Missing versions return 400, stale versions 409. Refresh before retrying. Payment amounts use order item price snapshots. Both `{"outcome":"failure"}` and `{"outcome":"success"}` return 201 when confirmed. A decline retains reserved stock. After an uncertain response, compare the order and payment history, then replay the original POST if still pending. See [failure scenarios](docs/stage-5.md).

## Verification

With SQL and Redis running, use a dedicated test terminal. Tests create and drop isolated pairs of databases and run real HTTP hosts on ephemeral ports. No running application containers are needed.

```powershell
. .\local.ps1 Admin
dotnet test OrderFlow.slnx -c Release
```

## Earlier stages

- [Transactional inventory](docs/stage-1.md) and [layered architecture](docs/stage-2.md)
- [Product cache](docs/stage-3.md) and [benchmark procedure](perf/README.md)
- [Provider resilience](docs/stage-4.md)

Earlier guides describe their respective versions. Use this README for current startup and database commands.
