param([ValidateSet('Off','Memory','Redis')] [string]$Mode = 'Off')
# Run from the repository root in a dedicated shell after a Release build.
. .\local.ps1 Admin
$catalog = 'OrderFlowPerf_' + [guid]::NewGuid().ToString('N')
$builder['Initial Catalog'] = $catalog
$env:ConnectionStrings__Orders = $builder.ConnectionString
$env:Logging__LogLevel__Default = 'Warning'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ProductCache__Mode = $Mode
$env:ProductCache__TtlSeconds = '60'
$env:ASPNETCORE_URLS = 'http://127.0.0.1:5276'
if ([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port -contains 5276) {
    throw 'Stop the existing API on port 5276 first.'
}
dotnet ef database update --project src/OrderFlow.Infrastructure --startup-project src/OrderFlow.Api --configuration Release --no-build
if ($LASTEXITCODE) { throw 'Migration failed.' }
$connection = [System.Data.SqlClient.SqlConnection]::new($builder.ConnectionString)
try {
    $connection.Open()
    $command = $connection.CreateCommand()
    $command.CommandText = 'CREATE USER OrderFlowOrdersApp FOR LOGIN OrderFlowOrdersApp;
        GRANT SELECT, INSERT, UPDATE ON dbo.Products TO OrderFlowOrdersApp;
        GRANT SELECT, INSERT, UPDATE ON dbo.Orders TO OrderFlowOrdersApp;
        GRANT SELECT, INSERT, UPDATE ON dbo.OrderItems TO OrderFlowOrdersApp;'
    $null = $command.ExecuteNonQuery()
} finally { $connection.Dispose() }
. .\local.ps1 Order
# Never consume development payment results in the isolated benchmark catalog.
$env:Rabbit__Enabled = 'false'
$env:Kafka__BootstrapServers = $null
$builder['Initial Catalog'] = $catalog
$env:ConnectionStrings__Orders = $builder.ConnectionString
$server = Start-Process dotnet -ArgumentList 'OrderFlow.Api.dll' -WorkingDirectory src/OrderFlow.Api/bin/Release/net10.0 -WindowStyle Hidden -PassThru -RedirectStandardOutput "src/OrderFlow.Api/obj/perf-$Mode.log" -RedirectStandardError "src/OrderFlow.Api/obj/perf-$Mode.err"
try {
    Start-Sleep -Seconds 3
    if ($server.HasExited) { throw 'API startup failed.' }
    if ((Invoke-RestMethod http://127.0.0.1:5276/api/products).Count -ne 0) { throw 'Expected empty catalog.' }
    Write-Output "Mode $Mode"
    dotnet run --file perf/Baseline.cs -c Release
    if ($LASTEXITCODE) { throw 'Benchmark failed.' }
    if (Select-String -Quiet -Path "src/OrderFlow.Api/obj/perf-$Mode.log" -Pattern 'Redis .*unavailable|Redis invalidation failed') {
        throw 'Redis fallback occurred. Discard this run.'
    }
} finally {
    if (!$server.HasExited) { Stop-Process -InputObject $server }
}
