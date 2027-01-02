# Use after failure.ps1, with two replicas of each service.
. "$PSScriptRoot/lab.ps1"
$ordersDb="Scale${env:LAB_ID}Orders"
$paymentsDb="Scale${env:LAB_ID}Payments"
$http=[Net.Http.HttpClient]::new()
function Send-Burst([string]$Path,[string]$Body) {
    $tasks=foreach ($i in 1..8) {
        $content=[Net.Http.StringContent]::new($Body,[Text.Encoding]::UTF8,'application/json')
        $http.PostAsync("$base/api/$Path",$content)
    }
    foreach ($task in $tasks) { $task.GetAwaiter().GetResult() }
}
function Assert-Stock([int]$Expected) {
    $seen=foreach ($i in 1..4) {
        $r=Invoke-WebRequest "$base/api/products/$product"
        if (($r.Content|ConvertFrom-Json).stockQuantity -ne $Expected) {throw 'Unexpected stock'}
        $r.Headers['X-Replica'][0]
    }
    if (($seen|Sort-Object -Unique).Count -ne 2) {throw 'Expected two readers'}
}
$created=Invoke-WebRequest "$base/api/products" -Method Post -ContentType application/json -Body '{"name":"Last unit","price":2,"stockQuantity":1}'
if (!$created.Headers.Location[0].StartsWith("$base/api/products/")) {throw 'Unexpected public Location'}
$product=($created.Content|ConvertFrom-Json).id
Assert-Stock 1
$responses=Send-Burst orders ('{"items":[{"productId":'+$product+',"quantity":1}]}')
$winner=@($responses|Where-Object { [int]$_.StatusCode -eq 201 })
Write-Host "Reservation HTTP $([int[]]$responses.StatusCode)"
if ($winner.Count -ne 1 -or ($responses|Where-Object { [int]$_.StatusCode -notin 201,409 })) {throw 'Reservation race failed'}
$id=($winner[0].Content.ReadAsStringAsync().Result|ConvertFrom-Json).id
Assert-Stock 0
$responses=Send-Burst "orders/$id/payments/async" '{"outcome":"success"}'
Write-Host "Payment HTTP $([int[]]$responses.StatusCode)"
$http.Dispose()
Start-Sleep 6
if ((Invoke-RestMethod "$base/api/orders/$id").status -ne 'Paid') {throw 'Payment failed'}
$filter="OrderId=$id AND Route='payment.requested'"
$message=Invoke-LabSql "SELECT MessageId FROM Outbox WHERE $filter" $ordersDb
$payload=Invoke-LabSql "SELECT Body FROM Outbox WHERE $filter" $ordersDb
$body=@{properties=@{message_id=$message;delivery_mode=2;content_type='application/json'};routing_key='payment.requested';payload=$payload;payload_encoding='string'} | ConvertTo-Json
$h=@{Authorization='Basic '+[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('orderflow:'+$env:LAB_RABBIT_PASSWORD))}
foreach ($i in 1..2) {
    $r=Invoke-RestMethod 'http://127.0.0.1:25672/api/exchanges/%2F/orderflow.v1.payments/publish' -Method Post -Headers $h -ContentType application/json -Body $body
    if (!$r.routed) {throw 'Duplicate not routed'}
}
Start-Sleep 10
$checks=@{
    Stock="SELECT COUNT(*) FROM Products p WHERE StockQuantity < 0 OR StockQuantity + COALESCE((SELECT SUM(Quantity) FROM OrderItems WHERE ProductId=p.Id),0) <> CASE WHEN Name='Last unit' THEN 1 ELSE 50000 END"
    Pending="SELECT COUNT(*) FROM Orders WHERE PendingPaymentKey IS NOT NULL"
    Payments="SELECT COUNT(*) FROM Orders o FULL JOIN [$paymentsDb].dbo.Payments p ON p.OrderId=o.Id WHERE o.Id IS NULL OR (o.Status='Paid' AND p.Id IS NULL) OR (p.Id IS NOT NULL AND (ISNULL(p.Successful,0)<>1 OR p.Active<>1 OR o.Status<>'Paid' OR p.Amount<>(SELECT SUM(Quantity*UnitPrice) FROM OrderItems WHERE OrderId=o.Id)))"
    Duplicates="SELECT COUNT(*) FROM (SELECT OrderId FROM [$paymentsDb].dbo.Payments GROUP BY OrderId HAVING COUNT(*)>1) d"
    Inbox="SELECT COUNT(*) FROM Outbox o LEFT JOIN [$paymentsDb].dbo.Inbox i ON i.MessageId=o.MessageId WHERE o.Route='payment.requested' AND i.MessageId IS NULL"
    Results="SELECT COUNT(*) FROM [$paymentsDb].dbo.Outbox p LEFT JOIN Inbox i ON i.MessageId=p.MessageId WHERE p.Route='payment.succeeded' AND i.MessageId IS NULL"
    Backlog="SELECT (SELECT COUNT(*) FROM Outbox WHERE PublishedAt IS NULL OR Lease IS NOT NULL)+(SELECT COUNT(*) FROM [$paymentsDb].dbo.Outbox WHERE PublishedAt IS NULL OR Lease IS NOT NULL)"
}
foreach ($item in $checks.GetEnumerator()) {
    $n=Invoke-LabSql $item.Value $ordersDb
    Write-Host "$($item.Key) violations $n"
    if ($n) {throw $item.Key}
}
Invoke-LabSql "SELECT CONCAT('Orders ',COUNT(*),' paid ',SUM(CASE WHEN Status='Paid' THEN 1 ELSE 0 END)) FROM Orders" $ordersDb
