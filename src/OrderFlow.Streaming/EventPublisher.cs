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

    // Called only after SQL commit. Produce enqueues locally and never waits for a broker ACK.
    public void Publish(string type, int orderId, decimal amount)
    {
        if (producer is null) return;
        var data = BusinessEvent.Create(type, orderId, amount);
        try
        {
            producer.Produce(topic, new Message<string, string>
            {
                Key = BusinessEvent.Key(orderId),
                Value = JsonSerializer.Serialize(data)
            }, report =>
            {
                if (report.Error.IsError)
                    log.LogWarning("Event {Id} delivery failed: {Code}", data.EventId, report.Error.Code);
            });
        }
        catch (KafkaException ex)
        {
            log.LogWarning("Event {Id} rejected locally: {Code}", data.EventId, ex.Error.Code);
        }
    }

    public void Dispose()
    {
        if (producer is null) return;
        var pending = producer.Flush(TimeSpan.FromSeconds(2));
        if (pending > 0) log.LogWarning("Stopping with {Count} undelivered events", pending);
        producer.Dispose();
    }
}
