using System.Diagnostics;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Api;
using OrderFlow.Domain;
using OrderFlow.Infrastructure;
using OrderFlow.Messaging;
using OrderFlow.Payments;
using static System.Net.HttpStatusCode;

namespace OrderFlow.Tests;

public sealed class ConsistencyTests(SqlFixture sql) : IClassFixture<SqlFixture>
{
    [Fact]
    public async Task DeclineAllowsOneCompensationAndBlocksFurtherCharges()
    {
        var id = await StreamingTests.Place(sql.Client);
        var path = $"/api/orders/{id}";
        var order = await sql.Client.GetFromJsonAsync<OrderResponse>(path);
        var product = order!.Items.Single().ProductId;
        var declined = await sql.Client.PostAsJsonAsync(path + "/payments", new { outcome = "failure" });
        Assert.Equal(Created, declined.StatusCode);
        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => sql.Client.PostAsync(path + "/cancel", null)));
        Assert.Contains(results, r => r.StatusCode == OK);
        Assert.All(results, r => Assert.True(r.StatusCode is OK or Conflict));
        Assert.Equal(OK, (await sql.Client.PostAsync(path + "/cancel", null)).StatusCode);
        Assert.Equal(Conflict, (await sql.Client.PostAsJsonAsync(path + "/payments", new { outcome = "success" })).StatusCode);
        await using var db = sql.Open();
        Assert.Equal(2, (await db.Products.FindAsync(product))!.StockQuantity);
        Assert.Equal(OrderStatus.Cancelled, (await db.Orders.FindAsync(id))!.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingSagaResumesAfterRestartWithOrWithoutLostReceipt(bool loseReceipt)
    {
        var id = await StreamingTests.Place(sql.Client);
        var path = $"/api/orders/{id}";
        await using (var offline = sql.WithPayments("http://127.0.0.1:1"))
        {
            using var client = offline.CreateClient();
            Assert.Equal(ServiceUnavailable, (await client.PostAsJsonAsync(path + "/payments", new { outcome = "success" })).StatusCode);
            Assert.Equal(Conflict, (await client.PostAsync(path + "/cancel", null)).StatusCode);
        }

        await using var db = sql.Open();
        var key = (await db.Orders.AsNoTracking().SingleAsync(x => x.Id == id)).PendingPaymentKey!.Value;
        if (loseReceipt)
        {
            using var http = new HttpClient();
            http.DefaultRequestHeaders.Add("X-OrderFlow-Key", sql.Token);
            Assert.Equal(OK, (await http.PostAsJsonAsync(sql.PaymentsApp.Urls.Single() + "/internal/payments",
                new ChargeRequest(key, id, 14, "success"))).StatusCode);
        }

        // Advance only this attempt's deadline. No second payment request from the client.
        await db.Orders.Where(o => o.Id == id).ExecuteUpdateAsync(s => s.SetProperty(o => o.ReconcileAt, DateTime.UtcNow));
        await using var replacement = sql.WithPayments(sql.PaymentsApp.Urls.Single());
        using var restarted = replacement.CreateClient();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!await db.Orders.AnyAsync(o => o.Id == id && o.Status == OrderStatus.Paid))
            await Task.Delay(100, limit.Token);
        Assert.Equal(Conflict, (await restarted.PostAsync(path + "/cancel", null)).StatusCode);
        Assert.Equal(1, sql.Ledger.Requests(key));
        Assert.Single(await db.Set<OutboxEntry>().Where(x => x.OrderId == id && x.Route == "OrderPaid").ToListAsync());
    }

    [Fact]
    public async Task CommitSurvivesPublisherLossAndOnlyOneReplicaClaims()
    {
        var id = await StreamingTests.Place(sql.Client);
        await using var db = sql.Open();
        var row = await db.Set<OutboxEntry>().AsNoTracking().SingleAsync(x => x.OrderId == id);
        Assert.Null(row.PublishedAt);
        // Restrict contenders to this test's committed record.
        var target = "kafka/test." + Guid.NewGuid().ToString("N");
        await db.Set<OutboxEntry>().Where(x => x.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Destination, target));
        async Task<OutboxEntry?> Claim()
        {
            await using var replica = sql.Open();
            return await OutboxPublisher<OrderFlowDb>.ClaimAsync(replica, target, default);
        }
        var claims = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Claim()));
        var winner = Assert.Single(claims, x => x != null);
        Assert.Equal(row.MessageId, winner!.MessageId);
        await db.Set<OutboxEntry>().Where(x => x.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Due, DateTime.UtcNow));
        var recovered = await Claim();
        Assert.NotEqual(winner.Lease, recovered!.Lease);
        Assert.Equal(winner.MessageId, recovered.MessageId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublisherKilledBeforeOrAfterKafkaConfirmationPreservesEvent(bool afterPublish)
    {
        await using var stream = new TestStream();
        await stream.CreateAsync();
        await using var db = sql.Open();
        var target = "kafka/" + stream.Topic;
        await using var initial = sql.WithPayments(sql.PaymentsApp.Urls.Single())
            .WithWebHostBuilder(b => b.UseSetting("Kafka:Topic", stream.Topic));
        using var client = initial.CreateClient();
        var id = await StreamingTests.Place(client);
        // Hold the completion UPDATE open after the broker ACK until the process is killed.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER PauseCompletion ON dbo.Outbox AFTER UPDATE AS
            BEGIN
                IF UPDATE(PublishedAt) WAITFOR DELAY '00:01:00';
            END
            """);
        var start = new ProcessStartInfo("dotnet", "OrderFlow.Api.dll")
        {
            WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true
        };
        start.Environment.Remove("ConnectionStrings__Payments");
        start.Environment["ConnectionStrings__Orders"] = db.Database.GetConnectionString();
        start.Environment["Payments__Token"] = sql.Token;
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        start.Environment["Rabbit__Enabled"] = "false";
        start.Environment["Kafka__BootstrapServers"] = afterPublish ? TestStream.Servers : "127.0.0.1:1";
        start.Environment["Kafka__Topic"] = stream.Topic;
        start.Environment["ProductCache__Mode"] = "Off";
        using var process = Process.Start(start)!;
        try
        {
            if (afterPublish) Assert.Single(stream.Read(id, 1));
            else
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (!await db.Set<OutboxEntry>().AnyAsync(x => x.OrderId == id && x.Lease != null))
                    await Task.Delay(50, limit.Token);
            }
            Assert.False(process.HasExited);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER dbo.PauseCompletion");
        }
        var pending = db.Set<OutboxEntry>().Where(x => x.Destination == target && x.PublishedAt == null);
        Assert.Equal(1, await pending.ExecuteUpdateAsync(s => s.SetProperty(x => x.Due, DateTime.UtcNow)));
        await using var replacement = initial.WithWebHostBuilder(b => b.UseSetting("Kafka:BootstrapServers", TestStream.Servers));
        using var resumed = replacement.CreateClient();
        var copies = stream.Read(id, afterPublish ? 2 : 1, distinct: 1);
        Assert.Equal(copies[0], copies[^1]);
        Assert.False(await pending.AnyAsync());
    }

    [Fact]
    public async Task CommittedOrderReachesKafkaAfterPublisherRestart()
    {
        await using var stream = new TestStream();
        await stream.CreateAsync();
        var lab = Guid.TryParseExact(Environment.GetEnvironmentVariable("ORDERFLOW_KAFKA_LAB"), "N", out var suffix);
        async Task Broker(string action)
        {
            Assert.Equal("127.0.0.1:29092", TestStream.Servers);
            var info = new ProcessStartInfo("docker", $"{action} orderflow-lab-{suffix:N}-kafka-1")
                { UseShellExecute = false, CreateNoWindow = true };
            using var process = Process.Start(info)!;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
            Assert.Equal(0, process.ExitCode);
        }

        if (lab) await Broker("stop");
        int id;
        try
        {
            await using var offline = sql.WithPayments(sql.PaymentsApp.Urls.Single()).WithWebHostBuilder(b =>
                b.UseSetting("Kafka:Topic", stream.Topic).UseSetting("Kafka:BootstrapServers",
                    lab ? TestStream.Servers : "127.0.0.1:1"));
            using var client = offline.CreateClient();
            id = await StreamingTests.Place(client);
            await using var db = sql.Open();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!await db.Set<OutboxEntry>().AnyAsync(x => x.OrderId == id && x.Attempts > 0 &&
                x.PublishedAt == null && x.Lease == null))
                await Task.Delay(150, limit.Token);
        }
        finally
        {
            if (lab) await Broker("start");
        }

        await using var replacement = sql.WithPayments(sql.PaymentsApp.Urls.Single()).WithWebHostBuilder(b =>
            b.UseSetting("Kafka:Topic", stream.Topic).UseSetting("Kafka:BootstrapServers", TestStream.Servers));
        using var resumed = replacement.CreateClient();
        Assert.Equal("OrderCreated", Assert.Single(stream.Read(id, 1)).EventType);
    }
}
