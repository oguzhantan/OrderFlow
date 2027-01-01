using System.Net.Http.Json;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OrderFlow.Analytics;
using OrderFlow.Api;
using OrderFlow.Streaming;
using static System.Net.HttpStatusCode;

namespace OrderFlow.Tests;

internal sealed class TestStream : IAsyncDisposable
{
    public static string Servers => Environment.GetEnvironmentVariable("ORDERFLOW_TEST_KAFKA") ?? "127.0.0.1:19092";
    public string Topic { get; } = "test.orderflow." + Guid.NewGuid().ToString("N");
    private readonly IAdminClient admin = new AdminClientBuilder(new AdminClientConfig
    {
        BootstrapServers = Servers, SocketTimeoutMs = 10000
    }).Build();

    public Task CreateAsync() => admin.CreateTopicsAsync([new TopicSpecification
    {
        Name = Topic, NumPartitions = 3, ReplicationFactor = 1,
        Configs = new Dictionary<string, string> { ["retention.ms"] = "3600000" }
    }]);

    public async ValueTask DisposeAsync()
    {
        try { await admin.DeleteTopicsAsync([Topic]); }
        finally { admin.Dispose(); }
    }

    public List<BusinessEvent> Read(int orderId, int count, int? distinct = null)
    {
        using var reader = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = Servers, GroupId = Topic + ".inspect", EnableAutoCommit = false
        }).Build();
        reader.Assign(Enumerable.Range(0, 3).Select(p => new TopicPartitionOffset(Topic, p, Offset.Beginning)));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var records = new List<ConsumeResult<string, string>>();
        while (records.Count < count) records.Add(reader.Consume(limit.Token));
        Assert.Null(reader.Consume(TimeSpan.FromMilliseconds(500)));
        Assert.Single(records.Select(r => r.Partition).Distinct());
        Assert.Equal(Enumerable.Range(0, count).Select(i => (long)i), records.Select(r => r.Offset.Value));
        Assert.All(records, r => Assert.Equal(BusinessEvent.Key(orderId), r.Message.Key));
        var events = records.Select(r => JsonSerializer.Deserialize<BusinessEvent>(r.Message.Value)!).ToList();
        Assert.Equal(distinct ?? count, events.Select(e => e.EventId).Distinct().Count());
        Assert.All(events, e =>
        {
            Assert.Equal(1, e.SchemaVersion);
            Assert.NotEqual(default, e.Timestamp);
            Assert.Equal(orderId, e.OrderId);
            Assert.Equal($"order:{orderId}", e.CorrelationId);
        });
        return events;
    }
}

public sealed class StreamingTests(SqlFixture sql) : IClassFixture<SqlFixture>
{
    internal static async Task<int> Place(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/products", new ProductRequest("Stream", 7, 2));
        int productId = (await response.Content.ReadFromJsonAsync<ProductResponse>())!.Id;
        var order = await client.PostAsJsonAsync("/api/orders", new { items = new[] { new ItemRequest(productId, 2) } });
        Assert.Equal(Created, order.StatusCode);
        return (await order.Content.ReadFromJsonAsync<OrderResponse>())!.Id;
    }

    [Fact]
    public async Task HttpCommitsPublishFourFactsWithOneKey()
    {
        await using var stream = new TestStream();
        await stream.CreateAsync();
        await using var payments = await sql.StartPayments(kafka: TestStream.Servers, topic: stream.Topic);
        await using var app = sql.WithPayments(payments.Urls.Single()).WithWebHostBuilder(host =>
            host.UseSetting("Kafka:BootstrapServers", TestStream.Servers).UseSetting("Kafka:Topic", stream.Topic));
        using var client = app.CreateClient();
        int id = await Place(client);
        var url = $"/api/orders/{id}/payments";
        Assert.Equal(Created, (await client.PostAsJsonAsync(url, new { outcome = "failure" })).StatusCode);
        Assert.Equal(Created, (await client.PostAsJsonAsync(url, new { outcome = "success" })).StatusCode);
        Assert.Equal(Conflict, (await client.PostAsJsonAsync(url, new { outcome = "success" })).StatusCode);
        var facts = stream.Read(id, 4);
        Assert.All(facts, e => Assert.Equal(14, e.Amount));
        var types = facts.Select(e => e.EventType).ToList();
        Assert.True(types.IndexOf(BusinessEvent.Created) < types.IndexOf(BusinessEvent.Paid));
        Assert.True(types.IndexOf(BusinessEvent.Failed) < types.IndexOf(BusinessEvent.Succeeded));
        Assert.Equal(new[] { "OrderCreated", "OrderPaid", "PaymentFailed", "PaymentSucceeded" }, types.Order());
    }

    [Fact]
    public async Task KafkaUnavailableDoesNotBlockOrderOrPayment()
    {
        const string offline = "127.0.0.1:1";
        await using var payments = await sql.StartPayments(kafka: offline);
        await using var app = sql.WithPayments(payments.Urls.Single()).WithWebHostBuilder(host =>
            host.UseSetting("Kafka:BootstrapServers", offline));
        using var client = app.CreateClient();
        int id = await Place(client);
        var result = await client.PostAsJsonAsync($"/api/orders/{id}/payments", new { outcome = "success" });
        Assert.Equal(Created, result.StatusCode);
        Assert.Equal("Paid", (await client.GetFromJsonAsync<OrderResponse>($"/api/orders/{id}"))!.Status);
    }

    [Fact]
    public async Task WorkerResumesAtCommittedOffsetDeduplicatesAndReplaysWithNewGroup()
    {
        await using var stream = new TestStream();
        await stream.CreateAsync();
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = TestStream.Servers, EnableIdempotence = true
        }).Build();
        Task<DeliveryResult<string, string>> Write(BusinessEvent data) => producer.ProduceAsync(stream.Topic,
            new Message<string, string> { Key = BusinessEvent.Key(data.OrderId), Value = JsonSerializer.Serialize(data) });

        var first = BusinessEvent.Create(BusinessEvent.Succeeded, 23, 9m);
        var position = (await Write(first)).TopicPartition;
        var folder = Path.Combine(AppContext.BaseDirectory, ".analytics", stream.Topic);
        var group = stream.Topic + ".worker";
        await RunUntil(group, folder, 1);
        await Write(first);
        await Write(BusinessEvent.Create(BusinessEvent.Paid, 23, 9m));
        await RunUntil(group, folder, 3);
        await RunUntil(group + ".replay", folder + "-replay", 3);
        foreach (var path in new[] { folder, folder + "-replay" })
        {
            var totals = new EventTotals(path);
            Assert.Equal(2, totals.Count);
            Assert.Equal(9, totals.ApprovedTotal);
        }

        async Task RunUntil(string groupId, string state, long target)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kafka:BootstrapServers"] = TestStream.Servers, ["Kafka:Topic"] = stream.Topic,
                ["Analytics:GroupId"] = groupId, ["Analytics:Directory"] = state
            }).Build();
            using var reader = new ConsumerBuilder<string, string>(new ConsumerConfig
            {
                BootstrapServers = TestStream.Servers, GroupId = groupId, EnableAutoCommit = false
            }).Build();
            long Offset() => reader.Committed([position], TimeSpan.FromSeconds(10)).Single().Offset.Value;
            if (target == 3 && groupId == group) Assert.Equal(1, Offset());
            using var worker = new AnalyticsWorker(config, NullLogger<AnalyticsWorker>.Instance);
            await worker.StartAsync(default);
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while (Offset() != target) await Task.Delay(150, limit.Token);
            }
            finally { await worker.StopAsync(default); }
        }
    }
}
