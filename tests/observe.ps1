# After a Release build, run from the repo root in a fresh PowerShell process.
$ErrorActionPreference = 'Stop'
. .\local.ps1 Admin
$env:ORDERFLOW_LIVE_TELEMETRY = '1'
$env:ORDERFLOW_REDIS_LAB = [guid]::NewGuid().ToString('N')
$name = 'orderflow-redis-lab-' + $env:ORDERFLOW_REDIS_LAB
docker run -d --name $name -p 127.0.0.1::6379 redis:7.4-alpine
if ($LASTEXITCODE) { throw 'Redis lab startup failed.' }
try {
    $env:ORDERFLOW_REDIS_PORT = (docker port $name 6379/tcp).Split(':')[-1]
    dotnet test -c Release --no-build --filter FullyQualifiedName~TraceJourney
    if ($LASTEXITCODE) { throw 'Journey failed.' }
    $id = Get-Content tests/OrderFlow.Tests/bin/Release/net10.0/journey.txt
    Write-Host "Jaeger http://127.0.0.1:16686/trace/$id"
} finally {
    docker rm -fv $name
}
