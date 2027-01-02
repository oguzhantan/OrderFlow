using OrderFlow.Infrastructure;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Api;
using OrderFlow.Domain;
using OrderFlow.Messaging;
using OrderFlow.Payments;
using RabbitMQ.Client;
using static System.Net.HttpStatusCode;

namespace OrderFlow.Tests;

public sealed partial class MessagingTests(SqlFixture sql) : IClassFixture<SqlFixture>, IAsyncLifetime
{
    private readonly string prefix = "test." + Guid.NewGuid().ToString("N");
    private readonly int port = int.Parse(Environment.GetEnvironmentVariable("Rabbit__Port") ?? "15673");
    private IConnection connection = null!;
    private IChannel channel = null!;
    private Topology Routes => new(prefix);

    public async Task InitializeAsync()
    {
        var factory = new ConnectionFactory
        {
            HostName = "127.0.0.1", Port = port, UserName = "orderflow",
            Password = Environment.GetEnvironmentVariable("Rabbit__Password")!
        };
        connection = await factory.CreateConnectionAsync();
        channel = await connection.CreateChannelAsync();
        await Routes.DeclareAsync(channel, default);
    }

    public async Task DisposeAsync()
    {
        if (channel is not null && channel.IsOpen)
        {
            foreach (var queue in new[] { Routes.Requests, Routes.Results, Routes.Exchange + ".delay", Routes.DeadQueue })
                await channel.QueueDeleteAsync(queue, false, false);
            foreach (var exchange in new[] { Routes.Exchange, Routes.RetryExchange, Routes.DeadExchange })
                await channel.ExchangeDeleteAsync(exchange);
        }
        if (connection is not null) await connection.DisposeAsync();
    }

    private static async Task Until(Func<Task<bool>> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!await done())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Message processing did not converge.");
            await Task.Delay(100);
        }
    }

    private static Task Ready(IServiceProvider services) =>
        Until(() => Task.FromResult(services.GetRequiredService<PaymentBus>().Ready));

    private async Task<int> Place()
    {
        var product = await sql.Client.PostAsJsonAsync("/api/products", new ProductRequest("Async", 5, 2));
        var id = (await product.Content.ReadFromJsonAsync<ProductResponse>())!.Id;
        var order = await sql.Client.PostAsJsonAsync("/api/orders", new { items = new[] { new ItemRequest(id, 2) } });
        return (await order.Content.ReadFromJsonAsync<OrderResponse>())!.Id;
    }

    private static Task<HttpResponseMessage> Queue(HttpClient client, int id, string outcome = "success") =>
        client.PostAsJsonAsync($"/api/orders/{id}/payments/async", new { outcome });

    private async Task<Order> Read(int id)
    {
        await using var db = sql.Open();
        return await db.Orders.SingleAsync(o => o.Id == id);
    }

    [Fact]
    public async Task RabbitDeliveryPublishesAnalyticsOnlyOncePerCommittedChange()
    {
        await using var stream = new TestStream();
        await stream.CreateAsync();
        await using var orders = sql.WithBroker(prefix, port).WithWebHostBuilder(host =>
            host.UseSetting("Kafka:BootstrapServers", TestStream.Servers).UseSetting("Kafka:Topic", stream.Topic));
        using var client = orders.CreateClient();
        await Ready(orders.Services);
        int id = await StreamingTests.Place(client);
        Assert.Equal(Accepted, (await Queue(client, id)).StatusCode);
        Assert.Equal(Accepted, (await Queue(client, id)).StatusCode);
        await using var payment = await sql.StartPayments(prefix: prefix, kafka: TestStream.Servers, topic: stream.Topic);
        await Until(async () => (await Read(id)).Status == OrderStatus.Paid);
        var facts = stream.Read(id, 3);
        Assert.Equal(new[] { "OrderCreated", "OrderPaid", "PaymentSucceeded" }, facts.Select(e => e.EventType).Order());
    }

    [Fact]
    public async Task MissingBindingLeavesDurableRequestUntilRoutingRecovers()
    {
        await using var orders = sql.WithBroker(prefix, port);
        using var client = orders.CreateClient();
        await Ready(orders.Services);
        var id = await Place();
        await channel.QueueUnbindAsync(Routes.Requests, Routes.Exchange, "payment.requested");
        Assert.Equal(Accepted, (await Queue(client, id)).StatusCode);
        var key = (await Read(id)).PendingPaymentKey!.Value;
        await using var db = sql.Open();
        await Until(() => db.Set<OutboxEntry>().AnyAsync(x => x.OrderId == id && x.Attempts > 0 && x.Lease == null));
        await Routes.DeclareAsync(channel, default);
        await Until(async () => await channel.MessageCountAsync(Routes.Requests) == 1);
        Assert.Equal(key, (await Read(id)).PendingPaymentKey);
    }

    [Fact]
    public async Task StaleDeclineCannotClearNewReservationAndInvalidAmountIsDeadLettered()
    {
        await using var orders = sql.WithBroker(prefix, port);
        using var client = orders.CreateClient();
        await Ready(orders.Services);
        var bus = orders.Services.GetRequiredService<PaymentBus>();
        int id = await Place();
        Assert.Equal(Accepted, (await Queue(client, id)).StatusCode);
        var key = (await Read(id)).PendingPaymentKey!.Value;
        await bus.PublishAsync(new PaymentFailed(Guid.NewGuid(), id, 10), default);
        await bus.PublishAsync(new PaymentSucceeded(key, id, 11), default);
        await Until(async () => await channel.MessageCountAsync(Routes.DeadQueue) == 1);
        Assert.Equal(key, (await Read(id)).PendingPaymentKey);
        Assert.Equal(OrderStatus.PendingPayment, (await Read(id)).Status);
    }

    [Fact]
    public async Task DuplicateRequestsAndStaleResultsCannotChargeTwice()
    {
        await using var orders = sql.WithBroker(prefix, port);
        using var client = orders.CreateClient();
        await Ready(orders.Services);
        int id = await Place();
        var first = await Queue(client, id);
        Assert.Equal(Accepted, first.StatusCode);
        var key = (await Read(id)).PendingPaymentKey!.Value;
        Assert.Equal(Accepted, (await Queue(client, id)).StatusCode);
        Assert.Equal(Conflict, (await Queue(client, id, "failure")).StatusCode);
        await orders.Services.GetRequiredService<PaymentBus>()
            .PublishAsync(new PaymentRequested(key, id, 10, "success"), default);
        await Until(async () => await channel.MessageCountAsync(Routes.Requests) == 2);
        await using var worker = await sql.StartPayments(prefix: prefix);
        await Until(async () => (await Read(id)).Status == OrderStatus.Paid);
        await orders.Services.GetRequiredService<PaymentBus>().PublishAsync(new PaymentFailed(key, id, 10), default);
        await Until(async () => await channel.MessageCountAsync(Routes.Results) == 0);
        Assert.Equal(OrderStatus.Paid, (await Read(id)).Status);
        Assert.Equal(1, sql.Ledger.Requests(key));
        await using var db = sql.OpenPayments();
        Assert.Single(await db.Payments.Where(p => p.OrderId == id).ToListAsync());
        Assert.True(await db.Set<InboxEntry>().AnyAsync(x => x.MessageId == new PaymentRequested(key, id, 10, "success").MessageId));
        await using var orderDb = sql.Open();
        var result = new PaymentSucceeded(key, id, 10);
        await orders.Services.GetRequiredService<PaymentBus>().PublishAsync(result, default);
        Assert.True(await orderDb.Set<InboxEntry>().AnyAsync(x => x.MessageId == result.MessageId));
        Assert.Single(await orderDb.Set<OutboxEntry>().Where(x => x.OrderId == id && x.Route == "OrderPaid").ToListAsync());
    }

    [Fact]
    public async Task KilledPaymentProcessResumesAfterProviderRecordedCharge()
    {
        await using var orders = sql.WithBroker(prefix, port);
        using var client = orders.CreateClient();
        await Ready(orders.Services);
        int id = await Place();
        Assert.Equal(Accepted, (await Queue(client, id, "slow")).StatusCode);
        var key = (await Read(id)).PendingPaymentKey!.Value;
        await using var db = sql.OpenPayments();
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("OrderFlow.Payments.dll");
        start.Environment.Remove("ConnectionStrings__Orders");
        start.Environment["ConnectionStrings__Payments"] = db.Database.GetConnectionString();
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        start.Environment["PaymentProvider__Url"] = sql.SimulatorApp.Urls.Single();
        start.Environment["Payments__Token"] = sql.Token;
        start.Environment["Rabbit__Enabled"] = "true";
        start.Environment["Rabbit__Prefix"] = prefix;
        using var worker = Process.Start(start)!;
        try
        {
            await Until(() => Task.FromResult(worker.HasExited ||
                File.Exists(Path.Combine(sql.LedgerPath, $"{key:N}.json"))));
            Assert.False(worker.HasExited);
        }
        finally
        {
            if (!worker.HasExited) worker.Kill();
            await worker.WaitForExitAsync();
        }
        Assert.Null((await db.Payments.AsNoTracking().SingleAsync(p => p.Key == key)).Successful);
        await Until(async () => await channel.MessageCountAsync(Routes.Requests) == 1);
        await using var replacement = await sql.StartPayments(prefix: prefix);
        await Until(async () => (await Read(id)).Status == OrderStatus.Paid);
        Assert.True((await db.Payments.SingleAsync(p => p.OrderId == id)).Successful);
        Assert.Equal(4, sql.Ledger.Requests(key));
    }

    [Fact]
    public async Task CrashAfterPaymentCommitRedeliversWithoutSecondCharge()
    {
        await using var orders = sql.WithBroker(prefix, port);
        using var client = orders.CreateClient();
        await Ready(orders.Services);
        int id = await Place();
        Assert.Equal(Accepted, (await Queue(client, id)).StatusCode);
        var key = (await Read(id)).PendingPaymentKey!.Value;
        await Until(async () => await channel.MessageCountAsync(Routes.Requests) == 1);
        await using (var crashed = await connection.CreateChannelAsync())
        {
            var delivery = await crashed.BasicGetAsync(Routes.Requests, false);
            Assert.NotNull(delivery);
            Assert.True(delivery.BasicProperties.Persistent);
            using var internalClient = new HttpClient();
            internalClient.DefaultRequestHeaders.Add("X-OrderFlow-Key", sql.Token);
            var receipt = await internalClient.PostAsJsonAsync(sql.PaymentsApp.Urls.Single() + "/internal/payments",
                new ChargeRequest(key, id, 10, "success"));
            Assert.Equal(OK, receipt.StatusCode);
            // Simulate consumer loss after the real processor committed, before result publication or ACK.
            await crashed.AbortAsync();
        }
        await Until(async () => await channel.MessageCountAsync(Routes.Requests) == 1);
        var replay = await channel.BasicGetAsync(Routes.Requests, false);
        Assert.True(replay!.Redelivered);
        await channel.BasicNackAsync(replay.DeliveryTag, false, true);
        await using var worker = await sql.StartPayments(prefix: prefix);
        await Until(async () => (await Read(id)).Status == OrderStatus.Paid);
        Assert.Equal(1, sql.Ledger.Requests(key));
    }

    [Fact]
    public async Task DeclineReleasesReservationAndUnknownCanRecoverOnDelayedRetry()
    {
        await using var orders = sql.WithBroker(prefix, port);
        using var client = orders.CreateClient();
        await Ready(orders.Services);
        int id = await Place();
        Assert.Equal(Accepted, (await Queue(client, id, "failure")).StatusCode);
        await using var worker = await sql.StartPayments(prefix: prefix);
        await Until(async () => (await Read(id)).PendingPaymentKey == null);
        Assert.Equal(OrderStatus.PendingPayment, (await Read(id)).Status);
        Assert.Equal(Accepted, (await Queue(client, id, "outage")).StatusCode);
        var key = (await Read(id)).PendingPaymentKey!.Value;
        await Until(async () => await channel.MessageCountAsync(Routes.Exchange + ".delay") > 0);
        Assert.Equal(key, (await Read(id)).PendingPaymentKey);
        await Until(async () => (await Read(id)).Status == OrderStatus.Paid);
        Assert.Equal(4, sql.Ledger.Requests(key));
        var attempts = await client.GetFromJsonAsync<PaymentResponse[]>($"/api/orders/{id}/payments");
        Assert.Collection(attempts!, p => Assert.False(p.Successful), p => Assert.True(p.Successful));
    }

    [Fact]
    public async Task UnknownGoesToDeadLetterQueueAndHttpCanResume()
    {
        await using var orders = sql.WithBroker(prefix, port);
        using var client = orders.CreateClient();
        await Ready(orders.Services);
        int id = await Place();
        Assert.Equal(Accepted, (await Queue(client, id)).StatusCode);
        await using var worker = await sql.StartPayments("http://127.0.0.1:1/", prefix);
        await Until(async () => await channel.MessageCountAsync(Routes.DeadQueue) == 1);
        var dead = await channel.BasicGetAsync(Routes.DeadQueue, true);
        var message = JsonSerializer.Deserialize<PaymentRequested>(dead!.Body.Span)!;
        Assert.Equal(3, dead.BasicProperties.Headers!["attempt"]);
        Assert.Equal(message.Key, (await Read(id)).PendingPaymentKey);
        Assert.Empty((await client.GetFromJsonAsync<PaymentResponse[]>($"/api/orders/{id}/payments"))!);
        var replay = await client.PostAsJsonAsync($"/api/orders/{id}/payments", new { outcome = "success" });
        Assert.Equal(Created, replay.StatusCode);
        Assert.Equal(OrderStatus.Paid, (await Read(id)).Status);
    }

    [Fact]
    public async Task LostRabbitSuccessRecoveredFromPaymentHistoryWithSameKey()
    {
        int id = await Place();
        await using (var orders = sql.WithBroker(prefix, port))
        {
            using var client = orders.CreateClient();
            Assert.Equal(Accepted, (await Queue(client, id)).StatusCode);
            await Until(async () => await channel.MessageCountAsync(Routes.Requests) == 1);
        }
        var key = (await Read(id)).PendingPaymentKey!.Value;
        await using var worker = await sql.StartPayments(prefix: prefix);
        await Until(async () => await channel.MessageCountAsync(Routes.Results) == 1);
        var lost = await channel.BasicGetAsync(Routes.Results, true);
        Assert.Equal("payment.succeeded", lost!.RoutingKey);
        Assert.Equal(key, (await Read(id)).PendingPaymentKey);
        await using var db = sql.Open();
        await db.Orders.Where(o => o.Id == id).ExecuteUpdateAsync(s => s.SetProperty(o => o.ReconcileAt, DateTime.UtcNow));
        await using var replacement = sql.WithBroker(prefix, port);
        using var resumed = replacement.CreateClient();
        await Until(async () => (await Read(id)).Status == OrderStatus.Paid);
        Assert.Equal(1, sql.Ledger.Requests(key));
    }

    [Fact]
    public async Task ConfirmedRequestSurvivesPublisherRestart()
    {
        int id = await Place();
        await using (var publisher = sql.WithBroker(prefix, port))
        {
            using var client = publisher.CreateClient();
            await Ready(publisher.Services);
            Assert.Equal(Accepted, (await Queue(client, id)).StatusCode);
        }
        var key = (await Read(id)).PendingPaymentKey!.Value;
        await using var orders = sql.WithBroker(prefix, port);
        using var recovered = orders.CreateClient();
        await Ready(orders.Services);

        int? offlineOrder = null;
        // The opt-in fault lab targets only the temporary broker created by broker-restart.ps1.
        if (Environment.GetEnvironmentVariable("ORDERFLOW_TEST_BROKER") is { } suffix &&
            Guid.TryParseExact(suffix, "N", out var isolated))
        {
            async Task Control(string command)
            {
                var start = new ProcessStartInfo("docker") { UseShellExecute = false, CreateNoWindow = true };
                foreach (var arg in new[] { "exec", $"orderflow-lab-{isolated:N}", "rabbitmqctl", command })
                    start.ArgumentList.Add(arg);
                using var process = Process.Start(start)!;
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
                Assert.Equal(0, process.ExitCode);
            }

            await Control("stop_app");
            try
            {
                await Until(() => Task.FromResult(!orders.Services.GetRequiredService<PaymentBus>().Ready));
                Assert.Equal(Accepted, (await Queue(recovered, id)).StatusCode);
                Assert.Equal(key, (await Read(id)).PendingPaymentKey);
                offlineOrder = await Place();
                Assert.Equal(Accepted, (await Queue(recovered, offlineOrder.Value)).StatusCode);
                Assert.Equal(OK, (await recovered.GetAsync("/health/ready")).StatusCode);
                await using var db = sql.Open();
                Assert.True(await db.Set<OutboxEntry>().AnyAsync(x => x.OrderId == offlineOrder &&
                    x.Route == "payment.requested" && x.PublishedAt == null));
                // Let both the backlog sampler and the OTLP exporter observe the outage.
                if (Environment.GetEnvironmentVariable("Telemetry__Metrics") != null) await Task.Delay(11000);
            }
            finally { await Control("start_app"); }
            await Ready(orders.Services);
        }

        await using var worker = await sql.StartPayments(prefix: prefix);
        await Until(async () => (await Read(id)).Status == OrderStatus.Paid);
        Assert.Equal(1, sql.Ledger.Requests(key));
        if (offlineOrder.HasValue)
            await Until(async () => (await Read(offlineOrder.Value)).Status == OrderStatus.Paid);
    }

    [Fact]
    public async Task BrokerUnavailableAcceptsAndReplaysWithoutAnotherPost()
    {
        int id = await Place();
        await using var offline = sql.WithBroker(prefix, 1);
        using var unavailable = offline.CreateClient();
        Assert.Equal(Accepted, (await Queue(unavailable, id)).StatusCode);
        var key = (await Read(id)).PendingPaymentKey!.Value;
        await using var orders = sql.WithBroker(prefix, port);
        using var client = orders.CreateClient();
        await Ready(orders.Services);
        await Until(async () => await channel.MessageCountAsync(Routes.Requests) == 1);
        var delivery = await channel.BasicGetAsync(Routes.Requests, true);
        Assert.Equal(key, JsonSerializer.Deserialize<PaymentRequested>(delivery!.Body.Span)!.Key);
    }
}
