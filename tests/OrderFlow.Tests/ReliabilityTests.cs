using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Api;
using OrderFlow.Domain;
using OrderFlow.PaymentSimulator;
using static System.Net.HttpStatusCode;

namespace OrderFlow.Tests;

public sealed class ReliabilityTests(SqlFixture sql) : IClassFixture<SqlFixture>
{
    private async Task<int> NewOrder()
    {
        var product = await sql.Client.PostAsJsonAsync("/api/products", new ProductRequest("Test", 4.50m, 2));
        var id = (await product.Content.ReadFromJsonAsync<ProductResponse>())!.Id;
        var response = await sql.Client.PostAsJsonAsync("/api/orders", new { items = new[] { new ItemRequest(id, 2) } });
        return (await response.Content.ReadFromJsonAsync<OrderResponse>())!.Id;
    }

    private static Task<HttpResponseMessage> Pay(HttpClient client, int id, string outcome) =>
        client.PostAsJsonAsync($"/api/orders/{id}/payments", new { outcome });

    private async Task<Guid> AssertUnresolved(int id)
    {
        await using var db = sql.Open();
        var order = await db.Orders.SingleAsync(o => o.Id == id);
        Assert.Equal(OrderStatus.PendingPayment, order.Status);
        Assert.False(await db.Payments.AnyAsync(p => p.OrderId == id));
        return Assert.IsType<Guid>(order.PendingPaymentKey);
    }

    [Theory]
    [InlineData("success", 1, true)]
    [InlineData("failure", 1, false)]
    [InlineData("permanent", 1, false)]
    [InlineData("transient", 2, true)]
    public async Task OnlyTransientFailuresAreRetried(string scenario, int requests, bool approved)
    {
        int id = await NewOrder();
        int before = sql.Ledger.TotalRequests;
        var response = await Pay(sql.Client, id, scenario);
        Assert.Equal(Created, response.StatusCode);
        Assert.Equal(requests, sql.Ledger.TotalRequests - before);
        Assert.Equal(approved, (await response.Content.ReadFromJsonAsync<PaymentResponse>())!.Successful);
        await using var db = sql.Open();
        var order = await db.Orders.FindAsync(id);
        Assert.Null(order!.PendingPaymentKey);
        Assert.Equal(approved ? OrderStatus.Paid : OrderStatus.PendingPayment, order.Status);
        Assert.Equal(approved, (await db.Payments.SingleAsync(p => p.OrderId == id)).Successful);
    }

    [Fact]
    public async Task TimeoutAfterChargeReconcilesSameKeyAcrossApiHosts()
    {
        int id = await NewOrder();
        await using var app = sql.Cached("Off");
        using var client = app.CreateClient();
        var result = await Pay(client, id, "slow");
        Assert.Equal(ServiceUnavailable, result.StatusCode);
        Assert.Equal("application/problem+json", result.Content.Headers.ContentType?.MediaType);
        var key = await AssertUnresolved(id);
        Assert.Equal(3, sql.Ledger.Requests(key));
        Assert.True(File.Exists(Path.Combine(sql.LedgerPath, $"{key:N}.json")));
        Assert.Equal(Conflict, (await Pay(sql.Client, id, "success")).StatusCode);
        Assert.Equal(key, await AssertUnresolved(id));

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Pay(sql.Client, id, "slow")));
        Assert.Single(results, r => r.StatusCode == Created);
        Assert.Equal(3, results.Count(r => r.StatusCode == Conflict));
        await using var db = sql.Open();
        Assert.True((await db.Payments.SingleAsync(p => p.OrderId == id)).Successful);
        Assert.Null((await db.Orders.FindAsync(id))!.PendingPaymentKey);
        Assert.True(sql.Ledger.Requests(key) >= 4);
    }

    [Fact]
    public async Task CircuitRejectsCallsUntilProbeSucceeds()
    {
        await using var app = sql.Cached("Off");
        using var client = app.CreateClient();
        var first = await NewOrder();
        var second = await NewOrder();
        foreach (var id in new[] { first, second })
        {
            Assert.Equal(ServiceUnavailable, (await Pay(client, id, "outage")).StatusCode);
            Assert.Equal(3, sql.Ledger.Requests(await AssertUnresolved(id)));
        }

        var before = sql.Ledger.TotalRequests;
        Assert.Equal(ServiceUnavailable, (await Pay(client, first, "outage")).StatusCode);
        Assert.Equal(before, sql.Ledger.TotalRequests);
        await Task.Delay(4300);
        Assert.Equal(Created, (await Pay(client, first, "outage")).StatusCode);
        Assert.Equal(Created, (await Pay(client, second, "outage")).StatusCode);
    }

    [Fact]
    public async Task MismatchedReceiptLeavesCommittedReservationUnresolved()
    {
        int id = await NewOrder();
        Guid? observed = null;
        await using var server = Simulator.Build(sql.LedgerPath);
        server.MapPost("/wrong/charges", async (HttpRequest request) =>
        {
            // An independent connection must see the reservation during the HTTP call.
            await using var db = sql.Open();
            observed = (await db.Orders.SingleAsync(o => o.Id == id)).PendingPaymentKey;
            var key = Guid.Parse(request.Headers["Idempotency-Key"].ToString());
            return Results.Json(new { key, orderId = id, amount = 999m, successful = true });
        });
        await server.StartAsync();
        await using var app = sql.WithProvider(server.Urls.Single() + "/wrong/");
        using var client = app.CreateClient();
        Assert.Equal(ServiceUnavailable, (await Pay(client, id, "success")).StatusCode);
        Assert.Equal(await AssertUnresolved(id), observed);
    }

    [Fact]
    public async Task SimulatorReplaysDurableReceiptAndRejectsChangedAmount()
    {
        var key = Guid.NewGuid();
        using var client = new HttpClient();
        client.DefaultRequestHeaders.Add("Idempotency-Key", key.ToString());
        var url = sql.SimulatorApp.Urls.Single() + "/charges";
        var charge = new Charge(100, 9m, "success");
        Assert.Equal(OK, (await client.PostAsJsonAsync(url, charge)).StatusCode);
        var path = Path.Combine(sql.LedgerPath, $"{key:N}.json");
        var timestamp = File.GetLastWriteTimeUtc(path);

        await using var restarted = Simulator.Build(sql.LedgerPath);
        await restarted.StartAsync();
        url = restarted.Urls.Single() + "/charges";
        Assert.Equal(OK, (await client.PostAsJsonAsync(url, charge)).StatusCode);
        Assert.Equal(Conflict, (await client.PostAsJsonAsync(url, charge with { Amount = 15 })).StatusCode);
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(path));
    }
}
