using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Api;
using OrderFlow.Api.Data;
using OrderFlow.Api.Domain;
using static System.Net.HttpStatusCode;

namespace OrderFlow.Tests;

public class SqlFixture : IAsyncLifetime
{
    private readonly string database = "OrderFlowTest_" + Guid.NewGuid().ToString("N");
    private readonly WebApplicationFactory<Program> factory;
    private readonly string connection;
    public HttpClient Client { get; private set; } = null!;

    public SqlFixture()
    {
        var settings = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ConnectionStrings__OrderFlow"));
        if (settings.DataSource != "127.0.0.1,14335") throw new InvalidOperationException("Run . .\\local.ps1 first.");
        settings.InitialCatalog = database;
        connection = settings.ConnectionString;
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.UseSetting("ConnectionStrings:OrderFlow", connection));
    }

    public OrderFlowDb Open() => new(new DbContextOptionsBuilder<OrderFlowDb>().UseSqlServer(connection).Options);

    public async Task InitializeAsync()
    {
        await using var db = Open();
        await db.Database.MigrateAsync();
        Client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var apiDb = scope.ServiceProvider.GetRequiredService<OrderFlowDb>();
        Assert.Equal(database, apiDb.Database.GetDbConnection().Database);
    }

    public async Task DisposeAsync()
    {
        await factory.DisposeAsync();
        await using var db = Open();
        if (db.Database.GetDbConnection().Database == database)
            await db.Database.EnsureDeletedAsync();
    }
}

public class WorkflowTests(SqlFixture sql) : IClassFixture<SqlFixture>
{
    private HttpClient Client => sql.Client;

    private async Task<ProductResponse> Product(int stock = 5, bool active = true)
    {
        var response = await Client.PostAsJsonAsync("/api/products", new ProductRequest("Book", 10.25m, stock, active));
        Assert.Equal(Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ProductResponse>())!;
    }

    private Task<HttpResponseMessage> Buy(params ItemRequest[] items) =>
        Client.PostAsJsonAsync("/api/orders", new { items });

    private Task<HttpResponseMessage> Pay(int id, string outcome = "success") =>
        Client.PostAsJsonAsync($"/api/orders/{id}/payments", new { outcome, amount = 0 });

    private async Task<OrderResponse> Place()
    {
        var product = await Product();
        var result = await Buy(new ItemRequest(product.Id, 2));
        Assert.Equal(Created, result.StatusCode);
        return (await result.Content.ReadFromJsonAsync<OrderResponse>())!;
    }

    [Theory]
    [InlineData(" ", 1, 1)]
    [InlineData("A", 0, 1)]
    [InlineData("A", 1.123, 1)]
    [InlineData("A", 1, -1)]
    public async Task RejectsInvalidProduct(string name, double price, int stockQuantity)
    {
        var result = await Client.PostAsJsonAsync("/api/products", new { name, price, stockQuantity });
        Assert.Equal(BadRequest, result.StatusCode);
        Assert.Equal("application/problem+json", result.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task CatalogChangesPreserveOrderPrice()
    {
        var order = await Place();
        var id = order.Items.Single().ProductId;
        var current = await Client.GetFromJsonAsync<ProductResponse>($"/api/products/{id}");
        Assert.Equal(3, current!.StockQuantity);
        var result = await Client.PutAsJsonAsync($"/api/products/{id}", new ProductRequest("Book", 99, 3, Version: current.Version));
        result.EnsureSuccessStatusCode();
        var saved = await Client.GetFromJsonAsync<OrderResponse>($"/api/orders/{order.Id}");
        Assert.Equal(10.25m, saved!.Items.Single().UnitPrice);
        Assert.Equal(20.50m, saved.Total);
        Assert.Contains((await Client.GetFromJsonAsync<ProductResponse[]>("/api/products"))!, p => p.Id == id);
        Assert.Contains((await Client.GetFromJsonAsync<OrderResponse[]>("/api/orders"))!, o => o.Id == order.Id);
        (await Client.GetAsync("/openapi/v1.json")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task StaleCatalogEditCannotRestoreSoldStock()
    {
        var product = await Product(1);
        var url = $"/api/products/{product.Id}";
        (await Buy(new ItemRequest(product.Id, 1))).EnsureSuccessStatusCode();
        var edit = new ProductRequest("Updated", 20, 1);
        Assert.Equal(BadRequest, (await Client.PutAsJsonAsync(url, edit)).StatusCode);
        Assert.Equal(Conflict, (await Client.PutAsJsonAsync(url, edit with { Version = product.Version })).StatusCode);
        var saved = await Client.GetFromJsonAsync<ProductResponse>(url);
        Assert.Equal(0, saved!.StockQuantity);
        Assert.Equal(product.Price, saved.Price);
    }

    [Fact]
    public async Task RejectsUnexpectedHost()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/products");
        request.Headers.Host = "untrusted.invalid";
        Assert.Equal(BadRequest, (await Client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task InvalidLinesLeaveStockAndOrdersUntouched()
    {
        var p = await Product();
        var inactive = await Product(active: false);
        await using var db = sql.Open();
        int count = await db.Orders.CountAsync();
        Assert.Equal(BadRequest, (await Buy()).StatusCode);
        Assert.Equal(BadRequest, (await Buy(new ItemRequest(p.Id, 0))).StatusCode);
        Assert.Equal(BadRequest, (await Buy(new(p.Id, 1), new(p.Id, 1))).StatusCode);
        Assert.Equal(NotFound, (await Buy(new ItemRequest(int.MaxValue, 1))).StatusCode);
        Assert.Equal(Conflict, (await Buy(new(p.Id, 1), new(inactive.Id, 1))).StatusCode);
        Assert.Equal(Conflict, (await Buy(new ItemRequest(p.Id, 6))).StatusCode);
        Assert.Equal(count, await db.Orders.CountAsync());
        Assert.Equal(5, (await db.Products.FindAsync(p.Id))!.StockQuantity);
    }

    [Fact]
    public async Task StaleStockRollsBackEntireSave()
    {
        var a = await Product();
        var b = await Product();
        await using var stale = sql.Open();
        (await stale.Products.FindAsync(a.Id))!.StockQuantity--;
        (await stale.Products.FindAsync(b.Id))!.StockQuantity--;
        stale.Orders.Add(new Order { Items = [new() { ProductId = b.Id, Quantity = 1, UnitPrice = b.Price }] });
        (await Buy(new ItemRequest(b.Id, 1))).EnsureSuccessStatusCode();
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync());
        await using var check = sql.Open();
        Assert.Equal(5, (await check.Products.FindAsync(a.Id))!.StockQuantity);
        Assert.Equal(4, (await check.Products.FindAsync(b.Id))!.StockQuantity);
        Assert.Equal(1, await check.Orders.CountAsync(o => o.Items.Any(i => i.ProductId == b.Id)));
    }

    [Fact]
    public async Task OnlyOneBuyerGetsLastUnit()
    {
        var p = await Product(1);
        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Buy(new ItemRequest(p.Id, 1))));
        Assert.Single(responses, r => r.StatusCode == Created);
        Assert.Equal(5, responses.Count(r => r.StatusCode == Conflict));
        await using var db = sql.Open();
        Assert.Equal(0, (await db.Products.FindAsync(p.Id))!.StockQuantity);
        Assert.Equal(1, await db.Orders.CountAsync(o => o.Items.Any(i => i.ProductId == p.Id)));
    }

    [Fact]
    public async Task FailedAttemptCanBeRetriedOnceSuccessfully()
    {
        var order = await Place();
        var url = $"/api/orders/{order.Id}";
        Assert.Equal(BadRequest, (await Pay(order.Id, "unknown")).StatusCode);
        Assert.Equal(Created, (await Pay(order.Id, "failure")).StatusCode);
        Assert.Equal("PendingPayment", (await Client.GetFromJsonAsync<OrderResponse>(url))!.Status);
        Assert.Equal(Created, (await Pay(order.Id)).StatusCode);
        Assert.Equal(Conflict, (await Pay(order.Id)).StatusCode);
        Assert.Equal("Paid", (await Client.GetFromJsonAsync<OrderResponse>(url))!.Status);
        var attempts = await Client.GetFromJsonAsync<PaymentResponse[]>(url + "/payments");
        Assert.Collection(attempts!, p => Assert.False(p.Successful), p => Assert.True(p.Successful));
        Assert.All(attempts!, p => Assert.Equal(order.Total, p.Amount));
    }

    [Fact]
    public async Task InvalidPaymentRollsBackPaidStatus()
    {
        var order = await Place();
        await using var db = sql.Open();
        (await db.Orders.FindAsync(order.Id))!.Status = OrderStatus.Paid;
        db.Payments.Add(new Payment { OrderId = order.Id, Successful = true, Amount = 0 });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        await using var check = sql.Open();
        Assert.Equal(OrderStatus.PendingPayment, (await check.Orders.FindAsync(order.Id))!.Status);
        Assert.False(await check.Payments.AnyAsync(p => p.OrderId == order.Id));
    }

    [Fact]
    public async Task ConcurrentPaymentsHaveOneWinner()
    {
        var order = await Place();
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Pay(order.Id)));
        Assert.Single(results, r => r.StatusCode == Created);
        Assert.Equal(5, results.Count(r => r.StatusCode == Conflict));
        await using var db = sql.Open();
        Assert.Equal(OrderStatus.Paid, (await db.Orders.FindAsync(order.Id))!.Status);
        Assert.True((await db.Payments.SingleAsync(p => p.OrderId == order.Id)).Successful);
    }
}

public class OrderTests
{
    [Fact]
    public void TotalUsesAllLineQuantitiesAndSnapshotPrices()
    {
        var order = new Order { Items = [new() { Quantity = 3, UnitPrice = 1.25m }, new() { Quantity = 2, UnitPrice = 2m }] };
        Assert.Equal(7.75m, order.Total);
    }
}
