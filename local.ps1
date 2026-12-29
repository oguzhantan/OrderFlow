# Run from the repository root. Keep the password for the lifetime of the SQL volume.
$ErrorActionPreference = 'Stop'
if (!(Test-Path -LiteralPath .env)) {
    $bytes = New-Object byte[] 32
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    $rng.GetBytes($bytes)
    $rng.Dispose()
    Set-Content -LiteralPath .env -Encoding ascii -Value ("MSSQL_SA_PASSWORD=A1!" + [Convert]::ToBase64String($bytes))
}
$line = Get-Content -LiteralPath .env | Where-Object { $_ -match '^MSSQL_SA_PASSWORD=' }
if (!$line) { throw 'Missing MSSQL_SA_PASSWORD in .env' }
$env:MSSQL_SA_PASSWORD = $line.Substring(18)
$builder = [System.Data.SqlClient.SqlConnectionStringBuilder]::new('Server=127.0.0.1,14335;Initial Catalog=OrderFlow;User ID=sa;Encrypt=True;TrustServerCertificate=True')
$builder['Password'] = $env:MSSQL_SA_PASSWORD
$env:ConnectionStrings__OrderFlow = $builder.ConnectionString
