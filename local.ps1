param([ValidateSet('Order','Payment','Admin')] [string]$Role = 'Order')
# Use a dedicated shell for each role. Only the selected runtime login is exported.
$ErrorActionPreference = 'Stop'
function Get-OrderFlowSetting([string]$Name) {
    $entry = if (Test-Path -LiteralPath .env) { Get-Content .env | Where-Object { $_.StartsWith("$Name=") } }
    if (!$entry) {
        $bytes = [byte[]]::new(32)
        [Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
        $entry = "$Name=A1!" + [Convert]::ToHexString($bytes)
        Add-Content .env -Encoding ascii -Value $entry
    }
    return $entry.Substring($Name.Length + 1)
}
$null = Get-OrderFlowSetting SEQ_PASSWORD
$null = Get-OrderFlowSetting GRAFANA_PASSWORD
$env:Payments__Token = Get-OrderFlowSetting PAYMENT_TOKEN
$env:Rabbit__Password = Get-OrderFlowSetting RABBIT_PASSWORD
$env:Rabbit__Port = if ($env:AMQP_PORT) { $env:AMQP_PORT } else { '15673' }
$env:Rabbit__Enabled = if ($Role -eq 'Admin') { 'false' } else { 'true' }
$env:Kafka__BootstrapServers = if ($Role -ne 'Admin') { '127.0.0.1:19092' }
$env:ConnectionStrings__Orders = $null
$env:ConnectionStrings__Payments = $null
$env:ConnectionStrings__OrderFlow = $null
$env:MSSQL_SA_PASSWORD = $null
$builder = [System.Data.SqlClient.SqlConnectionStringBuilder]::new('Server=127.0.0.1,14335;Encrypt=True;TrustServerCertificate=True')
if ($Role -eq 'Admin') {
    $builder['User ID'] = 'sa'
    $builder['Password'] = Get-OrderFlowSetting MSSQL_SA_PASSWORD
    $builder['Initial Catalog'] = 'OrderFlowOrders'
    $env:ConnectionStrings__Orders = $builder.ConnectionString
    $builder['Initial Catalog'] = 'OrderFlowPayments'
    $env:ConnectionStrings__Payments = $builder.ConnectionString
} elseif ($Role -eq 'Order') {
    $builder['User ID'] = 'OrderFlowOrdersApp'
    $builder['Password'] = Get-OrderFlowSetting ORDERS_PASSWORD
    $builder['Initial Catalog'] = 'OrderFlowOrders'
    $env:ConnectionStrings__Orders = $builder.ConnectionString
} else {
    $builder['User ID'] = 'OrderFlowPaymentsApp'
    $builder['Password'] = Get-OrderFlowSetting PAYMENTS_PASSWORD
    $builder['Initial Catalog'] = 'OrderFlowPayments'
    $env:ConnectionStrings__Payments = $builder.ConnectionString
}
