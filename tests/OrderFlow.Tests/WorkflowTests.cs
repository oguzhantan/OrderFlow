using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Api;
using OrderFlow.Infrastructure;
using OrderFlow.Domain;
using OrderFlow.PaymentSimulator;
using OrderFlow.Payments;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Builder;
using static System.Net.HttpStatusCode;

namespace OrderFlow.Tests;

public class SqlFixture : IAsyncLifetime
{
    private readonly string database = "OrderFlowTest_" + Guid.NewGuid().ToString("N");
    private readonly WebApplicationFactory<Program> factory;
    private readonly string connection;
    private readonly string paymentConnection;
    public string Token { get; } = Guid.NewGuid().ToString("N");
    public WebApplication PaymentsApp { get; private set; } = null!;
    public HttpClient Client { get; private set; } = null!;
    public string LedgerPath => Path.Combine(AppContext.BaseDirectory, ".payment-ledger", database);
    public Microsoft.AspNetCore.Builder.WebApplication SimulatorApp { get; private set; } = null!;
    public Ledger Ledger => SimulatorApp.Services.GetRequiredService<Ledger>();

    public SqlFixture()
    {
        var settings = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ConnectionStrings__Orders"));
        if (settings.DataSource != "127.0.0.1,14335" || settings.UserID != "sa")
            throw new InvalidOperationException("Use . .\\local.ps1 Admin in a dedicated test shell.");
        settings.InitialCatalog = database;
        connection = settings.ConnectionString;
        settings.InitialCatalog = database + "_Payments";
        paymentConnection = settings.ConnectionString;
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.UseSetting("ConnectionStrings:Orders", connection)
                .UseSetting("Payments:Url", PaymentsApp.Urls.Single())
                .UseSetting("Payments:Token", Token)
                .UseSetting("Kafka:BootstrapServers", "")
                .UseSetting("Rabbit:Enabled", "false")
                .UseSetting("ProductCache:Mode", "Off")
                // This shared client must not recover attempts belonging to a stopped test host.
                .ConfigureTestServices(services =>
                {
                    var registration = services.Single(x => x.ImplementationType == typeof(ReconciliationWorker));
                    services.Remove(registration);
                }));
    }

    public OrderFlowDb Open() => new(new DbContextOptionsBuilder<OrderFlowDb>().UseSqlServer(connection).Options);

    public PaymentDb OpenPayments() => new(new DbContextOptionsBuilder<PaymentDb>().UseSqlServer(paymentConnection).Options);

    public WebApplicationFactory<Program> WithPayments(string url) =>
        factory.WithWebHostBuilder(host => host.UseSetting("Payments:Url", url)
            .ConfigureTestServices(services => services.AddHostedService<ReconciliationWorker>()));

    public WebApplicationFactory<Program> WithBroker(string prefix, int port) =>
        factory.WithWebHostBuilder(host => host.UseSetting("Rabbit:Enabled", "true")
            .UseSetting("Rabbit:Prefix", prefix).UseSetting("Rabbit:Port", port.ToString())
            .ConfigureTestServices(services => services.AddHostedService<ReconciliationWorker>()));

    public async Task<WebApplication> StartPayments(string? provider = null, string? prefix = null,
        string? kafka = null, string? topic = null)
    {
        var app = PaymentHost.Build([], builder =>
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration["ConnectionStrings:Payments"] = paymentConnection;
            builder.Configuration["Payments:Token"] = Token;
            builder.Configuration["Kafka:BootstrapServers"] = kafka;
            builder.Configuration["Kafka:Topic"] = topic;
            builder.Configuration["Rabbit:Enabled"] = prefix == null ? "false" : "true";
            builder.Configuration["Rabbit:Prefix"] = prefix;
            builder.Configuration["PaymentProvider:Url"] = provider ?? SimulatorApp.Urls.Single();
        });
        await app.StartAsync();
        return app;
    }

    public WebApplicationFactory<Program> Cached(string mode, int ttl = 60, string redis = "127.0.0.1:16379") =>
        factory.WithWebHostBuilder(host => host.UseSetting("ProductCache:Mode", mode)
            .UseSetting("ProductCache:TtlSeconds", ttl.ToString())
            .UseSetting("ConnectionStrings:Redis", redis));

    public async Task InitializeAsync()
    {
        await using var db = Open();
        await db.Database.MigrateAsync();
        await using var payments = OpenPayments();
        await payments.Database.MigrateAsync();
        SimulatorApp = Simulator.Build(LedgerPath);
        await SimulatorApp.StartAsync();
        PaymentsApp = await StartPayments();
        Client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var apiDb = scope.ServiceProvider.GetRequiredService<OrderFlowDb>();
        Assert.Equal(database, apiDb.Database.GetDbConnection().Database);
    }

    public async Task DisposeAsync()
    {
        await factory.DisposeAsync();
        if (PaymentsApp is not null) await PaymentsApp.DisposeAsync();
        if (SimulatorApp is not null) await SimulatorApp.DisposeAsync();
        await using var payments = OpenPayments();
        if (payments.Database.GetDbConnection().Database == database + "_Payments")
            await payments.Database.EnsureDeletedAsync();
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
    public async Task ValidationErrorsAndPaymentFieldsKeepTheirPublicShape()
    {
        var invalid = await Client.PostAsJsonAsync("/api/products", new ProductRequest("Book", 1.234m, 1));
        Assert.Equal(BadRequest, invalid.StatusCode);
        Assert.Equal("application/problem+json", invalid.Content.Headers.ContentType?.MediaType);
        var problem = await invalid.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("Use at most two decimal places.", problem.GetProperty("errors").GetProperty("Price")[0].GetString());

        var order = await Place();
        var response = await Pay(order.Id);
        Assert.Equal(Created, response.StatusCode);
        Assert.EndsWith($"/api/orders/{order.Id}/payments", response.Headers.Location!.AbsolutePath);
        var receipt = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal(new[] { "amount", "createdAt", "id", "orderId", "successful" },
            receipt.EnumerateObject().Select(p => p.Name).Order());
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
    public async Task MultiLineOrderReservesBothProductsAndChargesSnapshotTotal()
    {
        var first = await Product(2);
        var second = await Product(4);
        var response = await Buy(new(second.Id, 3), new(first.Id, 2));
        Assert.Equal(Created, response.StatusCode);
        var order = await Client.GetFromJsonAsync<OrderResponse>(response.Headers.Location!);
        Assert.Equal("PendingPayment", order!.Status);
        Assert.Equal(new[] { first.Id, second.Id }, order.Items.Select(i => i.ProductId));
        Assert.Equal(51.25m, order.Total);
        var payment = await Pay(order.Id);
        Assert.Equal(Created, payment.StatusCode);
        Assert.Equal(order.Total, (await payment.Content.ReadFromJsonAsync<PaymentResponse>())!.Amount);
        await using var db = sql.Open();
        Assert.Equal(0, (await db.Products.FindAsync(first.Id))!.StockQuantity);
        Assert.Equal(1, (await db.Products.FindAsync(second.Id))!.StockQuantity);
    }

    [Fact]
    public async Task MissingResourcesReturnProblemDetails()
    {
        foreach (var url in new[] { "/api/products/0", "/api/orders/0", "/api/orders/0/payments" })
        {
            var response = await Client.GetAsync(url);
            Assert.Equal(NotFound, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        }
        Assert.Equal(NotFound, (await Pay(0)).StatusCode);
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
        var mixed = await Buy(new(p.Id, 6), new(int.MaxValue, 1));
        Assert.Equal(Conflict, mixed.StatusCode);
        Assert.Equal("application/problem+json", mixed.Content.Headers.ContentType?.MediaType);
        Assert.Equal(count, await db.Orders.CountAsync());
        Assert.Equal(5, (await db.Products.FindAsync(p.Id))!.StockQuantity);
    }

    [Fact]
    public async Task StaleStockRollsBackEntireSave()
    {
        var a = await Product();
        var b = await Product();
        await using var stale = sql.Open();
        var first = (await stale.Products.FindAsync(a.Id))!;
        var second = (await stale.Products.FindAsync(b.Id))!;
        stale.Orders.Add(Order.Place([(a.Id, 1), (b.Id, 1)], new Dictionary<int, Product>
        {
            [a.Id] = first,
            [b.Id] = second
        }));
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
    public async Task InvalidPaymentPreservesUnresolvedOrder()
    {
        var order = await Place();
        await using var db = sql.Open();
        var pending = await db.Orders.Include(o => o.Items).SingleAsync(o => o.Id == order.Id);
        var key = pending.BeginPayment("success");
        await db.SaveChangesAsync();
        await using var payments = sql.OpenPayments();
        payments.Payments.Add(new Payment { Key = key, OrderId = order.Id, Amount = 0, Scenario = "success" });
        await Assert.ThrowsAsync<DbUpdateException>(() => payments.SaveChangesAsync());

        await using var check = sql.Open();
        Assert.Equal(OrderStatus.PendingPayment, (await check.Orders.FindAsync(order.Id))!.Status);
        Assert.Equal(key, (await check.Orders.FindAsync(order.Id))!.PendingPaymentKey);
        Assert.False(await payments.Payments.AnyAsync(p => p.OrderId == order.Id));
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
        await using var payments = sql.OpenPayments();
        Assert.True((await payments.Payments.SingleAsync(p => p.OrderId == order.Id)).Successful);
    }
}

public class OrderTests
{
    [Fact]
    public void TotalUsesAllLineQuantitiesAndSnapshotPrices()
    {
        var first = new Product("A", 1.25m, 3, true);
        var second = new Product("B", 2m, 2, true);
        var order = Order.Place([(1, 3), (2, 2)], new Dictionary<int, Product> { [1] = first, [2] = second });
        Assert.Equal(7.75m, order.Total);
    }

    [Fact]
    public void RejectedReservationDoesNotMutateEarlierLines()
    {
        var stock = new Dictionary<int, Product> { [1] = new("A", 1, 3, true), [2] = new("B", 2, 0, true) };
        Assert.Throws<ConflictException>(() => Order.Place([(1, 2), (2, 1)], stock));
        Assert.Throws<InvalidInputException>(() => Order.Place([(1, 2), (1, 2)], stock));
        Assert.Throws<MissingProductException>(() => Order.Place([(1, 1), (3, 1)], stock));
        Assert.Equal(3, stock[1].StockQuantity);
    }

    [Fact]
    public void RetryUsesOriginalPriceAndPaidOrderRejectsFurtherAttempts()
    {
        var product = new Product("A", 3, 5, true);
        var order = Order.Place([(1, 2)], new Dictionary<int, Product> { [1] = product });
        product.Update("A", 42, 3, true, product.Version);
        order.RecordPayment(order.BeginPayment("failure"), false);
        Assert.Equal(OrderStatus.PendingPayment, order.Status);
        Assert.Equal(6m, order.Total);
        order.RecordPayment(order.BeginPayment("success"), true);
        Assert.Equal(OrderStatus.Paid, order.Status);
        Assert.Throws<ConflictException>(() => order.BeginPayment("failure"));
    }
}
