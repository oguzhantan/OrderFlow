# Dot-source in a dedicated PowerShell session at the repository root.
$ErrorActionPreference = 'Stop'
. .\local.ps1 Admin
$marker = 'tests/OrderFlow.Tests/obj/s11-id'
[IO.Directory]::CreateDirectory((Split-Path $marker)) | Out-Null
if (!(Test-Path $marker)) { [guid]::NewGuid().ToString('N') | Set-Content $marker }
$env:LAB_ID = (Get-Content $marker -Raw).Trim()
if ($env:LAB_ID -cnotmatch '^[a-f0-9]{32}$') { throw 'Invalid lab identifier.' }
$env:LAB_TOKEN = Get-OrderFlowSetting LAB_TOKEN
$env:LAB_ORDERS_PASSWORD = Get-OrderFlowSetting LAB_ORDERS_PASSWORD
$env:LAB_PAYMENTS_PASSWORD = Get-OrderFlowSetting LAB_PAYMENTS_PASSWORD
$env:LAB_RABBIT_PASSWORD = Get-OrderFlowSetting LAB_RABBIT_PASSWORD
$base = 'http://127.0.0.1:15276'
$lab = @('compose','-p','orderflow-scale','-f','scale/compose.yaml')
function Invoke-LabSql([string]$Sql,[string]$Database='master') {
    if ($Database -notin @('master',"Scale${env:LAB_ID}Orders","Scale${env:LAB_ID}Payments")) { throw 'Wrong catalog' }
    $cs = [System.Data.SqlClient.SqlConnectionStringBuilder]::new($env:ConnectionStrings__Orders)
    $cs['Initial Catalog'] = $Database
    $db = [System.Data.SqlClient.SqlConnection]::new($cs.ConnectionString)
    try {
        $db.Open()
        $q = $db.CreateCommand()
        $q.CommandText = $Sql
        $q.ExecuteScalar()
    } finally { $db.Dispose() }
}
function Initialize-ScaleLab {
    foreach ($name in 'Orders','Payments') {
        $catalog = "Scale$env:LAB_ID$name"
        $login = $catalog + 'App'
        $pw = Get-OrderFlowSetting ("LAB_${name}_PASSWORD".ToUpperInvariant())
        if ($pw -cnotmatch '^A1![A-F0-9]{64}$') {throw 'Expected generated SQL password.'}
        $cs = [System.Data.SqlClient.SqlConnectionStringBuilder]::new($env:ConnectionStrings__Orders)
        $cs['Initial Catalog'] = $catalog
        if ($name -eq 'Orders') {
            $env:ConnectionStrings__Orders = $cs.ConnectionString
            dotnet ef database update --project src/OrderFlow.Infrastructure --startup-project src/OrderFlow.Api --configuration Release --no-build
        } else {
            $env:ConnectionStrings__Payments = $cs.ConnectionString
            dotnet ef database update --project src/OrderFlow.Payments --configuration Release --no-build
        }
        if ($LASTEXITCODE) { throw "Migration failed for $catalog" }
        Invoke-LabSql "IF SUSER_ID('$login') IS NULL CREATE LOGIN [$login] WITH PASSWORD='$pw'"
        Invoke-LabSql "IF USER_ID('$login') IS NULL CREATE USER [$login] FOR LOGIN [$login]; GRANT SELECT,INSERT,UPDATE ON SCHEMA::dbo TO [$login]" $catalog
    }
    docker compose exec -T kafka /opt/kafka/bin/kafka-topics.sh --bootstrap-server kafka:9092 --create --if-not-exists --topic "scale.$env:LAB_ID" --partitions 3 --replication-factor 1 --config retention.ms=3600000
    if ($LASTEXITCODE) { throw 'Topic creation failed.' }
    docker @lab up -d --no-recreate --wait s11-rabbit s11-sim s11-analytics
    if ($LASTEXITCODE) { throw 'Lab startup failed.' }
}
function Set-ScaleLab([ValidateRange(1,3)][int]$Orders=1,[ValidateRange(1,3)][int]$Payments=1,
    [ValidateSet('RoundRobin','LeastRequests')][string]$Policy='RoundRobin',
    [ValidateSet('Redis','Off')][string]$Cache='Redis',[int]$Tokens=0,[int]$Idle=300,[switch]$Large) {
    $env:LAB_ORDERS=$Orders
    $env:LAB_PAYMENTS=$Payments
    $env:LAB_POLICY=$Policy
    $env:LAB_CACHE=$Cache
    $env:LAB_TOKENS=$Tokens
    $env:LAB_IDLE=$Idle
    $env:LAB_CPU=if($Large){'1.00'}else{'0.50'}
    $env:LAB_RAM=if($Large){'384m'}else{'256m'}
    $targets=@('scale-gateway')
    $stop=@()
    foreach ($i in 1..3) {
        if ($i -le $Orders) {$targets+="s11-o$i"} else {$stop+="s11-o$i"}
        if ($i -le $Payments) {$targets+="s11-p$i"} else {$stop+="s11-p$i"}
    }
    if ($stop.Count) { docker @lab stop @stop }
    docker @lab up -d --no-deps @targets
    if ($LASTEXITCODE) { throw 'Scaling failed.' }
    $deadline=(Get-Date).AddSeconds(90)
    $seen=@{}
    do {
        Start-Sleep -Milliseconds 400
        try {
            $response=Invoke-WebRequest "$base/api/orders/0" -SkipHttpErrorCheck -TimeoutSec 5
            if($response.StatusCode -eq 404 -and $response.Headers['X-Replica']) {
                $seen[[string]$response.Headers['X-Replica'][0]]=1
                if($seen.Count -eq $Orders -or $Policy -eq 'LeastRequests'){Start-Sleep -Seconds 3;return}
            }
        } catch {}
    } while((Get-Date) -lt $deadline)
    throw 'Gateway not ready.'
}
