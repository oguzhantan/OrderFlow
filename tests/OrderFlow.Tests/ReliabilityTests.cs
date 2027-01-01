using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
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
        await using var payments = sql.OpenPayments();
        Assert.False(await payments.Payments.AnyAsync(p => p.OrderId == id && p.Successful != null));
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
        await using var payments = sql.OpenPayments();
        Assert.Equal(approved, (await payments.Payments.SingleAsync(p => p.OrderId == id)).Successful);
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
        await using var payments = sql.OpenPayments();
        Assert.True((await payments.Payments.SingleAsync(p => p.OrderId == id)).Successful);
        Assert.Null((await db.Orders.FindAsync(id))!.PendingPaymentKey);
        Assert.True(sql.Ledger.Requests(key) >= 4);
    }

    [Fact]
    public async Task CircuitRejectsCallsUntilProbeSucceeds()
    {
        await using var service = await sql.StartPayments();
        await using var app = sql.WithPayments(service.Urls.Single());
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
        await using var service = await sql.StartPayments(server.Urls.Single() + "/wrong/");
        await using var app = sql.WithPayments(service.Urls.Single());
        using var client = app.CreateClient();
        Assert.Equal(ServiceUnavailable, (await Pay(client, id, "success")).StatusCode);
        Assert.Equal(await AssertUnresolved(id), observed);
    }

    [Fact]
    public async Task LostResponseAfterCommitReplaysOnDifferentPaymentReplica()
    {
        int id = await NewOrder();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var fault = builder.Build();
        using var forward = new HttpClient();
        fault.MapPost("/internal/payments", async (HttpContext context) =>
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, sql.PaymentsApp.Urls.Single() + "/internal/payments");
            message.Content = new StreamContent(context.Request.Body);
            message.Content.Headers.ContentType = new("application/json");
            message.Headers.Add("X-OrderFlow-Key", context.Request.Headers["X-OrderFlow-Key"].ToString());
            using var reply = await forward.SendAsync(message);
            reply.EnsureSuccessStatusCode();
            context.Abort();
        });
        await fault.StartAsync();
        await using var lost = sql.WithPayments(fault.Urls.Single());
        using var caller = lost.CreateClient();
        Assert.Equal(ServiceUnavailable, (await Pay(caller, id, "success")).StatusCode);
        await using var orders = sql.Open();
        var pending = await orders.Orders.AsNoTracking().SingleAsync(o => o.Id == id);
        Assert.Equal(OrderStatus.PendingPayment, pending.Status);
        var key = pending.PendingPaymentKey!.Value;
        var history = await sql.Client.GetFromJsonAsync<PaymentResponse[]>($"/api/orders/{id}/payments");
        var confirmed = Assert.Single(history!);
        Assert.True(confirmed.Successful);
        Assert.Equal(Conflict, (await Pay(sql.Client, id, "failure")).StatusCode);

        await using var replica = await sql.StartPayments();
        await using var retry = sql.WithPayments(replica.Urls.Single());
        using var recovered = retry.CreateClient();
        var response = await Pay(recovered, id, "success");
        Assert.Equal(Created, response.StatusCode);
        Assert.Equal(confirmed, await response.Content.ReadFromJsonAsync<PaymentResponse>());
        Assert.Equal(1, sql.Ledger.Requests(key));
        Assert.Equal(OrderStatus.Paid, (await orders.Orders.FindAsync(id))!.Status);
    }

    [Fact]
    public async Task OfflinePaymentsLeaveOrderReadableAndCanResume()
    {
        int id = await NewOrder();
        await using var app = sql.WithPayments("http://127.0.0.1:1/");
        using var client = app.CreateClient();
        Assert.Equal(ServiceUnavailable, (await Pay(client, id, "success")).StatusCode);
        var key = await AssertUnresolved(id);
        Assert.Equal(ServiceUnavailable, (await client.GetAsync($"/api/orders/{id}/payments")).StatusCode);
        Assert.Equal(OK, (await client.GetAsync($"/api/orders/{id}")).StatusCode);
        Assert.Equal(0, sql.Ledger.Requests(key));
        Assert.Equal(Created, (await Pay(sql.Client, id, "success")).StatusCode);
        Assert.Equal(1, sql.Ledger.Requests(key));
    }

    [Fact]
    public async Task PaymentReplicasRejectUnauthenticatedAndCompetingKeys()
    {
        int id = await NewOrder();
        await using var replica = await sql.StartPayments();
        using var client = new HttpClient();
        var endpoint = sql.PaymentsApp.Urls.Single() + "/internal/payments";
        var other = replica.Urls.Single() + "/internal/payments";
        var request = new OrderFlow.Payments.ChargeRequest(Guid.NewGuid(), id, 9, "success");
        Assert.Equal(Unauthorized, (await client.PostAsJsonAsync(endpoint, request)).StatusCode);
        Assert.Equal(Unauthorized, (await client.GetAsync($"{endpoint}/{id}")).StatusCode);
        client.DefaultRequestHeaders.Add("X-OrderFlow-Key", sql.Token);
        var competing = request with { Key = Guid.NewGuid() };
        var responses = await Task.WhenAll(client.PostAsJsonAsync(endpoint, request), client.PostAsJsonAsync(other, competing));
        Assert.Single(responses, response => response.StatusCode == OK);
        Assert.Single(responses, response => response.StatusCode == Conflict);
        var winner = responses[0].StatusCode == OK ? request : competing;
        Assert.Equal(Conflict, (await client.PostAsJsonAsync(other, winner with { Amount = 12 })).StatusCode);
        Assert.Equal(1, sql.Ledger.Requests(request.Key) + sql.Ledger.Requests(competing.Key));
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
