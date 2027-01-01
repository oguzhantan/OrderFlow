param([ValidateSet('Both','Orders','Payments')] [string]$Service = 'Both')
$ErrorActionPreference = 'Stop'
. .\local.ps1 Admin
$null = Get-OrderFlowSetting ORDERS_PASSWORD
$null = Get-OrderFlowSetting PAYMENTS_PASSWORD
docker compose up -d --no-recreate --wait sql redis rabbitmq kafka kafka-ui
if ($LASTEXITCODE) { throw 'Start Docker Desktop first.' }
docker compose exec -T kafka /opt/kafka/bin/kafka-topics.sh --bootstrap-server kafka:9092 --create --if-not-exists --topic orderflow.business.v1 --partitions 3 --replication-factor 1 --config retention.ms=604800000 --config cleanup.policy=delete
if ($LASTEXITCODE) { throw 'Kafka topic setup failed.' }

foreach ($name in 'Orders','Payments') {
    if ($Service -ne 'Both' -and $Service -ne $name) { continue }
    if ($name -eq 'Orders') {
        dotnet ef database update --project src/OrderFlow.Infrastructure --startup-project src/OrderFlow.Api
    } else {
        dotnet ef database update --project src/OrderFlow.Payments
    }
    if ($LASTEXITCODE) { throw "Migration failed for $name" }

    $catalog = "OrderFlow$name"
    $login = $catalog + 'App'
    $password = Get-OrderFlowSetting ($name.ToUpperInvariant() + '_PASSWORD')
    if ($password -cnotmatch '^A1![A-F0-9]{64}$') { throw 'Expected generated SQL password.' }
    $builder['Initial Catalog'] = $catalog
    $connection = [System.Data.SqlClient.SqlConnection]::new($builder.ConnectionString)
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = @"
IF SUSER_ID('$login') IS NULL
    CREATE LOGIN [$login] WITH PASSWORD = '$password';
IF USER_ID('$login') IS NULL
    CREATE USER [$login] FOR LOGIN [$login];
"@
        $null = $command.ExecuteNonQuery()
        $tables = if ($name -eq 'Orders') { 'Products','Orders','OrderItems' } else { 'Payments' }
        foreach ($table in (@($tables) + @('Outbox','Inbox'))) {
            $command.CommandText = "GRANT SELECT, INSERT, UPDATE ON dbo.[$table] TO [$login]"
            $null = $command.ExecuteNonQuery()
        }
    } finally { $connection.Dispose() }

    $runtime = [System.Data.SqlClient.SqlConnectionStringBuilder]::new($builder.ConnectionString)
    $runtime['User ID'] = $login
    $runtime['Password'] = $password
    $connection = [System.Data.SqlClient.SqlConnection]::new($runtime.ConnectionString)
    try {
        $connection.Open()
        $other = if ($name -eq 'Orders') { 'OrderFlowPayments' } else { 'OrderFlowOrders' }
        $command = $connection.CreateCommand()
        $command.CommandText = "SELECT COALESCE(HAS_DBACCESS('$other'), 0) + COALESCE(HAS_DBACCESS('OrderFlow'), 0)"
        if ($command.ExecuteScalar() -ne 0) { throw "Unexpected database access for $login" }
        Write-Host "$login connected to $catalog. No access to $other or legacy OrderFlow."
    } finally { $connection.Dispose() }
}
