# Run after the load suite, with its seed product and order.
. "$PSScriptRoot/lab.ps1"
$dir='tests/OrderFlow.Tests/obj'
$ordersDb="Scale${env:LAB_ID}Orders"
$h=@{Authorization='Basic '+[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('orderflow:'+$env:LAB_RABBIT_PASSWORD))}
function Get-Consumers {
    (Invoke-RestMethod 'http://127.0.0.1:25672/api/queues/%2F/orderflow.v1.payments.requests' -Headers $h -TimeoutSec 3).consumers
}
function Wait-ScaleCondition([scriptblock]$Condition,[string]$Name) {
    $watch=[Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep 1
        if (& $Condition) {Write-Host "$Name after $($watch.Elapsed.TotalSeconds.ToString('F1')) s";return}
    } while ($watch.Elapsed.TotalSeconds -lt 90)
    throw "Timeout waiting for $Name"
}
function Get-Replicas {
    foreach ($i in 1..8) {
        $r=Invoke-WebRequest "$base/api/products/1" -SkipHttpErrorCheck -TimeoutSec 4
        if ($r.StatusCode -ne 200) { throw "Read failed $($r.StatusCode)" }
        $r.Headers['X-Replica'][0]
    }
}
function Set-LabNode([ValidateSet('s11-o1','s11-p1','s11-rabbit')]$Node,[scriptblock]$Check) {
    try {
        docker @lab stop -t 3 $Node
        if ($LASTEXITCODE) {throw 'Stop failed'}
        Start-Sleep 7
        & $Check
    } finally {
        docker @lab start $Node
        if ($LASTEXITCODE) {throw 'Start failed'}
    }
}
Set-ScaleLab -Orders 2 -Payments 2
Wait-ScaleCondition { (Get-Consumers) -eq 2 } 'Two competing consumers'
$argsList=@('run','--rm','--network','orderflow_default','--cpus=1','--memory=192m','-v',"`"${PWD}/scale:/scripts:ro`"",'-e','PROFILE=failure','grafana/k6:1.8.3','run','-q','/scripts/load.js')
$load=Start-Process docker -ArgumentList $argsList -WindowStyle Hidden -RedirectStandardOutput "$dir/fault.log" -RedirectStandardError "$dir/fault.err" -PassThru
Start-Sleep 10
if ($load.HasExited) {throw 'Traffic did not start'}
Set-LabNode s11-o1 {
    $seen=@(Get-Replicas)
    Write-Host "Remaining destinations $seen"
    if (($seen | Where-Object {$_ -ne 's11-o2'})) {throw 'Unhealthy order replica'}
}
Wait-ScaleCondition { (Get-Replicas) -contains 's11-o1' } 'Order rejoin'
Set-LabNode s11-p1 {
    if ((Get-Consumers) -ne 1) {throw 'Unexpected consumer count'}
    foreach ($i in 1..5) {
        $null=Invoke-RestMethod "$base/api/orders/1/payments"
    }
    Write-Host 'Payment history reachable with one consumer'
}
Wait-ScaleCondition { (Get-Consumers) -eq 2 } 'Payment rejoin'
if ($load.HasExited) {throw 'Traffic ended early'}
Set-LabNode s11-rabbit {
    $order=Invoke-RestMethod "$base/api/orders" -Method Post -ContentType application/json -Body '{"items":[{"productId":1,"quantity":1}]}'
    $script:probe=$order.id
    $r=Invoke-WebRequest "$base/api/orders/$probe/payments/async" -Method Post -ContentType application/json -Body '{"outcome":"success"}'
    Start-Sleep 4
    $pending=Invoke-LabSql "SELECT COUNT(*) FROM Outbox WHERE PublishedAt IS NULL AND Route='payment.requested'" $ordersDb
    Write-Host "HTTP $($r.StatusCode) pending requests $pending"
    if ($r.StatusCode -ne 202 -or !$pending) {throw 'Durability check failed'}
}
Wait-ScaleCondition { (Invoke-RestMethod "$base/api/orders/$probe").status -eq 'Paid' } 'Durable probe paid'
$load.WaitForExit()
Get-Content "$dir/fault.log" | Select-String '^RESULT '
if ($load.ExitCode) {throw 'Failure load failed'}
Wait-ScaleCondition { (Invoke-LabSql 'SELECT COUNT(*) FROM Outbox WHERE PublishedAt IS NULL' $ordersDb) -eq 0 } 'Order backlog empty'
