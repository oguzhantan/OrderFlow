$ErrorActionPreference='Stop'
if (!(Test-Path 'tests/OrderFlow.Tests/obj/s11-id')) {throw 'No lab marker'}
. "$PSScriptRoot/lab.ps1"
if ($env:LAB_ID -cnotmatch '^[a-f0-9]{32}$') {throw 'Unsafe identifier'}
docker @lab down --volumes
if ($LASTEXITCODE) {throw 'Lab stop failed'}
$group="scale.$env:LAB_ID"
docker compose exec -T kafka /opt/kafka/bin/kafka-consumer-groups.sh --bootstrap-server kafka:9092 --delete --group $group
if ($LASTEXITCODE) {Write-Warning 'Check group expiry manually'}
docker compose exec -T kafka /opt/kafka/bin/kafka-topics.sh --bootstrap-server kafka:9092 --delete --if-exists --topic $group
if ($LASTEXITCODE) {throw 'Topic cleanup failed'}
[System.Data.SqlClient.SqlConnection]::ClearAllPools()
foreach ($name in 'Orders','Payments') {
    $db="Scale$env:LAB_ID$name"
    $login=$db+'App'
    Invoke-LabSql "IF DB_ID('$db') IS NOT NULL DROP DATABASE [$db]"
    Invoke-LabSql "IF SUSER_ID('$login') IS NOT NULL DROP LOGIN [$login]"
}
Remove-Item -LiteralPath $marker
