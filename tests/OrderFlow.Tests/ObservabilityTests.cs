using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Messaging;
using OrderFlow.Telemetry;

namespace OrderFlow.Tests;

public sealed class ObservabilityTests(SqlFixture sql) : IClassFixture<SqlFixture>
{
    [Fact]
    public async Task LiveAndReadyDoNotRequireBrokersOrProvider()
    {
        using var http = new HttpClient { BaseAddress = new Uri(sql.PaymentsApp.Urls.Single()) };
        foreach (var client in new[] { sql.Client, http })
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/internal/payments/1")).StatusCode);
        await using var broken = sql.WithPayments(sql.PaymentsApp.Urls.Single()).WithWebHostBuilder(b =>
            b.UseSetting("ConnectionStrings:Orders", "Server=127.0.0.1,1;Integrated Security=True;Connect Timeout=1"));
        using var unavailable = broken.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await unavailable.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await unavailable.GetAsync("/health/ready")).StatusCode);
    }

    [Fact]
    public async Task OfflineExportersPreserveHttpPaymentAndW3COutboxContext()
    {
        await using var app = sql.WithPayments(sql.PaymentsApp.Urls.Single()).WithWebHostBuilder(b =>
            b.UseSetting("Telemetry:Seq", "http://127.0.0.1:1")
                .UseSetting("Telemetry:Endpoint", "http://127.0.0.1:1/v1/traces")
                .UseSetting("Telemetry:Metrics", "http://127.0.0.1:1/v1/metrics"));
        using var client = app.CreateClient();
        var trace = ActivityTraceId.CreateRandom();
        client.DefaultRequestHeaders.Add("traceparent", $"00-{trace}-{ActivitySpanId.CreateRandom()}-01");
        var id = await StreamingTests.Place(client);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/orders/{id}/payments",
            new { outcome = "success" })).StatusCode);
        await using var db = sql.Open();
        var rows = await db.Set<OutboxEntry>().Where(x => x.OrderId == id).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.StartsWith($"00-{trace}-", row.TraceParent));
    }

    [Fact]
    public void MessageFingerprintHidesPaymentKey()
    {
        var key = Guid.NewGuid();
        var id = new PaymentRequested(key, 1, 1, "success").MessageId;
        Assert.Equal(Signals.MessageId(id), Signals.MessageId(id));
        Assert.DoesNotContain(key.ToString("N"), Signals.MessageId(id));
        Assert.NotEqual(Signals.MessageId(id), Signals.MessageId(new PaymentSucceeded(key, 1, 1).MessageId));
    }
}
