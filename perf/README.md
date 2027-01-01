# Local baseline

Use the .NET 10 file-based HttpClient runner to avoid another tool installation. It measures end-to-end client time including JSON serialization and response buffering. Start SQL and restore tools as in the root README. Stop any API on 5276 first. Use a dedicated PowerShell window.

```powershell
. .\local.ps1
$builder['Initial Catalog']='OrderFlowPerf'
$env:ConnectionStrings__OrderFlow=$builder.ConnectionString
$env:Logging__LogLevel__Default='Warning'
dotnet ef database update --project src/OrderFlow.Infrastructure --startup-project src/OrderFlow.Api
dotnet run --project src/OrderFlow.Api -c Release --launch-profile http
```

In another terminal from the repository root, run the following once the API is listening.

```powershell
dotnet run --file perf/Baseline.cs -c Release
```

The runner writes to the API on 127.0.0.1:5276. Verify it is the performance instance. Stop that API with Ctrl+C after measurement and close its shell to discard the database override.

Each run creates 20 active products priced 10 through 29 with 1,000 units each. Two sequential workers run concurrently on disjoint even and odd product positions. First GET by ID, then POST one-unit orders. Each workload uses 40 discarded warm-up requests and 400 timed requests without pauses. Each product loses 22 units including warm-up. No cleanup runs. For a matching empty start use a new unused database name in the first block. Keep the machine idle and use the same SQL image and logging settings.

Percentiles use nearest rank. Throughput includes all measured requests divided by elapsed wall time. Network failures and unexpected status codes count as errors. Investigate any errors before comparing [results](results.md).

## Stage 3 comparison

Start both Compose services. From the root with port 5276 free, run each script in a fresh PowerShell process. Each run creates and retains a new OrderFlowPerf database with a random suffix, sets the TTL to 60 seconds and stops only the API it started. The script checks warning logs for Redis fallback. Allow the services to finish startup first.

```powershell
dotnet build -c Release
pwsh -File perf/compare.ps1 Off
pwsh -File perf/compare.ps1 Memory
pwsh -File perf/compare.ps1 Redis
```

For the Stage 2 reference use the same runner against a Release build of commit 90ba014 in a separate checkout with the script copied over, selecting Off. Compare with the [recorded runs](stage-3.md).
