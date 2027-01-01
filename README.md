# OrderFlow

OrderFlow is a backend engineering lab for studying how orders, inventory and payments behave under contention. Stage 4 runs a .NET 10 Web API with EF Core, SQL Server, Redis and a local HTTP payment simulator.

## Run locally

Use Docker Desktop with Linux containers, the SDK pinned in [global.json](global.json) and PowerShell from the repository root. Starting SQL Server accepts Microsoft's container license terms. Use this configuration only for local development.

```powershell
. .\local.ps1
docker compose up -d --wait
dotnet tool restore
dotnet build OrderFlow.slnx
dotnet ef database update --project src/OrderFlow.Infrastructure --startup-project src/OrderFlow.Api
dotnet run --project src/OrderFlow.Api --launch-profile http
```

For payments, start the local provider in a separate terminal from the repository root with `dotnet run --project tools/OrderFlow.PaymentSimulator`. Keep it running on port 5287. See [Stage 4 reliability](docs/stage-4.md) for timeout, retry, circuit breaker and recovery scenarios. The automated tests start their own simulator.

The script generates a random password in the ignored `.env` on first use and exports the connection string for this shell. Run `. .\local.ps1` in each new shell. Keep the file private and retain it with the named volume. Changing it does not rotate the existing SQL login. SQL listens on loopback port 14335. The local setup uses sa and trusts the development server certificate. Never deploy these settings or expose this unauthenticated API publicly.

Open [OpenAPI JSON](http://localhost:5276/openapi/v1.json) in Development. Run [the HTTP examples](src/OrderFlow.Api/OrderFlow.Api.http) in order. The optional https profile redirects to port 7008 and requires a trusted certificate. Stop Kestrel with Ctrl+C and both services with `docker compose stop`.

## API and persistence

| Method | Route | Behavior |
|---|---|---|
| POST, GET | /api/products | Create or list products |
| GET, PUT | /api/products/{id} | Read or replace a product, including absolute stock |
| POST, GET | /api/orders | Reserve stock and create a pending order, or list orders |
| GET | /api/orders/{id} | Read items and total |
| POST, GET | /api/orders/{id}/payments | Record a simulated attempt or list attempts |

Use 1–100 distinct product IDs per order and positive integer quantities. Prices have two decimal places at most. The API calculates totals from persisted order item prices. Payment accepts `{"outcome":"failure"}` or `{"outcome":"success"}`. Both create a confirmed attempt (201) when the provider responds. Failed payments keep stock reserved and allow retries. Never send payment credentials.

Controllers call application services. Domain entities enforce stock and payment rules. SQL adapters share a request-scoped DbContext. See the [Stage 2 architecture](docs/stage-2.md) for dependencies and transaction boundaries. Payment reserves its idempotency key before HTTP and commits the confirmed result separately. An unknown result returns 503. Check payment history and retry the same outcome. SQL rowversion detects overlapping writes. A filtered unique index allows one successful payment per order. ProblemDetails distinguishes invalid input (400), missing records (404), conflicts (409) and unexpected failures (500). Refresh state before retrying a conflict. Product PUT requires the base64 version from the latest product response. Missing versions return 400 and stale versions return 409. Reload the product and reconcile stock before resubmitting. The API accepts only localhost and loopback Host values by default. Lists are unpaginated at this stage.

## Product cache

GET /api/products/{id} uses Redis by default. The Compose setup includes a disposable, unauthenticated Redis instance bound to loopback port 16379. Use only on a trusted local machine. Set `$env:ProductCache__Mode` to `Memory` or `Off` before startup to compare alternatives. All write decisions and product lists use SQL. See [Stage 3 cache design](docs/stage-3.md) and [Release comparison](perf/stage-3.md).

## Verification

With SQL and Redis running, use a separate PowerShell window.

```powershell
. .\local.ps1
dotnet test OrderFlow.slnx
```

The xUnit suite migrates a fresh local OrderFlowTest database with a unique suffix and drops only that database on teardown. See the [Stage 1 guide](docs/stage-1.md) for debugging and [baseline instructions](perf/README.md) for the isolated Release run and [measurements](perf/results.md).
