# Run in a separate shell. Use a fresh project and volume for this fault lab only.
$ErrorActionPreference = 'Stop'
. .\local.ps1 Admin
$env:ORDERFLOW_KAFKA_LAB = [guid]::NewGuid().ToString('N')
$env:ORDERFLOW_TEST_KAFKA = '127.0.0.1:29092'
$lab = 'orderflow-lab-' + $env:ORDERFLOW_KAFKA_LAB
$compose = @('compose','-p',$lab,'-f','compose.yaml','-f','tests/kafka-lab.yaml')
try {
    docker @compose up --wait -d kafka
    if ($LASTEXITCODE) { throw 'Kafka lab startup failed.' }
    dotnet test -c Release --no-build --filter FullyQualifiedName~CommittedOrderReachesKafkaAfterPublisherRestart
    if ($LASTEXITCODE) { throw 'Kafka recovery failed.' }
} finally {
    docker @compose down --volumes kafka
}
