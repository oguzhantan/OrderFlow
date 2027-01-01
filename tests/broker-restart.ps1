# Run from the repository root in a separate PowerShell process after a Release build.
$ErrorActionPreference = 'Stop'
. .\local.ps1 Admin
$env:ORDERFLOW_TEST_BROKER = [guid]::NewGuid().ToString('N')
$name = 'orderflow-lab-' + $env:ORDERFLOW_TEST_BROKER
$env:RABBITMQ_DEFAULT_USER = 'orderflow'
$env:RABBITMQ_DEFAULT_PASS = [guid]::NewGuid().ToString('N')
$env:Rabbit__Password = $env:RABBITMQ_DEFAULT_PASS
docker run -d --rm --name $name -p 127.0.0.1::5672 -e RABBITMQ_DEFAULT_USER -e RABBITMQ_DEFAULT_PASS rabbitmq:4-management
if ($LASTEXITCODE) { throw 'Failed to create test broker.' }
try {
    $env:Rabbit__Port = (docker port $name 5672/tcp).Split(':')[-1]
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Seconds 2
        docker exec $name rabbitmq-diagnostics -q check_port_connectivity *> $null
        if (!$LASTEXITCODE) { break }
    }
    if ($LASTEXITCODE) { throw 'Test broker failed to start.' }
    dotnet test -c Release --no-build --filter FullyQualifiedName~ConfirmedRequestSurvivesPublisherRestart
    if ($LASTEXITCODE) { throw 'Broker restart test failed.' }
} finally {
    docker stop $name
}
