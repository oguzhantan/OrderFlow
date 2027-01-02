# Run alongside run.ps1. Measurements are read from both isolated Query Stores.
param([int]$Minutes=25)
. "$PSScriptRoot/lab.ps1"
$until=(Get-Date).AddMinutes([Math]::Min(40,$Minutes))
$path='tests/OrderFlow.Tests/obj/scale-sql.csv'
while ((Get-Date) -lt $until -and (Test-Path $marker)) {
    [long]$count=0
    [double]$duration=0
    foreach ($service in 'Orders','Payments') {
        $data=Invoke-LabSql "SELECT CONCAT(SUM(count_executions),':',CAST(SUM(avg_duration * count_executions) AS bigint)) FROM sys.query_store_runtime_stats WHERE execution_type = 0" "Scale$env:LAB_ID$service"
        $count+=[long]$data.Split(':')[0]
        $duration+=[double]$data.Split(':')[1]
    }
    "$([DateTimeOffset]::UtcNow.ToUnixTimeSeconds()),$count,$duration" | Add-Content $path
    Start-Sleep -Seconds 3
}
