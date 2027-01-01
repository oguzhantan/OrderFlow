using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Api;
using OrderFlow.Application;
using StackExchange.Redis;

namespace OrderFlow.Tests;

public class CacheTests(SqlFixture sql) : IClassFixture<SqlFixture>
{
    private static ProductSnapshot Sample(int id) =>
        new(id, "Sample", 2, 5, true, DateTime.UtcNow, Convert.ToBase64String(new byte[8]));

    [Theory]
    [InlineData("Memory")]
    [InlineData("Redis")]
    public async Task ConcurrentMissLoadsOnceThenExpires(string mode)
    {
        await using var app = sql.Cached(mode, 1);
        var cache = app.Services.GetRequiredService<IProductCache>();
        int loads = 0;
        async Task<ProductSnapshot?> Load(CancellationToken ct)
        {
            Interlocked.Increment(ref loads);
            await Task.Delay(20, ct);
            return Sample(1001);
        }

        var calls = Enumerable.Range(0, 20).Select(_ => cache.GetAsync(1001, Load, default));
        Assert.All(await Task.WhenAll(calls), p => Assert.Equal(1001, p!.Id));
        Assert.Equal(1, loads);
        await Task.Delay(1250);
        await cache.GetAsync(1001, Load, default);
        Assert.Equal(2, loads);
    }

    [Theory]
    [InlineData("Memory", "127.0.0.1:16379")]
    [InlineData("Redis", "127.0.0.1:16379")]
    [InlineData("Redis", "127.0.0.1:1")]
    public async Task WritesEvictSnapshotsAndSurviveRedisOutage(string mode, string endpoint)
    {
        await using var app = sql.Cached(mode, redis: endpoint);
        using var client = app.CreateClient();
        var cache = app.Services.GetRequiredService<IProductCache>();
        if (mode == "Redis")
            Assert.Equal(endpoint.EndsWith(":16379"), app.Services.GetRequiredService<IConnectionMultiplexer>().IsConnected);

        var created = await client.PostAsJsonAsync("/api/products", new ProductRequest("Book", 3, 2));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var url = created.Headers.Location!;
        var first = (await client.GetFromJsonAsync<ProductResponse>(url))!;
        var edit = new ProductRequest("Updated", 7, 1, Version: first.Version);
        (await client.PutAsJsonAsync(url, edit)).EnsureSuccessStatusCode();
        var updated = (await client.GetFromJsonAsync<ProductResponse>(url))!;
        Assert.Equal(7, updated.Price);
        Assert.NotEqual(first.Version, updated.Version);

        // Inject a stale read model. Both the order price and stock must come from SQL.
        await cache.InvalidateAsync(first.Id);
        await cache.GetAsync(first.Id, _ => Task.FromResult<ProductSnapshot?>(Sample(first.Id)), default);
        var body = new { items = new[] { new ItemRequest(first.Id, 1) } };
        var response = await client.PostAsJsonAsync("/api/orders", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var order = (await response.Content.ReadFromJsonAsync<OrderResponse>())!;
        Assert.Equal(7, order.Total);
        Assert.Equal(0, (await client.GetFromJsonAsync<ProductResponse>(url))!.StockQuantity);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/orders", body)).StatusCode);
        var paid = await client.PostAsJsonAsync($"/api/orders/{order.Id}/payments", new { outcome = "success" });
        Assert.Equal(HttpStatusCode.Created, paid.StatusCode);
        var payment = (await paid.Content.ReadFromJsonAsync<PaymentResponse>())!;
        Assert.True(payment.Successful);
        Assert.Equal(7, payment.Amount);
        Assert.Equal("Paid", (await client.GetFromJsonAsync<OrderResponse>($"/api/orders/{order.Id}"))!.Status);
    }

    [Fact]
    public async Task UnavailableRedisFallsBackBeforeAnyInvalidation()
    {
        var response = await sql.Client.PostAsJsonAsync("/api/products", new ProductRequest("SQL only", 4, 3));
        response.EnsureSuccessStatusCode();
        await using var app = sql.Cached("Redis", redis: "127.0.0.1:1");
        using var client = app.CreateClient();
        var product = await client.GetFromJsonAsync<ProductResponse>(response.Headers.Location!);
        Assert.Equal("SQL only", product!.Name);
        Assert.False(app.Services.GetRequiredService<IConnectionMultiplexer>().IsConnected);
    }

    [Fact]
    public async Task CreatingProductInvalidatesExistingKey()
    {
        await using var app = sql.Cached("Memory");
        using var client = app.CreateClient();
        var cache = app.Services.GetRequiredService<IProductCache>();
        var initial = await client.PostAsJsonAsync("/api/products", new ProductRequest("First", 1, 1));
        var next = (await initial.Content.ReadFromJsonAsync<ProductResponse>())!.Id + 1;
        await cache.GetAsync(next, _ => Task.FromResult<ProductSnapshot?>(Sample(next)), default);
        var created = await client.PostAsJsonAsync("/api/products", new ProductRequest("Second", 2, 1));
        var product = await client.GetFromJsonAsync<ProductResponse>(created.Headers.Location!);
        Assert.Equal(next, product!.Id);
        Assert.Equal("Second", product.Name);
    }

    [Fact]
    public async Task RedisInvalidationFromSecondInstanceRejectsOldFill()
    {
        await using var reader = sql.Cached("Redis");
        await using var writer = sql.Cached("Redis");
        var first = reader.Services.GetRequiredService<IProductCache>();
        var second = writer.Services.GetRequiredService<IProductCache>();
        await first.GetAsync(9001, async _ =>
        {
            await second.InvalidateAsync(9001);
            return Sample(9001);
        }, default);
        var fresh = await first.GetAsync(9001, _ => Task.FromResult<ProductSnapshot?>(Sample(9001) with { Price = 9 }), default);
        Assert.Equal(9, fresh!.Price);
        Assert.Equal(fresh, await second.GetAsync(9001, _ => throw new Exception("Expected shared hit"), default));
    }
}
