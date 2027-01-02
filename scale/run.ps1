param([string[]]$Cases = @('baseline','two','three','pay2','pay3','least','off','limit','large','fast','smoke','stress','spike','soak'))
. "$PSScriptRoot/lab.ps1"
$profiles = @{
    baseline=@{}; two=@{Orders=2}; three=@{Orders=3}; pay2=@{Orders=2;Payments=2}
    pay3=@{Orders=2;Payments=3}; least=@{Orders=2;Policy='LeastRequests'}
    off=@{Cache='Off'}; limit=@{Tokens=16}; large=@{Large=$true}; fast=@{Idle=50}
    smoke=@{}; stress=@{Orders=2;Payments=2}; spike=@{Orders=2;Payments=2}
    soak=@{Orders=2;Payments=2}; failure=@{Orders=2;Payments=2}
}
$dir='tests/OrderFlow.Tests/obj'
$h=@{Authorization='Basic '+[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('orderflow:'+$env:LAB_RABBIT_PASSWORD))}
function Get-QueueDepth {
    $queues=Invoke-RestMethod 'http://127.0.0.1:25672/api/queues' -Headers $h -TimeoutSec 3
    ($queues | Measure-Object -Property messages -Sum).Sum
}
function Get-Samples([long]$Start,[long]$End) {
    $seconds=$End-$Start+1
    $expr='{job=~"s11-.*",__name__=~"orderflow_state|orderflow_operations_total|dotnet_process_cpu_time_seconds_total|dotnet_process_memory_working_set_bytes|orderflow_sql_ms_sum|orderflow_sql_ms_count"}['+$seconds+'s]'
    $q=[uri]::EscapeDataString($expr)
    $series=(Invoke-RestMethod "http://127.0.0.1:19090/api/v1/query?time=$End&query=$q").data.result
    $metrics=@{}
    foreach ($s in $series) {
        $key=$s.metric.__name__
        if ($s.metric.operation) { $key=$s.metric.operation }
        if ($s.metric.state) { $key=$s.metric.state }
        $samples=$s.values
        $values=@($samples|ForEach-Object {[double]$_[1]})
        if ($key -eq 'dotnet_process_memory_working_set_bytes' -or $s.metric.state) {
            $metrics[$key]+=($values|Measure-Object -Maximum).Maximum
        } elseif ($key -eq 'dotnet_process_cpu_time_seconds_total') {
            if($values.Count -gt 1){$metrics[$key]+=($values[-1]-$values[0])/($samples[-1][0]-$samples[0][0])}
        } else {
            $metrics[$key]+=$values[-1]-$values[0]
        }
    }
    $metrics
}
foreach ($case in $Cases) {
    if (!$profiles.ContainsKey($case)) {throw 'Unknown case'}
    $settings=$profiles[$case]
    $profile=if ($case -in 'smoke','stress','spike','soak','failure') {$case} else {'load'}
    Write-Host "Starting $case"
    Set-ScaleLab @settings
    # Warm up all writers, JIT paths, broker channels and the product cache before sampling.
    docker run --rm --network orderflow_default --cpus=1 --memory=192m -v "${PWD}/scale:/scripts:ro" -e PROFILE=smoke grafana/k6:1.8.3 run -q /scripts/load.js *> "$dir/warm-$case.log"
    if ($LASTEXITCODE -or !(Select-String '"paid":[1-9]' "$dir/warm-$case.log")) {throw "Warm-up failed for $case"}
    Start-Sleep -Seconds 5
    $start=[DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $out="$dir/k6-$case.log"
    $argsList = @('run','--rm','--network','orderflow_default','--cpus=1','--memory=192m','-v',"`"${PWD}/scale:/scripts:ro`"",'-e',"PROFILE=$profile",'grafana/k6:1.8.3','run','-q','/scripts/load.js')
    $load=Start-Process docker -ArgumentList $argsList -WindowStyle Hidden -RedirectStandardOutput $out -RedirectStandardError "$dir/k6-$case.err" -PassThru
    $peak=0
    while (!$load.HasExited) {
        $peak=[Math]::Max([double]$peak,[double](Get-QueueDepth))
        Start-Sleep -Seconds 2
    }
    if ($load.ExitCode) { throw "Load failed for $case" }
    $line=Get-Content $out | Where-Object {$_ -like 'RESULT *'}
    if (!$line) {throw 'Missing summary'}
    $result=$line.Substring(7) | ConvertFrom-Json -AsHashtable
    Start-Sleep -Seconds 6
    $end=[DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    if ($end-$start -gt 180) {throw "Unexpected elapsed time for $case. Check host suspension and repeat."}
    $m=Get-Samples $start $end
    $result.case=$case
    $result.cpu=$m.dotnet_process_cpu_time_seconds_total
    $result.mib=$m.dotnet_process_memory_working_set_bytes/1MB
    $result.pool=$m.'number-of-pooled-connections'
    $result.sql=if($m.orderflow_sql_ms_count){$m.orderflow_sql_ms_sum/$m.orderflow_sql_ms_count}
    $csv="$dir/scale-sql.csv"
    if (Test-Path $csv) {
        $rows=@(Import-Csv $csv -Header time,count,us | Where-Object { [long]$_.time -ge $start -and [long]$_.time -le $end })
        if ($rows.Length -gt 1) {
            $delta=[long]$rows[-1].count-[long]$rows[0].count
            if ($delta -gt 0) {
                $result.queryStoreMs=([double]$rows[-1].us-[double]$rows[0].us)/$delta/1000
            }
        }
    }
    $result.hits=[int]$m.cache_hit
    $result.misses=[int]$m.cache_miss
    $result.queue=$peak
    $result.lag=$m.consumer_lag
    $result.backlog=$m.outbox
    $result.start=$start
    $result.end=$end
    @($result.Keys) | ForEach-Object {if ($result[$_] -is [double]) {$result[$_]=[Math]::Round($result[$_],3)}}
    $result | ConvertTo-Json | Set-Content "$dir/result-$case.json"
    $result|ConvertTo-Json -Compress
    if (!$result.accepted -or (!$result.paid -and $case -ne 'limit')) {throw "No completed flow for $case"}
}
