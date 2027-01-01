using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace OrderFlow.Streaming;

public sealed class EventPublisher : IDisposable
{
    private readonly ILogger<EventPublisher> log;
    private readonly string topic;
    private readonly IProducer<string, string>? producer;

    public EventPublisher(IConfiguration config, ILogger<EventPublisher> log)
    {
        this.log = log;
        topic = config["Kafka:Topic"] ?? BusinessEvent.Topic;
        var servers = config["Kafka:BootstrapServers"];
        if (string.IsNullOrWhiteSpace(servers)) return;
        producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = servers,
            EnableIdempotence = true,
            Acks = Acks.All,
            Partitioner = Partitioner.Murmur2,
            AllowAutoCreateTopics = false,
            QueueBufferingMaxMessages = 1000,
            MessageTimeoutMs = 5000,
            LingerMs = 5
        }).SetErrorHandler((_, error) => log.LogWarning("Kafka producer: {Error}", error.Code)).Build();
    }

    public async Task PublishAsync(BusinessEvent data, CancellationToken ct)
    {
        if (producer is null) throw new InvalidOperationException("Kafka is disabled.");
        var report = await producer.ProduceAsync(topic, new Message<string, string>
        {
            Key = BusinessEvent.Key(data.OrderId),
            Value = JsonSerializer.Serialize(data)
        }, ct);
        if (report.Status != PersistenceStatus.Persisted)
            throw new InvalidOperationException("Kafka did not confirm persistence.");
    }

    public void Dispose()
    {
        if (producer is null) return;
        var pending = producer.Flush(TimeSpan.FromSeconds(2));
        if (pending > 0) log.LogWarning("Stopping with {Count} undelivered events", pending);
        producer.Dispose();
    }
}
