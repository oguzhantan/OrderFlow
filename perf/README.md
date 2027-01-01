# Local baseline

On Stage 5 run setup.ps1 first. Stop application containers and leave SQL and Redis running. The runner provisions a fresh Orders catalog, switches to the restricted Order login and starts only the Order API. It never calls Payments. Follow the commands below.

Each run creates 20 active products priced 10 through 29 with 1,000 units each. Two sequential workers run concurrently on disjoint even and odd product positions. First GET by ID, then POST one-unit orders. Each workload uses 40 discarded warm-up requests and 400 timed requests without pauses. Each product loses 22 units including warm-up. No cleanup runs. Keep the machine idle and use the same SQL image and logging settings.

Percentiles use nearest rank. Throughput includes all measured requests divided by elapsed wall time. Network failures and unexpected status codes count as errors. Investigate any errors before comparing [results](results.md).

## Stage 3 comparison

Start SQL and Redis. From the root with port 5276 free, run each script in a fresh PowerShell process. Each run creates and retains a new OrderFlowPerf database with a random suffix, sets the TTL to 60 seconds and stops only the API it started. The script checks warning logs for Redis fallback. Allow the services to finish startup first.

```powershell
dotnet build -c Release
pwsh -File perf/compare.ps1 Off
pwsh -File perf/compare.ps1 Memory
pwsh -File perf/compare.ps1 Redis
```

For the Stage 2 reference use the original compare.ps1 from commit 6673005 against a Release build of commit 90ba014 in a separate checkout, selecting Off. Compare with the [recorded runs](stage-3.md).
